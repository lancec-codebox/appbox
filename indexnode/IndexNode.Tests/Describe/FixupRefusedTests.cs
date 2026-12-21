using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>0.13.204 (owner, standing: never refuse an entry): when EVERY reviewer endpoint answers the fix-up with the content-filter 400, the entry is still written, unfixed, with a fixup-refused problem record; the claim is done. Shape of the live case GUPddwegtz0 (both endpoints 400 on 0.13.202).</summary>
[Collection("FoundryAuth")]
public class FixupRefusedTests
{
    sealed class Fake(Func<HttpRequestMessage, string, (int, string)> f) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct); Interlocked.Increment(ref Calls);
            var (s, t) = f(req, body);
            return new HttpResponseMessage((HttpStatusCode)s) { Content = new StringContent(t, Encoding.UTF8, "application/json") };
        }
    }

    const string Filtered400 = """{"error":{"message":"The response was filtered due to the prompt triggering Azure OpenAI's content management policy. Please modify your prompt and retry.","code":"content_filter","status":400}}""";
    static string FixesAnswer(string args) => new JsonObject { ["output"] = new JsonArray(new JsonObject { ["type"] = "function_call", ["name"] = "record_fixes", ["arguments"] = args }), ["usage"] = new JsonObject { ["input_tokens"] = 1200, ["output_tokens"] = 90 } }.ToJsonString();
    const string OneFix = """{"fixes":[{"n":1,"action":"replace","claim":"C slaps B.","times":["0:10:05"],"why":"0:10:05"}],"roster":[]}""";
    static DescribeRunConfig Cfg() => DescribeRunConfig.Resolve(null, new AiConfig(), k => k == "fixup" ? "on" : null, _ => null);
    static DescribeRunConfig WupCfg() { var c = Cfg(); c.FixupEndpoints = [new() { Name = "wupeter3", BaseUrl = FoundryAuth.DefaultBaseUrl, Model = "gpt-6.2-sol-1", Protocol = AiConfig.ApiResponses, Credential = "entra" }, .. ReviewerEndpoints.Default()]; return c; }

    [Fact]
    public async Task Every_endpoint_answering_the_filter_400_is_a_refusal_naming_each_endpoint_and_the_message()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        try
        {
            var wup = new Fake((_, _) => (400, Filtered400)); var cop = new Fake((_, _) => (400, Filtered400));
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(cop) };
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(fixes); Assert.NotNull(skipped);
            Assert.NotNull(run.FilterRefusal); Assert.Equal(2, run.FilterRefusal!.Count);
            Assert.Contains(run.FilterRefusal, x => x.StartsWith("wupeter3") && x.Contains("The response was filtered"));
            Assert.Contains(run.FilterRefusal, x => x.StartsWith("copilot") && x.Contains("content management policy"));
            Assert.Equal(1, wup.Calls); Assert.Equal(1, cop.Calls);   // a 400 on the prompt is not asked again
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

    [Fact]
    public async Task One_endpoint_filtering_and_the_other_answering_is_fixed_up_as_before()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        try
        {
            var wup = new Fake((_, _) => (400, Filtered400)); var cop = new Fake((_, _) => (200, FixesAnswer(OneFix)));
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(cop) };
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(skipped); Assert.Single(fixes!); Assert.Null(run.FilterRefusal);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

    [Fact]
    public async Task An_ordinary_parse_failure_or_a_cut_is_not_a_refusal()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        try
        {
            string Cut(string reason) => new JsonObject { ["status"] = "incomplete", ["incomplete_details"] = new JsonObject { ["reason"] = reason }, ["output"] = new JsonArray(new JsonObject { ["type"] = "function_call", ["name"] = "record_fixes", ["arguments"] = "{\"fixes\":[{\"n\":1" }) }.ToJsonString();
            var wup = new Fake((_, _) => (200, Cut("content_filter"))); var cop = new Fake((_, _) => (200, FixesAnswer("not json")));
            var run = new WindowedRun(new HttpClient(wup), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(cop) };
            var (fixes, skipped, _) = await run.FixupCallAsync("prompt", CancellationToken.None);
            Assert.Null(fixes); Assert.NotNull(skipped); Assert.Null(run.FilterRefusal);   // today's behaviour: a skipped fix-up (Transient in the stage)
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }

    [Fact]
    public async Task A_run_whose_every_endpoint_filtered_the_fixup_is_still_written_and_the_claim_is_done_and_counted()
    {
        DescribeStage.ResetCounters();
        try
        {
            var (s, t) = await DescribeWriteTests.Env(); var template = DescribeWriteTests.RunDir();
            var st = DescribeWriteTests.Stage((id, src, run, from, _) =>
            {
                Directory.CreateDirectory(src); Directory.CreateDirectory(run);
                foreach (var f in Directory.GetFiles(template)) File.Copy(f, Path.Combine(run, Path.GetFileName(f)), true);
                File.Move(Path.Combine(run, "claims.fixed.json"), Path.Combine(run, "claims.windowed.json")); File.Delete(Path.Combine(run, "roster.fixed.json"));   // the fix-up never ran: only the writer's files
                var res = JsonNode.Parse(File.ReadAllText(Path.Combine(run, "result.json")))!.AsObject();
                res["fixedUp"] = false; res["fixup"] = "refused: every reviewer endpoint answered the content filter (HTTP 400)";
                res["fixupRefused"] = new JsonObject { ["endpoints"] = new JsonArray("wupeter3 https://w.test/v1", "copilot https://c.test"), ["message"] = "wupeter3: The response was filtered | copilot: The response was filtered" };
                File.WriteAllText(Path.Combine(run, "result.json"), res.ToJsonString());
                return Task.FromResult(res);
            });
            var ctx = DescribeWriteTests.Ctx(s, "u2"); await st.RunAsync(ctx);   // no exception: not Transient
            Assert.Equal(StepVersions.DescribeWindowed, ctx.StepVersion); Assert.Null(ctx.NextDue);   // done, not due again
            Assert.Equal(1, DescribeStage.Written); Assert.Equal(1, DescribeStage.FixupRefused); Assert.Equal(1, DescribeStage.NotFixedUp);
            Assert.Contains("1 fix-up refused by every endpoint", DescribeStage.ProblemSummary);
            Assert.Contains(s.Names("index/"), n => n.Contains("/entry/") || n.Contains("entry"));
        }
        finally { DescribeStage.ResetCounters(); }
    }

    [Fact]
    public async Task A_refused_fixup_gets_a_fixup_refused_problem_row_in_the_run_record()
    {
        FoundryAuth.Reset(); FoundryAuth.Source = _ => ValueTask.FromResult(new Azure.Core.AccessToken("entra-tok", DateTimeOffset.UtcNow.AddHours(1))); ReviewerEndpoints.ReadKeyFile = _ => "k";
        try
        {
            var dir = Directory.CreateTempSubdirectory("fr").FullName;
            foreach (var f in Directory.GetFiles(DescribeWriteTests.RunDir())) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
            var res = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "result.json")))!.AsObject();
            res["fixedUp"] = false; res["fixup"] = "refused: every reviewer endpoint answered the content filter (HTTP 400)";
            res["fixupRefused"] = new JsonObject { ["endpoints"] = new JsonArray("wupeter3 https://w.test/v1", "copilot https://c.test"), ["message"] = "wupeter3: The response was filtered | copilot: The response was filtered" };
            var bad = new Fake((_, _) => (400, Filtered400));
            var run = new WindowedRun(new HttpClient(bad), WupCfg()) { Env = _ => "k", CopilotHttp = new HttpClient(bad) };
            await run.ProblemsAsync("u1", dir, res, CancellationToken.None);
            var rec = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, DescribeProblems.File)))!;
            var row = rec["problems"]!.AsArray().OfType<JsonObject>().Single(r => (string?)r["source"] == "fixup-refused");
            Assert.Contains("wupeter3", (string?)row["what"]); Assert.Contains("The response was filtered", (string?)row["what"]); Assert.Equal("open", (string?)row["status"]);
            Assert.True((int?)res["problems"]!["found"] >= 1);
        }
        finally { FoundryAuth.Source = null; FoundryAuth.Reset(); ReviewerEndpoints.ReadKeyFile = null; }
    }
}
