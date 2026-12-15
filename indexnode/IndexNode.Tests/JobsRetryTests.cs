namespace IndexNode.Tests;

/// <summary>`jobs retry` (0.13.208): --ids/--job select strictly those subjects, --stage is required with them, --dry-run reads only, the bare form needs --all.</summary>
public class JobsRetryTests
{
    static readonly Paths P = new("index-test/");
    const string Log = "index-test/jobs/queue.log";
    static string T(int minute) => $"2026-11-20T08:{minute:D2}:00Z";

    static QLine Fail(string id, string stage, string? reason = null) => new() { T = "failed", S = id, Stage = stage, State = "failed", Error = reason ?? "boom", Attempt = 9, At = T(5) };

    /// <summary>a, b: describe failed; c: describe done; d: describe pending; e: describe failed with a classify: reason; f: group failed (other stage) and describe failed.</summary>
    static async Task<FakeStore> Seed()
    {
        var s = new FakeStore(); var q = new JobQueue(s, P, "t", () => DateTimeOffset.Parse("2026-11-20T12:00:00Z")); await q.LoadAsync(default);
        var lines = new List<QLine>();
        foreach (var id in new[] { "a", "b", "c", "d", "e", "f" }) foreach (var st in new[] { "group", "describe" }) lines.Add(QLine.Add(id, st, new JobDescriptor { Stage = st, JobId = id, Reason = id == "e" && st == "describe" ? "classify: not a drama" : null }, T(1), null, null, id == "d" && st == "describe" ? "pending" : "done"));
        await q.AppendLinesAsync(lines, default);
        await q.AppendLinesAsync([Fail("a", "describe"), Fail("b", "describe"), Fail("e", "describe"), Fail("f", "describe"), Fail("f", "group"), Fail("a", "group")], default);
        await q.LoadAsync(default);
        return s;
    }

    static async Task<(int Code, List<string> Out, List<string> Err)> Run(FakeStore s, params string[] argv)
    {
        var o = new List<string>(); var e = new List<string>();
        var code = await Retry.RunAsync(Args.Parse(new[] { "retry" }.Concat(argv)), s, P, o.Add, e.Add);
        return (code, o, e);
    }

    [Fact]
    public void The_ids_file_skips_blank_lines_and_comments_trims_and_drops_duplicates()
    {
        Assert.Equal(["a", "b c", "d"], Retry.ParseIds(["# failed describe", "", "  a  ", "b c", "a", "   ", "  # note", "d", "\t"]));
    }

    [Fact]
    public async Task Ids_select_strictly_those_subjects_and_leave_other_failed_entries_alone()
    {
        var s = await Seed();
        var (code, _, _) = await Run(s, "--stage", "describe", "--job", "a");
        Assert.Equal(0, code);
        var st = s.Replay(P.Prefix);
        Assert.Equal("pending", st.Entry("a", "describe")!.State);
        Assert.Equal("failed", st.Entry("b", "describe")!.State);   // another subject, same stage
        Assert.Equal("failed", st.Entry("a", "group")!.State);      // same subject, another stage
        Assert.Equal("failed", st.Entry("f", "describe")!.State);
        Assert.Equal("failed", st.Entry("f", "group")!.State);
    }

