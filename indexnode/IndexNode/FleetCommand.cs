using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.158: `indexnode fleet list|run|drain|abort &lt;nodes...&gt;|--all [--kind processing|downloader]`, `indexnode fleet log [--days N]`, `indexnode fleet settings [key=value ...]`:
/// the check server's fleet API (/v1/fleet...), with this node's check.url and token (--url / --token or INDEXNODE_CHECK_TOKEN win).
/// </summary>
public static class FleetCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        var verb = a.Positional.FirstOrDefault() ?? "list";
        if (verb == "test-serve") return await FleetTestServer.RunAsync(a);   // a local folder only: no config, no SAS
        var cfg = NodeConfig.Load(); var ds = cfg.Downloader();
        var url = (a.Get("url") ?? ds.CheckUrl ?? throw new ArgumentException("no check server: --url or config check.url")).TrimEnd('/');
        var token = a.Get("token") ?? ds.CheckToken;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        if (!string.IsNullOrEmpty(token)) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var by = "cli:" + (cfg.NodeName ?? Environment.MachineName);
        switch (verb)
        {
            case "list":
            {
                var j = await GetAsync(http, url + "/v1/fleet");
                if (a.Has("json")) { Console.WriteLine(j.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); return 0; }
                var s = j["settings"]; Console.WriteLine($"fleet: version {s?["version"]}, {s?["downloadersPerRunner"]} downloaders a runner, listing {s?["listing"]} (allowance {s?["listAllowance"]}){(s?["dry"]?.GetValue<bool>() == true ? ", DRY MODE" : "")}");
                Console.WriteLine($"{"node",-22} {"kind",-11} {"state",-9} {"version",-10} {"jobs",4}  {"last seen",-20} note");
                foreach (var n in Filter(j["nodes"]!.AsArray(), a.Get("kind")))
                    Console.WriteLine($"{n["name"],-22} {n["kind"],-11} {n["state"],-9} {n["version"]?.ToString() ?? "-",-10} {n["jobs"],4}  {n["lastSeen"]?.ToString() ?? "-",-20} {(n["controllable"]?.GetValue<bool>() == false ? "(view only) " : "")}{n["note"]}");
                return 0;
            }
            case "run" or "drain" or "abort":
            {
                var nodes = a.Positional.Skip(1).ToList();
                if (verb == "run" && a.Get("count") is { } cnt)
                {   // 0.13.160: fleet run --kind downloader --count N: N new downloaders (workflow runs of downloadersPerRunner nodes each)
                    if (a.Get("kind") is { } kk && kk != "downloader") throw new ArgumentException("--count starts downloaders: --kind downloader");
                    var rr = await PostAsync(http, url + "/v1/fleet/downloaders", new JsonObject { ["count"] = int.Parse(cnt), ["by"] = by });
                    int bad2 = 0;
                    foreach (var x in rr["results"]!.AsArray()) { bool ok = x!["ok"]!.GetValue<bool>(); if (!ok) bad2++; Console.WriteLine($"{x["node"],-22} {(ok ? "ok    " : "FAILED")} {x["message"]}"); }
                    return bad2 == 0 ? 0 : 1;
                }
                if (a.Has("all"))
                {
                    var j = await GetAsync(http, url + "/v1/fleet");
                    nodes = Filter(j["nodes"]!.AsArray(), a.Get("kind")).Where(n => n["controllable"]?.GetValue<bool>() == true).Select(n => n["name"]!.GetValue<string>()).ToList();
                }
                if (nodes.Count == 0) throw new ArgumentException($"fleet {verb} <nodes...>|--all [--kind processing|downloader]" + (verb == "run" ? " | fleet run --kind downloader --count N" : ""));
                var body = new JsonObject { ["nodes"] = new JsonArray(nodes.Select(n => (JsonNode?)n).ToArray()), ["action"] = verb, ["by"] = by };
                var r = await PostAsync(http, url + "/v1/fleet/actions", body);
                int bad = 0;
                foreach (var x in r["results"]!.AsArray()) { bool ok = x!["ok"]!.GetValue<bool>(); if (!ok) bad++; Console.WriteLine($"{x["node"],-22} {(ok ? "ok    " : "FAILED")} {x["message"]}"); }
                return bad == 0 ? 0 : 1;
            }
            case "log":
            {
                var j = await GetAsync(http, url + $"/v1/fleet/log?days={a.Get("days") ?? "2"}&max={a.Get("max") ?? "300"}");
                foreach (var e in j["entries"]!.AsArray())
                    Console.WriteLine($"{e!["at"]} {(e["dry"]?.GetValue<bool>() == true ? "[dry] " : "")}{e["by"],-16} {e["node"]?.ToString() ?? "-",-18} {e["action"],-9} {(e["ok"]?.GetValue<bool>() == false ? "FAILED " : "")}{(e["call"] != null ? e["call"] + " -> " : "")}{e["result"]}");
                return 0;
            }
            case "settings":
            {
                var pairs = a.Positional.Skip(1).ToList();
                if (pairs.Count == 0) { Console.WriteLine((await GetAsync(http, url + "/v1/fleet/settings")).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); return 0; }
                var body = new JsonObject { ["by"] = by };
                foreach (var p in pairs)
                {
                    var eq = p.IndexOf('='); if (eq <= 0) throw new ArgumentException("fleet settings key=value ... (version=latest|x.y.z, downloadersPerRunner=4, listing=on|off, listAllowance=N, dry=true|false, subscription=..., apps=<json>, workflow=<json>)");
                    var k = p[..eq]; var v = p[(eq + 1)..];
                    body[k] = v.StartsWith('[') || v.StartsWith('{') ? JsonNode.Parse(v) : v;
                }
                Console.WriteLine((await PostAsync(http, url + "/v1/fleet/settings", body)).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            default: throw new ArgumentException("fleet list|run|drain|abort <nodes...>|--all [--kind processing|downloader] | run --kind downloader --count N | log [--days N] | settings [key=value ...]");
        }
    }

    /// <summary>2026-12-16: the downloaders the fleet shows in any state but stopped or offline (queue compact refuses while one runs). Throws when the check server cannot be asked.</summary>
    public static async Task<List<string>> RunningDownloadersAsync(Args a)
    {
        var cfg = NodeConfig.Load(); var ds = cfg.Downloader();
        var url = (a.Get("url") ?? ds.CheckUrl ?? throw new ArgumentException("no check server to ask for the fleet (check.url or --url): cannot tell whether a downloader runs")).TrimEnd('/');
        var token = a.Get("token") ?? ds.CheckToken;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        if (!string.IsNullOrEmpty(token)) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var j = await GetAsync(http, url + "/v1/fleet");
        return Filter(j["nodes"]!.AsArray(), "downloader").Where(n => n["state"]?.ToString() is not ("stopped" or "offline")).Select(n => $"{n["name"]} ({n["state"]})").ToList();
    }

    static IEnumerable<JsonNode> Filter(JsonArray nodes, string? kind) => nodes.Where(n => n != null && (kind == null || n["kind"]?.GetValue<string>() == kind)).Select(n => n!);

    static async Task<JsonNode> GetAsync(HttpClient http, string u) => await ReadAsync(await http.GetAsync(u));
    static async Task<JsonNode> PostAsync(HttpClient http, string u, JsonObject body) => await ReadAsync(await http.PostAsync(u, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")));
    static async Task<JsonNode> ReadAsync(HttpResponseMessage r)
    {
        var t = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode) { string msg = t; try { msg = JsonNode.Parse(t)?["error"]?.GetValue<string>() ?? t; } catch { } throw new InvalidOperationException($"check server: HTTP {(int)r.StatusCode}: {msg}"); }
        return JsonNode.Parse(t) ?? new JsonObject();
    }
}
