using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.119 `sources halt` / `sources resume` (owner, 2026-12-01): everything of a source that is still waiting stops; what is finished stays; resume re-opens exactly what the halt stopped.</summary>
public class SourceHaltTests
{
    static readonly Paths P = new("index/");
    const string At = "2026-12-01T08:00:00Z";
    static QLine Add(string id, string stage, string? hold = null) => new() { T = "add", S = id, Stage = stage, Job = new JobDescriptor { Stage = stage, JobId = id, AddedAt = At }, At = At, Due = At, Hold = hold, AiScore = hold == null ? null : 0.7 };

    static async Task<(FakeStore S, JobQueue Full, JobQueue Work, JobQueue Proc)> SetUpAsync()
    {
        var s = new FakeStore();
        var full = new JobQueue(s, P.DownloadQueue, "t"); await full.LoadAsync(default);
        var work = new JobQueue(s, P.DownloadWork, "t"); await work.LoadAsync(default);
        var proc = new JobQueue(s, P, "t"); await proc.LoadAsync(default);
        // the source and five of its uploads: waiting for a sample, held as AI, already downloaded, another source's upload, waiting for processing
        await full.AppendLinesAsync([Add("ch-X", "refresh"), Add("wait", "sample"), Add("held", "download", "ai"), Add("done", "download"), Add("other", "sample"), Add("inproc", "download")], default);
        await full.AppendLinesAsync([new QLine { T = "done", S = "done", Stage = "download", State = "done", At = At }, new QLine { T = "done", S = "inproc", Stage = "download", State = "done", At = At }], default);
        await work.AppendLinesAsync([Add("wait", "sample"), Add("other", "sample")], default);
        await proc.AppendLinesAsync([Add("inproc", "process"), Add("other2", "process")], default);
        return (s, full, work, proc);
    }
    static readonly string[] Members = ["wait", "held", "done", "inproc", "never-queued"];

    [Fact]
    public async Task Halt_stops_every_waiting_entry_of_the_source_drops_its_work_items_and_leaves_finished_and_foreign_uploads_alone()
    {
        var (_, full, work, proc) = await SetUpAsync();
        var dry = await SourceHalt.HaltAsync(full, work, proc, "ch-X", Members, "owner: not our kind of channel", true, default);
        Assert.Equal((5, 2, 1, 1, 0, true), (dry.Members, dry.Download, dry.Work, dry.Process, dry.Claimed, dry.Source));
        Assert.Equal(["held", "inproc", "wait"], dry.Ids);
        Assert.Equal("pending", full.Read(st => st.Entry("wait", "sample")!.State));   // dry: nothing written
        var r = await SourceHalt.HaltAsync(full, work, proc, "ch-X", Members, "owner: not our kind of channel", false, default);
        Assert.Equal((2, 1, 1, true), (r.Download, r.Work, r.Process, r.Source));
        string err = "source halted: ch-X (owner: not our kind of channel)";
        foreach (var (q, id, stage) in new[] { (full, "wait", "sample"), (full, "held", "download"), (proc, "inproc", "process"), (full, "ch-X", "refresh") })
        {
            var e = q.Read(st => st.Entry(id, stage))!;
            Assert.Equal(("failed", true, err), (e.State, e.Permanent == true, e.LastError)); Assert.True(e.Final);
        }
        Assert.Equal("ai", full.Read(st => st.Entry("held", "download")!.Hold));            // the hold stays on the entry (resume brings it back held)
        Assert.Equal("done", full.Read(st => st.Entry("done", "download")!.State));        // what is downloaded stays as it is
        Assert.Equal("done", full.Read(st => st.Entry("inproc", "download")!.State));
        Assert.Equal("pending", full.Read(st => st.Entry("other", "sample")!.State));      // another source's upload
        Assert.Equal("pending", proc.Read(st => st.Entry("other2", "process")!.State));
        Assert.Null(work.Read(st => st.Get("wait"))); Assert.NotNull(work.Read(st => st.Get("other")));
        // a second run finds nothing left
        var again = await SourceHalt.HaltAsync(full, work, proc, "ch-X", Members, "owner: not our kind of channel", false, default);
        Assert.Equal((0, 0, 0, false), (again.Download, again.Work, again.Process, again.Source));
    }

