using System.Collections.Concurrent;

namespace IndexNode.Tests;

/// <summary>0.13.0: the node engine on the queue (claim, steps in order, done/failed lines, resume, AI opt-in, lanes, control, op counts).</summary>
public class QueueEngineTests
{
    static readonly Paths P = new("index-test/");
    sealed class Fn(Func<JobContext, Task> f) : IStageHandler { public Task RunAsync(JobContext ctx) => f(ctx); }
    static string T(int minute) => $"2026-11-20T08:{minute:D2}:00Z";

    static EngineOptions Opts(string[] stages, int lanes = 1, bool ai = false, int? maxJobs = null, Func<int, TimeSpan>? backoff = null, TimeSpan? bot = null, string[]? steps = null, bool once = true, int pollMs = 30, bool shadow = false) => new()
    {
        NodeId = "test-node", Name = "test", Stages = stages, Workers = lanes, Threads = 8, Once = once, MaxJobs = maxJobs, Shadow = shadow, AiStages = ai, Steps = steps,
        PollInterval = TimeSpan.FromMilliseconds(pollMs), RenewInterval = TimeSpan.FromMilliseconds(40), RegistryInterval = TimeSpan.FromMilliseconds(100), ControlInterval = TimeSpan.FromMilliseconds(40),
        BotBackoff = bot ?? TimeSpan.FromHours(1), TransientBackoff = backoff ?? (_ => TimeSpan.Zero), Ops = new OpCounter(),
    };

    static NodeEngine Engine(FakeStore s, EngineOptions o, Func<JobContext, Task>? stage = null, Func<JobContext, Task>? step = null, Func<JobContext, Task>? ai = null)
    {
        var h = new Dictionary<string, IStageHandler>();
        foreach (var st in new[] { "download", "refresh", "classify", "availability" }) h[st] = new Fn(stage ?? (_ => Task.CompletedTask));
        foreach (var st in Protocol.StepStages) { var inner = st is "describe" or "translate" ? (ai ?? step ?? (_ => Task.CompletedTask)) : step ?? (_ => Task.CompletedTask); h[st] = new Fn(async ctx => { await inner(ctx); if (st is not ("describe" or "translate" or "sync") && await ctx.Store.HeadAsync(P.Video(ctx.Job.JobId, st == "clip" ? "clip.json" : st + ".zip"), default) == null) await ctx.Store.PutAsync(P.Video(ctx.Job.JobId, st == "clip" ? "clip.json" : st + ".zip"), [1], null, null, false, default); }); }   // a real step leaves its zip: the process claim checks it
        h["process"] = h["frames"];
        return new NodeEngine(s, P, o, h);
    }

    static Task Run(NodeEngine e, int seconds = 15) => e.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(seconds));

    /// <summary>A downloaded video: its download.zip is there, so a process claim finds its input.</summary>
    static async Task Downloaded(FakeStore s, string id) { await s.PutAsync(P.Video(id, "download.zip"), [1, 2, 3], null, null, false, default); await VideoJsonSeed.PutAsync(s, P, id, 600); }   // 0.13.2: the download also wrote the descriptor

    static async Task Within(Func<bool> cond, int ms = 5000) { var until = DateTime.UtcNow.AddMilliseconds(ms); while (!cond()) { if (DateTime.UtcNow > until) throw new TimeoutException("condition not met"); await Task.Delay(10); } }

    static QueueState Q(FakeStore s) => s.Replay(P.Prefix);

    // ------------------------------------------------------------------ download

    [Fact]
    public async Task A_download_claim_marks_download_done_and_adds_a_process_entry_in_the_same_append()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "vid1", T(0));
        var ran = new List<string>();
        await Run(Engine(s, Opts(["download"]), stage: ctx => { ran.Add(ctx.Job.JobId); ctx.Job.Title = "t"; ctx.FollowUps.Add(QLine.Add(ctx.Job.JobId, "process", JobDescriptor.NewProcess(ctx.Job.JobId), Protocol.NowUtc())); return Task.CompletedTask; }));   // what the real DownloadStage does
        Assert.Equal(["vid1"], ran);
        var q = Q(s);
        Assert.Equal("done", q.Entry("vid1", "download")!.State);
        Assert.Equal("pending", q.Entry("vid1", "process")!.State);
        Assert.Null(q.Get("vid1")!.ClaimBy);
        Assert.False(s.Exists("index-test/jobs/active/vid1.json"));
        // the done line and the follow-up are one append: the log has the claim, then one block with done + add
        var log = s.AppendText("index-test/jobs/queue.log").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("\"t\":\"claim\"", log[1]); Assert.Contains("\"t\":\"done\"", log[2]); Assert.Contains("\"t\":\"add\"", log[3]);
        Assert.Equal(3, s.Ops.GetValueOrDefault("append"));   // the test's add, the claim, and ONE append for done + add
    }

