using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>
/// 0.13.159 (owner 2026-12-06: the Cloudflare search copy in R2 is kept current by pulling only what is new, on demand, through the check server; no storage SAS at Cloudflare). Three GET routes of
/// `indexnode serve`, all behind the SERVE token only (never the search token), all read-only:
///   GET /v1/export/search/state                          the loaded version: version, meanVersion, logs [{seg,length}], live [{id,seg,offsets,frames,sha,etag,file}], catalog [{id,drama,title,channel,...}], removed [ids] (0.13.164: excluded from search, sorted) (gzip when accepted)
///   GET /v1/export/search/codes?seg=N&amp;from=OFF&amp;max=B    raw bytes of codes log segment N from OFF, whole parts only, at most B (default 32 MiB, cap 64 MiB), never past the version's length;
///                                                        X-Log-Length (the version's length of the segment), X-Next-Offset; 400 when OFF is not a part start. Served from the local copy of the log.
///   GET /v1/export/search/vectors/{id}                   the upload's frames file, exactly as stored, through the frames reader / cache; one Range (206); 404 for an id not in the version
/// "The version's length" of a segment is the end of the last part any of the version's pointers names in it: bytes appended after the version (a later build's parts) are never handed out.
/// </summary>
public sealed class SearchExport(Func<CancellationToken, Task<SearchData?>> loaded, FrameCodesCache codes, IStore store, Paths paths)
{
    public const int DefaultMax = 32 << 20, CapMax = 64 << 20;
    /// <summary>0.13.164: the uploads excluded from search: the state's "removed" (ids, sorted). Null: none.</summary>
    public SearchExclusions? Excluded { get; init; }
    long requests, bytes;
    public JsonObject Counters() => new() { ["requests"] = Interlocked.Read(ref requests), ["bytes"] = Interlocked.Read(ref bytes) };

    /// <summary>Per version: each segment's length covered by the version and its part starts (walked once over the local copy).</summary>
    sealed record SegInfo(long Length, long[] Starts, string Path);
    readonly SemaphoreSlim gate = new(1, 1);
    SearchData? segsFor; Dictionary<int, SegInfo> segs = new();

    async Task<SearchData> IndexAsync(CancellationToken ct) => await loaded(ct) ?? throw new FileNotFoundException("no search index is loaded");

    async Task<Dictionary<int, SegInfo>> SegmentsAsync(SearchData idx, CancellationToken ct)
    {
        if (ReferenceEquals(Volatile.Read(ref segsFor), idx)) return segs;
        await gate.WaitAsync(ct);
        try
        {
            if (ReferenceEquals(segsFor, idx)) return segs;
            var ptrs = idx.Uploads.Select(u => FrameCodes.ParsePointer(u.Codes)).Where(p => p != null).Select(p => p!.Value).ToList();
            var res = new Dictionary<int, SegInfo>();
            if (ptrs.Count > 0) await codes.ViewAsync(store, paths, idx, ct);   // brings the local copy up to the version (nothing is read when it already is)
            foreach (var g in ptrs.GroupBy(p => p.Segment).OrderBy(g => g.Key))
            {
                var path = await codes.LocalCopyAsync(idx.MeanVersion, g.Key, ct);
                using var fh = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long have = RandomAccess.GetLength(fh), length = 0; var h = new byte[FrameCodes.Fixed];
                foreach (var off in g.SelectMany(p => p.Offsets))
                {
                    if (RandomAccess.Read(fh, h, off) != h.Length) throw new InvalidDataException($"frame codes log {g.Key}: no part at {off} in the local copy ({have})");
                    length = Math.Max(length, off + FrameCodes.LengthAt(h));
                }
                var starts = new List<long>(); long o = 0;
                while (o < length && RandomAccess.Read(fh, h, o) == h.Length)
                {
                    int len = FrameCodes.LengthAt(h); if (len <= 0) break;
                    starts.Add(o); o += len;
                }
                if (o != length) throw new InvalidDataException($"frame codes log {g.Key}: the parts of the local copy end at {o}, not at the version's {length}");
                res[g.Key] = new SegInfo(length, [.. starts], path);
            }
            segs = res; Volatile.Write(ref segsFor, idx);
            return res;
        }
        finally { gate.Release(); }
    }

