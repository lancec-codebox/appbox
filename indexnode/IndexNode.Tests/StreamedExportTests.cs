using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-16: the export steps are written to the response in 1 MiB pieces instead of one array: the bytes, the headers' numbers and the refusals are those of the buffered answer.</summary>
public class StreamedExportTests
{
    static async Task<byte[]> Drain(StreamedBody b, int pieceCap = 0)
    {
        var ms = new MemoryStream(); await StreamedBody.CopyAsync(b.Length, (done, dest, ct) => Task.FromResult(0), ms, default, null).ContinueWith(_ => { });
        return ms.ToArray();
    }

    [Fact]
    public async Task Copy_writes_every_piece_in_order_and_the_last_short_one()
    {
        var src = new byte[StreamedBody.Piece * 2 + 12345]; new Random(3).NextBytes(src);
        var ms = new MemoryStream(); int firsts = 0;
        await StreamedBody.CopyAsync(src.Length, (done, dest, ct) => { src.AsMemory((int)done, dest.Length).CopyTo(dest); return Task.FromResult(dest.Length); }, ms, default, _ => firsts++);
        Assert.Equal(src, ms.ToArray()); Assert.Equal(1, firsts);
    }

    [Fact]
    public async Task Copy_refuses_a_short_piece()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => StreamedBody.CopyAsync(100, (d, dest, ct) => Task.FromResult(dest.Length - 1), new MemoryStream(), default));
    }

    [Fact]
    public async Task Clip_range_streamed_equals_buffered_for_every_step_and_refuses_the_same()
    {
        var s = new FakeStore(); var l = new ClipSegmentLayout("t/clip/", 1 << 18, 1 << 20, "n1"); var w = new ClipSegmentWriter(s, l) { CacheCopies = false };
        for (int i = 0; i < 6; i++)
        {
            var r = new Random(10 + i); int frames = 4 + i; var f16 = new byte[frames * Clip.Dim * 2]; r.NextBytes(f16); for (int k = 1; k < f16.Length; k += 2) f16[k] &= 0x3B;
            var fr = Enumerable.Range(0, frames).Select(k => new ClipFrame(k * 1f, (uint)(k / 600), (uint)(k % 600 * 1000), 900)).ToList(); var b = ClipStep.Build("drama" + i.ToString("D6"), fr, f16, 1);
            await w.PutAsync("drama" + i.ToString("D6"), b.Vectors, b.Codes, 1, null, default);
        }
        var ex = new ClipExport(s, l); var blob = l.Blob(ClipKind.Vectors, 0); var first = await ex.BlocksAsync(blob, default); string etag = (string)first["etag"]!; long len = (long)first["length"]!;
        long from = 0; int steps = 0;
        while (from < len)
        {
            var buf = await ex.RangeAsync(blob, from, (int)(len / 3), etag, default);
            var (p, body) = await ex.StreamedRangeAsync(blob, from, (int)(len / 3), etag, default);
            var ms = new MemoryStream(); await StreamedBody.CopyAsync(body.Length, ReadOf(s, p), ms, default);
            Assert.Equal(buf.Data, ms.ToArray()); Assert.Equal(buf.Next, p.End); Assert.Equal(buf.Length, p.Length); Assert.Equal(buf.ETag, p.ETag); from = buf.Next; steps++;
        }
        Assert.True(steps >= 3);
        await Assert.ThrowsAsync<ClipExport.Moved>(() => ex.StreamedRangeAsync(blob, 0, 1 << 20, "\"old\"", default));
        await Assert.ThrowsAsync<ArgumentException>(() => ex.StreamedRangeAsync(blob, 5, 1 << 20, null, default));
        var (pe, be) = await ex.StreamedRangeAsync(blob, len, 100, etag, default); Assert.Equal(0, be.Length); Assert.Equal(len, pe.End);
    }
    static Func<long, Memory<byte>, CancellationToken, Task<int>> ReadOf(FakeStore s, ClipExport.Plan p) => async (done, dest, ct) =>
    {
        var f = await ((IStore)s).GetRangeIntoAsync(p.Blob, p.From + done, dest, p.ETag, ct); Assert.False(f.Mismatch); return f.Count;
    };

    [Fact]
    public async Task Actor_file_streamed_equals_buffered()
    {
        var s = new FakeStore(); var r = new Random(5);
        await s.PutAsync("index/actors/head.json", System.Text.Encoding.UTF8.GetBytes("{\"version\":850,\"dim\":512}"), null, null, false, default);
        await s.PutAsync("index/people/head.json", System.Text.Encoding.UTF8.GetBytes("{\"version\":68}"), null, null, false, default);
        var data = new byte[3 * StreamedBody.Piece + 777]; r.NextBytes(data); await s.PutAsync("index/actors/v850/vec.f16", data, null, null, false, default);
        var ex = new ActorExport(s, new Paths("index/")); var st = await ex.StateAsync(default);
        var f = ((System.Text.Json.Nodes.JsonArray)st["actors"]!["files"]!).OfType<System.Text.Json.Nodes.JsonObject>().First(x => (string)x["name"]! == "vec.f16"); string etag = (string)f["etag"]!;
        long from = 0; var all = new MemoryStream();
        while (from < data.Length)
        {
            var buf = await ex.FileAsync("actors", 850, "vec.f16", from, 2_500_000, etag, default);
            var (p, body) = await ex.StreamedFileAsync("actors", 850, "vec.f16", from, 2_500_000, etag, default);
            var ms = new MemoryStream(); await StreamedBody.CopyAsync(body.Length, async (done, dest, ct) => { var g = await ((IStore)s).GetRangeIntoAsync(p.Blob, p.From + done, dest, p.ETag, ct); return g.Count; }, ms, default);
            Assert.Equal(buf.Data, ms.ToArray()); Assert.Equal(buf.Next, p.From + p.Count); Assert.Equal(buf.Length, p.Length); all.Write(buf.Data); from = buf.Next;
        }
        Assert.Equal(data, all.ToArray());
        await Assert.ThrowsAsync<ClipExport.Moved>(() => ex.StreamedFileAsync("actors", 850, "vec.f16", 0, 10, "\"other\"", default));
    }

    [Fact]
    public async Task Search_codes_streamed_equals_buffered_for_every_step_and_refuses_the_same()
    {
        var (f, idx, _) = await FrameCodesTests.SeedFor(4);
        Assert.Equal(4, await FrameCodes.FillAsync(f, new Paths("index/"), idx, 60, 0, _ => { }, default));
        var dir = Path.Combine(Path.GetTempPath(), "se-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var ex = new SearchExport(_ => Task.FromResult<SearchData?>(idx), new FrameCodesCache(dir), f, new Paths("index/"));
            var st = await ex.StateAsync(default); var log = ((System.Text.Json.Nodes.JsonArray)st["logs"]!).OfType<System.Text.Json.Nodes.JsonObject>().First();
            int seg = (int)log["seg"]!; long len = (long)log["length"]!; int max = (int)(len / 3) + 1; long from = 0; int steps = 0; var all = new MemoryStream();
            while (from < len)
            {
                var buf = await ex.CodesAsync(seg, from, max, default);
                var (p, body) = await ex.StreamedCodesAsync(seg, from, max, default);
                var ms = new MemoryStream(); await StreamedBody.CopyAsync(body.Length, (done, dest, ct) => { using var fh = File.OpenHandle(p.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return Task.FromResult(RandomAccess.Read(fh, dest.Span, p.From + done)); }, ms, default);
                Assert.Equal(buf.Data, ms.ToArray()); Assert.Equal(buf.Next, p.End); Assert.Equal(buf.LogLength, p.LogLength); all.Write(buf.Data); from = buf.Next; steps++;
            }
            Assert.True(steps >= 2); Assert.Equal(len, all.Length);
            await Assert.ThrowsAsync<ArgumentException>(() => ex.StreamedCodesAsync(seg, 1, 1 << 20, default));      // not a part start
            await Assert.ThrowsAsync<ArgumentException>(() => ex.StreamedCodesAsync(seg, 0, 10, default));           // max smaller than one part
            await Assert.ThrowsAsync<FileNotFoundException>(() => ex.StreamedCodesAsync(999, 0, 1 << 20, default)); // no such segment
            var (pe, be) = await ex.StreamedCodesAsync(seg, len, 100, default); Assert.Equal(0, be.Length); Assert.Equal(len, pe.End);
            await Assert.ThrowsAsync<ArgumentException>(() => ex.StreamedCodesAsync(seg, len + 1, 100, default));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
