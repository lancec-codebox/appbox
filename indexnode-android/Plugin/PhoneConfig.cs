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

    /// <summary>The store's file the keys are read from: the container root, same JSON shape as the Worker's /config plus "v" and "at".</summary>
    public const string StoreFile = "phone-config.json";

    /// <summary>
    /// refreshKeys: the keys are fetched with what the phone already holds. First the blob phone-config.json at the root of the store container
    /// (host.StoreAsync adds the setup QR's SAS natively); when there is no store or the read fails, GET {tableUrl}/config on the dh-table Worker
    /// with the GitHub token (the Worker checks the owner's login). Fills tableUrl/tableKey/stageUrl/stageKey/searchUrl/searchKey (the fields stay
    /// editable as the manual fallback; a refresh overwrites them). One-line errors. "via" says which source answered: store or github.
    /// </summary>
    public static async Task<JsonObject> RefreshKeysAsync(IHost h, CancellationToken ct)
    {
        string? storeWhy = null;
        if (!string.IsNullOrEmpty(h.StoreUrl))
        {
            try
            {
                var path = new Uri(h.StoreUrl).AbsolutePath.TrimEnd('/') + "/" + StoreFile;
                var r = await h.StoreAsync("GET", path, null, null, 64 << 10, ct);
                if (r.Status == 200 && TryJson(r.Text) is { } j && Fill(h, j) is { } filled) { h.Log("keys: read " + StoreFile + " from the store (" + filled.Count + " values)"); return new JsonObject { ["refreshed"] = filled, ["via"] = "store", ["config"] = Public(h) }; }
                storeWhy = r.Status == 404 ? "the store has no " + StoreFile : "the store's " + StoreFile + " could not be used (HTTP " + r.Status + ")";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { storeWhy = "the store could not be read"; }
        }
        var c = Load(h);
        if (c.GhToken == null)
            throw new InvalidOperationException(storeWhy != null ? "No keys: " + storeWhy + ", and GitHub is not signed in." : "Not signed in: the app has no store, so sign in with GitHub to get the keys.");
        var baseUrl = (c.TableUrl ?? DefaultTableUrl).TrimEnd('/');
        HostResponse g;
        try
        {
            g = await h.HttpAsync("GET", baseUrl + "/config", new Dictionary<string, string> { ["Authorization"] = "Bearer " + c.GhToken, ["Accept"] = "application/json", ["User-Agent"] = "indexnode-android" }, null, 64 << 10, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { throw new InvalidOperationException("The key service is unreachable: check the connection and try again."); }
        if (g.Status == 403) throw new InvalidOperationException("This GitHub account is not the owner: the keys were not given.");
        if (g.Status == 429) throw new InvalidOperationException("Too many tries: wait a minute and refresh the keys again.");
        if (g.Status != 200) throw new InvalidOperationException("The key service is unreachable (HTTP " + g.Status + ").");
        var jj = TryJson(g.Text) ?? throw new InvalidOperationException("The key service answered something unexpected.");
        var changed = Fill(h, jj) ?? new JsonArray();
        h.Log("keys: refreshed from the key service (" + changed.Count + " values)");
        return new JsonObject { ["refreshed"] = changed, ["via"] = "github", ["config"] = Public(h) };
    }

    /// <summary>True when a key is missing (the page and the node run fetch them then).</summary>
    public static bool KeysMissing(IHost h) { var c = Load(h); return c.TableKey == null || c.StageKey == null || c.SearchKey == null; }

    static JsonObject? TryJson(string text) { try { return JsonNode.Parse(text) as JsonObject; } catch (System.Text.Json.JsonException) { return null; } }

    /// <summary>Stores the values of a /config-shaped object that pass the same checks as setConfig; null when it carries none.</summary>
    static JsonArray? Fill(IHost h, JsonObject j)
    {
        string? G(string k) => j[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        var changed = new JsonArray();
        foreach (var (src, dst) in new[] { ("tableUrl", "tableUrl"), ("stageUrl", "stageUrl"), ("searchUrl", "searchUrl"), ("tableKey", "tableKey"), ("stageNodeKey", "stageKey"), ("searchKey", "searchKey") })
        {
            var v = G(src); if (v == null) continue;
            if (dst.EndsWith("Url", StringComparison.Ordinal)) { v = v.TrimEnd('/'); if (!OkUrl(v)) continue; }
            else { if (v.Length < 8 || v.Any(char.IsWhiteSpace)) continue; Redact.Register(v); }
            h.SetSetting(dst, v); changed.Add(dst);
        }
        return changed.Count > 0 ? changed : null;
    }

    public (string Url, string Key) Table() => TableUrl != null && TableKey != null ? (TableUrl, TableKey) : throw new InvalidOperationException("The table key is not set: open Setup and enter the table address and key.");
    public (string Url, string Key) Search() => SearchUrl != null && SearchKey != null ? (SearchUrl, SearchKey) : throw new InvalidOperationException("The search key is not set: open Setup and enter the search key.");
    public (string Url, string Key) Stage() => StageUrl != null && StageKey != null ? (StageUrl, StageKey) : throw new InvalidOperationException("The stage key is not set: open Setup and enter the stage address and node key.");
    public string Github() => GhToken ?? throw new InvalidOperationException("Not signed in to GitHub: open the Fleet tab and sign in.");
}
