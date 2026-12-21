using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using IndexNode.Hosting;

namespace IndexNode.Plugin;

/// <summary>
/// Plugin 0.2.0: the phone as a node of the NEW flow, the way a runner node works (docs/fleet-two-step.yml, docs/listing-step.md) and on the same Workers.
///   1. listing (first step, unless noRefresh): up to listAllowance stale sources, each claimed on its row with If-Match (listNode/listUntil) and listed through Medusa's yt-dlp; the plan is written to D1 by the dh-table Worker;
///   2. claim: POST /claim on the dh-table Worker (a reservation on the member row: resNode, resRound, resAt, resUntil), the way `queue claim` does it;
///   3. compute: the Core download stage (and the sample step) into a local folder, exactly as `node compute --download-only` does; the files are then the item's folder;
///   4. upload: presign, PUT, complete on the dh-stage Worker (R2 staging; the Worker copies to Azure). The phone never holds the storage SAS for this: only the node key;
///   5. complete: POST /complete on the dh-table Worker (done, with the upload id), unfinished items POST /release; a heartbeat PUT /stage/status/nodes/&lt;node&gt; at the start, after each item and at the end.
/// No queue log is read or written (it is sealed), no check server is called.
/// </summary>
public static class PhoneNode
{
    /// <summary>The download gate's wait (the pace between downloads): tests replace it.</summary>
    public static Func<TimeSpan, CancellationToken, Task>? GateDelay { get; set; }
    public static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(90);
    const long MultipartOver = 100L << 20, PartSize = 64L << 20;

    public sealed record Item(string Id, string Source, string? Url, int? MaxHeight, string? Format);

    public static string RoundId(DateTimeOffset now) => "p" + now.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
    public static string NodeName(IHost h) => string.IsNullOrEmpty(h.NodeName) ? h.NodeId : h.NodeName;

    static HttpClient HttpOf(IHost host) => new(new HostHttpHandler(host)) { Timeout = TimeSpan.FromMinutes(5) };

