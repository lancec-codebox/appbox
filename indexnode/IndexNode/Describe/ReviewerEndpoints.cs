using System.Text.Json.Nodes;
using IndexNode.Copilot;

namespace IndexNode;

/// <summary>
/// 0.13.177 (owner 2026-12-09 ~10 PM PT): the describe fix-up / repair reviewer is an ORDERED list of endpoints, each called directly (never through a gateway).
/// One pass per call: an entry is skipped (next one tried) on a missing credential, an auth failure, a deployment not found, or a 429 / 5xx after the client's retries.
/// The config holds only where a credential comes from, never a value: "env:NAME" (a key in an environment variable), "entra" (an Entra token at run time,
/// <see cref="FoundryAuth"/>), "copilot:NAME" (a Copilot token exchanged from the GitHub token in that variable), "none" (no auth, claude-serve).
/// </summary>
public sealed class ReviewerEndpoint
{
    public string Name { get; set; } = "";
    /// <summary>Base URL; "copilot" for GitHub Copilot direct.</summary>
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>"responses" or "chat".</summary>
    public string Protocol { get; set; } = AiConfig.ApiResponses;
    public string Credential { get; set; } = "none";

    public override string ToString() => $"{Name}({Model} @ {WindowedRun.Endpoint(BaseUrl)}; {Protocol}; cred {Credential})";
}

public static class ReviewerEndpoints
{
    public const string Wupeter3KeyEnv = "PROVIDER_WUPETER3_KEY";
    /// <summary>Owner 2026-12-09 ~10:20 PM PT: the wupeter3 key extracted from hexad's provider store (file holds only the key; never printed).</summary>
    public const string Wupeter3KeyFile = "Q:/src/specs/wupeter3-key.txt";

