using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.158: Azure Resource Manager for the fleet, with the check server's own managed identity (container apps: IDENTITY_ENDPOINT + IDENTITY_HEADER; AZURE_CLIENT_ID picks a user-assigned one).
/// Subscription: the fleet setting, else AZURE_SUBSCRIPTION_ID. No credential is stored or printed; the token is fetched per hour.
/// </summary>
public sealed class FleetArm(HttpClient http, Func<string?> subscription, Func<string> resourceGroup) : IFleetArm
{
    public const string Api = "2024-03-01";
    const string Arm = "https://management.azure.com";
    string? token; DateTimeOffset tokenUntil;

    /// <summary>Is a managed identity endpoint present (a container app with an identity)?</summary>
    public static bool Available => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IDENTITY_ENDPOINT")) && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IDENTITY_HEADER"));

    async Task<string> TokenAsync(CancellationToken ct)
    {
        if (token != null && DateTimeOffset.UtcNow < tokenUntil) return token;
        var ep = Environment.GetEnvironmentVariable("IDENTITY_ENDPOINT") ?? throw new FleetCallException("no managed identity (IDENTITY_ENDPOINT is not set)");
        var cid = Environment.GetEnvironmentVariable("AZURE_CLIENT_ID");
        var url = $"{ep}?resource={Uri.EscapeDataString(Arm + "/")}&api-version=2019-08-01" + (string.IsNullOrEmpty(cid) ? "" : "&client_id=" + Uri.EscapeDataString(cid));
        using var req = new HttpRequestMessage(HttpMethod.Get, url); req.Headers.Add("X-IDENTITY-HEADER", Environment.GetEnvironmentVariable("IDENTITY_HEADER"));
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new FleetCallException($"managed identity token: HTTP {(int)resp.StatusCode}");
        var j = JsonNode.Parse(body)!; token = j["access_token"]!.GetValue<string>();
        tokenUntil = DateTimeOffset.UtcNow.AddMinutes(45);
        return token;
    }

    string AppUrl(string app)
    {
        var sub = subscription() ?? Environment.GetEnvironmentVariable("AZURE_SUBSCRIPTION_ID") ?? throw new FleetCallException("no subscription: set the fleet setting subscription or AZURE_SUBSCRIPTION_ID");
        return $"{Arm}/subscriptions/{sub}/resourceGroups/{resourceGroup()}/providers/Microsoft.App/containerApps/{app}";
    }

    async Task<JsonNode?> SendAsync(HttpMethod m, string url, JsonNode? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(m, url + (url.Contains('?') ? "&" : "?") + "api-version=" + Api);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = text; try { msg = JsonNode.Parse(text)?["error"]?["message"]?.GetValue<string>() ?? text; } catch { }
            throw new FleetCallException($"HTTP {(int)resp.StatusCode}: {(msg.Length > 300 ? msg[..300] : msg)}");
        }
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    public async Task<ArmApp> GetAppAsync(string app, CancellationToken ct)
    {
        var j = await SendAsync(HttpMethod.Get, AppUrl(app), null, ct) ?? throw new FleetCallException("empty answer");
        var revs = await SendAsync(HttpMethod.Get, AppUrl(app) + "/revisions", null, ct);
        return Parse(app, j, revs);
    }

    public static ArmApp Parse(string app, JsonNode j, JsonNode? revs)
    {
        var p = j["properties"];
        var env = p?["environmentId"]?.GetValue<string>()?.Split('/').LastOrDefault() ?? p?["managedEnvironmentId"]?.GetValue<string>()?.Split('/').LastOrDefault();
        var list = new List<ArmRevision>();
        foreach (var r in revs?["value"]?.AsArray() ?? [])
        {
            var rp = r?["properties"]; if (r == null || rp == null) continue;
            list.Add(new ArmRevision(r["name"]!.GetValue<string>(), rp["active"]?.GetValue<bool>() ?? false, rp["replicas"]?.GetValue<int>() ?? 0, rp["runningState"]?.GetValue<string>(), rp["createdTime"]?.GetValue<string>()));
        }
        return new ArmApp(app, env, p?["latestRevisionName"]?.GetValue<string>(), VersionOf(j), list);
    }

    /// <summary>INDEXNODE_VERSION in the app's first container (null: none, the image's own).</summary>
    public static string? VersionOf(JsonNode app) =>
        app["properties"]?["template"]?["containers"]?.AsArray().SelectMany(c => c?["env"]?.AsArray() ?? []).FirstOrDefault(e => e?["name"]?.GetValue<string>() == "INDEXNODE_VERSION")?["value"]?.GetValue<string>();

    public async Task<string> ActivateAsync(string app, string revision, CancellationToken ct) { await SendAsync(HttpMethod.Post, AppUrl(app) + "/revisions/" + revision + "/activate", null, ct); return "activated"; }
    public async Task<string> DeactivateAsync(string app, string revision, CancellationToken ct) { await SendAsync(HttpMethod.Post, AppUrl(app) + "/revisions/" + revision + "/deactivate", null, ct); return "deactivated"; }

    public async Task<string> SetVersionAsync(string app, string version, string breakerJson, CancellationToken ct)
    {
        var j = await SendAsync(HttpMethod.Get, AppUrl(app), null, ct) ?? throw new FleetCallException("empty answer");
        var tpl = WithVersion(j, version, DateTimeOffset.UtcNow, breakerJson);
        // only properties.template is sent: configuration (secrets sas and mediatable, ingress, registries) is left as it is; secret values are never read (GET returns none) nor logged
        await SendAsync(HttpMethod.Patch, AppUrl(app), new JsonObject { ["properties"] = new JsonObject { ["template"] = tpl } }, ct);
        return $"template INDEXNODE_VERSION={version}, revision suffix {tpl["revisionSuffix"]}";
    }

    /// <summary>Sets a plain env value; an entry with a secretRef (INDEXNODE_SAS_URL, INDEXNODE_MEDIA_TABLE_SAS_URL) is never touched.</summary>
    static void Set(JsonArray env, string name, string value)
    {
        var e = env.FirstOrDefault(x => x?["name"]?.GetValue<string>() == name) as JsonObject;
        if (e?["secretRef"] != null) return;
        if (e != null) e["value"] = value; else env.Add(new JsonObject { ["name"] = name, ["value"] = value });
    }

    /// <summary>The app's template with INDEXNODE_VERSION set in every container and a new revision suffix (v0-13-158-hhmmss): a new revision.</summary>
    public static JsonObject WithVersion(JsonNode app, string version, DateTimeOffset now, string? breakerJson = null)
    {
        var tpl = (app["properties"]?["template"]?.DeepClone() as JsonObject) ?? throw new FleetCallException("the app has no template");
        foreach (var c in tpl["containers"]?.AsArray() ?? [])
        {
            if (c is not JsonObject co) continue;
            var env = co["env"] as JsonArray ?? (JsonArray)(co["env"] = new JsonArray());
            Set(env, "INDEXNODE_VERSION", version);
            if (breakerJson != null) Set(env, "INDEXNODE_BREAKER_JSON", breakerJson);
        }
        tpl["revisionSuffix"] = ("v" + version.Replace('.', '-') + "-" + now.ToString("MMddHHmm", System.Globalization.CultureInfo.InvariantCulture)).ToLowerInvariant();
        return tpl;
    }
}
