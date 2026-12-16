using System.Buffers;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>
/// 2026-12-16: an export step written to the response piece by piece (<see cref="Piece"/> = 8 MiB at a time from a pooled buffer) instead of read whole into one byte[] first: a step is up to 128 MiB,
/// and a whole-step array lands in the large object heap (and stays there until a gen2 collection). Store operations per step: a clip or actor step of 128 MiB is 16 ranged reads (it was 1), a search codes
/// step of 64 MiB is 8 local file reads (no store operation, as before); the clip route's 2 further ops (block list, plan) are unchanged. The headers and the length are those of the buffered answer; the first piece
/// is read before anything is sent, so a moved segment still answers 412 as before. A failure after the first piece cannot change the status any more: it is recorded (FailureRing "export", one log line) and
/// rethrown, which cuts the connection (the copy's length check then fails and it asks again). The buffers come from a private pool (ArrayPool.Shared keeps nothing over 1 MiB): at most 4 of 8 MiB stay between steps.
/// </summary>
public sealed class StreamedBody(long length, Func<long, Memory<byte>, CancellationToken, Task<int>> read, string label = "", string kind = "") : IResult
{
    public const int Piece = 8 << 20;
    static readonly ArrayPool<byte> Pool = ArrayPool<byte>.Create(Piece, 4);
    public long Length => length;
    /// <summary>The pieces of the whole body, for tests: the same bytes the response carries.</summary>
    public static async Task CopyAsync(long length, Func<long, Memory<byte>, CancellationToken, Task<int>> read, Stream to, CancellationToken ct, Action<int>? first = null)
    {
        var buf = Pool.Rent((int)Math.Min(Piece, Math.Max(1, length)));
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
        finally { Pool.Return(buf); }
    }

    /// <summary>Records a failure of the response body (not the client's own abort) and says false, so the exception filter lets it go on up.</summary>
    bool Failed(Exception e, long done, CancellationToken ct)
    {
        if (e is OperationCanceledException && ct.IsCancellationRequested) return false;
        FailureRing.Shared.Record("export", e.GetType().Name, $"{kind} {label} at offset {done} of {length}: {e.Message}");
        return false;
    }

    public async Task ExecuteAsync(HttpContext c)
    {
        c.Response.ContentType = "application/octet-stream"; c.Response.ContentLength = length;
        if (length == 0) return;
        var ct = c.RequestAborted;
        var buf = Pool.Rent((int)Math.Min(Piece, length));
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
                catch (Exception e) when (Failed(e, done, ct)) { throw; }
                if (got != n) { var e = new InvalidDataException($"a piece of {n} bytes at {done} came back as {got}"); Failed(e, done, ct); throw e; }
                try { await c.Response.Body.WriteAsync(buf.AsMemory(0, n), ct); }
                catch (Exception e) when (Failed(e, done, ct)) { throw; }
                done += n;
            }
        }
        finally { Pool.Return(buf); }
    }
}
