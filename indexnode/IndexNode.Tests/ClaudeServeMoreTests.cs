using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using IndexNode.Claude;
using Microsoft.AspNetCore.Builder;

namespace IndexNode.Tests;

public sealed class ClaudeServeMoreTests : IAsyncLifetime
{
    WebApplication? app; ClaudeServer? server; readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(2) };
    readonly string dir = Directory.CreateTempSubdirectory("claude-serve-test2-").FullName;

    public async Task InitializeAsync()
    {
        server = new ClaudeServer { ClaudeExe = ClaudeServeTests.FakeDll(), CliVersion = "9.9.9", Parallel = 1, Log = _ => { } };
        app = await server.StartAsync("http://127.0.0.1:0", default);
    }
    public async Task DisposeAsync() { if (app != null) await app.StopAsync(); try { Directory.Delete(dir, true); } catch (Exception) { } }

    static JsonObject Base() => new()
    {
        ["model"] = "opus", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi\nFAKE {}" }),
        ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "record", ["parameters"] = new JsonObject { ["type"] = "object" } } }),
    };

    public static TheoryData<string, string, string> Refusals => new()
    {
        { "stream", "true", "stream" },
        { "n", "2", "n" },
        { "temperature", "0.2", "temperature" },
        { "top_p", "0.9", "top_p" },
        { "stop", "[\"x\"]", "stop" },
        { "logprobs", "true", "logprobs" },
        { "tools", "[{\"type\":\"function\",\"function\":{\"name\":\"a\"}},{\"type\":\"function\",\"function\":{\"name\":\"b\"}}]", "tools" },
        { "tools", "[{\"type\":\"web_search\"}]", "tools[0].type" },
        { "tool_choice", "{\"type\":\"function\",\"function\":{\"name\":\"other\"}}", "tool_choice" },
    };

    [Theory, MemberData(nameof(Refusals))]
    public async Task Each_refused_field_answers_400_naming_the_field(string field, string json, string named)
    {
        var b = Base(); b[field] = JsonNode.Parse(json);
        var res = await http.PostAsync(server!.BaseUrl + "/v1/chat/completions", new StringContent(b.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var msg = JsonNode.Parse(await res.Content.ReadAsStringAsync())!["error"]!["message"]!.ToString();
        Assert.StartsWith(named + ":", msg);
    }

    [Fact]
    public async Task Unknown_headers_are_ignored_and_the_extensions_are_accepted()
    {
        var b = Base(); b.Remove("tools");
        using var req = new HttpRequestMessage(HttpMethod.Post, server!.BaseUrl + "/v1/chat/completions") { Content = new StringContent(b.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.TryAddWithoutValidation("x-whatever", "1"); req.Headers.TryAddWithoutValidation("x-cache-key", "k1"); req.Headers.TryAddWithoutValidation("x-session-id", "s1");
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(req)).StatusCode);
    }

    [Fact, Trait("Flaky", "true")]   // timing: wall-clock overlap of two fake runs
    public async Task Two_requests_with_parallel_1_run_one_after_another()
    {
        var logFile = Path.Combine(dir, "runs.log");
        JsonObject B() { var b = Base(); b.Remove("tools"); b["messages"]![0]!["content"] = "hi\nFAKE " + new JsonObject { ["sleep"] = 1500, ["log"] = logFile }.ToJsonString(); return b; }
        var t1 = http.PostAsync(server!.BaseUrl + "/v1/chat/completions", new StringContent(B().ToJsonString(), Encoding.UTF8, "application/json"));
        var t2 = http.PostAsync(server!.BaseUrl + "/v1/chat/completions", new StringContent(B().ToJsonString(), Encoding.UTF8, "application/json"));
        await Task.WhenAll(t1, t2);
        var lines = File.ReadAllLines(logFile).Select(l => l.Split(' ')[0]).ToList();
        Assert.Equal(["start", "end", "start", "end"], lines);
    }

    [Fact]
    public async Task The_real_AiClient_JsonAsync_gets_the_arguments_through_the_endpoint()
    {
        var ai = new AiClient(new HttpClient(), new AiConfig { BaseUrl = server!.BaseUrl + "/v1", TextModel = "opus", Api = "chat" });
        var content = JsonValue.Create("Describe.\nFAKE " + new JsonObject { ["calls"] = new JsonArray(new JsonObject { ["title"] = "日本", ["n"] = 4 }) }.ToJsonString());
        var o = await ai.JsonAsync("opus", content!, "submit_answer", default);
        Assert.Equal("日本", o["title"]!.ToString());
        Assert.Equal(4, o["n"]!.GetValue<int>());
    }

    [Fact]
    public void Schema_check_covers_required_types_enums_extra_properties_nested_objects_and_arrays()
    {
        var s = JsonNode.Parse("""{"type":"object","required":["a"],"additionalProperties":false,"properties":{"a":{"type":"integer"},"b":{"type":["string","null"]},"c":{"type":"array","items":{"type":"object","required":["k"],"properties":{"k":{"enum":["x","y"]}}}},"d":{"anyOf":[{"type":"string"},{"type":"number"}]}}}""");
        Assert.Null(JsonSchemaCheck.Check(JsonNode.Parse("""{"a":1,"b":null,"c":[{"k":"x"}],"d":2.5}"""), s));
        Assert.Equal("$: missing required property 'a'", JsonSchemaCheck.Check(JsonNode.Parse("{}"), s));
        Assert.Equal("$.a: expected integer, got number", JsonSchemaCheck.Check(JsonNode.Parse("""{"a":1.5}"""), s));
        Assert.Equal("$: unknown properties [z]", JsonSchemaCheck.Check(JsonNode.Parse("""{"a":1,"z":0}"""), s));
        Assert.StartsWith("$.c[1].k: \"q\" is not one of", JsonSchemaCheck.Check(JsonNode.Parse("""{"a":1,"c":[{"k":"x"},{"k":"q"}]}"""), s));
        Assert.Equal("$.c[0]: missing required property 'k'", JsonSchemaCheck.Check(JsonNode.Parse("""{"a":1,"c":[{}]}"""), s));
        Assert.StartsWith("$.d: matches none", JsonSchemaCheck.Check(JsonNode.Parse("""{"a":1,"d":true}"""), s));
    }

    [Fact]
    public void The_CLI_does_not_inherit_an_API_key_or_base_url_but_keeps_the_sign_in_token()
    {
        foreach (var k in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT" }) Assert.True(ClaudeCli.Dropped(k), k);
        foreach (var k in new[] { "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CONFIG_DIR", "PATH", "ANTHROPIC_MODEL" }) Assert.False(ClaudeCli.Dropped(k), k);
    }

    [Fact]
    public void Parsing_maps_messages_effort_and_the_tool_line()
    {
        var b = JsonNode.Parse("""{"model":"opus","reasoning_effort":"medium","max_completion_tokens":100,"messages":[{"role":"system","content":"S"},{"role":"user","content":[{"type":"text","text":"T"},{"type":"image_url","image_url":{"url":"data:image/jpeg;base64,QUJD"}}]}],"tools":[{"type":"function","function":{"name":"rec","parameters":{"type":"object"}}}],"tool_choice":"auto"}""")!.AsObject();
        var r = ChatRequest.Parse(b);
        Assert.Equal("S", r.System); Assert.Equal("medium", r.Effort); Assert.Equal(100, r.MaxOutput);
        Assert.Equal("image", r.Blocks[1]!["type"]!.ToString());
        Assert.Equal(ChatRequest.ToolLine("rec"), r.Blocks[^1]!["text"]!.ToString());
        var d = ChatRequest.Parse(JsonNode.Parse("""{"model":"m","messages":[{"role":"user","content":"x"}]}""")!.AsObject());
        Assert.Equal(ChatRequest.DefaultSystem, d.System); Assert.Equal("high", d.Effort); Assert.Single(d.Blocks);
    }
}
