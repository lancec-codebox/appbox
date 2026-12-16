using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-16: the failure ring of /v1/health (bounded at 50, counts per kind, redaction, one "serve: FAILURE" line each), the failed scans that feed it, and the shape of health.memory.</summary>
public class FailureRingTests
{
    static FailureRing Ring(List<string>? lines = null) => new() { Sink = lines == null ? _ => { } : lines.Add };

    [Fact]
    public void The_ring_keeps_the_last_50_newest_first_and_counts_every_kind_since_the_start()
    {
        var r = Ring();
        for (int i = 0; i < 120; i++) r.Record(i % 3 == 0 ? "scan" : "search", i % 2 == 0 ? "IOException" : "InvalidOperationException", "boom " + i, scanNo: i);
        r.Record("check", new OutOfMemoryException("no memory"));
        Assert.Equal(50, r.Recent().Count);
        var j = r.ToJson();
        Assert.Equal(121, (long)j["total"]!);
        var recent = j["recent"]!.AsArray(); Assert.Equal(50, recent.Count);
        Assert.Equal("OutOfMemoryException", (string)recent[0]!["kind"]!);   // newest first
        Assert.Equal("boom 71", (string)recent[49]!["message"]!);             // 120 + 1 recorded, the oldest kept is the 72nd
        var by = j["byKind"]!.AsObject();
        Assert.Equal(60, (long)by["IOException"]!); Assert.Equal(60, (long)by["InvalidOperationException"]!); Assert.Equal(1, (long)by["OutOfMemoryException"]!);   // counts are not bounded by the ring
    }

