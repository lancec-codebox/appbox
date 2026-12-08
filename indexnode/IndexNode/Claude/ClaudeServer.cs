using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace IndexNode.Claude;

/// <summary>
/// claude-serve (0.13.165): a local POST /v1/chat/completions over the Claude CLI, and in the same process the MCP server (HTTP, /mcp/&lt;call id&gt;)
/// that hands the request's one tool to the CLI. A valid tool call ends the turn: the arguments are recorded and the CLI's process tree is killed
/// before a second model turn (the trial measured that turn re-sending the whole prompt uncached: 67k prompt -> 139k input).
/// </summary>
public sealed class ClaudeServer
{
    public required string ClaudeExe { get; init; }
    public string CliVersion { get; init; } = "?";
    public int Parallel { get; init; } = 1;
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromMinutes(15);
    public Action<string> Log { get; init; } = Console.WriteLine;

    readonly ConcurrentDictionary<string, ClaudeCall> calls = new();
    SemaphoreSlim gate = new(1);
    long served, failed, inFlight;
    public string BaseUrl { get; private set; } = "";

    static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Starts listening (port 0 picks a free one); the MCP URLs handed to the CLI use the bound address.</summary>
    public async Task<WebApplication> StartAsync(string url, CancellationToken ct)
    {
        gate = new SemaphoreSlim(Math.Max(1, Parallel));
        var b = WebApplication.CreateSlimBuilder(); b.Logging.ClearProviders(); b.WebHost.UseUrls(url);
        b.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 256L * 1024 * 1024);
        var app = b.Build();
        app.MapGet("/v1/health", () => Results.Text(new JsonObject
        {
            ["ok"] = true, ["cli"] = CliVersion, ["served"] = Interlocked.Read(ref served), ["failed"] = Interlocked.Read(ref failed), ["inFlight"] = Interlocked.Read(ref inFlight),
        }.ToJsonString(), "application/json"));
        app.MapPost("/v1/chat/completions", (Func<HttpContext, Task>)ChatAsync);
        app.MapPost("/mcp/{id}", (Func<HttpContext, Task>)McpAsync);
        app.MapGet("/mcp/{id}", (Func<HttpContext, Task>)(ctx => { ctx.Response.StatusCode = 405; return Task.CompletedTask; }));   // no server-sent stream: every answer is in the POST's body
        app.MapDelete("/mcp/{id}", (Func<HttpContext, Task>)(ctx => { ctx.Response.StatusCode = 200; return Task.CompletedTask; }));
        await app.StartAsync(ct);
        BaseUrl = app.Urls.First().TrimEnd('/');
        return app;
    }

    static async Task Write(HttpContext ctx, int status, JsonNode body, IDictionary<string, string>? headers = null)
    {
        ctx.Response.StatusCode = status; ctx.Response.ContentType = "application/json; charset=utf-8";
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) ctx.Response.Headers[k] = v;
        await ctx.Response.WriteAsync(body.ToJsonString(Relaxed), Encoding.UTF8);
    }

    static JsonObject Err(string message, string type) => new() { ["error"] = new JsonObject { ["message"] = message, ["type"] = type } };

    async Task McpAsync(HttpContext ctx)
    {
        var id = ctx.Request.RouteValues["id"]?.ToString() ?? "";
        if (!calls.TryGetValue(id, out var call)) { ctx.Response.StatusCode = 404; return; }
        JsonNode? body;
        try { body = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted); }
        catch (JsonException) { await Write(ctx, 200, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "parse error" } }); return; }
        if (body is JsonArray batch)
        {
            var outs = new JsonArray();
            foreach (var m in batch) if (m is JsonObject mo && call.Mcp(mo) is { } r) outs.Add(r);
            if (outs.Count == 0) ctx.Response.StatusCode = 202; else await Write(ctx, 200, outs);
            return;
        }
        if (body is JsonObject one && call.Mcp(one) is { } res) await Write(ctx, 200, res); else ctx.Response.StatusCode = 202;
    }

    async Task ChatAsync(HttpContext ctx)
    {
        ChatRequest req;
        try
        {
            var node = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            req = ChatRequest.Parse(node as JsonObject ?? throw new BadRequestException("body: must be a JSON object"), ctx.Request.Headers);
        }
        catch (BadRequestException e) { await Write(ctx, 400, Err(e.Message, "invalid_request_error")); return; }
        catch (JsonException) { await Write(ctx, 400, Err("body: not valid JSON", "invalid_request_error")); return; }

        var queuedAt = Stopwatch.StartNew(); await gate.WaitAsync(ctx.RequestAborted); var waited = queuedAt.Elapsed;   // 0.13.171: time behind the --parallel limit (not counted in CallTimeout)
        Interlocked.Increment(ref inFlight);
        var call = new ClaudeCall(req); calls[call.Id] = call;
        var sw = Stopwatch.StartNew(); CallOutcome o;
        try { o = await call.RunAsync(ClaudeExe, $"{BaseUrl}/mcp/{call.Id}", CallTimeout, ctx.RequestAborted); }
        catch (Exception e) when (e is not OperationCanceledException) { o = new CallOutcome(502, "crash", Error: "claude-serve: " + e.GetType().Name); }
        finally { calls.TryRemove(call.Id, out _); Interlocked.Decrement(ref inFlight); gate.Release(); }

        var u = call.Usage;
        Interlocked.Increment(ref o.Status == 200 && o.Kind is "tool" or "prose" ? ref served : ref failed);
        Log($"claude-serve {call.Id}: model={req.Model} effort={req.Effort} tool={req.Tool?.Name ?? "-"} {sw.Elapsed.TotalSeconds:0.0}s waited={waited.TotalSeconds:0.0}s in={u.Prompt} cached={u.CacheRead} out={u.Completion} thinking={u.Thinking}{(u.Partial ? " (partial)" : "")} retries={call.Rejections} outcome={o.Kind}" +
            (req.SessionId != null ? $" session={Safe(req.SessionId)}" : "") + (req.CacheKey != null ? $" cache-key={Safe(req.CacheKey)}" : ""));

        var h = new Dictionary<string, string>();
        if (o.Status != 200)
        {
            if (o.RetryAfter != null) h["Retry-After"] = o.RetryAfter;
            await Write(ctx, o.Status, Err(o.Error ?? o.Kind, o.Status == 429 ? "rate_limit_error" : "cli_error"), h);
            return;
        }
        if (u.Partial) h["x-claude-usage"] = "partial";
        if (o.Invalid != null) h["x-claude-invalid"] = Regex.Replace(o.Invalid.Length > 400 ? o.Invalid[..400] : o.Invalid, @"[^\x20-\x7E]", "?");
        var msg = new JsonObject { ["role"] = "assistant", ["content"] = o.Arguments != null ? null : o.Content ?? "" };
        if (o.Arguments != null)
            msg["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "call_" + call.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = req.Tool!.Name, ["arguments"] = o.Arguments } });
        await Write(ctx, 200, new JsonObject
        {
            ["id"] = "chatcmpl-" + call.Id, ["object"] = "chat.completion", ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["model"] = req.Model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = msg, ["finish_reason"] = o.Arguments != null ? "tool_calls" : "stop" }),
            ["usage"] = u.ToJson(),
        }, h);
    }

    static string Safe(string s) => Regex.Replace(s.Length > 80 ? s[..80] : s, @"[^\x21-\x7E]", "?");
}
