namespace IndexNode.Tests;

/// <summary>0.13.208: a `claim` line for a subject whose queue has no `download` entry (seen on the check server after the 0.13.207 rollout: KeyNotFoundException 'download' in StageDeps.Materialize, 500 on /v1/sources/{id}/account) is "dependency not done: download": no entry is made, the replay goes on.</summary>
public class MaterializeMissingDownloadTests
{
    static readonly Paths P = new("index-test/");
    static string T(int m) => $"2026-12-11T20:{m:D2}:00Z";

    [Fact]
    public void Materialize_of_process_without_a_download_entry_returns_null_instead_of_throwing()
    {
        StageDeps.ResetWarned();
        var s = new QSubject { Id = "x" };
        Assert.Null(StageDeps.Materialize(s, "process", T(1)));
        Assert.Empty(s.Entries);
        s.Entries["download"] = new QEntry { Stage = "download", State = "done" };
        Assert.NotNull(StageDeps.Materialize(s, "process", T(1)));   // with its dependency the entry is made as before
    }

    [Fact]
    public void Replaying_such_a_claim_leaves_a_sane_state_and_the_lines_after_it_still_apply()
    {
        var st = new QueueState();
        st.Apply(QLine.Add("v", "describe", new JobDescriptor { Stage = "describe", JobId = "v" }, T(1), null, null, "done"));   // the subject exists with describe only
        st.Apply(new QLine { T = "claim", S = "v", By = "t4-1", Epoch = 7, At = T(2), Stages = ["process"] });
        var v = st.Get("v")!;
        Assert.Equal("t4-1", v.ClaimBy); Assert.Equal(7, v.Epoch);
        Assert.False(v.Entries.ContainsKey("process")); Assert.Equal("done", v.Entries["describe"].State);
        st.Apply(QLine.Add("w", "download", new JobDescriptor { Stage = "download", JobId = "w" }, T(3)));   // a later line still applies
        Assert.Equal("pending", st.Entry("w", "download")!.State);
        st.Apply(new QLine { T = "claim", S = "w", By = "t4-2", At = T(4), Stages = ["process"] }); // a subject with its download entry still materializes process
        Assert.NotNull(st.Entry("w", "process"));
    }

    [Fact]
    public async Task A_poll_over_a_log_holding_such_a_claim_completes_and_reads_the_rest()
    {
        var s = new FakeStore(); var q = new JobQueue(s, P, "t"); await q.LoadAsync(default);
        await q.AppendLinesAsync([
            QLine.Add("v", "describe", new JobDescriptor { Stage = "describe", JobId = "v" }, T(1), null, null, "done"),
            new QLine { T = "claim", S = "v", By = "t4-1", Epoch = 7, At = T(2), Stages = ["process"] },
            QLine.Add("w", "download", new JobDescriptor { Stage = "download", JobId = "w" }, T(3))], default);
        var reader = new JobQueue(s, P, "reader");   // a fresh node replays the whole log
        await reader.LoadAsync(default);
        Assert.Equal(0, await reader.PollAsync(default));
        Assert.Equal("done", reader.Read(x => x.Entry("v", "describe")!.State));
        Assert.Equal("pending", reader.Read(x => x.Entry("w", "download")!.State));
        Assert.Null(reader.Read(x => x.Entry("v", "process")));
    }

    [Fact]
    public void The_ready_view_still_says_dependency_not_done_and_materialize_logs_once_per_subject()
    {
        StageDeps.ResetWarned();
        var sw = new StringWriter(); var old = Log.Out;
        try
        {
            Log.Out = sw;
            var s = new QSubject { Id = "once" };
            StageDeps.Materialize(s, "process", T(1)); StageDeps.Materialize(s, "process", T(2));
            Assert.Single(sw.ToString().Split('\n').Where(l => l.Contains("once") && l.Contains("dependency not done: download")));
        }
        finally { Log.Out = old; }
    }
}
