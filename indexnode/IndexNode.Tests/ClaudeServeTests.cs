using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using IndexNode.Claude;
using Microsoft.AspNetCore.Builder;

namespace IndexNode.Tests;

/// <summary>claude-serve (0.13.165) against a fake CLI (IndexNode.FakeClaude, run through dotnet): the request handling, the MCP server and the
/// "tool call ends the turn" kill. The fake takes its script from a "FAKE {json}" line in the prompt.</summary>
public sealed class ClaudeServeTests : IAsyncLifetime
{
    WebApplication? app; ClaudeServer? server; readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(2) };
    readonly string dir = Directory.CreateTempSubdirectory("claude-serve-test-").FullName;
    readonly List<string> log = [];

    public static string FakeDll()
    {
        var here = AppContext.BaseDirectory;   // .../IndexNode.Tests/bin/<cfg>/net10.0/
        var cfg = new DirectoryInfo(here).Parent!.Name;
        var p = Path.GetFullPath(Path.Combine(here, "..", "..", "..", "..", "IndexNode.FakeClaude", "bin", cfg, "net10.0", "IndexNode.FakeClaude.dll"));
        Assert.True(File.Exists(p), "fake CLI not built: " + p);
        return p;
    }

    public async Task InitializeAsync() => await StartAsync(1);
    async Task StartAsync(int parallel)
    {
        if (app != null) await app.StopAsync();
        server = new ClaudeServer { ClaudeExe = FakeDll(), CliVersion = "9.9.9", Parallel = parallel, Log = l => { lock (log) log.Add(l); } };
        app = await server.StartAsync("http://127.0.0.1:0", default);
    }
    public async Task DisposeAsync() { if (app != null) await app.StopAsync(); try { Directory.Delete(dir, true); } catch (Exception) { } }

    static readonly JsonObject Schema = JsonNode.Parse("""
        {"type":"object","properties":{"title":{"type":"string"},"n":{"type":"integer"},"tags":{"type":"array","items":{"type":"string","enum":["a","b"]}},
         "who":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"],"additionalProperties":false}},
         "required":["title","n"],"additionalProperties":false}
        """)!.AsObject();

    static JsonObject Body(JsonObject script, bool tool = true, Action<JsonObject>? more = null)
    {
        var b = new JsonObject
        {
            ["model"] = "opus",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = "Be brief." }, new JsonObject { ["role"] = "user", ["content"] = "Describe it.\nFAKE " + script.ToJsonString() }),
            ["max_tokens"] = 32768,
        };
        if (tool)
        {
            b["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "record", ["description"] = "Submit.", ["parameters"] = Schema.DeepClone() } });
            b["tool_choice"] = new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "record" } };
        }
        more?.Invoke(b);
        return b;
    }

    async Task<(HttpResponseMessage Res, JsonNode? Json)> Post(JsonObject body, params (string, string)[] headers)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, server!.BaseUrl + "/v1/chat/completions") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        var res = await http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res, text.Length > 0 ? JsonNode.Parse(text) : null);
    }

    static JsonNode Args(JsonNode? j) => JsonNode.Parse(j!["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"]!.ToString())!;

    [Fact]
    public async Task A_valid_call_returns_the_arguments_and_the_fake_is_stopped_before_its_second_turn()
    {
        var marker = Path.Combine(dir, "second.txt");
        var (res, j) = await Post(Body(new JsonObject { ["calls"] = new JsonArray(new JsonObject { ["title"] = "x", ["n"] = 3 }), ["marker"] = marker }));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("tool_calls", j!["choices"]![0]!["finish_reason"]!.ToString());
        Assert.Equal("record", j["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["name"]!.ToString());
        Assert.Equal(3, Args(j)["n"]!.GetValue<int>());
        Assert.Equal("partial", res.Headers.GetValues("x-claude-usage").Single());   // cut before the result event
        Assert.Equal(1000, j["usage"]!["prompt_tokens"]!.GetValue<long>());   // the one request only, never the second turn's
        await Task.Delay(4000);
        Assert.False(File.Exists(marker), "the fake reached its second turn: the run was not stopped");
    }

    [Fact]
    public async Task Invalid_then_valid_with_one_retry_returns_the_valid_call()
    {
        var (res, j) = await Post(Body(new JsonObject { ["calls"] = new JsonArray(new JsonObject { ["title"] = "x" }, new JsonObject { ["title"] = "y", ["n"] = 1 }) }));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("y", Args(j)["title"]!.ToString());
        Assert.False(res.Headers.Contains("x-claude-invalid"));
    }

    [Fact]
    public async Task Invalid_with_retries_0_returns_the_invalid_arguments_and_names_the_fault()
    {
        var (res, j) = await Post(Body(new JsonObject { ["calls"] = new JsonArray(new JsonObject { ["title"] = "x", ["n"] = "three" }, new JsonObject { ["title"] = "y", ["n"] = 1 }) }), ("x-claude-retries", "0"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("three", Args(j)["n"]!.ToString());
        Assert.Contains("$.n: expected integer", res.Headers.GetValues("x-claude-invalid").Single());
    }

    [Fact]
    public async Task Malformed_input_the_cli_rejects_counts_as_one_retry()
    {
        var (res, j) = await Post(Body(new JsonObject { ["cliReject"] = 1, ["calls"] = new JsonArray(new JsonObject { ["bad"] = 1 }, new JsonObject { ["title"] = "ok", ["n"] = 2 }) }));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("ok", Args(j)["title"]!.ToString());
        var (res0, _) = await Post(Body(new JsonObject { ["cliReject"] = 1, ["calls"] = new JsonArray(new JsonObject { ["bad"] = 1 }, new JsonObject { ["title"] = "ok", ["n"] = 2 }) }), ("x-claude-retries", "0"));
        Assert.Contains("the CLI rejected the tool input", res0.Headers.GetValues("x-claude-invalid").Single());
    }

    [Fact]
    public async Task A_prose_answer_comes_back_as_content_with_finish_reason_stop()
    {
        var (res, j) = await Post(Body(new JsonObject { ["prose"] = "I would rather explain." }));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("stop", j!["choices"]![0]!["finish_reason"]!.ToString());
        Assert.Equal("I would rather explain.", j["choices"]![0]!["message"]!["content"]!.ToString());
        Assert.Equal(77, j["usage"]!["completion_tokens"]!.GetValue<long>());
        Assert.Equal(30, j["usage"]!["completion_tokens_details"]!["reasoning_tokens"]!.GetValue<long>());
        Assert.False(res.Headers.Contains("x-claude-usage"));
    }

    [Fact]
    public async Task No_tools_is_a_plain_text_answer_with_the_system_prompt_and_no_tool_line()
    {
        var (res, j) = await Post(Body(new JsonObject(), tool: false));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var content = j!["choices"]![0]!["message"]!["content"]!.ToString();
        Assert.StartsWith("echo: Describe it.", content);
        Assert.Null(j["choices"]![0]!["message"]!["tool_calls"]);
    }

    [Fact]
    public async Task Chinese_text_round_trips_through_the_prompt_the_tool_call_and_the_answer()
    {
        const string zh = "林逸發現蘇子涵的秘密 — 「真相」";
        var (res, j) = await Post(Body(new JsonObject { ["calls"] = new JsonArray(new JsonObject { ["title"] = zh, ["n"] = 1, ["who"] = new JsonObject { ["name"] = "蘇子涵" } }) }));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(zh, Args(j)["title"]!.ToString());
        Assert.Equal("蘇子涵", Args(j)["who"]!["name"]!.ToString());
        var (_, p) = await Post(Body(new JsonObject { ["prose"] = zh }, tool: false));
        Assert.Equal(zh, p!["choices"]![0]!["message"]!["content"]!.ToString());
    }

    [Fact]
    public async Task A_usage_limit_answers_429_with_the_message_and_retry_after()
    {
        var (res, j) = await Post(Body(new JsonObject { ["limit"] = true }));
        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        Assert.Contains("limit", j!["error"]!["message"]!.ToString());
        var ra = int.Parse(res.Headers.GetValues("Retry-After").Single());
        Assert.InRange(ra, 3000, 3700);
    }

    [Fact]
    public async Task Health_reports_the_cli_version_and_counts()
    {
        await Post(Body(new JsonObject { ["prose"] = "x" }, tool: false));
        var h = JsonNode.Parse(await http.GetStringAsync(server!.BaseUrl + "/v1/health"))!;
        Assert.True(h["ok"]!.GetValue<bool>());
        Assert.Equal("9.9.9", h["cli"]!.ToString());
        Assert.Equal(1, h["served"]!.GetValue<long>());
        Assert.Equal(0, h["inFlight"]!.GetValue<long>());
        Assert.Contains(log, l => l.Contains("model=opus effort=high tool=-") && l.Contains("outcome=prose"));
    }
}