    public static async Task<string> RunAsync(IHost host, JsonObject a, CancellationToken ct, HttpClient? http = null)
    {
        if (PhoneConfig.KeysMissing(host)) { try { await PhoneConfig.RefreshKeysAsync(host, ct); } catch (InvalidOperationException e) { host.Log("keys: " + e.Message); } }
        var cfg = PhoneConfig.Load(host);
        var (tableUrl, tableKey) = cfg.Table(); var (stageUrl, stageKey) = cfg.Stage();
        Log.Out = new HostLogWriter(host);
        http ??= HttpOf(host);
        var node = NodeName(host); var now = DateTimeOffset.UtcNow; var round = (string?)a["round"] is { Length: > 0 } r ? r : RoundId(now);
        int maxJobs = Math.Max(1, (int?)a["maxJobs"] ?? 5); int maxHeight = (int?)a["maxHeight"] ?? 480; bool noRefresh = (bool?)a["noRefresh"] ?? false;
        int listAllowance = noRefresh ? 0 : Math.Max(0, (int?)a["listAllowance"] ?? 1); string? onlySource = (string?)a["source"]; bool sample = (bool?)a["sample"] ?? true;
        var queue = new TableQueue(http, tableUrl, tableKey); var table = RestMediaTable.Worker(http, tableUrl, tableKey);
        var stage = new PhoneStage(host, stageUrl, stageKey);
        int done = 0, released = 0, listed = 0, failed = 0;
        host.SetStatus("running", null, 0);
        await stage.HeartbeatAsync(node, round, null, null, null, ct);
        if (listAllowance > 0)
        {
            try { listed = await ListAsync(host, table, node, listAllowance, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { host.Log("listing: " + Redact.Sas(e.Message)); }   // a listing never fails the node: downloads go on
        }
        var items = await queue.ClaimAsync(node, maxJobs, ClaimTtl, onlySource, null, round, ct);
        host.Log($"claim: {items.Count} item(s) reserved for {node} (round {round})");
        var mine = items.Select(i => new Item(i.Id, i.Source, i.Props["url"]?.GetValue<string>(), i.MaxHeight ?? maxHeight, i.Props["format"]?.GetValue<string>())).ToList();
        var left = mine.ToList();
        try
        {
            foreach (var it in mine)
            {
                ct.ThrowIfCancellationRequested();
                host.SetStatus("running", it.Id, mine.Count == 0 ? 0 : (double)(done + failed) / mine.Count);
                try
                {
                    var uploadId = await ComputeAndUploadAsync(host, stage, it, ct, sample);
                    var res = await queue.CompleteAsync(node, [(it.Source, it.Id, "done", uploadId)], ct);
                    if (res.Count > 0 && res[0].Ok) done++; else host.Log($"complete {it.Id}: lost (the reservation was taken over or the row is already final)");
                    left.Remove(it);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    failed++; var why = Redact.Sas(StageMessage(e));
                    host.Log($"item {it.Id}: {why}");
                    if (e is PermanentFailure) { await queue.CompleteAsync(node, [(it.Source, it.Id, "unavailable", null)], ct); left.Remove(it); }   // gone or private: final
                }
                await stage.HeartbeatAsync(node, round, null, done, released, ct);
            }
        }
        finally
        {
            if (left.Count > 0)
            {   // what was not finished (a failure, a stop, a drain) goes back to the queue now; it would also expire by itself
                try { released = await queue.ReleaseAsync(node, left.Select(i => ((string?)i.Source, i.Id)).ToList(), CancellationToken.None); } catch (Exception e) { host.Log("release: " + Redact.Sas(e.Message)); }
            }
            try { await stage.HeartbeatAsync(node, round, null, done, released, CancellationToken.None); } catch (Exception e) { host.Log("heartbeat: " + Redact.Sas(e.Message)); }
        }
        host.SetStatus("idle", null, null);
        return new JsonObject { ["jobsStarted"] = mine.Count, ["done"] = done, ["failed"] = failed, ["released"] = released, ["listed"] = listed, ["round"] = round, ["version"] = NodePlugin.Version, ["flow"] = "d1" }.ToJsonString();
    }

    static string StageMessage(Exception e) => e.Message.Length > 300 ? e.Message[..300] : e.Message;

    /// <summary>The listing step: the stale sources in walk order, each claimed (If-Match) and listed through Medusa, at most <paramref name="allowance"/> of them.</summary>
    public static async Task<int> ListAsync(IHost host, RestMediaTable table, string node, int allowance, CancellationToken ct)
    {
        var rows = await table.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", [.. SourceTable.SourceFields, "listedAt", "listNode", "listUntil", "listFreshHours"], ct);
        var byId = rows.ToDictionary(r => r.RowKey, StringComparer.Ordinal);
        var ordered = TableWalk.Order(rows.Select(r => TableWalk.SrcOf(r.RowKey, TableWalk.ConfigOf(r), r.Str("lastFullAt")))).Select(s => byId[s.Id]).ToList();
        int n = 0; var t0 = DateTimeOffset.UtcNow;
        foreach (var row in ordered)
        {
            if (n >= allowance || (DateTimeOffset.UtcNow - t0).TotalMinutes >= 10) break;
            var now = DateTimeOffset.UtcNow;
            if (!Stale(row, now)) continue;
            if (HeldByOther(row, node, now)) continue;
            try { var r = await ListOneAsync(host, table, node, row, ct, force: false); if ((string?)r["outcome"] == "listed") n++; }
            catch (Exception e) when (e is not OperationCanceledException) { host.Log($"listing {row.RowKey}: failed ({Redact.Sas(StageMessage(e))})"); }
        }
        return n;
    }


    /// <summary>Claims a source row (If-Match on listNode/listUntil), lists it through Medusa and writes the plan to D1. force = the owner asked for this source: it is listed even when it is fresh (a live claim of another node still stops it).
    /// Returns { id, outcome: listed|lost claim|held, listed, new, returned, gone, result }; a failure clears the claim, says why on the row (lastResult) and throws.</summary>
    public static async Task<JsonObject> ListOneAsync(IHost host, RestMediaTable table, string node, TableRow row, CancellationToken ct, bool force)
    {
        var now = DateTimeOffset.UtcNow;
        if (HeldByOther(row, node, now)) return new JsonObject { ["id"] = row.RowKey, ["outcome"] = "held", ["result"] = "another node is listing it" };
        var claim = new JsonObject { ["listNode"] = node, ["listUntil"] = Iso(now + TimeSpan.FromMinutes(15)) };
        if (!await table.MergeIfAsync(SourceTable.SourcePartition, row.RowKey, claim, ETagOf(row), ct)) return new JsonObject { ["id"] = row.RowKey, ["outcome"] = "lost claim", ["result"] = "another node took it first" };
        var kind = row.Str("kind") ?? (row.RowKey.StartsWith("pl-", StringComparison.Ordinal) ? "playlist" : "channel");
        try
        {
            var tabs = (row.Str("tabs") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var name = row.Str("name") ?? row.RowKey; int lookBack = (int)(row.Num("lookBack") ?? 0); bool never = string.IsNullOrEmpty(row.Str("lastFullAt"));
            var job = JobDescriptor.NewSource(kind, row.Str("ytId") ?? row.RowKey, name, row.Str("schedule") ?? "1h", tabs.Length > 0 ? tabs : ["videos"], false, 0, (int)(row.Num("maxHeight") ?? 480));
            int end = (never && kind == "channel" && lookBack > 0 && !force) ? lookBack : 0;
            var (listed, about) = await RefreshStage.ListAboutAsync(host.Tools, job, end, ct);
            var entries = RefreshStage.FullResult(job, listed, about.Subscribers, now, about).Listed!;
            var known = await SourceTable.ReadMembersAsync(table, row.RowKey, ct);
            var plan = SourceTable.Compute(known, entries, end == 0, kind, name, Protocol.Utc(now), row.Num("listed") is double d ? (int)d : null);
            if (about.Subscribers is { } sc && kind == "channel") plan.Source["subscribers"] = sc;
            plan.Source["listedAt"] = Protocol.Utc(now); plan.Source["listNode"] = ""; plan.Source["listUntil"] = "";
            await SourceTable.ApplyAsync(table, row.RowKey, plan, ct);
            if (kind == "channel" && (plan.Gone.Count > 0 || plan.Returned.Count > 0)) await SourceTable.MarkUploadsAsync(table, row.RowKey, plan.Gone, plan.Returned, Protocol.Utc(now), ct);
            host.Log($"listing {row.RowKey}: {plan.Listed} listed, {plan.New.Count} new, {plan.Returned.Count} back, {plan.Gone.Count} gone");
            return new JsonObject { ["id"] = row.RowKey, ["outcome"] = "listed", ["listed"] = plan.Listed, ["new"] = plan.New.Count, ["returned"] = plan.Returned.Count, ["gone"] = plan.Gone.Count, ["subscribers"] = about.Subscribers, ["result"] = $"{plan.Listed} listed: {plan.New.Count} new, {plan.Missed.Count} missed, {plan.Gone.Count} gone, {plan.Returned.Count} back" };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            try { await table.MergeAsync(SourceTable.SourcePartition, row.RowKey, new JsonObject { ["listNode"] = "", ["listUntil"] = "", ["lastResult"] = "listing failed: " + Redact.Sas(StageMessage(e)) }, CancellationToken.None); } catch (Exception) { }
            throw;
        }
    }

    static bool TryTime(string? s, out DateTimeOffset t) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out t);
    public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
    public static string ETagOf(TableRow r) => "W/\"datetime'" + Uri.EscapeDataString(r.Timestamp ?? "") + "'\"";
    public static bool Stale(TableRow r, DateTimeOffset now) => !TryTime(r.Str("listedAt"), out var at) || now - at >= TimeSpan.FromHours(r.Num("listFreshHours") is double o and > 0 ? o : 24);
    public static bool HeldByOther(TableRow r, string node, DateTimeOffset now) => !string.IsNullOrEmpty(r.Str("listNode")) && r.Str("listNode") != node && TryTime(r.Str("listUntil"), out var u) && u > now;

    /// <summary>Compute (download, then the sample step) into a folder of the app's files, then upload every file to R2 staging. Returns the upload id of the item.</summary>
    public static async Task<string> ComputeAndUploadAsync(IHost host, PhoneStage stage, Item it, CancellationToken ct, bool sample = true)
    {
        var root = Path.Combine(host.FilesDir, "work", it.Id); if (Directory.Exists(root)) Directory.Delete(root, true);
        var storeDir = Path.Combine(root, ".store"); Directory.CreateDirectory(storeDir);
        try
        {
            var paths = new Paths("");
            var raw = new LocalStore(storeDir); var store = StageZipStore.Wrap(raw, Path.Combine(root, "zips"));
            var tools = host.Tools; var gate = new DownloadGate(GateDelay);
            var job = new JobDescriptor { Stage = "download", JobId = it.Id, Url = it.Url ?? "https://www.youtube.com/watch?v=" + it.Id, MaxHeight = it.MaxHeight, Format = it.Format, AddedAt = Protocol.NowUtc() };
            JobContext Ctx(string stg) => new() { Job = job, Stage = stg, Store = store, Paths = paths, NodeId = host.NodeId, Token = ct, ThreadShare = () => 1, Report = (s, p) => host.SetStatus("running", it.Id + ": " + s + (p != null ? " " + p : ""), null) };
            await new DownloadStage(tools, store, gate).RunAsync(Ctx("download"));
            if (sample) await new SampleStage(tools, store, gate, new PreCheckSettings()).RunAsync(Ctx("sample"));
            var vdir = Path.Combine(storeDir, "videos", it.Id);
            if (!Directory.Exists(vdir)) throw new InvalidOperationException("the download left no files");
            await stage.UploadFolderAsync(it.Id, vdir, ct);
            return it.Id;
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}

/// <summary>The phone's client of the dh-stage Worker (the same routes as the runner's StageClient): presign, PUT to the presigned URL, complete, status, and the node heartbeat. The node key is only a header.</summary>
public sealed class PhoneStage(IHost host, string baseUrl, string nodeKey)
{
    readonly string root = baseUrl.TrimEnd('/');
    public const string DestRoot = "index/videos/";

    async Task<JsonNode> CallAsync(string method, string path, JsonNode? body, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            var h = new Dictionary<string, string> { ["x-node-key"] = nodeKey, ["Accept"] = "application/json" };
            byte[]? b = null; if (body != null) { b = Encoding.UTF8.GetBytes(body.ToJsonString()); h["Content-Type"] = "application/json"; }
            HostResponse r;
            try { r = await host.HttpAsync(method, root + path, h, b, 4 << 20, ct); }
            catch (HttpRequestException) when (attempt < 3) { await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct); continue; }
            if (r.Status >= 500 && attempt < 3) { await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct); continue; }
            if (r.Status is < 200 or >= 300) throw new InvalidOperationException($"{method} {path.Split('?')[0]}: HTTP {r.Status} {Scrub(r.Text.Length > 200 ? r.Text[..200] : r.Text)}");
            return string.IsNullOrWhiteSpace(r.Text) ? new JsonObject() : JsonNode.Parse(r.Text) ?? new JsonObject();
        }
    }

    public static string Scrub(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"(https?://[^\s""'<>?]+)\?[^\s""'<>]*", "$1?…");

    /// <summary>PUT /stage/status/nodes/&lt;node&gt;: the node's status file (schema 1), written at the start, after each item and at the end (`job status`).</summary>
    public async Task HeartbeatAsync(string node, string round, JsonNode? listing, int? done, int? released, CancellationToken ct)
    {
        var o = new JsonObject { ["schema"] = 1, ["node"] = node, ["round"] = round, ["at"] = Protocol.NowUtc(), ["version"] = NodePlugin.Version, ["kind"] = "android", ["listing"] = listing?.DeepClone(), ["work"] = done == null && released == null ? null : new JsonObject { ["done"] = done ?? 0, ["released"] = released ?? 0 } };
        try { await CallAsync("PUT", "/stage/status/nodes/" + Uri.EscapeDataString(node), o, ct); }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException) { host.Log("heartbeat: " + Scrub(e.Message)); }   // a missed heartbeat never stops the node
    }

