using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.157 `ai rule-holds`: the two-probe rule on the AI holds checked before 0.13.144.</summary>
public class AiRuleHoldsTests
{
    static readonly Paths P = new("index/");
    static readonly PreCheckSettings S = new();
    static double Real(double below) => below / 2;
    static double AiOf(double from) => (from + 1) / 2;
    static double Mid(double a, double b) => (a + b) / 2;
    static readonly double FaceReal = Real(S.AiFaceReal), FaceAi = AiOf(S.AiFaceAi), FaceUnsure = Mid(S.AiFaceReal, S.AiFaceAi);
    static readonly double FrameReal = Real(S.AiFlag), FrameAi = AiOf(S.AiFrameAi), FrameUnsure = Mid(S.AiFlag, S.AiFrameAi);
    static AiFaceResult Face(double? score) => new(score, score == null ? 0 : 2, score == null ? 0 : 30, score == null ? [] : [score.Value], AiFaceProbe.ModelId);

    static QLine Add(string id, string at) => new() { T = "add", S = id, Stage = "download", Job = new JobDescriptor { Stage = "download", JobId = id, AddedAt = at }, At = at, Due = at, Hold = "ai", AiScore = 0.7 };

    static async Task Doc(IStore s, string id, double frame, string? model = PreCheckSettings.AiModel, string? verdict = null, string? verdictBy = null, string? rule = null, string? channel = null)
        => await VideoJson.UpdateAsync(s, P, id, r =>
        {
            r["youtube"] = new JsonObject { ["title"] = "t " + id, ["channel"] = channel ?? "ch-" + id, ["channelId"] = channel ?? "ch-" + id };
            VideoJson.SetAi(r, frame, true, "precheck"); var ai = (JsonObject)r["ai"]!;
            if (model != null) r["precheck"] = new JsonObject { ["ai"] = new JsonObject { ["model"] = model, ["score"] = frame } };
            if (verdict != null) { ai["verdict"] = verdict; ai["verdictBy"] = verdictBy ?? "owner"; }
            if (rule != null) ai["rule"] = rule;
        }, default);

    static async Task<(JobQueue Proc, JobQueue Dl)> Queues(FakeStore s, params (string Id, string At)[] holds)
    {
        var proc = new JobQueue(s, P, "t"); await proc.LoadAsync(default);
        var dl = new JobQueue(s, P.DownloadQueue, "t"); await dl.LoadAsync(default);
        await dl.AppendLinesAsync(holds.Select(h => Add(h.Id, h.At)).ToList(), default); VideoJson.ClearCache(s);
        return (proc, dl);
    }

    static async Task<string?> HoldOf(JobQueue q, string id) { await q.PollAsync(default); return q.Read(st => st.Entry(id, "download")?.Hold); }

    [Fact]
    public void The_outcome_is_exactly_the_rule()
    {
        foreach (double? face in new double?[] { null, FaceReal, FaceUnsure, FaceAi, S.AiFaceReal, S.AiFaceAi })
            foreach (double? frame in new double?[] { null, FrameReal, FrameUnsure, FrameAi, S.AiFlag, S.AiFrameAi })
                Assert.Equal(AiRule.Decide(face, frame, S), AiRuleHolds.Decide(Face(face), frame, S));
        Assert.Equal(AiRule.Release, AiRuleHolds.Decide(Face(FaceReal), FrameUnsure, S));
        Assert.Equal(AiRule.Ai, AiRuleHolds.Decide(Face(FaceAi), null, S));
        Assert.Equal(AiRule.Held, AiRuleHolds.Decide(Face(FaceAi), FrameReal, S));
        Assert.Equal(AiRule.Held, AiRuleHolds.Decide(Face(null), FrameUnsure, S));
    }

