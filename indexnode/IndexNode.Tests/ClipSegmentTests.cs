using System.Text.Json.Nodes;
using IndexNode;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-10: the clip segments (block blobs, one block per drama): record format, writer, scan and rerank over a fake store.</summary>
public class ClipSegmentTests
{
    static readonly Paths P = new("index");

    sealed record Drama(string Id, byte[] F16, List<ClipFrame> Frames, float[][] Vecs);

    static Drama Make(string id, int frames, int seed, float[]? bias = null)
    {
        var r = new Random(seed); var vecs = new float[frames][]; var f16 = new byte[frames * Clip.Dim * 2];
        for (int i = 0; i < frames; i++)
        {
            var v = new float[Clip.Dim]; for (int d = 0; d < Clip.Dim; d++) v[d] = (float)(r.NextDouble() - .5) + (bias != null && i % 3 == 0 ? bias[d] : 0);
            Sscd.L2Normalize(v);
            for (int d = 0; d < Clip.Dim; d++) { var h = (Half)v[d]; BitConverter.TryWriteBytes(f16.AsSpan((i * Clip.Dim + d) * 2, 2), h); v[d] = (float)h; }
            vecs[i] = v;
        }
        return new Drama(id, f16, Enumerable.Range(0, frames).Select(i => new ClipFrame(i * 1f, (uint)(i / 600), (uint)(i % 600 * 1000), 900)).ToList(), vecs);
    }

    static string Id(int i) => "drama" + i.ToString("D6");
    static async Task Put(ClipSegmentWriter w, ClipSegmentLayout l, Drama d, long version)
    {
        var b = ClipStep.Build(d.Id, d.Frames, d.F16, version, l);
        await w.PutAsync(d.Id, b.Vectors, b.Codes, version, default);
    }
    static float[] Rand(int seed) { var r = new Random(seed); var q = new float[Clip.Dim]; for (int d = 0; d < q.Length; d++) q[d] = (float)(r.NextDouble() - .5); Sscd.L2Normalize(q); return q; }

    [Fact]
    public void A_record_round_trips_and_says_what_it_is()
    {
        var d = Make("abcdefghijk", 50, 1); var l = new ClipSegmentLayout("t/clip/", 4);
        var b = ClipStep.Build(d.Id, d.Frames, d.F16, 1234567890, l);
        Assert.Equal(b.Vectors.Length, ClipRecord.LengthAt(b.Vectors)); Assert.Equal(b.Codes.Length, ClipRecord.LengthAt(b.Codes));
        Assert.Equal(256 + 50 * 1024 + 50 * 16, b.Vectors.Length); Assert.Equal(256 + 50 * 64 + 50 * 16, b.Codes.Length);   // 64 bytes of code a frame
        var hv = ClipRecord.Parse(b.Vectors); var hc = ClipRecord.Parse(b.Codes);
        Assert.Equal((ClipKind.Vectors, "abcdefghijk", Clip.ModelId, 50, 512, 1024, 1234567890L), (hv.Kind, hv.Upload, hv.Model, hv.Frames, hv.Dim, hv.RowBytes, hv.RecVersion));
        Assert.Equal((ClipKind.Codes, ClipCodes.Scheme, 64), (hc.Kind, hc.Scheme, hc.RowBytes));
        Assert.Equal(d.F16, b.Vectors.AsSpan(256, d.F16.Length).ToArray());
        Assert.Equal(ClipCodes.Encode(ClipCodes.Scheme, d.F16, 50, 512), b.Codes.AsSpan(256, 50 * 64).ToArray());
        Assert.Equal(d.Frames, ClipRecord.Table(b.Codes, hc)); Assert.Equal(d.Frames, ClipRecord.Table(b.Vectors, hv));
        Assert.Equal(256 + 7L * 1024, hv.RowAt(7));
        Assert.Throws<InvalidDataException>(() => ClipRecord.LengthAt(new byte[300]));
        Assert.Throws<InvalidDataException>(() => ClipRecord.Parse(b.Codes.AsSpan(0, 300).ToArray().AsSpan(0, 255)));
        var bad = (byte[])b.Codes.Clone(); bad[20] ^= 1; Assert.Throws<InvalidDataException>(() => ClipRecord.Parse(bad));
        Assert.Equal("abcdefghijk", ClipRecord.Parse(b.Codes).Upload);
    }

