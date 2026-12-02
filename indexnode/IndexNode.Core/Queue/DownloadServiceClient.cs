using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>The downloader's only two calls to the download service: where the work queue is (bootstrap) and one claimed item when the work queue has nothing ready.</summary>
public static class DownloadServiceClient
{
    public static async Task<NextClaim?> NextAsync(HttpClient http, string url, string? token, string node, string[] stages, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/v1/download/next") { Content = new StringContent(new JsonObject { ["node"] = node, ["stages"] = new JsonArray(stages.Select(x => (JsonNode?)x).ToArray()) }.ToJsonString(), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(90));   // 0.13.55: was 30 s; a download is checked again inside the call (about 12 s a check, the service stops starting them after 25 s)
        using var res = await http.SendAsync(req, cts.Token);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"the download service answered {(int)res.StatusCode}");
        var j = JsonNode.Parse(await res.Content.ReadAsStringAsync(cts.Token)) as JsonObject;
        if (j == null || j["none"] is not null || (string?)j["subject"] is not { } s) return null;
        return new NextClaim(s, (string?)j["stage"] ?? "download", (int)(j["epoch"] ?? 0), (string?)j["lease"] ?? "");
    }

    /// <summary>0.13.49: POST /v1/download/sampled: the download of the upload this node just sampled, claimed for it, or why there is none. A service older than 0.13.49 answers 404 (an HttpRequestException with that status).</summary>
    public static async Task<(NextClaim? Claim, string Outcome)> SampledAsync(HttpClient http, string url, string? token, string node, string id, TimeSpan timeout, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/v1/download/sampled") { Content = new StringContent(new JsonObject { ["node"] = node, ["id"] = id }.ToJsonString(), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout);
        using var res = await http.SendAsync(req, cts.Token);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"the download service answered {(int)res.StatusCode}", null, res.StatusCode);
        var j = JsonNode.Parse(await res.Content.ReadAsStringAsync(cts.Token)) as JsonObject;
        var outcome = (string?)j?["outcome"] ?? "no answer";
        if (j == null || (string?)j["subject"] is not { } s) return (null, outcome);
        return (new NextClaim(s, (string?)j["stage"] ?? "download", (int)(j["epoch"] ?? 0), (string?)j["lease"] ?? ""), outcome);
    }

    /// <summary>0.13.135: resolve a channel or playlist address with <paramref name="tools"/> (one small yt-dlp call: its kind, id and name), add it as a source at the service (POST /v1/sources),
    /// then list it and hand the listing over (<see cref="ListDirectAsync"/>), so its videos are in the table at once. Returns { id, kind, name, added, priority, listed, result }.</summary>
    public static async Task<JsonObject> AddSourceAsync(ITools tools, HttpClient http, string url, string? token, string node, string address, int priority, Func<DateTimeOffset> now, CancellationToken ct)
    {
        var job = await Sources.ResolveAsync(tools, address, "dynamic", ["videos"], false, -1, 480, ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/v1/sources") { Content = new StringContent(new JsonObject { ["url"] = address, ["kind"] = job.Kind, ["ytId"] = job.Id, ["name"] = job.Name, ["priority"] = priority, ["by"] = node }.ToJsonString(), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(req, ct); var text = await res.Content.ReadAsStringAsync(ct); var j = (text.Length > 0 ? JsonNode.Parse(text) : null) as JsonObject ?? new JsonObject();
        if (!res.IsSuccessStatusCode) throw new HttpRequestException((string?)j["error"] ?? $"the service answered {(int)res.StatusCode}", null, res.StatusCode);
        var id = (string?)j["id"] ?? job.JobId;
        try { var l = await ListDirectAsync(tools, http, url, token, node, id, now, ct); j["listed"] = (int?)l["listed"]; j["result"] = (string?)l["result"]; }
        catch (Exception e) when (e is not OperationCanceledException) { j["listError"] = e.Message.Length > 200 ? e.Message[..200] : e.Message; }   // added all the same: its first listing stays due
        return j;
    }

    /// <summary>0.13.133 the direct listing: ask the service what to list (GET /v1/sources/&lt;id&gt;/listing), list it with <paramref name="tools"/>, hand the whole listing back (POST, same route).
    /// Returns { id, listed, subscribers, result }. Nothing is queued and no store is touched by the caller.</summary>
    public static async Task<JsonObject> ListDirectAsync(ITools tools, HttpClient http, string url, string? token, string node, string id, Func<DateTimeOffset> now, CancellationToken ct)
    {
        string route = url.TrimEnd('/') + "/v1/sources/" + Uri.EscapeDataString(id) + "/listing";
        async Task<JsonObject> Send(HttpMethod m, string? body)
        {
            using var req = new HttpRequestMessage(m, route); if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await http.SendAsync(req, ct); var text = await res.Content.ReadAsStringAsync(ct); var j = (text.Length > 0 ? JsonNode.Parse(text) : null) as JsonObject;
            if (!res.IsSuccessStatusCode) throw new HttpRequestException((string?)j?["error"] ?? $"the service answered {(int)res.StatusCode}", null, res.StatusCode);
            return j ?? new JsonObject();
        }
        var spec = await Send(HttpMethod.Get, null);
        var job = new JobDescriptor { Stage = "refresh", JobId = id, Kind = (string?)spec["kind"], Id = (string?)spec["ytId"], Name = (string?)spec["name"], Tabs = (spec["tabs"] as JsonArray)?.Select(x => (string)x!).ToArray() };
        if (job.Kind is not ("playlist" or "channel") || string.IsNullOrEmpty(job.Id)) throw new InvalidOperationException("the service gave no kind or id for " + id);
        var (listed, subs) = await RefreshStage.ListWithAsync(tools, job, 0, ct);
        var result = RefreshStage.FullResult(job, listed, subs, now());
        var body = System.Text.Json.JsonSerializer.SerializeToNode(result, Protocol.Json)!.AsObject(); body["node"] = node;
        var said = await Send(HttpMethod.Post, body.ToJsonString());
        return new JsonObject { ["id"] = id, ["listed"] = listed.Count, ["subscribers"] = result.Subscribers, ["result"] = (string?)said["result"] };
    }

    public static async Task<(string Container, string Path)?> QueueAsync(HttpClient http, string url, string? token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + "/v1/download/queue");
        if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(req, ct); if (!res.IsSuccessStatusCode) return null;
        var j = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) as JsonObject; return j == null ? null : ((string?)j["container"] ?? "", (string?)j["path"] ?? "");
    }
}