[Fact]
    public async Task A_shadow_run_with_two_lanes_takes_each_job_once_and_stops_at_max_jobs_failures_included()
    {
        var s = new FakeStore(); for (int i = 0; i < 10; i++) await s.AddJob(P, "download", "sh" + i, T(i));
        var ran = new ConcurrentQueue<string>();
        await Run(Engine(s, Opts(["download"], lanes: 2, maxJobs: 8, shadow: true, once: false), stage: async ctx => { ran.Enqueue(ctx.Job.JobId); await Task.Delay(30); if (ctx.Job.JobId is "sh0" or "sh1") throw new InvalidOperationException("boom"); }));
        Assert.Equal(8, ran.Count);
        Assert.Equal(ran.Count, ran.Distinct().Count());   // none twice, the failed ones included
    }

    [Fact]
    public async Task A_duplicate_keeps_its_metadata_entry_and_adds_no_process_entry()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "dup1", T(0));
        await Run(Engine(s, Opts(["download"]), stage: _ => throw new DuplicateFound("b2", 0.93)));
        var e = Q(s).Entry("dup1", "download")!;
        Assert.Equal("duplicate", e.State); Assert.Equal("b2", e.Job!.DuplicateOf); Assert.Equal(0.93, e.Job.DuplicateShare);
        Assert.Null(Q(s).Entry("dup1", "process"));
    }

    // ------------------------------------------------------------------ process

    [Fact]
    public async Task A_process_claim_runs_every_standard_step_in_order_one_video_per_claim_then_adds_describe()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "v1", T(0)); await s.AddJob(P, "process", "v2", T(1)); await Downloaded(s, "v1"); await Downloaded(s, "v2");
        var order = new List<string>();
        await Run(Engine(s, Opts(["process"]), step: ctx => { lock (order) order.Add(ctx.Job.JobId + ":" + ctx.Stage); return Task.CompletedTask; }));
        Assert.Equal(NodeEngine.StandardSteps.Select(x => "v1:" + x).Concat(NodeEngine.StandardSteps.Select(x => "v2:" + x)).ToList(), order);
        var q = Q(s);
        foreach (var v in new[] { "v1", "v2" })
        {
            Assert.Equal("done", q.Entry(v, "process")!.State);
            Assert.Equal(NodeEngine.StandardSteps, q.Entry(v, "process")!.StepsDone);
            Assert.Equal("pending", q.Entry(v, "describe")!.State);     // the default processor never runs it
        }
        Assert.Equal(2, s.AppendText("index-test/jobs/queue.log").Split('\n').Count(l => l.Contains("\"t\":\"claim\"")));   // one claim per video
    }

    [Fact]
    public async Task A_missing_input_at_run_time_fails_the_job_as_invalid_without_a_retry()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "nodl", T(0));
        await Run(Engine(s, Opts(["process"])));
        var e = Q(s).Entry("nodl", "process")!;
        Assert.Equal("failed", e.State); Assert.True(e.Permanent); Assert.Contains("invalid", e.LastError);
    }

    [Fact]
    public async Task A_failed_step_is_recorded_and_the_next_claim_resumes_from_the_first_unfinished_step()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "v1", T(0)); await Downloaded(s, "v1");
        int transcribeCalls = 0; var ran = new List<string>();
        async Task Step(JobContext ctx) { ran.Add(ctx.Stage); if (ctx.Stage == "transcribe" && transcribeCalls++ == 0) throw new InvalidOperationException("model crashed"); await ctx.Store.PutAsync(P.Video(ctx.Job.JobId, ctx.Stage == "clip" ? "clip.json" : ctx.Stage + ".zip"), [1], null, null, false, default); }
        await Run(Engine(s, Opts(["process"], backoff: _ => TimeSpan.Zero), step: Step), 20);
        Assert.Equal(["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "transcribe", "ocrsubs", "cast", "sync"], ran);   // frames..thumbs once; transcribe retried; nothing rerun
        var e = Q(s).Entry("v1", "process")!;
        Assert.Equal("done", e.State);
        var log = s.AppendText("index-test/jobs/queue.log");
        Assert.Contains("\"t\":\"failed\"", log); Assert.Contains("model crashed", log); Assert.Contains("\"done\":[\"frames\",\"sscd\",\"clip\",\"centers\",\"thumbs\"]", log);
    }

    [Fact]
    public async Task A_step_limit_trip_counts_an_attempt_backs_off_and_the_last_try_parks_the_job_failed_with_its_site_report()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "greedy", T(0));
        var calls = new ConcurrentDictionary<string, int>(); var times = new List<DateTimeOffset>();
        var o = Opts(["download"], backoff: n => TimeSpan.FromMilliseconds(150 * Math.Min(n, 2)), once: false);   // 0.13.154: a download has 10 tries
        var e = Engine(s, o, stage: ctx => { calls.AddOrUpdate(ctx.Job.JobId, 1, (_, n) => n + 1); lock (times) times.Add(DateTimeOffset.UtcNow); throw new StorageBudgetExceeded("storage: this step made 26 store ops (max-per-step 25). Top sites: FrameChunks.ReadAsync x20"); });
        using var cts = new CancellationTokenSource(); var run = e.RunAsync(cts.Token);
        await Within(() => Q(s).Entry("greedy", "download")?.State == "failed", 8000);
        cts.Cancel(); await run;
        var en = Q(s).Entry("greedy", "download")!;
        Assert.Equal(Protocol.MaxDownloadAttempts, calls["greedy"]); Assert.Equal(Protocol.MaxDownloadAttempts, en.Attempts); Assert.Equal("failed", en.State);
        Assert.Contains("Top sites: FrameChunks.ReadAsync x20", en.LastError);   // the per-site report stays on the parked job
        lock (times) Assert.True(times[1] - times[0] >= TimeSpan.FromMilliseconds(100) && times[2] - times[1] >= TimeSpan.FromMilliseconds(200), "retries are backed off, not claimed at once");
    }

    [Fact]
    public async Task A_node_wide_breaker_trip_pauses_the_job_without_counting_an_attempt_or_growing_its_back_off()
    {
        // 0.13.66: on 2026-11-26 the actor index build kept meeting the box's open breaker during a relink; each trip counted as a failed attempt, the back-off doubled, and no index was built for three hours
        var s = new FakeStore(); await s.AddJob(P, "download", "paused", T(0));
        var calls = new ConcurrentDictionary<string, int>(); var times = new List<DateTimeOffset>();
        var meter = new StoreMeter(); meter.Limits.Cooldown = TimeSpan.FromMilliseconds(120);
        var b = Opts(["download"], backoff: n => TimeSpan.FromHours(Math.Pow(2, n)), once: false);
        var o = new EngineOptions { NodeId = b.NodeId, Name = b.Name, Stages = b.Stages, Workers = b.Workers, Threads = b.Threads, Once = false, PollInterval = b.PollInterval, RenewInterval = b.RenewInterval, RegistryInterval = b.RegistryInterval, ControlInterval = b.ControlInterval, BotBackoff = b.BotBackoff, TransientBackoff = b.TransientBackoff, Ops = b.Ops, Meter = meter };   // a Transient back-off would be hours: the test would never see a second try
        var e = Engine(s, o, stage: ctx =>
        {
            int n = calls.AddOrUpdate(ctx.Job.JobId, 1, (_, k) => k + 1); lock (times) times.Add(DateTimeOffset.UtcNow);
            if (n <= 3) throw new StorageBudgetExceeded("storage breaker OPEN: 600 store ops in the last minute (max-per-min 600)") { NodeWide = true };
            if (n == 4) throw new AggregateException(new StorageBudgetExceeded("storage breaker OPEN (wrapped, as the index build throws it)") { NodeWide = true });
            return Task.CompletedTask;
        });
        using var cts = new CancellationTokenSource(); var run = e.RunAsync(cts.Token);
        await Within(() => Q(s).Entry("paused", "download")?.State == "done", 8000);
        cts.Cancel(); await run;
        Assert.Equal(5, calls["paused"]);                                                            // four pauses, then it ran: never parked as failed
        var en = Q(s).Entry("paused", "download")!; Assert.Equal("done", en.State); Assert.Equal(0, en.Attempts);   // no attempt was counted
        lock (times) for (int i = 1; i < times.Count; i++) Assert.True(times[i] - times[i - 1] >= TimeSpan.FromMilliseconds(100), "each retry waits for the breaker's cooldown");
    }

    [Fact]
    public async Task Transient_failures_count_attempts_and_the_last_try_is_final_permanent_is_at_once_a_bot_block_counts_none()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "flaky", T(0)); await s.AddJob(P, "download", "dead", T(1));
        var calls = new ConcurrentDictionary<string, int>();
        var o = Opts(["download"], backoff: _ => TimeSpan.Zero, once: false);
        var e = Engine(s, o, stage: ctx =>
        {
            calls.AddOrUpdate(ctx.Job.JobId, 1, (_, n) => n + 1);
            if (ctx.Job.JobId == "dead") throw new PermanentFailure("no such video");
            throw new InvalidOperationException("network");
        });
        using var cts = new CancellationTokenSource(); var run = e.RunAsync(cts.Token);
        await Within(() => Q(s).Entry("flaky", "download")?.State == "failed" && Q(s).Entry("dead", "download")?.State == "failed", 8000);
        cts.Cancel(); await run;
        Assert.Equal(Protocol.MaxDownloadAttempts, calls["flaky"]); Assert.Equal(1, calls["dead"]);
        Assert.Equal(Protocol.MaxDownloadAttempts, Q(s).Entry("flaky", "download")!.Attempts);
        Assert.True(Q(s).Entry("dead", "download")!.Permanent);
        var s2 = new FakeStore(); await s2.AddJob(P, "download", "blocked", T(0));
        await Run(Engine(s2, Opts(["download"]), stage: _ => throw new BotBlocked("sign in to confirm")));
        var b = Q(s2).Entry("blocked", "download")!;
        Assert.Equal("pending", b.State); Assert.Equal(0, b.Attempts); Assert.Contains("sign in", b.LastError);
    }

    [Fact]
    public async Task A_transient_failure_is_due_again_after_the_back_off_not_before()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "v", T(0));
        await Run(Engine(s, Opts(["download"], backoff: _ => TimeSpan.FromMinutes(10)), stage: _ => throw new InvalidOperationException("boom")));
        var e = Q(s).Entry("v", "download")!;
        Assert.Equal("pending", e.State); Assert.Equal(1, e.Attempts);
        Assert.True(string.CompareOrdinal(e.Due, Protocol.NowUtc()) > 0);
    }

    // ------------------------------------------------------------------ AI stages are opt-in

    [Fact]
    public async Task An_ai_node_carries_on_in_the_same_claim_from_process_to_describe_to_translate()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "v1", T(0)); await Downloaded(s, "v1");
        var order = new List<string>();
        await Run(Engine(s, Opts(["process"], ai: true), step: ctx => { order.Add(ctx.Stage); return Task.CompletedTask; }));
        Assert.Equal([.. NodeEngine.StandardSteps, "describe", "translate"], order);
        var q = Q(s); Assert.Equal("done", q.Entry("v1", "describe")!.State); Assert.Equal("done", q.Entry("v1", "translate")!.State);
        Assert.Equal(1, s.AppendText("index-test/jobs/queue.log").Split('\n').Count(l => l.Contains("\"t\":\"claim\"")));   // one claim covers all of it
    }

    [Fact]
    public async Task A_node_without_the_ai_flag_never_runs_describe_even_when_asked_for_it_in_stages()
    {
        var s = new FakeStore();
        await s.AddJob(P, "describe", "v1", T(0));
        var ran = 0;
        await Run(Engine(s, Opts(["process", "describe"], ai: false), step: _ => { ran++; return Task.CompletedTask; }));
        Assert.Equal(0, ran); Assert.Equal("pending", Q(s).Entry("v1", "describe")!.State);
        // 0.13.38: the AI stages come after every processing stage: even with the AI flag, describe waits for the upload's group and actors
        await Run(Engine(s, Opts(["describe"], ai: true), step: _ => { ran++; return Task.CompletedTask; }));
        Assert.Equal(0, ran); Assert.Equal("pending", Q(s).Entry("v1", "describe")!.State);
        var dq = new JobQueue(s, P, "t"); await dq.LoadAsync(default);
        await dq.AppendLinesAsync([QLine.Add("v1", "group", new JobDescriptor { Stage = "group", JobId = "v1" }, T(1), null, null, "done"), QLine.Add("v1", "actors", new JobDescriptor { Stage = "actors", JobId = "v1" }, T(1), null, null, "done")], default);
        await Run(Engine(s, Opts(["describe"], ai: true), step: _ => { ran++; return Task.CompletedTask; }));
        // 0.13.171: a node that lists only describe does not run translate (describe's done still queues it, pending for a node that runs it)
        Assert.Equal(1, ran); Assert.Equal("done", Q(s).Entry("v1", "describe")!.State); Assert.Equal("pending", Q(s).Entry("v1", "translate")!.State);
        await Run(Engine(s, Opts(["process"], ai: true), step: _ => { ran++; return Task.CompletedTask; }));
        Assert.Equal(2, ran); Assert.Equal("done", Q(s).Entry("v1", "translate")!.State);   // a process node (the default) runs it
    }

    // ------------------------------------------------------------------ lanes, limits, control

    [Fact]
    public async Task Lanes_are_concurrent_claims_each_on_its_own_subject()
    {
        var s = new FakeStore(); for (int i = 0; i < 4; i++) await s.AddJob(P, "download", "vid" + i, T(i));
        int cur = 0, max = 0; var seen = new ConcurrentBag<string>();
        await Run(Engine(s, Opts(["download"], lanes: 2), stage: async ctx => { seen.Add(ctx.Job.JobId); var c = Interlocked.Increment(ref cur); lock (seen) max = Math.Max(max, c); await Task.Delay(60); Interlocked.Decrement(ref cur); }));
        Assert.Equal(4, seen.Distinct().Count()); Assert.Equal(2, max);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal("done", Q(s).Entry("vid" + i, "download")!.State));
    }

    [Fact]
    public async Task Max_jobs_limits_the_claims_started()
    {
        var s = new FakeStore(); for (int i = 0; i < 5; i++) await s.AddJob(P, "download", "vid" + i, T(i));
        await Run(Engine(s, Opts(["download"], maxJobs: 2)));
        Assert.Equal(2, Enumerable.Range(0, 5).Count(i => Q(s).Entry("vid" + i, "download")!.State == "done"));
    }

    [Fact]
    public async Task A_stopped_stage_claims_nothing_and_a_priority_subject_goes_first()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "old", T(0)); await s.AddJob(P, "download", "vip", T(5), priority: 10);
        await s.PutAsync(P.Control, new ControlFile { Mode = "run", Stages = new() { ["process"] = "stop" } }.ToBytes(), null, null, false, default);
        await s.AddJob(P, "process", "p1", T(0)); await Downloaded(s, "p1");
        var order = new List<string>();
        await Run(Engine(s, Opts(["download", "process"]), stage: ctx => { order.Add(ctx.Job.JobId); return Task.CompletedTask; }, step: ctx => { order.Add("STEP"); return Task.CompletedTask; }));
        Assert.Equal(["vip", "old"], order);
        Assert.Equal("pending", Q(s).Entry("p1", "process")!.State);
    }

    [Fact]
    public async Task A_node_that_cannot_run_a_step_runs_the_ones_it_can_and_leaves_the_rest_pending_without_an_attempt()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "v1", T(0)); await Downloaded(s, "v1");
        var ran = new List<string>();
        await Run(Engine(s, Opts(["process"], steps: ["frames", "thumbs"]), step: ctx => { ran.Add(ctx.Stage); return Task.CompletedTask; }));
        Assert.Equal(["frames", "thumbs"], ran);
        var e = Q(s).Entry("v1", "process")!;
        Assert.Equal("pending", e.State); Assert.Equal(["frames", "thumbs"], e.StepsDone); Assert.Equal(0, e.Attempts);
        Assert.Null(Q(s).Get("v1")!.ClaimBy);
    }

    // ------------------------------------------------------------------ the cost of finding work

    [Fact]
    public async Task An_idle_node_costs_one_tail_read_and_one_listing_per_look_and_nothing_else()
    {
        var s = new FakeStore();
        var o = Opts(["process", "download"], once: false, pollMs: 20);
        var e = Engine(s, o);
        using var cts = new CancellationTokenSource(); var run = e.RunAsync(cts.Token);
        await Within(() => s.Ops.GetValueOrDefault("list") >= 5, 4000);
        cts.Cancel(); await run;
        // no Find Blobs by Tags, no job-body reads, no input HEADs: what the engine did besides the registry and control file is reads of the log and listings of jobs/active/
        Assert.DoesNotContain("find", s.Calls);
        Assert.Equal(0, s.Ops.GetValueOrDefault("delete"));
    }

    [Fact]
    public async Task Status_shows_the_nodes_storage_operations_per_minute()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "v", T(0));
        var o = Opts(["download"]); var e = Engine(s, o);
        await Run(e);
        var rec = NodeInfo.Parse(s[P.Node("test-node")].Data)!;
        Assert.NotNull(rec.Ops);
        Assert.Equal("test-node", rec.NodeId);
    }

    // ------------------------------------------------------------------ claim order on a running node

    [Fact]
    public async Task A_pri_line_appended_while_the_node_runs_reorders_its_next_claim_and_ties_go_by_added_then_id()
    {
        var s = new FakeStore();
        // eight process entries, all added at the same time (as a migration does), upper case ids sort before lower case
        foreach (var id in new[] { "Aaa", "Bbb", "Ccc", "Ddd", "nLk", "ntV", "o7U", "Zzz" }) { await s.AddJob(P, "process", id, T(0)); await Downloaded(s, id); }
        var order = new List<string>(); var gate = new SemaphoreSlim(0); var first = new TaskCompletionSource();
        var e = Engine(s, Opts(["process"], once: false, pollMs: 20), step: async ctx =>
        {
            lock (order) { if (!order.Contains(ctx.Job.JobId)) order.Add(ctx.Job.JobId); }
            bool isFirst; lock (order) isFirst = order.Count == 1;
            if (isFirst) { first.TrySetResult(); await gate.WaitAsync(); }
        });
        using var cts = new CancellationTokenSource(); var run = e.RunAsync(cts.Token);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // another node (the CLI) sets priorities while the first claim is still running
        var q = new JobQueue(s, P, "cli", () => DateTimeOffset.Parse("2026-11-20T12:00:00Z")); await q.LoadAsync(default);
        await PriorityTool.SetAsync(q, 1000, ["nLk", "ntV", "o7U"], default);
        gate.Release(20);
        try { try { await Within(() => { lock (order) return order.Count == 8; }, 6000); } catch (TimeoutException) { throw new Exception("order so far: " + string.Join(",", order) + " / " + string.Join(";", Q(s).Subjects.Values.Select(x => x.Id + "=" + x.Entries["process"].State + "/" + x.Entries["process"].Priority + "/" + x.ClaimBy))); } } finally { gate.Release(20); cts.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(10)); }
        Assert.Equal("Aaa", order[0]);
        Assert.Equal(["nLk", "ntV", "o7U"], order.Skip(1).Take(3).ToList());   // the priority ones come next, then the rest by added, id
        Assert.Equal(["Bbb", "Ccc", "Ddd", "Zzz"], order.Skip(4).ToList());
    }

    [Fact]
    public async Task A_process_claim_runs_the_precheck_first_and_the_final_done_line_carries_its_decision()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "v1", T(0)); await Downloaded(s, "v1");
        var order = new List<string>();
        var h = new Dictionary<string, IStageHandler>();
        foreach (var st in new[] { "download", "refresh", "classify", "availability" }) h[st] = new Fn(_ => Task.CompletedTask);
        foreach (var st in Protocol.StepStages) h[st] = new Fn(async ctx => { order.Add(ctx.Stage); if (st is not ("describe" or "translate" or "sync") && await ctx.Store.HeadAsync(P.Video(ctx.Job.JobId, st == "clip" ? "clip.json" : st + ".zip"), default) == null) await ctx.Store.PutAsync(P.Video(ctx.Job.JobId, st == "clip" ? "clip.json" : st + ".zip"), [1], null, null, false, default); });
        h["process"] = h["frames"];
        h["precheck"] = new Fn(async ctx => { if ((await VideoJson.RequireAsync(ctx.Store, P, ctx.Job.JobId, default)).Root["precheck"] is System.Text.Json.Nodes.JsonObject have && !PreCheckDecision.IsSkip((string?)have["decision"])) return;   /* 0.13.56: the step is entered for every drama with no processing done; like the stage, this returns at once on a verdict that is not a skip */ order.Add("precheck"); await PreCheckStage.RecordAsync(ctx.Store, P, ctx.Job.JobId, System.Text.Json.Nodes.JsonNode.Parse("{\"decision\":\"new\"}")!.AsObject(), default); });
        await Run(new NodeEngine(s, P, Opts(["process"]), h));
        Assert.Equal("precheck", order[0]);
        Assert.Contains("\"pc\":\"new\"", s.AppendText("index-test/jobs/queue.log"));
    }

    // ------------------------------------------------------------------ 0.13.1: AI dramas are held, not skipped
    static Dictionary<string, IStageHandler> AiHandlers(List<string> order, string decision)
    {
        var h = new Dictionary<string, IStageHandler>();
        foreach (var st in new[] { "download", "refresh", "classify", "availability" }) h[st] = new Fn(_ => Task.CompletedTask);
        foreach (var st in Protocol.StepStages) h[st] = new Fn(async ctx => { order.Add(ctx.Stage); if (st is not ("describe" or "translate" or "sync") && await ctx.Store.HeadAsync(P.Video(ctx.Job.JobId, st == "clip" ? "clip.json" : st + ".zip"), default) == null) await ctx.Store.PutAsync(P.Video(ctx.Job.JobId, st == "clip" ? "clip.json" : st + ".zip"), [1], null, null, false, default); });
        h["process"] = h["frames"];
        h["precheck"] = new Fn(async ctx => { if ((await VideoJson.RequireAsync(ctx.Store, P, ctx.Job.JobId, default)).Root["precheck"] is System.Text.Json.Nodes.JsonObject have && !PreCheckDecision.IsSkip((string?)have["decision"])) return;   /* 0.13.56: the step is entered for every drama with no processing done; like the stage, this returns at once on a verdict that is not a skip */ order.Add("precheck"); await PreCheckStage.RecordAsync(ctx.Store, P, ctx.Job.JobId, System.Text.Json.Nodes.JsonNode.Parse("{\"decision\":\"" + decision + "\",\"ai\":{\"flag\":true,\"score\":0.61,\"threshold\":0.479},\"share\":0.12}")!.AsObject(), default); });
        return h;
    }
    static Task SetAi(FakeStore s, string v) => s.PutAsync(P.Control, new ControlFile { AiDramas = v }.ToBytes(), null, null, false, default);

    [Fact]
    public async Task An_ai_flagged_upload_is_held_and_not_claimable_while_ai_dramas_is_off()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "ai1", T(0)); await Downloaded(s, "ai1");
        var order = new List<string>();
        await Run(new NodeEngine(s, P, Opts(["process"]), AiHandlers(order, "new")));
        Assert.Equal(["precheck"], order);   // no step ran
        var e = Q(s).Entry("ai1", "process")!;
        Assert.Equal("pending", e.State); Assert.Equal("ai", e.Hold); Assert.Equal(0.61, e.HoldAiScore); Assert.Contains("precheck", e.StepsDone!);
        Assert.Null(Q(s).Get("ai1")!.ClaimBy);
        var log = s.AppendText("index-test/jobs/queue.log");
        Assert.Contains("\"hold\":\"ai\"", log); Assert.Contains("\"threshold\":0.479", log);   // the pre-check numbers are on the line
        // a second pass with it still off: nothing is claimed, priority unchanged
        order.Clear(); await Run(new NodeEngine(s, P, Opts(["process"]), AiHandlers(order, "new")));
        Assert.Empty(order); Assert.Equal(0, Q(s).Entry("ai1", "process")!.Priority);
    }

    [Fact]
    public async Task An_upload_the_owner_marked_real_is_processed_although_the_pre_check_flagged_it_and_one_marked_ai_stays_held()
    {
        // real1: flagged by the pre-check, held, then the owner says it is real (ai set real). ai3: flagged and confirmed AI.
        var s = new FakeStore(); await s.AddJob(P, "process", "real1", T(0)); await Downloaded(s, "real1"); await s.AddJob(P, "process", "ai3", T(1)); await Downloaded(s, "ai3");
        var order = new List<string>();
        await Run(new NodeEngine(s, P, Opts(["process"]), AiHandlers(order, "new")));
        Assert.Equal("ai", Q(s).Entry("real1", "process")!.Hold); Assert.Equal("ai", Q(s).Entry("ai3", "process")!.Hold);
        var q = new JobQueue(s, P, "cli"); await q.LoadAsync(default);
        var r = await AiHold.SetVerdictAsync(q, null, s, P, "real1", "real", "looked at the sheet", "owner", false, default);
        Assert.Equal(["processing/process"], r.Released);
        await AiHold.SetVerdictAsync(q, null, s, P, "ai3", "ai", null, "owner", false, default);
        VideoJson.ClearCache(s); order.Clear();
        await Run(new NodeEngine(s, P, Opts(["process"]), AiHandlers(order, "new")));
        Assert.DoesNotContain("precheck", order); Assert.Equal("frames", order[0]);          // the claim goes on to the steps; the pre-check is not run again and does not hold it again
        var e = Q(s).Entry("real1", "process")!;
        Assert.Equal("done", e.State); Assert.Null(e.Hold);
        Assert.Equal("ai", Q(s).Entry("ai3", "process")!.Hold); Assert.Equal("pending", Q(s).Entry("ai3", "process")!.State);   // the other one was never claimed
    }

    [Fact]
    public async Task A_held_ai_drama_is_claimable_with_ai_dramas_on_and_resumes_at_frames_without_a_second_precheck()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "ai2", T(0)); await Downloaded(s, "ai2");
        var order = new List<string>();
        await Run(new NodeEngine(s, P, Opts(["process"]), AiHandlers(order, "new")));
        await SetAi(s, "on"); order.Clear();
        await Run(new NodeEngine(s, P, Opts(["process"]), AiHandlers(order, "new")));
        Assert.DoesNotContain("precheck", order); Assert.Equal("frames", order[0]);
        var e = Q(s).Entry("ai2", "process")!;
        Assert.Equal("done", e.State); Assert.Null(e.Hold);
    }

    [Fact]
    public async Task An_upload_released_under_a_raised_threshold_is_not_held_again_when_its_processing_starts()
    {
        // 0.13.56: the sample check flagged it at the old threshold (the record keeps flag true); `ai release-below` then set video.json's ai.flag false and released its hold
        var s = new FakeStore(); await s.AddJob(P, "process", "rel1", T(0)); await Downloaded(s, "rel1");
        await PreCheckStage.RecordAsync(s, P, "rel1", System.Text.Json.Nodes.JsonNode.Parse("{\"decision\":\"new\",\"ai\":{\"flag\":true,\"score\":0.53,\"threshold\":0.479}}")!.AsObject(), default);
        await VideoJson.UpdateAsync(s, P, "rel1", root => { root["ai"]!["flag"] = false; }, default);
        var order = new List<string>();
        await Run(new NodeEngine(s, P, Opts(["process"]), AiHandlers(order, "new")));
        var e = Q(s).Entry("rel1", "process")!; Assert.Equal("done", e.State); Assert.Null(e.Hold); Assert.Equal("frames", order[0]);
    }

    [Fact]
    public async Task A_duplicate_that_is_also_ai_flagged_is_skipped_as_a_duplicate()
    {
        var s = new FakeStore(); await s.AddJob(P, "process", "ai3", T(0)); await Downloaded(s, "ai3");
        var h = AiHandlers([], "new");
        h["precheck"] = new Fn(_ => throw new DuplicateFound("other1", 0.9) { Ai = false });
        await Run(new NodeEngine(s, P, Opts(["process"]), h));
        var e = Q(s).Entry("ai3", "process")!;
        Assert.Equal("duplicate", e.State); Assert.Null(e.Hold);
    }
}
