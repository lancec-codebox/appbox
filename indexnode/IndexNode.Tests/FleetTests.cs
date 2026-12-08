using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.158: fleet control's state machine: run / drain / abort, a drain that completes into stopped, the env's GPU quota, a version change, and dry mode calling nothing.</summary>
public class FleetTests
{
    static readonly Paths P = new("index/");

    /// <summary>0.13.161: a fake trigger queue per app; never the real one.</summary>
    sealed class FakeQueue : IFleetQueue
    {
        public readonly Dictionary<string, List<string>> Q = new();
        public readonly List<string> Calls = new();
        public bool Forbid;
        void Call(string c) { if (Forbid) throw new InvalidOperationException("dry mode made an outside call: " + c); Calls.Add(c); }
        public Task<int> CountAsync(string queue, CancellationToken ct) { Call("count " + queue); return Task.FromResult(Q.GetValueOrDefault(queue)?.Count ?? 0); }
        public Task<string> AddAsync(string queue, string text, CancellationToken ct) { Call($"add {queue} {text} ttl=-1"); (Q.TryGetValue(queue, out var l) ? l : Q[queue] = []).Add(text); return Task.FromResult("added"); }
        public Task<int> DeleteAllAsync(string queue, CancellationToken ct) { Call("delete " + queue); int n = Q.GetValueOrDefault(queue)?.Count ?? 0; Q.Remove(queue); return Task.FromResult(n); }
        public int Count(string q) => Q.GetValueOrDefault(q)?.Count ?? 0;
    }

    static async Task<(FakeStore Store, FakeQueue Q, FleetController F)> Make(bool dry = false, int quota = 5)
    {
        var store = new FakeStore(); var q = new FakeQueue();
        var f = new FleetController(store, P, q, null);
        await f.SetSettingsAsync(new JsonObject { ["dry"] = dry, ["defaultEnvQuota"] = quota }, "test", default);
        return (store, q, f);
    }

    static async Task<ControlFile> Control(FakeStore s) => ControlFile.Parse((await s.GetAsync(P.Control, default))?.Data);

    static Task Heartbeat(FakeStore s, string name, string state, int jobs, DateTimeOffset at) =>
        s.PutAsync(P.Node(name + "-a1b2c3"), new NodeInfo { NodeId = name + "-a1b2c3", Name = name, State = state, Version = "0.13.158", LastSeen = Protocol.Utc(at),
            Running = Enumerable.Range(0, jobs).Select(i => new RunningJob { JobId = "j" + i, Stage = "process", Step = "group" }).ToList() }.ToBytes(), null, null, false, default);

