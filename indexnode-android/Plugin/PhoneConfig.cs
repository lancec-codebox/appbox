using System.Text.Json.Nodes;
using IndexNode.Hosting;

namespace IndexNode.Plugin;

/// <summary>
/// Plugin 0.2.0: what the new flow needs from the app's settings (the host stores them as plain settings; no APK is needed to add a key).
/// Table URL + key (dh-table Worker, D1), search URL + key (dh-search), stage URL + key (dh-stage, R2 staging), the GitHub token (device flow).
/// The page never holds a key: it sends one to <c>setConfig</c> once, and <c>config</c> answers "set" or not. Keys are registered with Redact so the node's own log lines never carry them.
/// </summary>
public sealed record PhoneConfig(string? TableUrl, string? TableKey, string? SearchUrl, string? SearchKey, string? StageUrl, string? StageKey, string? GhToken, string? GhClientId)
{
    public const string DefaultTableUrl = "https://dh-table.ref12cf.workers.dev", DefaultSearchUrl = "https://search-canary.dramahound.com", DefaultStageUrl = "https://dh-stage.ref12cf.workers.dev";
    /// <summary>The GitHub CLI's public OAuth client id (device flow, scopes repo + workflow); a setting "ghClientId" replaces it.</summary>
    public const string DefaultGhClientId = "178c6fc778ccc68e1d6a";
    public static readonly string[] Keys = ["tableUrl", "tableKey", "searchUrl", "searchKey", "stageUrl", "stageKey"];

    public static PhoneConfig Load(IHost h)
    {
        string? S(string k) => h.GetSetting(k) is { Length: > 0 } v ? v.Trim() : null;
        var c = new PhoneConfig(S("tableUrl") ?? DefaultTableUrl, S("tableKey"), S("searchUrl") ?? DefaultSearchUrl, S("searchKey"), S("stageUrl") ?? DefaultStageUrl, S("stageKey"), S("ghToken"), S("ghClientId") ?? DefaultGhClientId);
        foreach (var s in new[] { c.TableKey, c.SearchKey, c.StageKey, c.GhToken }) Redact.Register(s);
        return c;
    }

    public static bool OkUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || (u.Scheme == "http" && u.Host is "127.0.0.1" or "localhost")) && string.IsNullOrEmpty(u.Query);

    /// <summary>The page's view: the URLs as they are, a key only as "set" or null.</summary>
    public static JsonObject Public(IHost h)
    {
        var c = Load(h);
        return new JsonObject
        {
            ["tableUrl"] = c.TableUrl, ["tableKey"] = c.TableKey != null ? "set" : null, ["searchUrl"] = c.SearchUrl, ["searchKey"] = c.SearchKey != null ? "set" : null,
            ["stageUrl"] = c.StageUrl, ["stageKey"] = c.StageKey != null ? "set" : null, ["github"] = c.GhToken != null ? "signed in" : null, ["version"] = NodePlugin.Version,
        };
    }

    /// <summary>setConfig: a key that is absent is left alone; "" clears it. A URL must be https (or loopback). Returns what changed (names only).</summary>
    public static JsonObject Apply(IHost h, JsonObject a)
    {
        var changed = new JsonArray();
        foreach (var k in Keys)
        {
            if (!a.ContainsKey(k)) continue;
            var v = a[k] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Trim() : null;
            if (string.IsNullOrEmpty(v)) { h.SetSetting(k, null); changed.Add(k + " cleared"); continue; }
            if (k.EndsWith("Url", StringComparison.Ordinal) && !OkUrl(v.TrimEnd('/'))) throw new ArgumentException(k + ": an https address without a query is expected");
            if (k.EndsWith("Key", StringComparison.Ordinal) && (v.Length < 8 || v.Any(char.IsWhiteSpace))) throw new ArgumentException(k + ": that does not look like a key");
            h.SetSetting(k, k.EndsWith("Url", StringComparison.Ordinal) ? v.TrimEnd('/') : v); changed.Add(k);
            if (k.EndsWith("Key", StringComparison.Ordinal)) Redact.Register(v);
        }
        return new JsonObject { ["changed"] = changed, ["config"] = Public(h) };
    }

    /// <summary>
    /// refreshKeys: GET {tableUrl}/config with the stored GitHub token; the dh-table Worker checks the login against its OWNER_LOGIN and returns the keys.
    /// Fills tableUrl/tableKey/stageUrl/stageKey/searchUrl/searchKey (the fields stay editable as the manual fallback; a refresh overwrites them with the Worker's values).
    /// One-line errors: not signed in, not the owner (403), the Worker unreachable.
    /// </summary>
    public static async Task<JsonObject> RefreshKeysAsync(IHost h, CancellationToken ct)
    {
        var c = Load(h);
        if (c.GhToken == null) throw new InvalidOperationException("Not signed in: sign in with GitHub first.");
        var baseUrl = (c.TableUrl ?? DefaultTableUrl).TrimEnd('/');
        HostResponse r;
        try
        {
            r = await h.HttpAsync("GET", baseUrl + "/config", new Dictionary<string, string> { ["Authorization"] = "Bearer " + c.GhToken, ["Accept"] = "application/json", ["User-Agent"] = "indexnode-android" }, null, 64 << 10, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { throw new InvalidOperationException("The key service is unreachable: check the connection and try again."); }
        if (r.Status == 403) throw new InvalidOperationException("This GitHub account is not the owner: the keys were not given.");
        if (r.Status == 429) throw new InvalidOperationException("Too many tries: wait a minute and refresh the keys again.");
        if (r.Status != 200) throw new InvalidOperationException("The key service is unreachable (HTTP " + r.Status + ").");
        JsonObject? j;
        try { j = JsonNode.Parse(r.Text) as JsonObject; } catch (System.Text.Json.JsonException) { j = null; }
        if (j == null) throw new InvalidOperationException("The key service answered something unexpected.");
        string? G(string k) => j[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        var changed = new JsonArray();
        foreach (var (src, dst) in new[] { ("tableUrl", "tableUrl"), ("stageUrl", "stageUrl"), ("searchUrl", "searchUrl"), ("tableKey", "tableKey"), ("stageNodeKey", "stageKey"), ("searchKey", "searchKey") })
        {
            var v = G(src); if (v == null) continue;
            if (dst.EndsWith("Url", StringComparison.Ordinal)) { v = v.TrimEnd('/'); if (!OkUrl(v)) continue; }
            else { if (v.Length < 8 || v.Any(char.IsWhiteSpace)) continue; Redact.Register(v); }
            h.SetSetting(dst, v); changed.Add(dst);
        }
        h.Log("keys: refreshed from the key service (" + changed.Count + " values)");
        return new JsonObject { ["refreshed"] = changed, ["config"] = Public(h) };
    }

    public (string Url, string Key) Table() => TableUrl != null && TableKey != null ? (TableUrl, TableKey) : throw new InvalidOperationException("The table key is not set: open Setup and enter the table address and key.");
    public (string Url, string Key) Search() => SearchUrl != null && SearchKey != null ? (SearchUrl, SearchKey) : throw new InvalidOperationException("The search key is not set: open Setup and enter the search key.");
    public (string Url, string Key) Stage() => StageUrl != null && StageKey != null ? (StageUrl, StageKey) : throw new InvalidOperationException("The stage key is not set: open Setup and enter the stage address and node key.");
    public string Github() => GhToken ?? throw new InvalidOperationException("Not signed in to GitHub: open the Fleet tab and sign in.");
}
