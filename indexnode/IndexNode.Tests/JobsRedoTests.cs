namespace IndexNode.Tests;

/// <summary>`jobs redo`: a done entry of one stage goes pending again by one appended retry line; not-done entries are refused with the reason; other stages stay as they are.</summary>
public class JobsRedoTests
{
    static readonly Paths P = new("index-test/");
    sealed class Fn(Func<JobContext, Task> f) : IStageHandler { public Task RunAsync(JobContext ctx) => f(ctx); }
    static string T(int minute) => $"2026-11-20T08:{minute:D2}:00Z";
    static readonly Dictionary<string, string> Plain = new();

    static async Task<(FakeStore, JobQueue)> DoneDescribe(params string[] ids)
    {
        var s = new FakeStore(); var q = new JobQueue(s, P, "t", () => DateTimeOffset.Parse("2026-11-20T12:00:00Z")); await q.LoadAsync(default);
        var lines = new List<QLine>();
        foreach (var id in ids)
            foreach (var st in new[] { "group", "actors", "describe", "translate" })
                lines.Add(QLine.Add(id, st, new JobDescriptor { Stage = st, JobId = id }, T(1), null, null, st == "translate" ? "pending" : "done"));
        await q.AppendLinesAsync(lines, default); await q.LoadAsync(default);
        return (s, q);
    }

    [Fact]
    public async Task A_done_describe_goes_pending_and_the_describe_stage_claims_it_again()
    {
        var (s, q) = await DoneDescribe("v1");
        var ran = new List<string>();
        var res = await Redo.RunAsync(q, "describe", ["v1"], null, "fix-up missing", false, T(30), default);
        Assert.Equal(["v1"], res.Reopened); Assert.Empty(res.Refused);
        var st = s.Replay(P.Prefix); Assert.Equal("pending", st.Entry("v1", "describe")!.State);
        var h = new Dictionary<string, IStageHandler>(); foreach (var stage in Protocol.StepStages) h[stage] = new Fn(ctx => { if (stage == "describe") ran.Add(ctx.Job.JobId); return Task.CompletedTask; });
        h["process"] = h["frames"]; foreach (var stage in new[] { "download", "refresh", "classify", "availability" }) h[stage] = new Fn(_ => Task.CompletedTask);
        var o = new EngineOptions { NodeId = "n", Name = "n", Stages = ["describe"], Workers = 1, Threads = 4, Once = true, AiStages = true, PollInterval = TimeSpan.FromMilliseconds(30), RenewInterval = TimeSpan.FromMilliseconds(40), RegistryInterval = TimeSpan.FromMilliseconds(100), ControlInterval = TimeSpan.FromMilliseconds(40), BotBackoff = TimeSpan.FromHours(1), TransientBackoff = _ => TimeSpan.Zero, Ops = new OpCounter() };
        await new NodeEngine(s, P, o, h).RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(["v1"], ran); Assert.Equal("done", s.Replay(P.Prefix).Entry("v1", "describe")!.State);
    }

    [Fact]
    public async Task Redo_only_appends_one_retry_line_per_id_and_rewrites_nothing()
    {
        var (s, q) = await DoneDescribe("v1", "v2");
        var before = s.AppendText("index-test/jobs/queue.log");
        var res = await Redo.RunAsync(q, "describe", ["v1", "v2"], null, null, false, T(30), default);
        var after = s.AppendText("index-test/jobs/queue.log");
        Assert.StartsWith(before, after);   // the old lines are untouched: only appended to
        var added = after[before.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, added.Length); Assert.All(added, l => Assert.Contains("\"t\":\"retry\"", l)); Assert.All(added, l => Assert.Contains("\"st\":\"describe\"", l));
        Assert.Equal(2, res.Reopened.Count);
    }

    [Fact]
    public async Task An_entry_that_is_not_done_is_refused_with_its_state_and_nothing_is_written()
    {
        var (s, q) = await DoneDescribe("v1");
        await q.AppendLinesAsync([QLine.Add("v2", "describe", new JobDescriptor { Stage = "describe", JobId = "v2" }, T(1))], default); await q.LoadAsync(default);   // pending
        var before = s.AppendText("index-test/jobs/queue.log");
        var res = await Redo.RunAsync(q, "describe", ["v2", "nope"], null, null, false, T(30), default);
        Assert.Empty(res.Reopened); Assert.Equal(["v2", "nope"], res.Refused);
        Assert.Contains(res.Lines, l => l.Contains("v2") && l.Contains("pending, not done"));
        Assert.Contains(res.Lines, l => l.Contains("nope") && l.Contains("no describe entry"));
        Assert.Equal(before, s.AppendText("index-test/jobs/queue.log"));
        Assert.Equal("done", s.Replay(P.Prefix).Entry("v1", "describe")!.State);
    }

    [Fact]
    public async Task Redo_of_describe_leaves_the_other_stages_of_the_upload_alone()
    {
        var (s, q) = await DoneDescribe("v1");
        var was = s.Replay(P.Prefix);
        await Redo.RunAsync(q, "describe", ["v1"], null, null, false, T(30), default);
        var now = s.Replay(P.Prefix);
        foreach (var st in new[] { "group", "actors", "translate" }) { Assert.Equal(was.Entry("v1", st)!.State, now.Entry("v1", st)!.State); Assert.Equal(was.Entry("v1", st)!.Priority, now.Entry("v1", st)!.Priority); }
        Assert.Equal("pending", now.Entry("v1", "describe")!.State);
    }

    [Fact]
    public async Task A_priority_is_set_on_the_reopened_entry_and_a_dry_run_writes_nothing()
    {
        var (s, q) = await DoneDescribe("v1");
        var before = s.AppendText("index-test/jobs/queue.log");
        var dry = await Redo.RunAsync(q, "describe", ["v1"], 900, null, true, T(30), default);
        Assert.Single(dry.Reopened); Assert.Equal(before, s.AppendText("index-test/jobs/queue.log"));
        await Redo.RunAsync(q, "describe", ["v1"], 900, null, false, T(30), default);
        var e = s.Replay(P.Prefix).Entry("v1", "describe")!; Assert.Equal("pending", e.State); Assert.Equal(900, e.Priority);
    }
}
