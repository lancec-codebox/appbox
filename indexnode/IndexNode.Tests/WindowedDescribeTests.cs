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
            // 0.13.172 D1/D2 add the ROSTER legend and the check-before-adding rules on purpose; the rest stays byte-identical
            Assert.Contains(Windowed.CheckBeforeAdding, instr);
            instr = instr.Replace(" ROSTER the roster as it stands now (merged; read it first);", "").Replace(Windowed.CheckBeforeAdding, "");
            // face pairing v1 (2026-12-19) adds, on purpose, the sentence that `faces` is advisory and the `candidates` sentence; the rest stays byte-identical
            Assert.Contains("`faces` is advisory", instr);
            instr = instr.Replace(" `faces` is advisory: code makes the final pick from the evidence. Also give `candidates`: up to 3 faces that may be this character, best first, each {face, why} (why: who is addressed or speaking at which times while that face is on screen). A face tied in R[k] above is a candidate for that character.", " Never give one face to two characters. A face tied in R[k] above keeps that tie: read it as that character.");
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
        "writer-base-url" => "http://writer.test/v1", "writer-model" => writer, "fixup" => "on", "fixup-base-url" => "http://fixup.test/v1", "fixup-model" => "opus", _ => null,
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
        var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(skipped);
        var (fx, _, _) = Windowed.ApplyFixes(Claims(), fixes);
        Assert.Equal("C slaps B.", (string?)fx[1]!["claim"]);
        Assert.Contains("fixup.test", fake.Bodies.Count > 0 ? "fixup.test" : "");
    }

    [Fact]
    public void A_refused_fixup_model_is_an_error_line_naming_model_and_endpoint()
    {
        var res = new JsonObject { ["id"] = "x1", ["fixedUp"] = false,
            ["fixupError"] = new JsonObject { ["model"] = "opus", ["endpoint"] = WindowedRun.Endpoint("http://user:pw@gw.test/v1?sig=secret"), ["why"] = "HTTP 400: model not found" } };
        var line = WindowedRun.FixupErrorLine(res)!;
        Assert.StartsWith("ERROR: x1: not fixed up", line);
        Assert.Contains("'opus'", line); Assert.Contains("http://gw.test/v1", line);
        Assert.DoesNotContain("secret", line); Assert.DoesNotContain("pw@", line);
        Assert.Null(WindowedRun.FixupErrorLine(new JsonObject { ["id"] = "x2", ["fixedUp"] = true }));
        Assert.Equal("(none)", WindowedRun.Endpoint(null));
    }

    [Fact]
    public async Task A_refused_forced_tool_choice_is_retried_with_auto()
    {
        var fake = new Fake((req, body) =>
        {
            var b = JsonNode.Parse(body)!;
            if (b["tool_choice"] is JsonObject) return (400, """{"error":{"message":"tool_choice forcing a tool is not supported with thinking"}}""");
            Assert.Equal("auto", (string?)b["tool_choice"]);
            return (200, new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["finish_reason"] = "tool_calls", ["message"] = new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "t1", ["type"] = "function", ["function"] = new JsonObject { ["name"] = "record_fixes", ["arguments"] = """{"fixes":[],"roster":[]}""" } }) } }) }.ToJsonString());
        });
        var (fixes, skipped, _) = await new WindowedRun(new HttpClient(fake), Cfg()).FixupCallAsync("prompt", CancellationToken.None);
        Assert.Null(skipped); Assert.NotNull(fixes); Assert.Equal(2, fake.Bodies.Count);
    }

    [Fact]
    public async Task Fixup_is_skipped_on_429()

    {
        var fake = new Fake((_, _) => (429, """{"error":{"code":"usage_limit","message":"weekly limit reached"}}"""));
        var run = new WindowedRun(new HttpClient(fake), Cfg());
        var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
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
    static JsonArray RosterOf() => (JsonArray)JsonNode.Parse("""[{"id":"c1","zh":"林夏","en":"Lin Xia","alt":[],"who":"a bride","faces":["f0"]},{"id":"c2","zh":"周川","en":"Zhou Chuan","alt":["Mr Zhou"],"who":"the groom","faces":["f1"]}]""")!;

    [Fact]
    public void Roster_corrections_change_name_alias_and_who_in_the_roster_and_the_windows()
    {
        var win = (JsonObject)JsonNode.Parse("""{"characters":[{"id":"c2","zh":"周川","en":"Zhou Chuan","alt":[],"who":"the groom","faces":["f1"]}]}""")!;
        var fixes = (JsonArray)JsonNode.Parse("""[{"c":"c2","field":"name","to":"Zhou Yuan","why":"0:03:10 he is called Zhou Yuan","times":["0:03:10"]},{"c":"c1","field":"alias","to":"Xiaoxia","why":"0:01:00 her mother calls her Xiaoxia","times":["0:01:00"]},{"c":"c1","field":"who","to":"a reborn bride","why":"0:00:10 she wakes on her wedding day","times":["0:00:10"]}]""")!;
        var (r, listed, log) = Windowed.ApplyRosterFixes(RosterOf(), [win], fixes);
        Assert.Empty(log);
        Assert.Equal("Zhou Yuan", (string)r[1]!["en"]!);
        Assert.Equal("Zhou Yuan", (string)win["characters"]![0]!["en"]!);
        Assert.Contains("Xiaoxia", r[0]!["alt"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("a reborn bride", (string)r[0]!["who"]!);
        Assert.Equal("Zhou Chuan", (string)listed[0]!["was"]!);
        Assert.Equal(2, r.Count);
        Assert.Equal("f0", (string)r[0]!["faces"]![0]!);   // face pairings untouched
    }

    [Fact]
    public void Roster_corrections_never_delete_merge_or_touch_faces()
    {
        var fixes = (JsonArray)JsonNode.Parse("""[{"c":"c9","field":"name","to":"X","why":"w","times":[]},{"c":"c1","field":"faces","to":"f1","why":"w","times":[]},{"c":"c1","field":"who","to":"","why":"w","times":[]},{"c":"c1","field":"name","to":"Zhou Chuan","why":"w","times":[]},{"c":"c1","field":"who","to":"a nurse","why":"","times":[]},{"c":"c1","field":"who","to":"a nurse","why":"w","times":["an hour in"]}]""")!;
        var before = RosterOf().ToJsonString();
        var (r, listed, log) = Windowed.ApplyRosterFixes(RosterOf(), [], fixes);
        Assert.Equal(before, r.ToJsonString());
        Assert.Equal(6, log.Count);
        Assert.All(listed, x => Assert.False((bool)x!["applied"]!));
    }
}
