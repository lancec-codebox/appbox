using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using IndexNode.Copilot;

namespace IndexNode.Tests;

public class CopilotClientTests
{
    internal sealed class Fake : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen = []; public List<string?> Bodies = [];
        public int Exchanges; public long ExpiresAt = DateTimeOffset.UtcNow.AddHours(24).ToUnixTimeSeconds();
        public HttpStatusCode ExchangeStatus = HttpStatusCode.OK;
        public Func<HttpRequestMessage, HttpStatusCode> ModelStatus = _ => HttpStatusCode.OK;
        public Func<JsonObject>? Answer;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.Content != null) await r.Content.LoadIntoBufferAsync();
            Seen.Add(r); Bodies.Add(r.Content == null ? null : await r.Content.ReadAsStringAsync(ct));
            if (r.RequestUri!.AbsoluteUri == CopilotTokens.TokenEndpoint)
            {
                if (ExchangeStatus != HttpStatusCode.OK) return new HttpResponseMessage(ExchangeStatus) { Content = new StringContent("{}") };
                Exchanges++;
                return Json(new JsonObject { ["token"] = "cop-" + Exchanges, ["expires_at"] = ExpiresAt, ["endpoints"] = new JsonObject { ["api"] = "https://api.example.test/" } });
            }
            var s = ModelStatus(r);
            if (s != HttpStatusCode.OK) return new HttpResponseMessage(s) { Content = new StringContent("{}") };
            return Json(Answer?.Invoke() ?? new JsonObject { ["output"] = new JsonArray(new JsonObject { ["type"] = "function_call", ["arguments"] = "{\"ok\":true}" }) });
        }
        static HttpResponseMessage Json(JsonObject o) => new(HttpStatusCode.OK) { Content = new StringContent(o.ToJsonString(), Encoding.UTF8, "application/json") };
        public IEnumerable<HttpRequestMessage> Model => Seen.Where(x => x.RequestUri!.AbsoluteUri != CopilotTokens.TokenEndpoint);
    }

    static (HttpClient, CopilotTokens) Make(Fake f, Func<DateTimeOffset>? clock = null, string? gh = "gh-test")
    {
        var t = new CopilotTokens(new HttpClient(f, false), () => gh, clock);
        return (CopilotAi.Http(f, t), t);
    }
    static Task<HttpResponseMessage> Post(HttpClient h) =>
        h.PostAsync(CopilotAi.PlaceholderBase + "/responses", new StringContent("{\"model\":\"gpt-6-luna\"}", Encoding.UTF8, "application/json"));

    [Fact]
    public async Task Exchange_then_bearer_and_editor_headers_to_the_exchanged_api_base()
    {
        var f = new Fake(); var (h, _) = Make(f);
        Assert.Equal(HttpStatusCode.OK, (await Post(h)).StatusCode);
        Assert.Equal("token gh-test", f.Seen[0].Headers.Authorization!.ToString());
        var q = f.Model.Single();
        Assert.Equal("https://api.example.test/responses", q.RequestUri!.ToString());
        Assert.Equal("Bearer cop-1", q.Headers.Authorization!.ToString());
        foreach (var kv in CopilotHandler.EditorHeaders) Assert.Equal(kv.Value, string.Join(" ", q.Headers.GetValues(kv.Key)));
        Assert.True(Guid.TryParse(q.Headers.GetValues("X-Request-Id").Single(), out _));
        await Post(h); Assert.Equal(1, f.Exchanges);   // cached while valid
    }

    [Fact]
    public async Task Renews_shortly_before_expiry()
    {
        var now = DateTimeOffset.UtcNow; var f = new Fake { ExpiresAt = now.AddMinutes(30).ToUnixTimeSeconds() }; var (h, _) = Make(f, () => now);
        await Post(h); now = now.AddMinutes(20); await Post(h); Assert.Equal(1, f.Exchanges);
        now = now.AddMinutes(6); await Post(h);   // 4 min left: inside the 5-minute margin
        Assert.Equal(2, f.Exchanges); Assert.Equal("Bearer cop-2", f.Model.Last().Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_denial_renews_once_and_sends_once_more_with_the_same_body(HttpStatusCode denied)
    {
        var f = new Fake(); f.ModelStatus = r => r.Headers.Authorization!.Parameter == "cop-1" ? denied : HttpStatusCode.OK;
        var (h, _) = Make(f);
        Assert.Equal(HttpStatusCode.OK, (await Post(h)).StatusCode);
        Assert.Equal(2, f.Exchanges);
        var m = f.Model.ToList(); Assert.Equal(2, m.Count);
        Assert.Equal("{\"model\":\"gpt-6-luna\"}", f.Bodies.Last());
    }

    [Fact]
    public async Task Still_denied_after_a_renewal_is_a_resumable_stop()
    {
        var f = new Fake { ModelStatus = _ => HttpStatusCode.Unauthorized }; var (h, _) = Make(f);
        var e = await Assert.ThrowsAsync<CopilotDeniedException>(() => Post(h));
        Assert.Equal(2, f.Model.Count());   // one retry, no loop
        Assert.StartsWith(CopilotDeniedException.Plain, e.Message);
        Assert.DoesNotContain("gh-test", e.Message); Assert.DoesNotContain("cop-", e.Message);
        Assert.Equal(76, CopilotDeniedException.ExitCode);
    }

    [Fact]
    public void Denied_is_76_never_the_restart_code()
    {
        Assert.NotEqual(ControlFile.ExitRestartForVersion, ControlFile.ExitCopilotDenied);
        Assert.Equal(76, ControlFile.ExitCopilotDenied);
        Assert.Equal(76, CopilotDeniedException.ExitCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_refused_exchange_is_the_same_resumable_stop(HttpStatusCode s)
    {
        var f = new Fake { ExchangeStatus = s }; var (h, _) = Make(f);
        var e = await Assert.ThrowsAsync<CopilotDeniedException>(() => Post(h));
        Assert.Contains("exchange answered " + (int)s, e.Message); Assert.DoesNotContain("gh-test", e.Message);
        Assert.Empty(f.Model);
    }

    [Fact]
    public async Task No_github_token_is_a_resumable_stop()
    {
        var f = new Fake(); var (h, _) = Make(f, gh: null);
        await Assert.ThrowsAsync<CopilotDeniedException>(() => Post(h));
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task Describe_writer_with_provider_copilot_goes_to_copilot_and_logs_the_same_fields()
    {
        var dir = Directory.CreateTempSubdirectory("cp-writer").FullName;
        try
        {
            var f = new Fake();
            f.Answer = () => new JsonObject { ["status"] = "completed", ["output"] = new JsonArray(new JsonObject { ["type"] = "function_call", ["name"] = DescribeTools.NameOf("tags"), ["arguments"] = "{\"ok\":true}" }),
                ["usage"] = new JsonObject { ["input_tokens"] = 1000, ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 900 }, ["output_tokens"] = 50 } };
            var (h, _) = Make(f);
            var cfg = DescribeRunConfig.Resolve(null, new AiConfig { BaseUrl = "http://gateway.invalid/v1", Key = "gw-key" }, k => k == "ai-provider" ? "copilot" : null, _ => null);
            Assert.True(cfg.CopilotWriter); Assert.DoesNotContain("gateway.invalid", cfg.Describe());
            var plainFake = new Fake { ModelStatus = _ => throw new InvalidOperationException("the plain client must not be used") };
            var run = new WindowedRun(new HttpClient(plainFake), cfg) { CopilotHttp = h };
            typeof(WindowedRun).GetField("callsFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(run, Path.Combine(dir, "calls.jsonl"));
            var args = await run.CallAsync("d", "tags", "shared prefix", "instr", "k1", null, default);
            Assert.NotNull(args); Assert.Empty(plainFake.Seen);
            var q = f.Model.Single();
            Assert.Equal("https://api.example.test/responses", q.RequestUri!.ToString());
            Assert.Equal("Bearer cop-1", q.Headers.Authorization!.ToString());
            var body = JsonNode.Parse(f.Bodies.Last()!)!;
            Assert.Equal("gpt-6-luna", body["model"]!.ToString()); Assert.Equal("k1", body["prompt_cache_key"]!.ToString());
            Assert.Equal("explicit", body["input"]![0]!["content"]![0]!["prompt_cache_breakpoint"]!["mode"]!.ToString());
            var rec = JsonNode.Parse(File.ReadAllLines(Path.Combine(dir, "calls.jsonl")).Single())!;
            Assert.Equal("copilot", rec["route"]!.ToString()); Assert.Equal(1000, (int)rec["in"]!); Assert.Equal(900, (int)rec["cached"]!); Assert.Equal(50, (int)rec["out"]!);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Default_provider_keeps_the_writer_base_url()
    {
        var cfg = DescribeRunConfig.Resolve(null, new AiConfig { BaseUrl = "http://w.invalid/v1" }, _ => null, _ => null);
        Assert.False(cfg.CopilotWriter); Assert.Equal("http://w.invalid/v1", cfg.WriterBaseUrl);
        Assert.True(DescribeRunConfig.Resolve(null, new AiConfig(), _ => null, e => e == "INDEXNODE_AI_PROVIDER" ? "Copilot" : null).CopilotWriter);
    }

    [Fact]
    public void Other_base_urls_keep_the_plain_client()
    {
        Assert.False(CopilotAi.Selected(new AiConfig { BaseUrl = "http://localhost:5210/v1" }));
        Assert.True(CopilotAi.Selected(new AiConfig { BaseUrl = "Copilot" }));
    }
}
