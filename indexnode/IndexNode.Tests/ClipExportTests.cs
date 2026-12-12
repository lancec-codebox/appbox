using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-12: the clip and actor export routes' cores (GET /v1/export/clip/*, /v1/export/actors/*) over a fake store: whole records, ETag-checked ranges of the segment itself (never the mirror cache), store operations per step.</summary>
public class ClipExportTests
{
    static readonly Paths P = new("index/");
    static ClipSegmentLayout Small(string node = "n1") => new("t/clip/", 1 << 18, 1 << 20, node);

    static async Task Put(ClipSegmentWriter w, string id, int frames, int seed, long version)
    {
        var r = new Random(seed); var f16 = new byte[frames * Clip.Dim * 2]; r.NextBytes(f16);
        for (int i = 1; i < f16.Length; i += 2) f16[i] &= 0x3B;   // finite halves
        var fr = Enumerable.Range(0, frames).Select(i => new ClipFrame(i * 1f, (uint)(i / 600), (uint)(i % 600 * 1000), 900)).ToList();
        var b = ClipStep.Build(id, fr, f16, version);
        await w.PutAsync(id, b.Vectors, b.Codes, version, null, default);
    }
    static async Task<(FakeStore S, ClipSegmentLayout L)> Seed(int dramas = 6)
    {
        var s = new FakeStore(); var l = Small(); var w = new ClipSegmentWriter(s, l) { CacheCopies = false };
        for (int i = 0; i < dramas; i++) await Put(w, "drama" + i.ToString("D6"), 4 + i, 10 + i, 1);
        return (s, l);
    }
    static (int Lists, int BlockLists, int Reads) Snap(FakeStore s) => (s.Ops.GetValueOrDefault("list"), s.BlockListGets, s.Gets.Count);

    [Fact]
    public async Task State_lists_codes_and_vectors_with_etag_and_open_flag_in_two_list_ops()
    {
        var (s, l) = await Seed(); var ex = new ClipExport(s, l); var a = Snap(s);
        var st = await ex.StateAsync(default); var b = Snap(s);
        Assert.Equal(2, b.Lists - a.Lists); Assert.Equal(0, b.BlockLists - a.BlockLists); Assert.Equal(0, b.Reads - a.Reads);
        foreach (var k in new[] { "codes", "vectors" })
        {
            var segs = ((JsonArray)st[k]!).OfType<JsonObject>().ToList(); Assert.NotEmpty(segs);
            Assert.All(segs, x => { Assert.StartsWith("t/clip/", (string)x["blob"]!); Assert.False(string.IsNullOrEmpty((string?)x["etag"])); Assert.True((long)x["length"]! > 0); });
            Assert.True((bool)segs.Last()["open"]!); Assert.All(segs.SkipLast(1), x => Assert.False((bool)x["open"]!));
        }
    }

    [Fact]
    public async Task Blocks_is_one_block_list_op_and_matches_the_segment()
    {
        var (s, l) = await Seed(); var ex = new ClipExport(s, l); var blob = l.Blob(ClipKind.Codes, 0); var a = Snap(s);
        var o = await ex.BlocksAsync(blob, default); var b = Snap(s);
        Assert.Equal(1, b.BlockLists - a.BlockLists); Assert.Equal(0, b.Lists - a.Lists); Assert.Equal(0, b.Reads - a.Reads);
        var blocks = ((JsonArray)o["blocks"]!).OfType<JsonObject>().ToList();
        Assert.Equal(6, blocks.Count); long off = 0; foreach (var x in blocks) { Assert.Equal(off, (long)x["off"]!); off += (int)x["len"]!; }
        Assert.Equal(off, (long)o["length"]!); Assert.Equal(s[blob].Data.Length, off);
    }

