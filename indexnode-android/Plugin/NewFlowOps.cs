using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndexNode.Hosting;

namespace IndexNode.Plugin;

/// <summary>
/// Plugin 0.2.0: the page's reads and writes on the new flow, each one a plugin op (the page never sees an address with a key; the plugin calls the Workers).
///   status        GET  dh-table /status          counts of the queue (waiting, reserved, done, duplicate, unavailable, failed), per node reservations
///   sources       GET  dh-table /status + the `source` rows (Azure-form Query)        the Sources tab
///   sourceSet     merge on the source row: trusted, priority, halted, listNow          (D1 is the only writer; the claim reads halted and prio from these rows)
///   addSource     Medusa resolves the address, the row is written, it is listed at once
///   listSource    the phone lists one source through Medusa and writes the plan to D1
///   describe      the describe progress records (index/describe/progress/*.json) through the store: the metrics stay as they were
///   actorSearch   POST dh-search /actors (the picture is the body, x-search-key)
///   actor         GET  dh-search /actor/&lt;id&gt;
/// Not on the Workers (no route exists): scene search by picture or text needs a query vector (SSCD / CLIP) that the site computes in the browser; the frames of a hit came from the check server.
/// </summary>
public static class NewFlowOps
{
    public static readonly string[] Names = ["config", "setConfig", "status", "sources", "sourceSet", "addSource", "listSource", "describe", "actorSearch", "actor", "ghStart", "ghPoll", "refreshKeys", "ghWho", "ghOut", "fleetStart", "fleetRuns", "stats", "recent"];
    public const int MaxImageBytes = 8 * 1024 * 1024;
    static readonly string[] SourceSelect = ["kind", "name", "url", "ytId", "priority", "halted", "haltReason", "trusted", "schedule", "subscribers", "lookBack", "listed", "present", "lastFullAt", "listedAt", "lastResult", "verdict", "listNode", "listUntil", "added", "gone"];

    static string? Str(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    public static async Task<string> RunAsync(IHost host, string op, JsonObject a, CancellationToken ct, HttpClient? http = null)
    {
        var cfg = PhoneConfig.Load(host);
        http ??= new HttpClient(new HostHttpHandler(host)) { Timeout = TimeSpan.FromMinutes(5) };
        JsonNode r = op switch
        {
            "config" => PhoneConfig.Public(host),
            "setConfig" => PhoneConfig.Apply(host, a),
            "status" => await StatusAsync(http, cfg, ct),
            "sources" => await SourcesAsync(http, cfg, ct),
            "sourceSet" => await SourceSetAsync(host, http, cfg, a, ct),
            "addSource" => await AddSourceAsync(host, http, cfg, a, ct),
            "listSource" => await ListSourceAsync(host, http, cfg, a, ct),
            "describe" => await DescribeAsync(host, ct),
            "actorSearch" => await ActorSearchAsync(http, cfg, a, ct),
            "actor" => await ActorAsync(http, cfg, a, ct),
            "ghStart" => await FleetOps.DeviceStartAsync(host, cfg, ct),
            "ghPoll" => await PollAndKeysAsync(host, cfg, ct),
            "refreshKeys" => await PhoneConfig.RefreshKeysAsync(host, ct),
            "ghWho" => await FleetOps.WhoAsync(host, cfg, ct),
            "ghOut" => SignOut(host),
            "fleetStart" => await FleetOps.StartAsync(host, cfg, a, ct),
            "fleetRuns" => await FleetOps.RunsAsync(host, cfg, a, ct),
            "stats" => await EventsAsync(http, cfg, "/events/summary", a, ["hours", "bucket"], ct),
            "recent" => await EventsAsync(http, cfg, "/events/recent", a, ["limit", "step", "since", "group"], ct),
            _ => throw new ArgumentException("unknown plugin operation " + op),
        };
        if (r is JsonObject o) o["version"] = NodePlugin.Version;
        return r.ToJsonString();
    }

    /// <summary>ghPoll: one poll; on the poll that stores the token, the keys are fetched at once ("keys": {ok, message}) so the first run is: sign in, keys arrive, done.</summary>
    static async Task<JsonObject> PollAndKeysAsync(IHost host, PhoneConfig cfg, CancellationToken ct)
    {
        var p = await FleetOps.DevicePollAsync(host, cfg, ct);
        if ((string?)p["state"] == "ok")
        {
            try { var k = await PhoneConfig.RefreshKeysAsync(host, ct); p["keys"] = new JsonObject { ["ok"] = true, ["message"] = "Keys received." }; p["config"] = k["config"]?.DeepClone(); }
            catch (InvalidOperationException e) { p["keys"] = new JsonObject { ["ok"] = false, ["message"] = e.Message }; }
        }
        return p;
    }

    /// <summary>ghOut: forget the GitHub token (and any sign-in in progress).</summary>
    static JsonObject SignOut(IHost host) { host.SetSetting("ghToken", null); host.SetSetting("ghDevice", null); host.Log("github: signed out"); return new JsonObject { ["signedIn"] = false }; }

    /// <summary>The Status tab's Pipeline and Recent cards (plugin 0.2.2): GET dh-table /events/summary and /events/recent (the event log), with the table key. Only the listed query names are forwarded.</summary>
    static async Task<JsonObject> EventsAsync(HttpClient http, PhoneConfig cfg, string path, JsonObject? a, string[] names, CancellationToken ct)
    {
        var (url, key) = cfg.Table();
        var qs = new List<string>();
        foreach (var n in names) { var v = a?[n]; if (v != null) qs.Add(n + "=" + Uri.EscapeDataString(v.ToString())); }
        using var q = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + path + (qs.Count > 0 ? "?" + string.Join('&', qs) : ""));
        q.Headers.TryAddWithoutValidation("x-table-key", key); q.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var r = await http.SendAsync(q, ct); var text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("dh-table " + path + " HTTP " + (int)r.StatusCode + ": " + (text.Length > 200 ? text[..200] : text));
        return JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException("dh-table " + path + " returned no JSON object");
    }

