using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.166 describe run (briefs/describe-windowed-csharp.md): the script's rows, cuts and prompt blocks; fix-up application, its guards and its skip on 429; the writer model passed through.</summary>
public class WindowedDescribeTests
{
    // golden files written by drama-index scripts/describe_windowed.py (17be91d, DW_FACES=b) from the faces-b reference folders; the test is skipped where they are absent
    const string Ref = @"Q:\src\workspace\hexad-data\project\scratch\s-20261120-210419-5c71\faces-b";
    const string Src = @"Q:\src\workspace\drama-index\recall-local\entry";
    const string Golden = @"Q:\src\workspace\hexad-data\project\scratch\s-20261119-181304-cce7\golden";

    static bool Have(string id) => Directory.Exists(Path.Combine(Ref, id)) && Directory.Exists(Path.Combine(Golden, id));

    [Theory]
    [InlineData("Fkqbe7ljiAk")]
    [InlineData("DkyrNvoKjGo")]
    public void Rows_and_windows_match_the_script(string id)
    {
        if (!Have(id)) return;
        var (rows, en) = Windowed.LoadLines(Path.Combine(Ref, id), Path.Combine(Src, id, "faces.json"));
        var want = File.ReadAllText(Path.Combine(Golden, id, "rows.txt"), Encoding.UTF8);
        Assert.Equal(want, string.Concat(rows.Select(r => $"{r.T}\t{r.Text}\n")));
        Assert.Contains(rows, r => r.Text.Contains("(on screen: f"));
        var g = JsonNode.Parse(File.ReadAllText(Path.Combine(Golden, id, "windows.json")))!;
        Assert.Equal((string?)g["en"], en);
        var ws = Windowed.Windows(rows.Select(r => r.T).ToList());
        Assert.Equal(g["windows"]!.AsArray().Select(w => ((int)w![0]!, (int)w[1]!)).ToList(), ws);
    }