    [Fact]
    public async Task A_claimed_upload_is_left_alone_and_counted()
    {
        var (_, full, work, proc) = await SetUpAsync();
        await full.AppendLinesAsync([new QLine { T = "claim", S = "wait", By = "node-1", Epoch = 1, At = At, Stages = ["sample"] }], default);
        var r = await SourceHalt.HaltAsync(full, work, proc, "ch-X", Members, null, false, default);
        Assert.Equal(1, r.Claimed); Assert.Equal("pending", full.Read(st => st.Entry("wait", "sample")!.State));
        Assert.Equal("failed", full.Read(st => st.Entry("held", "download")!.State));
    }

    [Fact]
    public async Task With_claimed_a_claim_left_behind_is_ended_and_its_upload_stopped()
    {
        var (_, full, work, proc) = await SetUpAsync();
        await full.AppendLinesAsync([new QLine { T = "claim", S = "wait", By = "gone-node", Epoch = 1, At = At, Stages = ["sample"] }], default);
        var r = await SourceHalt.HaltAsync(full, work, proc, "ch-X", Members, null, false, default, claimedToo: true);
        Assert.Equal(0, r.Claimed); Assert.Contains("wait", r.Ids);
        Assert.Equal("failed", full.Read(st => st.Entry("wait", "sample")!.State)); Assert.Null(full.Read(st => st.Get("wait")!.ClaimBy));
        // 0.13.122: a claim left behind on the WORK queue item is dropped with it
        var (_, full2, work2, proc2) = await SetUpAsync();
        await work2.AppendLinesAsync([new QLine { T = "claim", S = "wait", By = "gone-node", Epoch = 1, At = At, Stages = ["sample"] }], default);
        Assert.Equal((1, 0), ((await SourceHalt.HaltAsync(full2, work2, proc2, "ch-X", Members, null, true, default)).Claimed, 0));
        var r2 = await SourceHalt.HaltAsync(full2, work2, proc2, "ch-X", Members, null, false, default, claimedToo: true);
        Assert.Equal((0, 1), (r2.Claimed, r2.Work)); Assert.Null(work2.Read(st => st.Get("wait")));
    }

    [Fact]
    public async Task Resume_reopens_exactly_what_the_halt_stopped_and_lists_the_source_again()
    {
        var (_, full, work, proc) = await SetUpAsync();
        // an upload of the source that failed for its own reason before the halt: resume must not touch it
        await full.AppendLinesAsync([Add("own", "download"), new QLine { T = "failed", S = "own", Stage = "download", State = "failed", Error = "classify: short 37 min", Permanent = true, At = At }], default);
        var members = Members.Append("own").ToArray();
        await SourceHalt.HaltAsync(full, work, proc, "ch-X", members, "reason", false, default);
        // a different source's halt on an upload both list is not this source's to undo
        await full.AppendLinesAsync([Add("shared", "sample"), new QLine { T = "failed", S = "shared", Stage = "sample", State = "failed", Error = SourceHalt.Error("ch-Y"), Permanent = true, At = At }], default);
        var r = await SourceHalt.ResumeAsync(full, proc, "ch-X", members.Append("shared").ToArray(), false, default);
        Assert.Equal((3, 1, true), (r.Download, r.Process, r.Source)); Assert.Equal(["held", "inproc", "wait"], r.Ids);
        Assert.Equal("pending", full.Read(st => st.Entry("wait", "sample")!.State)); Assert.Null(full.Read(st => st.Entry("wait", "sample")!.LastError));
        var held = full.Read(st => st.Entry("held", "download"))!; Assert.Equal(("pending", "ai"), (held.State, held.Hold));
        Assert.Equal("pending", proc.Read(st => st.Entry("inproc", "process")!.State)); Assert.Equal("pending", full.Read(st => st.Entry("ch-X", "refresh")!.State));
        Assert.Equal("failed", full.Read(st => st.Entry("own", "download")!.State)); Assert.Equal("failed", full.Read(st => st.Entry("shared", "sample")!.State));
    }
}
