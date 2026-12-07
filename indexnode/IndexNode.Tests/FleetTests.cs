using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.158: fleet control's state machine: run / drain / abort, a drain that completes into stopped, the env's GPU quota, a version change, and dry mode calling nothing.</summary>
public class FleetTests
{
    static readonly Paths P = new("index/");

    sealed class FakeArm : IFleetArm
    {
        public readonly Dictionary<string, (string Env, string? Version, List<ArmRevision> Revs)> Apps = new();
        public readonly List<string> Calls = new();
        public bool Forbid;
        public void Add(string app, string env, bool active, string? version = "latest") => Apps[app] = (env, version, [new ArmRevision(app + "--r1", active, active ? 1 : 0, active ? "Running" : "Stopped", "2026-12-01T00:00:00Z")]);
        void Call(string c) { if (Forbid) throw new InvalidOperationException("dry mode made an outside call: " + c); Calls.Add(c); }
        public Task<ArmApp> GetAppAsync(string app, CancellationToken ct) { Call("get " + app); var a = Apps[app]; return Task.FromResult(new ArmApp(app, a.Env, a.Revs.Last().Name, a.Version, a.Revs.ToList())); }
        public Task<string> ActivateAsync(string app, string revision, CancellationToken ct) { Call("activate " + revision); Set(app, revision, true); return Task.FromResult("activated"); }
        public Task<string> DeactivateAsync(string app, string revision, CancellationToken ct) { Call("deactivate " + revision); Set(app, revision, false); return Task.FromResult("deactivated"); }
        public Task<string> SetVersionAsync(string app, string version, string breakerJson, CancellationToken ct)
        {
            Call($"version {app} {version}"); var a = Apps[app];
            a.Revs.Add(new ArmRevision(app + "--r" + (a.Revs.Count + 1), true, 1, "Running", "2026-12-06T00:00:00Z")); Apps[app] = (a.Env, version, a.Revs); return Task.FromResult("ok");
        }
        void Set(string app, string rev, bool on) { var a = Apps[app]; var i = a.Revs.FindIndex(r => r.Name == rev); a.Revs[i] = a.Revs[i] with { Active = on }; }
    }

    static async Task<(FakeStore Store, FakeArm Arm, FleetController F)> Make(bool dry = false, int quota = 5)
    {
        var store = new FakeStore(); var arm = new FakeArm();
        for (int i = 1; i <= 8; i++) arm.Add($"ddindex-t4-{i}", i <= 4 ? "ddindex-gpu-env" : "ddindex-gpu-env2", false);
        var f = new FleetController(store, P, arm, null);
        await f.SetSettingsAsync(new JsonObject { ["dry"] = dry, ["defaultEnvQuota"] = quota }, "test", default);
        return (store, arm, f);
    }

    static async Task<ControlFile> Control(FakeStore s) => ControlFile.Parse((await s.GetAsync(P.Control, default))?.Data);

    static Task Heartbeat(FakeStore s, string name, string state, int jobs, DateTimeOffset at) =>
        s.PutAsync(P.Node(name + "-a1b2c3"), new NodeInfo { NodeId = name + "-a1b2c3", Name = name, State = state, Version = "0.13.158", LastSeen = Protocol.Utc(at),
            Running = Enumerable.Range(0, jobs).Select(i => new RunningJob { JobId = "j" + i, Stage = "process", Step = "group" }).ToList() }.ToBytes(), null, null, false, default);

