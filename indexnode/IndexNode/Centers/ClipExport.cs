using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>
/// 2026-12-12 (owner: incremental copy of ALL formats to the Cloudflare search copy): the clip segments through the check server, serve token only, read-only. Every read goes to the segment itself in the store
/// (NOT the 10-minute mirror cache): an open segment is read as it is, each ranged read conditional on the ETag the caller names, so a segment that moved under the copy answers 412 and the caller starts again from the state.
///   GET /v1/export/clip/state                              {codes:[seg...], vectors:[seg...]}, seg = {blob,kind,node,seg,etag,length,open}: two folder listings (2 store ops), no block list
///   GET /v1/export/clip/blocks?blob=B                      {blob,etag,length,blocks:[{upload,off,len,rev}]}: one Get Block List (1 op); a copy compares it with what it holds to see a re-coded (replaced) block
///   GET /v1/export/clip/range?blob=B&amp;from=OFF&amp;max=N&amp;etag=E  whole records from OFF (a block start), at most N bytes (default 32 MiB, cap 128 MiB; one record is always served); X-Seg-ETag, X-Seg-Length, X-Next-Offset;
///                                                          412 when the segment's ETag is not E (either at the block list or at the ranged read), 400 when OFF is not a record start. 2 store ops: Get Block List, Get Blob range.
/// </summary>
public sealed class ClipExport(IStore store, ClipSegmentLayout layout)
{
    public const int DefaultMax = 32 << 20, CapMax = 128 << 20;
    long requests, bytes;
    public JsonObject Counters() => new() { ["requests"] = Interlocked.Read(ref requests), ["bytes"] = Interlocked.Read(ref bytes) };
    public sealed class Moved(string m) : Exception(m);

    string Checked(string blob)
    {
        foreach (var k in new[] { ClipKind.Codes, ClipKind.Vectors })
            if (blob.StartsWith(layout.Dir(k), StringComparison.Ordinal) && blob.EndsWith(".bin", StringComparison.Ordinal) && !blob.EndsWith(ClipSegmentIndex.CacheSuffix, StringComparison.Ordinal)
                && ClipSegmentLayout.NumberOf(blob) != null && blob.IndexOf("..", StringComparison.Ordinal) < 0) return blob;
        throw new ArgumentException("blob is not a clip segment");
    }

