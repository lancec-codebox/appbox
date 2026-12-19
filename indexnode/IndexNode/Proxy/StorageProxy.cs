using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IndexNode;

/// <summary>Settings of the local storage proxy (config comes from its own environment, see <see cref="FromEnvironment"/>).</summary>
public sealed class ProxyOptions
{
    public string BlobSas { get; set; } = "";
    public string? TableSas { get; set; }
    /// <summary>The append blob (a name under the container) the ledger snapshots go to; empty = memory only.</summary>
    public string? Ledger { get; set; }
    public string Node { get; set; } = "";
    public string Round { get; set; } = "";
    public long EgressLimit { get; set; } = 300L * 1000 * 1000;
    public HashSet<string> ReadDeny { get; set; } = new(StringComparer.OrdinalIgnoreCase) { "video", "frames", "samples", "search" };
    public int Rpm { get; set; } = 1000;
    public int Burst { get; set; } = 3000;
    public bool RejectUnattributed { get; set; }
    public TimeSpan SnapshotEvery { get; set; } = TimeSpan.FromMinutes(5);
    public const int MaxUnattributedLines = 200;
    /// <summary>The clock (a fake in tests).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>How the token bucket waits (a fake in tests advances its clock).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (t, ct) => Task.Delay(t, ct);
    /// <summary>Where log lines go (stderr).</summary>
    public Action<string> Log { get; set; } = s => Console.Error.WriteLine(Redact.Sas(s));
    /// <summary>The HTTP client for Azure (tests give one that talks to a fake upstream).</summary>
    public HttpClient? Upstream { get; set; }

    public static ProxyOptions FromEnvironment(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        string? E(string n) => env(n) is { Length: > 0 } v ? v.Trim() : null;
        var o = new ProxyOptions
        {
            BlobSas = E("INDEXNODE_PROXY_BLOB_SAS") ?? throw new ArgumentException("storage-proxy: INDEXNODE_PROXY_BLOB_SAS (the container SAS URL) is required"),
            TableSas = E("INDEXNODE_PROXY_TABLE_SAS"), Ledger = E("INDEXNODE_PROXY_LEDGER"), Node = E("INDEXNODE_PROXY_NODE") ?? "", Round = E("INDEXNODE_PROXY_ROUND") ?? "",
            RejectUnattributed = string.Equals(E("INDEXNODE_PROXY_UNATTRIBUTED"), "reject", StringComparison.OrdinalIgnoreCase),
        };
        if (E("INDEXNODE_PROXY_EGRESS_LIMIT") is { } el) o.EgressLimit = long.Parse(el, System.Globalization.CultureInfo.InvariantCulture);
        if (E("INDEXNODE_PROXY_READ_DENY") is { } rd) o.ReadDeny = new(rd.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        if (E("INDEXNODE_PROXY_RPM") is { } rpm) o.Rpm = int.Parse(rpm, System.Globalization.CultureInfo.InvariantCulture);
        if (E("INDEXNODE_PROXY_BURST") is { } bu) o.Burst = int.Parse(bu, System.Globalization.CultureInfo.InvariantCulture);
        return o;
    }
}

/// <summary>Maps a blob path (inside the container) to its traffic class.</summary>
public static class ProxyClass
{
    public const string Table = "table";
    public static string OfBlob(string path)
    {
        path = path.TrimStart('/');
        if (path.StartsWith("index/videos/", StringComparison.Ordinal))
        {
            var seg = path["index/videos/".Length..].Split('/');
            if (seg.Length >= 2)
            {
                if (seg[1] == "sample" && seg.Length >= 3) return "samples";
                if (seg.Length == 2 && seg[1].StartsWith("video.", StringComparison.Ordinal)) return "video";
                if (seg.Length == 2 && seg[1] == "frames.zip") return "frames";
            }
            return "videos-small";
        }
        if (path.StartsWith("index/search/", StringComparison.Ordinal)) return "search";
        if (path.StartsWith("index/actors/", StringComparison.Ordinal) || path.StartsWith("index/people/", StringComparison.Ordinal)) return "actors";
        if (path.StartsWith("index/jobs/", StringComparison.Ordinal)) return "jobs";
        return "other";
    }
}

/// <summary>A token bucket: <c>rpm</c> tokens a minute, <c>burst</c> capacity. A dry bucket makes the caller wait (the token is reserved at once, so waiters queue in order).</summary>
public sealed class TokenBucket(int rpm, int burst, Func<DateTimeOffset> now)
{
    readonly object gate = new(); double tokens = burst; DateTimeOffset last = now();
    /// <summary>Takes one token; returns how long the caller must wait before it may go (zero = now).</summary>
    public TimeSpan Take()
    {
        lock (gate)
        {
            var t = now(); tokens = Math.Min(burst, tokens + Math.Max(0, (t - last).TotalSeconds) * rpm / 60.0); last = t;
            tokens -= 1;
            return tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-tokens * 60.0 / Math.Max(1, rpm));
        }
    }
}

