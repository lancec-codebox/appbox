using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.220 classify at the source: the answer's parse and validation, the owner's hand over the verdict, the three effects on a fake source, the playlist default, the listing's ask.</summary>
public class SourceVerdictTests
{
    static readonly Paths P = new("index/");
    const string At = "2026-12-19T08:00:00Z";
    static JobDescriptor Dl(string id, string? source, double minutes) => new() { Stage = "download", JobId = id, Url = "https://www.youtube.com/watch?v=" + id, AddedAt = At, Source = source, Duration = minutes * 60, Title = "t " + id };
    static JsonObject Json(string s) => (JsonObject)JsonNode.Parse(s)!;
    static Dictionary<string, SourceVerdict.Result> Parse(string answer, string[] asked, List<string>? problems = null, string kind = "channel") =>
        SourceVerdict.Parse(Json(answer), asked, "m", asked.ToDictionary(x => x, _ => 12), asked.ToDictionary(x => x, _ => kind), At, problems);

    [Fact]
    public void A_good_answer_is_taken_per_source_and_a_bad_entry_only_loses_itself()
    {
        var problems = new List<string>();
        var got = Parse("""{"sources":[{"id":"a","verdict":"drama","reason":"full episodes, 1-2 h"},{"id":"b","verdict":"maybe","reason":"x"},{"id":"c","verdict":"not-drama","reason":""},{"id":"zzz","verdict":"drama","reason":"not asked"},{"id":"d","verdict":"Not-Drama","reason":"gaming vlogs"}]}""", ["a", "b", "c", "d", "e"], problems);
        Assert.Equal(["a", "d"], got.Keys.OrderBy(x => x));
        Assert.Equal(("drama", "full episodes, 1-2 h", "m", 12, At), (got["a"].Verdict, got["a"].Reason, got["a"].Model, got["a"].Sample, got["a"].At));
        Assert.Equal("not-drama", got["d"].Verdict);
        Assert.Contains(problems, p => p.StartsWith("b:") && p.Contains("maybe")); Assert.Contains(problems, p => p.StartsWith("c:") && p.Contains("no reason")); Assert.Contains(problems, p => p.StartsWith("e:"));
        Assert.Empty(Parse("""{"videos":[]}""", ["a"]));
    }

    [Fact]
    public void Trusted_beats_halted_beats_the_verdict()
    {
        foreach (var v in new[] { "drama", "not-drama", "mixed", null })
        {
            Assert.Equal(SourceVerdict.Effect.Rules, SourceVerdict.EffectOf(true, false, v)); Assert.Equal(SourceVerdict.Effect.Rules, SourceVerdict.EffectOf(true, true, v));   // trusted over halted and any verdict
            Assert.Equal(SourceVerdict.Effect.Halt, SourceVerdict.EffectOf(false, true, v));                                                                                       // halted over any verdict, drama too
        }
        Assert.Equal(SourceVerdict.Effect.Rules, SourceVerdict.EffectOf(false, false, "drama")); Assert.Equal(SourceVerdict.Effect.Halt, SourceVerdict.EffectOf(false, false, "not-drama"));
        Assert.Equal(SourceVerdict.Effect.PerUpload, SourceVerdict.EffectOf(false, false, "mixed")); Assert.Equal(SourceVerdict.Effect.PerUpload, SourceVerdict.EffectOf(false, false, null));
        Assert.True(SourceVerdict.SkipsAi(new JobDescriptor { Verdict = "drama" })); Assert.True(SourceVerdict.SkipsAi(new JobDescriptor { Trusted = true, Verdict = "not-drama" }));
        Assert.False(SourceVerdict.SkipsAi(new JobDescriptor { Verdict = "mixed" })); Assert.False(SourceVerdict.SkipsAi(new JobDescriptor { Verdict = "not-drama" }));
    }

    [Fact]
    public void A_playlist_is_mixed_unless_drama_comes_with_a_clear_reason()
    {
        Assert.Equal("mixed", Parse("""{"sources":[{"id":"p","verdict":"drama","reason":"dramas"}]}""", ["p"], null, "playlist")["p"].Verdict);
        Assert.Equal("drama", Parse("""{"sources":[{"id":"p","verdict":"drama","reason":"every title is a numbered episode of one series"}]}""", ["p"], null, "playlist")["p"].Verdict);
        Assert.Equal("drama", Parse("""{"sources":[{"id":"c","verdict":"drama","reason":"dramas"}]}""", ["c"])["c"].Verdict);   // a channel needs no more
        Assert.Equal("not-drama", Parse("""{"sources":[{"id":"p","verdict":"not-drama","reason":"music"}]}""", ["p"], null, "playlist")["p"].Verdict);
    }