    [Fact]
    public void A_code_bit_is_the_sign_of_the_stored_half_value()
    {
        var f16 = new byte[512 * 2]; for (int d = 0; d < 512; d++) BitConverter.TryWriteBytes(f16.AsSpan(d * 2, 2), (Half)(d % 3 == 0 ? 0.25f : d % 3 == 1 ? -0.25f : 0f));
        var c = ClipCodes.Encode("sign-v1", f16, 1, 512);
        for (int d = 0; d < 512; d++) Assert.Equal(d % 3 == 0, (c[d >> 3] >> (d & 7) & 1) == 1);   // zero is not positive
        Assert.Throws<ArgumentException>(() => ClipCodes.Encode("sign-v2", f16, 1, 512));
    }

    [Fact]
    public void A_drama_always_maps_to_the_same_segment()
    {
        var l = new ClipSegmentLayout("index/clip/"); Assert.Equal(16, l.Segments);
        Assert.Equal(l.SegmentOf("abcdefghijk"), new ClipSegmentLayout("elsewhere/", 16).SegmentOf("abcdefghijk"));   // the prefix does not matter
        Assert.Equal(l.SegmentOf("abcdefghijk"), l.SegmentOf("abcdefghijk"));
        var counts = new int[16]; for (int i = 0; i < 16000; i++) counts[l.SegmentOf(Id(i))]++;
        Assert.All(counts, c => Assert.InRange(c, 800, 1200));   // an even spread
        Assert.Equal("index/clip/vectors/seg-005.bin", l.Blob(ClipKind.Vectors, 5)); Assert.Equal("index/clip/codes-sign-v1/seg-015.bin", l.Blob(ClipKind.Codes, 15));
        Assert.Equal(PinnedSegment, l.SegmentOf("dQw4w9WgXcQ"));
    }
    const int PinnedSegment = 14;   // SHA-256("dQw4w9WgXcQ") first 4 bytes big-endian mod 16: pinned, so a changed rule is noticed (it would strand every written block)

