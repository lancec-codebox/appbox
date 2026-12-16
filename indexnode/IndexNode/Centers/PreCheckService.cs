using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IndexNode;

/// <summary>
/// The query service (`indexnode serve`): the pre-check analysis and the screenshot search, warm. POST /v1/precheck takes multipart (meta JSON, frames JPEGs in time order, audio clip, optional excludeSelf)
/// and answers with the precheck.json body; POST /v1/search takes an image or a vector and answers with the best frames; GET /v1/health. Reads the store (search index, member blocks, downloaded.json of a match), never writes to it.
/// </summary>
public sealed class PreCheckServer(PreCheckAnalyzer analyzer, SearchIndexCache index, IStore store, Paths paths, BlockCache blocks, PreCheckSettings settings, int threads, string version, int concurrency = 2)
{
    public const int MaxFrames = 200;
    readonly SemaphoreSlim slots = new(Math.Max(1, concurrency));
    /// <summary>2026-12-13: the CPU-heavy parts (frame decode, SSCD embedding) of every check are bounded by this (the same count as the slots); a sample check holds no slot while it waits on the streamed codes scan, so the checks of one pass join one scan's batch.</summary>
    readonly SemaphoreSlim cpu = Share(analyzer, concurrency);
    /// <summary>2026-12-13: the threads one check's decode and embedding use: the server's threads split over the checks the gate lets run at once, so they fill the cores and no more (measured on 4 cores: gate 2/3/4 take the same time, 4 threads each at 2 at once oversubscribed).</summary>
    int CheckThreads => Math.Max(1, threads / Math.Max(1, concurrency));
    static SemaphoreSlim Share(PreCheckAnalyzer a, int n) { var g = new SemaphoreSlim(Math.Max(1, n)); a.CpuGate ??= g; return a.CpuGate; }
    readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    int indexVersion = -1; long requests, failures, searches;
    /// <summary>2026-12-16: where the failures are kept for /v1/health (failureRing) and logged as "serve: FAILURE" lines; the process's ring unless a test gives its own.</summary>
    public FailureRing Ring { get; init; } = FailureRing.Shared;
    /// <summary>2026-12-16: every increment of the failures counter goes through here: the counter, and a ring entry (type name, redacted message) for the route.</summary>
    void NoteFailure(string where, Exception e) { Interlocked.Increment(ref failures); Ring.Record(where, e); }
    /// <summary>0.13.208: every increment of the failures counter writes one log line (the route and the error class, never the message: it can carry a URL), so the counter is always explainable from the log. The routes' answers are unchanged.</summary>
    void CountFailure(string route, Exception e) { NoteFailure(route, e); Log.Info($"serve: {route} answered {(e is ArgumentException or JsonException or InvalidDataException or BadHttpRequestException or FormatException or OverflowException ? "400" : e is StorageBudgetExceeded ? "503" : e is InvalidOperationException ? "404/422" : "error")}: {e.GetType().Name}"); }
    /// <summary>0.13.55: when the published search index this serve looks things up in was built (its own cache: head.yaml is looked at every few minutes).</summary>
    public async Task<DateTimeOffset?> IndexBuiltAtAsync(CancellationToken ct) => (await index.GetAsync(store, paths, ct))?.BuiltAt;

    /// <summary>The index through the 5-minute conditional re-check; the block cache is dropped the moment a new version shows up.</summary>
    public async Task<SearchData?> IndexAsync(CancellationToken ct)
    {
        var idx = await index.GetAsync(store, paths, ct);
        NoteVersion(idx?.Version ?? 0);
        if (idx != null) await Excluded.RefreshAsync(store, idx.Version, ct);   // 0.13.164: one table query per index version seen, none otherwise
        return idx;
    }
    void NoteVersion(int v) { var old = Interlocked.Exchange(ref indexVersion, v); if (old != -1 && old != v) { blocks.Clear(); Log.Info($"serve: search index v{old} -> v{v}, block cache cleared"); } }

    /// <summary>0.13.31 (serve --warm): fetches every frames file of the loaded index into the local cache, whole, one GET each, paced by <paramref name="pacer"/> (one-off at start; files already cached cost nothing). Returns (fetched, alreadyCached, failed).</summary>
    public static async Task<(int Fetched, int Cached, int Failed)> WarmFramesAsync(IStore store, SearchData? idx, OpPacer? pacer, Action<string>? progress, CancellationToken ct)
    {
        var fc = FramesCache.Current;
        if (fc == null || idx == null) return (0, 0, 0);
        int fetched = 0, cached = 0, failed = 0, done = 0;
        foreach (var u in idx.Uploads)
        {
            ct.ThrowIfCancellationRequested();
            if (u.File == null) continue;
            if (File.Exists(fc.PathOf(u.File, u.Sha, u.ZipSize))) { cached++; continue; }
            if (pacer != null) await pacer.WaitAsync(ct);
            try { var (p, f) = await fc.LocalOrFetchAsync(store, u.File, u.Sha, u.ZipSize, ct); if (p != null && f) fetched++; else if (p != null) cached++; else failed++; }
            catch (Exception e) when (e is not OperationCanceledException) { failed++; Log.Info($"serve: warm {u.File}: {e.Message}"); if (StoreMeter.Current.Tripped) { await Task.Delay(TimeSpan.FromSeconds(5), ct); } }
            if (++done % 50 == 0) progress?.Invoke($"serve: warm {fetched} fetched, {cached} cached, {failed} failed of {idx.Uploads.Count}");
        }
        return (fetched, cached, failed);
    }