    [Fact]
    public async Task Holds_with_a_verdict_or_the_rule_are_skipped_and_never_changed()
    {
        var s = new FakeStore();
        await Doc(s, "owner", FrameAi, verdict: "ai"); await Doc(s, "ruled", FrameAi, rule: AiRule.Held); await Doc(s, "todo", FrameUnsure);
        var (proc, dl) = await Queues(s, ("owner", "2026-11-01T00:00:00Z"), ("ruled", "2026-11-02T00:00:00Z"), ("todo", "2026-11-03T00:00:00Z"));
        var asked = new List<string>();
        var job = new AiRuleHolds(s, P, S, (id, _) => { asked.Add(id); return Task.FromResult<AiFaceResult?>(Face(FaceReal)); });
        var r = await job.RunAsync(proc, dl, false, 100, null, TimeSpan.Zero, null, default);
        Assert.Equal((3, 1, 1, 1), (r.Holds, r.WithVerdict, r.WithRule, r.Candidates)); Assert.Equal(["todo"], asked);
        VideoJson.ClearCache(s);
        var owner = (JsonObject)(await VideoJson.ReadAsync(s, P, "owner", default))!.Root["ai"]!;
        Assert.Equal(("ai", "owner"), ((string)owner["verdict"]!, (string)owner["verdictBy"]!)); Assert.Null(owner["rule"]);
        Assert.Equal("ai", await HoldOf(dl, "owner")); Assert.Empty(r.Contradictions);
    }

    [Fact]
    public async Task A_dry_run_writes_nothing()
    {
        var s = new FakeStore();
        await Doc(s, "rel", FrameUnsure); await Doc(s, "ai", FrameAi); await Doc(s, "held", FrameUnsure); await Doc(s, "nosample", FrameUnsure);
        var (proc, dl) = await Queues(s, ("rel", "2026-11-01T00:00:00Z"), ("ai", "2026-11-02T00:00:00Z"), ("held", "2026-11-03T00:00:00Z"), ("nosample", "2026-11-04T00:00:00Z"));
        var ro = new OpCountingStore(s, readOnly: true); VideoJson.ClearCache(s);
        var faces = new Dictionary<string, double?> { ["rel"] = FaceReal, ["ai"] = FaceUnsure, ["held"] = FaceUnsure };
        var before = s.Ops.ToDictionary(kv => kv.Key, kv => kv.Value);
        long lines = dl.Read(st => st.Lines);
        var job = new AiRuleHolds(ro, P, S, (id, _) => Task.FromResult(faces.TryGetValue(id, out var f) ? Face(f) : null));
        var r = await job.RunAsync(proc, dl, true, 100, null, TimeSpan.Zero, null, default);
        Assert.Equal(lines, dl.Read(st => st.Lines));   // no queue line
        Assert.Equal((1, 1, 1, 1), (r.Release, r.Ai, r.Held, r.NoSample)); Assert.Equal((0, 0, 0), (r.RecordsWritten, r.VerdictsSet, r.Released));
        Assert.Equal(0, ro.Writes); Assert.True(ro.Reads > 0);
        Assert.Equal(before.GetValueOrDefault("put"), s.Ops.GetValueOrDefault("put"));
        VideoJson.ClearCache(s);
        foreach (var id in faces.Keys) { Assert.Null((await VideoJson.ReadAsync(s, P, id, default))!.Root["ai"]!["rule"]); Assert.Equal("ai", await HoldOf(dl, id)); }
        await Assert.ThrowsAsync<ReadOnlyStoreException>(() => ro.PutAsync("x", [1], null, null, false, default));   // the guard itself
    }

