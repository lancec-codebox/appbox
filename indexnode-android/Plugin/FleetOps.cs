using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IndexNode.Hosting;

namespace IndexNode.Plugin;

/// <summary>
/// Plugin 0.2.0, the Fleet tab: GitHub sign-in by the device flow (no hand-made tokens), and the two webbox workflows (ref12labs/webbox, fleet-two-step.yml and fleet-downloaders.yml):
/// start one (POST .../dispatches) and read its last runs (GET .../runs). Every call goes through IHost.HttpAsync; the token is only ever put in the Authorization header and is registered with Redact.
/// The inputs, their defaults and their limits mirror the workflows' own (the workflows check them again).
/// </summary>
public static class FleetOps
{
    public const string Repo = "ref12labs/webbox", Ref = "main", TwoStep = "fleet-two-step.yml", Downloaders = "fleet-downloaders.yml", Api = "https://api.github.com";
    public const string DeviceCodeUrl = "https://github.com/login/device/code", TokenUrl = "https://github.com/login/oauth/access_token", Scopes = "repo workflow";
    public const double MaxHours = 5.4;
    static readonly Regex Name = new("^[a-z0-9]{1,20}$"), Tag = new(@"^(latest|[0-9]+\.[0-9]+\.[0-9]+)$"), TestArgs = new("^[a-z0-9 ,=-]*$");

    static string? Str(JsonObject a, string k) => a[k] switch { JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(), JsonValue v when v.TryGetValue<int>(out var n) => n.ToString(), JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture), JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false", _ => null };
    static bool Bool(JsonObject a, string k, bool d) => Str(a, k) is { } s ? s.Equals("true", StringComparison.OrdinalIgnoreCase) : d;
    static int Int(JsonObject a, string k, int d, int min, int max)
    {
        if (Str(a, k) is not { Length: > 0 } s) return d;
        if (!int.TryParse(s, out var n)) throw new ArgumentException($"{k}: a whole number is expected");
        if (n < min || n > max) throw new ArgumentException($"{k}: {min} to {max}");
        return n;
    }

    /// <summary>The dispatch body of fleet-two-step: count 1-8 (default 1), items 1-999 (25), round (lowercase letters and digits, at most 20; required), dry_run (default true), release_tag (latest).</summary>
    public static JsonObject TwoStepInputs(JsonObject a)
    {
        var round = Str(a, "round") ?? ""; if (!Name.IsMatch(round)) throw new ArgumentException("round: lowercase letters and digits, at most 20");
        var tag = Str(a, "release_tag") is { Length: > 0 } t ? t : "latest"; if (!Tag.IsMatch(tag)) throw new ArgumentException("release_tag: latest or x.y.z");
        return new JsonObject { ["count"] = Int(a, "count", 1, 1, 8).ToString(), ["items"] = Int(a, "items", 25, 1, 999).ToString(), ["round"] = round, ["dry_run"] = Bool(a, "dry_run", true) ? "true" : "false", ["release_tag"] = tag };
    }