    static async Task<JsonObject> StatusAsync(HttpClient http, PhoneConfig cfg, CancellationToken ct)
    {
        var (url, key) = cfg.Table(); var s = await new TableQueue(http, url, key).StatusAsync(null, ct);
        var nodes = new JsonArray(); foreach (var g in (s["nodes"] as JsonArray ?? []).OfType<JsonObject>().GroupBy(n => (string?)n["node"] ?? "?"))
            nodes.Add(new JsonObject { ["node"] = g.Key, ["reserved"] = g.Sum(x => (int?)x["reserved"] ?? 0), ["until"] = g.Select(x => (string?)x["earliestUntil"]).Where(x => x != null).Min() });
        return new JsonObject { ["now"] = s["now"]?.DeepClone(), ["totals"] = s["totals"]?.DeepClone(), ["sources"] = (s["sources"] as JsonArray)?.Count ?? 0, ["nodes"] = nodes };
    }

    /// <summary>The Sources tab: every source row joined with its queue counts. Sorted like the claim: priority (higher first), halted last.</summary>
    static async Task<JsonObject> SourcesAsync(HttpClient http, PhoneConfig cfg, CancellationToken ct)
    {
        var (url, key) = cfg.Table(); var q = new TableQueue(http, url, key); var table = RestMediaTable.Worker(http, url, key);
        var status = await q.StatusAsync(null, ct);
        var counts = (status["sources"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(x => (string)x["source"]!, StringComparer.Ordinal);
        var rows = await table.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", SourceSelect, ct);
        var list = new JsonArray();
        foreach (var r in rows.OrderBy(r => r.Bool("halted") == true ? 1 : 0).ThenByDescending(r => r.Num("priority") ?? 0).ThenByDescending(r => r.Num("subscribers") ?? 0).ThenBy(r => r.RowKey, StringComparer.Ordinal))
        {
            var c = counts.GetValueOrDefault(r.RowKey);
            int N(string k) => (int?)c?[k] ?? 0;
            list.Add(new JsonObject
            {
                ["id"] = r.RowKey, ["name"] = r.Str("name") ?? r.RowKey, ["kind"] = r.Str("kind"), ["url"] = r.Str("url"), ["priority"] = (int)(r.Num("priority") ?? 0), ["halted"] = r.Bool("halted") == true, ["haltReason"] = r.Str("haltReason"),
                ["trusted"] = r.Bool("trusted") == true, ["schedule"] = r.Str("schedule"), ["subscribers"] = (long?)r.Num("subscribers"), ["members"] = (int?)r.Num("listed"), ["present"] = (int?)r.Num("present"),
                ["lastListed"] = r.Str("listedAt") ?? r.Str("lastFullAt"), ["lastResult"] = r.Str("lastResult"), ["verdict"] = r.Str("verdict"),
                ["waiting"] = N("waiting"), ["reserved"] = N("reserved"), ["done"] = N("done"), ["duplicate"] = N("duplicate"), ["unavailable"] = N("unavailable"), ["failed"] = N("failed"), ["total"] = N("total"),
                ["listingQueued"] = string.IsNullOrEmpty(r.Str("listedAt")) && r.Str("lastFullAt") != null,
            });
        }
        return new JsonObject { ["sources"] = list, ["totals"] = status["totals"]?.DeepClone() };
    }

    /// <summary>sourceSet {id, trusted?, priority? (0..999), halted?, listNow?, by?}: one merge on the source row; only these fields are ever written here.</summary>
    static async Task<JsonObject> SourceSetAsync(IHost host, HttpClient http, PhoneConfig cfg, JsonObject a, CancellationToken ct)
    {
        var id = Str(a, "id") ?? throw new ArgumentException("sourceSet needs id"); if (id.Length > 64 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))) throw new ArgumentException("sourceSet: not a source id");
        var props = new JsonObject(); var said = new List<string>();
        if (a["trusted"] is JsonValue t && t.TryGetValue<bool>(out var tb)) { props["trusted"] = tb; said.Add(tb ? "trusted" : "trust removed"); }
        if (a["priority"] is JsonValue p && p.TryGetValue<int>(out var pn)) { if (pn is < 0 or > 999) throw new ArgumentException("priority: 0 to 999"); props["priority"] = pn; said.Add("priority " + pn); }
        if (a["halted"] is JsonValue h && h.TryGetValue<bool>(out var hb)) { props["halted"] = hb; props["haltReason"] = hb ? "halted from the phone" + (Str(a, "by") is { } by ? " (" + by[..Math.Min(40, by.Length)] + ")" : "") : ""; said.Add(hb ? "halted" : "resumed"); }
        if (a["listNow"] is JsonValue l && l.TryGetValue<bool>(out var lb) && lb) { props["listedAt"] = ""; props["listNode"] = ""; props["listUntil"] = ""; said.Add("listing due now"); }
        if (props.Count == 0) throw new ArgumentException("sourceSet: nothing to change");
        var (url, key) = cfg.Table(); var table = RestMediaTable.Worker(http, url, key);
        if (await table.GetAsync(SourceTable.SourcePartition, id, ["kind"], ct) == null) throw new InvalidOperationException("no such source: " + id);
        await table.MergeAsync(SourceTable.SourcePartition, id, props, ct);
        host.Log($"source {id}: {string.Join(", ", said)}");
        return new JsonObject { ["id"] = id, ["changes"] = new JsonArray(said.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["source"] = props };
    }

    static async Task<JsonObject> ListRowAsync(IHost host, RestMediaTable table, string node, string id, CancellationToken ct)
    {
        var row = await table.GetAsync(SourceTable.SourcePartition, id, [.. SourceTable.SourceFields, "listedAt", "listNode", "listUntil"], ct) ?? throw new InvalidOperationException("no such source: " + id);
        var res = await PhoneNode.ListOneAsync(host, table, node, row, ct, force: true);
        if ((string?)res["outcome"] != "listed") throw new InvalidOperationException((string?)res["result"] ?? "not listed");
        return res;
    }

    static async Task<JsonObject> ListSourceAsync(IHost host, HttpClient http, PhoneConfig cfg, JsonObject a, CancellationToken ct)
    {
        var id = Str(a, "id") ?? throw new ArgumentException("listSource needs id");
        var (url, key) = cfg.Table(); var table = RestMediaTable.Worker(http, url, key);
        host.Log($"list {id}: asking Medusa for the full listing");
        var r = await ListRowAsync(host, table, PhoneNode.NodeName(host), id, ct);
        host.Log($"list {id}: {r["listed"]} listed; {r["result"]}");
        return r;
    }

    /// <summary>addSource {url, priority}: Medusa's yt-dlp says what the address is; the source row is created (or found) in D1 and listed at once.</summary>
    static async Task<JsonObject> AddSourceAsync(IHost host, HttpClient http, PhoneConfig cfg, JsonObject a, CancellationToken ct)
    {
        var address = Str(a, "url") ?? throw new ArgumentException("addSource needs url");
        int pri = a["priority"] is JsonValue pv && pv.TryGetValue<int>(out var pn) ? pn : 0; if (pri is < 0 or > 999) throw new ArgumentException("priority: 0 to 999");
        var (url, key) = cfg.Table(); var table = RestMediaTable.Worker(http, url, key);
        host.Log("add source: asking Medusa what " + address + " is");
        var job = await Sources.ResolveAsync(host.Tools, address, "dynamic", ["videos"], false, -1, 480, ct);
        var id = job.JobId; var kind = job.Kind ?? "channel";
        var row = new JsonObject
        {
            ["kind"] = kind, ["name"] = job.Name ?? id, ["priority"] = pri, ["url"] = address, ["ytId"] = job.Id ?? id, ["tabs"] = string.Join(",", job.Tabs ?? ["videos"]), ["schedule"] = "dynamic", ["trusted"] = false, ["halted"] = false, ["haltReason"] = "",
            ["lookBack"] = kind == "playlist" ? 0 : RefreshStage.ChannelFirstList, ["maxHeight"] = 480,
        };
        bool added = await table.InsertIfAbsentAsync(SourceTable.SourcePartition, id, row, ct);
        var o = new JsonObject { ["id"] = id, ["kind"] = kind, ["name"] = job.Name ?? id, ["added"] = added, ["priority"] = added ? pri : (int?)null };
        try { var l = await ListRowAsync(host, table, PhoneNode.NodeName(host), id, ct); o["listed"] = (int?)l["listed"]; o["result"] = (string?)l["result"]; }
        catch (Exception e) when (e is not OperationCanceledException) { o["listError"] = e.Message.Length > 200 ? e.Message[..200] : e.Message; }
        host.Log($"add source: {id} ({o["name"]}) {(added ? "added" : "was there already")}; {(o["listError"] is { } le ? "not listed: " + le : o["listed"] + " listed")}");
        return o;
    }

    /// <summary>describe: the nodes' describe progress records from the store (one listing of index/describe/progress/, one read each), summarised by Core's DescribeProgress.</summary>
    static async Task<JsonObject> DescribeAsync(IHost host, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(host.StoreUrl)) return new JsonObject { ["source"] = "none", ["reason"] = "no store in this phone's setup" };
        var http = new HttpClient(new HostStoreHandler(host)) { Timeout = TimeSpan.FromMinutes(2) };
        var store = new RestStore(http, host.StoreUrl + "?" + HostStoreHandler.Placeholder);
        var docs = new List<JsonObject>();
        foreach (var b in await store.ListAsync(DescribeProgress.Dir(new Paths("index/")), false, false, ct))
            if (b.Name.EndsWith(".json", StringComparison.Ordinal) && await store.GetAsync(b.Name, ct) is { } r && JsonNode.Parse(r.Data) as JsonObject is { } d) docs.Add(d);
        if (docs.Count == 0) return new JsonObject { ["source"] = "none", ["reason"] = "no describe node has written a progress record" };
        var now = DateTimeOffset.UtcNow; return DescribeProgress.ToJson(DescribeProgress.Summarize(docs, now), now);
    }

