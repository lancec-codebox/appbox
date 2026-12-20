using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>`indexnode consolidate`: pieces rows in D1 into segments on R2, against an in-memory fake of the stage Worker's /pieces routes and of the search bucket.</summary>
public class ConsolidateTests
{
    sealed class FakeApi : IPiecesApi
    {
        public readonly List<(long Id, string Upload, string Type, int Chunk, byte[] Bytes, string? Segment)> Rows = [];
        long next = 1; public string? LockHolder; public int Prunes, Covers, Claims; public List<string> Calls = [];
        public bool FailRowsMismatch;
        public void Put(string upload, string type, byte[] bytes) { var c = 0; for (int o = 0; o < bytes.Length; o += 1 << 20) Rows.Add((next++, upload, type, c++, bytes[o..Math.Min(bytes.Length, o + (1 << 20))], null)); }
        public Task<PiecesTail> TailAsync(int limit, CancellationToken ct) { var r = Rows.Where(x => x.Segment == null).Take(limit).Select(x => new PieceRow(x.Id, x.Upload, x.Type, x.Chunk, x.Bytes.Length)).ToList(); var all = Rows.Where(x => x.Segment == null); return Task.FromResult(new PiecesTail(r, all.Sum(x => (long)x.Bytes.Length), all.Count(), r.Count == all.Count())); }
        public Task<byte[]> RowsAsync(IReadOnlyList<long> ids, CancellationToken ct) { Calls.Add("rows"); var b = Rows.Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).SelectMany(r => r.Bytes).ToArray(); return Task.FromResult(FailRowsMismatch ? b[..^1] : b); }
        public Task<bool> ClaimAsync(string holder, CancellationToken ct) { Claims++; if (LockHolder != null && LockHolder != holder) return Task.FromResult(false); LockHolder = holder; return Task.FromResult(true); }
        public Task ReleaseAsync(string holder, CancellationToken ct) { if (LockHolder == holder) LockHolder = null; Calls.Add("release"); return Task.CompletedTask; }
        public Task<int> CoverAsync(string holder, string segment, IReadOnlyList<long> rows, JsonNode ranges, CancellationToken ct)
        {
            Assert.Equal(LockHolder, holder); Covers++; Calls.Add("cover"); int n = 0;
            for (int i = 0; i < Rows.Count; i++) if (rows.Contains(Rows[i].Id) && Rows[i].Segment == null) { Rows[i] = Rows[i] with { Segment = segment }; n++; }
            return Task.FromResult(n);
        }
        public Task<int> PruneAsync(string holder, string segment, CancellationToken ct) { Assert.Equal(LockHolder, holder); Prunes++; Calls.Add("prune"); return Task.FromResult(Rows.RemoveAll(r => r.Segment == segment)); }
    }
    sealed class FakeStore : ISegmentStore
    {
        public readonly Dictionary<string, byte[]> Objects = new(); public int Puts; public bool CorruptReads; public List<string> Calls = [];
        public Task<byte[]?> GetAsync(string key, CancellationToken ct) => Task.FromResult(Objects.TryGetValue(key, out var b) ? b : null);
        public Task PutAsync(string key, byte[] bytes, CancellationToken ct) { Puts++; Calls.Add("put " + key); Objects[key] = bytes.ToArray(); return Task.CompletedTask; }
        public Task<byte[]?> GetRangeAsync(string key, long offset, long length, CancellationToken ct) { Calls.Add("range " + key); if (!Objects.TryGetValue(key, out var b)) return Task.FromResult<byte[]?>(null); var r = b[(int)offset..(int)(offset + length)]; if (CorruptReads) r[0] ^= 1; return Task.FromResult<byte[]?>(r); }
        public Task<long?> HeadAsync(string key, CancellationToken ct) => Task.FromResult(Objects.TryGetValue(key, out var b) ? (long?)b.Length : null);
    }
    static byte[] Part(string id, int frames, int size)
    {   // an IXFC part: magic, length u32 @4, frames u32 @24, id length u16 @28, id @40
        var b = new byte[size]; new Random(id.GetHashCode()).NextBytes(b); "IXFC"u8.CopyTo(b); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)size); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), (uint)frames);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(28), (ushort)id.Length); System.Text.Encoding.UTF8.GetBytes(id).CopyTo(b, 40); return b;
    }
    static ConsolidateOptions Opt(long thresholdMb = 1, long capMb = 100, bool dry = false) => new(thresholdMb << 20, capMb << 20, dry, "n1");

    [Fact]
    public async Task Below_the_threshold_nothing_is_claimed_or_written()
    {
        var api = new FakeApi(); var store = new FakeStore(); api.Put("a", "codes.bin", Part("a", 10, 500_000));
        var r = await Consolidate.RunAsync(api, store, Opt(1), _ => { }, default);
        Assert.Equal("below-threshold", r.Outcome); Assert.Equal(0, api.Claims); Assert.Empty(store.Objects); Assert.Single(api.Rows);
    }

    [Fact]
    public async Task A_dry_run_reports_and_writes_nothing()
    {
        var api = new FakeApi(); var store = new FakeStore(); api.Put("a", "codes.bin", Part("a", 10, 1_500_000)); var lines = new List<string>();
        var r = await Consolidate.RunAsync(api, store, Opt(1, dry: true), lines.Add, default);
        Assert.Equal("dry-run", r.Outcome); Assert.Equal(0, api.Claims); Assert.Empty(store.Objects); Assert.All(api.Rows, x => Assert.Null(x.Segment)); Assert.Contains("would append 2 row(s)", lines[0]);
    }

    [Fact]
    public async Task The_tail_is_appended_in_insert_order_with_ranges_covered_read_back_and_pruned()
    {
        var api = new FakeApi(); var store = new FakeStore(); var a = Part("a", 7, 1_300_000); var b = Part("b", 3, 400_000);
        api.Put("a", "codes.bin", a); api.Put("b", "codes.bin", b);
        var r = await Consolidate.RunAsync(api, store, Opt(1), _ => { }, default);
        Assert.Equal("done", r.Outcome); Assert.Equal(1, r.Appends); Assert.Equal(["seg-0000"], r.Segments); Assert.Equal(3, r.Pruned);
        Assert.Equal(a.Concat(b).ToArray(), store.Objects["segments/m1/seg-0000.bin"]);
        var man = JsonNode.Parse(store.Objects["segments/m1/seg-0000.json"])!; Assert.Equal(a.Length + b.Length, (int)man["bytes"]!); Assert.Equal(10, (int)man["frames"]!);
        var ups = man["uploads"]!.AsArray(); Assert.Equal(("a", 0, a.Length, 7), ((string)ups[0]!["id"]!, (int)ups[0]!["offset"]!, (int)ups[0]!["bytes"]!, (int)ups[0]!["frames"]!)); Assert.Equal(("b", a.Length, b.Length, 3), ((string)ups[1]!["id"]!, (int)ups[1]!["offset"]!, (int)ups[1]!["bytes"]!, (int)ups[1]!["frames"]!));
        Assert.Empty(api.Rows); Assert.Null(api.LockHolder); Assert.Equal(["rows", "cover", "prune", "release"], api.Calls.Where(c => c != "rows" || true).Distinct().ToArray().Length == 4 ? api.Calls.Distinct().ToArray() : api.Calls.ToArray());
        Assert.True(api.Calls.IndexOf("cover") < api.Calls.IndexOf("prune"));
    }

    [Fact]
    public async Task A_second_run_appends_to_the_open_segment_and_a_segment_that_would_pass_the_cap_is_closed()
    {
        var api = new FakeApi(); var store = new FakeStore(); var a = Part("a", 1, 1_200_000); var b = Part("b", 1, 1_200_000); var c = Part("c", 1, 1_200_000);
        api.Put("a", "codes.bin", a); await Consolidate.RunAsync(api, store, Opt(1, capMb: 3), _ => { }, default);
        api.Put("b", "codes.bin", b); await Consolidate.RunAsync(api, store, Opt(1, capMb: 3), _ => { }, default);
        Assert.Equal(a.Concat(b).ToArray(), store.Objects["segments/m1/seg-0000.bin"]);
        api.Put("c", "codes.bin", c); var lines = new List<string>(); var r = await Consolidate.RunAsync(api, store, Opt(1, capMb: 3), lines.Add, default);
        Assert.Empty(api.Rows); Assert.Null(api.LockHolder); Assert.Equal("release", api.Calls[^1]);
        Assert.Contains(lines, l => l.Contains("seg-0000 is full")); Assert.Equal("seg-0001", (string)JsonNode.Parse(store.Objects["segments/m1/pieces-state.json"])!["open"]!);
    }

    [Fact]
    public async Task The_first_segment_number_follows_the_segments_the_index_already_lists()
    {
        var api = new FakeApi(); var store = new FakeStore(); store.Objects["index/m1.json"] = System.Text.Encoding.UTF8.GetBytes("""{"segments":[{"name":"seg-0000"},{"name":"seg-0001"}]}"""); api.Put("a", "codes.bin", Part("a", 1, 1_100_000));
        var r = await Consolidate.RunAsync(api, store, Opt(1), _ => { }, default); Assert.Equal(["seg-0002"], r.Segments);
    }

    [Fact]
    public async Task A_tail_bigger_than_the_cap_fills_one_segment_then_opens_the_next()
    {
        var api = new FakeApi(); var store = new FakeStore(); for (int i = 0; i < 5; i++) api.Put("u" + i, "codes.bin", Part("u" + i, 1, 1_200_000));
        var r = await Consolidate.RunAsync(api, store, Opt(1, capMb: 3), _ => { }, default);
        Assert.Equal(["seg-0000", "seg-0001", "seg-0002"], r.Segments); Assert.Empty(api.Rows);
        Assert.All(store.Objects.Where(k => k.Key.EndsWith(".bin")), k => Assert.True(k.Value.Length <= 3 << 20));
    }

    [Fact]
    public async Task Another_nodes_lock_means_nothing_happens()
    {
        var api = new FakeApi { LockHolder = "other" }; var store = new FakeStore(); api.Put("a", "codes.bin", Part("a", 1, 1_100_000));
        var r = await Consolidate.RunAsync(api, store, Opt(1), _ => { }, default); Assert.Equal("held", r.Outcome); Assert.Empty(store.Objects); Assert.Equal("other", api.LockHolder);
    }

    [Fact]
    public async Task A_read_back_that_differs_leaves_the_rows_covered_not_pruned_and_releases_the_lock()
    {
        var api = new FakeApi(); var store = new FakeStore { CorruptReads = true }; api.Put("a", "codes.bin", Part("a", 1, 1_100_000));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Consolidate.RunAsync(api, store, Opt(1), _ => { }, default));
        Assert.Contains("read-back", e.Message); Assert.Equal(0, api.Prunes); Assert.NotEmpty(api.Rows); Assert.All(api.Rows, r => Assert.Equal("seg-0000", r.Segment)); Assert.Null(api.LockHolder);
    }

    [Fact]
    public async Task Rows_that_come_back_short_stop_the_run_before_anything_is_written()
    {
        var api = new FakeApi { FailRowsMismatch = true }; var store = new FakeStore(); api.Put("a", "codes.bin", Part("a", 1, 1_100_000));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Consolidate.RunAsync(api, store, Opt(1), _ => { }, default)); Assert.Empty(store.Objects); Assert.All(api.Rows, r => Assert.Null(r.Segment));
    }

    [Fact]
    public async Task A_crash_after_the_segment_put_redoes_the_same_append_without_doubling_it()
    {
        var api = new FakeApi(); var store = new FakeStore(); var a = Part("a", 1, 1_100_000); api.Put("a", "codes.bin", a);
        store.Objects["segments/m1/seg-0000.bin"] = a.ToArray();   // the put happened; the manifest, cover and prune did not
        var r = await Consolidate.RunAsync(api, store, Opt(1), _ => { }, default);
        Assert.Equal(a, store.Objects["segments/m1/seg-0000.bin"]); Assert.Equal("done", r.Outcome); Assert.Empty(api.Rows);
        Assert.Equal(a.Length, (int)JsonNode.Parse(store.Objects["segments/m1/seg-0000.json"])!["bytes"]!);
    }

    [Fact]
    public async Task A_crash_after_the_manifest_before_the_cover_only_covers_the_rows_again()
    {
        var api = new FakeApi(); var store = new FakeStore(); var a = Part("a", 1, 1_100_000); api.Put("a", "codes.bin", a);
        await Consolidate.RunAsync(api, store, Opt(1), _ => { }, default);   // a complete run first, then the same rows come back uncovered (the cover was lost)
        api.Put("a", "codes.bin", a); for (int i = 0; i < api.Rows.Count; i++) api.Rows[i] = api.Rows[i] with { Id = i + 1 };   // ids at or below the manifest's lastRow
        var before = store.Objects["segments/m1/seg-0000.bin"].ToArray(); await Consolidate.RunAsync(api, store, Opt(1), _ => { }, default);
        Assert.Equal(before, store.Objects["segments/m1/seg-0000.bin"]); Assert.Empty(api.Rows);
    }

    [Fact]
    public void The_command_line_reads_threshold_cap_and_dry_run()
    {
        var o = Consolidate.FromArgs(Args.Parse(["consolidate", "--stage-url", "http://x", "--threshold-mb", "10", "--segment-cap-mb", "100", "--dry-run"]));
        Assert.Equal(10L << 20, o.ThresholdBytes); Assert.Equal(100L << 20, o.SegmentCapBytes); Assert.True(o.DryRun);
        Assert.False(Consolidate.FromArgs(Args.Parse(["consolidate", "--stage-url", "http://x"])).DryRun);
    }
}
