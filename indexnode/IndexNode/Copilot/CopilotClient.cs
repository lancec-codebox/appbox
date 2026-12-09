using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode.Copilot;

/// <summary>
/// Plot search calls GitHub Copilot's API directly (owner 2026-12-08). An existing GitHub token (environment INDEXNODE_COPILOT_GITHUB_TOKEN, else
/// "githubToken" in &lt;config dir&gt;/copilot.json; never printed) is exchanged at copilot_internal/v2/token for a Copilot token, kept in memory with
/// its expiry, renewed shortly before it expires and once on a 401/403. Still denied: <see cref="CopilotDeniedException"/>, a resumable stop
/// (exit code 76, ControlFile.ExitCopilotDenied; batch commands continue from finished batches; the route answers 503). Endpoints and editor headers as hexad's CopilotAuth.cs.
/// </summary>
public sealed class CopilotDeniedException(string message, int status) : Exception(message)
{
    public int Status { get; } = status;
    public const string Plain = "Copilot access denied or the token could not be renewed; check the GitHub token and run again";
    public const int ExitCode = ControlFile.ExitCopilotDenied;   // 76; 75 is ExitRestartForVersion
}

public sealed class CopilotTokens(HttpClient http, Func<string?> githubToken, Func<DateTimeOffset>? clock = null)
{
    public const string TokenEndpoint = "https://api.github.com/copilot_internal/v2/token";
    public const string DefaultApiBase = "https://api.githubcopilot.com";
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    readonly SemaphoreSlim gate = new(1, 1);
    string? token; DateTimeOffset renewAt; int exchanges;
    public TimeSpan RenewBefore { get; init; } = TimeSpan.FromMinutes(5);
    public string ApiBase { get; private set; } = DefaultApiBase;
    public DateTimeOffset? ExpiresAt { get; private set; }
    /// <summary>Exchanges so far (1 at the first call; each renewal adds one).</summary>
    public int Exchanges => exchanges;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (token != null && now() < renewAt) return token;
        await gate.WaitAsync(ct);
        try
        {
            if (token != null && now() < renewAt) return token;
            var gh = githubToken();
            if (string.IsNullOrWhiteSpace(gh)) throw new CopilotDeniedException($"{CopilotDeniedException.Plain} (no GitHub token: set {CopilotAi.EnvToken} or githubToken in {CopilotAi.ConfigFile})", 0);
            using var req = new HttpRequestMessage(HttpMethod.Get, TokenEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("token", gh.Trim());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            foreach (var kv in CopilotHandler.EditorHeaders) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            HttpResponseMessage res;
            try { res = await http.SendAsync(req, ct); }
            catch (HttpRequestException e) { throw new CopilotDeniedException($"{CopilotDeniedException.Plain} (GitHub not reachable: {e.Message})", 0); }
            using (res)
            {
                int s = (int)res.StatusCode;
                if (!res.IsSuccessStatusCode) throw new CopilotDeniedException($"{CopilotDeniedException.Plain} (the token exchange answered {s})", s);
                JsonNode? j; try { j = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)); } catch (JsonException) { j = null; }
                var t = j?["token"]?.GetValue<string>();
                if (string.IsNullOrEmpty(t)) throw new CopilotDeniedException($"{CopilotDeniedException.Plain} (the token exchange gave no token)", s);
                long at = j?["expires_at"] is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
                var exp = at > 0 ? DateTimeOffset.FromUnixTimeSeconds(at) : now().AddMinutes(25);
                if (j?["endpoints"]?["api"]?.GetValue<string>()?.TrimEnd('/') is { Length: > 0 } api) ApiBase = api;
                token = t; ExpiresAt = exp; renewAt = exp - RenewBefore; Interlocked.Increment(ref exchanges);
                Redact.Register(t);
                Log.Info($"copilot: token renewed (exchange {exchanges}), valid until {exp:yyyy-MM-dd HH:mm}Z, api {ApiBase}");
                return t;
            }
        }
        finally { gate.Release(); }
    }

    public void Invalidate() => token = null;
}

