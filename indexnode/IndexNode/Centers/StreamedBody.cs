using System.Buffers;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>
/// 2026-12-16: an export step written to the response piece by piece (<see cref="Piece"/> bytes at a time from a pooled buffer) instead of read whole into one byte[] first: a step is up to 128 MiB,
/// and a whole-step array lands in the large object heap (and stays there until a gen2 collection). The headers and the length are those of the buffered answer; the first piece is read before anything is
/// sent, so a moved segment still answers 412 as before. A failure after the first piece can only cut the connection (the copy's length check then fails and it asks again).
/// </summary>
public sealed class StreamedBody(long length, Func<long, Memory<byte>, CancellationToken, Task<int>> read) : IResult
{
    public const int Piece = 1 << 20;
    public long Length => length;
    /// <summary>The pieces of the whole body, for tests: the same bytes the response carries.</summary>
    public static async Task CopyAsync(long length, Func<long, Memory<byte>, CancellationToken, Task<int>> read, Stream to, CancellationToken ct, Action<int>? first = null)
    {
        var buf = ArrayPool<byte>.Shared.Rent((int)Math.Min(Piece, Math.Max(1, length)));
        try
        {
            long done = 0; bool one = true;
            while (done < length)
            {
                int n = (int)Math.Min(Piece, length - done);
                int got = await read(done, buf.AsMemory(0, n), ct);
                if (got != n) throw new InvalidDataException($"a piece of {n} bytes at {done} came back as {got}");
                if (one) { first?.Invoke(got); one = false; }
                await to.WriteAsync(buf.AsMemory(0, n), ct); done += n;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    public async Task ExecuteAsync(HttpContext c)
    {
        c.Response.ContentType = "application/octet-stream"; c.Response.ContentLength = length;
        if (length == 0) return;
        var ct = c.RequestAborted;
        var buf = ArrayPool<byte>.Shared.Rent((int)Math.Min(Piece, length));
        try
        {
            long done = 0;
            while (done < length)
            {
                int n = (int)Math.Min(Piece, length - done);
                int got;
                try { got = await read(done, buf.AsMemory(0, n), ct); }
                catch (ClipExport.Moved e) when (done == 0)
                {
                    c.Response.ContentLength = null; c.Response.StatusCode = 412; c.Response.ContentType = "application/json";
                    await c.Response.WriteAsJsonAsync(new { error = e.Message }, ct); return;
                }
                if (got != n) throw new InvalidDataException($"a piece of {n} bytes at {done} came back as {got}");
                await c.Response.Body.WriteAsync(buf.AsMemory(0, n), ct); done += n;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}