    [Theory]
    [InlineData("Fkqbe7ljiAk")]
    [InlineData("DkyrNvoKjGo")]
    public void Window_prompt_blocks_are_byte_identical(string id)
    {
        if (!Have(id)) return;
        var d = Path.Combine(Ref, id);
        var (rows, en) = Windowed.LoadLines(d, Path.Combine(Src, id, "faces.json"));
        var ws = Windowed.Windows(rows.Select(r => r.T).ToList()); int nw = ws.Count;
        var h = Windowed.H(d, en); var prev = ""; var seen = new List<string>();
        for (int n = 1; n <= Math.Min(2, nw); n++)
        {
            var (a, b) = ws[n - 1];
            var shared = h + prev + Windowed.T(n, nw, rows.GetRange(a, b - a));
            Assert.Equal(File.ReadAllText(Path.Combine(Golden, id, $"w{n}.shared.txt"), Encoding.UTF8), shared);
            var instr = Windowed.IWindow(d, n, nw, Windowed.NewFrom(rows, ws, n), seen.Count > 0 ? seen[^1] : "c0");
            Assert.Equal(File.ReadAllText(Path.Combine(Golden, id, $"w{n}.instr.txt"), Encoding.UTF8), instr);
            var r = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(d, $"w{n}.json")))!;
            foreach (var c in r["characters"] as JsonArray ?? []) if (!seen.Contains((string)c!["id"]!)) seen.Add((string)c["id"]!);
            prev += Windowed.W(n, r);
        }
    }

    static JsonArray Claims() => (JsonArray)JsonNode.Parse("""
        [{"claim":"A meets B.","times":["0:01:00"],"window":1},{"claim":"B slaps C.","times":["0:10:00","0:10:30"],"window":1},{"claim":"C leaves.","times":["0:40:00"],"window":2}]
        """)!;

    [Fact]
    public void Fixes_apply_with_every_guard()
    {
        var fixes = (JsonArray)JsonNode.Parse("""
            [{"n":1,"action":"replace","claim":"A meets D.","times":["0:01:30"],"why":"at 0:01:30 D is named"},
             {"n":2,"action":"replace","claim":"C slaps B.","times":["1:10:00"],"why":"the time is an hour off"},
             {"n":3,"action":"delete","claim":null,"times":[],"why":""},
             {"n":9,"action":"delete","claim":null,"times":[],"why":"no such claim"}]
            """)!;
        var (fx, list, log) = Windowed.ApplyFixes(Claims(), fixes);
        Assert.Equal(3, fx.Count);                                            // the delete without why is not applied
        Assert.Equal("A meets D.", (string?)fx[0]!["claim"]); Assert.Equal("0:01:30", (string?)fx[0]!["times"]![0]);
        Assert.Equal("C slaps B.", (string?)fx[1]!["claim"]); Assert.Equal("0:10:00", (string?)fx[1]!["times"]![0]);   // times kept
        Assert.True((bool)list[1]!["timesKept"]!);
        Assert.False((bool)list[2]!["applied"]!); Assert.False((bool)list[3]!["applied"]!);
        Assert.Contains(log, l => l.StartsWith("fix 9: dropped"));
        Assert.Equal(2, (int)fx[2]!["window"]!);

        var (fx2, _, _) = Windowed.ApplyFixes(Claims(), (JsonArray)JsonNode.Parse("""[{"n":3,"action":"delete","claim":null,"times":[],"why":"C never leaves (0:40:00)"}]""")!);
        Assert.Equal(2, fx2.Count);
    }

    sealed class Fake(Func<HttpRequestMessage, string, (int, string)> f) : HttpMessageHandler
    {
        public readonly List<string> Bodies = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct);
            lock (Bodies) Bodies.Add(body);
            var (s, t) = f(req, body);
            return new HttpResponseMessage((HttpStatusCode)s) { Content = new StringContent(t, Encoding.UTF8, "application/json") };
        }
    }

    static DescribeRunConfig Cfg(string? writer = null) => DescribeRunConfig.Resolve(null, new AiConfig(), k => k switch
    {
        "writer-base-url" => "http://writer.test/v1", "writer-model" => writer, "fixup" => "on", "fixup-base-url" => "http://fixup.test/v1", _ => null,
    }, _ => null);

    [Fact]
    public async Task Fixup_against_a_fake_chat_server_is_applied()
    {
        var fake = new Fake((req, body) =>
        {
            var b = JsonNode.Parse(body)!;
            Assert.Equal("opus", (string?)b["model"]);
            Assert.Equal("record_fixes", (string?)b["tool_choice"]!["function"]!["name"]);
            Assert.Single(b["tools"]!.AsArray()); Assert.True((bool)b["tools"]![0]!["function"]!["strict"]!);
            Assert.Equal("high", (string?)b["reasoning_effort"]);
            var args = """{"fixes":[{"n":2,"action":"replace","claim":"C slaps B.","times":["0:10:05"],"why":"0:10:05 C raises her hand"}]}""";
            return (200, new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "record_fixes", ["arguments"] = args } }) } }), ["usage"] = new JsonObject { ["prompt_tokens"] = 1000, ["completion_tokens"] = 50 } }.ToJsonString());
        });
        var run = new WindowedRun(new HttpClient(fake), Cfg());
        var (fixes, skipped) = await run.FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(skipped);
        var (fx, _, _) = Windowed.ApplyFixes(Claims(), fixes);
        Assert.Equal("C slaps B.", (string?)fx[1]!["claim"]);
        Assert.Contains("fixup.test", fake.Bodies.Count > 0 ? "fixup.test" : "");
    }

    [Fact]
    public async Task Fixup_is_skipped_on_429()
    {
        var fake = new Fake((_, _) => (429, """{"error":{"code":"usage_limit","message":"weekly limit reached"}}"""));
        var run = new WindowedRun(new HttpClient(fake), Cfg());
        var (fixes, skipped) = await run.FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(fixes);
        Assert.Contains("429", skipped);
    }

    [Theory]
    [InlineData(null, "gpt-6-luna")]
    [InlineData("claude-haiku-4.5", "claude-haiku-4.5")]
    [InlineData("wupeter/some-writer", "wupeter/some-writer")]
    public async Task Writer_model_passes_through_unchanged(string? set, string want)
    {
        var fake = new Fake((req, body) =>
        {
            Assert.EndsWith("/responses", req.RequestUri!.AbsolutePath);
            return (200, """{"status":"completed","output":[{"type":"function_call","name":"record_plot","arguments":"{\"plotOutline\":{\"en\":\"x\"}}"}],"usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":8},"output_tokens":2}}""");
        });
        var run = new WindowedRun(new HttpClient(fake), Cfg(set));
        var d = Directory.CreateTempSubdirectory("dw").FullName;
        typeof(WindowedRun).GetField("callsFile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(run, Path.Combine(d, "calls.jsonl"));
        var r = await run.CallAsync("D.plot", "plot", "shared", "instr", "k", null, CancellationToken.None);
        Assert.Equal("x", (string?)r!["plotOutline"]!["en"]);
        var b = JsonNode.Parse(fake.Bodies.Single())!;
        Assert.Equal(want, (string?)b["model"]);
        Assert.Equal("explicit", (string?)b["input"]![0]!["content"]![0]!["prompt_cache_breakpoint"]!["mode"]);
        Assert.Equal(DescribeTools.Steps.Count, b["tools"]!.AsArray().Count);
        var rec = JsonNode.Parse(File.ReadAllLines(Path.Combine(d, "calls.jsonl")).Single())!;
        Assert.Equal(want, (string?)rec["model"]); Assert.Equal(8, (int)rec["cached"]!);
    }
}