    [Fact]
    public async Task DryModeCallsNothingAndKeepsTheIntent()
    {
        var (store, arm, f) = await Make(dry: true); arm.Forbid = true;
        var r = await f.ActAsync(["ddindex-t4-1"], "run", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal("run", (await f.ReadAsync(default)).Nodes["t4-1"].Want);
        r = await f.ActAsync(["ddindex-t4-1"], "abort", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Empty(arm.Calls);
        var log = await f.ReadLogAsync(1, 100, default);
        Assert.Contains(log, e => e.Dry && e.Node == "t4-1" && e.Action == "run");
        Assert.Equal("stop", (await Control(store)).NodeMode("t4-1-a1b2c3", "t4-1"));
    }

    [Fact]
    public async Task RunActivatesTheRevisionAndClearsTheNodeMode()
    {
        var (store, arm, f) = await Make();
        await ControlWatcher.SetNodeModeAsync(store, P, ["t4-2"], "stop", "test", default);
        var r = await f.ActAsync(["ddindex-t4-2"], "run", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Contains("activate ddindex-t4-2--r1", arm.Calls);
        Assert.Null((await Control(store)).NodeMode(null, "t4-2"));
        var (_, rows) = await f.ListAsync(default);
        Assert.Equal("starting", rows.Single(x => x.Name == "t4-2").State);   // active, the node not seen since
        await Heartbeat(store, "t4-2", "working", 1, DateTimeOffset.UtcNow.AddSeconds(5));
        (_, rows) = await f.ListAsync(default);
        Assert.Equal("running", rows.Single(x => x.Name == "t4-2").State);
        // a second Run on a running app calls nothing new
        int n = arm.Calls.Count(c => c.StartsWith("activate", StringComparison.Ordinal));
        await f.ActAsync(["ddindex-t4-2"], "run", "test", default);
        Assert.Equal(n, arm.Calls.Count(c => c.StartsWith("activate", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheEnvQuotaIsRespected()
    {
        var (_, arm, f) = await Make(quota: 2);
        arm.Add("ddindex-t4-1", "ddindex-gpu-env", true); arm.Add("ddindex-t4-3", "ddindex-gpu-env", true);
        var r = await f.ActAsync(["ddindex-t4-2", "ddindex-t4-5"], "run", "test", default);
        Assert.False(r[0].Ok); Assert.Contains("2 of 2", r[0].Message);
        Assert.DoesNotContain("activate ddindex-t4-2--r1", arm.Calls);
        Assert.True(r[1].Ok, r[1].Message);   // the other environment has room
        Assert.Contains("activate ddindex-t4-5--r1", arm.Calls);
    }

    [Fact]
    public async Task AVersionChangeTurnsTheOldRevisionOffFirst()
    {
        var (_, arm, f) = await Make();
        arm.Add("ddindex-t4-1", "ddindex-gpu-env", true, "0.13.150");
        await f.SetSettingsAsync(new JsonObject { ["version"] = "0.13.158" }, "test", default);
        var r = await f.ActAsync(["ddindex-t4-1"], "run", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        int off = arm.Calls.IndexOf("deactivate ddindex-t4-1--r1"), make = arm.Calls.IndexOf("version ddindex-t4-1 0.13.158");
        Assert.True(off >= 0 && make > off, string.Join("; ", arm.Calls));
        Assert.Single(arm.Apps["ddindex-t4-1"].Revs, x => x.Active);
    }

    [Fact]
    public async Task DrainCompletesIntoStoppedWhenTheNodeHoldsNothing()
    {
        var (store, arm, f) = await Make();
        await f.ActAsync(["ddindex-t4-3"], "run", "test", default);
        var r = await f.ActAsync(["ddindex-t4-3"], "drain", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal(Level.Drain, (await Control(store)).Effective("process", "t4-3-a1b2c3", "t4-3"));
        Assert.Equal(Level.Run, (await Control(store)).Effective("process", "t4-4-a1b2c3", "t4-4"));   // the others go on
        // still working: nothing happens
        await Heartbeat(store, "t4-3", "draining", 2, DateTimeOffset.UtcNow.AddSeconds(5));
        Assert.Equal(0, await f.TickAsync(default));
        Assert.Single(arm.Apps["ddindex-t4-3"].Revs, x => x.Active);
        var (_, rows) = await f.ListAsync(default);
        Assert.Equal("draining", rows.Single(x => x.Name == "t4-3").State);
        // its last upload is done: the server turns it off
        await Heartbeat(store, "t4-3", "draining", 0, DateTimeOffset.UtcNow.AddSeconds(10));
        Assert.Equal(1, await f.TickAsync(default));
        Assert.DoesNotContain(arm.Apps["ddindex-t4-3"].Revs, x => x.Active);
        Assert.Equal("stopped", (await f.ReadAsync(default)).Nodes["t4-3"].Want);
        (_, rows) = await f.ListAsync(default);
        Assert.Equal("stopped", rows.Single(x => x.Name == "t4-3").State);
        Assert.Contains(await f.ReadLogAsync(1, 100, default), e => e.Action == "drained" && e.Node == "t4-3");
    }

    [Fact]
    public async Task AnIdleRecordFromBeforeTheDrainDoesNotCount()
    {
        var (store, arm, f) = await Make();
        await f.ActAsync(["ddindex-t4-4"], "run", "test", default);
        await Heartbeat(store, "t4-4", "idle", 0, DateTimeOffset.UtcNow.AddMinutes(-1));   // written before the drain
        await f.ActAsync(["ddindex-t4-4"], "drain", "test", default);
        Assert.Equal(0, await f.TickAsync(default));
        Assert.Single(arm.Apps["ddindex-t4-4"].Revs, x => x.Active);
    }

    [Fact]
    public async Task AbortStopsAtOnce()
    {
        var (store, arm, f) = await Make();
        await f.ActAsync(["ddindex-t4-6"], "run", "test", default);
        await Heartbeat(store, "t4-6", "working", 3, DateTimeOffset.UtcNow.AddSeconds(5));
        var r = await f.ActAsync(["ddindex-t4-6"], "abort", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.DoesNotContain(arm.Apps["ddindex-t4-6"].Revs, x => x.Active);
        Assert.Equal(Level.Stop, (await Control(store)).Effective("download", "t4-6-a1b2c3", null));
    }

    [Fact]
    public async Task UnknownNodesAreRefused()
    {
        var (_, _, f) = await Make();
        var r = await f.ActAsync(["somebody-else"], "run", "test", default);
        Assert.False(r[0].Ok);
        await Assert.ThrowsAsync<ArgumentException>(() => f.ActAsync(["ddindex-t4-1"], "explode", "test", default));
    }

    [Fact]
    public void NodeModeMatchesIdNameAndPrefix()
    {
        var c = new ControlFile { Nodes = new() { ["ddindex-t4-*"] = new NodeLimits { Mode = "drain" }, ["ddindex-t4-2"] = new NodeLimits { Mode = "stop" }, ["dl-7-1"] = new NodeLimits { Budget = 3 } } };
        Assert.Equal(Level.Drain, c.Effective("process", "ddindex-t4-1-abcdef", "ddindex-t4-1"));
        Assert.Equal(Level.Stop, c.Effective("process", null, "ddindex-t4-2"));
        Assert.Equal(Level.Run, c.Effective("download", "dl-7-1-abcdef", "dl-7-1"));   // budget only, no mode
        Assert.Equal(Level.Run, c.Effective("download"));
        Assert.Equal("ddindex-t4-1", Fleet.NameOfId("ddindex-t4-1-0a9f3c"));
        Assert.Equal("plain", Fleet.NameOfId("plain"));
    }

    [Fact]
    public void StateFollowsTheHeartbeat()
    {
        var fc = new FleetController(new FakeStore(), new Paths("index/"), null, null);
        var now = DateTimeOffset.UtcNow; fc.Now = () => now;
        var live = new NodeInfo { NodeId = "t4-2-a1b2c3", Name = "t4-2", State = "busy", LastSeen = Protocol.Utc(now.AddSeconds(-5)), Running = [new RunningJob { JobId = "abcdefgh", Stage = "process" }] };
        Assert.Equal("running", fc.T4State(null, false, live));
        Assert.Equal("started outside the fleet (reporting)", fc.Disagreement(null, "running", live));
        var stopped = new FleetIntent { Want = "stopped", Since = Protocol.Utc(now.AddMinutes(-1)) };
        Assert.Equal("running", fc.T4State(stopped, false, live));
        Assert.Equal("stopped by fleet but still reporting", fc.Disagreement(stopped, "running", live));
        Assert.Equal("draining", fc.T4State(null, true, new NodeInfo { NodeId = "t4-2-a1b2c3", Name = "t4-2", State = "draining", Control = "drain", LastSeen = Protocol.Utc(now) }));
        Assert.Equal("stopped", fc.T4State(stopped, false, null));
        Assert.Null(fc.Disagreement(stopped, "stopped", null));
    }

    [Fact]
    public void NewRevisionKeepsSecretRefsAndPassesTheBreaker()
    {
        var app = System.Text.Json.Nodes.JsonNode.Parse("""{"properties":{"configuration":{"secrets":[{"name":"sas"},{"name":"mediatable"}]},"template":{"containers":[{"name":"t4","env":[{"name":"INDEXNODE_SAS_URL","secretRef":"sas"},{"name":"INDEXNODE_MEDIA_TABLE_SAS_URL","secretRef":"mediatable"},{"name":"HOME","value":"/tmp/home"}]}]}}}""")!;
        var t = FleetArm.WithVersion(app, "0.13.158", DateTimeOffset.UtcNow, new FleetSettings().T4Breaker.ToJsonString());
        var env = t["containers"]![0]!["env"]!.AsArray();
        Assert.Equal("sas", (string?)env.First(e => (string?)e!["name"] == "INDEXNODE_SAS_URL")!["secretRef"]);
        Assert.Equal("mediatable", (string?)env.First(e => (string?)e!["name"] == "INDEXNODE_MEDIA_TABLE_SAS_URL")!["secretRef"]);
        Assert.Null(env.First(e => (string?)e!["name"] == "INDEXNODE_SAS_URL")!["value"]);
        Assert.Contains("\"process:sscd\":60", (string?)env.First(e => (string?)e!["name"] == "INDEXNODE_BREAKER_JSON")!["value"]);
        Assert.Null(t["configuration"]);   // only the template is sent: the app's secrets stay as they are
        Assert.Equal("t4-3", new FleetSettings().Apps[2].NodeName);
    }

    [Fact]
    public void WithVersionSetsTheEnvAndANewSuffix()
    {
        var app = JsonNode.Parse("""{"properties":{"template":{"containers":[{"name":"t4","env":[{"name":"A","value":"1"},{"name":"INDEXNODE_VERSION","value":"0.13.150"}]}],"revisionSuffix":"old"}}}""")!;
        var t = FleetArm.WithVersion(app, "0.13.158", new DateTimeOffset(2026, 12, 6, 13, 5, 0, TimeSpan.Zero));
        Assert.Equal("0.13.158", t["containers"]![0]!["env"]!.AsArray().Single(e => e!["name"]!.GetValue<string>() == "INDEXNODE_VERSION")!["value"]!.GetValue<string>());
        Assert.Equal("v0-13-158-12061305", t["revisionSuffix"]!.GetValue<string>());
        Assert.Equal("0.13.150", FleetArm.VersionOf(app));   // the original is untouched
    }

    // ---------------------------------------------------------------- 0.13.160: downloaders

    sealed class FakeGitHub(bool configured = true) : IFleetGitHub
    {
        public readonly List<string> Calls = new(); public readonly List<IReadOnlyDictionary<string, string>> Inputs = new();
        public bool Forbid; public long NextId = 9000; public string Status = "in_progress"; public bool ReturnId = true;
        public bool Configured => configured;
        void Call(string c) { if (Forbid) throw new InvalidOperationException("dry mode made an outside call: " + c); Calls.Add(c); }
        public Task<FleetDispatch> DispatchAsync(FleetWorkflow wf, IReadOnlyDictionary<string, string> inputs, CancellationToken ct)
        { Call("dispatch " + inputs["run"]); Inputs.Add(inputs); long id = NextId++; return Task.FromResult(new FleetDispatch(ReturnId ? id : null, "dispatched")); }
        public Task<long?> FindRunAsync(FleetWorkflow wf, string runName, CancellationToken ct) { Call("find " + runName); return Task.FromResult<long?>(4242); }
        public Task<string> RunStatusAsync(string repo, long runId, CancellationToken ct) { Call("status " + runId); return Task.FromResult(Status); }
        public Task<string> CancelAsync(string repo, long runId, CancellationToken ct) { Call("cancel " + runId); return Task.FromResult("ok"); }
    }

    static async Task<(FakeStore Store, FakeGitHub Gh, FleetController F)> MakeDl(bool dry = false, bool token = true, int per = 4)
    {
        var store = new FakeStore(); var gh = new FakeGitHub(token);
        var f = new FleetController(store, P, null, gh) { Now = () => new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero) };
        await f.SetSettingsAsync(new JsonObject { ["dry"] = dry, ["downloadersPerRunner"] = per, ["listing"] = "on", ["listAllowance"] = 5 }, "test", default);
        return (store, gh, f);
    }

    [Fact]
    public async Task StartingDownloadersDispatchesOneRunPerRunnerWithTheSettings()
    {
        var (_, gh, f) = await MakeDl(per: 4);
        var r = await f.StartDownloadersAsync(6, "test", default);
        Assert.All(r, x => Assert.True(x.Ok, x.Message));
        Assert.Equal(2, gh.Inputs.Count);
        Assert.Equal(["4", "2"], gh.Inputs.Select(i => i["nodes"]));
        Assert.All(gh.Inputs, i => { Assert.Equal("on", i["listing"]); Assert.Equal("5", i["list_allowance"]); Assert.Equal("latest", i["version"]); });
        var file = await f.ReadAsync(default);
        var dl = file.Nodes.Where(kv => kv.Key.StartsWith("dl-")).ToList();
        Assert.Equal(6, dl.Count);
        Assert.All(dl, kv => { Assert.Equal("run", kv.Value.Want); Assert.NotNull(kv.Value.RunId); Assert.Matches("^dl-" + kv.Value.Run + "-[1-4]$", kv.Key); });
        var (_, rows) = await f.ListAsync(default);
        Assert.Equal(6, rows.Count(x => x.Kind == "downloader" && x.State == "starting" && x.Controllable));
    }

    [Fact]
    public async Task DryModeDispatchesNothingButLogsIt()
    {
        var (_, gh, f) = await MakeDl(dry: true, token: false); gh.Forbid = true;
        var r = await f.StartDownloadersAsync(2, "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Empty(gh.Calls);
        var log = await f.ReadLogAsync(1, 100, default);
        Assert.Contains(log, e => e.Dry && e.Action == "run" && e.Call!.Contains("dispatches"));
        Assert.Equal(2, (await f.ReadAsync(default)).Nodes.Count(kv => kv.Key.StartsWith("dl-")));
        Assert.Equal(0, await f.TickAsync(default));
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task WithoutATokenRunSaysSoAndNothingElseBreaks()
    {
        var (_, gh, f) = await MakeDl(token: false);
        var r = await f.StartDownloadersAsync(4, "test", default);
        Assert.Single(r); Assert.False(r[0].Ok); Assert.Equal("no GitHub token configured", r[0].Message);
        Assert.Empty(gh.Calls);
        Assert.Empty((await f.ReadAsync(default)).Nodes);
        var (_, rows) = await f.ListAsync(default);   // the rest of the fleet still answers
        Assert.Equal(8, rows.Count(x => x.Kind == "processing"));
        Assert.False(f.GitHubConfigured);
    }

    [Fact]
    public async Task DrainSetsControlAndAbortCancelsOnlyItsOwnRun()
    {
        var (store, gh, f) = await MakeDl(per: 2);
        await f.StartDownloadersAsync(4, "test", default);
        var file = await f.ReadAsync(default); var names = file.Nodes.Keys.OrderBy(x => x).ToList();
        var r = await f.ActAsync([names[0]], "drain", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal("drain", (await Control(store)).NodeMode(names[0] + "-a1b2c3", names[0]));
        var victim = file.Nodes[names[2]]; long id = victim.RunId!.Value;
        r = await f.ActAsync([names[2]], "abort", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal(["cancel " + id], gh.Calls.Where(c => c.StartsWith("cancel")));
        file = await f.ReadAsync(default);
        foreach (var (n, it) in file.Nodes.Where(kv => kv.Value.Run == victim.Run)) { Assert.Equal("stopped", it.Want); Assert.Equal("stop", (await Control(store)).NodeMode(null, n)); }
        Assert.Equal("drain", file.Nodes[names[0]].Want);   // the other run is untouched
        r = await f.ActAsync(["dl-notours-1"], "abort", "test", default);   // never a run the fleet did not start
        Assert.False(r[0].Ok);
        Assert.Single(gh.Calls.Where(c => c.StartsWith("cancel")));
    }

    [Fact]
    public async Task TheTickFindsTheRunIdAndMarksAnEndedRunStopped()
    {
        var (_, gh, f) = await MakeDl(per: 2); gh.ReturnId = false;
        await f.StartDownloadersAsync(2, "test", default);
        Assert.All((await f.ReadAsync(default)).Nodes.Values, it => Assert.Null(it.RunId));
        await f.TickAsync(default);
        Assert.All((await f.ReadAsync(default)).Nodes.Values, it => Assert.Equal(4242, it.RunId));
        gh.Status = "completed/cancelled"; var t = new DateTimeOffset(2026, 12, 7, 8, 5, 0, TimeSpan.Zero); f.Now = () => t;
        await f.TickAsync(default);
        Assert.All((await f.ReadAsync(default)).Nodes.Values, it => Assert.Equal("stopped", it.Want));
    }

    [Fact]
    public async Task ANodeWithExitWhenDrainedLeavesOnceControlDrainsIt()
    {
        var s = new FakeStore();
        await ControlWatcher.SetNodeModeAsync(s, P, ["dl-x-1"], "drain", "test", default);
        var o = new EngineOptions
        {
            NodeId = "dl-x-1-a1b2c3", Name = "dl-x-1", Stages = ["sample", "download"], Workers = 1, Threads = 1, ExitWhenDrained = true, IdleCheck = TimeSpan.FromMilliseconds(30),
            PollInterval = TimeSpan.FromMilliseconds(30), RenewInterval = TimeSpan.FromMilliseconds(40), RegistryInterval = TimeSpan.FromMilliseconds(100), ControlInterval = TimeSpan.FromMilliseconds(40),
            TransientBackoff = _ => TimeSpan.Zero, Ops = new OpCounter(),
        };
        var ne = new NodeEngine(s, P, o, new Dictionary<string, IStageHandler>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ne.RunAsync(cts.Token);
        Assert.False(cts.IsCancellationRequested);
        Assert.True(ne.ExitedDrained);
    }

    [Fact]
    public void RunNamesMatchTheWorkflowTitle()
    {
        Assert.True(FleetGitHub.RunNameMatches("fleet 1207u0800a (4 nodes, latest)", "1207u0800a"));
        Assert.False(FleetGitHub.RunNameMatches("fleet 1207u0800ab (4 nodes, latest)", "1207u0800a"));
        Assert.False(FleetGitHub.RunNameMatches("CI build", "1207u0800a"));
    }

    [Fact]
    public void TheListAllowanceBoundsListingJobs()
    {
        var l = new LimitState("n1", new NodeLimits(), "", null) { ListAllowance = 2 };
        Assert.True(l.TryAcquire("refresh")); l.Release("refresh", true);
        Assert.True(l.TryAcquire("refresh")); Assert.False(l.TryAcquire("refresh"));   // one in flight + one used = the allowance
        l.Release("refresh", false); Assert.True(l.TryAcquire("refresh")); l.Release("refresh", true);
        Assert.False(l.TryAcquire("refresh")); Assert.Equal(2, l.ListsUsed);
        var none = new LimitState("n1", new NodeLimits(), "", null) { ListAllowance = 0 };
        Assert.False(none.TryAcquire("refresh"));
        Assert.True(new LimitState("n1", new NodeLimits(), "", null).TryAcquire("refresh"));   // no allowance set: unlimited, as before
    }
}
