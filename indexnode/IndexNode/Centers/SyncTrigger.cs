using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>
/// 2026-12-12 (owner: the phone asks for a sync of the Cloudflare search copy and sees its status). POST /v1/search/sync, the serve token only:
///   {}                  one bounded step of the Worker's /sync (the Worker caps a trigger call at 96 MiB); the Worker's answer comes back as it is ({done, codesBytes, vectorsCopied, ...}) plus "storeOps"-free fields only
///   {"status": true}    read only: the index the last sync left (version, builtAt, frames, uploads, removed, segments)
/// The phone repeats {} until "done" is true. Only one step runs at a time (a second call meets 409 "busy"). The Worker key (TRIGGER_KEY) is accepted by the Worker on /sync only; it is
/// read from INDEXNODE_SYNC_TRIGGER_KEY and the Worker address from INDEXNODE_SYNC_URL (the Worker origin, no path). Either missing: the route answers 404 "sync is not set up".
/// Neither value ever appears in an answer or in the log.
/// </summary>
public sealed class SyncTrigger(HttpClient http, string? url, string? key)
{
    readonly SemaphoreSlim gate = new(1, 1);
    long steps, failures;
    /// <summary>2026-12-16: failed steps are kept in the failure ring too (where "sync"; the message is the status or the exception class, never the Worker's text).</summary>
    public FailureRing Ring { get; init; } = FailureRing.Shared;
    public bool Configured => !string.IsNullOrWhiteSpace(key) && Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || (u.Scheme == "http" && u.IsLoopback));
    public JsonObject Counters() => new() { ["steps"] = Interlocked.Read(ref steps), ["failures"] = Interlocked.Read(ref failures) };

    public static SyncTrigger FromEnvironment(HttpClient http) => new(http, Environment.GetEnvironmentVariable("INDEXNODE_SYNC_URL")?.Trim().TrimEnd('/'), Environment.GetEnvironmentVariable("INDEXNODE_SYNC_TRIGGER_KEY")?.Trim());

    /// <summary>One call to the Worker: (status code, JSON answer). A Worker answer that is not JSON becomes {error}.</summary>
    public async Task<(int Status, JsonObject Body)> StepAsync(bool status, CancellationToken ct)
    {
        if (!Configured) return (404, new JsonObject { ["error"] = "sync is not set up on this service" });
        if (!await gate.WaitAsync(0, ct)) return (409, new JsonObject { ["error"] = "busy: a sync step is running" });
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url!.TrimEnd('/') + "/sync") { Content = new StringContent(status ? "{\"status\":true}" : "{}", Encoding.UTF8, "application/json") };
            req.Headers.Add("x-sync-key", key!);
            using var resp = await http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            JsonObject? o = null; try { o = JsonNode.Parse(text) as JsonObject; } catch (System.Text.Json.JsonException) { }
            if (!status) Interlocked.Increment(ref steps);
            if (!resp.IsSuccessStatusCode || o == null) { Interlocked.Increment(ref failures); Ring.Record("sync", "SyncWorkerAnswer", $"the Worker answered {(int)resp.StatusCode}{(o == null ? " (not a JSON object)" : "")}"); Log.Info($"serve: sync answered 502: the Worker's answer was {(int)resp.StatusCode}{(o == null ? " (not a JSON object)" : "")}"); return (502, new JsonObject { ["error"] = o?["error"]?.GetValue<string>() ?? $"the sync Worker answered {(int)resp.StatusCode}" }); }
            return (200, o);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref failures); Ring.Record("sync", e.GetType().Name, "the sync Worker could not be reached"); Log.Info("serve: sync answered 502: " + e.GetType().Name); return (502, new JsonObject { ["error"] = "the sync Worker could not be reached" });
        }
        finally { gate.Release(); }
    }

    public void Map(WebApplication app, Func<HttpContext, bool> authorized)
    {
        app.MapPost("/v1/search/sync", async (HttpContext c) =>
        {
            if (!authorized(c)) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            bool status = false;
            try { using var ms = new MemoryStream(); await c.Request.Body.CopyToAsync(ms, c.RequestAborted); if (ms.Length > 0) status = (JsonNode.Parse(ms.ToArray()) as JsonObject)?["status"]?.GetValue<bool>() == true; }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException) { return Results.BadRequest(new { error = "the body is {} or {\"status\": true}" }); }
            var (code, body) = await StepAsync(status, c.RequestAborted);
            return Results.Text(body.ToJsonString(), "application/json", statusCode: code);
        });
    }
}