    // ---- state
    public async Task<JsonObject> StateAsync(CancellationToken ct)
    {
        var idx = await IndexAsync(ct); var sg = await SegmentsAsync(idx, ct);
        var live = new JsonArray(); var cat = new JsonArray();
        foreach (var u in idx.Uploads)
        {
            var p = FrameCodes.ParsePointer(u.Codes);
            live.Add(new JsonObject
            {
                ["id"] = u.Id, ["seg"] = p?.Segment, ["offsets"] = p == null ? null : new JsonArray(p.Value.Offsets.Select(x => (JsonNode?)x).ToArray()),
                ["frames"] = u.Frames, ["sha"] = u.Sha, ["etag"] = u.ETag.Length == 0 ? null : u.ETag, ["size"] = u.ZipSize,
            });
            var c = idx.Catalog?.Find(u.Id);
            cat.Add(new JsonObject
            {
                ["id"] = u.Id, ["drama"] = c?.GroupId ?? u.Group, ["title"] = c?.Title, ["channel"] = c?.Channel, ["canonical"] = c?.Canonical, ["groupOffset"] = c?.GroupOffset,
                ["duration"] = c?.DurationSeconds, ["language"] = c?.SpeechLanguage ?? u.SpeechLanguage,
            });
        }
        return new JsonObject
        {
            ["version"] = idx.Version, ["meanVersion"] = idx.MeanVersion, ["builtAt"] = idx.BuiltAt?.ToString("o", CultureInfo.InvariantCulture), ["codesMissing"] = idx.CodesMissing,
            ["logs"] = new JsonArray(sg.OrderBy(k => k.Key).Select(k => (JsonNode?)new JsonObject { ["seg"] = k.Key, ["length"] = k.Value.Length, ["parts"] = k.Value.Starts.Length }).ToArray()),
            ["live"] = live, ["catalog"] = cat,
            ["removed"] = new JsonArray((Excluded?.All() ?? []).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),   // 0.13.164: the contract with the Cloudflare copy: ids only, sorted
        };
    }