/// <summary>AiClient requests -> Copilot: placeholder host to the exchange's API base, bearer, editor headers, X-Request-Id; one renewal + retry on 401/403.</summary>
public sealed class CopilotHandler(CopilotTokens tokens) : DelegatingHandler
{
    public static string EditorVersion = "1.140.0", ChatVersion = "0.68.0", IntegrationId = "vscode-chat", ApiVersion = "2026-01-09";
    public static IReadOnlyDictionary<string, string> EditorHeaders => new Dictionary<string, string>
    {
        ["User-Agent"] = "GitHubCopilotChat/" + ChatVersion,
        ["Editor-Version"] = "vscode/" + EditorVersion,
        ["Editor-Plugin-Version"] = "copilot-chat/" + ChatVersion,
        ["Openai-Organization"] = "github-copilot",
        ["Openai-Intent"] = "conversation-panel",
        ["Copilot-Integration-Id"] = IntegrationId,
        ["X-GitHub-Api-Version"] = ApiVersion,
        ["X-Interaction-Type"] = "conversation-panel",
    };
    public CopilotTokens Tokens => tokens;
    public int Calls => calls; public int Retried => retried; public string? LastBase { get; private set; }
    int calls, retried;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        byte[]? body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        var mt = request.Content?.Headers.ContentType; var uri = request.RequestUri!;
        var res = await SendOnceAsync(request, uri, body, mt, ct);
        if (res.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) return res;
        res.Dispose(); tokens.Invalidate(); Interlocked.Increment(ref retried);
        Log.Info("copilot: access denied: renewing the token and trying once more");
        using var again = new HttpRequestMessage(request.Method, uri);
        var r2 = await SendOnceAsync(again, uri, body, mt, ct);
        if (r2.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)) return r2;
        int s = (int)r2.StatusCode; r2.Dispose();
        throw new CopilotDeniedException($"{CopilotDeniedException.Plain} (HTTP {s} after one renewal)", s);
    }

    async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage req, Uri uri, byte[]? body, MediaTypeHeaderValue? mt, CancellationToken ct)
    {
        var t = await tokens.GetAsync(ct);
        var b = tokens.ApiBase.TrimEnd('/'); LastBase = b;
        if (uri.Host == new Uri(CopilotAi.PlaceholderBase).Host) req.RequestUri = new Uri(b + uri.PathAndQuery);
        if (body != null) { req.Content = new ByteArrayContent(body); if (mt != null) req.Content.Headers.ContentType = mt; }
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        foreach (var kv in EditorHeaders) { req.Headers.Remove(kv.Key); req.Headers.TryAddWithoutValidation(kv.Key, kv.Value); }
        req.Headers.Remove("X-Request-Id"); req.Headers.TryAddWithoutValidation("X-Request-Id", Guid.NewGuid().ToString());
        Interlocked.Increment(ref calls);
        try { return await base.SendAsync(req, ct); }
        catch (HttpRequestException e) { throw new CopilotDeniedException($"{CopilotDeniedException.Plain} (the Copilot API is not reachable: {e.Message})", 0); }
    }
}

/// <summary>Selected by ai.base-url "copilot"; any other base URL builds the plain AiClient, unchanged.</summary>
public static class CopilotAi
{
    public const string BaseUrlSetting = "copilot";
    public const string PlaceholderBase = "https://copilot.indexnode.invalid";
    public const string EnvToken = "INDEXNODE_COPILOT_GITHUB_TOKEN";
    public static string ConfigFile => Path.Combine(NodeConfig.ConfigDir(), "copilot.json");

    public static bool Selected(AiConfig cfg) => string.Equals(cfg.BaseUrl?.Trim(), BaseUrlSetting, StringComparison.OrdinalIgnoreCase);

    /// <summary>The GitHub token: environment first, then the local config. Never logged.</summary>
    public static string? GitHubToken()
    {
        if (Environment.GetEnvironmentVariable(EnvToken) is { Length: > 0 } e) return e.Trim();
        try { return File.Exists(ConfigFile) ? JsonNode.Parse(File.ReadAllText(ConfigFile))?["githubToken"]?.GetValue<string>() : null; }
        catch (Exception x) when (x is JsonException or IOException or InvalidOperationException) { return null; }
    }

    static CopilotHandler? shared; static readonly object gate = new();
    public static CopilotHandler? Handler => shared;
    public static CopilotTokens? Tokens => shared?.Tokens;

    /// <summary>The Copilot HttpClient. With inner (tests): a fresh handler over it; else one shared per process.</summary>
    public static HttpClient Http(HttpMessageHandler? inner = null, CopilotTokens? tokens = null)
    {
        if (inner != null)
        {
            var t = tokens ?? new CopilotTokens(new HttpClient(inner, false), GitHubToken);
            return new HttpClient(new CopilotHandler(t) { InnerHandler = inner }, true) { Timeout = TimeSpan.FromMinutes(10) };
        }
        lock (gate)
        {
            if (shared == null)
            {
                var transport = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
                shared = new CopilotHandler(new CopilotTokens(new HttpClient(transport, false) { Timeout = TimeSpan.FromSeconds(60) }, GitHubToken)) { InnerHandler = transport };
            }
            return new HttpClient(shared, false) { Timeout = TimeSpan.FromMinutes(10) };
        }
    }

    public static AiClient Client(AiConfig cfg, HttpClient plain, Func<string, string?>? flag = null, HttpMessageHandler? inner = null)
    {
        if (!Selected(cfg)) return new AiClient(plain, cfg);
        var c = new AiConfig { BaseUrl = PlaceholderBase, TextModel = cfg.TextModel, VisionModel = cfg.VisionModel, Api = AiConfig.ApiResponses, Effort = cfg.Effort };
        return new AiClient(Http(inner), c);
    }
}