    /// <summary>The Worker's file names hold no '/': a file in a sub-folder of the item goes up as its own upload `&lt;id&gt;.&lt;dir&gt;` with destPrefix `index/videos/&lt;id&gt;/&lt;dir&gt;`.</summary>
    public static (string UploadId, string? DestPrefix, string Leaf) Split(string id, string name)
    {
        var i = name.LastIndexOf('/'); if (i < 0) return (id, null, name);
        var dir = name[..i]; return (id + "." + dir.Replace('/', '.'), DestRoot + $"{id}/{dir}", name[(i + 1)..]);
    }

    public async Task UploadFolderAsync(string id, string dir, CancellationToken ct)
    {
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => (Name: Path.GetRelativePath(dir, f).Replace('\\', '/'), Path: f, Size: new FileInfo(f).Length)).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        foreach (var g in files.Select(f => (F: f, S: Split(id, f.Name))).GroupBy(x => (x.S.UploadId, x.S.DestPrefix)).OrderBy(g => g.Key.DestPrefix == null ? 0 : 1).ThenBy(g => g.Key.UploadId, StringComparer.Ordinal))
        {
            var (uploadId, dest) = g.Key;
            var have = new Dictionary<string, long>(StringComparer.Ordinal);
            try { foreach (var kv in (await CallAsync("GET", "/stage/status/" + Uri.EscapeDataString(uploadId), null, ct))["files"] as JsonObject ?? []) if ((string?)kv.Value?["state"] is "pending" or "copying" or "staged" or "done") have[kv.Key] = (long?)kv.Value?["size"] ?? 0; }
            catch (InvalidOperationException e) when (e.Message.Contains("HTTP 404")) { }
            var todo = g.Select(x => (Leaf: x.S.Leaf, x.F.Path, x.F.Size)).Where(f => !(have.TryGetValue(f.Leaf, out var sz) && sz == f.Size)).ToList();
            if (todo.Count == 0) continue;
            var ask = new JsonArray(todo.Select(f => { int parts = f.Size <= MultipartOver ? 1 : (int)((f.Size + PartSize - 1) / PartSize); var o = new JsonObject { ["name"] = f.Leaf, ["size"] = f.Size }; if (parts > 1) { o["parts"] = parts; o["partSize"] = PartSize; } return (JsonNode)o; }).ToArray());
            var req = new JsonObject { ["uploadId"] = uploadId, ["files"] = ask }; if (dest != null) req["destPrefix"] = dest;
            var pres = (await CallAsync("POST", "/stage/presign", req, ct))["files"]?.AsArray() ?? throw new InvalidOperationException("presign: no files in the answer");
            var done = new JsonArray();
            foreach (var f in todo)
            {
                var p = pres.FirstOrDefault(x => (string?)x!["name"] == f.Leaf) ?? throw new InvalidOperationException($"presign: no answer for {f.Leaf}");
                string md5 = await Md5Async(f.Path, ct); var d = new JsonObject { ["name"] = f.Leaf, ["size"] = f.Size, ["md5"] = md5 };
                if (p["multipart"]?.GetValue<bool>() == true)
                {
                    var etags = new JsonArray(); long off = 0;
                    foreach (var pt in p["parts"]!.AsArray())
                    {
                        long size = (long)pt!["size"]!; var etag = await PutAsync((string)pt["url"]!, f.Path, off, size, ct); off += size;
                        etags.Add(new JsonObject { ["partNumber"] = (int)pt["partNumber"]!, ["etag"] = etag });
                    }
                    d["parts"] = etags;
                }
                else await PutAsync((string?)p["url"] ?? throw new InvalidOperationException($"presign: no url for {f.Leaf}"), f.Path, 0, f.Size, ct);
                done.Add(d);
            }
            var r = await CallAsync("POST", "/stage/complete", new JsonObject { ["uploadId"] = uploadId, ["files"] = done }, ct);
            if (r["ok"]?.GetValue<bool>() == false) throw new InvalidOperationException("complete refused: " + r["problems"]?.ToJsonString());
        }
    }

    static async Task<string> Md5Async(string path, CancellationToken ct) { await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true); return Convert.ToHexString(await MD5.HashDataAsync(fs, ct)).ToLowerInvariant(); }

    /// <summary>One PUT of a range of a file to a presigned URL (a part is at most 64 MB in memory); 3 retries. Returns the ETag.</summary>
    async Task<string?> PutAsync(string url, string path, long offset, long length, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var buf = new byte[length]; await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { fs.Seek(offset, SeekOrigin.Begin); await fs.ReadExactlyAsync(buf, ct); }
                var r = await host.HttpAsync("PUT", url, new Dictionary<string, string> { ["Content-Type"] = "application/octet-stream" }, buf, 1 << 16, ct);
                if ((r.Status >= 500 || r.Status == 429) && attempt < 3) { await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct); continue; }
                if (r.Status is < 200 or >= 300) throw new InvalidOperationException($"PUT {Path.GetFileName(path)}: HTTP {r.Status}");
                return r.Headers.Split('\n').Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Equals("ETag", StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Trim().Trim('"')).FirstOrDefault();
            }
            catch (HttpRequestException) when (attempt < 3) { await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct); }
        }
    }
    const long MultipartOver = 100L << 20, PartSize = 64L << 20;
}