    /// <summary>The dispatch body of fleet-downloaders (no check_url: the workflow no longer asks for it): run, nodes 1-8 (4), listing on|off (on), list_allowance 0-999999 (0), hours above 0 and at most 5.4 (5.4), version (latest), test_args, regions na|na,eu (na), rotate_test (false).</summary>
    public static JsonObject DownloaderInputs(JsonObject a)
    {
        var run = Str(a, "run") ?? ""; if (!Name.IsMatch(run)) throw new ArgumentException("run: lowercase letters and digits, at most 20");
        var listing = Str(a, "listing") is { Length: > 0 } l ? l : "on"; if (listing is not ("on" or "off")) throw new ArgumentException("listing: on or off");
        double hours = 5.4;
        if (Str(a, "hours") is { Length: > 0 } hs) { if (!double.TryParse(hs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out hours) || hours <= 0) throw new ArgumentException("hours: a number above 0"); hours = Math.Min(hours, MaxHours); }
        var version = Str(a, "version") is { Length: > 0 } v ? v : "latest"; if (!Tag.IsMatch(version)) throw new ArgumentException("version: latest or x.y.z");
        var testArgs = Str(a, "test_args") ?? ""; if (!TestArgs.IsMatch(testArgs)) throw new ArgumentException("test_args: lowercase letters, digits, space, comma, = and - only");
        var regions = Str(a, "regions") is { Length: > 0 } r ? r : "na"; if (regions is not ("na" or "na,eu")) throw new ArgumentException("regions: na or na,eu");
        var o = new JsonObject
        {
            ["run"] = run, ["nodes"] = Int(a, "nodes", 4, 1, 8).ToString(), ["listing"] = listing, ["list_allowance"] = Int(a, "list_allowance", 0, 0, 999999).ToString(),
            ["hours"] = hours.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), ["version"] = version, ["regions"] = regions, ["rotate_test"] = Bool(a, "rotate_test", false) ? "true" : "false",
        };
        if (testArgs.Length > 0) o["test_args"] = testArgs;
        return o;
    }

    public static string FileOf(string workflow) => workflow switch { "two-step" or TwoStep => TwoStep, "downloaders" or Downloaders => Downloaders, _ => throw new ArgumentException("workflow: two-step or downloaders") };

    static async Task<HostResponse> GhAsync(IHost host, string method, string path, string token, JsonNode? body, CancellationToken ct)
    {
        Redact.Register(token);
        var h = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token, ["Accept"] = "application/vnd.github+json", ["X-GitHub-Api-Version"] = "2022-11-28", ["User-Agent"] = "indexnode-android" };
        byte[]? b = null; if (body != null) { b = Encoding.UTF8.GetBytes(body.ToJsonString()); h["Content-Type"] = "application/json"; }
        return await host.HttpAsync(method, Api + path, h, b, 4 << 20, ct);
    }

    static string Said(HostResponse r) { try { return (string?)JsonNode.Parse(r.Text)?["message"] ?? "HTTP " + r.Status; } catch (System.Text.Json.JsonException) { return "HTTP " + r.Status; } }

    /// <summary>fleetStart {workflow, ...inputs}: dispatches the workflow on main. GitHub answers 204; the run shows up in the list a moment later.</summary>
    public static async Task<JsonObject> StartAsync(IHost host, PhoneConfig cfg, JsonObject a, CancellationToken ct)
    {
        var file = FileOf(Str(a, "workflow") ?? "");
        var inputs = file == TwoStep ? TwoStepInputs(a) : DownloaderInputs(a);
        var r = await GhAsync(host, "POST", $"/repos/{Repo}/actions/workflows/{file}/dispatches", cfg.Github(), new JsonObject { ["ref"] = Ref, ["inputs"] = inputs.DeepClone() }, ct);
        if (r.Status == 401) { host.SetSetting("ghToken", null); throw new InvalidOperationException("GitHub refused the sign-in (it was revoked or expired): sign in again."); }
        if (r.Status != 204) throw new InvalidOperationException($"GitHub did not start {file}: {Said(r)}");
        host.Log($"fleet: {file} dispatched ({inputs.ToJsonString()})");
        return new JsonObject { ["started"] = true, ["workflow"] = file, ["inputs"] = inputs };
    }

    /// <summary>fleetRuns {workflow}: the last 10 runs: id, status, conclusion, started, title (the workflow's run-name carries the inputs), event, actor and the link.</summary>
    public static async Task<JsonObject> RunsAsync(IHost host, PhoneConfig cfg, JsonObject a, CancellationToken ct)
    {
        var file = FileOf(Str(a, "workflow") ?? "");
        var r = await GhAsync(host, "GET", $"/repos/{Repo}/actions/workflows/{file}/runs?per_page=10", cfg.Github(), null, ct);
        if (r.Status == 401) { host.SetSetting("ghToken", null); throw new InvalidOperationException("GitHub refused the sign-in (it was revoked or expired): sign in again."); }
        if (r.Status != 200) throw new InvalidOperationException($"GitHub did not list the runs of {file}: {Said(r)}");
        var runs = new JsonArray();
        foreach (var x in (JsonNode.Parse(r.Text)?["workflow_runs"] as JsonArray ?? []).Take(10))
            runs.Add(new JsonObject
            {
                ["id"] = (long?)x!["id"], ["status"] = (string?)x["status"], ["conclusion"] = (string?)x["conclusion"], ["started"] = (string?)x["run_started_at"] ?? (string?)x["created_at"],
                ["title"] = (string?)x["display_title"] ?? (string?)x["name"], ["event"] = (string?)x["event"], ["actor"] = (string?)x["actor"]?["login"], ["url"] = (string?)x["html_url"], ["attempt"] = (int?)x["run_attempt"],
            });
        return new JsonObject { ["workflow"] = file, ["runs"] = runs };
    }

    // ---- GitHub device flow ----

    static async Task<JsonObject> FormAsync(IHost host, string url, string form, CancellationToken ct)
    {
        var r = await host.HttpAsync("POST", url, new Dictionary<string, string> { ["Accept"] = "application/json", ["Content-Type"] = "application/x-www-form-urlencoded", ["User-Agent"] = "indexnode-android" }, Encoding.UTF8.GetBytes(form), 1 << 20, ct);
        if (r.Status is < 200 or >= 300) throw new InvalidOperationException($"GitHub sign-in: HTTP {r.Status}");
        return JsonNode.Parse(r.Text) as JsonObject ?? throw new InvalidOperationException("GitHub sign-in: unexpected answer");
    }

    /// <summary>ghStart: asks GitHub for a device code (scopes repo and workflow). The page shows user_code and verification_uri; the device code stays here (setting ghDevice) until ghPoll gets the token.</summary>
    public static async Task<JsonObject> DeviceStartAsync(IHost host, PhoneConfig cfg, CancellationToken ct)
    {
        var j = await FormAsync(host, DeviceCodeUrl, $"client_id={Uri.EscapeDataString(cfg.GhClientId ?? PhoneConfig.DefaultGhClientId)}&scope={Uri.EscapeDataString(Scopes)}", ct);
        var dev = (string?)j["device_code"] ?? throw new InvalidOperationException("GitHub gave no device code: " + ((string?)j["error_description"] ?? (string?)j["error"]));
        int interval = (int?)j["interval"] ?? 5, expires = (int?)j["expires_in"] ?? 900;
        Redact.Register(dev);
        host.SetSetting("ghDevice", new JsonObject { ["code"] = dev, ["until"] = DateTimeOffset.UtcNow.AddSeconds(expires).ToString("o"), ["interval"] = interval }.ToJsonString());
        return new JsonObject { ["userCode"] = (string?)j["user_code"], ["verificationUri"] = (string?)j["verification_uri"], ["interval"] = interval, ["expiresIn"] = expires };
    }

    /// <summary>ghPoll: one poll of the token endpoint. state: pending (try again after the interval), ok (token stored), expired, denied, none (no sign-in was started).</summary>
    public static async Task<JsonObject> DevicePollAsync(IHost host, PhoneConfig cfg, CancellationToken ct)
    {
        if (host.GetSetting("ghDevice") is not { Length: > 0 } d || JsonNode.Parse(d) is not JsonObject dev) return new JsonObject { ["state"] = "none" };
        if (DateTimeOffset.TryParse((string?)dev["until"], out var until) && until < DateTimeOffset.UtcNow) { host.SetSetting("ghDevice", null); return new JsonObject { ["state"] = "expired" }; }
        var j = await FormAsync(host, TokenUrl, $"client_id={Uri.EscapeDataString(cfg.GhClientId ?? PhoneConfig.DefaultGhClientId)}&device_code={Uri.EscapeDataString((string)dev["code"]!)}&grant_type={Uri.EscapeDataString("urn:ietf:params:oauth:grant-type:device_code")}", ct);
        if ((string?)j["access_token"] is { Length: > 0 } tok)
        {
            Redact.Register(tok); host.SetSetting("ghToken", tok); host.SetSetting("ghDevice", null);
            host.Log("github: signed in (device flow)");
            return new JsonObject { ["state"] = "ok" };
        }
        switch ((string?)j["error"])
        {
            case "authorization_pending": return new JsonObject { ["state"] = "pending", ["interval"] = (int?)dev["interval"] ?? 5 };
            case "slow_down": { int i = ((int?)j["interval"] ?? ((int?)dev["interval"] ?? 5) + 5); dev["interval"] = i; host.SetSetting("ghDevice", dev.ToJsonString()); return new JsonObject { ["state"] = "pending", ["interval"] = i }; }
            case "expired_token": host.SetSetting("ghDevice", null); return new JsonObject { ["state"] = "expired" };
            case "access_denied": host.SetSetting("ghDevice", null); return new JsonObject { ["state"] = "denied" };
            default: throw new InvalidOperationException("GitHub sign-in: " + ((string?)j["error_description"] ?? (string?)j["error"] ?? "unexpected answer"));
        }
    }

    /// <summary>ghWho: who the stored token belongs to (GET /user), or null when not signed in.</summary>
    public static async Task<JsonObject> WhoAsync(IHost host, PhoneConfig cfg, CancellationToken ct)
    {
        if (cfg.GhToken == null) return new JsonObject { ["signedIn"] = false };
        var r = await GhAsync(host, "GET", "/user", cfg.GhToken, null, ct);
        if (r.Status == 401) { host.SetSetting("ghToken", null); return new JsonObject { ["signedIn"] = false, ["expired"] = true }; }
        if (r.Status != 200) throw new InvalidOperationException("GitHub: " + Said(r));
        return new JsonObject { ["signedIn"] = true, ["login"] = (string?)JsonNode.Parse(r.Text)?["login"] };
    }
}
