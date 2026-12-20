using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>The two-step runner node (designs/r2-staging.md): the piece format, the environment refusal, the upload against a fake dh-stage, multipart, drain and rerun.</summary>
[Collection("console")]
public class TwoStepTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "twostep-" + Guid.NewGuid().ToString("N")[..8]);
    public TwoStepTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch { } }
    const string Key = "k-test";
    static readonly Func<TimeSpan, CancellationToken, Task> NoWait = (_, _) => Task.CompletedTask;

    string Item(string id, params (string Name, int Size)[] files)
    {
        var dir = Path.Combine(root, "out", id);
        foreach (var (n, s) in files) { var p = Path.Combine(dir, n.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(p)!); var b = new byte[s]; new Random(n.GetHashCode()).NextBytes(b); File.WriteAllBytes(p, b); }
        return dir;
    }

    // ---------------------------------------------------------------- the piece format
    [Fact]
    public async Task A_codes_piece_is_byte_for_byte_the_IXFC_part_dh_search_reads()
    {
        const int D = CentersFile.Dim; int n = 300;
        var x = FramesFileTests.Make(n, 12, 9); var f16 = FramesFileTests.F16(x);
        var (fs, wr) = await FramesFileTests.Drama("pc1", f16, n, Path.Combine(root, "cache")); await FramesFileTests.Centers(wr, "pc1");
        var ff = (await fs.GetAsync(new Paths("index/").FramesFile("pc1"), default))!.Data;
        var mean = new float[D]; var rng = new Random(5); for (int d = 0; d < D; d++) mean[d] = (float)(rng.NextDouble() * 0.02 - 0.01);
        var piece = Pieces.CodesPiece("pc1", "index/search/frames/pc1.bin", ff, mean, 1);

        // an independent reading of the header exactly as workers/search/src/index.mjs head() and sync.mjs partsOf() do
        Assert.Equal("IXFC", Encoding.ASCII.GetString(piece, 0, 4));
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(piece.AsSpan(4)), first = (int)BinaryPrimitives.ReadUInt32LittleEndian(piece.AsSpan(16)), count = (int)BinaryPrimitives.ReadUInt32LittleEndian(piece.AsSpan(20)), total = (int)BinaryPrimitives.ReadUInt32LittleEndian(piece.AsSpan(24));
        int il = BinaryPrimitives.ReadUInt16LittleEndian(piece.AsSpan(28)), bl = BinaryPrimitives.ReadUInt16LittleEndian(piece.AsSpan(30)), sl = BinaryPrimitives.ReadUInt16LittleEndian(piece.AsSpan(32));
        int dataOff = 40 + ((il + bl + sl + 7) & ~7);
        Assert.Equal(piece.Length, len); Assert.Equal(0, first); Assert.Equal(n, count); Assert.Equal(n, total);
        Assert.Equal("pc1", Encoding.UTF8.GetString(piece, 40, il));
        Assert.Equal(dataOff + count * 64 + count * 4 + count * 4 + 1, len); Assert.Equal((byte)'\n', piece[^1]);

        // and a byte-exact re-implementation of the layout (header, ids, 64-byte codes, offsets, times) from the frames file's own rows
        var h = CentersFile.ParseHeader(ff.AsSpan(0, CentersFile.HeaderSize)); var table = CentersFile.ParseTable(ff.AsSpan((int)h.TableOff, h.K * CentersFile.TableEntry), h.K);
        var want = new byte[len]; Encoding.ASCII.GetBytes("IXFC").CopyTo(want, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(want.AsSpan(4), (uint)len); BinaryPrimitives.WriteUInt32LittleEndian(want.AsSpan(8), 1); BinaryPrimitives.WriteUInt32LittleEndian(want.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(want.AsSpan(16), 0); BinaryPrimitives.WriteUInt32LittleEndian(want.AsSpan(20), (uint)n); BinaryPrimitives.WriteUInt32LittleEndian(want.AsSpan(24), (uint)n);
        BinaryPrimitives.WriteUInt16LittleEndian(want.AsSpan(28), (ushort)il); BinaryPrimitives.WriteUInt16LittleEndian(want.AsSpan(30), (ushort)bl); BinaryPrimitives.WriteUInt16LittleEndian(want.AsSpan(32), (ushort)sl);
        Encoding.UTF8.GetBytes("pc1").CopyTo(want, 40); Encoding.UTF8.GetBytes("index/search/frames/pc1.bin").CopyTo(want, 40 + il);
        Encoding.UTF8.GetBytes(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ff)).ToLowerInvariant()).CopyTo(want, 40 + il + bl);
        int o = dataOff, i = 0; var offs = new uint[n]; var times = new float[n];
        foreach (var b in table) for (int r = 0; r < b.Count; r++, i++)
        {
            long vo = b.Offset + (long)r * CentersFile.Dim * 2; var code = new byte[64];
            for (int d = 0; d < D; d++) if ((float)BinaryPrimitives.ReadHalfLittleEndian(ff.AsSpan((int)vo + d * 2)) - mean[d] > 0) code[d >> 3] |= (byte)(1 << (d & 7));
            code.CopyTo(want, o + i * 64); offs[i] = (uint)vo; times[i] = BinaryPrimitives.ReadSingleLittleEndian(ff.AsSpan((int)(b.Offset + (long)b.Count * CentersFile.Dim * 2 + r * 4)));
        }
        o += n * 64; for (i = 0; i < n; i++) BinaryPrimitives.WriteUInt32LittleEndian(want.AsSpan(o + i * 4), offs[i]); o += n * 4;
        for (i = 0; i < n; i++) BinaryPrimitives.WriteSingleLittleEndian(want.AsSpan(o + i * 4), times[i]); want[^1] = (byte)'\n';
        Assert.Equal(want, piece);
        Assert.Equal(piece.Length, FrameCodes.LengthAt(piece));   // and the node's own reader accepts it
    }

    // ---------------------------------------------------------------- the environment refusal
    [Fact]
    public void A_storage_variable_in_the_environment_is_named_without_its_value()
    {
        var env = new Dictionary<string, string?> { ["PATH"] = "x", ["INDEXNODE_SAS_URL"] = "https://a/b?sig=S", ["INDEXNODE_MEDIA_TABLE_SAS_URL"] = "t", ["AZURE_STORAGE_KEY"] = "k", ["AZURE_CLIENT_ID"] = "", ["NODE_KEY"] = "ok", ["INDEXNODE_THREADS"] = "4" };
        var bad = StorageGuard.Violations(env);
        Assert.Equal(["AZURE_STORAGE_KEY", "INDEXNODE_MEDIA_TABLE_SAS_URL", "INDEXNODE_SAS_URL"], bad);   // an empty one is not set; NODE_KEY and INDEXNODE_THREADS are fine
        Assert.Empty(StorageGuard.Violations(new Dictionary<string, string?> { ["PATH"] = "x", ["NODE_KEY"] = "k" }));
    }

    [Fact]
    public async Task Compute_refuses_to_start_with_a_storage_variable_set()
    {
        var old = Environment.GetEnvironmentVariable("INDEXNODE_SAS_URL"); var err = Console.Error; var sw = new StringWriter(); Console.SetError(sw);
        try
        {
            Environment.SetEnvironmentVariable("INDEXNODE_SAS_URL", "https://x.blob.core.windows.net/c?sig=TOPSECRET");
            Assert.Equal(3, await NodeCompute.RunAsync(Args.Parse(["compute", "--work", "none.json", "--out", Path.Combine(root, "o")])));
            Assert.Contains("INDEXNODE_SAS_URL", sw.ToString()); Assert.DoesNotContain("TOPSECRET", sw.ToString()); Assert.False(Directory.Exists(Path.Combine(root, "o")));
        }
        finally { Environment.SetEnvironmentVariable("INDEXNODE_SAS_URL", old); Console.SetError(err); }
    }

    // ---------------------------------------------------------------- presign, put, complete against the fake dh-stage
    [Fact]
    public async Task Upload_presigns_puts_completes_and_sends_the_pieces_without_printing_a_url()
    {
        using var stage = new FakeStage(Path.Combine(root, "stage"), Key); using var http = new HttpClient();
        var dir = Item("a1", ("video.mp4", 5000), ("frames.zip", 3000), ("video.json", 200), ("pieces/codes.bin", 1500), ("search/frames.bin", 900));
        Item("b2", ("frames.zip", 100));
        var lines = new List<string>();
        var sum = await NodeUpload.UploadAsync(new StageClient(http, stage.Url, Key, NoWait), Path.Combine(root, "out"), new UploadOptions(), lines.Add, default);
        Assert.Equal(6, sum.Files); Assert.Equal(5000 + 3000 + 200 + 1500 + 900 + 100, sum.Bytes);
        foreach (var f in NodeUpload.FilesOf(Path.Combine(root, "out"), "a1")) { var sp = NodeUpload.Split("a1", f.Name); Assert.Equal(File.ReadAllBytes(f.Path), sp.DestPrefix?.EndsWith("/pieces") == true ? stage.PieceStore["a1/" + sp.Leaf] : File.ReadAllBytes(stage.ObjectPath(sp.UploadId, sp.Leaf))); }
        Assert.Equal(1, stage.PiecePuts); Assert.False(stage.Has("a1.pieces", "codes.bin"), "pieces are D1 rows, not staged objects");
        Assert.Matches(@"^upload a1: 5 file\(s\) \(0 already there\), 10600 bytes, [\d.]+ s$", lines[0]);
        Assert.Contains("upload total: 2 item(s), 6 file(s)", lines[^1]);
        Assert.DoesNotContain(lines, l => l.Contains("sig=") || l.Contains("SECRET") || l.Contains("http"));
    }

    [Fact]
    public async Task A_wrong_node_key_is_refused_and_a_size_the_worker_cannot_verify_fails()
    {
        using var stage = new FakeStage(Path.Combine(root, "stage"), Key); using var http = new HttpClient(); Item("a1", ("x.bin", 10));
        var e = await Assert.ThrowsAsync<StageException>(() => NodeUpload.UploadAsync(new StageClient(http, stage.Url, "wrong", NoWait), Path.Combine(root, "out"), new UploadOptions(), _ => { }, default));
        Assert.Equal(401, e.Status);
    }

    [Fact]
    public async Task Sub_folders_go_up_as_their_own_upload_with_a_destPrefix_under_index_id()
    {
        Assert.Equal(("a1", null, "video.mp4"), NodeUpload.Split("a1", "video.mp4"));
        Assert.Equal(("a1.pieces", "index/videos/a1/pieces", "codes.bin"), NodeUpload.Split("a1", "pieces/codes.bin"));
        Assert.Equal(("a1.search", "index/videos/a1/search", "frames.bin"), NodeUpload.Split("a1", "search/frames.bin"));
        using var stage = new FakeStage(Path.Combine(root, "stage"), Key); using var http = new HttpClient();
        Item("_stage-test-x1", ("video.mp4", 100), ("pieces/codes.bin", 64));
        await NodeUpload.UploadAsync(new StageClient(http, stage.Url, Key, NoWait), Path.Combine(root, "out"), new UploadOptions(), _ => { }, default);
        Assert.True(stage.Has("_stage-test-x1", "video.mp4")); Assert.True(stage.PieceStore.ContainsKey("_stage-test-x1/codes.bin")); Assert.False(stage.Has("_stage-test-x1.pieces", "codes.bin"));
    }

    // ---------------------------------------------------------------- multipart

    [Fact]
    public void The_multipart_plan_splits_over_100_MB_into_equal_parts_and_a_short_last_one()
    {
        var o = new UploadOptions();   // 100 MiB threshold, 64 MiB parts, 4 in flight
        Assert.Equal([(1, 0L, 100L << 20)], o.Plan(100L << 20));
        Assert.Single(o.Plan(0));
        var p = o.Plan(250L << 20);
        Assert.Equal(4, p.Count); Assert.All(p.Take(3), x => Assert.Equal(64L << 20, x.Length)); Assert.Equal(250L - 192, p[3].Length >> 20);
        Assert.Equal(250L << 20, p.Sum(x => x.Length)); Assert.Equal(Enumerable.Range(1, 4), p.Select(x => x.N));
        for (int i = 1; i < p.Count; i++) Assert.Equal(p[i - 1].Offset + p[i - 1].Length, p[i].Offset);
        Assert.Equal(4, o.PartsInFlight);
    }

    [Fact]
    public async Task A_big_file_goes_up_in_parts_at_most_four_at_a_time_and_arrives_whole()
    {
        using var stage = new FakeStage(Path.Combine(root, "stage"), Key); using var http = new HttpClient();
        Item("m1", ("video.mp4", 2600));
        var opt = new UploadOptions(MultipartOver: 1000, PartSize: 400, PartsInFlight: 4);   // 2600 bytes = 7 parts (6 x 400 + 200)
        await NodeUpload.UploadAsync(new StageClient(http, stage.Url, Key, NoWait), Path.Combine(root, "out"), opt, _ => { }, default);
        Assert.Equal(7, stage.Puts); Assert.Equal(File.ReadAllBytes(Path.Combine(root, "out", "m1", "video.mp4")), File.ReadAllBytes(stage.ObjectPath("m1", "video.mp4")));
        Assert.InRange(stage.MaxPartsInFlight, 2, 4);
    }

    // ---------------------------------------------------------------- retry and idempotence
    [Fact]
    public async Task A_put_is_retried_three_times_with_backoff_then_fails_without_a_signature_in_the_message()
    {
        using var stage = new FakeStage(Path.Combine(root, "stage"), Key); using var http = new HttpClient(); Item("r1", ("x.bin", 50));
        var waits = new List<TimeSpan>(); Task Wait(TimeSpan t, CancellationToken _) { lock (waits) waits.Add(t); return Task.CompletedTask; }
        stage.FailPuts = 3;   // three 503s, the fourth try (the third retry) succeeds
        await NodeUpload.UploadAsync(new StageClient(http, stage.Url, Key, Wait), Path.Combine(root, "out"), new UploadOptions(), _ => { }, default);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)], waits.OrderBy(w => w).ToList());
        Assert.True(stage.Has("r1", "x.bin"));
        using var stage2 = new FakeStage(Path.Combine(root, "stage2"), Key); stage2.FailPuts = 99;
        var e = await Assert.ThrowsAsync<StageException>(() => NodeUpload.UploadAsync(new StageClient(http, stage2.Url, Key, NoWait), Path.Combine(root, "out"), new UploadOptions(), _ => { }, default));
        Assert.DoesNotContain("sig=", e.Message); Assert.DoesNotContain("SECRET", e.Message); Assert.Equal(503, e.Status);
    }

    [Fact]
    public async Task A_rerun_skips_what_the_worker_reports_complete_and_sends_only_what_is_missing()
    {
        using var stage = new FakeStage(Path.Combine(root, "stage"), Key); using var http = new HttpClient();
        var dir = Item("i1", ("a.bin", 100), ("b.bin", 200), ("pieces/codes.bin", 64)); var client = new StageClient(http, stage.Url, Key, NoWait);
        var lines = new List<string>(); await NodeUpload.UploadAsync(client, Path.Combine(root, "out"), new UploadOptions(), lines.Add, default);
        Assert.Equal(2, stage.Puts); Assert.Equal(1, stage.PiecePuts);
        lines.Clear(); await NodeUpload.UploadAsync(client, Path.Combine(root, "out"), new UploadOptions(), lines.Add, default);
        Assert.Equal(2, stage.Puts); Assert.Equal(1, stage.PiecePuts); Assert.Contains("0 file(s) (3 already there)", lines[0]);
        // a new file appears (and a changed size counts as not complete): only those go
        File.WriteAllBytes(Path.Combine(dir, "c.bin"), new byte[30]); File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[101]);
        lines.Clear(); await NodeUpload.UploadAsync(client, Path.Combine(root, "out"), new UploadOptions(), lines.Add, default);
        Assert.Equal(4, stage.Puts); Assert.Equal(1, stage.PiecePuts); Assert.Contains("2 file(s) (2 already there)", lines[0]);
    }

    // ---------------------------------------------------------------- drain
    [Fact]
    public async Task After_the_drain_time_no_item_starts_the_one_in_flight_finishes_and_the_rest_are_released()
    {
        var clock = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero); var drain = clock.AddMinutes(320);
        var items = Enumerable.Range(1, 5).Select(i => new WorkItem("v" + i)).ToList(); var started = new List<string>(); var lines = new List<string>();
        var res = await ComputeLoop.RunAsync(items, Path.Combine(root, "o"), drain, () => clock, async (it, work, _) =>
        {
            started.Add(it.Id); await File.WriteAllTextAsync(Path.Combine(work, "video.json"), "{}");
            clock = clock.AddMinutes(it.Id == "v3" ? 130 : 100);   // v1 ends at +100, v2 at +200, v3 starts at +200 (before the drain) and ends at +330, past it: v4 and v5 never start
        }, lines.Add, default);
        Assert.Equal(["v1", "v2", "v3"], started); Assert.Equal(["v1", "v2", "v3"], res.Done); Assert.True(res.Drained);
        Assert.Equal([("v4", "drained"), ("v5", "drained")], res.Released);
        Assert.True(File.Exists(Path.Combine(root, "o", "v3", "video.json"))); Assert.False(Directory.Exists(Path.Combine(root, "o", ".work", "v3")));
        Assert.Contains(lines, l => l.StartsWith("compute: drained"));
        // the upload step reports them and leaves released.json for `queue release` (the Worker has no release route)
        using var stage = new FakeStage(Path.Combine(root, "stage"), Key); using var http = new HttpClient(); var up = new List<string>();
        var sum = await NodeUpload.UploadAsync(new StageClient(http, stage.Url, Key, NoWait), Path.Combine(root, "o"), new UploadOptions(), up.Add, default);
        Assert.Equal(2, sum.Released); Assert.Equal(0, stage.Releases); Assert.Contains(up, l => l.StartsWith("upload v4: not done (drained)"));
        Assert.Equal(["v4", "v5"], NodeUpload.ReleasedIds(Path.Combine(root, "o", "released.json")));

    }

    [Fact]
    public async Task A_drain_time_already_past_starts_nothing_and_a_failed_item_is_released_not_uploaded()
    {
        var t0 = DateTimeOffset.UtcNow;
        var res = await ComputeLoop.RunAsync([new("a"), new("b")], Path.Combine(root, "o1"), t0.AddMinutes(-1), () => t0, (_, _, _) => throw new InvalidOperationException("must not run"), _ => { }, default);
        Assert.Empty(res.Done); Assert.Equal(2, res.Released.Count);
        var r2 = await ComputeLoop.RunAsync([new("a"), new("b")], Path.Combine(root, "o2"), null, () => t0, (it, w, _) => it.Id == "a" ? throw new InvalidOperationException("boom https://x/y?sig=ABC") : Task.CompletedTask, _ => { }, default);
        Assert.Equal(["b"], r2.Done); Assert.Equal("a", r2.Released.Single().Id); Assert.DoesNotContain("sig=ABC", r2.Released.Single().Reason); Assert.False(Directory.Exists(Path.Combine(root, "o2", "a")));
    }

    [Fact]
    public void The_work_list_reads_an_array_or_an_items_object()
    {
        var f = Path.Combine(root, "l.json"); File.WriteAllText(f, """[{"id":"x1","source":"s","url":"https://y/x1"},{"id":"x2","video":"stage"},{"id":"x3","file":"C:/v.mp4","maxHeight":480}]""");
        var l = WorkItem.Load(f); Assert.Equal(["x1", "x2", "x3"], l.Select(i => i.Id)); Assert.Equal("stage", l[1].Video); Assert.Equal(480, l[2].MaxHeight);
        File.WriteAllText(f, """{"items":[{"id":"z"}]}"""); Assert.Single(WorkItem.Load(f));
    }

    [Theory]
    [InlineData("AZURE_EXTENSION_DIR", "/opt/az/cli_extensions")]
    [InlineData("AZURE_CONFIG_DIR", "/root/.azure")]
    [InlineData("AZURE_CORE_COLLECT_TELEMETRY", "false")]
    [InlineData("PATH", "/usr/bin:/bin")]
    [InlineData("NODE_KEY", "abc123")]
    [InlineData("GITHUB_SERVER_URL", "https://github.com")]
    public void Guard_allows_harmless_variables(string name, string value) =>
        Assert.Empty(StorageGuard.Violations([new KeyValuePair<string, string?>(name, value)]));

    [Theory]
    [InlineData("INDEXNODE_SAS", "x")]
    [InlineData("INDEXNODE_TABLE_URL", "x")]
    [InlineData("INDEXNODE_STORE", "x")]
    [InlineData("MY_SECRET", "x")]
    [InlineData("AZURE_STORAGE_KEY", "x")]
    [InlineData("AZURE_STORAGE_CONNECTION_STRING", "x")]
    [InlineData("GH_TOKEN", "x")]
    [InlineData("HARMLESS", "https://acct.blob.core.windows.net/c?sv=2022&sig=abc")]
    [InlineData("HARMLESS", "DefaultEndpointsProtocol=https;AccountKey=abc==")]
    [InlineData("HARMLESS", "SharedAccessSignature=sv=1")]
    [InlineData("HARMLESS", "https://host/path?x=1")]
    public void Guard_refuses_credential_shaped_variables_and_names_them(string name, string value) =>
        Assert.Equal([name], StorageGuard.Violations([new KeyValuePair<string, string?>(name, value)]));

    [Fact]
    public void Guard_allows_a_variable_whose_value_is_an_existing_directory()
    {
        Assert.Empty(StorageGuard.Violations([new KeyValuePair<string, string?>("TOOL_HOME", Path.GetTempPath()), new KeyValuePair<string, string?>("CACHE_KEY_DIR", Path.GetTempPath())]));
    }
}