    [Fact]
    public async Task DryModeCallsNothingAndKeepsTheIntent()
    {
        var (store, q, f) = await Make(dry: true); q.Forbid = true;
        var r = await f.ActAsync(["ddindex-t4-1"], "run", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal("run", (await f.ReadAsync(default)).Nodes["t4-1"].Want);
        r = await f.ActAsync(["ddindex-t4-1"], "abort", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        await f.ListAsync(default);
        Assert.Empty(q.Calls);
        var log = await f.ReadLogAsync(1, 100, default);
        Assert.Contains(log, e => e.Dry && e.Node == "t4-1" && e.Action == "run");
        Assert.Equal("stop", (await Control(store)).NodeMode("t4-1-a1b2c3", "t4-1"));
    }

    [Fact]

    public async Task WithoutAQueueRealModeIsRefusedClearly()
    {
        var f = new FleetController(new FakeStore(), P, null, null);
        await f.SetSettingsAsync(new JsonObject { ["dry"] = false }, "test", default);
        var r = await f.ActAsync(["ddindex-t4-1"], "run", "test", default);
        Assert.False(r[0].Ok); Assert.Contains("FLEET_T4_QUEUE_CONN", r[0].Message);
    }

    [Fact]
    public async Task RunAddsOneNeverExpiringMessageAndClearsTheNodeMode()
    {
        var (store, q, f) = await Make();
        await ControlWatcher.SetNodeModeAsync(store, P, ["t4-2"], "stop", "test", default);
        var r = await f.ActAsync(["ddindex-t4-2"], "run", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Contains("add ddindex-t4-2 run ttl=-1", q.Calls);
        Assert.Equal(1, q.Count("ddindex-t4-2"));
        Assert.Null((await Control(store)).NodeMode(null, "t4-2"));
        var (_, rows) = await f.ListAsync(default);
        var row = rows.Single(x => x.Name == "t4-2");
        Assert.Equal("starting", row.State); Assert.Equal(1, row.Messages);   // a message, no heartbeat yet
        await Heartbeat(store, "t4-2", "working", 1, DateTimeOffset.UtcNow.AddSeconds(5));
        (_, rows) = await f.ListAsync(default);
        Assert.Equal("running", rows.Single(x => x.Name == "t4-2").State);
        // a second Run adds no second message
        r = await f.ActAsync(["ddindex-t4-2"], "run", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal(1, q.Count("ddindex-t4-2"));
        Assert.Contains(await f.ReadLogAsync(1, 100, default), e => e.Call == "queue ddindex-t4-2: add 'run' (ttl -1)" && e.Ok);
    }

    [Fact]
    public async Task NoMessageAndNoHeartbeatIsStopped()
    {
        var (_, _, f) = await Make();
        var (_, rows) = await f.ListAsync(default);
        var row = rows.Single(x => x.Name == "t4-7");
        Assert.Equal("stopped", row.State); Assert.Equal(0, row.Messages);
    }

    [Fact]
    public async Task TheEnvQuotaIsCountedByQueue()
    {
        var (_, q, f) = await Make(quota: 2);
        q.Q["ddindex-t4-1"] = ["run"]; q.Q["ddindex-t4-3"] = ["run"];
        var r = await f.ActAsync(["ddindex-t4-2", "ddindex-t4-5"], "run", "test", default);
        Assert.False(r[0].Ok); Assert.Contains("2 of 2", r[0].Message);
        Assert.Equal(0, q.Count("ddindex-t4-2"));
        Assert.True(r[1].Ok, r[1].Message);   // the other environment has room
        Assert.Equal(1, q.Count("ddindex-t4-5"));
    }

    [Fact]
    public async Task DrainEmptiesTheQueueWhenTheNodeHoldsNothing()
    {
        var (store, q, f) = await Make();
        await f.ActAsync(["ddindex-t4-3"], "run", "test", default);
        var r = await f.ActAsync(["ddindex-t4-3"], "drain", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal(1, q.Count("ddindex-t4-3"));   // drain itself leaves the message
        Assert.Equal(Level.Drain, (await Control(store)).Effective("process", "t4-3-a1b2c3", "t4-3"));
        Assert.Equal(Level.Run, (await Control(store)).Effective("process", "t4-4-a1b2c3", "t4-4"));
        await Heartbeat(store, "t4-3", "draining", 2, DateTimeOffset.UtcNow.AddSeconds(5));
        Assert.Equal(0, await f.TickAsync(default));
        Assert.Equal(1, q.Count("ddindex-t4-3"));
        var (_, rows) = await f.ListAsync(default);
        Assert.Equal("draining", rows.Single(x => x.Name == "t4-3").State);
        await Heartbeat(store, "t4-3", "draining", 0, DateTimeOffset.UtcNow.AddSeconds(10));
        Assert.Equal(1, await f.TickAsync(default));
        Assert.Contains("delete ddindex-t4-3", q.Calls);
        Assert.Equal(0, q.Count("ddindex-t4-3"));
        Assert.Equal("stopped", (await f.ReadAsync(default)).Nodes["t4-3"].Want);
        (_, rows) = await f.ListAsync(default);
        Assert.Equal("stopped", rows.Single(x => x.Name == "t4-3").State);
        Assert.Contains(await f.ReadLogAsync(1, 100, default), e => e.Action == "drained" && e.Node == "t4-3");
    }

    [Fact]
    public async Task AnIdleRecordFromBeforeTheDrainDoesNotCount()
    {
        var (store, q, f) = await Make();
        await f.ActAsync(["ddindex-t4-4"], "run", "test", default);
        await Heartbeat(store, "t4-4", "idle", 0, DateTimeOffset.UtcNow.AddMinutes(-1));   // written before the drain
        await f.ActAsync(["ddindex-t4-4"], "drain", "test", default);
        Assert.Equal(0, await f.TickAsync(default));
        Assert.Equal(1, q.Count("ddindex-t4-4"));
    }

    [Fact]
    public async Task AbortDeletesTheMessagesAtOnce()
    {
        var (store, q, f) = await Make();
        await f.ActAsync(["ddindex-t4-6"], "run", "test", default);
        await Heartbeat(store, "t4-6", "working", 3, DateTimeOffset.UtcNow.AddSeconds(5));
        var r = await f.ActAsync(["ddindex-t4-6"], "abort", "test", default);
        Assert.True(r[0].Ok, r[0].Message);
        Assert.Equal(0, q.Count("ddindex-t4-6"));
        Assert.Equal(Level.Stop, (await Control(store)).Effective("download", "t4-6-a1b2c3", null));
    }

    [Fact]
    public void TheConnectionStringIsParsed()
    {
        var p = FleetQueue.Parse("QueueEndpoint=https://acct.queue.core.windows.net;SharedAccessSignature=?sv=x&sig=y");
        Assert.Equal("https://acct.queue.core.windows.net/", p!.Value.Endpoint); Assert.Equal("sv=x&sig=y", p.Value.Sas);
        Assert.Null(FleetQueue.Parse("")); Assert.Null(FleetQueue.Parse("BlobEndpoint=https://x/"));
    }

    [Fact]
    public async Task DownloaderInputsCarryTheCheckUrl()
    {
        var s = new FleetSettings();
        Assert.Equal(FleetSettings.DefaultCheckUrl, Inputs(s)["check_url"]);
        Assert.Equal("https://ddindex-check-westus2.greenriver-79c5437e.westus2.azurecontainerapps.io", FleetSettings.DefaultCheckUrl);
        var (_, _, f) = await Make();
        var set = await f.SetSettingsAsync(new JsonObject { ["checkUrl"] = "https://check.example.org/" }, "test", default);
        Assert.Equal("https://check.example.org", Inputs(set)["check_url"]);
        await Assert.ThrowsAsync<ArgumentException>(() => f.SetSettingsAsync(new JsonObject { ["checkUrl"] = "http://plain" }, "test", default));
        static Dictionary<string, string> Inputs(FleetSettings s) => FleetController.Inputs(s, "1207u0800a", 4);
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
        public long? FindId = 4242; public bool Forbid; public long NextId = 9000; public string Status = "in_progress"; public bool ReturnId = true;
        public bool Configured => configured;
        void Call(string c) { if (Forbid) throw new InvalidOperationException("dry mode made an outside call: " + c); Calls.Add(c); }
        public Task<FleetDispatch> DispatchAsync(FleetWorkflow wf, IReadOnlyDictionary<string, string> inputs, CancellationToken ct)
        { Call("dispatch " + inputs["run"]); Inputs.Add(inputs); long id = NextId++; return Task.FromResult(new FleetDispatch(ReturnId ? id : null, "dispatched")); }
        public Task<long?> FindRunAsync(FleetWorkflow wf, string runName, CancellationToken ct) { Call("find " + runName); return Task.FromResult(FindId); }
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
    public void ARecordWithNoHeartbeatCountsWhileItsQueueHoldsAMessage()
    {
        var fc = new FleetController(new FakeStore(), new Paths("index/"), null, null);
        var now = DateTimeOffset.UtcNow; fc.Now = () => now;
        var run = new FleetIntent { Want = "run", Since = Protocol.Utc(now.AddHours(-2)) };
        // a node from before the heartbeat: its record is 17 minutes old because nothing changed (the phone showed "starting" for a working node, 2026-12-08)
        var old = new NodeInfo { NodeId = "t4-1-a1b2c3", Name = "t4-1", State = "working", LastSeen = Protocol.Utc(now.AddMinutes(-17)), Running = [new RunningJob { JobId = "abcdefgh", Stage = "process" }] };
        Assert.Equal("running", fc.T4State(run, true, old));
        Assert.Equal("stopped", fc.T4State(null, false, old));   // no message and nothing wanted: the old record alone says nothing
        old.State = "offline"; Assert.Equal("starting", fc.T4State(run, true, old));   // it said it stopped: the message is a new start
        old.State = "working"; old.LastSeen = Protocol.Utc(now.AddMinutes(-50)); Assert.Equal("starting", fc.T4State(run, true, old));   // past the 30-minute network write: gone
        // a node with the heartbeat is judged by the heartbeat alone
        var beat = new NodeInfo { NodeId = "t4-1-a1b2c3", Name = "t4-1", State = "working", Heartbeat = 120, LastSeen = Protocol.Utc(now.AddMinutes(-6)) };
        Assert.Equal("starting", fc.T4State(run, true, beat));
        beat.LastSeen = Protocol.Utc(now.AddMinutes(-3)); Assert.Equal("running", fc.T4State(run, true, beat));
    }

    [Fact]
    public async Task ADrainingNodeWithNoHeartbeatIsNotCutOffAfterFiveMinutes()
    {
        var (store, q, f) = await Make(); var now = DateTimeOffset.UtcNow; f.Now = () => now;
        await f.ActAsync(["ddindex-t4-3"], "run", "test", default);
        await f.ActAsync(["ddindex-t4-3"], "drain", "test", default);
        await Heartbeat(store, "t4-3", "draining", 2, now.AddSeconds(5));   // it saw the drain and holds two jobs
        now = now.AddMinutes(12);   // still working; nothing changed, so there is no newer record
        Assert.Equal(0, await f.TickAsync(default));
        Assert.Equal(1, q.Count("ddindex-t4-3"));
        Assert.Equal("draining", (await f.ListAsync(default)).Rows.Single(x => x.Name == "t4-3").State);
        now = now.AddMinutes(40);   // past the 30-minute network write too: it is gone
        Assert.Equal(1, await f.TickAsync(default));
        Assert.Equal(0, q.Count("ddindex-t4-3"));
    }

    [Fact]
    public async Task AnIdleNodeWritesItsRecordAgainWhenTheHeartbeatIsDue()
    {
        var s = new FakeStore(); var clock = DateTimeOffset.UtcNow; object g = new();
        var o = new EngineOptions
        {
            NodeId = "hb-1-a1b2c3", Name = "hb-1", Stages = ["process"], Workers = 1, Threads = 1, Now = () => { lock (g) return clock; },
            PollInterval = TimeSpan.FromMilliseconds(30), RenewInterval = TimeSpan.FromMilliseconds(40), RegistryInterval = TimeSpan.FromMilliseconds(20), ControlInterval = TimeSpan.FromMilliseconds(40),
            TransientBackoff = _ => TimeSpan.Zero, Ops = new OpCounter(),
            PlacementProbe = _ => Task.FromResult(new Placement { Provider = "unknown", Reason = "test", CheckedAt = Protocol.NowUtc() }),
            NetworkFetch = (u, _) => Task.FromResult<string?>(u == NetworkProbe.V4Url ? "ip=203.0.113.7\nloc=US\n" : null),
        };
        var ne = new NodeEngine(s, P, o, new Dictionary<string, IStageHandler>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = ne.RunAsync(cts.Token);
        async Task<int> Settled() { int last = -1; for (int i = 0; i < 100; i++) { await Task.Delay(150); int w = ne.RegistryWrites; if (w == last && w > 0) return w; last = w; } return last; }
        int w0 = await Settled();   // the start writes; with the clock standing still no heartbeat is due
        lock (g) clock += TimeSpan.FromMinutes(2);
        Assert.Equal(w0 + 1, await Settled());   // one put when the last write is two minutes old, and no more until it is due again
        Assert.Equal(120, NodeInfo.Parse((await s.GetAsync(P.Node(o.NodeId), default))!.Data)!.Heartbeat);
        lock (g) clock += TimeSpan.FromMinutes(1);
        Assert.Equal(w0 + 1, await Settled());   // a minute later: not due
        cts.Cancel(); try { await run; } catch (OperationCanceledException) { }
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

    // ---------------------------------------------------------------- 0.13.163: downloader rows tidy themselves

    static readonly DateTimeOffset T0 = new(2026, 12, 7, 8, 0, 0, TimeSpan.Zero);

    static async Task Seed(FakeStore s, FleetController f, params (string Name, FleetIntent It)[] rows)
    {
        var file = await f.ReadAsync(default);
        foreach (var (n, it) in rows) file.Nodes[n] = it;
        await s.PutAsync(f.FleetPath, file.ToBytes(), null, null, false, default);
    }

    static FleetIntent Row(string want, DateTimeOffset since, string? run = null, long? id = null, string? note = null) =>
        new() { Want = want, Since = Protocol.Utc(since), Run = run, RunId = id, Note = note };

    [Fact]
    public async Task StoppedDownloaderRowsLeaveAfterTenMinutesEvenInDryModeWithOneLogLine()
    {
        var (store, gh, f) = await MakeDl(dry: true); gh.Forbid = true;
        var now = T0; f.Now = () => now;
        await Seed(store, f, ("dl-r1-1", Row("stopped", T0.AddMinutes(-9), "r1")), ("dl-r1-2", Row("stopped", T0.AddMinutes(-11), "r1")), ("dl-r1-3", Row("stopped", T0.AddMinutes(-30), "r1")),
            ("t4-1", Row("stopped", T0.AddDays(-3))));
        Assert.Equal(0, await f.TickAsync(default));
        var left = (await f.ReadAsync(default)).Nodes.Keys.OrderBy(x => x).ToList();
        Assert.Equal(["dl-r1-1", "t4-1"], left);   // 9 minutes stays, a T4 row is never removed
        var lines = (await f.ReadLogAsync(1, 100, default)).Where(e => e.Result != null && e.Result.Contains("stopped rows removed")).ToList();
        Assert.Single(lines); Assert.Equal("dl-r1: 2 stopped rows removed", lines[0].Result);
        now = T0.AddMinutes(2); await f.TickAsync(default);
        Assert.Equal(["t4-1"], (await f.ReadAsync(default)).Nodes.Keys.ToList());
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task RunningAndDrainingRowsAreNeverRemoved()
    {
        var (store, gh, f) = await MakeDl(dry: true);
        f.Now = () => T0;
        await Seed(store, f, ("dl-r2-1", Row("run", T0.AddDays(-2), "r2", 77)), ("dl-r2-2", Row("drain", T0.AddDays(-2), "r2", 77)), ("dl-r2-3", Row("run", T0.AddDays(-2), "r2", null, "something else")));
        await f.TickAsync(default);
        Assert.Equal(3, (await f.ReadAsync(default)).Nodes.Count);
    }

    [Fact]
    public async Task ADryDispatchedRowBecomesStoppedAfterTwoMinutesThenLeaves()
    {
        var (_, gh, f) = await MakeDl(dry: true); gh.Forbid = true;
        var now = T0; f.Now = () => now;
        await f.StartDownloadersAsync(2, "test", default);
        now = T0.AddMinutes(1).AddSeconds(59); await f.TickAsync(default);
        Assert.All((await f.ReadAsync(default)).Nodes.Values, x => Assert.Equal("run", x.Want));
        now = T0.AddMinutes(2); await f.TickAsync(default);
        var rows = (await f.ReadAsync(default)).Nodes.Values.ToList();
        Assert.Equal(2, rows.Count); Assert.All(rows, x => { Assert.Equal("stopped", x.Want); Assert.Equal("dry: nothing was started", x.Note); });
        now = T0.AddMinutes(12); await f.TickAsync(default);
        Assert.Empty((await f.ReadAsync(default)).Nodes);
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task ARowWhoseGitHubRunIsNeverFoundIsStoppedAfterTenMinutes()
    {
        var (_, gh, f) = await MakeDl(); gh.ReturnId = false; gh.FindId = null;
        var now = T0; f.Now = () => now;
        await f.StartDownloadersAsync(1, "test", default);
        Assert.All((await f.ReadAsync(default)).Nodes.Values, x => Assert.Null(x.RunId));
        foreach (var m in new[] { 3, 5, 7, 9 }) { now = T0.AddMinutes(m); await f.TickAsync(default); }
        Assert.All((await f.ReadAsync(default)).Nodes.Values, x => Assert.Equal("run", x.Want));
        now = T0.AddMinutes(11); await f.TickAsync(default);
        var rows = (await f.ReadAsync(default)).Nodes.Values.ToList();
        Assert.Single(rows); Assert.All(rows, x => { Assert.Equal("stopped", x.Want); Assert.Equal("no GitHub run was found", x.Note); });
        now = T0.AddMinutes(22); await f.TickAsync(default);
        Assert.Empty((await f.ReadAsync(default)).Nodes);
    }

    [Fact]
    public async Task FleetJsonIsWrittenOnlyWhenATickChangedSomething()
    {
        var (store, _, f) = await MakeDl(dry: true);
        f.Now = () => T0;
        await Seed(store, f, ("dl-r3-1", Row("stopped", T0.AddMinutes(-5), "r3")), ("t4-1", Row("run", T0.AddHours(-1))));
        int before = store.PutCount(f.FleetPath);
        await f.TickAsync(default); await f.TickAsync(default);
        Assert.Equal(before, store.PutCount(f.FleetPath));   // nothing changed: no write
        f.Now = () => T0.AddMinutes(6); await f.TickAsync(default);
        Assert.Equal(before + 1, store.PutCount(f.FleetPath));   // the row left: one write
        await f.TickAsync(default);
        Assert.Equal(before + 1, store.PutCount(f.FleetPath));
    }

    static int TotalOps(FakeStore s) => s.Ops.Values.Sum();

    [Fact]
    public async Task AnAliveRowIsNotStoppedByTheNoGitHubRunRule()
    {
        var (store, gh, f) = await MakeDl(); gh.ReturnId = false; gh.FindId = null;
        var now = T0; f.Now = () => now;
        await f.StartDownloadersAsync(1, "test", default);
        var name = (await f.ReadAsync(default)).Nodes.Keys.Single();
        now = T0.AddMinutes(11);
        await Heartbeat(store, name, "working", 1, now);   // up and reporting, GitHub's list lags
        await f.TickAsync(default);
        Assert.Equal("run", (await f.ReadAsync(default)).Nodes[name].Want);
        now = T0.AddMinutes(30);   // heartbeat now stale: the rule applies
        await f.TickAsync(default);
        Assert.Equal("stopped", (await f.ReadAsync(default)).Nodes[name].Want);
    }

    [Fact]
    public async Task AStoppedRowWhoseNodeIsStillReportingIsKeptUntilTheHeartbeatIsStale()
    {
        var (store, _, f) = await MakeDl(dry: true);
        var now = T0; f.Now = () => now;
        await Seed(store, f, ("dl-r4-1", Row("stopped", T0.AddMinutes(-20), "r4")));
        await Heartbeat(store, "dl-r4-1", "working", 1, now);
        await f.TickAsync(default);
        Assert.True((await f.ReadAsync(default)).Nodes.ContainsKey("dl-r4-1"));
        now = T0.AddMinutes(6); await f.TickAsync(default);   // heartbeat 6 minutes old: stale (Fresh = 5)
        Assert.False((await f.ReadAsync(default)).Nodes.ContainsKey("dl-r4-1"));
    }

    [Fact]
    public async Task NodeRecordsAreReadOnlyWhenThereAreRemovalCandidates()
    {
        var (store, _, f) = await MakeDl(dry: true);
        f.Now = () => T0;
        await Seed(store, f, ("dl-r5-1", Row("stopped", T0.AddMinutes(-5), "r5")));
        await f.TickAsync(default);   // warm
        int a = TotalOps(store); await f.TickAsync(default); int idle = TotalOps(store) - a;
        f.Now = () => T0.AddMinutes(6);
        var snap = new Dictionary<string,int>(store.Ops); int b = TotalOps(store); await f.TickAsync(default); int cand = TotalOps(store) - b;
        Assert.Equal(1, idle);   // one read of fleet.json, no node records, no write
        Assert.True(cand > idle, $"idle={idle} candidates={cand}");
        Assert.Equal(1, store.Ops["list"] - snap.GetValueOrDefault("list"));   // the node records are listed once, only now
        Assert.Equal(5, cand);   // get fleet.json + get log + list nodes + put fleet.json + put log
    }

    [Fact]
    public async Task ADownloaderThatReportedAndWentQuietIsOfflineNotStarting()
    {
        var (store, _, f) = await MakeDl(dry: true);
        var now = T0; f.Now = () => now;
        await Seed(store, f, ("dl-r9-1", Row("run", T0.AddHours(-4), "r9", 99)), ("dl-r9-2", Row("run", T0.AddHours(-4), "r9", 99)), ("dl-r9-3", Row("run", T0.AddMinutes(-3), "r9b", 100)), ("dl-r9-4", Row("run", T0.AddHours(-4), "r9", 99)));
        await Heartbeat(store, "dl-r9-1", "working", 1, T0.AddMinutes(-62));   // wrote after its start, then nothing for an hour (dl-1208u0814a-1 on 2026-12-08: the phone said "starting")
        await Heartbeat(store, "dl-r9-2", "working", 1, T0.AddMinutes(-20));   // no heartbeat field, under 45 minutes: reporting
        await Heartbeat(store, "dl-r9-3", "offline", 0, T0.AddHours(-9));      // a record from before this start: not heard from yet
        await Heartbeat(store, "dl-r9-4", "offline", 0, T0.AddMinutes(-30));   // it said it stopped
        var rows = (await f.ListAsync(default)).Rows.ToDictionary(r => r.Name);
        Assert.Equal("offline", rows["dl-r9-1"].State); Assert.Contains("went quiet", rows["dl-r9-1"].Note); Assert.Equal(0, rows["dl-r9-1"].Jobs);
        Assert.Equal("running", rows["dl-r9-2"].State); Assert.Null(rows["dl-r9-2"].Note);
        Assert.Equal("starting", rows["dl-r9-3"].State); Assert.Null(rows["dl-r9-3"].Note);
        Assert.Equal("offline", rows["dl-r9-4"].State); Assert.Contains("stopped by itself", rows["dl-r9-4"].Note);
    }

    // ---- 0.13.169: control.json nodeVersion and run --restart-for-version

    static EngineOptions VersionNode(string version, bool follow) => new()
    {
        NodeId = "t4-9-a1b2c3", Name = "t4-9", Version = version, Stages = ["process"], Workers = 1, Threads = 1, RestartForVersion = follow, IdleCheck = TimeSpan.FromMilliseconds(30),
        PollInterval = TimeSpan.FromMilliseconds(30), RenewInterval = TimeSpan.FromMilliseconds(40), RegistryInterval = TimeSpan.FromMilliseconds(100), ControlInterval = TimeSpan.FromMilliseconds(40),
        TransientBackoff = _ => TimeSpan.Zero, Ops = new OpCounter(),
    };

    [Theory]
    [InlineData("0.13.169", "0.13.168", true)]
    [InlineData("0.13.169", "0.13.169", false)]
    [InlineData("0.13.168", "0.13.169", false)]
    [InlineData("0.14.0", "0.13.200", true)]
    [InlineData("v0.13.170", "0.13.169-local", true)]
    [InlineData("0.13.169-local", "0.13.169", false)]
    [InlineData("latest", "0.13.169", false)]
    [InlineData(null, "0.13.169", false)]
    [InlineData("0.13.169", null, false)]
    public void AWantedVersionIsNewerOnlyWhenBothParseAndItIsLater(string? wanted, string? own, bool newer) => Assert.Equal(newer, ControlFile.IsNewer(wanted, own));

    [Fact]
    public async Task ANodeFollowingTheVersionLeavesWhenControlNamesANewerOne()
    {
        var s = new FakeStore();
        var ne = new NodeEngine(s, P, VersionNode("0.13.168", follow: true), new Dictionary<string, IStageHandler>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = ne.RunAsync(cts.Token);
        await Task.Delay(300); Assert.False(run.IsCompleted);   // no rule yet: it stays
        await ControlWatcher.SetNodeVersionAsync(s, P, "0.13.168", "test", default);
        await Task.Delay(400); Assert.False(run.IsCompleted);   // its own version: it stays
        await ControlWatcher.SetNodeVersionAsync(s, P, "0.13.169", "test", default);   // the node learns of it from the queue's "ctl" line
        await run;
        Assert.False(cts.IsCancellationRequested);
        Assert.True(ne.ExitedForUpdate);
        Assert.Equal("0.13.169", ControlFile.Parse((await s.GetAsync(P.Control, default))?.Data).NodeVersion);
    }

    [Fact]
    public async Task ANodeNotFollowingTheVersionStays()
    {
        var s = new FakeStore();
        await ControlWatcher.SetNodeVersionAsync(s, P, "0.13.169", "test", default);
        var ne = new NodeEngine(s, P, VersionNode("0.13.168", follow: false), new Dictionary<string, IStageHandler>());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        try { await ne.RunAsync(cts.Token); } catch (OperationCanceledException) { }
        Assert.True(cts.IsCancellationRequested);
        Assert.False(ne.ExitedForUpdate);
        Assert.Equal(Level.Run, ne.Control.Effective("process"));
    }

    [Fact]
    public async Task ControlNodeVersionOffRemovesTheRuleAndKeepsTheRest()
    {
        var s = new FakeStore();
        await ControlWatcher.SetNodeModeAsync(s, P, ["dl-x-1"], "drain", "test", default);
        await ControlWatcher.SetNodeVersionAsync(s, P, "v0.13.169", "test", default);
        var c = ControlFile.Parse((await s.GetAsync(P.Control, default))?.Data);
        Assert.Equal("0.13.169", c.NodeVersion); Assert.Equal("drain", c.Nodes!["dl-x-1"].Mode);
        await Assert.ThrowsAsync<ArgumentException>(() => ControlWatcher.SetNodeVersionAsync(s, P, "latest", "test", default));
        c = await ControlWatcher.SetNodeVersionAsync(s, P, "off", "test", default);
        Assert.Null(c.NodeVersion); Assert.Equal("drain", c.Nodes!["dl-x-1"].Mode);
    }
}
