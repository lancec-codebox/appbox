using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>
/// 2026-12-12 (owner: incremental copy of ALL formats; actors option A: whole files when the head moves): the actor index and the people index through the check server, serve token only, read-only.
///   GET /v1/export/actors/state                       {actors:{version,files:[{name,size,etag}]}, people:{version,files:[...]}}: the two head.json reads and one folder listing each (4 store ops)
///   GET /v1/export/actors/file?set=actors|people&amp;v=N&amp;name=F&amp;from=OFF&amp;max=B&amp;etag=E   bytes of one file of that version (names: actors uploads.json codes.bin vec.f16 mean.f32; people people.json identities.json),
///                                                     from OFF, at most B (default 32 MiB, cap 128 MiB); X-File-ETag, X-File-Length, X-Next-Offset; 412 when the file's ETag is not E. 2 store ops (1 folder listing to find the file, 1 ranged read conditional on E; E comes from the state).
/// A version's files are immutable once its head names it; the ETag condition still catches a rewritten file.
/// </summary>
public sealed class ActorExport(IStore store, Paths paths)
{
    public const int DefaultMax = 32 << 20, CapMax = 128 << 20;
    public static readonly string[] ActorFiles = ["uploads.json", "codes.bin", "vec.f16", "mean.f32"], PeopleFiles = ["people.json", "identities.json"];
    long requests, bytes;
    public JsonObject Counters() => new() { ["requests"] = Interlocked.Read(ref requests), ["bytes"] = Interlocked.Read(ref bytes) };

    async Task<JsonObject> SetAsync(string head, Func<int, string> dir, string[] names, CancellationToken ct)
    {
        var hc = await store.GetAsync(head, ct) ?? throw new FileNotFoundException(head + " is not in the store");
        int v = (int?)(JsonNode.Parse(System.Text.Encoding.UTF8.GetString(hc.Data)) as JsonObject)?["version"] ?? throw new InvalidDataException(head + ": no version");
        var d = dir(v); var l = (await store.ListAsync(d, false, true, ct)).ToDictionary(e => e.Name, e => e);
        return new JsonObject { ["version"] = v, ["files"] = new JsonArray(names.Where(n => l.ContainsKey(d + n)).Select(n => (JsonNode?)new JsonObject { ["name"] = n, ["size"] = l[d + n].Size, ["etag"] = l[d + n].ETag }).ToArray()) };
    }
    public async Task<JsonObject> StateAsync(CancellationToken ct) => new()
    {
        ["actors"] = await SetAsync(ActorsData.HeadFile(paths), v => ActorsData.VersionDir(paths, v), ActorFiles, ct),
        ["people"] = await SetAsync(PeopleIndex.HeadFile(paths), v => PeopleIndex.VersionDir(paths, v), PeopleFiles, ct),
    };

