using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using IndexNode.Hosting;
using IndexNode.Plugin;

namespace IndexNode.Android.Tests;

/// <summary>An HttpMessageHandler over a function (the dh-table Worker as the Core clients see it).</summary>
sealed class FnHandler(Func<HttpRequestMessage, string, (int Status, string Body)> f) : HttpMessageHandler
{
    public readonly List<(string Method, string Url, string Body, IReadOnlyDictionary<string, string> Headers)> Calls = new();
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct);
        var hs = req.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        lock (Calls) Calls.Add((req.Method.Method, req.RequestUri!.ToString(), body, hs));
        var (s, b) = f(req, body);
        return new HttpResponseMessage((HttpStatusCode)s) { Content = new StringContent(b, Encoding.UTF8, "application/json") };
    }
}

/// <summary>Plugin 0.2.0: the settings plumbing (table, search, stage keys), the page's reads on the Workers, and the phone node on D1 and R2 staging.</summary>
public class NewFlowTests
{
    public NewFlowTests() { PhoneNode.GateDelay = (d, c) => Task.CompletedTask; }
    static HostResponse Json(int status, string body) => new() { Status = status, ContentType = "application/json", Body = Encoding.UTF8.GetBytes(body) };
    static Task<string> Op(FakeHost h, string args, HttpClient? http = null) => NodePlugin.OpAsync(h, (string)JsonNode.Parse(args)!["op"]!, JsonNode.Parse(args)!.AsObject(), default, http);
    static FakeHost Keyed()
    {
        var h = new FakeHost(new FakeTools());
        h.Settings["tableKey"] = "table-key-123456"; h.Settings["searchKey"] = "search-key-123456"; h.Settings["stageKey"] = "stage-key-123456"; h.Settings["ghToken"] = "gho_secrettoken123";
        return h;
    }

    // ---- settings plumbing ----

    [Fact]
    public async Task The_config_op_never_returns_a_key_and_has_the_default_addresses()
    {
        var h = Keyed();
        var r = JsonNode.Parse(await Op(h, """{"op":"config"}"""))!;
        Assert.Equal("set", (string?)r["tableKey"]); Assert.Equal("set", (string?)r["searchKey"]); Assert.Equal("set", (string?)r["stageKey"]); Assert.Equal("signed in", (string?)r["github"]);
        Assert.Equal("https://dh-table.ref12cf.workers.dev", (string?)r["tableUrl"]); Assert.Equal("https://search-canary.dramahound.com", (string?)r["searchUrl"]);
        var text = r.ToJsonString(); foreach (var k in new[] { "table-key-123456", "search-key-123456", "stage-key-123456", "gho_secrettoken123" }) Assert.DoesNotContain(k, text);
        Assert.Equal(NodePlugin.Version, (string?)r["version"]);
    }

    [Fact]
    public async Task setConfig_stores_keys_in_the_hosts_settings_checks_addresses_and_clears_with_an_empty_value()
    {
        var h = new FakeHost(new FakeTools());
        var r = JsonNode.Parse(await Op(h, """{"op":"setConfig","tableKey":"  abcdefgh12345  ","tableUrl":"https://example.workers.dev/","searchKey":"search-key-9999"}"""))!;
        Assert.Equal("abcdefgh12345", h.Settings["tableKey"]); Assert.Equal("https://example.workers.dev", h.Settings["tableUrl"]); Assert.Equal("search-key-9999", h.Settings["searchKey"]);
        Assert.Equal(3, ((JsonArray)r["changed"]!).Count); Assert.DoesNotContain("abcdefgh12345", r.ToJsonString());
        await Assert.ThrowsAsync<ArgumentException>(() => Op(h, """{"op":"setConfig","tableUrl":"http://remote.example"}"""));   // https only
        await Assert.ThrowsAsync<ArgumentException>(() => Op(h, """{"op":"setConfig","tableKey":"short"}"""));
        await Op(h, """{"op":"setConfig","tableKey":""}"""); Assert.Null(h.Settings["tableKey"]);
        Assert.Equal("search-key-9999", h.Settings["searchKey"]);   // an absent key is left alone
    }