    [Fact]
    public async Task An_ids_file_works_and_a_job_with_no_failed_entry_is_refused_and_reported_while_the_rest_go()
    {
        var s = await Seed(); var f = Path.Combine(Path.GetTempPath(), "retry-ids-" + Guid.NewGuid().ToString("N") + ".txt");   // temp is the Q: config dir's job on the real machine; the test only needs a file
        File.WriteAllText(f, "# group 2\n\na\nc\nd\ne\nnope\nb\n");
        try
        {
            var (code, o, _) = await Run(s, "--stage", "describe", "--ids", f);   // --ids FILE: the file is the first positional (ids is a flag)
            Assert.Equal(1, code);
            var st = s.Replay(P.Prefix);
            Assert.Equal("pending", st.Entry("a", "describe")!.State); Assert.Equal("pending", st.Entry("b", "describe")!.State);
            Assert.Equal("done", st.Entry("c", "describe")!.State); Assert.Equal("pending", st.Entry("d", "describe")!.State);
            Assert.Equal("failed", st.Entry("e", "describe")!.State);   // classify: stays with the classifier
            Assert.Contains(o, l => l.Contains("c") && l.Contains("done, not failed"));
            Assert.Contains(o, l => l.Contains("nope") && l.Contains("no describe entry"));
            Assert.Contains(o, l => l.Contains("e") && l.Contains("classify:"));
            Assert.Contains(o, l => l.StartsWith("2 job(s) moved back to pending, 4 refused"));
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public async Task Ids_without_a_stage_are_refused_with_exit_2_and_nothing_is_written()
    {
        var s = await Seed(); var before = s.AppendText(Log);
        var (code, _, err) = await Run(s, "--job", "a");
        Assert.Equal(2, code); Assert.Contains("--stage", string.Join("\n", err));
        Assert.Equal(before, s.AppendText(Log));
    }

    [Fact]
    public async Task A_dry_run_prints_the_queue_and_the_retry_line_per_id_and_makes_zero_appends()
    {
        var s = await Seed(); var before = s.AppendText(Log); var keys = s.Blobs.Keys.OrderBy(x => x).ToList();
        s.Calls.Clear(); var opsBefore = s.Ops.ToDictionary(k => k.Key, k => k.Value);
        var (code, o, _) = await Run(s, "--stage", "describe", "--dry-run", "--why", "group 2", "--job", "a", "c");
        Assert.Equal(1, code);   // c is refused
        Assert.Contains(o, l => l.StartsWith("would retry describe/a in the processing queue: ") && l.Contains("\"t\":\"retry\"") && l.Contains("\"s\":\"a\"") && l.Contains("\"st\":\"describe\"") && l.Contains("\"due\"") && l.Contains("\"at\"") && l.Contains("jobs retry: group 2"));
        Assert.Contains(o, l => l == "1 would be retried, 1 refused (dry run: nothing written)");
        Assert.Equal(before, s.AppendText(Log)); Assert.Equal(keys, s.Blobs.Keys.OrderBy(x => x).ToList());
        foreach (var k in new[] { "append", "put", "create", "delete" }) Assert.Equal(opsBefore.GetValueOrDefault(k), s.Ops.GetValueOrDefault(k));
        Assert.Equal("failed", s.Replay(P.Prefix).Entry("a", "describe")!.State);
    }

    [Fact]
    public async Task A_dry_run_on_a_queue_that_has_not_loaded_a_snapshot_creates_nothing()
    {
        var s = new FakeStore();
        var q = await JobQueue.OpenAsync(s, P, "cli", false, default, readOnly: true);
        Assert.Empty(s.Blobs);
        await Assert.ThrowsAsync<InvalidOperationException>(() => q.AppendLinesAsync([QLine.Add("x", "describe", new JobDescriptor { Stage = "describe", JobId = "x" }, T(1))], default));
        Assert.Empty(s.Blobs);
    }

    [Fact]
    public async Task The_bare_form_needs_all_otherwise_usage_and_exit_2_and_with_all_every_failed_entry_goes_back()
    {
        var s = await Seed(); var before = s.AppendText(Log);
        var (code, _, err) = await Run(s);
        Assert.Equal(2, code); Assert.Contains("--all", string.Join("\n", err)); Assert.Contains("jobs retry", string.Join("\n", err));
        Assert.Equal(before, s.AppendText(Log));
        (code, _, _) = await Run(s, "--stage", "describe");   // a stage alone is still unselective
        Assert.Equal(2, code); Assert.Equal(before, s.AppendText(Log));
        (code, var o, _) = await Run(s, "--all", "--dry-run"); Assert.Equal(0, code); Assert.Equal(before, s.AppendText(Log)); Assert.Contains(o, l => l.Contains("would be retried"));
        (code, _, _) = await Run(s, "--all"); Assert.Equal(0, code);
        var st = s.Replay(P.Prefix);
        foreach (var (id, stage) in new[] { ("a", "describe"), ("b", "describe"), ("f", "describe"), ("f", "group"), ("a", "group") }) Assert.Equal("pending", st.Entry(id, stage)!.State);
        Assert.Equal("failed", st.Entry("e", "describe")!.State);
    }

    [Fact]
    public async Task One_subject_with_no_ids_still_works_as_before()
    {
        var s = await Seed();
        var (code, _, _) = await Run(s, "a", "--stage", "describe");
        Assert.Equal(0, code);
        var st = s.Replay(P.Prefix); Assert.Equal("pending", st.Entry("a", "describe")!.State); Assert.Equal("failed", st.Entry("a", "group")!.State); Assert.Equal("failed", st.Entry("b", "describe")!.State);
    }
}
