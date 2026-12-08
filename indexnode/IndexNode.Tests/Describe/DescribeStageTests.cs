using System.Net;
using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>0.13.170: the describe stage's settings and guards: claude-serve parallel order, rules source order (and failing at start), the 429 hold, the fix-up backlog cap, the entry write's op count, the stage version.</summary>
public class DescribeStageTests
{
    static string G(string n) => Path.Combine(AppContext.BaseDirectory, "Describe", "golden", n);

    [Fact]
    public void ClaudeServeParallel_FlagThenEnvThenConfigThenOne()
    {
        Assert.Equal(4, IndexNode.Claude.ClaudeServeCommand.Parallel("4", "2", 3));
        Assert.Equal(2, IndexNode.Claude.ClaudeServeCommand.Parallel(null, "2", 3));
        Assert.Equal(3, IndexNode.Claude.ClaudeServeCommand.Parallel(null, null, 3));
        Assert.Equal(1, IndexNode.Claude.ClaudeServeCommand.Parallel(null, "", null));
        Assert.Throws<ArgumentException>(() => IndexNode.Claude.ClaudeServeCommand.Parallel("0", null, null));
    }

    [Fact]
    public async Task Rules_LocalFileWins_StoreReadOnce_NoneFailsAtStart()
    {
        var store = new FakeStore(); var paths = new Paths("index/");
        var local = await DescribeStage.LoadRulesAsync(new DescribeRunConfig { RulesFile = G("rules.json") }, store, paths, default);
        Assert.Matches("^[0-9a-f]{12}$", local.Hash);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => DescribeStage.LoadRulesAsync(new DescribeRunConfig { RulesFile = G("nope.json") }, store, paths, default));
        Assert.Contains("does not exist", missing.Message);
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => DescribeStage.LoadRulesAsync(new DescribeRunConfig(), store, paths, default));
        Assert.Contains("no rules", none.Message);
        await store.PutAsync("index/" + DescribeRules.StorePath, File.ReadAllBytes(G("rules.json")), null, null, false, default);
        var fromStore = await DescribeStage.LoadRulesAsync(new DescribeRunConfig(), store, paths, default);
        Assert.Equal(local.Hash, fromStore.Hash);
    }

    [Fact]
    public void RulesSetting_FlagThenEnvThenConfig()
    {
        var ai = new AiConfig();
        string? Env(string k) => k == "INDEXNODE_DESCRIBE_RULES" ? "env.json" : null;
        Assert.Equal("flag.json", DescribeRunConfig.Resolve(new DescribeRunConfig { RulesFile = "file.json" }, ai, k => k == "rules" ? "flag.json" : null, Env).RulesFile);
        Assert.Equal("env.json", DescribeRunConfig.Resolve(new DescribeRunConfig { RulesFile = "file.json" }, ai, _ => null, Env).RulesFile);
        Assert.Equal("file.json", DescribeRunConfig.Resolve(new DescribeRunConfig { RulesFile = "file.json" }, ai, _ => null, _ => null).RulesFile);
    }

    sealed class Answer(HttpStatusCode code, string? retryAfter) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls++;
            var m = new HttpResponseMessage(code) { Content = new StringContent("{\"error\":{\"code\":\"limit\",\"message\":\"usage limit\"}}") };
            if (retryAfter != null) m.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return Task.FromResult(m);
        }
    }

    static DescribeRunConfig FixCfg() => new() { Fixup = true, FixupBaseUrl = "http://127.0.0.1:1/v1", FixupModel = "opus" };

    [Fact]
    public async Task Fixup429_WithRetryAfter_HoldsForThatLong()
    {
        var h = new Answer((HttpStatusCode)429, "120");
        var run = new WindowedRun(new HttpClient(h), FixCfg(), delay: (_, _) => Task.CompletedTask);
        var (fixes, why, _) = await run.FixupCallAsync("p", default);
        Assert.Null(fixes); Assert.StartsWith("usage limit", why);
        Assert.NotNull(run.LimitHold);
        Assert.InRange(run.LimitHold!.Value.TotalSeconds, 110, 121);
    }

    [Fact]
    public async Task Fixup429_WithoutRetryAfter_HoldsFifteenMinutes_OtherFailuresDoNotHold()
    {
        var run = new WindowedRun(new HttpClient(new Answer((HttpStatusCode)429, null)), FixCfg(), delay: (_, _) => Task.CompletedTask);
        await run.FixupCallAsync("p", default);
        Assert.Equal(TimeSpan.FromMinutes(15), run.LimitHold);
        var run2 = new WindowedRun(new HttpClient(new Answer(HttpStatusCode.BadRequest, null)), FixCfg(), delay: (_, _) => Task.CompletedTask);
        var (f2, why2, _) = await run2.FixupCallAsync("p", default);
        Assert.Null(f2); Assert.NotNull(why2); Assert.Null(run2.LimitHold);
    }

    [Fact]
    public void Cap_TwentyWaiting_StopsNewUploads_HeldOnesStillResume()
    {
        DescribeStage.ResetCounters();
        try
        {
            var st = new DescribeStage(new HttpClient(), new DescribeRunConfig(), DescribeRules.Load(G("rules.json")), Path.GetTempPath());
            for (int i = 0; i < 19; i++) DescribeStage.Hold("u" + i, DateTime.UtcNow.AddMinutes(15));
            Assert.True(st.MayStart("new"));
            DescribeStage.Hold("u19", DateTime.UtcNow.AddMinutes(15));
            Assert.Equal(20, DescribeStage.Backlog);
            Assert.False(st.MayStart("new"));
            Assert.True(st.MayStart("u3"));
            Assert.True(new DescribeStage(new HttpClient(), new DescribeRunConfig { FixupBacklog = 25 }, DescribeRules.Load(G("rules.json")), Path.GetTempPath()).MayStart("new"));
        }
        finally { DescribeStage.ResetCounters(); }
    }

    [Fact]
    public async Task EntryWrite_CountsEveryRequest()
    {
        var store = new FakeStore(); var table = new FakeMediaTable(); var paths = new Paths("index/");
        var blobs = new Dictionary<string, byte[]> { ["entry/a.json"] = [1], ["entry/b.json"] = [2], ["entry/c.txt"] = [3] };
        var plan = new Entry.PlanV3(new Entry.Plan("u1", new JsonObject { ["entryVersion"] = 3 }, blobs, []), "u1", new JsonObject { ["describedUpload"] = "u1" }, ["cast/portrait_1.jpg"]);
        int before = table.Requests;
        var ops = await Entry.WriteV3CountedAsync(store, paths, table, plan, default);
        Assert.Equal(new Entry.WriteOps(3, 1, 1, 0), ops);
        Assert.Equal(5, ops.Total);
        Assert.Equal(2, table.Requests - before);
        Assert.Equal(3, store.Names("index/").Count(n => n.Contains("/entry/")));
    }

    [Fact]
    public async Task Gather_MissingUpload_FailsClearly_AndWritesNothingToTheStore()
    {
        var store = new FakeStore(); var paths = new Paths("index/");
        var dir = Directory.CreateTempSubdirectory("gather").FullName;
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DescribeGather.RunAsync(store, paths, "nope1", dir, DescribeRules.Load(G("rules.json")), default));
        Assert.Contains("no upload nope1", e.Message);
        Assert.Empty(store.Names(""));
    }

    [Fact]
    public void Gather_StepPrompts_CarryTheRulesFilesTagsTask()
    {
        var dir = Directory.CreateTempSubdirectory("gatherp").FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), """{"youtube":{"title":"T1","description":"D1"}}""");
        var r = DescribeRules.Load(G("rules.json"));
        DescribeGather.WriteStepPrompts(dir, r);
        Assert.Contains("T1", File.ReadAllText(Path.Combine(dir, Summary.Folder, "description.prompt.md")));
        Assert.True(File.Exists(Path.Combine(dir, Summary.Folder, "plot.prompt.md")));
        Assert.True(File.Exists(Path.Combine(dir, Cast.Folder, "prompt.md")));
        Assert.Contains("# K. Tag rules", Windowed.K(dir));
    }

    [Fact]
    public void StageVersion_DescribeIsVersionedLikeActors()
    {
        Assert.Contains("describe", StepVersions.Stages);
        Assert.Contains("actors", StepVersions.Stages);
        Assert.Equal(2, StepVersions.DescribeWindowed);
        Assert.True(StageDeps.IsDerived("describe"));
    }
}