    public sealed record Slice(byte[] Data, string ETag, long Length, long Next);
    /// <summary>What a step covers: the blob, [From, From+Count), its ETag and the file's size.</summary>
    public sealed record Plan(string Blob, long From, int Count, string ETag, long Length);
    public async Task<Slice> FileAsync(string set, int v, string name, long from, int max, string? etag, CancellationToken ct)
    {
        var p = await PlanAsync(set, v, name, from, max, etag, ct);
        if (p.Count == 0) return new Slice([], p.ETag, p.Length, from);
        var r = await store.GetRangeAsync(p.Blob, p.From, p.Count, p.ETag.Length == 0 ? null : p.ETag, ct);
        if (r.Mismatch) throw new ClipExport.Moved($"{p.Blob} changed while it was read");
        if (r.Data == null || r.Data.Length != p.Count) throw new InvalidDataException($"{p.Blob}: range {p.From}+{p.Count} came back as {r.Data?.Length ?? -1} bytes");
        return new Slice(r.Data, p.ETag, p.Length, p.From + p.Count);
    }
    /// <summary>2026-12-16: the step as a streamed body (1 MiB pieces); same checks and answers as <see cref="FileAsync"/>.</summary>
    public async Task<(Plan Plan, StreamedBody Body)> StreamedFileAsync(string set, int v, string name, long from, int max, string? etag, CancellationToken ct)
    {
        var p = await PlanAsync(set, v, name, from, max, etag, ct);
        return (p, new StreamedBody(p.Count, async (done, dest, t) =>
        {
            var f = await store.GetRangeIntoAsync(p.Blob, p.From + done, dest, p.ETag.Length == 0 ? null : p.ETag, t);
            if (f.Mismatch) throw new ClipExport.Moved($"{p.Blob} changed while it was read");
            return f.Count;
        }, p.Blob, "actor"));
    }
    async Task<Plan> PlanAsync(string set, int v, string name, long from, int max, string? etag, CancellationToken ct)
    {
        string dir = set switch { "actors" => ActorsData.VersionDir(paths, v), "people" => PeopleIndex.VersionDir(paths, v), _ => throw new ArgumentException("set: actors or people") };
        if (!(set == "actors" ? ActorFiles : PeopleFiles).Contains(name)) throw new ArgumentException("name is not an exported file of " + set);
        if (v <= 0 || from < 0) throw new ArgumentException("v and from must be positive");
        if (max <= 0) max = DefaultMax; max = Math.Min(max, CapMax); var blob = dir + name;
        var e = (await store.ListAsync(blob, false, true, ct)).FirstOrDefault(x => x.Name == blob) ?? throw new FileNotFoundException(blob + " is not in the store");
        if (etag != null && e.ETag != etag) throw new ClipExport.Moved($"{blob} is now {e.ETag}, not {etag}");
        if (from > e.Size) throw new ArgumentException($"from {from} is past the end ({e.Size})");
        int n = (int)Math.Min(max, e.Size - from);
        return new Plan(blob, from, n, e.ETag ?? "", e.Size);
    }

    public void Map(WebApplication app, Func<HttpContext, bool> authorized)
    {
        static string Q(HttpContext c, string n) => c.Request.Query[n].ToString();
        async Task<IResult> Run(HttpContext c, string what, Func<Task<(IResult Res, long Bytes)>> f)
        {
            if (!authorized(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            Interlocked.Increment(ref requests); var sw = Stopwatch.StartNew(); long n = 0; int status = 200;
            try { var (res, b) = await f(); n = b; Interlocked.Add(ref bytes, b); return res; }
            catch (ClipExport.Moved e) { status = 412; return Results.Json(new { error = e.Message }, statusCode: 412); }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { status = 400; return Results.BadRequest(new { error = e.Message }); }
            catch (FileNotFoundException e) { status = 404; return Results.Json(new { error = e.Message }, statusCode: 404); }
            catch (OperationCanceledException) { status = 499; return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { status = 503; return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (Exception e) { status = 500; Log.Info($"serve: export {what} failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
            finally { Log.Info($"serve: export {what} {status} {n} B {sw.Elapsed.TotalMilliseconds:0} ms"); }
        }
        app.MapGet("/v1/export/actors/state", async (HttpContext c) => { return await Run(c, "actors-state", async () => (Results.Text((await StateAsync(c.RequestAborted)).ToJsonString(), "application/json"), 0L)); });
        app.MapGet("/v1/export/actors/file", async (HttpContext c) => { return await Run(c, "actors-file", async () =>
        {
            long from = Q(c, "from") is { Length: > 0 } f ? long.Parse(f, CultureInfo.InvariantCulture) : 0;
            int max = Q(c, "max") is { Length: > 0 } m ? (int)Math.Min(long.Parse(m, CultureInfo.InvariantCulture), CapMax) : DefaultMax;
            var (r, body) = await StreamedFileAsync(Q(c, "set"), int.Parse(Q(c, "v") is { Length: > 0 } vs ? vs : throw new ArgumentException("v is required"), CultureInfo.InvariantCulture), Q(c, "name"), from, max, Q(c, "etag") is { Length: > 0 } e ? e : null, c.RequestAborted);
              c.Response.Headers["X-File-ETag"] = r.ETag; c.Response.Headers["X-File-Length"] = r.Length.ToString(CultureInfo.InvariantCulture); c.Response.Headers["X-Next-Offset"] = (r.From + r.Count).ToString(CultureInfo.InvariantCulture);
              return (body, body.Length);   // 2026-12-16: streamed in 1 MiB pieces, not one array
        }); });
    }
}