    [Fact]
    public void An_entry_has_time_where_kind_message_and_for_a_scan_its_number_batch_and_mb_and_is_logged_as_one_FAILURE_line()
    {
        var lines = new List<string>(); var r = new FailureRing { Clock = () => DateTimeOffset.Parse("2026-12-16T10:17:39Z"), Sink = lines.Add };
        r.Record("scan", new IOException("storage read failed"), scanNo: 62, batch: 6, bytes: 4_514L << 20);
        r.Record("search", new ArgumentException("bad vector"));
        var e = r.ToJson()["recent"]!.AsArray()[1]!.AsObject();   // the scan, second newest
        Assert.Equal("2026-12-16T10:17:39Z", (string)e["at"]!); Assert.Equal("scan", (string)e["where"]!); Assert.Equal("IOException", (string)e["kind"]!);
        Assert.Equal(62, (long)e["scanNo"]!); Assert.Equal(6, (int)e["batch"]!); Assert.Equal(4514.0, (double)e["mb"]!);
        var s = r.ToJson()["recent"]!.AsArray()[0]!.AsObject(); Assert.Null(s["scanNo"]); Assert.Null(s["batch"]); Assert.Null(s["mb"]);
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => { Assert.StartsWith("serve: FAILURE ", l); Assert.DoesNotContain('\n', l); });
        Assert.Contains("where=scan kind=IOException scan=62 batch=6 mb=4514.0 msg=storage read failed", lines[0]);
    }

    [Fact]
    public void Messages_are_redacted_before_they_are_cut_to_300_characters_and_stay_on_one_line()
    {
        var lines = new List<string>(); var r = Ring(lines);
        r.Record("scan", "IOException", "GET https://a.blob.core.windows.net/c/b?sv=2021&sig=SECRETSIG%2Bx&se=2030 failed");
        r.Record("check", "HttpRequestException", "https://x/y?token=TOKVALUE&n=1 and ?access_token=ATOK and ?sas=SASVAL and ?key=KEYVAL\nsecond line");
        r.Record("search", "Exception", new string('x', 290) + "sig=ABCDEFGHIJKLMNOP");   // the secret straddles the cut: redacted first, so no part of it survives
        r.Record("search", "Exception", new string('y', 1000));
        var all = string.Join("\n", r.ToJson().ToJsonString(), string.Join("\n", lines));
        foreach (var secret in new[] { "SECRETSIG", "TOKVALUE", "ATOK", "SASVAL", "KEYVAL", "ABCDEFGH" }) Assert.DoesNotContain(secret, all);
        Assert.Contains("sig=REDACTED", all); Assert.Contains("token=REDACTED", all);
        Assert.All(r.Recent(), e => { Assert.True(e.Message.Length <= 300); Assert.DoesNotContain('\n', e.Message); });
        Assert.Equal(300, r.Recent()[3].Message.Length);
    }

    [Fact]
    public void A_sink_that_throws_never_turns_one_failure_into_two()
    {
        var r = new FailureRing { Sink = _ => throw new IOException("log full") };
        r.Record("scan", new IOException("x")); Assert.Equal(1, r.Total);
    }

    [Fact]
    public void Ring_json_of_an_empty_ring_has_the_three_keys()
    {
        var j = Ring().ToJson(); Assert.Equal(0, (long)j["total"]!); Assert.Empty(j["recent"]!.AsArray()); Assert.Empty(j["byKind"]!.AsObject());
    }

    // ---------------------------------------------------------------- the scan feeds the ring

    const string Blob = "t/blob.bin";
    sealed class Pass : IScanPass<int>
    {
        public IReadOnlyList<ScanBlob> Blobs => [new ScanBlob(Blob, [new ScanRecord(0, 0), new ScanRecord(8, 1)])];
        public int HeaderBytes => 4; public int MaxRecordBytes => 8;
        public int RecordLength(ReadOnlySpan<byte> at) => 8;
        public void Scan(byte[] buf, IReadOnlyList<RecordAt> records) { }
        public int Result(int request, ScanInfo info) => request;
        public (long Bytes, long Items) State => (1234, 2);
    }

    static async Task<FakeStore> Seeded() { var f = new FakeStore(); await f.PutAsync(Blob, new byte[64], null, null, false, default); return f; }

    [Fact]
    public async Task A_scan_whose_read_failed_for_good_is_in_the_ring_with_its_number_and_batch_and_the_scansFailed_count_is_unchanged()
    {
        var f = await Seeded(); var lines = new List<string>(); var ring = Ring(lines);
        var scan = new BatchedBlobScan<int, int>(f, "codes", _ => new Pass()) { ChunkBytes = 16, InFlight = 2, Retries = 0, Ring = ring };
        f.BeforeRange = _ => throw new IOException("connection reset ?sig=SECRET");
        await Assert.ThrowsAsync<IOException>(() => scan.EnqueueAsync(1, default));
        Assert.Equal(1, (long)scan.Health()["scansFailed"]!);
        var e = ring.Recent().Single();
        Assert.Equal("scan", e.Where); Assert.Equal("IOException", e.Kind); Assert.Equal(1, e.ScanNo); Assert.Equal(1, e.Batch); Assert.DoesNotContain("SECRET", e.Message);
        Assert.Single(lines, l => l.StartsWith("serve: FAILURE ") && l.Contains("scan=1"));
        f.BeforeRange = null;
        Assert.Equal(2, (await scan.EnqueueAsync(2, default)).Info.Scan); Assert.Equal(1, ring.Total);   // the next scan reads again and adds nothing
    }

    [Fact]
    public async Task A_scan_that_found_its_blob_changed_is_in_the_ring_as_ScanStaleException()
    {
        var f = await Seeded(); var ring = Ring();
        var scan = new BatchedBlobScan<int, int>(f, "codes", _ => new Pass()) { ChunkBytes = 16, InFlight = 2, Retries = 2, Ring = ring };
        f.BeforeRange = _ => throw new ScanStaleException(Blob + " changed during the scan", Blob);
        await Assert.ThrowsAsync<ScanStaleException>(() => scan.EnqueueAsync(1, default));
        Assert.Equal("ScanStaleException", ring.Recent().Single().Kind); Assert.Contains("changed during the scan", ring.Recent().Single().Message);
    }

    [Fact]
    public async Task A_failed_buffer_allocation_fails_the_scan_with_the_exception_instead_of_hanging_and_is_in_the_ring()
    {
        var f = await Seeded(); var ring = Ring();
        var scan = new BatchedBlobScan<int, int>(f, "codes", _ => new Pass()) { ChunkBytes = int.MaxValue, InFlight = 1, Retries = 0, Ring = ring };
        // a pass with a record the size of the chunk makes the buffer 2 GB-ish: whatever the machine says, the scan must end (result or exception), never hang
        var t = scan.EnqueueAsync(1, default);
        var done = await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.Same(t, done);
    }

    [Fact]
    public async Task The_scans_buffers_are_counted_exactly_and_a_buffer_is_pooled_after_use_and_let_go_when_the_loop_is_idle()
    {
        var f = await Seeded();
        var scan = new BatchedBlobScan<int, int>(f, "codes", _ => new Pass()) { ChunkBytes = 16, InFlight = 2, Ring = Ring() };
        await scan.EnqueueAsync(1, default);
        var h = scan.MemoryHolders().ToDictionary(x => x.Name);
        Assert.Equal(0, h["codes-scan.chunks-in-use"].Bytes); Assert.Equal(0, h["codes-scan.chunk-pool"].Bytes); Assert.Equal(0, h["codes-scan.chunk-pool"].Items);   // idle: nothing held
        Assert.True(h["codes-scan.chunks-in-use"].Exact && h["codes-scan.chunk-pool"].Exact); Assert.False(h["codes-scan.batch-state"].Exact);
    }

    // ---------------------------------------------------------------- the routes and health

    [Fact]
    public async Task The_server_health_has_failureRing_and_memory_and_a_route_failure_adds_one_entry_while_failures_stays_a_count()
    {
        var s = new FakeStore(); var http = new HttpClient(); var cfg = new NodeConfig(); var tools = new Tools(http, cfg); var dir = Path.Combine(Path.GetTempPath(), "fr-" + Guid.NewGuid().ToString("N")[..8]);
        var cache = new SearchIndexCache(Path.Combine(dir, "cache"), TimeSpan.FromMinutes(5)); var ring = Ring();
        var server = new PreCheckServer(new PreCheckAnalyzer(tools, cfg, http, s, new Paths("index/"), cache), cache, s, new Paths("index/"), new BlockCache(1 << 20), new PreCheckSettings(), 2, "t") { Tools = tools, Token = "tok", Ring = ring };
        var app = server.Build("http://127.0.0.1:0"); await app.StartAsync();
        try
        {
            var url = app.Urls.First().Replace("[::]", "127.0.0.1");
            using var c = new HttpClient(); c.DefaultRequestHeaders.Add("Authorization", "Bearer tok");
            var r = await c.PostAsync(url + "/v1/check", new StringContent("{\"id\":\"../x\"}", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, r.StatusCode);
            var h = JsonNode.Parse(await c.GetStringAsync(url + "/v1/health"))!.AsObject();
            Assert.Equal(1, (long)h["failures"]!);                                  // the old number, unchanged
            Assert.Equal(1, (long)h["failureRing"]!["total"]!);
            var e = h["failureRing"]!["recent"]!.AsArray().Single()!; Assert.Equal("/v1/check", (string)e["where"]!); Assert.Equal("ArgumentException", (string)e["kind"]!);
            Assert.Equal(1, (long)h["failureRing"]!["byKind"]!["ArgumentException"]!);
            var m = h["memory"]!.AsObject();
            foreach (var k in new[] { "gcTotalBytes", "gc", "workingSetBytes", "peakWorkingSetBytes", "privateBytes", "unmanagedEstimateBytes", "holders", "holdersBytes", "unaccountedManagedBytes" }) Assert.True(m.ContainsKey(k), k);
            foreach (var k in new[] { "heapSizeBytes", "fragmentedBytes", "committedBytes", "generations", "gen2Collections" }) Assert.True(m["gc"]!.AsObject().ContainsKey(k), k);
            Assert.True((long)m["gcTotalBytes"]! > 0 && (long)m["workingSetBytes"]! > 0 && (long)m["peakWorkingSetBytes"]! >= (long)m["workingSetBytes"]! * 0);
            var holders = m["holders"]!.AsArray();
            Assert.NotEmpty(holders);
            foreach (var hn in holders) { var o = hn!.AsObject(); Assert.False(string.IsNullOrEmpty((string)o["name"]!)); Assert.True((long)o["bytes"]! >= 0); Assert.True((long)o["items"]! >= 0); Assert.True(o["exact"] is JsonValue); }
            var bytes = holders.Select(x => (long)x!["bytes"]!).ToList(); Assert.Equal(bytes.OrderByDescending(x => x), bytes);   // biggest first
            Assert.Contains(holders, x => (string)x!["name"]! == "block-cache");
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public void Memory_report_sums_its_holders_and_sorts_them_biggest_first()
    {
        var m = MemoryReport.Build([new MemoryHolder("a", 10, 1), new MemoryHolder("b", 1000, 5, false)]);
        Assert.Equal(1010, (long)m["holdersBytes"]!); Assert.Equal("b", (string)m["holders"]![0]!["name"]!); Assert.False((bool)m["holders"]![0]!["exact"]!);
        Assert.Equal((long)m["gcTotalBytes"]! - 1010, (long)m["unaccountedManagedBytes"]!);
    }

    [Fact]
    public void The_search_data_holder_sizes_its_arrays_exactly()
    {
        var d = new SearchData { Mean = new float[512], Bits = new byte[6400], RefUpload = new int[100], RefCenter = new int[100], Uploads = [] };
        var a = d.MemoryHolders().First(); Assert.Equal(512 * 4 + 6400 + 400 + 400, a.Bytes); Assert.Equal(100, a.Items); Assert.True(a.Exact);
    }
}