/// <summary>"indexnode storage-proxy": the local HTTP proxy to Azure Blob and Table with a ledger and budgets (designs/serverless-processing-flow.md section 5). See docs/storage-proxy.md.</summary>
public sealed class StorageProxy : IAsyncDisposable
{
    sealed class Tally { public long BytesOut, BytesIn, Requests; public JsonObject ToJson() => new() { ["bytesOut"] = BytesOut, ["bytesIn"] = BytesIn, ["requests"] = Requests }; }
    readonly ProxyOptions o; readonly HttpClient http; readonly TokenBucket bucket;
    readonly string blobOrigin, blobContainerPath, blobSasQuery, tableOrigin, tableSasQuery;
    readonly object gate = new();
    readonly Tally total = new(), unattributed = new();
    readonly SortedDictionary<string, long> byVerb = new(), byClass = new();
    readonly SortedDictionary<string, Tally> byStage = new(), byUpload = new();
    readonly List<JsonObject> stages = new();
    long egressRefusals, tokenDelays; readonly HashSet<string> flagged = new();
    WebApplication? app; CancellationTokenSource? stop; Task? loop; bool ledgerBroken, ledgerReady; bool stopped;
    public string Url { get; private set; } = "";

    public StorageProxy(ProxyOptions options)
    {
        o = options; bucket = new(o.Rpm, o.Burst, o.Now);
        var b = new Uri(o.BlobSas); blobOrigin = b.GetLeftPart(UriPartial.Authority); blobContainerPath = b.AbsolutePath.TrimEnd('/'); blobSasQuery = b.Query.TrimStart('?');
        if (!string.IsNullOrEmpty(o.TableSas)) { var t = new Uri(o.TableSas); tableOrigin = t.GetLeftPart(UriPartial.Authority); tableSasQuery = t.Query.TrimStart('?'); } else { tableOrigin = ""; tableSasQuery = ""; }
        http = o.Upstream ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Starts the server on 127.0.0.1:port (0 = any free port; the real one is in <see cref="Url"/>).</summary>
    public async Task StartAsync(int port = 0)
    {
        var b = WebApplication.CreateSlimBuilder(); b.Logging.ClearProviders();
        b.WebHost.UseUrls($"http://127.0.0.1:{port}");
        b.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = null; k.Limits.MinRequestBodyDataRate = null; k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10); });
        app = b.Build();
        app.Run(HandleAsync);
        await app.StartAsync();
        Url = app.Urls.First().Replace("localhost", "127.0.0.1");
        stop = new(); loop = Task.Run(() => SnapshotLoop(stop.Token));
        if (string.IsNullOrEmpty(o.Ledger)) o.Log("storage-proxy: no INDEXNODE_PROXY_LEDGER: the ledger is kept in memory only (GET /_proxy/ledger)");
        o.Log($"storage-proxy: listening on {Url} (egress limit {o.EgressLimit} bytes, read-deny {string.Join(',', o.ReadDeny)}, {o.Rpm}/min burst {o.Burst}, unattributed: {(o.RejectUnattributed ? "reject" : "flag")})");
    }

    async Task SnapshotLoop(CancellationToken ct)
    {
        try { while (!ct.IsCancellationRequested) { await Task.Delay(o.SnapshotEvery, ct); await FlushAsync(false); } } catch (OperationCanceledException) { }
    }

    /// <summary>Stops the server, then writes the final ledger snapshot.</summary>
    public async Task StopAsync()
    {
        if (stopped) return; stopped = true;
        stop?.Cancel(); if (loop != null) try { await loop; } catch { }
        if (app != null) try { await app.StopAsync(); } catch { }
        await FlushAsync(true);
    }
    public async ValueTask DisposeAsync() { await StopAsync(); if (app != null) await app.DisposeAsync(); }

    // ------------------------------------------------------------------ ledger
    /// <summary>The cumulative snapshot as it is now.</summary>
    public JsonObject Snapshot(bool final)
    {
        lock (gate)
        {
            var j = new JsonObject
            {
                ["at"] = o.Now().ToString("o"), ["node"] = o.Node, ["round"] = o.Round, ["final"] = final,
                ["bytesOut"] = total.BytesOut, ["bytesIn"] = total.BytesIn,
                ["requests"] = new JsonObject { ["total"] = total.Requests, ["byVerb"] = Obj(byVerb), ["byClass"] = Obj(byClass) },
                ["byStage"] = TallyObj(byStage), ["byUpload"] = TallyObj(byUpload),
                ["unattributed"] = new JsonObject { ["requests"] = unattributed.Requests, ["bytesOut"] = unattributed.BytesOut, ["bytesIn"] = unattributed.BytesIn },
                ["budget"] = new JsonObject { ["egressLimit"] = o.EgressLimit, ["egressUsed"] = total.BytesOut, ["egressRefusals"] = egressRefusals, ["tokenDelays"] = tokenDelays },
                ["stages"] = new JsonArray(stages.Select(s => (JsonNode?)JsonNode.Parse(s.ToJsonString())).ToArray()),
            };
            return j;
        }
        static JsonObject Obj(SortedDictionary<string, long> d) { var r = new JsonObject(); foreach (var kv in d) r[kv.Key] = kv.Value; return r; }
        static JsonObject TallyObj(SortedDictionary<string, Tally> d) { var r = new JsonObject(); foreach (var kv in d) r[kv.Key] = kv.Value.ToJson(); return r; }
    }

    /// <summary>Appends one snapshot line to the ledger append blob (creates it if missing). A blob that is not an append blob is logged once; counting goes on in memory.</summary>
    public async Task FlushAsync(bool final)
    {
        if (string.IsNullOrEmpty(o.Ledger) || ledgerBroken) return;
        try
        {
            var line = Encoding.UTF8.GetBytes(Snapshot(final).ToJsonString() + "\n");
            if (!ledgerReady)
            {
                using var c = Req(HttpMethod.Put, LedgerUri(null)); c.Headers.TryAddWithoutValidation("x-ms-blob-type", "AppendBlob"); c.Headers.TryAddWithoutValidation("If-None-Match", "*"); c.Content = new ByteArrayContent([]);
                using var cr = await http.SendAsync(c);
                if (cr.StatusCode != HttpStatusCode.Created && cr.StatusCode != HttpStatusCode.Conflict && cr.StatusCode != HttpStatusCode.PreconditionFailed) { o.Log($"storage-proxy: the ledger could not be created (HTTP {(int)cr.StatusCode}); counting in memory"); return; }
                ledgerReady = true;
            }
            using var r = Req(HttpMethod.Put, LedgerUri("comp=appendblock")); r.Content = new ByteArrayContent(line);
            using var resp = await http.SendAsync(r);
            if (resp.StatusCode == HttpStatusCode.Conflict) { ledgerBroken = true; o.Log("storage-proxy: the ledger blob is not an append blob (HTTP 409); counting in memory only"); }
            else if (!resp.IsSuccessStatusCode) o.Log($"storage-proxy: the ledger append failed (HTTP {(int)resp.StatusCode})");
        }
        catch (Exception e) when (e is not OperationCanceledException) { o.Log("storage-proxy: the ledger write failed: " + e.GetType().Name); }
    }
    static HttpRequestMessage Req(HttpMethod m, Uri u) { var r = new HttpRequestMessage(m, u); r.Headers.TryAddWithoutValidation("x-ms-version", Protocol.ApiVersion); return r; }
    Uri LedgerUri(string? extra) => new($"{blobOrigin}{blobContainerPath}/{string.Join('/', o.Ledger!.Split('/').Select(Uri.EscapeDataString))}{JoinQuery(extra, blobSasQuery)}");
    static string JoinQuery(params string?[] parts) { var q = string.Join('&', parts.Where(s => !string.IsNullOrEmpty(s))); return q.Length == 0 ? "" : "?" + q; }

    // ------------------------------------------------------------------ requests
    static readonly HashSet<string> SkipRequest = new(StringComparer.OrdinalIgnoreCase) { "Host", "Connection", "Keep-Alive", "Transfer-Encoding", "Expect", "Proxy-Connection", "Upgrade", "X-Stage", "X-Upload", "Content-Length" };
    static readonly HashSet<string> SkipResponse = new(StringComparer.OrdinalIgnoreCase) { "Transfer-Encoding", "Connection", "Keep-Alive", "Proxy-Connection" };

    async Task HandleAsync(HttpContext ctx)
    {
        var req = ctx.Request; var raw = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? req.Path.Value + req.QueryString.Value;
        var qi = raw.IndexOf('?'); var rawPath = qi < 0 ? raw : raw[..qi]; var query = qi < 0 ? "" : raw[(qi + 1)..];
        var verb = req.Method.ToUpperInvariant();
        if (rawPath == "/_proxy/mark") { await MarkAsync(ctx); return; }
        if (rawPath == "/_proxy/ledger") { await Json(ctx, 200, Snapshot(false)); return; }
        bool isBlob = rawPath.StartsWith("/blob/", StringComparison.Ordinal) || rawPath == "/blob", isTable = rawPath.StartsWith("/table/", StringComparison.Ordinal) || rawPath == "/table";
        if (!isBlob && !isTable) { await Json(ctx, 404, new JsonObject { ["error"] = "unknown route" }); return; }
        if (isTable && tableOrigin.Length == 0) { await Json(ctx, 404, new JsonObject { ["error"] = "no table configured" }); return; }
        var rest = rawPath[(isBlob ? 5 : 6)..].TrimStart('/');   // still percent-encoded
        var decoded = Uri.UnescapeDataString(rest);
        var cls = isTable ? ProxyClass.Table : ProxyClass.OfBlob(decoded);
        var stage = req.Headers["X-Stage"].ToString(); var upload = req.Headers["X-Upload"].ToString();
        bool attributed = stage.Length > 0;
        if (!attributed)
        {
            bool newLine; lock (gate) newLine = flagged.Count < ProxyOptions.MaxUnattributedLines && flagged.Add(verb + " " + cls + " " + (isTable ? "table/" : "") + decoded);
            if (newLine) o.Log($"storage-proxy: UNATTRIBUTED {verb} {cls} {(isTable ? "table/" : "")}{decoded}");
            if (o.RejectUnattributed)
            {
                Count(verb, cls, stage, upload, false, 0, 0);
                await Json(ctx, 400, new JsonObject { ["error"] = "unattributed: send X-Stage", ["class"] = cls, ["path"] = decoded }); return;
            }
        }
        bool isGet = verb == "GET";
        if (isGet && o.ReadDeny.Contains(cls))
        {
            o.Log($"storage-proxy: read denied: {cls} {decoded}");
            Count(verb, cls, stage, upload, attributed, 0, 0);
            await Json(ctx, 403, new JsonObject { ["error"] = "read denied", ["class"] = cls, ["path"] = decoded }); return;
        }
        bool refuse; lock (gate) refuse = isGet && total.BytesOut >= o.EgressLimit;
        if (refuse) { await RefuseEgress(ctx, verb, cls, stage, upload, attributed, decoded); return; }

        var wait = bucket.Take();
        if (wait > TimeSpan.Zero) { lock (gate) tokenDelays++; await o.Delay(wait, ctx.RequestAborted); }

        // ---- forward
        Uri target; bool batch = false;
        if (isBlob) target = new Uri($"{blobOrigin}{blobContainerPath}{(rest.Length > 0 ? "/" + rest : "")}{JoinQuery(query, blobSasQuery)}");
        else { target = new Uri($"{tableOrigin}/{rest}{JoinQuery(query, tableSasQuery)}"); batch = decoded.StartsWith("$batch", StringComparison.Ordinal) && verb == "POST"; }
        using var up = new HttpRequestMessage(new HttpMethod(req.Method), target);
        CountingStream? body = null; HttpContent? content = null;
        bool hasBody = (req.ContentLength ?? 0) > 0 || req.Headers.ContainsKey("Transfer-Encoding");
        long bytesIn = 0;
        if (batch)
        {   // a table batch names its operations by absolute URL (and needs the SAS on each): point them at the account (a few KB; buffered)
            using var ms = new MemoryStream(); await req.Body.CopyToAsync(ms, ctx.RequestAborted); bytesIn = ms.Length;
            var text = RewriteBatch(Encoding.UTF8.GetString(ms.ToArray()), $"{req.Scheme}://{req.Host}/table", tableOrigin, tableSasQuery);
            content = new StringContent(text, new UTF8Encoding(false)); content.Headers.Remove("Content-Type");
        }
        else if (hasBody)
        {
            body = new CountingStream(req.Body); content = new StreamContent(body, 81920);
            if (req.ContentLength is { } cl) content.Headers.ContentLength = cl;
        }
        else if (verb is "PUT" or "POST") content = new ByteArrayContent([]);
        up.Content = content;
        foreach (var h in req.Headers)
        {
            if (SkipRequest.Contains(h.Key)) continue;
            var vals = h.Value.Select(v => v ?? "").ToArray();
            if (!up.Headers.TryAddWithoutValidation(h.Key, vals) && content != null) content.Headers.TryAddWithoutValidation(h.Key, vals);
        }
        HttpResponseMessage resp;
        try { resp = await http.SendAsync(up, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted); }
        catch (OperationCanceledException) { Count(verb, cls, stage, upload, attributed, body?.Count ?? bytesIn, 0); return; }
        catch (Exception e) { o.Log($"storage-proxy: upstream error for {verb} {cls} {decoded}: {e.GetType().Name}"); Count(verb, cls, stage, upload, attributed, body?.Count ?? bytesIn, 0); await Json(ctx, 502, new JsonObject { ["error"] = "upstream", ["class"] = cls, ["path"] = decoded }); return; }
        using (resp)
        {
            var len = resp.Content.Headers.ContentLength;
            if (isGet && resp.IsSuccessStatusCode && len is { } l)
            {
                bool over; lock (gate) over = total.BytesOut + l > o.EgressLimit;
                if (over) { Count(verb, cls, stage, upload, attributed, body?.Count ?? bytesIn, 0); await RefuseEgress(ctx, verb, cls, stage, upload, attributed, decoded, counted: true); return; }
            }
            ctx.Response.StatusCode = (int)resp.StatusCode;
            foreach (var h in resp.Headers.Concat(resp.Content.Headers)) if (!SkipResponse.Contains(h.Key)) ctx.Response.Headers[h.Key] = h.Value.ToArray();
            long outBytes = 0;
            try
            {
                if (verb != "HEAD")
                {
                    using var s = await resp.Content.ReadAsStreamAsync(ctx.RequestAborted); var buf = new byte[81920]; int n;
                    while ((n = await s.ReadAsync(buf, ctx.RequestAborted)) > 0) { await ctx.Response.Body.WriteAsync(buf.AsMemory(0, n), ctx.RequestAborted); outBytes += n; }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or HttpRequestException) { }
            Count(verb, cls, stage, upload, attributed, body?.Count ?? bytesIn, outBytes);
        }
    }

    static readonly Regex BatchLine = new(@"^(GET|POST|PUT|MERGE|PATCH|DELETE) (\S+) (HTTP/1\.1)(?=\r?$)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    internal static string RewriteBatch(string body, string proxyBase, string tableOrigin, string sasQuery) =>
        BatchLine.Replace(body, m =>
        {
            var url = m.Groups[2].Value; if (url.StartsWith(proxyBase, StringComparison.OrdinalIgnoreCase)) url = tableOrigin + url[proxyBase.Length..];
            if (sasQuery.Length > 0 && !url.Contains("sig=", StringComparison.Ordinal)) url += (url.Contains('?') ? "&" : "?") + sasQuery;
            return $"{m.Groups[1].Value} {url} {m.Groups[3].Value}";
        });

    async Task RefuseEgress(HttpContext ctx, string verb, string cls, string stage, string upload, bool attributed, string path, bool counted = false)
    {
        lock (gate) egressRefusals++;
        o.Log($"storage-proxy: egress budget refused {verb} {cls} {path} (used {total.BytesOut} of {o.EgressLimit})");
        if (!counted) Count(verb, cls, stage, upload, attributed, 0, 0);
        await Json(ctx, 507, new JsonObject { ["error"] = "egress budget", ["class"] = cls, ["path"] = path });
    }

    static void Bump(SortedDictionary<string, long> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;
    void Count(string verb, string cls, string stage, string upload, bool attributed, long bytesIn, long bytesOut)
    {
        lock (gate)
        {
            total.Requests++; total.BytesIn += bytesIn; total.BytesOut += bytesOut; Bump(byVerb, verb); Bump(byClass, cls);
            if (!attributed) { unattributed.Requests++; unattributed.BytesIn += bytesIn; unattributed.BytesOut += bytesOut; }
            else Add(byStage, stage, bytesIn, bytesOut);
            if (upload.Length > 0) Add(byUpload, upload, bytesIn, bytesOut);
        }
        static void Add(SortedDictionary<string, Tally> d, string k, long i, long o2) { if (!d.TryGetValue(k, out var t)) d[k] = t = new(); t.Requests++; t.BytesIn += i; t.BytesOut += o2; }
    }

    async Task MarkAsync(HttpContext ctx)
    {
        if (ctx.Request.Method != "POST") { await Json(ctx, 405, new JsonObject { ["error"] = "POST only" }); return; }
        JsonObject? j; try { j = (await JsonNode.ParseAsync(ctx.Request.Body)) as JsonObject; } catch (JsonException) { j = null; }
        var stage = j?["stage"]?.ToString(); var ev = j?["event"]?.ToString().ToLowerInvariant();
        if (string.IsNullOrEmpty(stage) || ev is not ("start" or "end")) { await Json(ctx, 400, new JsonObject { ["error"] = "mark needs {stage, lane, upload, event: start|end}" }); return; }
        var lane = j?["lane"]?.ToString() ?? ""; var upload = j?["upload"]?.ToString() ?? ""; var at = o.Now().ToString("o");
        lock (gate)
        {
            if (ev == "start") stages.Add(new JsonObject { ["stage"] = stage, ["lane"] = lane, ["upload"] = upload, ["startedAt"] = at, ["endedAt"] = null });
            else
            {
                var open = stages.LastOrDefault(s => s["endedAt"] == null && (string?)s["stage"] == stage && (string?)s["lane"] == lane && (string?)s["upload"] == upload);
                if (open != null) open["endedAt"] = at; else stages.Add(new JsonObject { ["stage"] = stage, ["lane"] = lane, ["upload"] = upload, ["startedAt"] = null, ["endedAt"] = at });
            }
        }
        ctx.Response.StatusCode = 204;
    }

    static async Task Json(HttpContext ctx, int status, JsonNode body) { ctx.Response.StatusCode = status; ctx.Response.ContentType = "application/json"; await ctx.Response.WriteAsync(body.ToJsonString()); }

    sealed class CountingStream(Stream inner) : Stream
    {
        public long Count;
        public override int Read(byte[] b, int o, int c) { var n = inner.Read(b, o, c); Count += n; return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> m, CancellationToken ct = default) { var n = await inner.ReadAsync(m, ct); Count += n; return n; }
        public override async Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) { var n = await inner.ReadAsync(b.AsMemory(o, c), ct); Count += n; return n; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
