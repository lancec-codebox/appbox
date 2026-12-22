using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>One item the Worker reserved: the source, the video id, the member row's properties and the source's maxHeight.</summary>
public sealed record QueueItem(string Source, string Id, JsonObject Props, int? MaxHeight);

/// <summary>The native queue routes of the dh-table Worker (workers/table/QUEUE.md, built on dramahound branch d1-queue): /claim /complete /release /status /list. One request each; the reservation is on the member row (resNode / resRound / resAt / resUntil).</summary>
public sealed class TableQueue
{
    readonly HttpClient http; readonly string baseUrl, key;
    public TableQueue(HttpClient http, string workerUrl, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("INDEXNODE_TABLE_URL is set but INDEXNODE_TABLE_KEY (the x-table-key) is not");
        if (!Uri.TryCreate(workerUrl.Trim(), UriKind.Absolute, out var u) || (u.Scheme != "https" && !u.IsLoopback)) throw new InvalidOperationException("INDEXNODE_TABLE_URL must be the dh-table Worker's https URL");
        this.http = http; this.key = key.Trim(); baseUrl = u.GetLeftPart(UriPartial.Authority); Redact.Register(this.key);
    }

/// <summary>The wait between retries of a queue POST; tests replace it so they need not sleep.</summary>
    public static Func<TimeSpan, CancellationToken, Task> Backoff { get; set; } = (d, ct) => Task.Delay(d, ct);
    async Task<JsonObject> SendAsync(HttpMethod m, string path, JsonObject? body, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var q = new HttpRequestMessage(m, baseUrl + path); q.Headers.TryAddWithoutValidation("x-table-key", key); q.Headers.TryAddWithoutValidation("Accept", "application/json"); StoreMeter.Attribute(q);
            if (body != null) q.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            HttpResponseMessage r;
            try { r = await http.SendAsync(q, ct); }
            catch (HttpRequestException) when (attempt < 4) { await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt * attempt), ct); continue; }
            using (r)
            {
                var text = await r.Content.ReadAsStringAsync(ct);
                // /claim /complete /release: any 5xx or 429 is retried 3 times after 2, 4, 8 s, then the usual error. Reads keep the short retry on 429/502/503/504.
                if (m == HttpMethod.Post && ((int)r.StatusCode >= 500 || r.StatusCode == HttpStatusCode.TooManyRequests) && attempt < 4) { await Backoff(TimeSpan.FromSeconds(2 << (attempt - 1)), ct); continue; }
                if (m != HttpMethod.Post && (r.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout) && attempt < 4) { await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt * attempt), ct); continue; }
                if (!r.IsSuccessStatusCode) throw new StorageException((int)r.StatusCode, "TableQueueError", Redact.Sas($"{m} {path}: HTTP {(int)r.StatusCode} {text[..Math.Min(text.Length, 600)]}"));
                return JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("queue route answered a non-object");
            }
        }
    }

    /// <summary>"?stage=process" for the process stage; the download stage (the default) adds nothing, so its calls are unchanged.</summary>
    static string StageQuery(string? stage) => string.IsNullOrEmpty(stage) || stage == "download" ? "" : "?stage=" + Uri.EscapeDataString(stage);

    /// <summary>POST /claim: reserves up to <paramref name="n"/> waiting rows for <paramref name="node"/> for <paramref name="ttl"/> (an expired reservation is taken over by the same statement). <paramref name="ids"/> limits the claim to a candidate list (kept in that order; at most 400); <paramref name="source"/> to one source. At most 100 per call.</summary>
    public async Task<List<QueueItem>> ClaimAsync(string node, int n, TimeSpan ttl, string? source, IReadOnlyList<string>? ids, string? round, CancellationToken ct, string? stage = null)
    {
        var b = new JsonObject { ["node"] = node, ["n"] = Math.Min(n, 100), ["ttl"] = (int)Math.Ceiling(ttl.TotalSeconds) };
        if (source != null) b["source"] = source; if (round != null) b["round"] = round;
        if (ids != null) b["ids"] = new JsonArray(ids.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
        var j = await SendAsync(HttpMethod.Post, "/claim" + StageQuery(stage), b, ct);
        return (j["items"] as JsonArray ?? []).OfType<JsonObject>().Select(i => new QueueItem((string)i["source"]!, (string)i["id"]!, i["props"] as JsonObject ?? new JsonObject(), i["maxHeight"] is JsonValue v && v.TryGetValue<int>(out var h) ? h : null)).ToList();
    }

    /// <summary>POST /complete: the node's finished items ({source, id, state = done|duplicate|unavailable|failed, uploadId?}); per item true = recorded, false = lost (the reservation was taken over, or the row is already terminal).</summary>
    public async Task<List<(string Source, string Id, bool Ok)>> CompleteAsync(string node, IReadOnlyList<(string Source, string Id, string State, string? UploadId)> items, CancellationToken ct, string? stage = null)
    {
        var a = new JsonArray(); foreach (var it in items) { var o = new JsonObject { ["source"] = it.Source, ["id"] = it.Id, ["state"] = it.State }; if (it.UploadId != null) o["uploadId"] = it.UploadId; a.Add(o); }
        var j = await SendAsync(HttpMethod.Post, "/complete" + StageQuery(stage), new JsonObject { ["node"] = node, ["items"] = a }, ct);
        return (j["items"] as JsonArray ?? []).OfType<JsonObject>().Select(i => ((string)i["source"]!, (string)i["id"]!, (string?)i["result"] == "ok")).ToList();
    }

    /// <summary>POST /release: clears this node's reservations of the items (a null source = the id in whichever source the node holds it), or all of its own when <paramref name="items"/> is null. Returns how many were cleared.</summary>
    public async Task<int> ReleaseAsync(string node, IReadOnlyList<(string? Source, string Id)>? items, CancellationToken ct)
    {
        var b = new JsonObject { ["node"] = node };
        if (items == null) b["all"] = true; else { var a = new JsonArray(); foreach (var it in items) { var o = new JsonObject { ["id"] = it.Id }; if (it.Source != null) o["source"] = it.Source; a.Add(o); } b["items"] = a; }
        int n = 0;
        if (items is { Count: > 100 }) { foreach (var chunk in items.Chunk(100)) n += await ReleaseAsync(node, chunk, ct); return n; }
        return (int?)(await SendAsync(HttpMethod.Post, "/release", b, ct))["released"] ?? 0;
    }

    /// <summary>GET /status[?source=]: the Worker's JSON (sources, nodes, totals).</summary>
    public Task<JsonObject> StatusAsync(string? source, CancellationToken ct) => SendAsync(HttpMethod.Get, "/status" + (source != null ? "?source=" + Uri.EscapeDataString(source) : ""), null, ct);

    /// <summary>GET /list: one page (state = waiting|reserved|done|..., node, after = the cursor of the page before).</summary>
    public Task<JsonObject> ListAsync(string? source, string? state, string? node, string? after, string? afterSource, int limit, CancellationToken ct)
    {
        var qs = new List<string> { "limit=" + limit }; void Add(string k, string? v) { if (v != null) qs.Add(k + "=" + Uri.EscapeDataString(v)); }
        Add("source", source); Add("state", state); Add("node", node); Add("after", after); Add("afterSource", afterSource);
        return SendAsync(HttpMethod.Get, "/list?" + string.Join('&', qs), null, ct);
    }
}