    static async Task<JobQueue> QueueAsync(params JobDescriptor[] sources)
    {
        var q = new JobQueue(new FakeStore(), P.DownloadQueue, "t"); await q.LoadAsync(default);
        var lines = sources.Select(s => QLine.Add(s.JobId, "refresh", s, At, 0, At, "pending")).ToList();
        foreach (var (id, src, min) in new[] { ("dLong", "ch-D", 90.0), ("dShort", "ch-D", 30.0), ("nLong", "ch-N", 90.0), ("mLong", "ch-M", 90.0), ("tLong", "ch-T", 90.0) }) lines.Add(QLine.Add(id, "download", Dl(id, src, min), At, 0, At, Tags.Unclassified));
        await q.AppendLinesAsync(lines, default); return q;
    }
    static JobDescriptor Src(string id, string? verdict, bool trusted = false) => new() { Stage = "refresh", JobId = id, Kind = "channel", Id = id[3..], Name = id, Verdict = verdict, Trusted = trusted ? true : null };

    [Fact]
    public async Task Drama_decides_by_the_rules_not_drama_halts_and_mixed_is_left_to_the_per_upload_classify()
    {
        var q = await QueueAsync(Src("ch-D", "drama"), Src("ch-N", "not-drama"), Src("ch-M", "mixed"), Src("ch-T", "not-drama", trusted: true));
        // drama (and a trusted source, whatever the verdict): the rules decide, the AI is not asked
        Assert.Equal(3, await SourceAdmin.DecideTrustedAsync(q, default));   // dLong, dShort, tLong
        Assert.NotEqual(Tags.Unclassified, q.Read(st => st.Entry("dLong", "download")!.State)); Assert.Equal("failed", q.Read(st => st.Entry("dShort", "download")!.State));
        Assert.StartsWith("classify: short", q.Read(st => st.Entry("dShort", "download")!.LastError));
        Assert.Equal(Tags.Unclassified, q.Read(st => st.Entry("nLong", "download")!.State)); Assert.Equal(Tags.Unclassified, q.Read(st => st.Entry("mLong", "download")!.State));   // not-drama and mixed: not decided here
        // not-drama: halted with the verdict as the reason, its members never queued (the entries stop)
        var rep = await SourceHalt.HaltAsync(q, null, null, "ch-N", ["nLong"], SourceVerdict.HaltReason("gaming vlogs"), false, default);
        Assert.Equal(1, rep.Download); Assert.True(q.Read(st => SourceHalt.IsHalted(st.Entry("ch-N", "refresh"))));
        Assert.Equal("source halted: ch-N (verdict: not-drama: gaming vlogs)", q.Read(st => st.Entry("ch-N", "refresh")!.LastError));
        var row = SourceAdmin.List(q).First(r => r.Id == "ch-N"); Assert.True(row.Halted); Assert.Equal("not-drama", row.Verdict);
        Assert.Equal("drama", SourceAdmin.List(q).First(r => r.Id == "ch-D").Verdict);
        Assert.Equal(Tags.Unclassified, q.Read(st => st.Entry("mLong", "download")!.State));
    }

    [Fact]
    public void Apply_keeps_an_existing_verdict_unless_redo()
    {
        var j = new JobDescriptor(); var r = new SourceVerdict.Result { Verdict = "drama", Reason = "r", Model = "m", Sample = 3, At = At };
        Assert.True(SourceVerdict.Apply(j, r)); Assert.Equal(("drama", "r", "m", 3), (j.Verdict, j.VerdictReason, j.VerdictModel, j.VerdictSample));
        Assert.False(SourceVerdict.Apply(j, new SourceVerdict.Result { Verdict = "mixed", Reason = "x" })); Assert.Equal("drama", j.Verdict);
        Assert.True(SourceVerdict.Apply(j, new SourceVerdict.Result { Verdict = "mixed", Reason = "x" }, redo: true)); Assert.Equal("mixed", j.Verdict);
    }

    [Fact]
    public void The_sample_is_at_most_40_newest_first_plus_a_spread_and_several_sources_share_a_call()
    {
        var titles = Enumerable.Range(0, 300).Select(i => ("title " + i, (double?)3600)).ToList();
        var s = SourceVerdict.Sample(titles); Assert.Equal(40, s.Count); Assert.Equal("title 0", s[0].Title); Assert.Equal("title 19", s[19].Title); Assert.True(s[39].Title != "title 39"); Assert.Equal(40, s.Select(x => x.Title).Distinct().Count());
        Assert.Equal(5, SourceVerdict.Sample(titles.Take(5).ToList()).Count);
    }