    [Fact]
    public async Task Reads_without_a_key_say_which_key_to_set()
    {
        var h = new FakeHost(new FakeTools());
        Assert.Contains("table key", (await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"status"}"""))).Message);
        Assert.Contains("search key", (await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"actor","actor":"P000001"}"""))).Message);
        Assert.Contains("GitHub", (await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"fleetRuns","workflow":"two-step"}"""))).Message);
        Assert.Empty(h.HttpCalls);
    }

    // ---- Status / Sources / Search on the Workers ----

    const string StatusJson = """{"now":"2026-12-21T09:00:00.0000000Z","sources":[{"source":"ch-A","waiting":3,"reserved":1,"done":10,"duplicate":2,"unavailable":0,"failed":1,"total":17,"prio":5,"halted":false}],"nodes":[{"source":"ch-A","node":"gh-1-1","reserved":1,"earliestUntil":"2026-12-21T12:00:00.0000000Z"}],"totals":{"waiting":3,"reserved":1,"done":10,"duplicate":2,"unavailable":0,"failed":1,"total":17}}""";

    [Fact]
    public async Task Status_reads_the_dh_table_Worker_with_the_table_key_only()
    {
        var h = Keyed(); var fn = new FnHandler((q, b) => (200, StatusJson)); var http = new HttpClient(fn);
        var r = JsonNode.Parse(await Op(h, """{"op":"status"}""", http))!;
        var c = Assert.Single(fn.Calls);
        Assert.Equal(("GET", "https://dh-table.ref12cf.workers.dev/status"), (c.Method, c.Url)); Assert.Equal("table-key-123456", c.Headers["x-table-key"]);
        Assert.Equal(3, (int)r["totals"]!["waiting"]!); Assert.Equal("gh-1-1", (string?)r["nodes"]![0]!["node"]); Assert.Equal(1, (int)r["nodes"]![0]!["reserved"]!);
        Assert.Empty(h.HttpCalls);   // nothing went through the host's HTTP (no check server, no Azure)
    }

    [Fact]
    public async Task Stats_and_recent_read_the_event_routes_with_the_table_key_and_forward_only_the_known_query()
    {
        var h = Keyed(); var fn = new FnHandler((q, b) => (200, q.RequestUri!.AbsolutePath == "/events/summary" ? """{"hours":24,"bucket":"h","buckets":["2026-12-21T09:00:00Z"],"series":{"download:completed":[3]},"totals":{"download:completed":3},"events":3,"now":{"waiting":1}}""" : """{"items":[{"at":"2026-12-21T09:00:00.0000000Z","upload":"abc","step":"describe","state":"completed","title":"T","source":"ch-A"}],"n":1}"""));
        var http = new HttpClient(fn);
        var s = JsonNode.Parse(await Op(h, """{"op":"stats","hours":72,"bucket":"d","evil":"x"}""", http))!;
        var r = JsonNode.Parse(await Op(h, """{"op":"recent","limit":20,"step":"describe","since":"2026-12-21T00:00:00Z","group":"source"}""", http))!;
        Assert.Equal(("GET", "https://dh-table.ref12cf.workers.dev/events/summary?hours=72&bucket=d"), (fn.Calls[0].Method, fn.Calls[0].Url));
        Assert.Equal("https://dh-table.ref12cf.workers.dev/events/recent?limit=20&step=describe&since=2026-12-21T00%3A00%3A00Z&group=source", fn.Calls[1].Url);
        Assert.All(fn.Calls, c => Assert.Equal("table-key-123456", c.Headers["x-table-key"]));
        Assert.Equal(3, (int)s["totals"]!["download:completed"]!); Assert.Equal("abc", (string?)r["items"]![0]!["upload"]); Assert.Equal(NodePlugin.Version, (string?)s["version"]);
        Assert.Empty(h.HttpCalls);
    }

    [Fact]
    public async Task Sources_joins_the_source_rows_with_the_queue_counts_and_sorts_halted_last()
    {
        var h = Keyed();
        var fn = new FnHandler((q, b) => q.RequestUri!.AbsolutePath == "/status" ? (200, StatusJson)
            : (200, """{"value":[{"PartitionKey":"source","RowKey":"ch-B","name":"B","kind":"channel","priority":9,"halted":true},{"PartitionKey":"source","RowKey":"ch-A","name":"A","kind":"channel","priority":5,"trusted":true,"listed":17,"listedAt":"2026-12-20T10:00:00Z","url":"https://www.youtube.com/channel/UCA"}]}"""));
        var r = JsonNode.Parse(await Op(h, """{"op":"sources"}""", new HttpClient(fn)))!;
        var l = (JsonArray)r["sources"]!;
        Assert.Equal(["ch-A", "ch-B"], l.Select(x => (string)x!["id"]!).ToArray());   // halted last whatever its priority
        Assert.Equal((3, 10, 17, true, 17), ((int)l[0]!["waiting"]!, (int)l[0]!["done"]!, (int)l[0]!["total"]!, (bool)l[0]!["trusted"]!, (int)l[0]!["members"]!));
        Assert.True(fn.Calls.All(c => c.Url.StartsWith("https://dh-table.ref12cf.workers.dev/") && c.Headers["x-table-key"] == "table-key-123456"));
        Assert.Contains(fn.Calls, c => c.Url.Contains("/media()") || c.Url.Contains("/media?") || c.Url.Contains("filter"));
    }

    [Fact]
    public async Task sourceSet_merges_only_the_named_fields_on_the_source_row()
    {
        var h = Keyed(); var fn = new FnHandler((q, b) => q.Method == HttpMethod.Get ? (200, """{"PartitionKey":"source","RowKey":"ch-A","kind":"channel"}""") : (204, ""));
        var r = JsonNode.Parse(await Op(h, """{"op":"sourceSet","id":"ch-A","trusted":true,"priority":50,"halted":false,"by":"phone"}""", new HttpClient(fn)))!;
        var m = fn.Calls.Single(c => c.Method is "PATCH" or "MERGE");
        Assert.Contains("RowKey='ch-A'", m.Url);
        var body = JsonNode.Parse(m.Body)!;
        Assert.Equal((true, 50, false, ""), ((bool)body["trusted"]!, (int)body["priority"]!, (bool)body["halted"]!, (string)body["haltReason"]!));
        Assert.Equal(4, ((JsonObject)body).Count);   // nothing else is written
        Assert.Contains("priority 50", r["changes"]!.ToJsonString());
        await Assert.ThrowsAsync<ArgumentException>(() => Op(h, """{"op":"sourceSet","id":"ch-A","priority":1000}""", new HttpClient(fn)));
        await Assert.ThrowsAsync<ArgumentException>(() => Op(h, """{"op":"sourceSet","id":"ch-A"}""", new HttpClient(fn)));
        await Assert.ThrowsAsync<ArgumentException>(() => Op(h, """{"op":"sourceSet","id":"../x","trusted":true}""", new HttpClient(fn)));
    }

    [Fact]
    public async Task Search_ops_go_to_dh_search_with_the_search_key_and_the_picture_as_the_body()
    {
        var h = Keyed(); var fn = new FnHandler((q, b) => (200, """{"faces":[{"actors":[{"actor":"P000001","cosine":0.8}]}]}"""));
        var img = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        var r = JsonNode.Parse(await Op(h, $$"""{"op":"actorSearch","image":"{{img}}","top":3}""", new HttpClient(fn)))!;
        var c = Assert.Single(fn.Calls);
        Assert.Equal(("POST", "https://search-canary.dramahound.com/actors?top=3"), (c.Method, c.Url)); Assert.Equal("search-key-123456", c.Headers["x-search-key"]);
        Assert.Equal("P000001", (string?)r["faces"]![0]!["actors"]![0]!["actor"]);
        fn.Calls.Clear(); await Op(h, """{"op":"actor","actor":"P000001"}""", new HttpClient(fn));
        Assert.Equal("https://search-canary.dramahound.com/actor/P000001", fn.Calls[0].Url);
        await Assert.ThrowsAsync<ArgumentException>(() => Op(h, """{"op":"actorSearch","image":"!!!"}""", new HttpClient(fn)));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"actor","actor":"P1"}""", new HttpClient(new FnHandler((q, b) => (404, "not found")))));
        Assert.Contains("search key", e.Message);
    }

    // ---- Fleet ----

    [Fact]
    public void Two_step_inputs_have_the_workflows_defaults_and_limits()
    {
        var o = FleetOps.TwoStepInputs(new JsonObject { ["round"] = "r1" });
        Assert.Equal(("1", "25", "r1", "true", "latest"), ((string)o["count"]!, (string)o["items"]!, (string)o["round"]!, (string)o["dry_run"]!, (string)o["release_tag"]!));
        Assert.Equal("false", (string)FleetOps.TwoStepInputs(new JsonObject { ["round"] = "r1", ["dry_run"] = false, ["count"] = 8 })["dry_run"]!);
        Assert.Throws<ArgumentException>(() => FleetOps.TwoStepInputs(new JsonObject { ["round"] = "r1", ["count"] = 9 }));   // capped at 8
        Assert.Throws<ArgumentException>(() => FleetOps.TwoStepInputs(new JsonObject { ["round"] = "R 1" }));
        Assert.Throws<ArgumentException>(() => FleetOps.TwoStepInputs(new JsonObject { ["round"] = "r1", ["release_tag"] = "main" }));
    }

    [Fact]
    public void Downloader_inputs_cap_the_hours_drop_check_url_and_keep_the_defaults()
    {
        var o = FleetOps.DownloaderInputs(new JsonObject { ["run"] = "a1" });
        Assert.Equal(("4", "on", "0", "5.4", "latest", "na", "false"), ((string)o["nodes"]!, (string)o["listing"]!, (string)o["list_allowance"]!, (string)o["hours"]!, (string)o["version"]!, (string)o["regions"]!, (string)o["rotate_test"]!));
        Assert.False(o.ContainsKey("check_url")); Assert.False(o.ContainsKey("test_args"));
        Assert.Equal("5.4", (string)FleetOps.DownloaderInputs(new JsonObject { ["run"] = "a1", ["hours"] = 9 })["hours"]!);   // capped, not refused
        Assert.Equal("2.5", (string)FleetOps.DownloaderInputs(new JsonObject { ["run"] = "a1", ["hours"] = "2.5" })["hours"]!);
        var t = FleetOps.DownloaderInputs(new JsonObject { ["run"] = "a1", ["rotate_test"] = true, ["nodes"] = 1, ["test_args"] = "--stages sample --max-jobs 3", ["regions"] = "na,eu" });
        Assert.Equal(("true", "1", "--stages sample --max-jobs 3", "na,eu"), ((string)t["rotate_test"]!, (string)t["nodes"]!, (string)t["test_args"]!, (string)t["regions"]!));
        Assert.Throws<ArgumentException>(() => FleetOps.DownloaderInputs(new JsonObject { ["run"] = "a1", ["nodes"] = 0 }));
        Assert.Throws<ArgumentException>(() => FleetOps.DownloaderInputs(new JsonObject { ["run"] = "a1", ["listing"] = "maybe" }));
        Assert.Throws<ArgumentException>(() => FleetOps.DownloaderInputs(new JsonObject { ["run"] = "a1", ["test_args"] = "; rm -rf /" }));
        Assert.Throws<ArgumentException>(() => FleetOps.DownloaderInputs(new JsonObject { ["run"] = "" }));
    }

    [Fact]
    public async Task fleetStart_posts_the_dispatch_to_the_right_workflow_with_the_bearer_token()
    {
        var h = Keyed(); h.Http = (m, u) => new HostResponse { Status = 204 };
        var r = JsonNode.Parse(await Op(h, """{"op":"fleetStart","workflow":"two-step","round":"r7","count":1,"dry_run":true}"""))!;
        var c = Assert.Single(h.HttpCalls);
        Assert.Equal(("POST", "https://api.github.com/repos/ref12labs/webbox/actions/workflows/fleet-two-step.yml/dispatches"), (c.Method, c.Url));
        Assert.Equal("Bearer gho_secrettoken123", c.Headers!["Authorization"]);
        var body = JsonNode.Parse(c.Body)!;
        Assert.Equal("main", (string?)body["ref"]);
        Assert.Equal(("1", "25", "r7", "true", "latest"), ((string)body["inputs"]!["count"]!, (string)body["inputs"]!["items"]!, (string)body["inputs"]!["round"]!, (string)body["inputs"]!["dry_run"]!, (string)body["inputs"]!["release_tag"]!));
        Assert.True((bool)r["started"]!); Assert.DoesNotContain("gho_secrettoken123", r.ToJsonString());
        h.HttpCalls.Clear();
        await Op(h, """{"op":"fleetStart","workflow":"downloaders","run":"x1","nodes":1,"rotate_test":true}""");
        Assert.EndsWith("/workflows/fleet-downloaders.yml/dispatches", h.HttpCalls[0].Url);
        var di = JsonNode.Parse(h.HttpCalls[0].Body)!["inputs"]!;
        Assert.Equal(("x1", "1", "true", "5.4"), ((string)di["run"]!, (string)di["nodes"]!, (string)di["rotate_test"]!, (string)di["hours"]!));
        Assert.Null(di["check_url"]);
    }

    [Fact]
    public async Task fleetStart_with_a_bad_input_calls_nothing_and_a_refusal_is_reported()
    {
        var h = Keyed(); h.Http = (m, u) => Json(422, """{"message":"Workflow does not have 'workflow_dispatch' trigger"}""");
        await Assert.ThrowsAsync<ArgumentException>(() => Op(h, """{"op":"fleetStart","workflow":"two-step","round":"r7","count":12}"""));
        Assert.Empty(h.HttpCalls);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"fleetStart","workflow":"two-step","round":"r7"}"""));
        Assert.Contains("workflow_dispatch", e.Message);
        h.Http = (m, u) => Json(401, """{"message":"Bad credentials"}""");
        var e2 = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"fleetStart","workflow":"two-step","round":"r7"}"""));
        Assert.Contains("sign in again", e2.Message); Assert.Null(h.Settings["ghToken"]);   // a refused token is dropped
    }

    [Fact]
    public async Task fleetRuns_lists_the_last_ten_runs_with_status_conclusion_inputs_and_link()
    {
        var h = Keyed();
        var runs = string.Join(",", Enumerable.Range(1, 12).Select(i => $$"""{"id":{{i}},"status":"completed","conclusion":"success","run_started_at":"2026-12-21T0{{i % 10}}:00:00Z","display_title":"two-step round r{{i}} (1 node(s), latest, dry run)","event":"workflow_dispatch","actor":{"login":"ljcollins25"},"html_url":"https://github.com/ref12labs/webbox/actions/runs/{{i}}","run_attempt":1}"""));
        h.Http = (m, u) => Json(200, $$"""{"total_count":12,"workflow_runs":[{{runs}}]}""");
        var r = JsonNode.Parse(await Op(h, """{"op":"fleetRuns","workflow":"two-step"}"""))!;
        Assert.Equal("GET", h.HttpCalls[0].Method); Assert.Equal("https://api.github.com/repos/ref12labs/webbox/actions/workflows/fleet-two-step.yml/runs?per_page=10", h.HttpCalls[0].Url);
        var l = (JsonArray)r["runs"]!; Assert.Equal(10, l.Count);
        Assert.Equal(("completed", "success", "https://github.com/ref12labs/webbox/actions/runs/1"), ((string)l[0]!["status"]!, (string)l[0]!["conclusion"]!, (string)l[0]!["url"]!));
        Assert.Contains("dry run", (string)l[0]!["title"]!);
    }

    [Fact]
    public async Task GitHub_device_flow_asks_for_repo_and_workflow_polls_and_stores_the_token_without_showing_it()
    {
        var h = new FakeHost(new FakeTools()); int polls = 0;
        h.HttpBody = (m, u, b) =>
        {
            if (u == "https://github.com/login/device/code") return Json(200, """{"device_code":"dev-code-abcdef","user_code":"ABCD-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
            polls++; return polls == 1 ? Json(200, """{"error":"authorization_pending"}""") : Json(200, """{"access_token":"gho_newtoken987654","token_type":"bearer","scope":"repo,workflow"}""");
        };
        var s = JsonNode.Parse(await Op(h, """{"op":"ghStart"}"""))!;
        Assert.Equal(("ABCD-1234", "https://github.com/login/device"), ((string)s["userCode"]!, (string)s["verificationUri"]!));
        var start = h.HttpCalls[0]; Assert.Contains("scope=repo%20workflow", start.Body); Assert.Contains("client_id=", start.Body);
        Assert.DoesNotContain("dev-code-abcdef", s.ToJsonString());
        Assert.Equal("pending", (string?)JsonNode.Parse(await Op(h, """{"op":"ghPoll"}"""))!["state"]);
        var ok = JsonNode.Parse(await Op(h, """{"op":"ghPoll"}"""))!;
        Assert.Equal("ok", (string?)ok["state"]); Assert.DoesNotContain("gho_newtoken987654", ok.ToJsonString());
        Assert.Equal("gho_newtoken987654", h.Settings["ghToken"]); Assert.Null(h.Settings["ghDevice"]);
        Assert.Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code", h.HttpCalls[1].Body);
        Assert.Equal("none", (string?)JsonNode.Parse(await Op(h, """{"op":"ghPoll"}"""))!["state"]);   // nothing pending any more
    }

    // ---- 0.2.1: the keys come from the dh-table Worker's GET /config with the GitHub token ----

    const string CfgJson = """{"tableUrl":"https://dh-table.ref12cf.workers.dev","tableKey":"worker-table-key-1","stageUrl":"https://dh-stage.ref12cf.workers.dev","stageNodeKey":"worker-stage-key-2","searchUrl":"https://search-canary.dramahound.com","searchKey":"worker-search-key-3"}""";

    [Fact]
    public async Task refreshKeys_sends_the_github_token_to_config_and_fills_the_settings_without_echoing_them()
    {
        var h = new FakeHost(new FakeTools()); h.Settings["ghToken"] = "gho_secrettoken123";
        h.Http = (m, u) => u == "https://dh-table.ref12cf.workers.dev/config" ? Json(200, CfgJson) : Json(404, "{}");
        var r = JsonNode.Parse(await Op(h, """{"op":"refreshKeys"}"""))!;
        Assert.Equal(("GET", "https://dh-table.ref12cf.workers.dev/config"), (h.HttpCalls[0].Method, h.HttpCalls[0].Url));
        Assert.Equal("Bearer gho_secrettoken123", h.HttpCalls[0].Headers!["Authorization"]);
        Assert.Equal("worker-table-key-1", h.Settings["tableKey"]); Assert.Equal("worker-stage-key-2", h.Settings["stageKey"]); Assert.Equal("worker-search-key-3", h.Settings["searchKey"]);
        Assert.Equal(6, ((JsonArray)r["refreshed"]!).Count);
        Assert.Equal("set", (string?)r["config"]!["tableKey"]);
        var text = r.ToJsonString(); foreach (var k in new[] { "worker-table-key-1", "worker-stage-key-2", "worker-search-key-3", "gho_secrettoken123" }) Assert.DoesNotContain(k, text);
    }

    [Fact]
    public async Task refreshKeys_overwrites_a_typed_value_ignores_bad_values_and_uses_a_custom_table_address()
    {
        var h = new FakeHost(new FakeTools()); h.Settings["ghToken"] = "gho_secrettoken123"; h.Settings["tableUrl"] = "https://my-table.example.workers.dev"; h.Settings["tableKey"] = "typed-old-key-0";
        h.Http = (m, u) => u == "https://my-table.example.workers.dev/config" ? Json(200, """{"tableKey":"fresh-table-key-9","stageNodeKey":"short","searchUrl":"http://not-https.example","searchKey":""}""") : Json(404, "{}");
        var r = JsonNode.Parse(await Op(h, """{"op":"refreshKeys"}"""))!;
        Assert.Equal("fresh-table-key-9", h.Settings["tableKey"]);
        Assert.False(h.Settings.ContainsKey("stageKey")); Assert.False(h.Settings.ContainsKey("searchUrl")); Assert.False(h.Settings.ContainsKey("searchKey"));
        Assert.Single((JsonArray)r["refreshed"]!);
    }

    [Fact]
    public async Task refreshKeys_errors_are_one_plain_line_each_and_never_touch_the_settings()
    {
        var h = new FakeHost(new FakeTools());
        var e1 = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"refreshKeys"}""")); Assert.Contains("GitHub is not signed in", e1.Message); Assert.Contains("no phone-config.json", e1.Message); Assert.Empty(h.HttpCalls);
        h.Settings["ghToken"] = "gho_secrettoken123"; h.Settings["tableKey"] = "keep-this-key-1";
        h.Http = (m, u) => Json(403, ""); var e2 = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"refreshKeys"}""")); Assert.Contains("not the owner", e2.Message);
        h.Http = (m, u) => Json(429, ""); var e3 = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"refreshKeys"}""")); Assert.Contains("wait a minute", e3.Message);
        h.Http = (m, u) => Json(502, ""); var e4 = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"refreshKeys"}""")); Assert.Contains("unreachable", e4.Message);
        h.Http = (m, u) => Json(200, "<html>"); var e5 = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"refreshKeys"}""")); Assert.Contains("unexpected", e5.Message);
        foreach (var e in new[] { e1, e2, e3, e4, e5 }) { Assert.DoesNotContain("\n", e.Message); Assert.DoesNotContain("gho_secrettoken123", e.Message); }
        Assert.Equal("keep-this-key-1", h.Settings["tableKey"]); Assert.False(h.Settings.ContainsKey("stageKey"));
    }

    static string BlobJson => CfgJson.Replace("{\"tableUrl", "{\"v\":1,\"at\":\"2026-12-21T18:00:00Z\",\"tableUrl");

    [Fact]
    public async Task refreshKeys_reads_phone_config_json_from_the_store_first_and_never_calls_github_or_the_Worker()
    {
        var h = new FakeHost(new FakeTools()); string? seen = null;
        h.Store = (m, pq) => { seen = m + " " + pq; return Json(200, BlobJson); };
        var r = JsonNode.Parse(await Op(h, """{"op":"refreshKeys"}"""))!;
        Assert.Equal("GET /index/phone-config.json", seen);   // the container root of StoreUrl (https://acct.blob.core.windows.net/index)
        Assert.Equal("store", (string?)r["via"]); Assert.Equal(6, ((JsonArray)r["refreshed"]!).Count);
        Assert.Equal("worker-table-key-1", h.Settings["tableKey"]); Assert.Equal("worker-stage-key-2", h.Settings["stageKey"]); Assert.Equal("worker-search-key-3", h.Settings["searchKey"]);
        Assert.Empty(h.HttpCalls);   // no GitHub token needed, nothing else called
        foreach (var k in new[] { "worker-table-key-1", "worker-stage-key-2", "worker-search-key-3" }) Assert.DoesNotContain(k, r.ToJsonString());
    }

    [Fact]
    public async Task refreshKeys_falls_back_to_the_github_config_when_the_blob_is_missing_unreadable_or_the_app_has_no_store()
    {
        foreach (var mode in new[] { "404", "garbage", "throws", "nostore" })
        {
            var h = new FakeHost(new FakeTools()); h.Settings["ghToken"] = "gho_secrettoken123";
            if (mode == "nostore") h.StoreUrl = "";
            h.Store = (m, pq) => mode == "404" ? Json(404, "") : mode == "garbage" ? Json(200, "<html>") : throw new HttpRequestException("net");
            h.Http = (m, u) => u.EndsWith("/config") ? Json(200, CfgJson) : Json(404, "{}");
            var r = JsonNode.Parse(await Op(h, """{"op":"refreshKeys"}"""))!;
            Assert.Equal("github", (string?)r["via"]); Assert.Equal("worker-table-key-1", h.Settings["tableKey"]); Assert.Single(h.HttpCalls);
        }
    }

    [Fact]
    public async Task A_node_run_with_no_keys_reads_the_store_blob_before_it_starts()
    {
        var h = new FakeHost(new FakeTools()); int store = 0;
        h.Store = (m, pq) => { store++; return Json(200, BlobJson); };
        h.Http = (m, u) => Json(404, "{}");
        try { await PhoneNode.RunAsync(h, new JsonObject { ["noRefresh"] = true }, default); } catch (Exception) { }   // what the run does after that is covered by the node tests
        Assert.True(store >= 1); Assert.Equal("worker-table-key-1", h.Settings["tableKey"]);
    }

    [Fact]
    public async Task The_poll_that_stores_the_github_token_fetches_the_keys_at_once_and_a_refused_fetch_does_not_break_the_sign_in()
    {
        foreach (var owner in new[] { true, false })
        {
            var h = new FakeHost(new FakeTools());
            h.HttpBody = (m, u, b) =>
                u == "https://github.com/login/device/code" ? Json(200, """{"device_code":"dev-code-abcdef","user_code":"ABCD-1234","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""")
                : u.EndsWith("/config") ? (owner ? Json(200, CfgJson) : Json(403, ""))
                : Json(200, """{"access_token":"gho_newtoken987654","token_type":"bearer"}""");
            await Op(h, """{"op":"ghStart"}""");
            var ok = JsonNode.Parse(await Op(h, """{"op":"ghPoll"}"""))!;
            Assert.Equal("ok", (string?)ok["state"]); Assert.Equal("gho_newtoken987654", h.Settings["ghToken"]);
            Assert.Equal(owner, (bool)ok["keys"]!["ok"]!);
            if (owner) { Assert.Equal("worker-table-key-1", h.Settings["tableKey"]); Assert.DoesNotContain("worker-table-key-1", ok.ToJsonString()); }
            else { Assert.Contains("not the owner", (string)ok["keys"]!["message"]!); Assert.False(h.Settings.ContainsKey("tableKey")); }
        }
    }

    [Fact]
    public async Task Signing_out_forgets_the_token()
    {
        var h = Keyed(); await Op(h, """{"op":"ghOut"}"""); Assert.Null(h.Settings["ghToken"]); Assert.Empty(h.HttpCalls);
    }

    [Fact]
    public async Task Device_flow_reports_denied_and_expired()
    {
        var h = new FakeHost(new FakeTools()); string answer = "";
        h.HttpBody = (m, u, b) => u.EndsWith("/device/code") ? Json(200, """{"device_code":"dev-code-abcdef","user_code":"X","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""") : Json(200, answer);
        await Op(h, """{"op":"ghStart"}"""); answer = """{"error":"access_denied"}""";
        Assert.Equal("denied", (string?)JsonNode.Parse(await Op(h, """{"op":"ghPoll"}"""))!["state"]);
        await Op(h, """{"op":"ghStart"}"""); answer = """{"error":"expired_token"}""";
        Assert.Equal("expired", (string?)JsonNode.Parse(await Op(h, """{"op":"ghPoll"}"""))!["state"]);
    }

    // ---- the phone node on D1 ----

    [Fact]
    public async Task A_node_run_claims_on_D1_downloads_uploads_to_staging_completes_and_sends_heartbeats()
    {
        var tools = new FakeTools(); var h = new FakeHost(tools); h.Settings["tableKey"] = "table-key-123456"; h.Settings["stageKey"] = "stage-key-123456";
        var table = new FnHandler((q, b) => q.RequestUri!.AbsolutePath switch
        {
            "/claim" => (200, """{"items":[{"source":"ch-A","id":"aaaaaaaaaaa","props":{},"maxHeight":360}],"until":"x"}"""),
            "/complete" => (200, """{"items":[{"source":"ch-A","id":"aaaaaaaaaaa","result":"ok"}]}"""),
            "/release" => (200, """{"released":0}"""),
            _ => (404, "{}"),
        });
        var puts = new List<string>();
        h.HttpBody = (m, u, b) =>
        {
            if (u.StartsWith("https://dh-stage.ref12cf.workers.dev/stage/status/") && m == "GET") return Json(404, "{}");
            if (u.EndsWith("/stage/presign")) { var files = (JsonArray)JsonNode.Parse(b)!["files"]!; return Json(200, new JsonObject { ["files"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["name"] = (string)f!["name"]!, ["multipart"] = false, ["url"] = "https://r2.example/put/" + Uri.EscapeDataString((string)f["name"]!) + "?sig=SECRETSIG" }).ToArray()) }.ToJsonString()); }
            if (m == "PUT" && u.StartsWith("https://r2.example/put/")) { puts.Add(Uri.UnescapeDataString(u.Split('?')[0].Split('/').Last())); return new HostResponse { Status = 200 }; }
            if (u.EndsWith("/stage/complete")) return Json(200, """{"ok":true}""");
            if (m == "PUT" && u.Contains("/stage/status/nodes/")) return Json(200, "{}");
            return Json(404, "{}");
        };
        var res = JsonNode.Parse(await PhoneNode.RunAsync(h, new JsonObject { ["maxJobs"] = 2, ["noRefresh"] = true, ["sample"] = false, ["maxHeight"] = 480, ["round"] = "r5" }, default, new HttpClient(table)))!;
        Assert.Equal(("d1", 1, 1, 0, 0, NodePlugin.Version), ((string)res["flow"]!, (int)res["jobsStarted"]!, (int)res["done"]!, (int)res["failed"]!, (int)res["released"]!, (string)res["version"]!));
        // the claim: the dh-table Worker, this node, the round, the table key
        var claim = table.Calls.First(c => c.Url.EndsWith("/claim")); var cb = JsonNode.Parse(claim.Body)!;
        Assert.Equal("table-key-123456", claim.Headers["x-table-key"]); Assert.Equal("r5", (string?)cb["round"]); Assert.Equal(h.NodeName, (string?)cb["node"]); Assert.Equal(2, (int)cb["n"]!);
        // the video was downloaded by the Core stage into the local folder, then its files were uploaded to staging (never to Azure: the host's store was not used)
        Assert.Equal(["https://www.youtube.com/watch?v=aaaaaaaaaaa"], tools.Urls.Distinct().ToArray());
        Assert.Contains("video.mp4", puts); Assert.Contains("download.zip", puts);   // downloaded.json travels inside it, as in the runner nodes
        Assert.All(h.HttpCalls.Where(c => c.Url.Contains("/stage/")), c => Assert.Equal("stage-key-123456", c.Headers!["x-node-key"]));
        // done is recorded on D1 with the upload id; nothing is left to release
        var done = JsonNode.Parse(table.Calls.First(c => c.Url.EndsWith("/complete")).Body)!;
        Assert.Equal(("ch-A", "aaaaaaaaaaa", "done", "aaaaaaaaaaa"), ((string)done["items"]![0]!["source"]!, (string)done["items"]![0]!["id"]!, (string)done["items"]![0]!["state"]!, (string)done["items"]![0]!["uploadId"]!));
        Assert.DoesNotContain(table.Calls, c => c.Url.EndsWith("/release"));
        // heartbeats: at the start, after the item and at the end, with the node's own name
        var beats = h.HttpCalls.Where(c => c.Method == "PUT" && c.Url.Contains("/stage/status/nodes/")).ToList();
        Assert.True(beats.Count >= 3); Assert.Contains(Uri.EscapeDataString(h.NodeName), beats[0].Url);
        Assert.Equal(1, (int)JsonNode.Parse(beats[^1].Body)!["work"]!["done"]!);
        // no log line carries a key or a signature
        Assert.DoesNotContain(h.Logs, l => l.Contains("SECRETSIG") || l.Contains("key-123456"));
        Assert.Empty(h.Logs.Where(l => l.Contains("check server")));
    }

    [Fact]
    public async Task A_failed_item_is_released_and_a_gone_video_is_completed_unavailable()
    {
        var tools = new FakeTools(); var h = new FakeHost(tools); h.Settings["tableKey"] = "table-key-123456"; h.Settings["stageKey"] = "stage-key-123456";
        var table = new FnHandler((q, b) => q.RequestUri!.AbsolutePath switch
        {
            "/claim" => (200, """{"items":[{"source":"ch-A","id":"bbbbbbbbbbb","props":{}}]}"""),
            "/release" => (200, """{"released":1}"""),
            "/complete" => (200, """{"items":[]}"""),
            _ => (404, "{}"),
        });
        h.HttpBody = (m, u, b) => u.Contains("/stage/status/nodes/") ? Json(200, "{}") : Json(500, """{"error":"stage down"}""");   // staging is down: the upload fails
        var res = JsonNode.Parse(await PhoneNode.RunAsync(h, new JsonObject { ["maxJobs"] = 1, ["noRefresh"] = true, ["sample"] = false }, default, new HttpClient(table)))!;
        Assert.Equal((0, 1, 1), ((int)res["done"]!, (int)res["failed"]!, (int)res["released"]!));
        var rel = JsonNode.Parse(table.Calls.Single(c => c.Url.EndsWith("/release")).Body)!;
        Assert.Equal("bbbbbbbbbbb", (string?)rel["items"]![0]!["id"]);
        Assert.DoesNotContain(table.Calls, c => c.Url.EndsWith("/complete"));
    }

    [Fact]
    public void The_stage_upload_names_follow_the_runner_nodes_rules()
    {
        Assert.Equal(("abc", null, "video.mp4"), PhoneStage.Split("abc", "video.mp4"));
        Assert.Equal(("abc.subs", "index/videos/abc/subs", "en.vtt"), PhoneStage.Split("abc", "subs/en.vtt"));
        Assert.Equal("https://x.example/a?…", PhoneStage.Scrub("https://x.example/a?sig=SECRET&x=1"));
    }
}
