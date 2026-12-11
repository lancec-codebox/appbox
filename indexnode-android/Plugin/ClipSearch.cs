using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndexNode.Hosting;

namespace IndexNode.Plugin;

/// <summary>
/// 0.1.9 "clipSearch" (owner, 2026-12-11: "just add a search box ... along with the picture search"): text-to-frame search on the check server,
/// POST /v1/clip/search {q, k, perDrama, mode: "codes"} (IndexNode 0.13.186+). Same service as the page's picture search (Loader/ServiceCalls):
/// the setup's checkUrl and checkToken, else the store's index/service.json; 502/503/504 are waited out (the service wakes) up to <see cref="WakeFor"/>.
/// The token goes only into the Authorization header; the answer (hits with upload, t, timestamp, score; dramas = how many dramas were searched) goes back to the page as it is.
/// Hits carry upload and time, so the page shows them with the picture search's own "frames" call.
/// </summary>
public static class ClipSearch
{
    public const string Route = "/v1/clip/search";
    public const int MaxQuery = 300, MaxK = 100, MaxAnswerBytes = 16 << 20;
    public static TimeSpan WakeFor { get; set; } = TimeSpan.FromSeconds(150);
    /// <summary>Waits between tries (tests replace it).</summary>
    public static Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public static bool OkUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || (u.Scheme == "http" && u.Host is "127.0.0.1" or "localhost"));

    /// <summary>The request body for the page's arguments: q (required, trimmed, at most 300 chars), k (1..100, default 30), perDrama (0..20, default 1).</summary>
    public static JsonObject Body(JsonObject a)
    {
        var q = ((string?)a["q"])?.Trim() ?? "";
        if (q.Length == 0) throw new ArgumentException("Type what the scene shows.");
        if (q.Length > MaxQuery) q = q[..MaxQuery];
        int k = Math.Clamp(Int(a, "k") ?? 30, 1, MaxK), pd = Math.Clamp(Int(a, "perDrama") ?? 1, 0, 20);
        return new JsonObject { ["q"] = q, ["k"] = k, ["perDrama"] = pd, ["mode"] = "codes" };
    }
    static int? Int(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
    static string? Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    /// <summary>Where the service is: the setup's check server, else what the store's index/service.json names.</summary>
    public static async Task<(string Url, string? Token)> ResolveAsync(IHost host, CancellationToken ct)
    {
        var url = host.GetSetting("checkUrl");
        if (OkUrl(url)) return (url!.Trim().TrimEnd('/'), host.GetSetting("checkToken"));
        try
        {
            if (!string.IsNullOrEmpty(host.StoreUrl))
            {
                var r = await host.StoreAsync("GET", "/index/service.json", null, null, 1 << 20, ct);
                if (r.Status == 200 && JsonNode.Parse(r.Text) is JsonObject o && Str(o, "url") is { } u && OkUrl(u)) return (u.TrimEnd('/'), Str(o, "token"));
            }
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or InvalidOperationException or UnauthorizedAccessException) { host.Log("clip search: the store's service.json could not be read: " + e.Message); }
        throw new InvalidOperationException("No service is set up: scan a setup QR that carries the check server (Setup, step 3).");
    }

    public static async Task<JsonObject> RunAsync(IHost host, JsonObject a, CancellationToken ct)
    {
        var body = Body(a);
        var (url, token) = await ResolveAsync(host, ct);
        Redact.Register(token);
        var headers = new Dictionary<string, string> { ["Accept"] = "application/json", ["Content-Type"] = "application/json" };
        if (!string.IsNullOrEmpty(token)) headers["Authorization"] = "Bearer " + token;
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        double waited = 0; string last = "";
        for (int attempt = 1; ; attempt++)
        {
            double wait = 5;
            try
            {
                var r = await host.HttpAsync("POST", url + Route, headers, bytes, MaxAnswerBytes, ct);
                JsonNode? j = null; try { j = r.Body.Length > 0 ? JsonNode.Parse(r.Text) : null; } catch (JsonException) { }
                if (r.Status is >= 200 and < 300) return j as JsonObject ?? throw new InvalidOperationException("The service answered with nothing.");
                string said = j is JsonObject jo && Str(jo, "error") is { } e ? e : "HTTP " + r.Status;
                if (r.Status == 401) throw new InvalidOperationException("The service refused this phone's token. Scan a new setup QR (Setup, step 3).");
                if (r.Status == 404) throw new InvalidOperationException("The service has no text search yet (it needs IndexNode 0.13.186).");
                if (r.Status is not (502 or 503 or 504)) throw new InvalidOperationException(said);
                last = said;
                if (j is JsonObject w && w["retryAfterSeconds"] is JsonValue rv && rv.TryGetValue<double>(out var ra)) wait = Math.Clamp(ra, 1, 15);
            }
            catch (HttpRequestException e) { last = e.Message; }
            if (waited + wait > WakeFor.TotalSeconds) throw new HttpRequestException($"The service did not answer in {WakeFor.TotalSeconds:0} s: {Redact.Sas(last)}");
            if (attempt == 1) host.Log("clip search: the service is not ready (" + Redact.Sas(last) + "); waiting for it");
            await Delay(TimeSpan.FromSeconds(wait), ct); waited += wait;
        }
    }
}