    /// <summary>"azure:ENV;file:PATH": the key from ENV, else from PATH (sent as api-key), else null (Entra at run time).</summary>
    public static string? AzureKey(string spec, Func<string, string?> env, Func<string, string?>? readFile = null)
    {
        readFile ??= f => File.Exists(f) ? File.ReadAllText(f) : null;
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string? v = part.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? (Try(() => readFile(part[5..].Trim()))) : env(part);
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
        static string? Try(Func<string?> f) { try { return f(); } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; } }
    }

    /// <summary>Tests: how a key file is read.</summary>
    public static Func<string, string?>? ReadKeyFile { get; set; }

    /// <summary>The owner's default list (owner 2026-12-20 8:20 AM PT: "we should be using Copilot instead of wupeter"): Copilot gpt-6.2-sol direct (GitHub token from INDEXNODE_COPILOT_GITHUB_TOKEN) only. wupeter3 (gpt-6.2-sol-1, Entra token, never a key) is used only when a config or env explicitly lists it.</summary>
    public static List<ReviewerEndpoint> Default() =>
    [
        new() { Name = "copilot", BaseUrl = CopilotAi.BaseUrlSetting, Model = "gpt-6.2-sol", Protocol = AiConfig.ApiResponses, Credential = "copilot:" + CopilotAi.EnvToken },
    ];

    /// <summary>A single endpoint from the legacy flags (--fixup-base-url / --fixup-model / --fixup-key): Foundry hosts use Responses and Entra (or the key), others chat.</summary>
    public static ReviewerEndpoint Single(string baseUrl, string model, bool hasKey) => FoundryAuth.IsFoundry(baseUrl)
        ? new() { Name = "flag", BaseUrl = baseUrl, Model = model, Protocol = AiConfig.ApiResponses, Credential = hasKey ? "key" : "entra" }
        : new() { Name = "flag", BaseUrl = baseUrl, Model = model, Protocol = AiConfig.ApiChat, Credential = hasKey ? "key" : "none" };

    /// <summary>Statuses that move to the next endpoint: auth, not found (deployment), rate limit, server errors. 0 = network or credential.</summary>
    /// <summary>0.13.204: the endpoint's content filter refused the PROMPT (HTTP 400 "The response was filtered" / content management policy / content_filter). Not a cut-off reply: that is AiIncompleteException.</summary>
    public static bool IsFilterRefusal(AiHttpException x) => x.Status == 400 && (x.Message.Contains("was filtered", StringComparison.OrdinalIgnoreCase) || x.Message.Contains("content management policy", StringComparison.OrdinalIgnoreCase) || x.Message.Contains("content_filter", StringComparison.OrdinalIgnoreCase));

    public static bool FallsThrough(int status) => status is 0 or 401 or 403 or 404 or 408 or 429 or >= 500;

    /// <summary>The client for one entry, or (null, why) when its credential is missing. key: the legacy --fixup-key (only for Credential "key").</summary>
    public static (AiClient? Client, string? Missing) Build(ReviewerEndpoint e, HttpClient http, string? effort, string? key, Func<string, string?> env, HttpClient? copilotHttp = null)
    {
        var cred = e.Credential.Trim();
        if (cred.StartsWith("copilot", StringComparison.OrdinalIgnoreCase) || string.Equals(e.BaseUrl, CopilotAi.BaseUrlSetting, StringComparison.OrdinalIgnoreCase))
        {
            var var = cred.Contains(':') ? cred[(cred.IndexOf(':') + 1)..] : CopilotAi.EnvToken;
            if (copilotHttp == null && string.IsNullOrWhiteSpace(env(var)) && (var != CopilotAi.EnvToken || string.IsNullOrWhiteSpace(CopilotAi.GitHubToken())))
                return (null, $"no GitHub token in {var}");
            return (new AiClient(copilotHttp ?? CopilotAi.Http(), new AiConfig { BaseUrl = CopilotAi.PlaceholderBase, Api = AiConfig.ApiResponses, Effort = effort }), null);
        }
        var c = new AiConfig { BaseUrl = e.BaseUrl, Api = e.Protocol, Effort = effort };
        if (cred.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var name = cred[4..].Trim(); var v = env(name);
            if (string.IsNullOrWhiteSpace(v)) return (null, $"no key in {name}");
            Redact.Register(v.Trim()); c.Key = v.Trim();
        }
        else if (cred.StartsWith("azure:", StringComparison.OrdinalIgnoreCase))
        {
            if (AzureKey(cred[6..], env, ReadKeyFile) is { } k) { Redact.Register(k); c.Key = k; c.KeyHeader = "api-key"; }
            else c.KeyProvider = FoundryAuth.TokenAsync;
        }
        else if (cred.Equals("entra", StringComparison.OrdinalIgnoreCase)) c.KeyProvider = FoundryAuth.TokenAsync;
        else if (cred.Equals("key", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(key)) return (null, "no key");
            c.Key = key;
        }
        return (new AiClient(http, c), null);
    }

    /// <summary>The log detail of a reviewer HTTP error: status, the body's first 200 characters (the exception text carries the redacted body; no headers) and, for an Entra endpoint, the credential type DefaultAzureCredential selected.</summary>
    public static string ErrorDetail(AiHttpException x, bool entra)
    {
        var m = x.Message; int i = m.IndexOf(": ", StringComparison.Ordinal); var body = i >= 0 ? m[(i + 2)..] : m;
        return $"HTTP {x.Status}, body: {(body.Length > 200 ? body[..200] : body).ReplaceLineEndings(" ")}" + (entra ? $"; credential: {FoundryAuth.SelectedCredential ?? "unknown (no selection event seen)"}" : "");
    }

    /// <summary>One pass of the list: the first answer wins. Returns the answer, the client that answered (usage), the entry, the attempts (name: why) and the last error.</summary>
    public static async Task<(JsonObject? Answer, AiClient? Client, ReviewerEndpoint? By, List<string> Tried, Exception? Last, List<string> Filtered)> CallAsync(
        IReadOnlyList<ReviewerEndpoint> list, HttpClient http, string? effort, string? key, Func<string, string?> env, string prompt, string tool, CancellationToken ct, HttpClient? copilotHttp = null, IReadOnlyList<byte[]>? images = null)
    {
        JsonNode content = JsonValue.Create(prompt)!;
        if (images is { Count: > 0 })
        {   // the prominent-face reviewer's stills: text, then each picture as a data URL (jpeg)
            var parts = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt });
            foreach (var b in images) parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(b) } });
            content = parts;
        }
        var tried = new List<string>(); Exception? last = null; var filtered = new List<string>();   // filtered: the endpoints whose answer was the content-filter 400 (all of them = the fix-up is refused)
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            var (client, missing) = Build(e, http, effort, key, env, copilotHttp);
            if (client == null) { tried.Add($"{e.Name}: {missing}"); last = new AiHttpException($"{e.Name}: {missing}", 0); continue; }
            try { return (await client.JsonAsync(e.Model, content.DeepClone(), tool, ct, filterFailsOver: i < list.Count - 1), client, e, tried, null, filtered); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (AiHttpException x) when (IsFilterRefusal(x)) { tried.Add($"{e.Name}: HTTP 400 content filter"); filtered.Add($"{e.Name}: {x.Message}"); last = x; }   // 0.13.204: the next endpoint may take the prompt
            catch (AiHttpException x) when (FallsThrough(x.Status)) { tried.Add($"{e.Name}: HTTP {x.Status}"); last = x; Log.Info($"describe reviewer {e.Name}: {ErrorDetail(x, FoundryAuth.IsFoundry(e.BaseUrl))}"); }   // 2026-12-20: status, the body's error code/message (200 characters, no headers) and the credential type DefaultAzureCredential selected
            catch (AiIncompleteException x) when (x.Reason == "content_filter") { tried.Add($"{e.Name}: content_filter after {x.Partial.Length} characters"); last = x; }   // 0.13.202: next endpoint (the last one keeps JsonAsync's own retries on a filter cut, so a cut reaches here only after them)
            catch (FormatException x) when (i == list.Count - 1) { tried.Add($"{e.Name}: {x.Message}"); last = x; }   // 0.13.202: the last endpoint's own tries ran out (e.g. the filter every time): the error names every endpoint tried
            catch (CopilotDeniedException x) { tried.Add($"{e.Name}: copilot denied ({x.Status})"); last = x; }
            catch (Azure.Identity.AuthenticationFailedException x) { tried.Add($"{e.Name}: no Entra token"); last = x; }
            catch (HttpRequestException x) { tried.Add($"{e.Name}: network"); last = x; }
            catch (TaskCanceledException x) when (!ct.IsCancellationRequested) { tried.Add($"{e.Name}: timeout"); last = x; }
            if (tried.Count > 0) Log.Info($"describe reviewer: {tried[^1]}; trying the next endpoint");
        }
        return (null, null, null, tried, last, filtered);
    }
}