    [Fact]
    public async Task Range_walks_the_segment_in_whole_records_two_ops_per_call()
    {
        var (s, l) = await Seed(); var ex = new ClipExport(s, l); var blob = l.Blob(ClipKind.Vectors, 0);
        var first = await ex.BlocksAsync(blob, default); string etag = (string)first["etag"]!; long len = (long)first["length"]!;
        var starts = ((JsonArray)first["blocks"]!).OfType<JsonObject>().Select(x => (long)x["off"]!).Append(len).ToList();
        var got = new MemoryStream(); long from = 0; int calls = 0; int max = (int)(len / 3);
        while (from < len)
        {
            var a = Snap(s); var r = await ex.RangeAsync(blob, from, max, etag, default); var b = Snap(s); calls++;
            Assert.Equal(1, b.BlockLists - a.BlockLists); Assert.Equal(1, b.Reads - a.Reads); Assert.Equal(0, b.Lists - a.Lists);   // 2 store ops, no listing
            Assert.Contains(r.Next, starts); Assert.Equal(from + r.Data.Length, r.Next); Assert.Equal(len, r.Length); Assert.Equal(etag, r.ETag);
            Assert.True(r.Data.Length <= max || r.Next == starts[starts.IndexOf(from) + 1]);   // over max only for one record
            got.Write(r.Data); from = r.Next;
        }
        Assert.True(calls >= 3); Assert.Equal(s[blob].Data, got.ToArray());
        Assert.Empty((await ex.RangeAsync(blob, len, 100, etag, default)).Data);
    }

    [Fact]
    public async Task Range_refuses_a_non_record_start_and_serves_one_record_larger_than_max()
    {
        var (s, l) = await Seed(); var ex = new ClipExport(s, l); var blob = l.Blob(ClipKind.Codes, 0);
        await Assert.ThrowsAsync<ArgumentException>(() => ex.RangeAsync(blob, 5, 1 << 20, null, default));
        var r = await ex.RangeAsync(blob, 0, 1, null, default); Assert.True(r.Data.Length > 1);   // max 1: still one whole record
        Assert.Equal(s[blob].Data.AsSpan(0, r.Data.Length).ToArray(), r.Data);
    }

    [Fact]
    public async Task Open_segment_that_grew_answers_moved_for_the_old_etag_and_serves_the_new_one()
    {
        var (s, l) = await Seed(); var ex = new ClipExport(s, l); var blob = l.Blob(ClipKind.Codes, 0);
        var o = await ex.BlocksAsync(blob, default); string old = (string)o["etag"]!; long len = (long)o["length"]!;
        await Put(new ClipSegmentWriter(s, l) { CacheCopies = false }, "drama900000", 5, 99, 1);   // a writer appends a block to the open segment
        var a = Snap(s);
        await Assert.ThrowsAsync<ClipExport.Moved>(() => ex.RangeAsync(blob, 0, 1 << 20, old, default));
        Assert.Equal(0, Snap(s).Reads - a.Reads);   // refused at the block list: no range was read
        var fresh = await ex.BlocksAsync(blob, default); Assert.NotEqual(old, (string)fresh["etag"]!); Assert.True((long)fresh["length"]! > len);
        var r = await ex.RangeAsync(blob, len, 1 << 20, (string)fresh["etag"]!, default); Assert.Equal(s[blob].Data.AsSpan((int)len).ToArray(), r.Data);   // the appended record, exactly
    }

    [Fact]
    public async Task Segment_that_changes_between_the_block_list_and_the_range_read_is_moved()
    {
        var (s, l) = await Seed(); var ex = new ClipExport(s, l); var blob = l.Blob(ClipKind.Codes, 0);
        var w = new ClipSegmentWriter(s, l) { CacheCopies = false };
        s.BeforeRange = _ => Put(w, "drama900001", 5, 98, 1).GetAwaiter().GetResult();
        await Assert.ThrowsAsync<ClipExport.Moved>(() => ex.RangeAsync(blob, 0, 1 << 20, null, default));
    }

    [Fact]
    public async Task Reads_the_segment_itself_never_the_mirror_cache()
    {
        var (s, l) = await Seed(); var ex = new ClipExport(s, l); var blob = l.Blob(ClipKind.Vectors, 0);
        await s.PutAsync(ClipSegmentIndex.CacheBlob(blob), [1, 2, 3], null, null, false, default); await s.PutAsync(ClipSegmentIndex.CacheIndexBlob(blob), [1], null, null, false, default);
        var st = await ex.StateAsync(default);
        Assert.DoesNotContain(((JsonArray)st["vectors"]!).OfType<JsonObject>(), x => ((string)x["blob"]!).Contains(".cache"));
        await Assert.ThrowsAsync<ArgumentException>(() => ex.RangeAsync(ClipSegmentIndex.CacheBlob(blob), 0, 10, null, default));
        await Assert.ThrowsAsync<ArgumentException>(() => ex.BlocksAsync("index/videos/x/video.json", default));
        await ex.RangeAsync(blob, 0, 1 << 20, null, default);
        Assert.DoesNotContain(s.Gets, g => g.Contains(".cache"));
    }

