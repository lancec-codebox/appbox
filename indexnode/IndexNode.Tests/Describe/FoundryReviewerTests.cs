using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;

namespace IndexNode.Tests;

/// <summary>0.13.177: the describe fix-up reviewer walks an ordered endpoint list (default Copilot gpt-6.2-sol only since owner 2026-12-20; wupeter3 gpt-6.2-sol-1 only when explicitly listed), each called directly; one pass, fall through on missing credential, auth, not found, 429, 5xx.</summary>
[Collection("FoundryAuth")]
public class FoundryReviewerTests
{
    sealed class Fake(Func<HttpRequestMessage, string, (int, string)> f) : HttpMessageHandler
    {
        public readonly List<(string Url, string? Auth, string Body)> Seen = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct);
            lock (Seen) Seen.Add((req.RequestUri!.ToString(), req.Headers.Authorization?.ToString(), body));
            var (s, t) = f(req, body);
            return new HttpResponseMessage((HttpStatusCode)s) { Content = new StringContent(t, Encoding.UTF8, "application/json") };
        }
    }

    static string FixesAnswer(string args) => new JsonObject
    {
        ["output"] = new JsonArray(new JsonObject { ["type"] = "function_call", ["name"] = "record_fixes", ["arguments"] = args }),
        ["usage"] = new JsonObject { ["input_tokens"] = 1200, ["output_tokens"] = 90 },
    }.ToJsonString();
    const string OneFix = """{"fixes":[{"n":1,"action":"replace","claim":"C slaps B.","times":["0:10:05"],"why":"0:10:05"}],"roster":[]}""";

    static DescribeRunConfig Cfg(Func<string, string?>? flag = null) => DescribeRunConfig.Resolve(null, new AiConfig(), k => k == "fixup" ? "on" : flag?.Invoke(k), _ => null);
    /// <summary>An explicit list (as a config file would give): wupeter3 first, then the Copilot default.</summary>
    static List<ReviewerEndpoint> WupThenCopilot() => [new() { Name = "wupeter3", BaseUrl = FoundryAuth.DefaultBaseUrl, Model = "gpt-6.2-sol-1", Protocol = AiConfig.ApiResponses, Credential = "entra" }, .. ReviewerEndpoints.Default()];
    static DescribeRunConfig WupCfg(Func<string, string?>? flag = null) { var c = Cfg(flag); c.FixupEndpoints = WupThenCopilot(); return c; }
    static DescribeRunConfig KeyCfg() { var c = Cfg(); c.FixupEndpoints = WupThenCopilot(); c.FixupEndpoints[0].Credential = "env:PROVIDER_WUPETER3_KEY"; return c; }

    [Fact]
    public void Default_list_is_copilot_only_and_holds_no_secrets()   // owner 2026-12-20: Copilot, not wupeter3
    {
        var c = Cfg();
        var l = c.FixupList();
        Assert.Equal(["copilot"], l.Select(e => e.Name));
        Assert.Equal(("copilot", "gpt-6.2-sol", "responses"), (l[0].BaseUrl, l[0].Model, l[0].Protocol));
        Assert.DoesNotContain("wupeter", string.Join(" ", l.Select(e => e.Name + e.BaseUrl + e.Model)));
        Assert.Equal(l.Select(e => e.Name), c.RepairList().Select(e => e.Name));
        Assert.Equal("high", c.FixupEffort);
        Assert.DoesNotContain("wupeter3(", c.Describe());
    }

    [Fact]
    public void An_explicit_list_can_still_name_wupeter3_with_its_entra_credential()
    {
        var l = WupCfg().FixupList();
        Assert.Equal(["wupeter3", "copilot"], l.Select(e => e.Name));
        Assert.Equal(("https://wupeter-wus3-resource.openai.azure.com/openai/v1", "gpt-6.2-sol-1", "responses", "entra"), (l[0].BaseUrl, l[0].Model, l[0].Protocol, l[0].Credential));
        Assert.Contains("wupeter3(", WupCfg().Describe());
    }

    [Fact]
    public void Explicit_flags_keep_opus_and_foundry_61_as_choices()
    {
        var o = Cfg(k => k switch { "fixup-model" => "opus", "fixup-base-url" => "http://127.0.0.1:8795/v1", _ => null }).FixupList();
        Assert.Equal(("opus", "chat", "none"), (o.Single().Model, o.Single().Protocol, o.Single().Credential));
        var f = Cfg(k => k switch { "fixup-model" => "gpt-6.1-sol", "fixup-base-url" => FoundryAuth.Foundry61BaseUrl, _ => null }).FixupList();
        Assert.Equal(("gpt-6.1-sol", "responses", "entra"), (f.Single().Model, f.Single().Protocol, f.Single().Credential));
    }

    [Fact]
    public void Config_file_list_is_read_with_env_var_names_only()
    {
        var file = System.Text.Json.JsonSerializer.Deserialize<DescribeRunConfig>("""{"fixupEndpoints":[{"name":"a","baseUrl":"https://a.openai.azure.com/openai/v1","model":"m","protocol":"responses","credential":"env:A_KEY"}]}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var c = DescribeRunConfig.Resolve(file, new AiConfig(), _ => null, _ => null);
        Assert.Equal("env:A_KEY", c.FixupList().Single().Credential);
    }

    [Fact]
    public async Task No_entra_sign_in_falls_through_to_copilot()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => throw new Azure.Identity.AuthenticationFailedException("no sign-in"); ReviewerEndpoints.ReadKeyFile = _ => null;
        try
        {
            var wup = new Fake((_, _) => throw new InvalidOperationException("no call without a token"));
            var cop = new Fake((req, body) =>
            {
                var b = JsonNode.Parse(body)!;
                Assert.Equal("gpt-6.2-sol", (string?)b["model"]); Assert.Equal("high", (string?)b["reasoning"]!["effort"]);
                Assert.Equal("record_fixes", (string?)b["tool_choice"]!["name"]);
                return (200, FixesAnswer(OneFix));
            });
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => null, CopilotHttp = new HttpClient(cop) };
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(skipped); Assert.Single(fixes!); Assert.Empty(wup.Seen); Assert.Single(cop.Seen);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

    static string Cut(string reason) => new JsonObject { ["status"] = "incomplete", ["incomplete_details"] = new JsonObject { ["reason"] = reason }, ["output"] = new JsonArray(new JsonObject { ["type"] = "function_call", ["name"] = "record_fixes", ["arguments"] = "{\"fixes\":[{\"n\":1" }) }.ToJsonString();

    [Fact]
    public async Task A_content_filter_cut_on_the_first_endpoint_goes_straight_to_the_second_which_answers()   // 0.13.202
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        try
        {
            var wup = new Fake((_, _) => (200, Cut("content_filter")));
            var cop = new Fake((_, _) => (200, FixesAnswer(OneFix)));
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(cop) };
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(skipped); Assert.Single(fixes!);
            Assert.Single(wup.Seen);   // not asked again on the same endpoint
            Assert.Single(cop.Seen);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

    [Fact]
    public async Task A_content_filter_cut_on_every_endpoint_is_a_named_error_and_the_run_stays_unfixed()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        try
        {
            var wup = new Fake((_, _) => (200, Cut("content_filter")));
            var cop = new Fake((_, _) => (200, Cut("content_filter")));
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(cop) };
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(fixes); Assert.Contains("content_filter", skipped); Assert.Contains("wupeter3", skipped); Assert.Contains("copilot", skipped);
            Assert.Single(wup.Seen); Assert.Equal(3, cop.Seen.Count);   // the last endpoint keeps its three tries
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

    [Fact]
    public async Task A_token_cut_on_the_first_endpoint_is_still_asked_again_there_with_twice_the_budget()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        try
        {
            int n = 0; var caps = new List<int>();
            var wup = new Fake((_, b) => { caps.Add((int)JsonNode.Parse(b)!["max_output_tokens"]!); return n++ == 0 ? (200, Cut("max_output_tokens")) : (200, FixesAnswer(OneFix)); });
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(new Fake((_, _) => throw new InvalidOperationException("no copilot"))) };
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(skipped); Assert.Single(fixes!); Assert.Equal([32768, 65536], caps);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

    [Fact]
    public async Task The_fixup_row_names_the_endpoint_that_answered_and_the_one_skipped_for_its_filter_cut()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        var dir = Path.Combine(Path.GetTempPath(), "fx-row-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var run = new WindowedRun(new HttpClient(new Fake((_, _) => (200, Cut("content_filter")))), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(new Fake((_, _) => (200, FixesAnswer(OneFix)))) };
            typeof(WindowedRun).GetField("callsFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(run, Path.Combine(dir, "calls.jsonl"));
            await run.FixupCallAsync("prompt", CancellationToken.None);
            var row = JsonNode.Parse(File.ReadAllLines(Path.Combine(dir, "calls.jsonl")).Single(l => l.Contains("\"fixup\"")))!;
            Assert.Equal("copilot", (string?)row["endpoint"]); Assert.Equal("completed", (string?)row["status"]);
            Assert.Contains("content_filter", (string?)row["tried"]![0]); Assert.StartsWith("wupeter3", (string?)row["tried"]![0]);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task The_last_endpoint_keeps_its_retries_on_a_filter_cut()   // 0.13.202: wupeter3 filter cut, Copilot filter cut then answer -> fixed up via Copilot
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        var dir = Path.Combine(Path.GetTempPath(), "fx-last-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            int n = 0;
            var wup = new Fake((_, _) => (200, Cut("content_filter")));
            var cop = new Fake((_, _) => n++ == 0 ? (200, Cut("content_filter")) : (200, FixesAnswer(OneFix)));
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(cop) };
            typeof(WindowedRun).GetField("callsFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(run, Path.Combine(dir, "calls.jsonl"));
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(skipped); Assert.Single(fixes!);
            Assert.Single(wup.Seen); Assert.Equal(2, cop.Seen.Count);
            var row = JsonNode.Parse(File.ReadAllLines(Path.Combine(dir, "calls.jsonl")).Single(l => l.Contains("\"fixup\"")))!;
            Assert.Equal("copilot", (string?)row["endpoint"]);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Wupeter3_key_comes_from_env_then_file_as_api_key_else_entra()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1)));
        try
        {
            async Task<(string? Auth, string? ApiKey)> Once(Func<string, string?> env, Func<string, string?> file)
            {
                ReviewerEndpoints.ReadKeyFile = file; string? ak = null, au = null;
                var h = new Fake((req, _) => { au = req.Headers.Authorization?.ToString(); ak = req.Headers.TryGetValues("api-key", out var v) ? v.Single() : null; return (200, FixesAnswer(OneFix)); });
                var run = new WindowedRun(new HttpClient(h), WupCfg()) { Env = env, CopilotHttp = new HttpClient(new Fake((_, _) => throw new InvalidOperationException("no copilot"))) };
                var (fx, sk, _) = await run.FixupCallAsync("p", CancellationToken.None); Assert.Null(sk);
                return (au, ak);
            }
            // 2026-12-20: the default wupeter3 entry is Entra only; a key in the environment or in the key file is never sent (the resource answers 403 AuthenticationTypeDisabled to a key)
            Assert.Equal(("Bearer entra-tok", null), await Once(k => k == "PROVIDER_WUPETER3_KEY" ? "env-key" : null, _ => "file-key"));
            Assert.Equal(("Bearer entra-tok", null), await Once(_ => null, f => f == ReviewerEndpoints.Wupeter3KeyFile ? "file-key\n" : null));
            Assert.Equal(("Bearer entra-tok", null), await Once(_ => null, _ => null));
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

[Fact]
    public async Task An_env_key_entry_sends_its_key()
    {
        var wup = new Fake((req, _) => (200, FixesAnswer(OneFix)));
        var run = new WindowedRun(new HttpClient(wup), KeyCfg()) { Env = k => k == "PROVIDER_WUPETER3_KEY" ? "wk-test" : null, CopilotHttp = new HttpClient(new Fake((_, _) => throw new InvalidOperationException("copilot not needed"))) };
        var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(skipped); Assert.Single(fixes!);
        Assert.Equal("https://wupeter-wus3-resource.openai.azure.com/openai/v1/responses", wup.Seen.Single().Url);
        Assert.Equal("Bearer wk-test", wup.Seen.Single().Auth);
    }

    [Theory]
    [InlineData(401)] [InlineData(404)] [InlineData(429)] [InlineData(503)]
    public async Task Failing_statuses_fall_through_once(int status)
    {
        var wup = new Fake((_, _) => (status, """{"error":{"code":"x","message":"nope"}}"""));
        var cop = new Fake((_, _) => (200, FixesAnswer(OneFix)));
        var run = new WindowedRun(new HttpClient(wup), KeyCfg()) { Env = k => k == "PROVIDER_WUPETER3_KEY" ? "wk" : null, CopilotHttp = new HttpClient(cop) };
        var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(skipped); Assert.Single(fixes!); Assert.Single(cop.Seen);
    }

    [Fact]
    public async Task A_bad_request_does_not_fall_through_and_one_pass_ends_with_an_error()
    {
        var wup = new Fake((_, _) => (400, """{"error":{"code":"bad","message":"bad body"}}"""));
        var cop = new Fake((_, _) => throw new InvalidOperationException("no fallback on 400"));
        var run = new WindowedRun(new HttpClient(wup), KeyCfg()) { Env = k => k == "PROVIDER_WUPETER3_KEY" ? "wk" : null, CopilotHttp = new HttpClient(cop) };
        var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(fixes); Assert.Contains("400", skipped); Assert.Empty(cop.Seen);

        var all429 = new Fake((_, _) => (429, """{"error":{"code":"rate","message":"slow"}}"""));
        var run2 = new WindowedRun(new HttpClient(all429), KeyCfg()) { Env = k => k == "PROVIDER_WUPETER3_KEY" ? "wk" : null, CopilotHttp = new HttpClient(all429) };
        var (f2, s2, _) = await run2.FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(f2); Assert.StartsWith("usage limit", s2); Assert.NotNull(run2.LimitHold);
        Assert.Equal(2, all429.Seen.Count);   // one pass, no loop
    }

    [Fact]
    public async Task Entra_entry_sends_a_run_time_token()
    {
        FoundryAuth.Reset(); int fetched = 0;
        FoundryAuth.Source = _ => { fetched++; return ValueTask.FromResult(new AccessToken("entra-test-token", DateTimeOffset.UtcNow.AddHours(1))); };
        try
        {
            var fake = new Fake((_, _) => (200, FixesAnswer(OneFix)));
            var run = new WindowedRun(new HttpClient(fake), Cfg(k => k switch { "fixup-model" => "gpt-6.1-sol", "fixup-base-url" => FoundryAuth.Foundry61BaseUrl, _ => null }));
            await run.FixupCallAsync("p", CancellationToken.None); await run.FixupCallAsync("p", CancellationToken.None);
            Assert.All(fake.Seen, s => Assert.Equal("Bearer entra-test-token", s.Auth));
            Assert.Equal(1, fetched);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); }
    }
}