    // ---- codes
    public sealed record CodesSlice(byte[] Data, long LogLength, long Next);
    public sealed record CodesPlan(string Path, long From, long End, long LogLength);
    public async Task<CodesSlice> CodesAsync(int seg, long from, int max, CancellationToken ct)
    {
        var p = await CodesPlanAsync(seg, from, max, ct);
        if (p.End == p.From) return new CodesSlice([], p.LogLength, p.LogLength);
        var data = new byte[p.End - p.From]; ReadLocal(p, 0, data); return new CodesSlice(data, p.LogLength, p.End);
    }
    static void ReadLocal(CodesPlan p, long done, Span<byte> dest)
    {
        using var fh = File.OpenHandle(p.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int got = 0; while (got < dest.Length) { int n = RandomAccess.Read(fh, dest[got..], p.From + done + got); if (n <= 0) break; got += n; }
        if (got != dest.Length) throw new InvalidDataException($"frame codes log: the local copy is shorter than {p.End}");
    }
    /// <summary>2026-12-16: the step as a streamed body (1 MiB pieces off the local copy); same checks as <see cref="CodesAsync"/>.</summary>
    public async Task<(CodesPlan Plan, StreamedBody Body)> StreamedCodesAsync(int seg, long from, int max, CancellationToken ct)
    {
        var p = await CodesPlanAsync(seg, from, max, ct);
        return (p, new StreamedBody(p.End - p.From, (done, dest, t) => { ReadLocal(p, done, dest.Span); return Task.FromResult(dest.Length); }, "codes-seg" + seg, "codes"));
    }
    async Task<CodesPlan> CodesPlanAsync(int seg, long from, int max, CancellationToken ct)
    {
        if (max <= 0) max = DefaultMax; max = Math.Min(max, CapMax);
        var idx = await IndexAsync(ct); var sg = await SegmentsAsync(idx, ct);
        if (!sg.TryGetValue(seg, out var s)) throw new FileNotFoundException($"segment {seg} is not in search index version {idx.Version}");
        if (from == s.Length) return new CodesPlan(s.Path, from, from, s.Length);
        int i = Array.BinarySearch(s.Starts, from);
        if (from < 0 || from > s.Length || i < 0) throw new ArgumentException($"{from} is not the start of a part of segment {seg}");
        long end = from; int j = i;
        while (j < s.Starts.Length) { long next = j + 1 < s.Starts.Length ? s.Starts[j + 1] : s.Length; if (next - from > max) break; end = next; j++; }
        if (end == from) throw new ArgumentException($"max {max} is smaller than the part at {from} ({(i + 1 < s.Starts.Length ? s.Starts[i + 1] : s.Length) - from} bytes)");
        return new CodesPlan(s.Path, from, end, s.Length);
    }

    // ---- vectors
    public async Task<(FramesReader R, SearchUpload U)> VectorsAsync(string id, CancellationToken ct)
    {
        var idx = await IndexAsync(ct);
        var u = idx.Uploads.FirstOrDefault(x => x.Id == id) ?? throw new FileNotFoundException($"{id} is not in search index version {idx.Version}");
        try { return (await FramesReader.ForAsync(store, paths, u, 0, ct), u); }
        catch (StaleZipException) { return (await FramesReader.ForAsync(store, paths, u, 1, ct), u); }
    }

    /// <summary>A single "bytes=a-b" | "a-" | "-n" range of a file of <paramref name="size"/> bytes; null: no (usable) range header; throws for an unsatisfiable or multiple range.</summary>
    public static (long Start, long End)? ParseRange(string? header, long size)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var h = header.Trim(); if (!h.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return null;
        var spec = h[6..].Trim(); if (spec.Contains(',')) throw new NotSupportedException("one range only");
        int d = spec.IndexOf('-'); if (d < 0) throw new FormatException("bad range");
        string a = spec[..d].Trim(), b = spec[(d + 1)..].Trim(); long s, e;
        if (a.Length == 0) { long n = long.Parse(b, CultureInfo.InvariantCulture); if (n <= 0) throw new IndexOutOfRangeException(); s = Math.Max(0, size - n); e = size - 1; }
        else { s = long.Parse(a, CultureInfo.InvariantCulture); e = b.Length == 0 ? size - 1 : Math.Min(long.Parse(b, CultureInfo.InvariantCulture), size - 1); }
        if (s >= size || e < s) throw new IndexOutOfRangeException();
        return (s, e);
    }

    // ---- routes
    public void Map(WebApplication app, Func<HttpContext, bool> authorized)
    {
        static string Q(HttpContext c, string n) => c.Request.Query[n].ToString();
        async Task<IResult> Run(HttpContext c, string what, Func<Task<(IResult Res, long Bytes)>> f)
        {
            if (!authorized(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            Interlocked.Increment(ref requests); var sw = Stopwatch.StartNew(); long n = 0; int status = 200;
            try { var (res, b) = await f(); n = b; Interlocked.Add(ref bytes, b); status = (res as IStatusCodeHttpResult)?.StatusCode ?? 200; return res; }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { status = 400; return Results.BadRequest(new { error = e.Message }); }
            catch (FileNotFoundException e) { status = 404; return Results.Json(new { error = e.Message }, statusCode: 404); }
            catch (OperationCanceledException) { status = 499; return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { status = 503; return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (Exception e) { status = 500; Log.Info($"serve: export {what} failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
            finally { Log.Info($"serve: export {what} {status} {n} B {sw.Elapsed.TotalMilliseconds:0} ms"); }
        }
        // block bodies with a return, on purpose (see LookServer.Map)
        app.MapGet("/v1/export/search/state", async (HttpContext c) => { return await Run(c, "state", async () =>
        {
            var json = Encoding.UTF8.GetBytes((await StateAsync(c.RequestAborted)).ToJsonString());
            if (c.Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                var ms = new MemoryStream(); using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true)) gz.Write(json);
                c.Response.Headers.ContentEncoding = "gzip"; c.Response.Headers.Vary = "Accept-Encoding";
                var z = ms.ToArray(); return (Results.Bytes(z, "application/json"), z.LongLength);
            }
            return (Results.Bytes(json, "application/json"), json.LongLength);
        }); });
        app.MapGet("/v1/export/search/codes", async (HttpContext c) => { return await Run(c, "codes", async () =>
        {
            int seg = int.Parse(Q(c, "seg") is { Length: > 0 } s ? s : throw new ArgumentException("seg is required"), CultureInfo.InvariantCulture);
            long from = Q(c, "from") is { Length: > 0 } f ? long.Parse(f, CultureInfo.InvariantCulture) : 0;
            int max = Q(c, "max") is { Length: > 0 } m ? (int)Math.Min(long.Parse(m, CultureInfo.InvariantCulture), CapMax) : DefaultMax;
            var r = await CodesAsync(seg, from, max, c.RequestAborted);
            c.Response.Headers["X-Log-Length"] = r.LogLength.ToString(CultureInfo.InvariantCulture); c.Response.Headers["X-Next-Offset"] = r.Next.ToString(CultureInfo.InvariantCulture);
            return (Results.Bytes(r.Data, "application/octet-stream"), r.Data.LongLength);
        }); });
        app.MapGet("/v1/export/search/vectors/{id}", async (HttpContext c, string id) => { return await Run(c, "vectors", async () =>
        {
            var (r, u) = await VectorsAsync(id, c.RequestAborted);
            long size = r.ZipSize > 0 ? r.ZipSize : r.DataLength;
            c.Response.Headers.AcceptRanges = "bytes";
            if (!string.IsNullOrEmpty(r.Sha)) c.Response.Headers["X-Sha"] = r.Sha;
            if (!string.IsNullOrEmpty(r.ETag)) c.Response.Headers.ETag = r.ETag;
            (long Start, long End)? range;
            try { range = ParseRange(c.Request.Headers.Range.ToString(), size); }
            catch (Exception e) when (e is IndexOutOfRangeException or NotSupportedException or FormatException)
            {
                c.Response.Headers.ContentRange = $"bytes */{size}";
                return (Results.Json(new { error = "range not satisfiable (one range within the file)" }, statusCode: 416), 0);
            }
            if (range is { } rg)
            {
                var part = await r.ReadAsync(rg.Start, checked((int)(rg.End - rg.Start + 1)), c.RequestAborted);
                c.Response.Headers.ContentRange = $"bytes {rg.Start}-{rg.End}/{size}";
                return (new Status206(part), part.LongLength);
            }
            var all = await r.ReadAsync(0, checked((int)size), c.RequestAborted);
            return (Results.Bytes(all, "application/octet-stream"), all.LongLength);
        }); });
    }

    sealed class Status206(byte[] data) : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => 206;
        public async Task ExecuteAsync(HttpContext c) { c.Response.StatusCode = 206; c.Response.ContentType = "application/octet-stream"; c.Response.ContentLength = data.Length; await c.Response.Body.WriteAsync(data); }
    }
}