    public async Task<JsonObject> StateAsync(CancellationToken ct)
    {
        var res = new JsonObject();
        foreach (var (kind, name) in new[] { (ClipKind.Codes, "codes"), (ClipKind.Vectors, "vectors") })
        {
            var l = (await store.ListAsync(layout.Dir(kind), false, true, ct)).Where(e => ClipSegmentLayout.NumberOf(e.Name) != null && e.Name.EndsWith(".bin", StringComparison.Ordinal) && !e.Name.EndsWith(ClipSegmentIndex.CacheSuffix, StringComparison.Ordinal)).ToList();
            var top = l.GroupBy(e => ClipSegmentLayout.NodeOf(e.Name)).ToDictionary(g => g.Key ?? "", g => g.Max(e => ClipSegmentLayout.NumberOf(e.Name)!.Value));   // the node's highest segment is the open one
            res[name] = new JsonArray(l.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => (JsonNode?)new JsonObject
            {
                ["blob"] = e.Name, ["kind"] = name, ["node"] = ClipSegmentLayout.NodeOf(e.Name), ["seg"] = ClipSegmentLayout.NumberOf(e.Name), ["etag"] = e.ETag, ["length"] = e.Size,
                ["open"] = top[ClipSegmentLayout.NodeOf(e.Name) ?? ""] == ClipSegmentLayout.NumberOf(e.Name),
            }).ToArray());
        }
        return res;
    }

    public async Task<JsonObject> BlocksAsync(string blob, CancellationToken ct)
    {
        blob = Checked(blob);
        var bl = await store.GetBlockListAsync(blob, ct) ?? throw new FileNotFoundException(blob + " is not in the store");
        var info = SegInfo.From(blob, bl);
        return new JsonObject
        {
            ["blob"] = blob, ["etag"] = bl.ETag, ["length"] = info.Length,
            ["blocks"] = new JsonArray(info.Blocks.Select(b => (JsonNode?)new JsonObject { ["upload"] = b.Upload, ["off"] = b.Off, ["len"] = b.Len, ["rev"] = b.Rev }).ToArray()),
        };
    }

    public sealed record Slice(byte[] Data, string ETag, long Length, long Next);
    /// <summary>What a step covers: the blob, [From, End), its ETag and the segment's length. <see cref="RangeAsync"/> reads it whole, <see cref="StreamedRangeAsync"/> piece by piece.</summary>
    public sealed record Plan(string Blob, long From, long End, string ETag, long Length);
    public async Task<Slice> RangeAsync(string blob, long from, int max, string? etag, CancellationToken ct)
    {
        var p = await PlanAsync(blob, from, max, etag, ct);
        if (p.End == p.From) return new Slice([], p.ETag, p.Length, p.Length);
        var r = await store.GetRangeAsync(p.Blob, p.From, checked((int)(p.End - p.From)), p.ETag.Length == 0 ? null : p.ETag, ct);
        if (r.Mismatch) throw new Moved($"{p.Blob} changed while it was read");
        if (r.Data == null || r.Data.Length != p.End - p.From) throw new InvalidDataException($"{p.Blob}: range {p.From}+{p.End - p.From} came back as {r.Data?.Length ?? -1} bytes");
        return new Slice(r.Data, p.ETag, p.Length, p.End);
    }
    /// <summary>2026-12-16: the step as a streamed body (1 MiB pieces, each a ranged read conditional on the ETag) and its plan; same checks and answers as <see cref="RangeAsync"/>.</summary>
    public async Task<(Plan Plan, StreamedBody Body)> StreamedRangeAsync(string blob, long from, int max, string? etag, CancellationToken ct)
    {
        var p = await PlanAsync(blob, from, max, etag, ct);
        return (p, new StreamedBody(p.End - p.From, async (done, dest, t) =>
        {
            var f = await store.GetRangeIntoAsync(p.Blob, p.From + done, dest, p.ETag.Length == 0 ? null : p.ETag, t);
            if (f.Mismatch) throw new Moved($"{p.Blob} changed while it was read");
            return f.Count;
        }, p.Blob, "clip"));
    }
    async Task<Plan> PlanAsync(string blob, long from, int max, string? etag, CancellationToken ct)
    {
        blob = Checked(blob); if (max <= 0) max = DefaultMax; max = Math.Min(max, CapMax);
        var bl = await store.GetBlockListAsync(blob, ct) ?? throw new FileNotFoundException(blob + " is not in the store");
        if (etag != null && bl.ETag != etag) throw new Moved($"{blob} is now {bl.ETag}, not {etag}");
        var starts = new List<long>(bl.Committed.Count + 1); long len = 0; foreach (var c in bl.Committed) { starts.Add(len); len += c.Size; }
        starts.Add(len);
        if (from == len) return new Plan(blob, len, len, bl.ETag ?? "", len);
        int i = starts.BinarySearch(from);
        if (from < 0 || from > len || i < 0 || i >= starts.Count - 1) throw new ArgumentException($"{from} is not the start of a record of {blob}");
        int j = i + 1; while (j < starts.Count - 1 && starts[j + 1] - from <= max) j++;
        long end = starts[j];
        if (end - from > max && j == i + 1 && end - from > CapMax) throw new ArgumentException($"the record at {from} is {end - from} bytes, over the cap {CapMax}");
        return new Plan(blob, from, end, bl.ETag ?? "", len);
    }

    public void Map(WebApplication app, Func<HttpContext, bool> authorized)
    {
        static string Q(HttpContext c, string n) => c.Request.Query[n].ToString();
        async Task<IResult> Run(HttpContext c, string what, Func<Task<(IResult Res, long Bytes)>> f)
        {
            if (!authorized(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            Interlocked.Increment(ref requests); var sw = Stopwatch.StartNew(); long n = 0; int status = 200;
            try { var (res, b) = await f(); n = b; Interlocked.Add(ref bytes, b); return res; }
            catch (Moved e) { status = 412; return Results.Json(new { error = e.Message }, statusCode: 412); }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { status = 400; return Results.BadRequest(new { error = e.Message }); }
            catch (FileNotFoundException e) { status = 404; return Results.Json(new { error = e.Message }, statusCode: 404); }
            catch (OperationCanceledException) { status = 499; return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { status = 503; return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (Exception e) { status = 500; Log.Info($"serve: export {what} failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
            finally { Log.Info($"serve: export {what} {status} {n} B {sw.Elapsed.TotalMilliseconds:0} ms"); }
        }
        static IResult Json(JsonObject o) => Results.Text(o.ToJsonString(), "application/json");
        app.MapGet("/v1/export/clip/state", async (HttpContext c) => { return await Run(c, "clip-state", async () => { var o = await StateAsync(c.RequestAborted); return (Json(o), 0L); }); });
        app.MapGet("/v1/export/clip/blocks", async (HttpContext c) => { return await Run(c, "clip-blocks", async () => { var o = await BlocksAsync(Q(c, "blob"), c.RequestAborted); return (Json(o), 0L); }); });
        app.MapGet("/v1/export/clip/range", async (HttpContext c) => { return await Run(c, "clip-range", async () =>
        {
            long from = Q(c, "from") is { Length: > 0 } f ? long.Parse(f, CultureInfo.InvariantCulture) : 0;
            int max = Q(c, "max") is { Length: > 0 } m ? (int)Math.Min(long.Parse(m, CultureInfo.InvariantCulture), CapMax) : DefaultMax;
            var (r, body) = await StreamedRangeAsync(Q(c, "blob"), from, max, Q(c, "etag") is { Length: > 0 } e ? e : null, c.RequestAborted);
              c.Response.Headers["X-Seg-ETag"] = r.ETag; c.Response.Headers["X-Seg-Length"] = r.Length.ToString(CultureInfo.InvariantCulture); c.Response.Headers["X-Next-Offset"] = r.End.ToString(CultureInfo.InvariantCulture);
              return (body, body.Length);   // 2026-12-16: streamed in 1 MiB pieces, not one array
        }); });
    }
}
