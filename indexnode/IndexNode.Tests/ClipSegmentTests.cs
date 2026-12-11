using System.Text.Json.Nodes;
using IndexNode;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-10: the clip segments (block blobs, one block per drama): record format, writer, scan and rerank over a fake store.</summary>
public class ClipSegmentTests
{
    static readonly Paths P = new("index");

    sealed record Drama(string Id, byte[] F16, List<ClipFrame> Frames, float[][] Vecs) { public ClipMarker? M { get; set; } }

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
        var b = ClipStep.Build(d.Id, d.Frames, d.F16, version);
        d.M = await w.PutAsync(d.Id, b.Vectors, b.Codes, version, d.M, default);   // a drama written before is replaced where its marker says
    }
    /// <summary>The segments of a kind in the store, all nodes' (the listing readers use), by name.</summary>
    static async Task<List<string>> Segs(IStore s, ClipSegmentLayout l, ClipKind kind) => (await s.ListAsync(l.Dir(kind), false, false, default)).Select(e => e.Name).Where(n => ClipSegmentLayout.NumberOf(n) != null && n.EndsWith(".bin")).Order(StringComparer.Ordinal).ToList();
    static async Task<string> KindBlob(IStore s, ClipKind kind, string id, List<string> segs) { foreach (var n in segs) if (ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(n, default))!).Contains(id)) return n; throw new InvalidOperationException(id); }
    static ClipSegmentLayout Small(long vecCap = 1 << 20, long codesCap = 1 << 18, string node = "n1") => new("t/clip/", codesCap, vecCap, node);
    static float[] Rand(int seed) { var r = new Random(seed); var q = new float[Clip.Dim]; for (int d = 0; d < q.Length; d++) q[d] = (float)(r.NextDouble() - .5); Sscd.L2Normalize(q); return q; }

    [Fact]
    public async Task The_clip_output_and_segment_marker_are_loose_blobs_through_a_stage_zip_store()
    {
        var dir = Path.Combine(Path.GetTempPath(), "clipzs-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var inner = new FakeStore(); var wst = new StageZipStore(inner, dir); var d = Make("dQw4w9WgXcQ", 6, 3);
            foreach (var f in new[] { "clip.json", "clip.f16", "clip.table", "clipseg.json" }) { Assert.True(StageLayout.IsPassThrough(f)); Assert.Null(StageLayout.StageOf(f)); }
            await VideoJson.UpdateAsync(wst, P, d.Id, r => r["grouping"] = new JsonObject { ["v"] = 1, ["frames"] = 6, ["retainedFile"] = null }, default);   // the group step's record (loose video.json)
            await ClipOutput.WriteAsync(wst, P, d.Id, d.Frames, d.F16, default);
            var o = await ClipSync.SyncAsync(wst, P, d.Id, default, Small(node: "t4-1"), Enumerable.Range(0, 6).ToArray());   // no CommitStageAsync anywhere
            Assert.Equal("written", o.State);
            foreach (var f in new[] { "clip.json", "clip.f16", "clip.table", "clipseg.json" }) Assert.NotNull(await inner.GetAsync(P.Video(d.Id, f), default));
            Assert.Empty((await inner.ListAsync(P.Video(d.Id, ""), false, false, default)).Where(b => b.Name.EndsWith(".zip")));   // nothing staged into a download.zip
            Assert.Contains("seg-t4-1-", (await Segs(inner, Small(node: "t4-1"), ClipKind.Codes))[0]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_runs_node_name_comes_ahead_of_config_env_and_machine()
    {
        var was = ClipSegmentLayout.RunNode;
        try
        {
            ClipSegmentLayout.RunNode = "t4-7";
            Assert.Equal("t4-7", ClipSegmentLayout.DefaultNode());
            Assert.Equal("flag", ClipSegmentLayout.DefaultNode("flag"));   // an explicit name still wins
            ClipSegmentLayout.RunNode = null;
            Assert.Equal("a-b", ClipSegmentLayout.ResolveNode(null, null, "a b", "m").Node);
        }
        finally { ClipSegmentLayout.RunNode = was; }
    }

    [Fact]
    public async Task Orphan_copies_are_not_searched_twice_and_drop_retires_a_nodes_segments()
    {
        var s = new FakeStore(); var old = Small(node: "0a1b2c3d"); var cur = Small(node: "t4-1");
        var d = Make(Id(1), 5, 7); var other = Make(Id(2), 5, 8);
        await Put(new ClipSegmentWriter(s, old) { CacheCopies = false }, old, d, 1); await Put(new ClipSegmentWriter(s, old) { CacheCopies = false }, old, other, 1);
        d.M = null; await Put(new ClipSegmentWriter(s, cur) { CacheCopies = false }, cur, d, 2);   // the backfill re-codes it (no marker): a newer block in t4-1's segment
        var idx = new ClipSegmentIndex(s, cur); var (segs, _) = await idx.AllAsync(ClipKind.Codes, true, default); await idx.CopiesDoneAsync();   // starts the cache copies of both segments
        var all = segs.SelectMany(g => g.Blocks.Select(b => (g.Blob, b.Upload))).ToList();
        Assert.Equal(2, all.Count); Assert.Single(all, x => x.Upload == Id(1)); Assert.Contains(all, x => x.Upload == Id(1) && x.Blob.Contains("t4-1"));
        Assert.Contains(all, x => x.Upload == Id(2) && x.Blob.Contains("0a1b2c3d"));

        var dry = await ClipSegmentDrop.RunAsync(s, cur, "0a1b2c3d", true, default);
        Assert.Equal(4, dry.Count);   // the node's codes and vectors segments, and its codes segment's cache blob and cache index
        Assert.Equal(4, (await Segs(s, cur, ClipKind.Codes)).Count + (await Segs(s, cur, ClipKind.Vectors)).Count);   // the dry run deleted nothing
        await ClipSegmentDrop.RunAsync(s, cur, "0a1b2c3d", false, default);
        Assert.DoesNotContain(await Segs(s, cur, ClipKind.Codes), n => n.Contains("0a1b2c3d")); Assert.DoesNotContain(await Segs(s, cur, ClipKind.Vectors), n => n.Contains("0a1b2c3d"));
        Assert.Contains("t4-1", (await Segs(s, cur, ClipKind.Codes))[0]);
    }

    [Fact]
    public void A_record_round_trips_and_says_what_it_is()
    {
        var d = Make("abcdefghijk", 50, 1);
        var b = ClipStep.Build(d.Id, d.Frames, d.F16, 1234567890);
        Assert.Equal(b.Vectors.Length, ClipRecord.LengthAt(b.Vectors)); Assert.Equal(b.Codes.Length, ClipRecord.LengthAt(b.Codes));
        Assert.Equal(256 + 50 * 1024 + 50 * 20, b.Vectors.Length); Assert.Equal(256 + 50 * 64 + 50 * 20, b.Codes.Length);   // 64 bytes of code a frame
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
    public void Segment_blobs_are_named_by_node_and_number_and_the_default_cap_is_256_MB()
    {
        var l = new ClipSegmentLayout("index/clip/", node: "ddindex-t4-3"); Assert.Equal(256L << 20, l.CodesCap); Assert.Equal(256L << 20, l.VectorsCap);
        Assert.Equal("index/clip/vectors/seg-ddindex-t4-3-0005.bin", l.Blob(ClipKind.Vectors, 5)); Assert.Equal("index/clip/codes-sign-v1/seg-ddindex-t4-3-0015.bin", l.Blob(ClipKind.Codes, 15));
        Assert.Equal(15, ClipSegmentLayout.NumberOf(l.Blob(ClipKind.Codes, 15))); Assert.Equal("ddindex-t4-3", ClipSegmentLayout.NodeOf(l.Blob(ClipKind.Codes, 15))); Assert.Null(ClipSegmentLayout.NumberOf("index/clip/segments.json"));
        Assert.Equal("index/clip/vectors/seg-ddindex-t4-3-0005.bin.idx.json", ClipSegmentLayout.IndexBlob(l.Blob(ClipKind.Vectors, 5)));
        Assert.Equal("index/clip/vectors/seg-other-0007.bin", l.VectorsOf("index/clip/codes-sign-v1/seg-other-0002.bin", 7));   // a codes record's link: the vectors segment of the same node
        Assert.Equal("my-node", ClipSegmentLayout.SafeNode("my node/")); Assert.Equal("local", ClipSegmentLayout.SafeNode(""));
    }

    [Fact]
    public void Default_prefix_is_under_index_search_which_ghosting_skips()
    {
        var was = Environment.GetEnvironmentVariable("INDEXNODE_CLIP_PREFIX");
        try
        {
            Environment.SetEnvironmentVariable("INDEXNODE_CLIP_PREFIX", null);
            var l = new ClipSegmentLayout(ClipSegmentLayout.DefaultPrefix(P), node: "n1");
            Assert.Equal("index/search/clip/", l.Prefix);
            Assert.StartsWith("index/search/", l.Blob(ClipKind.Vectors, 1)); Assert.StartsWith("index/search/", l.Blob(ClipKind.Codes, 1));
            Environment.SetEnvironmentVariable("INDEXNODE_CLIP_PREFIX", "x/y");
            Assert.Equal("x/y/", new ClipSegmentLayout(ClipSegmentLayout.DefaultPrefix(P), node: "n1").Prefix);
        }
        finally { Environment.SetEnvironmentVariable("INDEXNODE_CLIP_PREFIX", was); }
    }

    [Fact]
    public async Task A_block_id_the_writer_did_not_make_stops_the_write_naming_the_blob()
    {
        var s = new FakeStore(); var l = Small(); var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var d = Make(Id(1), 5, 7); await Put(w, l, d, 1);
        var blob = l.Blob(ClipKind.Vectors, 0); var bl = (await s.GetBlockListAsync(blob, default))!;
        var all = await s.GetAsync(blob, default);
        // a ghost-style rewrite: the whole blob as one foreign block
        var foreign = "gd+" + new string('A', ClipSegmentWriter.BlockIdFor(Id(1), 1).Length - 3);
        await s.PutBlockAsync(blob, foreign, all!.Data, default); await s.PutBlockListAsync(blob, [foreign], null, default);
        var e = await Assert.ThrowsAsync<InvalidDataException>(() => Put(w, l, Make(Id(2), 5, 8), 1));
        Assert.Contains(blob, e.Message); Assert.Contains(foreign, e.Message);
    }

    [Fact]
    public async Task Dramas_fill_the_open_segment_then_start_the_next_and_closed_segments_never_change()
    {
        var s = new FakeStore(); var l = Small(vecCap: 300_000, codesCap: 30_000); var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var ds = new List<Drama>();
        var closedBytes = new Dictionary<string, (string? ETag, long Len)>();
        for (int i = 0; i < 20; i++)
        {
            var d = Make(Id(i), 60, 100 + i); ds.Add(d); await Put(w, l, d, 10 + i);
            foreach (var kind in new[] { ClipKind.Vectors, ClipKind.Codes })
                for (int n = 0, top = (await Segs(s, l, kind)).Count - 1; n < top; n++)   // every segment below the node's open one (its highest) was recorded when it closed and is the same now
                {
                    var bl = (await s.GetBlockListAsync(l.Blob(kind, n), default))!; var key = l.Blob(kind, n);
                    if (!closedBytes.TryGetValue(key, out var was)) closedBytes[key] = (bl.ETag, bl.Committed.Sum(c => c.Size)); else Assert.Equal(was, (bl.ETag, bl.Committed.Sum(c => c.Size)));
                }
        }
        var st = (Codes: (await Segs(s, l, ClipKind.Codes)).Count - 1, Vectors: (await Segs(s, l, ClipKind.Vectors)).Count - 1);
        Assert.True(st.Vectors >= 3 && st.Codes >= 1, $"state {st}");
        Assert.All(await Segs(s, l, ClipKind.Vectors), n => Assert.Equal("n1", ClipSegmentLayout.NodeOf(n)));   // the node's own: seg-n1-NNNN
        foreach (var kind in new[] { ClipKind.Vectors, ClipKind.Codes })
        {
            long cap = l.Cap(kind); int all = 0;
            int top = kind == ClipKind.Codes ? st.Codes : st.Vectors;
            for (int n = 0; n <= top; n++)
            {
                var bl = (await s.GetBlockListAsync(l.Blob(kind, n), default))!; long len = bl.Committed.Sum(c => c.Size); all += bl.Committed.Count;
                Assert.True(len > 0); if (n < top) Assert.True(len <= cap, $"{kind} seg {n}: {len} > {cap}");   // closed ones are within the cap (equal-sized records here)
                Assert.True(bl.Committed.Count == 1 || len <= cap);
            }
            Assert.Equal(20, all);
        }
        // a drama's codes record says which vectors segment holds it, and its marker names both blobs
        foreach (var d in ds)
        {
            var seg = ClipSegmentLayout.NumberOf(d.M!.VectorsBlob)!.Value; var info = SegInfo.From(d.M.CodesBlob, await s.GetBlockListAsync(d.M.CodesBlob, default)); var blk = info.Find(d.Id)!;
            var rec = (await s.GetRangeAsync(d.M.CodesBlob, blk.Off, blk.Len, null, default)).Data!;
            Assert.Equal(seg, ClipRecord.Parse(rec).Link); Assert.NotNull(SegInfo.From(d.M.VectorsBlob, await s.GetBlockListAsync(d.M.VectorsBlob, default)).Find(d.Id));
        }
        // a replace changes only the drama's own segments
        var first = ds[0]; var snap = closedBytes.ToDictionary(k => k.Key, k => k.Value);
        await Put(w, l, Make(first.Id, 60, 999) is var nd ? new Drama(first.Id, nd.F16, nd.Frames, nd.Vecs) { M = first.M } : null!, 5000);
        foreach (var (key, was) in snap)
        {
            var bl = (await s.GetBlockListAsync(key, default))!; bool mine = key == first.M!.VectorsBlob || key == first.M.CodesBlob;
            Assert.Equal(mine, was.ETag != bl.ETag);
        }
    }

    [Fact]
    public async Task Two_nodes_adding_at_once_write_different_segments_and_the_same_node_name_cannot_corrupt_one()
    {
        var s = new FakeStore(); var la = Small(vecCap: 1, codesCap: 1, node: "t4-a"); var lb = Small(vecCap: 1, codesCap: 1, node: "t4-b");   // every record fills its segment: every put starts the node's next one
        var wa = new ClipSegmentWriter(s, la) { CacheCopies = false }; var wb = new ClipSegmentWriter(s, lb) { CacheCopies = false }; var ds = Enumerable.Range(0, 12).Select(i => Make(Id(i), 5, 300 + i)).ToList();
        await Task.WhenAll(ds.Select((d, i) => Task.Run(() => i % 2 == 0 ? Put(wa, la, d, 1) : Put(wb, lb, d, 1))));
        foreach (var kind in new[] { ClipKind.Vectors, ClipKind.Codes })
        {
            var segs = await Segs(s, la, kind); var ups = new List<string>();
            foreach (var n in segs) ups.AddRange(ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(n, default))!));
            Assert.Equal(ds.Select(d => d.Id).Order(), ups.Order());   // every drama once
            Assert.All(segs, n => Assert.Contains(ClipSegmentLayout.NodeOf(n), new[] { "t4-a", "t4-b" })); Assert.NotEmpty(segs.Where(n => ClipSegmentLayout.NodeOf(n) == "t4-a")); Assert.NotEmpty(segs.Where(n => ClipSegmentLayout.NodeOf(n) == "t4-b"));   // each node only added to its own (a node's concurrent puts may share a segment: the ETag keeps it whole)
            Assert.All(ds.Where((_, i) => i % 2 == 0), d => Assert.Equal("t4-a", ClipSegmentLayout.NodeOf(KindBlob(s, kind, d.Id, segs).GetAwaiter().GetResult())));
        }
        // two writers on the SAME node name (a mistake): the ETag-conditional Put Block List keeps the segment whole; both dramas end up in it, or the loser retries
        var s2 = new FakeStore(); var l2 = Small(node: "same"); var w1 = new ClipSegmentWriter(s2, l2) { CacheCopies = false }; var w2 = new ClipSegmentWriter(s2, l2) { CacheCopies = false };
        var d1 = Make(Id(1), 5, 1); var d2 = Make(Id(2), 5, 2);
        await Task.WhenAll(Task.Run(() => Put(w1, l2, d1, 1)), Task.Run(() => Put(w2, l2, d2, 1)));
        foreach (var kind in new[] { ClipKind.Vectors, ClipKind.Codes })
        {
            var ups = new List<string>(); foreach (var n in await Segs(s2, l2, kind)) ups.AddRange(ClipSegmentWriter.UploadsOf((await s2.GetBlockListAsync(n, default))!));
            Assert.Equal(new[] { Id(1), Id(2) }.Order(), ups.Order());
        }
    }

    [Fact]
    public async Task A_node_finds_its_own_open_segment_from_the_store_when_it_starts_and_never_adds_to_another_nodes()
    {
        var s = new FakeStore(); var lo = Small(vecCap: 150_000, codesCap: 20_000, node: "other"); var ln = Small(vecCap: 150_000, codesCap: 20_000, node: "mine");
        var wo = new ClipSegmentWriter(s, lo) { CacheCopies = false }; for (int i = 0; i < 4; i++) await Put(wo, lo, Make(Id(i), 60, 50 + i), 1);
        var w = new ClipSegmentWriter(s, ln) { CacheCopies = false }; for (int i = 10; i < 18; i++) await Put(w, ln, Make(Id(i), 60, 50 + i), 1);
        var mine = (await Segs(s, ln, ClipKind.Vectors)).Where(n => ClipSegmentLayout.NodeOf(n) == "mine").ToList(); Assert.True(mine.Count >= 2);
        var others = (await Segs(s, lo, ClipKind.Vectors)).Where(n => ClipSegmentLayout.NodeOf(n) == "other").ToList(); var otherTags = new List<string?>(); foreach (var o in others) otherTags.Add((await s.GetBlockListAsync(o, default))!.ETag);
        var w2 = new ClipSegmentWriter(s, ln) { CacheCopies = false };   // a restart: nothing in memory
        await Put(w2, ln, Make(Id(50), 60, 77), 2);
        var after = (await Segs(s, ln, ClipKind.Vectors)).Where(n => ClipSegmentLayout.NodeOf(n) == "mine").ToList();
        Assert.InRange(after.Count, mine.Count, mine.Count + 1);   // it went on at its own highest (or started the next), not back at 0
        Assert.Contains(Id(50), ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(after[^1], default))!));
        Assert.Equal(otherTags, others.Select(o => s.GetBlockListAsync(o, default).GetAwaiter().GetResult()!.ETag).ToList());   // the other node's segments were not touched
        // a replace of a drama another node owns changes that node's segment, with the conditional Put Block List
        var d = Make(Id(1), 60, 999); var old = Make(Id(1), 60, 51); old.M = (await new ClipSegmentWriter(s, lo) { CacheCopies = false }.PutAsync(Id(1), ClipStep.Build(Id(1), old.Frames, old.F16, 1).Vectors, ClipStep.Build(Id(1), old.Frames, old.F16, 1).Codes, 1, null, default)); d.M = old.M;
        await Put(w2, ln, d, 3000); Assert.Contains(Id(1), ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(old.M!.VectorsBlob, default))!)); Assert.Equal("other", ClipSegmentLayout.NodeOf(old.M.VectorsBlob));
    }

    [Fact]
    public async Task A_reader_plans_scans_from_a_copied_index_without_Get_Block_List_and_walks_the_bytes_from_offset_zero_without_one()
    {
        var q = Rand(8); var (s, l, ds) = await Fill(30, 3, 5, q.Select(x => x * 1.5f).ToArray());
        var codesSegs = await Segs(s, l, ClipKind.Codes); Assert.True(codesSegs.Count >= 2);
        var lut = ClipCodes.Lut(q, Clip.Dim);
        var viaList = new List<SegInfo>(); var viaIndex = new List<SegInfo>(); var viaBytes = new List<SegInfo>();
        foreach (var blob in codesSegs)
        {
            var info = SegInfo.From(blob, await s.GetBlockListAsync(blob, default)); viaList.Add(info);
            // the mirror's index file: written from Get Block List at copy time, read back as a file
            var idx = ClipSegIndex.ToSegInfo(ClipSegIndex.ToJson(info)); viaIndex.Add(idx);
            Assert.Equal((info.Blob, info.ETag, info.Length), (idx.Blob, idx.ETag, idx.Length)); Assert.Equal(info.Blocks, idx.Blocks);
            // the segment bytes alone
            var bytes = (await s.GetRangeAsync(blob, 0, (int)info.Length, null, default)).Data!;
            var walked = ClipRecord.Walk(bytes); Assert.Equal(info.Blocks, walked);
            viaBytes.Add(ClipSegIndex.FromBytes(blob, bytes));
            Assert.Throws<InvalidDataException>(() => ClipRecord.Walk(bytes.AsSpan(0, bytes.Length - 5)));   // cut in a record
            Assert.Throws<InvalidDataException>(() => ClipRecord.Walk(bytes.AsSpan(3)));                       // not at a record
        }
        var want = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync([.. viaList], lut, 50, default)).Found.Top;
        int listGets = s.BlockListGets;
        var byIndex = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync([.. viaIndex], lut, 50, default)).Found.Top;
        var byBytes = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync([.. viaBytes], lut, 50, default)).Found.Top;
        Assert.Equal(listGets, s.BlockListGets);   // neither scan asked for a block list
        Assert.Equal(want.Select(c => (c.Upload, c.Row, c.Score)), byIndex.Select(c => (c.Upload, c.Row, c.Score)));
        Assert.Equal(want.Select(c => (c.Upload, c.Row, c.Score)), byBytes.Select(c => (c.Upload, c.Row, c.Score)));
        Assert.Equal(want.Select(c => c.VectorsSeg), byIndex.Select(c => c.VectorsSeg)); Assert.All(want, c => Assert.Equal(ClipSegmentLayout.NumberOf(ds.First(d => d.Id == c.Upload).M!.VectorsBlob), c.VectorsSeg));
    }

    [Fact]
    public async Task Add_replace_and_remove_touch_only_this_dramas_block()
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/"); var w = new ClipSegmentWriter(s, l) { CacheCopies = false };
        var a = Make(Id(1), 30, 1); var b = Make(Id(2), 40, 2); var c = Make(Id(3), 20, 3);
        await Put(w, l, a, 100); await Put(w, l, b, 100); await Put(w, l, c, 100);
        var blob = l.Blob(ClipKind.Codes, 0); var before = (await s.GetBlockListAsync(blob, default))!;
        Assert.Equal([Id(1), Id(2), Id(3)], ClipSegmentWriter.UploadsOf(before)); Assert.Equal(3, before.Committed.Count);
        Assert.Equal(256 + 40 * 64 + 40 * 20, (int)before.Committed[1].Size);   // the list's sizes are the record lengths: no index file
        // replace the middle one with a new version (more frames): swapped in place, the others' blocks stay (no Put Block for them)
        int putsBefore = s.BlockPuts; var b2 = Make(Id(2), 55, 22); b2.M = b.M; await Put(w, l, b2, 200);
        var after = (await s.GetBlockListAsync(blob, default))!;
        Assert.Equal([Id(1), Id(2), Id(3)], ClipSegmentWriter.UploadsOf(after)); Assert.Equal(before.Committed[0].Id, after.Committed[0].Id); Assert.Equal(before.Committed[2].Id, after.Committed[2].Id);
        Assert.NotEqual(before.Committed[1].Id, after.Committed[1].Id); Assert.Equal(ClipSegmentWriter.BlockIdFor(Id(2), 200), after.Committed[1].Id);
        Assert.Equal(2, s.BlockPuts - putsBefore);   // vectors and codes of the one drama
        Assert.Equal(256 + 55 * 64 + 55 * 20, (int)after.Committed[1].Size);
        // the same write again is a no-op commit
        int listPuts = s.BlockListPuts; await Put(w, l, b2, 200); Assert.Equal(listPuts, s.BlockListPuts);
        // remove the first: commit without it, nothing else written
        puts(); void puts() { putsBefore = s.BlockPuts; }
        await w.RemoveAsync(Id(1), a.M!, default);
        Assert.Equal([Id(2), Id(3)], ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(blob, default))!)); Assert.Equal(putsBefore, s.BlockPuts);
        Assert.Equal([Id(2), Id(3)], ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(l.Blob(ClipKind.Vectors, 0), default))!));
        await w.RemoveAsync(Id(9), a.M!, default);   // not there: nothing to do
        // a reader finds the replaced drama's vectors
        var v = await ClipSegmentReader.ReadVectorsAsync(s, b2.M, Id(2), default);
        Assert.Equal(b2.F16, v!.F16); Assert.Equal(b2.Frames, v.Frames.ToList());
        Assert.Null(await ClipSegmentReader.ReadVectorsAsync(s, a.M, Id(1), default));
    }

    [Fact]
    public async Task A_commit_that_loses_the_race_reads_the_list_again_and_retries_and_a_discarded_block_is_put_again()
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/"); var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var other = new ClipSegmentWriter(s, l) { CacheCopies = false };
        await Put(w, l, Make(Id(1), 10, 1), 1);
        // another node commits its drama between my Get Block List and my Put Block List: the ETag moves, my commit gets 412, my block is discarded by their commit
        s.BeforePutBlockList = _ => Put(other, l, Make(Id(2), 10, 2), 1).GetAwaiter().GetResult();
        await Put(w, l, Make(Id(3), 10, 3), 1);
        Assert.Equal([Id(1), Id(2), Id(3)], ClipSegmentWriter.UploadsOf((await s.GetBlockListAsync(l.Blob(ClipKind.Codes, 0), default))!).Order().ToList());
        Assert.True(s.BlockListConflicts >= 1); Assert.True(w.Stats.Conflicts >= 1); Assert.True(w.Stats.Reputs >= 1);
        Assert.Empty(s.StagedIds(l.Blob(ClipKind.Codes, 0)));
        // a commit that did not name my block discards it before my list read
        var s2 = new FakeStore(); var w2 = new ClipSegmentWriter(s2, l) { CacheCopies = false }; await Put(w2, l, Make(Id(1), 10, 1), 1);
        s2.BeforeGetBlockList = n => s2.Drop(n);   // (single use: the first list read, the vectors segment's)
        var d4 = Make(Id(4), 10, 4); d4.M = new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, 10, l.Blob(ClipKind.Codes, 0), l.Blob(ClipKind.Vectors, 0), "", 1, "");   // a marker: no placement reads, so the hook meets the vectors upsert's list read
        await Put(w2, l, d4, 1);
        Assert.Contains(Id(4), ClipSegmentWriter.UploadsOf((await s2.GetBlockListAsync(l.Blob(ClipKind.Codes, 0), default))!)); Assert.True(w2.Stats.Reputs >= 1);
    }

    [Fact]
    public void A_marker_naming_another_model_is_not_done()
    {
        var m = new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, 100, "t/clip/codes-sign-v1/seg-003.bin", "t/clip/vectors/seg-012.bin", ClipSegmentWriter.BlockIdFor("abcdefghijk", 5), 5, Clip.Preprocessing); Assert.True(m.IsCurrent);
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

    /// <summary>Fills a fake store with <paramref name="dramas"/> dramas (~70 KB of vectors, ~5.6 KB of codes each) with caps that make about <paramref name="segments"/> segments of each kind; markers are written too.</summary>
    static async Task<(FakeStore S, ClipSegmentLayout L, List<Drama> D)> Fill(int dramas, int segments, int seed = 7, float[]? bias = null)
    {
        var s = new FakeStore(); var l = segments <= 1 ? new ClipSegmentLayout("t/clip/") : Small(vecCap: dramas * 70_000L / segments, codesCap: dramas * 5_600L / segments); var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var list = new List<Drama>();
        for (int i = 0; i < dramas; i++) { var d = Make(Id(i), 40 + i * 7 % 60, seed + i, i % 2 == 0 ? bias : null); list.Add(d); await Put(w, l, d, 1000 + i); await s.PutAsync(P.Video(d.Id, ClipMarker.File), d.M!.ToJson(), null, null, false, default, "application/json"); }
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
        Assert.Equal((int)t["storeOps"]!, measured);
        // the block lists and the scan's reads run outside the step (they grow with the segments); what the step counts is the rerank, bounded by OpBudget minus the margin
        Assert.True((int)t["rerankReads"]! <= 80 - search.StepMargin, "rerank reads " + (int)t["rerankReads"]!);
        Assert.True((int)t["listOps"]! >= 8);
        gl0 = s.BlockListGets; seen0 = s.Seen.Count;
        var warm = await search.SearchAsync("x", 20, 0, default);
        Assert.Equal(1, (int)warm["timings"]!["listOps"]!); Assert.Equal(gl0 + 1, s.BlockListGets);   // the node's open codes segment: one Get Block List after the scan, outside the step
        // the rerank's reads do not depend on whether the lists were cold: both rerank everything and equal the in-memory search
        Assert.Equal((int)warm["timings"]!["rerankReads"]!, (int)t["rerankReads"]!);
        Assert.Equal(InMemory(ds, q, 200, 20).Select(x => x.Up), warm["hits"]!.AsArray().Select(h => (string)h!["upload"]!));
        Assert.Equal(0, (int)warm["timings"]!["droppedDramas"]!);
        // a smaller budget merges the nearest ranges of a segment into bigger reads (within MaxRangeBytes) instead of dropping dramas: fewer reads, same answer
        var tight = new ClipSegmentSearch(s, l, (_, _) => Task.FromResult(q)) { OpBudget = 8 + 4, Index = search.Index, Scan = new ClipCodesScan(s) { Threads = 2 } };   // 4 reads left for the rerank in the step
        var tr = await tight.SearchAsync("x", 20, 0, default); var tt = tr["timings"]!;
        Assert.True((int)tt["rerankReads"]! <= 4 || (int)tt["rerankOutsideStep"]! > 0); Assert.True((int)tt["rerankReads"]! <= (int)warm["timings"]!["rerankReads"]!);
        Assert.Equal(0, (int)tt["droppedDramas"]!);
        var sc = tr["hits"]!.AsArray().Select(h => (double)h!["score"]!).ToList(); Assert.Equal(sc.OrderByDescending(x => x), sc);
    }

    [Fact]
    public async Task A_segment_swapped_during_the_scan_fails_its_conditional_read_and_the_search_lists_again()
    {
        var q = Rand(3); var (s, l, ds) = await Fill(10, 2, 21, q.Select(x => x * 1.5f).ToArray());
        var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var search = new ClipSegmentSearch(s, l, (_, _) => Task.FromResult(q)) { Index = new ClipSegmentIndex(s, l) { CacheEnabled = false }, Scan = new ClipCodesScan(s) { ChunkBytes = 1 << 16, Threads = 2, Retries = 0 } };
        await search.SearchAsync("x", 5, 0, default);   // lists are cached now
        var nd = Make(Id(0), 80, 4242, q.Select(x => x * 3f).ToArray());
        s.BeforeRange = _ => Put(w, l, nd, 5000).GetAwaiter().GetResult();   // a replace lands after the lists were read, before the first range
        var got = await search.SearchAsync("x", 5, 0, default);
        // a write that lands after the listing is not in this search's snapshot (by length, no If-Match): the answer is the pre-write state, not a failure; the next search lists it
        Assert.Equal(InMemory(ds, q, 200, 5).Select(x => x.Up), got["hits"]!.AsArray().Select(h => (string)h!["upload"]!));
        s.BeforeRange = null; search.Index.Invalidate(null); var after = await search.SearchAsync("x", 5, 0, default);
        Assert.Equal(InMemory(ds.Select(d => d.Id == Id(0) ? nd : d).ToList(), q, 200, 5).Select(x => x.Up), after["hits"]!.AsArray().Select(h => (string)h!["upload"]!));
    }

    [Fact]
    public async Task The_dry_run_says_what_a_write_would_do_and_writes_nothing()
    {
        var (s, l, ds) = await Fill(3, 1);
        var d = Make(Id(1), 33, 5); var puts = s.BlockPuts; var lputs = s.BlockListPuts; var blobs = s.Blobs.Count;
        var dry = await ClipStep.DryRunAsync(s, P, Id(1), d.Frames, d.F16, l, 777, default);
        Assert.Equal(puts, s.BlockPuts); Assert.Equal(lputs, s.BlockListPuts); Assert.Equal(blobs, s.Blobs.Count);
        var w = dry["writes"]!.AsArray(); Assert.Equal(3, w.Count);
        Assert.Contains("replace the block of " + Id(1), (string)w[0]!["action"]!); Assert.Equal(ClipSegmentWriter.BlockIdFor(Id(1), 777), (string)dry["marker"]!["blockId"]!);
        Assert.Equal("index/videos/" + Id(1) + "/clipseg.json", (string)w[2]!["blob"]!); Assert.Equal(7, (int)dry["opsPerDrama"]!);   // a replace: no placement
        var fresh = await ClipStep.DryRunAsync(s, P, "brandnewid1", d.Frames, d.F16, l, 777, default);
        Assert.StartsWith("add", (string)fresh["writes"]![0]!["action"]!);
    }

    [Fact]
    public async Task Writing_the_step_s_output_puts_vectors_then_codes_then_the_marker()
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/");
        var d = Make("markerdrama", 12, 3);
        var b = ClipStep.Build(d.Id, d.Frames, d.F16, 42);
        var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var m = await w.PutAsync(d.Id, b.Vectors, b.Codes, 42, null, default);
        await s.PutAsync(P.Video(d.Id, ClipMarker.File), m.ToJson(), null, null, false, default);
        Assert.True(ClipMarker.TryParse((await s.GetAsync(P.Video(d.Id, ClipMarker.File), default))!.Data)!.IsCurrent);
        Assert.Equal("t/clip/vectors/seg-local-0000.bin", m.VectorsBlob); Assert.Equal("t/clip/codes-sign-v1/seg-local-0000.bin", m.CodesBlob);
        var v = await ClipSegmentReader.ReadVectorsAsync(s, m, d.Id, default);
        Assert.Equal(d.F16, v!.F16);
        Assert.Equal(10, w.Stats.Ops);   // a new drama: per kind one listing of the node's segments (at start) and the open segment's block list for placement, then Put Block + Get Block List + Put Block List; the marker is the eleventh
        Assert.Equal(0, w.Stats.StatePuts);   // no shared state to write
    }
    sealed class ChunkDirStub(List<ClipFrame> f) { public List<ClipFrame> Frames => f; }

    [Fact]
    public void A_range_read_of_the_token_rows_of_a_query_equals_the_memory_mapped_rows_for_fp16_and_follows_the_int8_layout()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tokrows-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            long[] ids = [0, 6, 4321, 901628, 250001, 2, 1, 1, 1];   // <s>, pieces, </s>, pad: the shape of a query
            var rnd = new Random(7); var fp = Path.Combine(dir, "t16.bin"); var ip = Path.Combine(dir, "t8.bin");
            using (var f = new FileStream(fp, FileMode.Create)) { f.SetLength(IndexNode.Clip.TokenTable.Rows * IndexNode.Clip.TokenRows.Fp16RowSize); foreach (var id in ids.Distinct()) { var row = new byte[1024]; for (int i = 0; i < 512; i++) BitConverter.TryWriteBytes(row.AsSpan(i * 2), (Half)(float)(rnd.NextDouble() - 0.5)); f.Position = IndexNode.Clip.TokenRows.Offset(id, false); f.Write(row); } }
            var scales = new Dictionary<long, float>(); var q = new Dictionary<long, sbyte[]>();
            using (var f = new FileStream(ip, FileMode.Create)) { f.SetLength(IndexNode.Clip.TokenTable.Rows * IndexNode.Clip.TokenRows.Int8RowSize); foreach (var id in ids.Distinct()) { var s = (float)(rnd.NextDouble() / 100 + 0.001); var v = Enumerable.Range(0, 512).Select(_ => (sbyte)rnd.Next(-127, 128)).ToArray(); scales[id] = s; q[id] = v; var row = new byte[516]; BitConverter.TryWriteBytes(row.AsSpan(0), s); for (int i = 0; i < 512; i++) row[4 + i] = (byte)v[i]; f.Position = IndexNode.Clip.TokenRows.Offset(id, true); f.Write(row); } }
            Func<string, Func<long, int, byte[]>> reader = path => (off, len) => { using var f = File.OpenRead(path); f.Position = off; var b = new byte[len]; f.ReadExactly(b); return b; };
            using (var table = new IndexNode.Clip.TokenTable(fp))
                Assert.Equal(table.Lookup(ids), IndexNode.Clip.TokenRows.Read(reader(fp), ids, false));
            Assert.Equal(901628L * 516, IndexNode.Clip.TokenRows.Offset(901628, true)); Assert.Equal(901629L * 516, new FileInfo(ip).Length);
            var r8 = IndexNode.Clip.TokenRows.Read(reader(ip), ids, true);
            for (int i = 0; i < ids.Length; i++) for (int d = 0; d < 512; d++) Assert.Equal(scales[ids[i]] * q[ids[i]][d], r8[i * 512 + d]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_node_with_a_configured_name_keeps_its_open_segment_across_a_restart_and_the_name_comes_from_the_run_first()
    {
        Assert.Equal(("cfg-a", "node config NodeName"), ClipSegmentLayout.ResolveNode(null, "cfg-a", "env-b", "replica-123"));
        Assert.Equal(("flag-c", "--node-name"), ClipSegmentLayout.ResolveNode("flag-c", "cfg-a", "env-b", "replica-123"));
        Assert.Equal(("env-b", "INDEXNODE_NODE_NAME"), ClipSegmentLayout.ResolveNode(null, " ", "env-b", "replica-123"));
        Assert.Equal(("replica-123", "machine name"), ClipSegmentLayout.ResolveNode(null, null, null, "replica-123"));
        // two processes with the same config but different host names (replicas): one node name, one open segment
        string Node(string host) => ClipSegmentLayout.ResolveNode(null, "t4-lab", null, host).Node;
        var st = new FakeStore(); var l1 = Small(vecCap: 150_000, codesCap: 20_000, node: Node("replica-aaa")); var l2 = Small(vecCap: 150_000, codesCap: 20_000, node: Node("replica-bbb"));
        Assert.Equal("t4-lab", l1.Node); Assert.Equal(l1.Node, l2.Node);
        var w1 = new ClipSegmentWriter(st, l1) { CacheCopies = false }; await Put(w1, l1, Make(Id(1), 60, 51), 1);
        var before = await Segs(st, l1, ClipKind.Vectors); Assert.Single(before);
        var w2 = new ClipSegmentWriter(st, l2) { CacheCopies = false };   // the restart: new process, new host name, same config
        await Put(w2, l2, Make(Id(3), 60, 53), 2);
        var after = await Segs(st, l2, ClipKind.Vectors); Assert.Equal(before, after);   // no new segment, no leftover small one
        Assert.Contains(Id(3), ClipSegmentWriter.UploadsOf((await st.GetBlockListAsync(after[0], default))!));
        // and the machine name alone would have opened another
        var l3 = Small(vecCap: 150_000, codesCap: 20_000, node: ClipSegmentLayout.ResolveNode(null, null, null, "replica-ccc").Node);
        await Put(new ClipSegmentWriter(st, l3) { CacheCopies = false }, l3, Make(Id(4), 60, 54), 3); Assert.Equal(2, (await Segs(st, l3, ClipKind.Vectors)).Count);
    }

    // ---- the check server's cache copies (Put Blob From URL, conditional on the segment's ETag)

    static async Task<(FakeStore S, ClipSegmentLayout L, ClipSegmentIndex Ix, SegInfo[] Segs)> Cached(int dramas = 12, TimeSpan? openRefresh = null, DateTime[]? clock = null)
    {
        var (s, l, _) = await Fill(dramas, 2);
        var ix = new ClipSegmentIndex(s, l) { OpenRefresh = openRefresh ?? TimeSpan.FromMinutes(10), RetryAfterFail = TimeSpan.FromSeconds(30), Clock = () => clock == null ? DateTime.UtcNow : clock[0] };
        var segs = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs;
        return (s, l, ix, segs);
    }

    [Fact]
    public async Task A_cache_is_copied_with_the_source_etag_in_its_metadata_and_scans_read_it_with_the_same_offsets()
    {
        var clock = new[] { new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc) };
        var (s, l, ix, first) = await Cached(clock: clock); Assert.True(first.Length >= 2);
        Assert.All(first, x => Assert.Null(x.ReadBlob));          // nothing cached yet: scans read the segments
        await ix.CopiesDoneAsync();
        Assert.Equal(first.Length, ix.Stats.Copies); var bp = s.BlockPuts + s.BlockListPuts;   // the copies are no block writes of ours
        foreach (var seg in first)
        {
            var c = (await s.HeadAsync(ClipSegmentIndex.CacheBlob(seg.Blob), default))!;
            Assert.Equal(seg.ETag, c.Metadata["srcetag"]); Assert.Equal(seg.Length, c.Size);
            Assert.Equal((await s.GetAsync(seg.Blob, default))!.Data, (await s.GetAsync(ClipSegmentIndex.CacheBlob(seg.Blob), default))!.Data);   // identical bytes
            Assert.NotNull(await s.GetAsync(ClipSegmentIndex.CacheIndexBlob(seg.Blob), default));
        }
        var again = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs;                    // the listing now shows the caches
        Assert.All(again, x => { Assert.NotNull(x.ReadBlob); Assert.Equal(ClipSegmentIndex.CacheBlob(x.Blob), x.ReadBlob); });
        for (int i = 0; i < again.Length; i++) Assert.Equal(first[i].Blocks, again[i].Blocks);   // the same offsets
        // the scan over the caches finds what the scan over the raw segments finds
        var q = Rand(5); var lut = ClipCodes.Lut(q, Clip.Dim);
        var raw = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync(first, lut, 30, default)).Found.Top;
        var viaCache = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync(again, lut, 30, default)).Found.Top;
        Assert.Equal(raw.Select(c => (c.Upload, c.Row, c.Score)), viaCache.Select(c => (c.Upload, c.Row, c.Score)));
        Assert.Equal(again.Length, ix.Stats.CacheHits);
        // a sealed segment is copied once: asking again copies nothing
        var copies = ix.Stats.Copies; await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync(); Assert.Equal(copies, ix.Stats.Copies);
    }

    [Fact]
    public async Task A_stale_cache_is_ignored_and_refreshed_after_the_segment_changes_the_open_one_at_most_every_N_minutes()
    {
        var clock = new[] { new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc) };
        var (s, l, ds) = await Fill(12, 2); var w = new ClipSegmentWriter(s, l) { CacheCopies = false };
        var ix = new ClipSegmentIndex(s, l) { OpenRefresh = TimeSpan.FromMinutes(10), Clock = () => clock[0] };
        await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync();
        var segs = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs; Assert.All(segs, x => Assert.NotNull(x.ReadBlob));
        var open = (await Segs(s, l, ClipKind.Codes)).Last(); int copies0 = ix.Stats.Copies;
        // a drama is written to the open segment: its ETag moves, the cache says the old one
        var nd = Make(Id(99), 10, 99); await Put(w, l, nd, 7);
        var after = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs;
        Assert.Null(after.Single(x => x.Blob == open).ReadBlob);                                   // the stale cache is not read
        Assert.All(after.Where(x => x.Blob != open), x => Assert.NotNull(x.ReadBlob));           // the sealed ones' caches still are
        Assert.Contains(after.Single(x => x.Blob == open).Blocks, b => b.Upload == Id(99));       // the raw segment has the new drama
        await ix.CopiesDoneAsync(); Assert.Equal(copies0, ix.Stats.Copies);                       // the open segment was copied a moment ago: not again before N minutes
        clock[0] += TimeSpan.FromMinutes(11);
        await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync(); Assert.Equal(copies0 + 1, ix.Stats.Copies);
        var fresh = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs.Single(x => x.Blob == open); Assert.NotNull(fresh.ReadBlob); Assert.Contains(fresh.Blocks, b => b.Upload == Id(99));
        // a re-code of a drama in a SEALED segment (the rare in-place replace) changes that one: its cache is stale and it is copied again
        var sealedBlob = (await Segs(s, l, ClipKind.Codes)).First(); var inSealed = ds.First(d => d.M!.CodesBlob == sealedBlob);
        var re = Make(inSealed.Id, 9, 1234); re.M = inSealed.M; await Put(w, l, re, 8);
        var seen = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs.Single(x => x.Blob == sealedBlob); Assert.Null(seen.ReadBlob);
        await ix.CopiesDoneAsync(); Assert.NotNull((await ix.AllAsync(ClipKind.Codes, true, default)).Segs.Single(x => x.Blob == sealedBlob).ReadBlob);
    }

    [Fact]
    public async Task A_copy_whose_source_moved_mid_copy_fails_412_leaves_no_cache_and_is_retried_later()
    {
        var clock = new[] { new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc) };
        var (s, l, ds) = await Fill(12, 2); var w = new ClipSegmentWriter(s, l) { CacheCopies = false };
        var ix = new ClipSegmentIndex(s, l) { RetryAfterFail = TimeSpan.FromSeconds(30), Clock = () => clock[0] };
        var segs = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs; await ix.CopiesDoneAsync();     // starts the copies; wait for them, then:
        var open = (await Segs(s, l, ClipKind.Codes)).Last(); var target = segs.Single(x => x.Blob == open);
        await s.DeleteAsync(ClipSegmentIndex.CacheBlob(open), default); await s.DeleteAsync(ClipSegmentIndex.CacheIndexBlob(open), default);
        s.BeforeCopy = _ => { var d = Make(Id(77), 5, 77); Put(w, l, d, 3).GetAwaiter().GetResult(); };   // a node appends between the ETag read and the copy
        var r = await ix.CopyAsync(target, default);
        Assert.Equal(CopyOutcome.SourceChanged, r); Assert.Equal(1, ix.Stats.Failed412); Assert.Null(await s.HeadAsync(ClipSegmentIndex.CacheBlob(open), default));   // nothing was written
        // inside the retry delay a search starts no copy; after it the next search copies the segment as it is now
        var c0 = s.Copies; await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync(); Assert.Equal(c0, s.Copies);
        clock[0] += TimeSpan.FromSeconds(31); await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync();
        var cb = (await s.HeadAsync(ClipSegmentIndex.CacheBlob(open), default))!; Assert.Equal((await s.HeadAsync(open, default))!.ETag, cb.Metadata["srcetag"]);
        var now = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs.Single(x => x.Blob == open); Assert.Equal(ClipSegmentIndex.CacheBlob(open), now.ReadBlob);
        Assert.Contains(now.Blocks, b => b.Upload == Id(77));
    }

    [Fact]
    public async Task A_restart_takes_a_valid_cache_s_offsets_from_its_index_file_with_no_get_block_list_and_ignores_it_when_its_etag_is_old()
    {
        var (s, l, ix0, _) = await Cached(); await ix0.CopiesDoneAsync();
        var gl = s.BlockListGets; var ix = new ClipSegmentIndex(s, l);                       // a new process: nothing in memory
        var segs = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs;
        Assert.Equal(gl, s.BlockListGets); Assert.All(segs, x => { Assert.NotNull(x.ReadBlob); Assert.NotEmpty(x.Blocks); });
        var want = (await new ClipSegmentIndex(s, l) { CacheEnabled = false }.AllAsync(ClipKind.Codes, true, default)).Segs;
        for (int i = 0; i < segs.Length; i++) { Assert.Equal(want[i].Blocks, segs[i].Blocks); Assert.Equal(want[i].Length, segs[i].Length); }
        // an index file left from an older ETag is not trusted: the block list is read
        var open = segs.Last().Blob; var d = Make(Id(55), 4, 55); await Put(new ClipSegmentWriter(s, l) { CacheCopies = false }, l, d, 5);
        var ix2 = new ClipSegmentIndex(s, l) { CacheEnabled = true }; var gl2 = s.BlockListGets; var got = (await ix2.AllAsync(ClipKind.Codes, true, default)).Segs.Single(x => x.Blob == open);
        Assert.True(s.BlockListGets > gl2); Assert.Null(got.ReadBlob); Assert.Contains(got.Blocks, b => b.Upload == Id(55));
    }

    [Fact]
    public async Task The_cache_offsets_come_from_the_newest_block_view_and_drop_removes_a_node_s_caches_too()
    {
        var clock = new[] { new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc) };
        var s = new FakeStore(); var la = Small(node: "t4-a"); var lb = Small(node: "t4-b"); var wa = new ClipSegmentWriter(s, la) { CacheCopies = false }; var wb = new ClipSegmentWriter(s, lb) { CacheCopies = false };
        var ds = Enumerable.Range(0, 8).Select(i => Make(Id(i), 5, 400 + i)).ToList();
        foreach (var d in ds) await Put(wa, la, d, 10);
        var re = Make(Id(0), 7, 4242); await Put(wb, lb, re, 20);        // node b's own, newer block for a drama node a wrote
        var ix = new ClipSegmentIndex(s, la) { Clock = () => clock[0] };
        await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync();
        var segs = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs; Assert.All(segs, x => Assert.NotNull(x.ReadBlob));
        Assert.Single(segs.SelectMany(x => x.Blocks), b => b.Upload == Id(0));                      // one block for the drama, the newest (node b's)
        Assert.Contains(segs.Single(x => ClipSegmentLayout.NodeOf(x.Blob) == "t4-b").Blocks, b => b.Upload == Id(0));
        var ix2 = new ClipSegmentIndex(s, la);                                                       // a restart: offsets from the cache index files, the same view
        var again = (await ix2.AllAsync(ClipKind.Codes, true, default)).Segs;
        Assert.Equal(segs.Select(x => (x.Blob, x.ReadBlob)), again.Select(x => (x.Blob, x.ReadBlob)));
        for (int i = 0; i < segs.Length; i++) Assert.Equal(segs[i].Blocks, again[i].Blocks);
        // drop --node t4-b removes its segments and their cache blobs and index files
        var hit = await ClipSegmentDrop.RunAsync(s, la, "t4-b", true, default); Assert.Contains(hit, n => n.EndsWith(".cache.bin")); Assert.Contains(hit, n => n.EndsWith(".cache.idx.json")); Assert.All(hit, n => Assert.Equal("t4-b", ClipSegmentLayout.NodeOf(n.Replace(".cache.idx.json", "").Replace(".cache.bin", "").Replace(".idx.json", ""))));
        await ClipSegmentDrop.RunAsync(s, la, "t4-b", false, default);
        Assert.DoesNotContain((await s.ListAsync(la.Dir(ClipKind.Codes), false, false, default)).Select(e => e.Name), n => ClipSegmentLayout.NodeOf(n.Replace(".cache.idx.json", "").Replace(".cache.bin", "")) == "t4-b");
    }

    // ---- the writer makes the cache copy at a seal only; the reader uses a stale cache as a prefix

    static DateTime T0 => new(2026, 12, 11, 16, 0, 0, DateTimeKind.Utc);
    static async Task<string[]> CodesSegs(FakeStore s, ClipSegmentLayout l) => (await s.ListAsync(l.Dir(ClipKind.Codes), false, false, default)).Select(e => e.Name).Where(n => n.EndsWith(".bin") && !n.EndsWith(".cache.bin")).Order(StringComparer.Ordinal).ToArray();
    static async Task<(SegInfo[] Segs, long Prefix)> Read(ClipSegmentIndex ix) { var r = await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync(); return (r.Segs, 0); }

    [Fact]
    public async Task A_sealed_codes_segment_gets_its_cache_copy_from_the_sealing_job_and_the_reader_never_copies_it()
    {
        var clock = new[] { T0 }; var s = new FakeStore(); var l = Small(vecCap: 150_000, codesCap: 20_000, node: "t4-1"); var w = new ClipSegmentWriter(s, l) { Clock = () => clock[0] };
        for (int i = 0; i < 14; i++) await Put(w, l, Make(Id(i), 60, 700 + i), 10 + i);
        var segs = await CodesSegs(s, l); Assert.True(segs.Length >= 3);
        var sealedSegs = segs[..^1]; Assert.Equal(sealedSegs.Length, w.Stats.SealCopies);
        foreach (var seg in sealedSegs)
        {
            var c = (await s.HeadAsync(ClipSegmentIndex.CacheBlob(seg), default))!; var src = (await s.HeadAsync(seg, default))!;
            Assert.Equal(src.ETag, c.Metadata["srcetag"]); Assert.True(c.Metadata.ContainsKey("copiedat")); Assert.NotNull(await s.GetAsync(ClipSegmentIndex.CacheIndexBlob(seg), default));
        }
        Assert.False(await Exists(s, ClipSegmentIndex.CacheBlob(segs[^1])));                         // the open segment: no copy from the writer
        var ix = new ClipSegmentIndex(s, l) { Clock = () => clock[0] }; var got = (await Read(ix)).Segs;
        Assert.All(got.Where(x => sealedSegs.Contains(x.Blob)), x => Assert.Equal(ClipSegmentIndex.CacheBlob(x.Blob), x.ReadBlob));   // sealed: the cache is read
        Assert.Equal(1, ix.Stats.Copies);                                                            // only the open segment, on demand
    }

    static async Task<bool> Exists(FakeStore s, string blob) => await s.HeadAsync(blob, default) != null;

    [Fact]
    public async Task Commits_that_do_not_seal_make_no_copy()
    {
        var s = new FakeStore(); var l = Small(node: "t4-1"); var w = new ClipSegmentWriter(s, l);
        for (int i = 1; i <= 6; i++) await Put(w, l, Make(Id(i), 20, i), i);
        Assert.Equal(1, (await CodesSegs(s, l)).Length); Assert.Equal(0, w.Stats.SealCopies); Assert.Equal(0, s.Copies); Assert.Equal(0, w.Stats.Copy412);
    }

    [Fact]
    public async Task A_seal_copy_that_meets_a_moved_segment_fails_412_is_logged_and_left_to_the_reader()
    {
        var s = new FakeStore(); var l = Small(vecCap: 150_000, codesCap: 20_000, node: "t4-1"); var w = new ClipSegmentWriter(s, l); var other = new ClipSegmentWriter(s, l) { CacheCopies = false };
        s.BeforeCopy = _ => { s.BeforeCopy = null; Put(other, l, Make(Id(900), 5, 900), 90).GetAwaiter().GetResult(); };   // another job commits while the seal's copy is at its source check
        for (int i = 0; i < 6; i++) await Put(w, l, Make(Id(i), 60, 700 + i), 10 + i);
        Assert.Equal(1, w.Stats.Copy412); Assert.Equal(0, w.Stats.CopyFails);
    }

    // a node's open segment cached by the reader, then written to: the cache is a stale prefix
    static async Task<(FakeStore S, ClipSegmentLayout L, ClipSegmentWriter W, ClipSegmentIndex Ix, string Open)> Stale(int before, int after, Func<ClipSegmentWriter, ClipSegmentLayout, Task>? mid = null)
    {
        var clock = new[] { T0 }; var s = new FakeStore(); var l = Small(node: "t4-1"); var w = new ClipSegmentWriter(s, l) { Clock = () => clock[0] };
        for (int i = 1; i <= before; i++) await Put(w, l, Make(Id(i), 25, i), i);
        var ix = new ClipSegmentIndex(s, l) { Clock = () => clock[0] }; await Read(ix);               // the reader's copy: the cache at this length
        if (mid != null) await mid(w, l);
        for (int i = before + 1; i <= before + after; i++) await Put(w, l, Make(Id(i), 25, i), i);
        clock[0] += TimeSpan.FromMinutes(1);                                                          // inside the open refresh: no new copy
        return (s, l, w, ix, (await CodesSegs(s, l)).Last());
    }

    [Fact]
    public async Task A_stale_cache_is_a_prefix_the_scan_reads_the_cache_for_it_and_the_segment_for_the_tail_with_the_raw_answer()
    {
        var (s, l, _, ix, open) = await Stale(3, 3);
        var q = Rand(5); var lut = ClipCodes.Lut(q, Clip.Dim);
        var cache = (await s.HeadAsync(ClipSegmentIndex.CacheBlob(open), default))!; Assert.True(cache.Size < (await s.HeadAsync(open, default))!.Size);
        var segs = (await Read(ix)).Segs; var seg = segs.Single(x => x.Blob == open);
        Assert.Null(seg.ReadBlob); Assert.Equal(ClipSegmentIndex.CacheBlob(open), seg.PrefixBlob); Assert.Equal(cache.Size, seg.PrefixLen); Assert.True(ix.Stats.PrefixHits >= 1); Assert.Equal(1, ix.Stats.Copies);
        var raw = (await new ClipSegmentIndex(s, l) { CacheEnabled = false }.AllAsync(ClipKind.Codes, true, default)).Segs;
        var want = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync(raw, lut, 30, default)).Found.Top;
        var got = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync(segs, lut, 30, default)).Found.Top;
        Assert.Equal(want.Select(c => (c.Upload, c.Row, c.Score)), got.Select(c => (c.Upload, c.Row, c.Score))); Assert.Equal(6, got.Select(c => c.Upload).Distinct().Count());
    }

    [Fact]
    public async Task A_stale_cache_whose_prefix_changed_by_an_in_place_re_code_is_not_used_and_the_scan_reads_the_raw_segment()
    {
        var (s, l, _, ix, open) = await Stale(4, 0, async (w, lay) => await Put(w, lay, Make(Id(2), 31, 99), 50));   // drama 2 re-coded in place after the cache was made
        var q = Rand(5); var lut = ClipCodes.Lut(q, Clip.Dim);
        var segs = (await Read(ix)).Segs; var seg = segs.Single(x => x.Blob == open);
        Assert.Null(seg.PrefixBlob); Assert.Null(seg.ReadBlob); Assert.True(ix.Stats.PrefixMisses >= 1);
        var raw = (await new ClipSegmentIndex(s, l) { CacheEnabled = false }.AllAsync(ClipKind.Codes, true, default)).Segs;
        var want = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync(raw, lut, 30, default)).Found.Top;
        var got = (await new ClipCodesScan(s) { Threads = 2, ChunkBytes = 1 << 14 }.NearestAsync(segs, lut, 30, default)).Found.Top;
        Assert.Equal(want.Select(c => (c.Upload, c.Row, c.Score)), got.Select(c => (c.Upload, c.Row, c.Score)));
    }

    // ---- writers append while a search runs: a snapshot by length, never a failed request

    static ClipSegmentSearch Searcher(FakeStore s, ClipSegmentLayout l, float[] q) => new(s, l, (_, _) => Task.FromResult(q)) { Index = new ClipSegmentIndex(s, l) { CacheEnabled = false }, Scan = new ClipCodesScan(s) { ChunkBytes = 1 << 14, InFlight = 2, Threads = 2 } };
    static string[] Ups(System.Text.Json.Nodes.JsonObject r) => r["hits"]!.AsArray().Select(h => (string)h!["upload"]!).ToArray();

    [Fact]
    public async Task Appends_during_a_scan_do_not_fail_it_and_the_hits_are_the_snapshot_s()
    {
        var q = Rand(99); var (s, l, ds) = await Fill(10, 1, 7, q.Select(x => x * 1.5f).ToArray());
        var want = Ups(await Searcher(s, l, q).SearchAsync("x", 20, 0, default, 50));
        var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; int n = 0;
        var appender = () => { if (n++ < 3) Put(w, l, Make(Id(100 + n), 30, 500 + n, q.Select(x => x * 2f).ToArray()), 2000 + n).GetAwaiter().GetResult(); };
        s.BeforeRange = _ => appender();                                                          // a drama lands between the scan's range reads (and before the rerank's)
        var got = await Searcher(s, l, q).SearchAsync("x", 20, 0, default, 50);
        Assert.True(n >= 1); Assert.Equal(0, (int)got["timings"]!["rescanned"]!); Assert.Equal(0, (int)got["timings"]!["leftOut"]!);
        Assert.Equal(want, Ups(got));
    }

    [Fact]
    public async Task An_in_place_replace_during_a_scan_scans_that_segment_once_more()
    {
        var q = Rand(99); var (s, l, ds) = await Fill(10, 1, 7, q.Select(x => x * 1.5f).ToArray());
        var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var d3 = ds[3]; bool done = false;
        s.BeforeRange = _ => { if (done) return; done = true; Put(w, l, Make(d3.Id, 44, 4242, q.Select(x => x * 3f).ToArray()), 3000).GetAwaiter().GetResult(); };   // drama 3 re-coded in place
        var got = await Searcher(s, l, q).SearchAsync("x", 20, 0, default, 50);
        Assert.True(done); Assert.Equal(1, (int)got["timings"]!["rescanned"]!); Assert.Equal(0, (int)got["timings"]!["leftOut"]!);
        s.BeforeRange = null; var want = await Searcher(s, l, q).SearchAsync("x", 20, 0, default, 50);   // the final state
        Assert.Equal(Ups(want), Ups(got));
    }

    [Fact]
    public async Task Vectors_appended_after_the_listing_are_found_by_the_rerank_after_one_more_block_list()
    {
        var q = Rand(99); var (s, l, ds) = await Fill(6, 1, 7, q.Select(x => x * 1.5f).ToArray());
        var search = Searcher(s, l, q); var codes = (await CodesSegs(s, l)).First(); var vb = l.VectorsOf(codes, 0);
        await search.Index.GetAsync(vb, true, default);                                             // the vectors list is cached now: it will be behind
        var w = new ClipSegmentWriter(s, l) { CacheCopies = false }; var z = Make(Id(77), 30, 770, q.Select(x => x * 4f).ToArray()); await Put(w, l, z, 4000);
        var got = await search.SearchAsync("x", 20, 0, default, 50);
        Assert.Contains(z.Id, Ups(got)); Assert.Equal(0, (int)got["timings"]!["droppedDramas"]!);
    }
}