    // ---- actors
    static async Task<FakeStore> SeedActors()
    {
        var s = new FakeStore(); var r = new Random(5);
        await s.PutAsync("index/actors/head.json", System.Text.Encoding.UTF8.GetBytes("{\"version\":850,\"dim\":512}"), null, null, false, default);
        await s.PutAsync("index/people/head.json", System.Text.Encoding.UTF8.GetBytes("{\"version\":68}"), null, null, false, default);
        foreach (var (n, sz) in new[] { ("uploads.json", 300), ("codes.bin", 640), ("vec.f16", 10240), ("mean.f32", 2048), ("r50.f16", 99) }) { var b = new byte[sz]; r.NextBytes(b); await s.PutAsync("index/actors/v850/" + n, b, null, null, false, default); }
        foreach (var (n, sz) in new[] { ("people.json", 500), ("identities.json", 80) }) { var b = new byte[sz]; r.NextBytes(b); await s.PutAsync("index/people/v68/" + n, b, null, null, false, default); }
        return s;
    }

    [Fact]
    public async Task Actor_state_names_the_versions_and_the_files_with_etags_in_four_ops()
    {
        var s = await SeedActors(); var ex = new ActorExport(s, P); var a = s.Ops.GetValueOrDefault("get") + s.Ops.GetValueOrDefault("list"); var st = await ex.StateAsync(default);
        Assert.Equal(4, s.Ops.GetValueOrDefault("get") + s.Ops.GetValueOrDefault("list") - a);   // two head reads, two listings
        Assert.Equal(850, (int)st["actors"]!["version"]!); Assert.Equal(68, (int)st["people"]!["version"]!);
        var files = ((JsonArray)st["actors"]!["files"]!).OfType<JsonObject>().Select(x => (string)x["name"]!).ToList();
        Assert.Equal(["uploads.json", "codes.bin", "vec.f16", "mean.f32"], files);   // r50.f16 and pending.json are not exported
        Assert.All(((JsonArray)st["actors"]!["files"]!).OfType<JsonObject>(), x => Assert.False(string.IsNullOrEmpty((string?)x["etag"])));
    }

    [Fact]
    public async Task Actor_file_ranges_are_exact_etag_checked_one_range_op_each()
    {
        var s = await SeedActors(); var ex = new ActorExport(s, P); var st = await ex.StateAsync(default);
        var f = ((JsonArray)st["actors"]!["files"]!).OfType<JsonObject>().First(x => (string)x["name"]! == "vec.f16"); string etag = (string)f["etag"]!; long size = (long)f["size"]!;
        var all = new MemoryStream(); long from = 0;
        while (from < size) { int g = s.Gets.Count; var r = await ex.FileAsync("actors", 850, "vec.f16", from, 4000, etag, default); Assert.Equal(1, s.Gets.Count - g); Assert.Equal(size, r.Length); all.Write(r.Data); from = r.Next; }
        Assert.Equal(s["index/actors/v850/vec.f16"].Data, all.ToArray());
        await Assert.ThrowsAsync<ClipExport.Moved>(() => ex.FileAsync("actors", 850, "vec.f16", 0, 10, "\"other\"", default));
        await Assert.ThrowsAsync<ArgumentException>(() => ex.FileAsync("actors", 850, "r50.f16", 0, 10, null, default));
        await Assert.ThrowsAsync<ArgumentException>(() => ex.FileAsync("people", 68, "../x", 0, 10, null, default));
        Assert.Equal(s["index/people/v68/identities.json"].Data, (await ex.FileAsync("people", 68, "identities.json", 0, 1 << 20, null, default)).Data);
    }
}
