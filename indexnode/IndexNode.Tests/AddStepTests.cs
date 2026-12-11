using System.Text;

namespace IndexNode.Tests;

/// <summary>2026-12-11: clip is a default step (after sscd, on the GPU phase) and "jobs add-step clip" re-opens only finished uploads with no current clip output.</summary>
[Collection("console")]
public class AddStepTests
{
    static readonly Paths P = new("index-test/");
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-11T12:00:00Z");

    [Fact]
    public void Clip_is_a_default_step_right_after_sscd_and_in_the_ingest_and_full_sets()
    {
        Assert.Equal(["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "ocrsubs"], Protocol.DefaultSteps);
        Assert.Equal(Array.IndexOf(Protocol.DefaultSteps, "sscd") + 1, Array.IndexOf(Protocol.DefaultSteps, "clip"));
        Assert.Equal(Array.IndexOf(ProcessStage.FullSteps, "sscd") + 1, Array.IndexOf(ProcessStage.FullSteps, "clip"));
        Assert.Contains("clip", Protocol.IngestStepStages); Assert.DoesNotContain("dino", Protocol.IngestStepStages);
        Assert.Equal(Array.IndexOf(NodeEngine.StandardSteps, "sscd") + 1, Array.IndexOf(NodeEngine.StandardSteps, "clip"));
        Assert.DoesNotContain("clip", NodeEngine.CheckedSteps);   // no stage zip: its marker is clip.json
        Assert.Contains("clip", GpuRouting.GpuStages); Assert.Contains("clip", GpuRouting.MarkerStages);
        Assert.True(ProcessStage.CanRun(JobDescriptor.NewProcess("x"), ["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "ocrsubs"]));
        Assert.False(ProcessStage.CanRun(JobDescriptor.NewProcess("x"), ["frames", "sscd", "centers", "thumbs", "transcribe", "ocrsubs"]));   // a node that cannot run clip (no model, no auto-download) skips the job unattempted
    }

    [Fact]
    public void On_a_CUDA_node_clip_joins_the_GPU_phase_and_takes_the_lock_only_in_its_section()
    {
        Assert.Equal(["frames", "sscd", "clip", "transcribe", "ocrsubs", "cast", "centers", "thumbs", "sync"],
            GpuGate.PhaseOrder(["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "ocrsubs", "cast", "sync"]));
        Assert.Contains("clip", GpuGate.Sectioned);   // else the whole-step lock would wait on the section the handler takes
    }

    static byte[] Marker(string model, int frames) => Encoding.UTF8.GetBytes("{\"v\":2,\"model\":\"" + model + "\",\"dim\":" + Clip.Dim + ",\"frames\":" + frames + "}");

    static async Task<(FakeStore, JobQueue)> Seed()
    {
        var s = new FakeStore(); var q = new JobQueue(s, P, "cli", () => T0); await q.LoadAsync(default);
        var lines = new List<QLine>(); var at = Protocol.Utc(T0);
        async Task Upload(string id, bool finished, bool frames, byte[]? clip)
        {
            var j = JobDescriptor.NewProcess(id); j.AddedAt = at;
            lines.Add(new QLine { T = "enter", S = id, Data = "full", At = at }); lines.Add(QLine.Add(id, "process", j, at));
            if (finished) lines.Add(new QLine { T = "done", S = id, Stage = "process", Fin = true, At = at });
            if (frames) await s.PutAsync(P.Video(id, "frames.zip"), [1], null, null, false, default);
            if (clip != null) await s.PutAsync(P.Video(id, "clip.json"), clip, null, null, false, default);
        }
        await Upload("a1", true, true, null); await Upload("a2", true, true, null); await Upload("a3", true, true, null);   // missing: selected
        await Upload("cur", true, true, Marker(Clip.ModelId, 100));                                                     // current: left alone
        await Upload("old", true, true, Marker("some-other-model", 100));                                               // another model: selected
        await Upload("noframes", true, false, null);                                                                    // nothing to read
        await Upload("busy", false, true, null);                                                                        // in progress
        await q.AppendLinesAsync(lines, default);
        return (s, q);
    }

    [Fact]
    public async Task Dry_run_counts_and_lists_examples_and_writes_nothing()
    {
        var (s, q) = await Seed(); int appends = s.Ops.GetValueOrDefault("append");
        var r = await AddStep.RunAsync(q, s, P, "clip", true, null, AddStep.DefaultPriority, default);
        Assert.Equal((7, 6, 4, 3, 1, 1, 1, 1), (r.Subjects, r.Processed, r.Selected, r.Missing, r.OtherModel, r.AlreadyCurrent, r.NoFrames, r.InProgress));
        Assert.Equal(["a1 (no clip output)", "a2 (no clip output)", "a3 (no clip output)", "old (clip marker for another model)"], r.Examples);
        Assert.Equal(appends, s.Ops.GetValueOrDefault("append")); Assert.Contains("dry run", r.Text());
        Assert.Equal("done", q.Read(st => st.Entry("a1", "process")!.State));
    }

    [Fact]
    public async Task Real_run_reopens_only_the_clip_step_below_normal_priority_leaves_done_uploads_alone_and_is_idempotent()
    {
        var (s, q) = await Seed(); int appends = s.Ops.GetValueOrDefault("append");
        var r = await AddStep.RunAsync(q, s, P, "clip", false, null, -100, default);
        Assert.Equal(4, r.Selected); Assert.Equal(1, s.Ops.GetValueOrDefault("append") - appends);   // one batched append
        var st = s.Replay(P.Prefix);
        foreach (var id in new[] { "a1", "a2", "a3", "old" })
        {
            var e = st.Entry(id, "process")!; Assert.Equal("pending", e.State); Assert.Equal(-100, e.Priority);
            Assert.DoesNotContain("clip", e.StepsDone!); Assert.Equal(NodeEngine.StandardSteps.Where(x => x != "clip"), e.StepsDone);   // every other step stays done
        }
        foreach (var id in new[] { "cur", "noframes" }) { Assert.Equal("done", st.Entry(id, "process")!.State); Assert.Equal(0, st.Entry(id, "process")!.Priority); }
        Assert.Equal("pending", st.Entry("busy", "process")!.State);
        Assert.Equal(0, (await AddStep.RunAsync(q, s, P, "clip", false, null, -100, default)).Selected);   // the re-opened ones are in progress now
    }

    [Fact]
    public async Task Limit_takes_the_first_N_and_reports_the_rest()
    {
        var (s, q) = await Seed();
        var r = await AddStep.RunAsync(q, s, P, "clip", false, 2, -100, default);
        Assert.Equal((2, 2), (r.Selected, r.Limited));
        var st = s.Replay(P.Prefix);
        Assert.Equal("pending", st.Entry("a1", "process")!.State); Assert.Equal("pending", st.Entry("a2", "process")!.State); Assert.Equal("done", st.Entry("a3", "process")!.State);
        await Assert.ThrowsAsync<ArgumentException>(() => AddStep.RunAsync(q, s, P, "sscd", true, null, -100, default));
    }

    [Fact]
    public void Ops_estimate_is_a_list_a_read_per_existing_marker_and_one_append_per_500()
    {
        Assert.Equal(40 + 10 + 3, AddStep.EstimateOps(8000, 10, 1500));
    }
}