    [Fact]
    public async Task Sources_are_batched_into_one_call_and_a_failed_call_loses_only_its_sources()
    {
        var items = Enumerable.Range(0, 7).Select(i => new SourceVerdict.Item("s" + i, "channel", "n" + i, null, [("a drama", 3600)])).ToList(); int calls = 0;
        var (got, problems) = await SourceVerdict.AskAsync((p, _) =>
        {
            calls++; if (calls == 2) throw new InvalidOperationException("boom");
            var ids = System.Text.RegularExpressions.Regex.Matches(p, @"### source (\w+)").Select(m => m.Groups[1].Value).ToList();
            return Task.FromResult((new JsonObject { ["sources"] = new JsonArray(ids.Select(i => (JsonNode)new JsonObject { ["id"] = i, ["verdict"] = "drama", ["reason"] = "episodes" }).ToArray()) }, "m"));
        }, items, At, default, perCall: 6);
        Assert.Equal(2, calls); Assert.Equal(6, got.Count); Assert.Contains(problems, p => p.Contains("boom"));
    }

    [Fact]
    public async Task The_listing_asks_for_a_verdict_when_the_source_has_none_and_not_otherwise()
    {
        var s = new FakeStore { Clock = () => DateTimeOffset.Parse(At) }; var work = new JobQueue(s, P.DownloadWork, "dl1", () => DateTimeOffset.Parse(At)); await work.LoadAsync(default);
        var tools = new Tools(new HttpClient()) { YtDlpOverride = (args, _, _) => Task.FromResult(new ProcResult(0, "aaaaaaaaaaa\tNA\tNA\t7200\tNA\tNA\tNA\tA drama ep\n", "")) };
        int asked = 0;
        Func<string, CancellationToken, Task<(JsonObject, string)>> ai = (p, _) => { asked++; return Task.FromResult((new JsonObject { ["sources"] = new JsonArray((JsonNode)new JsonObject { ["id"] = "pl-PLx", ["verdict"] = "drama", ["reason"] = "numbered episodes of one series" }) }, "mm")); };
        async Task<JobDescriptor> Run(string? verdict)
        {
            var job = JobDescriptor.NewSource("playlist", "PLx", "pl", "6h", ["videos"], false, -1, 360); job.AddedAt = At; job.Verdict = verdict;
            var ctx = new JobContext { Job = job, Stage = "refresh", BlobName = "x", LeaseId = "l", Worker = 1, Store = s, Paths = P, NodeId = "dl1", Token = default, ThreadShare = () => 1, Report = (_, _) => { }, Queue = work };
            await new RefreshStage(tools, s, () => DateTimeOffset.Parse(At)) { VerdictAi = ai }.RunAsync(ctx); return job;
        }
        var j1 = await Run(null); Assert.Equal(1, asked); Assert.Equal(("drama", "mm", 1), (j1.Result!.Verdict!.Verdict, j1.Result.Verdict.Model, j1.Result.Verdict.Sample));
        var j2 = await Run("mixed"); Assert.Equal(1, asked); Assert.Null(j2.Result!.Verdict);   // it has one: not asked again
    }

    [Fact]
    public void Cap_never_halts_a_source_with_an_accepted_upload_and_ai_is_not_a_verdict()
    {
        SourceVerdict.Item It(SourceVerdict.Facts f) => new("x", "channel", "n", null, [("t", 60.0)], null, f);
        SourceVerdict.Result R(string v) => new() { Verdict = v, Reason = "model reason" };
        var a = SourceVerdict.Cap(R("not-drama"), It(new(1, 0, 0)));
        Assert.Equal(("mixed", "model reason"), (a.Verdict, a.Reason)); Assert.StartsWith("accepted", a.Cap);
        Assert.Equal("not-drama", SourceVerdict.Cap(R("not-drama"), It(new(0, 0, 0))).Verdict);
        Assert.Equal("drama", SourceVerdict.Cap(R("drama"), It(new(0, 5, 5))).Verdict);   // AI probe counts decide nothing at source level
        Assert.False(SourceVerdict.IsValid("ai")); Assert.True(SourceVerdict.IsValid("mixed"));
    }

    [Fact]
    public void An_operator_verdict_is_never_overwritten_by_the_model_even_with_redo()
    {
        var job = new JobDescriptor { JobId = "ch-O" };
        Assert.True(SourceVerdict.Apply(job, new SourceVerdict.Result { Verdict = "drama", Reason = "model", AiHeld = 2, AiProbed = 4 }));
        Assert.Equal(("model", 2, 4), (job.VerdictBy, job.VerdictAiHeld, job.VerdictAiProbed));
        job.VerdictBy = SourceVerdict.ByOperator; job.Verdict = "not-drama";
        Assert.False(SourceVerdict.Apply(job, new SourceVerdict.Result { Verdict = "drama", Reason = "model again" }, redo: true));
        Assert.Equal("not-drama", job.Verdict);
    }
}