    static byte[] Image(JsonObject a)
    {
        byte[] img; try { img = Convert.FromBase64String(Str(a, "image") ?? throw new ArgumentException("no picture")); } catch (FormatException) { throw new ArgumentException("the picture is not base64"); }
        if (img.Length == 0 || img.Length > MaxImageBytes) throw new ArgumentException($"the picture is empty or over {MaxImageBytes / (1024 * 1024)} MB");
        return img;
    }

    static async Task<JsonNode> SearchCall(HttpClient http, PhoneConfig cfg, HttpMethod m, string path, byte[]? body, string? type, CancellationToken ct)
    {
        var (url, key) = cfg.Search();
        using var req = new HttpRequestMessage(m, url.TrimEnd('/') + path); req.Headers.TryAddWithoutValidation("x-search-key", key); req.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (body != null) { req.Content = new ByteArrayContent(body); req.Content.Headers.TryAddWithoutValidation("Content-Type", type ?? "application/octet-stream"); }
        using var res = await http.SendAsync(req, ct); var text = await res.Content.ReadAsStringAsync(ct);
        JsonNode? j = null; try { j = text.Length > 0 ? JsonNode.Parse(text) : null; } catch (JsonException) { }
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound && j == null) throw new InvalidOperationException("The search Worker refused the key (or has no such route): check the search key in Setup.");
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException((j as JsonObject)?["error"]?.ToString() ?? "the search Worker answered " + (int)res.StatusCode);
        return j ?? throw new InvalidOperationException("The search Worker answered with nothing.");
    }

    /// <summary>actorSearch {image, top?}: the picture is the request body (dh-search finds the faces and embeds them itself).</summary>
    static Task<JsonNode> ActorSearchAsync(HttpClient http, PhoneConfig cfg, JsonObject a, CancellationToken ct)
    {
        int top = a["top"] is JsonValue v && v.TryGetValue<int>(out var n) ? Math.Clamp(n, 1, 20) : 5;
        return SearchCall(http, cfg, HttpMethod.Post, "/actors?top=" + top, Image(a), "image/jpeg", ct);
    }

    static Task<JsonNode> ActorAsync(HttpClient http, PhoneConfig cfg, JsonObject a, CancellationToken ct)
    {
        var id = Str(a, "actor") ?? throw new ArgumentException("actor: no id"); if (id.Length > 64 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '#' or '.' or ':'))) throw new ArgumentException("actor: not an id");
        return SearchCall(http, cfg, HttpMethod.Get, "/actor/" + Uri.EscapeDataString(id), null, null, ct);
    }
}