    /// <summary>Re-checks the index every <paramref name="every"/> until cancelled (so a new version is swapped in without waiting for a request).</summary>
    public async Task RefreshLoopAsync(TimeSpan every, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(every, ct); await IndexAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Log.Info("serve: index refresh failed: " + e.Message); }
        }
    }

    /// <summary>0.13.21 (POST /v1/check): the bearer token (serve.token / INDEXNODE_SERVE_TOKEN); null or empty: /v1/check answers 401 to everyone.</summary>
    public string? Token { get; init; }
    /// <summary>0.13.58: when set (env INDEXNODE_SEARCH_TOKEN), POST /v1/search needs `Authorization: Bearer <it>`: the site's Worker is the only caller. Not set: /v1/search is open, as before.</summary>
    public string? SearchToken { get; init; }
    /// <summary>2026-12-10 (owner decision): text-to-image search over the MetaCLIP clip segments: POST /v1/clip/search and GET /v1/clip/frame (also under /api/...), serve token or search token (a ?token= query token too: an img tag cannot send a header), CORS for <see cref="ClipOrigins"/> on those routes only.</summary>
    public ClipSegmentSearch? ClipText { get; init; }
    public ClipFrames? ClipFrameReader { get; init; }
    /// <summary>The origins allowed to call /v1/clip/* from a browser (env INDEXNODE_CLIP_ORIGINS or --clip-origins, comma-separated; empty: no CORS headers).</summary>
    public string[] ClipOrigins { get; init; } = [];
    void MapClip(WebApplication app, ClipSegmentSearch clip)
    {
        bool Ok(HttpContext c) { Interlocked.Increment(ref requests); return TokenOk(c) || SearchTokenOk(c); }
        IResult Fail(Exception e) => e switch
        {
            ArgumentException or FormatException or JsonException or InvalidDataException or BadHttpRequestException => Results.BadRequest(new { error = e.Message }),
            FileNotFoundException => Results.Json(new { error = e.Message }, statusCode: 404),
            OperationCanceledException => Results.StatusCode(499),
            _ => LogFail(e),
        };
        IResult LogFail(Exception e) { NoteFailure("clip", e); Log.Info("serve: clip failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        bool QueryOk(HttpContext c) => c.Request.Query["token"].ToString() is { Length: > 0 } qt && QueryTokenOk(qt);
        foreach (var pre in new[] { "", "/api" })
        {   // the owner's page is hexad local app "clip", whose api/... hexad forwards here without the Authorization header: the same routes under /api, the token as ?token=
            app.MapPost(pre + "/v1/clip/search", async (HttpContext c) =>
            {
                if (!Ok(c) && !QueryOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
                try
                {
                    var body = await JsonNode.ParseAsync(c.Request.Body, cancellationToken: c.RequestAborted) as JsonObject ?? throw new ArgumentException("a JSON object expected: {\"q\":\"...\",\"k\":50}");
                    string q = (string?)body["q"] ?? ""; int k = (int?)body["k"] ?? 50, pd = (int?)body["perDrama"] ?? 0;
                    string mode = ((string?)body["mode"] ?? "codes").ToLowerInvariant();
                    if (mode == "exact") throw new ArgumentException("mode exact is not served: it would read every vector (about 1 KB a frame), far beyond the check step's store operations; use mode codes (sign codes, then the full vectors of the best candidates), or `indexnode clip search --exact` on a local copy");
                    if (mode != "codes") throw new ArgumentException("mode must be codes");
                    var res = await clip.SearchAsync(q, k, pd, c.RequestAborted, (int?)body["rerank"]);
                    return Results.Text(res.ToJsonString(), "application/json");
                }
                catch (Exception e) { return Fail(e); }
            });
            app.MapGet(pre + "/v1/clip/frame", async (HttpContext c) =>
            {
                if (!Ok(c) && !QueryOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
                try
                {
                    var q = c.Request.Query; var fr = ClipFrameReader ?? throw new FileNotFoundException("no frame reader");
                    var jpg = await fr.FrameAsync(paths, q["upload"].ToString(), q["chunk"].ToString(), long.Parse(q["off"].ToString(), System.Globalization.CultureInfo.InvariantCulture), int.Parse(q["len"].ToString(), System.Globalization.CultureInfo.InvariantCulture), c.RequestAborted);
                    c.Response.Headers.CacheControl = "private, max-age=86400";
                    return Results.Bytes(jpg, "image/jpeg");
                }
                catch (Exception e) { return Fail(e); }
            });
        }
    }
    bool QueryTokenOk(string t)
    {
        var h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(t.Trim()));
        foreach (var want in new[] { Token, SearchToken })
            if (!string.IsNullOrEmpty(want) && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(h, System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(want)))) return true;
        return false;
    }
    /// <summary>0.13.62: frames around a moment and the actor lookup (GET /v1/frames, POST /v1/actors/search, GET /v1/actors/...), for a person's search page. They need the serve token or the search token; with neither set they answer 401.</summary>
    public LookServer? Look { get; init; }
    /// <summary>0.13.164: the uploads excluded from search (searchExcluded or aiVerdict ai in the videos table; see <see cref="SearchExclusions"/>).</summary>
    public SearchExclusions Excluded { get; } = new();
    /// <summary>0.13.150 (`serve --capture-searches`): every scene search's picture and answer are kept (see <see cref="SearchCapture"/>). Null: nothing is kept.</summary>
    public SearchCapture? Capture { get; set; }
    /// <summary>0.13.69: the local copy of the frame codes log and the view of the loaded version (route=frames).</summary>
    public FrameCodesCache Codes { get; init; } = new(Path.Combine(NodeConfig.ConfigDir(), "frame-codes"));
    /// <summary>0.13.159: GET /v1/export/search/state|codes|vectors (the Cloudflare search copy pulls what is new through here; serve token only).</summary>
    public SearchExport Export => export ??= new SearchExport(async ct => index.Loaded ?? await IndexAsync(ct), Codes, store, paths) { Excluded = Excluded };
    SearchExport? export;
    /// <summary>2026-12-12: GET /v1/export/clip/state|blocks|range (the clip segments read from the store itself, ETag-checked; serve token only). Null: no routes.</summary>
    public ClipExport? ClipOut { get; init; }
    /// <summary>2026-12-12: GET /v1/export/actors/state|file (whole files of the actor and people indexes, ETag-checked; serve token only).</summary>
    public ActorExport? ActorOut { get; init; }
    /// <summary>2026-12-12: the phone-triggered sync of the Cloudflare search copy (env INDEXNODE_SYNC_URL + INDEXNODE_SYNC_TRIGGER_KEY). Null: no route.</summary>
    public SyncTrigger? Sync { get; init; }
    bool SearchTokenOk(HttpContext c) => !string.IsNullOrEmpty(SearchToken) && c.Request.Headers.Authorization.ToString() is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(auth[7..].Trim()), System.Text.Encoding.UTF8.GetBytes(SearchToken));
    public Tools? Tools { get; init; }
    /// <summary>The analyzer /v1/check runs (default: the server's own); tests put a fake one.</summary>
    public IPreCheckAnalyzer? CheckAnalyzer { get; init; }
    PreCheckStage? checkStage; long checks;

    /// <summary>2026-12-13: the step times of the last <see cref="StepWindow"/> checks (seconds: fetch, frames = decode, sscd, lookup = scan queue + scan + the rest of the lookup, ai, aiFaces, members, speech, total); health shows their mean.</summary>
    const int StepWindow = 50; readonly Queue<Dictionary<string, double>> recentSteps = new(); readonly object stepLock = new();
    static readonly string[] StepKeys = ["fetch", "frames", "sscd", "scanQueue", "scan", "lookupOther", "ai", "aiFaces", "members", "speech", "other", "total"];
    /// <summary>One check's time split in seconds. scanQueue (waiting for a scan to start) and scan (the scan's own time, ScanMs: it does not include the wait) come from the streamed scan; lookupOther is the rest of the lookup (vote, exact vectors); other is what no step accounts for.</summary>
    public static Dictionary<string, double> StepSplit(JsonObject? secs)
    {
        double G(string k) => secs?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0;
        double q = G("scanQueueMs") / 1000, sc = G("lookupScan"), total = G("total");
        var d = new Dictionary<string, double> { ["fetch"] = G("fetch"), ["frames"] = G("frames"), ["sscd"] = G("sscd"), ["scanQueue"] = q, ["scan"] = sc, ["lookupOther"] = Math.Max(0, G("lookup") - sc - q), ["ai"] = G("ai"), ["aiFaces"] = G("aiFaces"), ["members"] = G("members"), ["speech"] = G("speech"), ["total"] = total };
        d["other"] = Math.Max(0, total - d.Where(kv => kv.Key != "total").Sum(kv => kv.Value));
        d["vectorsFromNode"] = G("vectorsFromNode");   // 2026-12-13: 1 when the check used the node's vectors file (not a time: StepMeans counts it, StepText names it)
        return d;
    }
    void NoteSteps(Dictionary<string, double> d) { lock (stepLock) { recentSteps.Enqueue(d); while (recentSteps.Count > StepWindow) recentSteps.Dequeue(); } }
    JsonObject? StepMeans() { lock (stepLock) { if (recentSteps.Count == 0) return null; var o = new JsonObject { ["checks"] = recentSteps.Count }; foreach (var k in StepKeys) o[k] = Math.Round(recentSteps.Average(x => x.GetValueOrDefault(k)), 2); o["vectorsFromNode"] = recentSteps.Count(x => x.GetValueOrDefault("vectorsFromNode") > 0); return o; } }
    static string StepText(Dictionary<string, double> d) => string.Join(" ", StepKeys.Where(k => d.GetValueOrDefault(k) >= 0.05 || k == "total").Select(k => k + " " + d[k].ToString("0.0"))) + (d.GetValueOrDefault("vectorsFromNode") > 0 ? "; vectors from node" : "; vectors computed here");
    /// <summary>0.13.26: the download service (serve --download-service): set, the two /v1/download endpoints answer; otherwise 404.</summary>
    public DownloadService? Downloads { get; set; }
    /// <summary>2026-12-16: the catalog and groups of the current index version for GET /v1/index/recent (head.yaml looked at most every 5 minutes, the two files read once per version).</summary>
    readonly RecentCache recent = new(TimeSpan.FromMinutes(5));
    /// <summary>0.13.158: fleet control (the download service host sets it).</summary>
    public FleetController? Fleet { get; set; }
    /// <summary>Where the downloaders' work queue lives: the container URL (no SAS, no credential) and the path.</summary>
    public string? ContainerUrl { get; set; }

    async Task<IResult> FleetCall(HttpContext c, Func<FleetController, Task<IResult>> f)
    {
        if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
        if (Fleet == null) return Results.Json(new { error = "this serve does not run the download service (fleet control lives there)" }, statusCode: 404);
        try { return await f(Fleet); }
        catch (Exception e) when (e is ArgumentException or System.Text.Json.JsonException or InvalidOperationException) { return Results.BadRequest(new { error = e.Message }); }
        catch (OperationCanceledException) { return Results.StatusCode(499); }
        catch (Exception e) { NoteFailure("fleet", e); Log.Info("serve: fleet failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
    }
    bool TokenOk(HttpContext c)
    {
        var t = Token; if (string.IsNullOrEmpty(t)) return false;
        var h = c.Request.Headers.Authorization.ToString();
        if (!h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var a = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(h[7..].Trim())); var b = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(t));
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);   // constant time (both hashed to the same length)
    }

    /// <summary>The inline sample check: the sample files the sample stage uploaded (index/videos/&lt;id&gt;/sample/) read from the store, the same two-segment decision as the check stage, the full record back. WRITES NOTHING (the caller holds the lease and writes video.json and the queue lines). Runs in a step scope of the storage breaker; the answer carries its op counts.</summary>
    /// <summary>0.13.113 (owner 2026-11-29: the per-video record says whether an upload is a duplicate, of what, and when): the check's record goes into the upload's media table row
    /// here, in region (s_precheck and its query fields checkDecision/checkMatch/checkGroup/checkAt): one Merge, no read. The sample node that asked (a runner) writes only video.json,
    /// so before this a check reached the row only when processing later rewrote the whole document, and a duplicate (never processed) never did. A failed write is logged, never fails the check.</summary>
    public static async Task RecordRowAsync(IStore store, string id, JsonObject rec, CancellationToken ct, Paths? paths = null)
    {
        if (MediaTables.For(store) is not { } table) return;
        // 0.13.141 (owner 2026-12-03: "whatever youtube derived data should be in the video.json and table entry"): the sample node wrote the youtube section into video.json but not the row
        // (runners hold no table credential), so a duplicate that is never downloaded never had it in the table: it goes in with the check's record (one small read of video.json)
        JsonObject doc = new() { ["precheck"] = rec.DeepClone() }; var names = new List<string> { "precheck" };
        // 2026-12-10: the row's own s_youtube first (one point read, $select); video.json only when the row lacks it: a runner's sample node writes youtube to the blob alone (it holds no table credential), so the blob is the only source then
        bool rowHas = false; if (paths != null) try { rowHas = (string?)(await table.GetAsync(MediaTables.Upload, id, [MediaRecords.Prop("youtube")], ct))?.Props[MediaRecords.Prop("youtube")] is { Length: > 0 }; } catch (Exception e) when (e is not OperationCanceledException) { }
        if (!rowHas) try { if ((paths == null ? null : await VideoJson.ReadBlobAsync(store, paths, id, ct, fresh: true))?.Root["youtube"] is JsonObject y && y["title"] != null) { doc["youtube"] = y.DeepClone(); names.Add("youtube"); } }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"serve: check {id}: video.json not read for the youtube section ({Redact.Sas(e.Message)})"); }
        try { await table.MergeAsync(MediaTables.Upload, id, MediaRecords.Props(doc, names), ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"serve: check {id}: the media table row was not updated ({Redact.Sas(e.Message)})"); }
    }

    public async Task<JsonObject> CheckAsync(string id, bool excludeSelf, CancellationToken ct)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{6,40}$")) throw new ArgumentException("id is not a video id");
        var sw = Stopwatch.StartNew();
        var meter = StoreMeter.Current;
        if (meter.Tripped) throw new StorageBudgetExceeded(meter.TripMessage ?? "the storage breaker is open");
        // 2026-12-13: no slot here: a check mostly waits on the streamed codes scan, and two slots kept at most two checks in a scan's batch; the CPU-heavy parts (decode, embedding) are bounded by the analyzer's CpuGate
        try
        {
            using var scope = meter.BeginStep(0, "serve check " + id);
            var stage = checkStage ??= new PreCheckStage(Tools ?? throw new InvalidOperationException("no tools"), CheckAnalyzer ?? analyzer, settings, version);
            // the exclusion is per call (ctx.ExcludeId below), never set on the shared analyzer
            var job = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=" + id, 360, null); job.JobId = id;
            var ctx = new JobContext { Job = job, Stage = "check", Store = store, Paths = paths, NodeId = "serve", Token = ct, ThreadShare = () => CheckThreads, Report = (_, _) => { }, ExcludeId = excludeSelf ? id : null };
            var run = await stage.AnalyzeSampleAsync(ctx, null, ct, strict: true);
            var rec = run!.Record;
            await RecordRowAsync(store, id, rec, ct, paths);   // 0.13.113; 0.13.141 with the youtube section
            var rows = meter.StepTable();
            var ops = new JsonObject { ["total"] = meter.StepOps, ["failed"] = rows.Sum(r => r.Failed), ["notModified"] = rows.Sum(r => r.NotModified), ["top"] = new JsonArray(rows.OrderByDescending(r => r.Count).Take(5).Select(r => (JsonNode?)new JsonObject { ["site"] = r.Site, ["op"] = r.Op, ["count"] = r.Count, ["failed"] = r.Failed }).ToArray()) };
            Interlocked.Increment(ref checks);
            var split = StepSplit(rec["seconds"] as JsonObject); split["total"] = sw.Elapsed.TotalSeconds; NoteSteps(split);
            Log.Info($"serve: check {id} {(string?)rec["decision"]} {sw.Elapsed.TotalSeconds:0.0}s, {meter.StepOps} store ops; steps (s): {StepText(split)}");
            return new JsonObject { ["decision"] = (string?)rec["decision"], ["record"] = rec, ["ops"] = ops, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 3), ["version"] = version };
        }
        finally { }
    }

    /// <summary>0.13.59: false while `serve` is still loading its models and the index. /v1/health then says ready false at once, and every other route answers 503 with Retry-After,
    /// so a caller that woke a scaled-to-zero service can show "waking" and try again instead of waiting on a closed port. True for a server built directly (tests, tools).</summary>
    public volatile bool Ready = true;
    /// <summary>How long the load took, once ready (the cold start a caller waits for, without the container's own start).</summary>
    public double? ReadyAfterSeconds;
    public const int StartingRetryAfterSeconds = 5;

    /// <summary>0.13.181: what a request saw of its streamed codes scan (null: the local copy).</summary>
    public static JsonObject? ScanJson(CodesScanInfo? s) => s == null ? null : new JsonObject { ["scan"] = s.Scan, ["queueMs"] = Math.Round(s.QueueMs, 1), ["scanMs"] = Math.Round(s.ScanMs, 1), ["batch"] = s.Batch, ["reads"] = s.Reads, ["bytes"] = s.Bytes, ["length"] = s.Length, ["parts"] = s.Parts, ["missing"] = s.Missing, ["readWaitMs"] = Math.Round(s.ReadWaitMs, 1), ["compareMs"] = Math.Round(s.CompareMs, 1), ["copyMs"] = Math.Round(s.CopyMs, 1) };

    /// <summary>2026-12-16: every big in-process holder this server can name, for health.memory: { name, bytes, items, exact } each; see <see cref="MemoryReport"/>.</summary>
    public IEnumerable<MemoryHolder> MemoryHolders()
    {
        var all = new List<MemoryHolder>(); void Add(Func<IEnumerable<MemoryHolder>> f) { try { all.AddRange(f()); } catch (Exception e) when (e is InvalidOperationException or NullReferenceException) { } }
        Add(() => StreamedCodesScan.Current?.MemoryHolders() ?? []);
        Add(() => index.Loaded?.MemoryHolders() ?? []);
        Add(() => [blocks.MemoryHolder()]);
        Add(() => [FramesListing.For(store).MemoryHolder()]);
        if (FramesCache.Current is { } fc) Add(() => [fc.MemoryHolder()]);
        Add(() => [Codes.MemoryHolder()]);
        Add(() => [Excluded.MemoryHolder()]);
        Add(() => [recent.MemoryHolder()]);
        if (Look != null) Add(() => Look.MemoryHolders());
        if (Capture != null) Add(() => [Capture.MemoryHolder()]);
        if (ClipText != null) Add(() => [ClipText.Index.MemoryHolder()]);
        if (ClipFrameReader != null) Add(() => [ClipFrameReader.MemoryHolder()]);
        if (Downloads != null) Add(() => { var m = Downloads.MemberCacheSize(); return [new MemoryHolder("download-service.member-cache", m.Bytes, m.Items, false)]; });
        if (Downloads != null) Add(() => [Downloads.FullQueue.MemoryHolder("job-queue.full"), Downloads.WorkQueue.MemoryHolder("job-queue.work"), Downloads.ProcessingQueue.MemoryHolder("job-queue.processing")]);
        Add(() => VideoJson.MemoryHolders());
        return all;
    }
    JsonObject MemoryBlock() => MemoryReport.Build(MemoryHolders());

    public JsonObject Health()

    {
        var b = blocks.Stats();
        return new JsonObject
        {
            ["ready"] = Ready, ["readyAfterSeconds"] = ReadyAfterSeconds == null ? null : Math.Round(ReadyAfterSeconds.Value, 1),
            ["ok"] = true, ["name"] = "indexnode", ["version"] = version, ["pid"] = Environment.ProcessId, ["indexVersion"] = indexVersion < 0 ? null : indexVersion, ["models"] = new JsonArray(analyzer.Loaded.Select(m => (JsonNode?)m).ToArray()),
            ["uptimeSeconds"] = Math.Round((DateTimeOffset.UtcNow - started).TotalSeconds, 1), ["threads"] = threads, ["requests"] = Interlocked.Read(ref requests), ["searches"] = Interlocked.Read(ref searches), ["failures"] = Interlocked.Read(ref failures),
            ["framesCache"] = FramesCache.Current?.Stats(), ["codesScan"] = StreamedCodesScan.Current?.Health(), ["checkSteps"] = StepMeans(), ["clip"] = ClipText?.Counters(), ["captures"] = Capture?.Counters(), ["export"] = export?.Counters(), ["clipExport"] = ClipOut?.Counters(), ["actorExport"] = ActorOut?.Counters(),
            ["failureRing"] = Ring.ToJson(), ["memory"] = MemoryBlock(),
            ["workingSetMB"] = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024), ["disk"] = DiskCommand.CachedJson(),
            ["blockCache"] = new JsonObject { ["entries"] = b.Entries, ["mb"] = b.Bytes / (1024 * 1024), ["maxMb"] = b.MaxBytes / (1024 * 1024), ["hits"] = b.Hits, ["misses"] = b.Misses },
        };
    }

    /// <summary>The whole request: meta + frames (+ audio) in, the precheck.json body out.</summary>
    public async Task<JsonObject> AnalyzeAsync(JsonObject meta, IReadOnlyList<byte[]> frames, byte[]? audio, string audioName, bool excludeSelf, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string id = (string?)meta["id"] ?? throw new ArgumentException("meta.id is missing");
        double duration = (double?)meta["duration"] ?? 0; var w = meta["window"] as JsonObject;
        var window = ((double?)w?["start"] ?? 0, (double?)w?["end"] ?? duration);
        var info = meta["info"] as JsonObject ?? new JsonObject();
        if (frames.Count == 0) throw new ArgumentException("no frames");
        if (frames.Count > MaxFrames) throw new ArgumentException($"more than {MaxFrames} frames");
        var work = Path.Combine(Path.GetTempPath(), "indexnode-svc-" + Guid.NewGuid().ToString("N")[..10]); Directory.CreateDirectory(work);
        await slots.WaitAsync(ct);
        try
        {
            var secs = new Dictionary<string, double>();
            string fdir = Path.Combine(work, "frames"); Directory.CreateDirectory(fdir);
            for (int i = 0; i < frames.Count; i++) await File.WriteAllBytesAsync(Path.Combine(fdir, $"{i:D6}.jpg"), frames[i], ct);
            string? ap = null;
            if (audio is { Length: > 0 }) { ap = Path.Combine(work, Path.GetFileName(string.IsNullOrEmpty(audioName) ? "clip.wav" : audioName)); await File.WriteAllBytesAsync(ap, audio, ct); }
            secs["queue"] = sw.Elapsed.TotalSeconds;
            await IndexAsync(ct);
            // 0.13.15: meta.segments = [{position,start,end,frames}] in frame order (the client's two segments); without it the frames are one window
            var segInfo = (meta["segments"] as JsonArray)?.OfType<JsonObject>().Select(x => new PreCheckAnalyzer.SegInfo((double?)x["position"] ?? 0.5, (double?)x["start"] ?? 0, (double?)x["end"] ?? 0, (int?)x["frames"] ?? 0)).ToList();
            if (segInfo != null && segInfo.Sum(x => x.Frames) != frames.Count) throw new ArgumentException("meta.segments frames do not add up to the frames sent");
            var a = await analyzer.AnalyzeFramesAsync(fdir, frames.Count, null, segInfo != null ? null : ap, settings, threads, _ => { }, secs, excludeSelf ? id : null, ct, segInfo);
            if (a.IndexVersion > 0) NoteVersion(a.IndexVersion);
            var segs0 = segInfo?.Select(x => new SampleSegment("", x.Start, x.End, x.Position)).ToList();
            a = a with { Group = segs0 is { Count: > 0 } ? PreCheckStage.ProposeGroup(a, segs0, settings) : DramaGroups.Propose(a, window.Item1, window.Item2 - window.Item1, settings) };
            var decision = PreCheck.Decide(a, duration, _ => null, settings);
            if (PreCheck.SpeechNeeded(a, decision) && ap != null) { var sp = await analyzer.SpeechAsync(ap, threads, settings.LanguageSeconds, settings.LanguageMinSeconds, ct); a = a with { Speech = sp }; decision = PreCheck.Decide(a, duration, _ => null, settings); }
            bool ai = AiRule.Flag(a, settings);   // 0.13.144: the two-probe rule (the frame probe's flag alone when no face probe ran)
            var rec = PreCheck.Record(id, decision, a, info, DownloadedFormats.FromInfo(info), window, duration, settings, MediaRecords.CheckServerNode, version, ai, (double?)meta["sampleDownloadSeconds"] ?? 0, !PreCheckDecision.IsSkip(decision.Decision));
            rec["matchUpload"] = decision.MatchedMember ?? decision.Match?.Upload; rec["excludedSelfCenters"] = excludeSelf ? a.Excluded : null;
            rec["service"] = new JsonObject { ["version"] = version, ["threads"] = threads, ["framesReceived"] = frames.Count, ["audioBytes"] = audio?.Length ?? 0, ["totalSeconds"] = Math.Round(sw.Elapsed.TotalSeconds, 3) };
            Log.Info($"serve: {id} {decision.Decision} ({frames.Count} frames, {audio?.Length ?? 0} B audio) {sw.Elapsed.TotalSeconds:0.0}s");
            return rec;
        }
        finally { slots.Release(); try { Directory.Delete(work, true); } catch { } }
    }

    /// <summary>The image embedder of /v1/search: the search CLI's own (CentersCommands.EmbedImageDetailAsync); tests replace it.</summary>
    public Func<byte[], bool, CancellationToken, Task<(float[] Vector, BarCrop Crop)>>? ImageEmbedder { get; set; }
    public NodeConfig? ImageConfig { get; init; } public HttpClient? ImageHttp { get; init; }

    /// <summary>The screenshot embedding without a child process: JPEG/PNG decoded in managed code, optional bar trim (<see cref="Bars"/>, the one screenshot is its own second sample), crop + libswscale-bicubic resize (<see cref="Swscale"/>) to short side 288, the loaded int8 SSCD session.</summary>
    async Task<(float[] Vector, BarCrop Crop)> EmbedImageAsync(byte[] image, bool trim, CancellationToken ct)
    {
        var model = await Sscd.EnsureModelAsync(ImageConfig!, ImageHttp!, ct);
        // 0.13.46: a WebP screenshot becomes a PNG first (ffmpeg, one child process); JPEG and PNG stay in-process as before
        if (InProcessMedia.IsWebp(image)) image = await InProcessMedia.WebpToPngAsync(await (Tools ?? throw new InvalidOperationException("no tools: WebP needs ffmpeg")).FfmpegAsync(ct), image, ct);
        var im = InProcessMedia.DecodeImage(image); var crop = BarCrop.None;
        if (trim)
        {
            var g = new byte[im.W * im.H]; for (int k = 0; k < g.Length; k++) g[k] = (byte)((im.Data[k * 3] * 299 + im.Data[k * 3 + 1] * 587 + im.Data[k * 3 + 2] * 114) / 1000);
            crop = Bars.Detect([g, g], im.W, im.H);
        }
        var (rgb, tw, th) = image.Length > 3 && image[0] == 0xFF && image[1] == 0xD8 ? Sscd.PrepareJpeg(image, crop) : Sscd.Prepare(im, crop);
        return (Sscd.EmbedRgb(OrtOptions.Shared(model, Math.Max(1, threads)), rgb, tw, th), crop);
    }

    /// <summary>The screenshot query: an image (SSCD with the CLI's preprocessing, optional bar trim) or a ready vector, then the CLI's lookup (CenterSearch.QueryAsync). Writes nothing.</summary>
    public async Task<JsonObject> SearchAsync(byte[]? image, string imageName, byte[]? vector, bool trim, int topCenters, int top, CancellationToken ct, int maxUploads = -1, bool? ranged = null, string? route = null)
    {
        var sw = Stopwatch.StartNew(); double embedMs = 0; BarCrop crop = BarCrop.None; float[] q; string kind;
        if (vector is { Length: > 0 }) { q = CentersCommands.ReadVector(vector); kind = "vector"; }
        else if (image is { Length: > 0 })
        {
            kind = "image";
            await slots.WaitAsync(ct);
            try
            {
                var es = Stopwatch.StartNew();
                (q, crop) = ImageEmbedder != null ? await ImageEmbedder(image, trim, ct) : await EmbedImageAsync(image, trim, ct);
                embedMs = es.Elapsed.TotalMilliseconds;
            }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { throw new ArgumentException("the image could not be read: " + e.Message); }
            finally { slots.Release(); }
        }
        else throw new ArgumentException("send an image (multipart 'image', JPEG/PNG/WebP) or a vector (multipart 'vector', 512 f32/f16)");
        // 0.13.31: a search makes no head.yaml / uploads.yaml / catalog read (the loaded version; the refresh loop moves it) and is ONE step of the storage budget: a warm search is 0 ops, a cold file is one whole GET
        var idx = index.Loaded ?? await IndexAsync(ct) ?? throw new InvalidOperationException("no search index");
        await Excluded.RefreshAsync(store, idx.Version, ct);   // 0.13.164: a no-op once the set is loaded for this version
        var meter = StoreMeter.Current;
        if (meter.Tripped) throw new StorageBudgetExceeded(meter.TripMessage ?? "the storage breaker is open");
        List<Hit> hits; QueryTimings tm; long ops;
        if (maxUploads < 0) maxUploads = settings.SearchUploads;
        if (topCenters <= 0) topCenters = Math.Clamp((int)Math.Round(idx.Bits.Length / SearchData.CodeBytes * settings.SearchCentersShare), 300, 5000);   // 0.13.62: grows with the index
        route = PreCheckSettings.ResolveRoute(route is { Length: > 0 } ? route : settings.SearchRoute, idx.CodesMissing);
        if (route is not ("centers" or "frames")) throw new ArgumentException("route: centers or frames");
        int codesMissing = -1; long codesFrames = 0; CodesScanInfo? scanInfo = null;
        using (var scope = meter.BeginStep(meter.Limits.StepLimitFor("search"), null))
        {
            if (route == "frames")
            {   // 0.13.69: a code of every frame, the best SearchFrames read exactly (the first search of a version brings the local codes up to date)
                if (StreamedCodesScan.Current is { } scan)
                {   // 0.13.181: the codes streamed from the store, the search joins the next scan's batch (no local copy)
                    (hits, tm, scanInfo) = await FrameCodeSearch.QueryStreamedAsync(store, paths, scan, idx, q, settings.SearchFrames, top, threads, ct, ranged ?? settings.SearchRanged, Excluded.Skip());
                    codesMissing = scanInfo.Missing;
                }
                else
                {
                    var view = await Codes.ViewAsync(store, paths, idx, ct); codesMissing = view.Missing; codesFrames = view.Frames;
                    (hits, tm) = await FrameCodeSearch.QueryAsync(store, paths, view, q, settings.SearchFrames, top, threads, ct, ranged ?? settings.SearchRanged, skip: Excluded.Skip());
                }
            }
            else (hits, tm) = await CenterSearch.QueryAsync(store, paths, idx, q, topCenters, top, threads, ct, maxUploads, ranged ?? settings.SearchRanged, Excluded.Skip());
            ops = meter.StepOps;
        }
        Interlocked.Increment(ref searches);
        return new JsonObject
        {
            ["indexVersion"] = idx.Version,
            ["query"] = new JsonObject { ["kind"] = kind, ["trim"] = trim, ["crop"] = trim && kind == "image" ? new JsonObject { ["top"] = crop.Top, ["bottom"] = crop.Bottom, ["left"] = crop.Left, ["right"] = crop.Right } : null, ["route"] = route, ["topCenters"] = route == "centers" ? topCenters : null, ["frames"] = route == "frames" ? settings.SearchFrames : null, ["top"] = top, ["maxUploads"] = maxUploads, ["ranged"] = ranged ?? settings.SearchRanged, ["codesFrames"] = route == "frames" ? codesFrames : null, ["codesMissing"] = route == "frames" ? codesMissing : null },
            ["hits"] = new JsonArray(hits.Select(h => (JsonNode?)new JsonObject { ["upload"] = h.Upload, ["time"] = Math.Round(h.Time, 2), ["timestamp"] = Clip.Stamp(h.Time), ["score"] = Math.Round(h.Score, 4), ["row"] = h.Row, ["center"] = h.Center, ["voteRank"] = h.Vote, ["voteCenters"] = h.VoteCenters }).ToArray()),
            ["timings"] = new JsonObject { ["embedMs"] = Math.Round(embedMs, 1), ["scanMs"] = Math.Round(tm.ScanMs, 1), ["readMs"] = Math.Round(tm.ReadMs, 1), ["scoreMs"] = Math.Round(tm.ScoreMs, 1), ["uploads"] = tm.Uploads, ["uploadsOpened"] = tm.Opened, ["storeOps"] = ops, ["requests"] = tm.Requests, ["bytes"] = tm.Bytes, ["codesScan"] = ScanJson(scanInfo), ["totalMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1) },
        };
    }

    public WebApplication Build(string url, long maxBody = 64L * 1024 * 1024)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseUrls(url);
        b.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = maxBody; k.AddServerHeader = false; });
        b.Services.Configure<FormOptions>(o => { o.MultipartBodyLengthLimit = maxBody; o.ValueCountLimit = MaxFrames + 20; o.MemoryBufferThreshold = 8 * 1024 * 1024; });
        var app = b.Build();
        app.Use(async (c, next) => { c.Response.Headers.Server = "indexnode"; await next(); });
        app.Use(async (c, next) =>
        {   // 0.13.59: still loading: only /v1/health answers; the rest says when to come back
            if (Ready || c.Request.Path.StartsWithSegments("/v1/health") || c.Request.Path.StartsWithSegments("/v1/fleet")) { await next(); return; }   // 0.13.158: fleet control answers while loading (an abort must not wait for the models)
            c.Response.StatusCode = 503; c.Response.Headers.RetryAfter = StartingRetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await c.Response.WriteAsJsonAsync(new { error = "starting: the models and the search index are loading", ready = false, retryAfterSeconds = StartingRetryAfterSeconds });
        });
        app.MapGet("/v1/health", () => Results.Json(Health()));
        app.MapPost("/v1/precheck", async (HttpContext c) =>
        {
            Interlocked.Increment(ref requests);
            try
            {
                if (!c.Request.HasFormContentType) return Results.BadRequest(new { error = "multipart/form-data expected" });
                var form = await c.Request.ReadFormAsync(c.RequestAborted);
                var meta = JsonNode.Parse(form["meta"].ToString()) as JsonObject ?? throw new ArgumentException("meta is not a JSON object");
                var frames = new List<byte[]>();
                foreach (var f in form.Files.Where(f => f.Name == "frames")) { using var ms = new MemoryStream(); await f.CopyToAsync(ms, c.RequestAborted); frames.Add(ms.ToArray()); }
                byte[]? audio = null; string an = "clip.wav";
                if (form.Files.GetFile("audio") is { } af) { using var ms = new MemoryStream(); await af.CopyToAsync(ms, c.RequestAborted); audio = ms.ToArray(); an = af.FileName; }
                bool ex = string.Equals(form["excludeSelf"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
                var rec = await AnalyzeAsync(meta, frames, audio, an, ex, c.RequestAborted);
                return Results.Text(rec.ToJsonString(), "application/json");
            }
            catch (Exception e) when (e is ArgumentException or JsonException or InvalidDataException or BadHttpRequestException) { CountFailure("/v1/precheck", e); return Results.BadRequest(new { error = e.Message }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception e) { NoteFailure("request", e); Log.Info("serve: request failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        // 0.13.126 (owner 2026-12-01: the stage counts in the phone app, as a table and as a graph over time): the counts now, and one row per quarter hour of the last N hours. The serve token only.
        app.MapGet("/v1/stats", async (HttpContext c) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                int hours = int.TryParse(c.Request.Query["hours"], out var h) ? h : 48;
                var counts = await Downloads.StatsAsync(c.RequestAborted); var hist = hours > 0 ? await Downloads.StatsHistoryAsync(hours, c.RequestAborted) : [];
                return Results.Json(new JsonObject { ["at"] = Protocol.NowUtc(), ["order"] = new JsonArray(QueueStats.Keys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()), ["counts"] = new JsonObject(counts.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, JsonValue.Create(kv.Value)))), ["hours"] = hours, ["history"] = new JsonArray(hist.Select(o => (JsonNode?)o).ToArray()) });
            }
            catch (Exception e) { NoteFailure("stats", e); Log.Info("serve: stats failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        // 2026-12-16 (owner 2026-12-15: "what things are entering the index over time"): the newest uploads that entered the search index, newest first, from the published catalog kept in memory per index version
        // (IndexRecent); ?top=100 (max 1000), ?since=<date>, ?by=source for the rows grouped by source. The serve token only. Halting a source from a row uses POST /v1/sources/{id} {halted:true}.
        app.MapGet("/v1/index/recent", async (HttpContext c) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                int top = int.TryParse(c.Request.Query["top"], out var tp) ? Math.Clamp(tp, 0, 1000) : 100; string? since;
                try { since = IndexRecent.ParseSince(c.Request.Query["since"]); } catch (ArgumentException e) { return Results.Json(new { error = e.Message }, statusCode: 400); }
                var snap = await recent.GetAsync(store, paths, c.RequestAborted); if (snap == null) return Results.Json(new { error = "no search index published" }, statusCode: 404);
                await Downloads.FullQueue.PollAsync(c.RequestAborted); await Downloads.ProcessingQueue.PollAsync(c.RequestAborted);
                var (rows, info) = await IndexRecent.OfAsync(snap, Downloads.FullQueue, Downloads.ProcessingQueue, MediaTables.For(store), recent.Memo, since, top, c.RequestAborted);
                var opt = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
                int indexed = snap.Catalog.Uploads.Count(u => u.State == Catalog.Processed);
                return c.Request.Query["by"] == "source" ? Results.Json(new { version = snap.Catalog.Version, indexed, since, count = rows.Count, sources = IndexRecent.BySource(rows, info) }, opt) : Results.Json(new { version = snap.Catalog.Version, indexed, since, count = rows.Count, rows }, opt);
            }
            catch (Exception e) { NoteFailure("index recent", e); Log.Info("serve: index recent failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        FleetRoutes.Map(app, FleetCall);   // 0.13.158 (owner 2026-12-06: run, drain and abort the T4s and downloaders from the phone); the serve token only
        // 0.13.124 (owner 2026-12-01: managing sources from the phone): the sources with what waits for each, and one change request (priority, trusted, halt / resume). The serve token only.
        app.MapGet("/v1/sources", async (HttpContext c) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try { var rows = await Downloads.SourcesAsync(c.RequestAborted); return Results.Json(new { count = rows.Count, walk = Downloads.WalkOn, sources = rows }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }); }
            catch (Exception e) { NoteFailure("sources", e); Log.Info("serve: sources failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        // 0.13.135 (owner 2026-12-02: "the ability to add a source in the mobile app"): { url, kind?, ytId?, name?, priority?, by? }; see DownloadService.AddSourceAsync
        app.MapPost("/v1/sources", async (HttpContext c) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                using var ms = new MemoryStream(); await c.Request.Body.CopyToAsync(ms, c.RequestAborted);
                var body = JsonNode.Parse(ms.ToArray()) as JsonObject ?? throw new ArgumentException("a JSON object is needed");
                int pri = body["priority"] is JsonValue pv && pv.TryGetValue<int>(out var pn) ? pn : 0;
                var r = await Downloads.AddSourceAsync((string?)body["url"] ?? "", (string?)body["kind"], (string?)body["ytId"], (string?)body["name"], pri, (string?)body["by"] is { Length: > 0 } who ? who : "app", c.RequestAborted);
                return Results.Json(new { id = r.Id, kind = r.Kind, name = r.Name, added = r.Added, priority = r.Priority });
            }
            catch (Exception e) when (e is ArgumentException or ArgumentOutOfRangeException) { return Results.Json(new { error = e.Message }, statusCode: 400); }
            catch (Exception e) { NoteFailure("add source", e); Log.Info("serve: add source failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        // 0.13.140 (owner 2026-12-03: "add videos from a source without adding a source"): { videos: [{ id, title?, duration?, channelId?, channelName?, availability? }], priority?, by?, from? }
        // the lister (the phone through Medusa, a node) listed them; each becomes an unclassified download entry at that priority. No source is made.
        app.MapPost("/v1/videos", async (HttpContext c) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                using var ms = new MemoryStream(); await c.Request.Body.CopyToAsync(ms, c.RequestAborted);
                var body = JsonNode.Parse(ms.ToArray()) as JsonObject ?? throw new ArgumentException("a JSON object is needed");
                int pri = body["priority"] is JsonValue pv && pv.TryGetValue<int>(out var pn) ? pn : 0;
                var vids = System.Text.Json.JsonSerializer.Deserialize<List<ListedEntry>>(body["videos"]?.ToJsonString() ?? "[]", Protocol.Json) ?? [];
                var listed = vids.Select(v => new RefreshStage.Entry(v.Id, v.ChannelId, v.ChannelName, v.Duration, v.Title, v.Availability)).ToList();
                var r = await Downloads.AddVideosAsync(listed, pri, (string?)body["by"] is { Length: > 0 } who ? who : "app", (string?)body["from"], c.RequestAborted);
                return Results.Json(new { videos = r.Videos, added = r.Added, existed = r.Existed, priority = pri });
            }
            catch (Exception e) when (e is ArgumentException or ArgumentOutOfRangeException or System.Text.Json.JsonException) { return Results.Json(new { error = e.Message }, statusCode: 400); }
            catch (Exception e) { NoteFailure("add videos", e); Log.Info("serve: add videos failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        // 0.13.133 the direct listing (owner 2026-12-02): GET = what to list, POST = the whole listing, folded at once (member rows, the source's row). No queue item.
        app.MapGet("/v1/sources/{id}/listing", async (HttpContext c, string id) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try { var j = await Downloads.ListingSpecAsync(id, c.RequestAborted); return j == null ? Results.Json(new { error = "no source " + id }, statusCode: 404) : Results.Json(new { id, kind = j.Kind, ytId = j.Id, name = j.Name, tabs = j.Tabs ?? [] }); }
            catch (ArgumentException e) { return Results.Json(new { error = e.Message }, statusCode: 400); }
            catch (Exception e) { NoteFailure("listing spec", e); Log.Info("serve: listing spec failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.MapPost("/v1/sources/{id}/listing", async (HttpContext c, string id) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                using var ms = new MemoryStream(); await c.Request.Body.CopyToAsync(ms, c.RequestAborted);
                var body = JsonNode.Parse(ms.ToArray()) as JsonObject ?? throw new ArgumentException("a JSON object is needed");
                var who = (string?)body["node"] is { Length: > 0 } nd ? nd : "direct"; body.Remove("node");
                var res = System.Text.Json.JsonSerializer.Deserialize<RunResult>(body.ToJsonString(), Protocol.Json) ?? throw new ArgumentException("no listing");
                var said = await Downloads.FoldDirectListingAsync(id, res, who, c.RequestAborted);
                return Results.Json(new { id, listed = res.Listed?.Count ?? 0, result = said });
            }
            catch (ArgumentException e) { return Results.Json(new { error = e.Message }, statusCode: 400); }
            catch (InvalidOperationException e) { return Results.Json(new { error = e.Message }, statusCode: 409); }
            catch (Exception e) { NoteFailure("direct listing", e); Log.Info("serve: direct listing failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        // 0.13.132: every member of one source (its rows in the media table) in its one place, so the places add up to what was listed
        app.MapGet("/v1/sources/{id}/account", async (HttpContext c, string id) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                var m = await Downloads.SourceAccountAsync(id, c.RequestAborted);
                return m == null ? Results.Json(new { id, listed = 0, account = (object?)null, note = "no member rows: the source was never listed in full" }) : Results.Json(new { id, listed = m.Listed, gone = m.Gone, account = m.Account, order = SourceAccount.Places });
            }
            catch (Exception e) { NoteFailure("source account", e); Log.Info("serve: source account failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.MapPost("/v1/sources/{id}", async (HttpContext c, string id) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                using var sr = new StreamReader(c.Request.Body); var body = JsonNode.Parse(await sr.ReadToEndAsync(c.RequestAborted)) as JsonObject ?? throw new ArgumentException("the body is not a JSON object");
                int? pri = body["priority"] is JsonValue pv && pv.TryGetValue<int>(out var p) ? p : null; bool? tr = body["trusted"] is JsonValue tv && tv.TryGetValue<bool>(out var t) ? t : null, ha = body["halted"] is JsonValue hv && hv.TryGetValue<bool>(out var h) ? h : null;
                bool listNow = body["listNow"] is JsonValue lv && lv.TryGetValue<bool>(out var ln) && ln;   // 0.13.125: "Update members"
                if (pri == null && tr == null && ha == null && !listNow) throw new ArgumentException("nothing to change: give priority, trusted, halted or listNow");
                var who = "app" + ((string?)body["by"] is { Length: > 0 } b ? ":" + new string(b.Trim().Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.').Take(40).ToArray()) : "");
                var said = await Downloads.SetSourceAsync(id, pri, tr, ha, (string?)body["reason"], who, c.RequestAborted, listNow);
                var row = (await Downloads.SourcesAsync(c.RequestAborted)).FirstOrDefault(r => r.Id == id);
                return Results.Json(new { id, changes = said, source = row }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
            }
            catch (ArgumentException e) { return Results.Json(new { error = e.Message }, statusCode: 400); }
            catch (Exception e) { NoteFailure("source change", e); Log.Info("serve: source change failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.MapGet("/v1/download/queue", (HttpContext c) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null || ContainerUrl == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            return Results.Json(new { container = ContainerUrl, path = paths.DownloadWork.QueueDir, max = Downloads.WorkMax });   // no new credential: a downloader keeps its own SAS
        });
        app.MapPost("/v1/download/next", async (HttpContext c) =>
        {
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                using var sr = new StreamReader(c.Request.Body); var body = JsonNode.Parse(await sr.ReadToEndAsync(c.RequestAborted)) as JsonObject ?? throw new ArgumentException("the body is not a JSON object");
                var node = (string?)body["node"] ?? throw new ArgumentException("node is missing");
                var stages = (body["stages"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToArray() ?? [];
                var got = await Downloads.NextAsync(node, stages, c.RequestAborted);
                return got == null ? Results.Json(new { none = true, retryAfterSeconds = 60 }) : Results.Json(new { subject = got.Subject, stage = got.Stage, epoch = got.Epoch, lease = got.Lease, active = got.Active });
            }
            catch (Exception e) when (e is ArgumentException or JsonException) { return Results.BadRequest(new { error = e.Message }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (Exception e) { Log.Info("serve: download/next failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.MapPost("/v1/download/sampled", async (HttpContext c) =>
        {   // 0.13.49: a node just sampled an upload: check it now and hand that node its download
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (Downloads == null) return Results.Json(new { error = "this serve does not run the download service" }, statusCode: 404);
            try
            {
                using var sr = new StreamReader(c.Request.Body); var body = JsonNode.Parse(await sr.ReadToEndAsync(c.RequestAborted)) as JsonObject ?? throw new ArgumentException("the body is not a JSON object");
                var node = (string?)body["node"] ?? throw new ArgumentException("node is missing"); var id = (string?)body["id"] ?? throw new ArgumentException("id is missing");
                var got = await Downloads.SampledAsync(node, id, c.RequestAborted);
                return got.Claim is { } k ? Results.Json(new { subject = k.Subject, stage = k.Stage, epoch = k.Epoch, lease = k.Lease, active = k.Active, outcome = got.Outcome }) : Results.Json(new { none = true, outcome = got.Outcome });
            }
            catch (Exception e) when (e is ArgumentException or JsonException) { return Results.BadRequest(new { error = e.Message }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (Exception e) { Log.Info("serve: download/sampled failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.MapPost("/v1/check", async (HttpContext c) =>
        {
            Interlocked.Increment(ref requests);
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            try
            {
                using var sr = new StreamReader(c.Request.Body); var body = JsonNode.Parse(await sr.ReadToEndAsync(c.RequestAborted)) as JsonObject ?? throw new ArgumentException("the body is not a JSON object");
                var id = (string?)body["id"] ?? throw new ArgumentException("id is missing");
                var res = await CheckAsync(id, (bool?)body["excludeSelf"] == true, c.RequestAborted);
                return Results.Text(res.ToJsonString(), "application/json");
            }
            catch (Exception e) when (e is ArgumentException or JsonException or InvalidDataException or BadHttpRequestException or FormatException) { CountFailure("/v1/check", e); return Results.BadRequest(new { error = e.Message }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { CountFailure("/v1/check", e); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (InvalidOperationException e) when (e.Message.StartsWith("pre-check could not run", StringComparison.Ordinal)) { CountFailure("/v1/check", e); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: e.Message.Contains("no sample.json", StringComparison.Ordinal) ? 404 : 422); }
            catch (Exception e) { NoteFailure("check", e); Log.Info("serve: check failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.MapPost("/v1/records", async (HttpContext c) =>
        {   // 2026-12-10 (owner): the record writes of nodes that hold no table key (runner sample/download nodes), written with this server's table
            if (!TokenOk(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            if (MediaTables.For(store) is not { } table || table is IWriteOnlyMediaTable) return Results.Json(new { error = "this serve has no media table" }, statusCode: 503);
            try
            {
                using var sr = new StreamReader(c.Request.Body); var body = JsonNode.Parse(await sr.ReadToEndAsync(c.RequestAborted)) as JsonObject ?? throw new ArgumentException("the body is not a JSON object");
                var recs = body["records"] as JsonArray ?? throw new ArgumentException("records is missing");
                var r = await RecordWrites.ApplyAsync(table, recs, c.RequestAborted);
                return Results.Json(new { written = r.Written, skipped = r.Skipped, reads = r.Reads, writes = r.Writes });
            }
            catch (Exception e) when (e is ArgumentException or JsonException) { return Results.BadRequest(new { error = e.Message }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (Exception e) { NoteFailure("records", e); Log.Info("serve: records failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.MapPost("/v1/search", async (HttpContext c) =>
        {
            Interlocked.Increment(ref requests);
            if (!string.IsNullOrEmpty(SearchToken) && !(c.Request.Headers.Authorization.ToString() is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(auth[7..].Trim()), System.Text.Encoding.UTF8.GetBytes(SearchToken)))) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            try
            {
                if (!c.Request.HasFormContentType) return Results.BadRequest(new { error = "multipart/form-data expected" });
                var form = await c.Request.ReadFormAsync(c.RequestAborted);
                async Task<byte[]?> Part(string n) { if (form.Files.GetFile(n) is not { } f) return null; using var ms = new MemoryStream(); await f.CopyToAsync(ms, c.RequestAborted); return ms.ToArray(); }
                string Field(string n) => form.TryGetValue(n, out var v) && v.ToString().Length > 0 ? v.ToString() : c.Request.Query[n].ToString();
                int Int(string n, int d, int max) => Field(n) is { Length: > 0 } s ? Math.Clamp(int.Parse(s, System.Globalization.CultureInfo.InvariantCulture), 1, max) : d;
                bool trim = Field("trim") is var tv && (tv.Equals("true", StringComparison.OrdinalIgnoreCase) || tv == "1");
                var image = await Part("image");
                var res = await SearchAsync(image, form.Files.GetFile("image")?.FileName ?? "", await Part("vector"), trim, Field("topCenters").Length > 0 ? Int("topCenters", 300, 5000) : 0, Int("top", 20, 200), c.RequestAborted, Field("maxUploads") is { Length: > 0 } mu ? Math.Clamp(int.Parse(mu, System.Globalization.CultureInfo.InvariantCulture), 0, 5000) : -1, Field("ranged") is { Length: > 0 } rg ? rg.Equals("true", StringComparison.OrdinalIgnoreCase) || rg == "1" : null, Field("route") is { Length: > 0 } rt ? rt : null);
                if (Capture != null && image is { Length: > 0 })   // 0.13.150: the picture and the answer are kept (in the background); the fields as they were sent
                    Capture.Save("search", image, form.Files.GetFile("image")?.FileName, new JsonObject(new[] { "trim", "topCenters", "top", "maxUploads", "ranged", "route" }.Where(n => Field(n).Length > 0).Select(n => KeyValuePair.Create(n, (JsonNode?)Field(n)))), res);
                return Results.Text(res.ToJsonString(), "application/json");
            }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or InvalidDataException or BadHttpRequestException) { CountFailure("/v1/search", e); return Results.BadRequest(new { error = e.Message }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { CountFailure("/v1/search", e); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (Exception e) { NoteFailure("search", e); Log.Info("serve: search failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        });
        app.Use(async (c, next) =>
        {   // CORS on the clip routes only (the owner's test page, a hexad local app on another origin)
            if (!c.Request.Path.StartsWithSegments("/v1/clip") && !c.Request.Path.StartsWithSegments("/api/v1/clip")) { await next(); return; }
            var origin = c.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && ClipOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
            {
                c.Response.Headers.AccessControlAllowOrigin = origin; c.Response.Headers.Vary = "Origin";
                c.Response.Headers.AccessControlAllowHeaders = "Authorization, Content-Type"; c.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS"; c.Response.Headers.AccessControlMaxAge = "600";
            }
            if (HttpMethods.IsOptions(c.Request.Method)) { c.Response.StatusCode = 204; return; }
            await next();
        });
        if (Look != null) Look.Excluded = Excluded;   // 0.13.164: one set for the search, the actor answers, the export and the exclude route
        Look?.Map(app, c => { Interlocked.Increment(ref requests); return TokenOk(c) || SearchTokenOk(c); }, TokenOk);   // 0.13.63: the verdict route writes: the serve token only, never the search token
        if (ClipText != null) MapClip(app, ClipText);
        Export.Map(app, c => { Interlocked.Increment(ref requests); return TokenOk(c); });
        ActorOut?.Map(app, c => { Interlocked.Increment(ref requests); return TokenOk(c); });
        ClipOut?.Map(app, c => { Interlocked.Increment(ref requests); return TokenOk(c); });
        Sync?.Map(app, c => { Interlocked.Increment(ref requests); return TokenOk(c); });   // 2026-12-12: the phone's Sync button (POST /v1/search/sync): the serve token only   // 0.13.159: the search export: the serve token only, never the search token
        return app;
    }
}

/// <summary>`indexnode serve [--port 8080] [--bind 0.0.0.0] [--threads N] [--block-cache-mb 512] [--concurrency 2] [--input-local dir] [--shadow --out-local dir]`. 0.13.55: --shadow reads the real store and writes only under the folder (a dry run of the download service on the live queue).</summary>
public static class ServeCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        var cfg = NodeConfig.Load(); var http = Commands.NewHttp(); var paths = new Paths(a.Get("prefix") ?? "index/");
        string? inL = a.Get("input-local") ?? a.Get("local");
        IStore store = inL != null ? new LocalStore(Path.GetFullPath(inL)) : !string.IsNullOrEmpty(cfg.Sas) ? new RestStore(http, cfg.Sas) : throw new InvalidOperationException("no SAS: set INDEXNODE_SAS_URL (a read-only container SAS) or use --input-local <dir>");
        // 0.13.55: `serve --shadow --out-local <dir>` reads the real store and writes nothing to it (the queue lines, the leases and every record go under <dir>), as `run --shadow` does.
        // Before it the option was ignored here, and a serve started "in shadow" wrote to the real queue.
        string? zips = null;
        if (a.Has("shadow"))
        {
            if (inL != null) throw new ArgumentException("--shadow reads the real store: it does not go with --input-local");
            var od = a.Get("out-local") ?? throw new ArgumentException("--shadow needs --out-local <dir>: the serve reads the real store and writes only there");
            store = Commands.Shadow = new ShadowStore(store, od); zips = Path.Combine(od, "zips");
            Console.WriteLine($"serve: SHADOW: reads the real store, writes nothing to it; every write goes under {od}");
        }
        else if (a.Get("out-local") != null) throw new ArgumentException("--out-local goes with --shadow (serve writes to the store it reads unless it runs in shadow)");
        // 0.13.113: the serve attaches the media table too (before, only the `run` path did, so a serve given the table SAS wrote no row). Not in shadow, not on a local folder.
        if (store is RestStore && !string.IsNullOrWhiteSpace(cfg.MediaTableSas) && !a.Has("no-table")) { MediaTables.Attach(store, new RestMediaTable(http, cfg.MediaTableSas)); Console.WriteLine("serve: media table attached (writes; reads follow control media-table-read)"); }
        else if (store is ShadowStore sh && !string.IsNullOrWhiteSpace(cfg.MediaTableSas) && !a.Has("no-table")) { MediaTables.Attach(store, new ShadowMediaTable(new RestMediaTable(http, cfg.MediaTableSas), sh.Dir)); Console.WriteLine($"serve: SHADOW media table: reads the real one, writes under {sh.Dir}"); }   // 2026-12-10: a shadow serve answers POST /v1/records without touching a row
        store = StageZipStore.Wrap(store, zips);
        if (inL != null) store = new MeteredStore(store);   // a RestStore meters itself; a local folder is counted here, so /v1/check reports its ops either way
        int threads = Math.Max(1, a.Get("threads") is { } t ? int.Parse(t) : cfg.EffectiveThreads); int port = a.Get("port") is { } p ? int.Parse(p) : 8080;
        var st = cfg.PreCheck ?? new();
        var tools = new Tools(http, cfg);
        var cache = new SearchIndexCache(Path.Combine(NodeConfig.ConfigDir(), "search-cache"), TimeSpan.FromMinutes(5));
        var blocks = new BlockCache((a.Get("block-cache-mb") is { } m ? long.Parse(m) : 512) * 1024 * 1024);
        // 0.13.181 (owner 2026-12-10): the frame codes are streamed from the store, one batched scan at a time, no local copy of the log; --codes-local keeps the memory-mapped local copy (dev runs)
        if (!a.Has("codes-local"))
        {
            StreamedCodesScan.Current = new StreamedCodesScan(store, paths) { ChunkBytes = (a.Get("codes-chunk-mb") is { } cm ? int.Parse(cm) : 64) << 20, InFlight = StreamedCodesScan.InFlightFrom(a.Get("codes-in-flight")), Threads = threads };
            Console.WriteLine($"serve: frame codes streamed from the store ({StreamedCodesScan.Current.ChunkBytes >> 20} MB ranges, {StreamedCodesScan.Current.InFlight} in flight, one scan at a time); --codes-local for the local copy");
        }
        var analyzer = new PreCheckAnalyzer(tools, cfg, http, store, paths, cache) { Blocks = blocks, InProcess = true };

        var server = new PreCheckServer(analyzer, cache, store, paths, blocks, st, threads, Commands.VersionString, a.Get("concurrency") is { } c ? int.Parse(c) : 2) { ImageConfig = cfg, ImageHttp = http, Tools = tools, Look = new LookServer(store, paths, tools, http, cache, threads) { People = a.Has("people-lookup") || cfg.ActorsPeopleLookup == true },
            ClipText = ClipServing.Create(store, paths, a, threads), ClipOut = new ClipExport(store, ClipServing.LayoutOf(paths, a)), ActorOut = new ActorExport(store, paths), ClipFrameReader = new ClipFrames(store) { RawSas = a.Has("clip-raw-frames") ? cfg.Sas : null, Hydrator = a.Has("clip-hydrate") ? new RestStore(http, cfg.Sas) : null }, ClipOrigins = (a.Get("clip-origins") ?? Environment.GetEnvironmentVariable("INDEXNODE_CLIP_ORIGINS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), SearchToken = Environment.GetEnvironmentVariable("INDEXNODE_SEARCH_TOKEN") is { Length: > 0 } stok ? stok.Trim() : null, Token = Environment.GetEnvironmentVariable("INDEXNODE_SERVE_TOKEN") is { Length: > 0 } et ? et.Trim() : cfg.Serve?.Token, Sync = SyncTrigger.FromEnvironment(http) is { Configured: true } syn ? syn : null };
        if (string.IsNullOrEmpty(server.Token)) Console.WriteLine("serve: no serve.token / INDEXNODE_SERVE_TOKEN: POST /v1/check answers 401 to everyone");
        using var cts = new CancellationTokenSource();
        // 0.13.21: SIGINT and SIGTERM stop serve gracefully; if the stop has not finished in 8 s the process exits anyway (a hung shutdown must not keep the port or the old binary alive)
        void Stop(string why) { if (cts.IsCancellationRequested) return; Console.WriteLine($"serve: {why}: stopping"); cts.Cancel(); _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(8)); Console.WriteLine("serve: shutdown did not finish in 8 s: exiting"); Environment.Exit(1); }); }
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Stop("SIGINT"); };
        using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; Stop("SIGTERM"); });
        // 0.13.59: the port opens BEFORE the load, answering "not ready" (see PreCheckServer.Ready), so a caller is told to wait instead of meeting a closed port
        var bind = a.Get("bind") ?? "0.0.0.0";
        var app = server.Build($"http://{bind}:{port}"); server.Ready = false;
        await app.StartAsync(cts.Token);
        Console.WriteLine($"serve: listening on {string.Join(", ", app.Urls)}  (POST /v1/check [bearer token], POST /v1/precheck, POST /v1/search, GET /v1/frames + /v1/actors [bearer token], GET /v1/health); answering 503 until the load is done");
        Console.WriteLine($"serve: loading models and the search index ({threads} threads)...");
        var sw = Stopwatch.StartNew();
        await analyzer.WarmAsync(threads, cts.Token);
        Console.WriteLine($"serve: warm in {sw.Elapsed.TotalSeconds:0.0}s: models [{string.Join(", ", analyzer.Loaded)}], index v{(await server.IndexAsync(cts.Token))?.Version.ToString() ?? "none"}");
        try { await FramesListing.For(store).EnsureAsync(store, paths, cts.Token); } catch (Exception e) when (e is not OperationCanceledException) { Console.WriteLine("serve: frames listing not loaded: " + e.Message); }   // warm: the check's lookup needs no LIST of its own
        _ = server.RefreshLoopAsync(TimeSpan.FromMinutes(5), cts.Token);
        if (a.Has("warm"))   // 0.13.31: every frames file into the local cache once (paced at 80% of the per-minute cap); from then on a search reads nothing from the store
            _ = Task.Run(async () => { var w = Stopwatch.StartNew(); var r = await PreCheckServer.WarmFramesAsync(store, await server.IndexAsync(cts.Token), new OpPacer(() => StoreMeter.Current.Total, () => StoreMeter.Current.Limits.MaxPerMin), Console.WriteLine, cts.Token); Console.WriteLine($"serve: warm done in {w.Elapsed.TotalMinutes:0.0} min: {r.Fetched} fetched, {r.Cached} already cached, {r.Failed} failed"); });
        if (a.Has("capture-searches"))   // 0.13.150 (owner 2026-12-05): scene and actor searches keep their picture and answer under captures/ of the index
        {
            var cap = new SearchCapture(store, paths, Commands.VersionString); server.Capture = cap; if (server.Look != null) server.Look.Capture = cap;
            Console.WriteLine($"serve: capturing searches: each picture and its answer go to {SearchCapture.Dir(paths)}<day>/");
        }
        if (server.Look is { People: true } look)   // 0.13.149: the people lookup's index and models load now, in the background, not under the first actor search (42 s on the service, 2026-12-05); a fault is logged and the first search loads them as before
            _ = Task.Run(async () => { try { Console.WriteLine("serve: actor lookup warm: " + await look.WarmPeopleAsync(cts.Token)); } catch (OperationCanceledException) { } catch (Exception e) { Console.WriteLine($"serve: actor lookup not warmed ({e.GetType().Name}: {e.Message}); the first actor search loads it"); } });
        if (a.Has("download-service")) await DownloadServiceHost.StartAsync(server, store, paths, cfg, a, cts.Token);
        server.ReadyAfterSeconds = sw.Elapsed.TotalSeconds; server.Ready = true;
        Console.WriteLine($"serve: ready after {sw.Elapsed.TotalSeconds:0.0}s");
        try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
        using (var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5))) { try { await app.StopAsync(stopTimeout.Token); } catch (OperationCanceledException) { } }
        return 0;
    }
}