    [Fact]
    public async Task A_real_run_releases_release_sets_ai_and_leaves_held_and_no_sample_for_the_owner()
    {
        var s = new FakeStore();
        await Doc(s, "rel", FrameUnsure); await Doc(s, "ai", FrameAi); await Doc(s, "held", FrameReal); await Doc(s, "nosample", FrameAi); await Doc(s, "v3", 0.99, model: "ai-frames-v3");
        var (proc, dl) = await Queues(s, ("rel", "2026-11-01T00:00:00Z"), ("ai", "2026-11-02T00:00:00Z"), ("held", "2026-11-03T00:00:00Z"), ("nosample", "2026-11-04T00:00:00Z"), ("v3", "2026-11-05T00:00:00Z"));
        var faces = new Dictionary<string, double?> { ["rel"] = FaceReal, ["ai"] = FaceUnsure, ["held"] = FaceAi, ["v3"] = FaceUnsure };
        var rows = new List<AiRuleHolds.Row>();
        var job = new AiRuleHolds(s, P, S, (id, _) => Task.FromResult(faces.TryGetValue(id, out var f) ? Face(f) : null));
        var r = await job.RunAsync(proc, dl, false, 100, null, TimeSpan.Zero, null, default, null, rows.Add);
        Assert.Equal(["rel", "ai", "held", "nosample", "v3"], rows.Select(x => x.Id));   // oldest hold first
        Assert.Equal((1, 1, 2, 1, 1), (r.Release, r.Ai, r.Held, r.NoSample, r.OtherFrameModel));   // v3: its score is not on the rule's scale: frames unsure, faces unsure: held
        Assert.Equal((4, 2, 1), (r.RecordsWritten, r.VerdictsSet, r.Released));
        VideoJson.ClearCache(s);
        async Task<JsonObject> Ai(string id) => (JsonObject)(await VideoJson.ReadAsync(s, P, id, default))!.Root["ai"]!;
        var rel = await Ai("rel"); Assert.Equal(("release", "real", AiReview.ProbesBy, false), ((string)rel["rule"]!, (string)rel["verdict"]!, (string)rel["verdictBy"]!, (bool)rel["flag"]!));
        Assert.Equal(("real", "unsure"), ((string)rel["faceBand"]!, (string)rel["frameBand"]!)); Assert.Equal(AiFaceProbe.ModelId, (string)rel["face"]!["model"]!);
        Assert.Null(await HoldOf(dl, "rel"));
        var ai = await Ai("ai"); Assert.Equal(("ai", "ai", AiReview.ProbesBy), ((string)ai["rule"]!, (string)ai["verdict"]!, (string)ai["verdictBy"]!)); Assert.Equal("ai", await HoldOf(dl, "ai"));
        var held = await Ai("held"); Assert.Equal("held", (string)held["rule"]!); Assert.Null(held["verdict"]); Assert.Equal("ai", await HoldOf(dl, "held"));
        var ns = await Ai("nosample"); Assert.Null(ns["rule"]); Assert.Null(ns["verdict"]); Assert.Equal("ai", await HoldOf(dl, "nosample"));
        // a second run takes only the upload without a sample (the others carry the rule or a verdict now)
        var again = await job.RunAsync(proc, dl, false, 100, null, TimeSpan.Zero, null, default);
        Assert.Equal((1, 1), (again.Candidates, again.NoSample));
    }

    [Fact]
    public async Task A_verdict_that_arrives_before_the_write_wins()
    {
        var s = new FakeStore();
        await Doc(s, "late", FrameAi);
        var (proc, dl) = await Queues(s, ("late", "2026-11-01T00:00:00Z"));
        var job = new AiRuleHolds(s, P, S, async (id, ct) => { await VideoJson.UpdateAsync(s, P, id, r => { r["ai"]!["verdict"] = "real"; r["ai"]!["verdictBy"] = "owner"; }, ct); return Face(FaceAi); });
        var r = await job.RunAsync(proc, dl, false, 100, null, TimeSpan.Zero, null, default);
        Assert.Equal(["late"], r.SkippedAtWrite); Assert.Equal(0, r.VerdictsSet);
        VideoJson.ClearCache(s); var ai = (JsonObject)(await VideoJson.ReadAsync(s, P, "late", default))!.Root["ai"]!;
        Assert.Equal("real", (string)ai["verdict"]!); Assert.Null(ai["rule"]);
    }

    [Fact]
    public async Task Owner_verdicts_on_the_same_channel_or_group_that_disagree_are_listed()
    {
        var s = new FakeStore();
        await Doc(s, "a", FrameAi, channel: "C1"); await Doc(s, "b", FrameUnsure, channel: "C2");
        await Doc(s, "ownerReal", FrameAi, verdict: "real", channel: "C1"); await Doc(s, "probeReal", FrameAi, verdict: "real", verdictBy: AiReview.ProbesBy, channel: "C1");
        await Doc(s, "ownerAi", FrameAi, verdict: "ai", channel: "C2");
        var (proc, dl) = await Queues(s, ("a", "2026-11-01T00:00:00Z"), ("b", "2026-11-02T00:00:00Z"));
        var all = await VideoJson.ReadManyAsync(s, P, ["a", "b", "ownerReal", "probeReal", "ownerAi"], default);
        var faces = new Dictionary<string, double?> { ["a"] = FaceUnsure, ["b"] = FaceReal };
        var job = new AiRuleHolds(s, P, S, (id, _) => Task.FromResult<AiFaceResult?>(Face(faces[id])));
        var r = await job.RunAsync(proc, dl, true, 100, null, TimeSpan.Zero, all, default);
        Assert.Equal([("a", "ai", "channel", "ownerReal"), ("b", "release", "channel", "ownerAi")], r.Contradictions.Select(c => (c.Id, c.Result, c.Over, c.Other)).OrderBy(x => x.Id));   // not the probes' verdict
    }
}