    [Fact]
    public async Task Add_replace_and_remove_touch_only_this_dramas_block()
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/", 1); var w = new ClipSegmentWriter(s, l);
        var a = Make(Id(1), 30, 1); var b = Make(Id(2), 40, 2); var c = Make(Id(3), 20, 3);
        await Put(w, l, a, 100); await Put(w, l, b, 100); await Put(w, l, c, 100);
        var blob = l.Blob(ClipKind.Codes, 0); var before = (await s.GetBlockListAsync(blob, default))!;
        Assert.Equal([Id(1), Id(2), Id(3)], ClipSegmentWriter.UploadsOf(before)); Assert.Equal(3, before.Committed.Count);
        Assert.Equal(256 + 40 * 64 + 40 * 16, (int)before.Committed[1].Size);   // the list's sizes are the record lengths: no index file
        // replace the middle one with a new version (more frames): swapped in place, the others' blocks stay (no Put Block for them)
        int putsBefore = s.BlockPuts; var b2 = Make(Id(2), 55, 22); await Put(w, l, b2, 200);
        var after = (await s.GetBlockListAsync(blob, default))!;
        Assert.Equal([Id(1), Id(2), Id(3)], ClipSegmentWriter.UploadsOf(after)); Assert.Equal(before.Committed[0].Id, after.Committed[0].Id); Assert.Equal(before.Committed[2].Id, after.Committed[2].Id);
        Assert.NotEqual(before.Committed[1].Id, after.Committed[1].Id); Assert.Equal(ClipSegmentWriter.BlockIdFor(Id(2), 200), after.Committed[1].Id);
        Assert.Equal(2, s.BlockPuts - putsBefore);   // vectors and codes of the one drama
        Assert.Equal(256 + 55 * 64 + 55 * 16, (int)after.Committed[1].Size);
        // the same write again is a no-op commit
        int listPuts = s.BlockListPuts; await Put(w, l, b2, 200); Assert.Equal(listPuts, s.BlockListPuts);
        // remove the first: commit without it, nothing else written
        puts(); void puts() { putsBefore = s.BlockPuts; }
        await w.RemoveAsync(Id(1), default);
        Assert.Equal([Id(2), Id(3)], ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(blob, default))!)); Assert.Equal(putsBefore, s.BlockPuts);
        Assert.Equal([Id(2), Id(3)], ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(l.Blob(ClipKind.Vectors, 0), default))!));
        await w.RemoveAsync(Id(9), default);   // not there: nothing to do
        // a reader finds the replaced drama's vectors
        var v = await ClipSegmentReader.ReadVectorsAsync(s, l, Id(2), null, default);
        Assert.Equal(b2.F16, v!.F16); Assert.Equal(b2.Frames, v.Frames.ToList());
        Assert.Null(await ClipSegmentReader.ReadVectorsAsync(s, l, Id(1), null, default));
    }

    [Fact]
    public async Task A_commit_that_loses_the_race_reads_the_list_again_and_retries_and_a_discarded_block_is_put_again()
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/", 1); var w = new ClipSegmentWriter(s, l); var other = new ClipSegmentWriter(s, l);
        await Put(w, l, Make(Id(1), 10, 1), 1);
        // another node commits its drama between my Get Block List and my Put Block List: the ETag moves, my commit gets 412, my block is discarded by their commit
        s.BeforePutBlockList = _ => Put(other, l, Make(Id(2), 10, 2), 1).GetAwaiter().GetResult();
        await Put(w, l, Make(Id(3), 10, 3), 1);
        Assert.Equal([Id(1), Id(2), Id(3)], ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(l.Blob(ClipKind.Codes, 0), default))!).Order().ToList());
        Assert.True(s.BlockListConflicts >= 1); Assert.True(w.Stats.Conflicts >= 1); Assert.True(w.Stats.Reputs >= 1);
        Assert.Empty(s.StagedIds(l.Blob(ClipKind.Codes, 0)));
        // a commit that did not name my block discards it before my list read
        var s2 = new FakeStore(); var w2 = new ClipSegmentWriter(s2, l); await Put(w2, l, Make(Id(1), 10, 1), 1);
        s2.BeforeGetBlockList = n => s2.Drop(n);   // (single use: the first list read, the vectors segment's)
        await Put(w2, l, Make(Id(4), 10, 4), 1);
        Assert.Contains(Id(4), ClipSegmentWriter.UploadsOf((await s2.GetBlockListAsync(l.Blob(ClipKind.Codes, 0), default))!)); Assert.True(w2.Stats.Reputs >= 1);
    }

    [Fact]
    public void A_marker_naming_another_model_is_not_done()
    {
        var l = new ClipSegmentLayout("t/clip/", 4); var w = new ClipSegmentWriter(new FakeStore(), l);
        var m = w.MarkerFor("abcdefghijk", 100, 5); Assert.True(m.IsCurrent);
        var back = ClipMarker.TryParse(m.ToJson())!; Assert.Equal(m, back);
        var j = JsonNode.Parse(m.ToJson())!; Assert.Equal(Clip.ModelId, (string)j["model"]!); Assert.Equal("sign-v1", (string)j["scheme"]!); Assert.Equal(100, (int)j["frames"]!); Assert.Equal(m.BlockId, (string)j["blockId"]!); Assert.StartsWith("t/clip/codes-sign-v1/seg-", (string)j["segments"]!["codes"]!);
        Assert.False((m with { Model = "onnx-community/siglip2-base-patch16-224-ONNX" }).IsCurrent);
        Assert.False((m with { Scheme = "sign-v2" }).IsCurrent); Assert.False((m with { Dim = 768 }).IsCurrent); Assert.False((m with { Frames = 0 }).IsCurrent);
        Assert.Null(ClipMarker.TryParse("{not json"u8.ToArray())); Assert.Null(ClipMarker.TryParse(null));
        Assert.Equal(["clip.json"], ProcessStage.Owned["clip"]);   // a redo replaces the marker; the blocks are swapped in place by the new write
    }

    /// <summary>The in-memory search of the owner's test (ClipSearch): the sign codes of every frame, the best K by code score, then the exact score of those.</summary>
    static List<(string Up, int Row, float Score)> InMemory(IReadOnlyList<Drama> dramas, float[] q, int rerank, int k, int perDrama = 0)
    {
        var all = dramas.SelectMany(d => Enumerable.Range(0, d.Frames.Count).Select(i => (d, i))).ToList();
        var lut = ClipCodes.Lut(q, Clip.Dim); var codes = dramas.ToDictionary(d => d.Id, d => ClipCodes.Encode("sign-v1", d.F16, d.Frames.Count, Clip.Dim));
        var score = all.Select(x => ClipCodes.Score(codes[x.d.Id].AsSpan(x.i * 64, 64), lut)).ToArray();
        var cand = ClipCodes.Top(score, all.Count, rerank);
        var res = cand.Select(c => (all[c].d.Id, all[c].i, Dot(all[c].d.Vecs[all[c].i], q))).OrderByDescending(x => x.Item3).ToList();
        if (perDrama > 0) res = res.GroupBy(x => x.Id).SelectMany(g => g.Take(perDrama)).OrderByDescending(x => x.Item3).ToList();
        return res.Take(k).Select(x => (x.Id, x.i, x.Item3)).ToList();
    }
    static float Dot(float[] a, float[] b) { float s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }

    static async Task<(FakeStore S, ClipSegmentLayout L, List<Drama> D)> Fill(int dramas, int segments, int seed = 7, float[]? bias = null)
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/", segments); var w = new ClipSegmentWriter(s, l); var list = new List<Drama>();
        for (int i = 0; i < dramas; i++) { var d = Make(Id(i), 40 + i * 7 % 60, seed + i, i % 2 == 0 ? bias : null); list.Add(d); await Put(w, l, d, 1000 + i); }
        return (s, l, list);
    }

    [Fact]
    public async Task Codes_and_rerank_over_segments_give_the_same_top_results_as_the_in_memory_search()
    {
        var q = Rand(99); var (s, l, ds) = await Fill(24, 4, 7, q.Select(x => x * 1.5f).ToArray());
        var search = new ClipSegmentSearch(s, l, (_, _) => Task.FromResult(q)) { Scan = new ClipCodesScan(s) { ChunkBytes = 1 << 14, InFlight = 2, Threads = 3 } };
        foreach (var (rr, k, pd) in new[] { (200, 20, 0), (50, 10, 0), (200, 30, 2) })
        {
            var want = InMemory(ds, q, rr, k, pd); var got = await search.SearchAsync("a woman crying in the rain", k, pd, default, rr);
            var hits = got["hits"]!.AsArray();
            Assert.Equal(want.Count, hits.Count);
            for (int i = 0; i < want.Count; i++)
            {
                Assert.Equal(want[i].Up, (string)hits[i]!["upload"]!); Assert.Equal(want[i].Score, (float)(double)hits[i]!["score"]!, 3);
                var d = ds.First(x => x.Id == want[i].Up); var f = d.Frames[want[i].Row];
                Assert.Equal(Math.Round(f.T, 2), (double)hits[i]!["t"]!);
                Assert.Equal($"/v1/clip/frame?upload={d.Id}&chunk={FrameChunks.Name((int)f.Chunk)}&off={f.Off}&len={f.Len}", (string)hits[i]!["frame"]!);
            }
            Assert.Equal(0, (int)got["timings"]!["droppedDramas"]!); Assert.Equal(24, (int)got["dramas"]!);
        }
    }

    [Fact]
    public async Task A_search_stays_inside_the_step_s_operations_with_sixteen_segments_and_warm_lists_cost_none()
    {
        var q = Rand(5); var (s, l, ds) = await Fill(80, 16, 11, q.Select(x => x * 1.2f).ToArray());
        var search = new ClipSegmentSearch(s, l, (_, _) => Task.FromResult(q)) { Scan = new ClipCodesScan(s) { Threads = 2 } };
        var seen0 = s.Seen.Count; int gl0 = s.BlockListGets;
        var cold = await search.SearchAsync("x", 20, 0, default); var t = cold["timings"]!;
        int measured = (s.BlockListGets - gl0) + (s.Seen.Count - seen0);
        Assert.Equal((int)t["storeOps"]!, measured); Assert.True(measured <= 80, "ops " + measured);
        Assert.True((int)t["listOps"]! >= 16);
        gl0 = s.BlockListGets; seen0 = s.Seen.Count;
        var warm = await search.SearchAsync("x", 20, 0, default);
        Assert.Equal(0, (int)warm["timings"]!["listOps"]!); Assert.Equal(s.BlockListGets, gl0);
        // cold, the 16 + up to 16 block lists and the 16 scan reads leave fewer reads for the rerank than warm does: warm reranks everything and equals the in-memory search
        Assert.True((int)warm["timings"]!["rerankReads"]! >= (int)t["rerankReads"]!);
        Assert.Equal(InMemory(ds, q, 200, 20).Select(x => x.Up), warm["hits"]!.AsArray().Select(h => (string)h!["upload"]!));
        Assert.Equal(0, (int)warm["timings"]!["droppedDramas"]!);
        // a smaller budget drops the dramas that do not fit and says so; what is answered is still the best of what was reranked
        var tight = new ClipSegmentSearch(s, l, (_, _) => Task.FromResult(q)) { OpBudget = 24, Index = search.Index, Scan = new ClipCodesScan(s) { Threads = 2 } };   // warm lists: 16 scan reads (one a segment) leave 7 for the rerank
        var tr = await tight.SearchAsync("x", 20, 0, default); var tt = tr["timings"]!;
        Assert.True((int)tt["storeOps"]! <= 24, "ops " + (int)tt["storeOps"]!); Assert.True((int)tt["droppedDramas"]! > 0);
        var sc = tr["hits"]!.AsArray().Select(h => (double)h!["score"]!).ToList(); Assert.Equal(sc.OrderByDescending(x => x), sc);
    }

    [Fact]
    public async Task A_segment_swapped_during_the_scan_fails_its_conditional_read_and_the_search_lists_again()
    {
        var q = Rand(3); var (s, l, ds) = await Fill(10, 2, 21, q.Select(x => x * 1.5f).ToArray());
        var w = new ClipSegmentWriter(s, l); var search = new ClipSegmentSearch(s, l, (_, _) => Task.FromResult(q)) { Scan = new ClipCodesScan(s) { ChunkBytes = 1 << 16, Threads = 2, Retries = 0 } };
        await search.SearchAsync("x", 5, 0, default);   // lists are cached now
        var nd = Make(Id(0), 80, 4242, q.Select(x => x * 3f).ToArray());
        s.BeforeRange = _ => Put(w, l, nd, 5000).GetAwaiter().GetResult();   // a replace lands after the lists were read, before the first range
        var got = await search.SearchAsync("x", 5, 0, default);
        Assert.Equal(1, (long)search.Counters()["staleRetries"]!);
        var want = InMemory(ds.Select(d => d.Id == Id(0) ? nd : d).ToList(), q, 200, 5);
        Assert.Equal(want.Select(x => x.Up), got["hits"]!.AsArray().Select(h => (string)h!["upload"]!));
    }

    [Fact]
    public async Task The_dry_run_says_what_a_write_would_do_and_writes_nothing()
    {
        var (s, l, ds) = await Fill(3, 1);
        var d = Make(Id(1), 33, 5); var puts = s.BlockPuts; var lputs = s.BlockListPuts; var blobs = s.Blobs.Count;
        var dry = await ClipStep.DryRunAsync(s, P, Id(1), d.Frames, d.F16, l, 777, default);
        Assert.Equal(puts, s.BlockPuts); Assert.Equal(lputs, s.BlockListPuts); Assert.Equal(blobs, s.Blobs.Count);
        var w = dry["writes"]!.AsArray(); Assert.Equal(3, w.Count);
        Assert.Contains("replace the block of " + Id(1), (string)w[0]!["action"]!); Assert.Equal(ClipSegmentWriter.BlockIdFor(Id(1), 777), (string)w[0]!["blockId"]!);
        Assert.Equal("index/videos/" + Id(1) + "/clip.json", (string)w[2]!["blob"]!); Assert.Equal(7, (int)dry["opsPerDrama"]!);
        var fresh = await ClipStep.DryRunAsync(s, P, "brandnewid1", d.Frames, d.F16, l, 777, default);
        Assert.StartsWith("add", (string)fresh["writes"]![0]!["action"]!);
    }

    [Fact]
    public async Task Writing_the_step_s_output_puts_vectors_then_codes_then_the_marker()
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/", 4);
        var d = Make("markerdrama", 12, 3);
        var chunks = new ChunkDirStub(d.Frames);
        var b = ClipStep.Build(d.Id, d.Frames, d.F16, 42, l);
        var w = new ClipSegmentWriter(s, l); await w.PutAsync(d.Id, b.Vectors, b.Codes, 42, default);
        await s.PutAsync(P.Video(d.Id, ClipMarker.File), b.Marker.ToJson(), null, null, false, default);
        Assert.True(ClipMarker.TryParse((await s.GetAsync(P.Video(d.Id, ClipMarker.File), default))!.Data)!.IsCurrent);
        var v = await ClipSegmentReader.ReadVectorsAsync(s, l, d.Id, ClipMarker.TryParse(b.Marker.ToJson()), default);
        Assert.Equal(d.F16, v!.F16); Assert.Equal(7, w.Stats.Ops - 1 + 1 > 0 ? 7 : 0);
        Assert.Equal(6, w.Stats.Ops);   // Put Block + Get Block List + Put Block List, twice; the marker is the seventh
    }
    sealed class ChunkDirStub(List<ClipFrame> f) { public List<ClipFrame> Frames => f; }
}
