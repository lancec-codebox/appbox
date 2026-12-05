using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.120 the AI review (owner, 2026-12-01: the probe nominates, the AI review decides): two models, the arbiter for what they do not agree on, verdicts through the owner's own path.</summary>
public class AiReviewTests
{
    static readonly Paths P = new("index/");
    const string At = "2026-12-01T08:00:00Z";
    static QLine Add(string id, string stage, string? hold, string at = At) => new() { T = "add", S = id, Stage = stage, Job = new JobDescriptor { Stage = stage, JobId = id, AddedAt = at }, At = at, Due = at, Hold = hold, AiScore = hold == null ? null : 0.7 };
    static async Task Doc(FakeStore s, string id) => await VideoJson.UpdateAsync(s, P, id, r => { r["youtube"] = new JsonObject { ["title"] = id }; VideoJson.SetAi(r, 0.7, true, "precheck"); }, default);

    /// <summary>Answers from a table: model -> upload -> verdict (null: left out of the answer; "throw": the call fails when this upload is in it with others). The sheet's bytes are the upload id.</summary>
    sealed class FakeChat(Dictionary<string, Dictionary<string, string?>> says) : IChat
    {
        public List<(string Model, int Cases)> Calls = [];
        public Task<string> ChatAsync(string model, JsonNode content, CancellationToken ct)
        {
            var ups = ((JsonArray)content).OfType<JsonObject>().Where(o => (string?)o["type"] == "image_url").Select(o => Encoding.UTF8.GetString(Convert.FromBase64String(((string)o["image_url"]!["url"]!).Split(',')[1]))).ToList();
            lock (Calls) Calls.Add((model, ups.Count));
            Assert.Contains("contact sheet of 8 frames", (string)((JsonArray)content)[0]!["text"]!); Assert.DoesNotContain("title", (string)((JsonArray)content)[0]!["text"]!);
            if (ups.Count > 1 && ups.Any(u => says[model].GetValueOrDefault(u) == "throw")) throw new InvalidOperationException("content_filter");
            var arr = new JsonArray();
            for (int k = 0; k < ups.Count; k++)
                if (says[model].GetValueOrDefault(ups[k]) is { } v && v != "throw") arr.Add(new JsonObject { ["case"] = $"case-{k + 1:D2}", ["verdict"] = v, ["confidence"] = 0.9, ["why"] = $"{model} saw {ups[k]}" });
            return Task.FromResult("Here are the results:\n```json\n" + arr.ToJsonString() + "\n```");
        }
    }
    static AiReview.Case C(string id) => new(id, Encoding.UTF8.GetBytes(id));
    static AiReview Review(FakeStore s, FakeChat chat, Func<string, byte[]?>? sheet = null) => new(s, P, null!, chat) { Pair = ["DeepSeek-V4.1-Flash", "claude-haiku-5.5"], Arbiter = "claude-sonnet-5.5", UseModels = true, SheetFor = (id, _) => Task.FromResult(sheet != null ? sheet(id) : Encoding.UTF8.GetBytes(id)) };

    [Fact]
    public void An_answer_is_read_from_its_array_or_from_bare_objects_and_anything_else_gives_nothing()
    {
        var a = AiReview.Parse("text [{\"case\": \"case-01\", \"verdict\": \"AI\", \"why\": \"waxy\"}, {\"case\": \"case-02\", \"verdict\": \"real\"}] more");
        Assert.Equal([("case-01", "ai", "waxy"), ("case-02", "real", null)], a);
        Assert.Equal([("case-01", "unsure", (string?)"dark")], AiReview.Parse("{\"case\": \"case-01\", \"verdict\": \"unsure\", \"confidence\": 0.3, \"why\": \"dark\"}"));
        Assert.Empty(AiReview.Parse("I cannot help with that.")); Assert.Empty(AiReview.Parse("[not json]"));
        Assert.Equal("deepseek", AiReview.Short("wupeter/DeepSeek-V4.1-Flash-1017")); Assert.Equal("haiku", AiReview.Short("claude-haiku-5.5")); Assert.Equal("sonnet", AiReview.Short("copilot/claude-sonnet-5.5"));
    }

    [Fact]
    public void The_sheet_is_a_plain_grid_of_four_columns()
    {
        var ims = Enumerable.Range(0, 5).Select(k => Rgb.Blank(6, 10, (byte)(40 * k + 10))).ToList();
        var g = AiReview.Grid(ims); Assert.Equal((24, 20), (g.W, g.H));
        Assert.Equal(10, g.Data[0]); Assert.Equal(50, g.Data[6 * 3]); Assert.Equal(170, g.Data[(10 * 24) * 3]); Assert.Equal(20, g.Data[(10 * 24 + 6) * 3]);   // frame 0, frame 1, frame 4 on the second row, then the dark background
    }

    [Fact]
    public async Task The_pair_decides_where_it_agrees_the_arbiter_decides_the_rest_and_what_it_cannot_settle_is_unsure()
    {
        var chat = new FakeChat(new()
        {
            ["DeepSeek-V4.1-Flash"] = new() { ["bothAi"] = "ai", ["bothReal"] = "real", ["split"] = "ai", ["hk-unsure"] = "real", ["arb-unsure"] = "ai", ["hk-missing"] = "ai" },
            ["claude-haiku-5.5"] = new() { ["bothAi"] = "ai", ["bothReal"] = "real", ["split"] = "real", ["hk-unsure"] = "unsure", ["arb-unsure"] = "real", ["hk-missing"] = null },
            ["claude-sonnet-5.5"] = new() { ["split"] = "real", ["hk-unsure"] = "ai", ["arb-unsure"] = "unsure", ["hk-missing"] = "ai" },
        });
        var v = (await Review(new FakeStore(), chat).JudgeAsync(new[] { "bothAi", "bothReal", "split", "hk-unsure", "arb-unsure", "hk-missing" }.Select(C).ToList(), default)).ToDictionary(x => x.Upload);
        Assert.Equal(("ai", "ai-review:deepseek+haiku"), (v["bothAi"].Value, v["bothAi"].By)); Assert.Equal(("real", "ai-review:deepseek+haiku"), (v["bothReal"].Value, v["bothReal"].By));
        Assert.Equal(("real", "ai-review:sonnet"), (v["split"].Value, v["split"].By)); Assert.Equal(("ai", "ai-review:sonnet"), (v["hk-unsure"].Value, v["hk-unsure"].By));
        Assert.Equal("unsure", v["arb-unsure"].Value); Assert.Equal(("ai", "ai-review:sonnet"), (v["hk-missing"].Value, v["hk-missing"].By));
        Assert.Equal("claude-sonnet-5.5 saw split", v["split"].Why); Assert.Null(v["hk-missing"].Models["haiku"]); Assert.Equal("ai", v["hk-missing"].Models["deepseek"]);
        Assert.Equal(4, chat.Calls.Where(c => c.Model == "claude-sonnet-5.5").Sum(c => c.Cases));          // the arbiter sees only the four the pair did not settle
        Assert.Contains(chat.Calls, c => c.Model == "claude-haiku-5.5" && c.Cases == 1);                    // the case Haiku left out was asked again on its own
    }

    [Fact]
    public async Task A_call_that_fails_is_asked_again_one_case_at_a_time()
    {
        var chat = new FakeChat(new()
        {
            ["DeepSeek-V4.1-Flash"] = new() { ["a"] = "ai", ["b"] = "throw", ["c"] = "real" },
            ["claude-haiku-5.5"] = new() { ["a"] = "ai", ["b"] = "ai", ["c"] = "real" },
            ["claude-sonnet-5.5"] = new() { ["b"] = "ai" },
        });
        var said = new List<string>();
        var v = (await Review(new FakeStore(), chat).JudgeAsync(new[] { "a", "b", "c" }.Select(C).ToList(), default, said.Add)).ToDictionary(x => x.Upload);
        Assert.Equal("ai-review:deepseek+haiku", v["a"].By); Assert.Equal("ai-review:deepseek+haiku", v["c"].By);   // the failed call of three did not lose a and c
        Assert.Equal(("ai", "ai-review:sonnet"), (v["b"].Value, v["b"].By)); Assert.Contains(said, x => x.Contains("failed"));
    }

    [Fact]
    public async Task An_upload_whose_record_has_no_ai_section_yet_is_marked_too_and_not_taken_again()
    {
        var s = new FakeStore();
        await VideoJson.UpdateAsync(s, P, "sampled", r => { r["youtube"] = new JsonObject { ["title"] = "sampled" }; r["sample"] = new JsonObject { ["v"] = 1 }; }, default);   // a sampled upload: the score is only on the hold
        var proc = new JobQueue(s, P, "t"); await proc.LoadAsync(default);
        var dl = new JobQueue(s, P.DownloadQueue, "t"); await dl.LoadAsync(default);
        await dl.AppendLinesAsync([Add("sampled", "download", "ai")], default); VideoJson.ClearCache(s);
        var says = new Dictionary<string, string?> { ["sampled"] = "unsure" };
        var review = Review(s, new FakeChat(new() { ["DeepSeek-V4.1-Flash"] = says, ["claude-haiku-5.5"] = says, ["claude-sonnet-5.5"] = says }));
        var r1 = await review.RunAsync(proc, dl, 10, false, false, TimeSpan.Zero, default); Assert.Equal((1, 1), (r1.Taken, r1.Unsure));
        VideoJson.ClearCache(s); var ai = (JsonObject)(await VideoJson.ReadAsync(s, P, "sampled", default))!.Root["ai"]!;
        Assert.Equal(("unsure", true, 0.7), ((string)ai["review"]!, (bool)ai["flag"]!, (double)ai["score"]!)); Assert.Null(ai["verdict"]);
        // a fresh instance (a restarted node) reads the mark and leaves it alone; a later probe result keeps the mark
        var fresh = Review(s, new FakeChat(new() { ["DeepSeek-V4.1-Flash"] = says, ["claude-haiku-5.5"] = says, ["claude-sonnet-5.5"] = says }));
        Assert.Equal(0, (await fresh.RunAsync(proc, dl, 10, false, false, TimeSpan.Zero, default)).Taken);
        await VideoJson.UpdateAsync(s, P, "sampled", r => VideoJson.SetAi(r, 0.81, true, "precheck"), default); VideoJson.ClearCache(s);
        Assert.Equal("unsure", (string)(await VideoJson.ReadAsync(s, P, "sampled", default))!.Root["ai"]!["review"]!);
    }

    [Fact]
    public async Task One_pass_records_verdicts_releases_real_marks_unsure_and_no_pictures_and_does_not_take_them_again()
    {
        var s = new FakeStore();
        foreach (var id in new[] { "ai1", "real1", "unsure1", "nopic", "judged", "later" }) await Doc(s, id);
        await VideoJson.UpdateAsync(s, P, "judged", r => ((JsonObject)r["ai"]!)["verdict"] = "ai", default);
        var proc = new JobQueue(s, P, "t"); await proc.LoadAsync(default);
        var dl = new JobQueue(s, P.DownloadQueue, "t"); await dl.LoadAsync(default);
        await dl.AppendLinesAsync([Add("ai1", "download", "ai"), Add("real1", "download", "ai"), Add("unsure1", "download", "ai"), Add("nopic", "download", "ai"), Add("judged", "download", "ai"), Add("later", "download", "ai", "2026-12-01T09:00:00Z"), Add("free", "download", null)], default);
        VideoJson.ClearCache(s);
        var says = new Dictionary<string, string?> { ["ai1"] = "ai", ["real1"] = "real", ["unsure1"] = "unsure", ["later"] = "real" };
        var chat = new FakeChat(new() { ["DeepSeek-V4.1-Flash"] = says, ["claude-haiku-5.5"] = says, ["claude-sonnet-5.5"] = says });
        var review = Review(s, chat, id => id == "nopic" ? null : Encoding.UTF8.GetBytes(id));
        var dry = await review.RunAsync(proc, dl, 4, false, true, TimeSpan.Zero, default);
        Assert.Equal((5, 4, 1, 1, 1, 1, 0), (dry.Listed, dry.Taken, dry.NoPictures, dry.Ai, dry.Real, dry.Unsure, dry.Released));   // judged is not listed; the newest hold (later) is over the limit
        Assert.Equal("ai", dl.Read(st => st.Entry("real1", "download")!.Hold)); VideoJson.ClearCache(s); Assert.Null(AiHold.Verdict((await VideoJson.ReadAsync(s, P, "real1", default))!.Root));
        var r = await review.RunAsync(proc, dl, 4, false, false, TimeSpan.Zero, default);
        Assert.Equal((1, 1, 1, 1, 1), (r.Ai, r.Real, r.Unsure, r.NoPictures, r.Released));
        VideoJson.ClearCache(s);
        JsonObject Ai(string id) => (JsonObject)VideoJson.ReadAsync(s, P, id, default).Result!.Root["ai"]!;
        Assert.Equal(("real", "ai-review:deepseek+haiku"), ((string)Ai("real1")["verdict"]!, (string)Ai("real1")["verdictBy"]!)); Assert.Null(dl.Read(st => st.Entry("real1", "download")!.Hold));
        Assert.Equal("ai", (string)Ai("ai1")["verdict"]!); Assert.Equal("ai", dl.Read(st => st.Entry("ai1", "download")!.Hold));
        Assert.Null(Ai("unsure1")["verdict"]); Assert.Equal("unsure", (string)Ai("unsure1")["review"]!); Assert.Equal("ai", dl.Read(st => st.Entry("unsure1", "download")!.Hold));
        Assert.Equal("no-pictures", (string)Ai("nopic")["review"]!); Assert.Equal("ai", dl.Read(st => st.Entry("nopic", "download")!.Hold));
        // the next pass takes only what is new; --again takes the ones left for the owner too
        var next = await review.RunAsync(proc, dl, 10, false, false, TimeSpan.Zero, default);
        Assert.Equal((1, 1, 0, 1), (next.Listed, next.Taken, next.Ai, next.Real)); Assert.Null(dl.Read(st => st.Entry("later", "download")!.Hold));
        var again = await review.RunAsync(proc, dl, 10, true, true, TimeSpan.Zero, default);
        Assert.Equal((2, 1, 1), (again.Listed, again.Unsure, again.NoPictures));
    }

    /// <summary>0.13.144 (owner, 2026-12-04): the two-probe rule decides and no model is asked.</summary>
    [Fact]
    public async Task Without_models_a_hold_is_settled_from_the_two_probe_rule_and_one_without_the_rule_waits_for_the_owner()
    {
        var s = new FakeStore();
        foreach (var id in new[] { "ruleAi", "ruleHeld", "noRule" }) await Doc(s, id);
        await VideoJson.UpdateAsync(s, P, "ruleAi", r => { var ai = (JsonObject)r["ai"]!; ai["rule"] = AiRule.Ai; ai["faceBand"] = "ai"; ai["frameBand"] = "unsure"; ai["face"] = new JsonObject { ["score"] = 0.93 }; }, default);
        await VideoJson.UpdateAsync(s, P, "ruleHeld", r => { var ai = (JsonObject)r["ai"]!; ai["rule"] = AiRule.Held; ai["faceBand"] = "unsure"; ai["frameBand"] = "unsure"; ai["face"] = new JsonObject { ["score"] = 0.5 }; }, default);
        var proc = new JobQueue(s, P, "t"); await proc.LoadAsync(default);
        var dl = new JobQueue(s, P.DownloadQueue, "t"); await dl.LoadAsync(default);
        await dl.AppendLinesAsync([Add("ruleAi", "download", "ai"), Add("ruleHeld", "download", "ai"), Add("noRule", "download", "ai")], default);
        VideoJson.ClearCache(s);
        var chat = new FakeChat(new());
        var review = new AiReview(s, P, null!, chat) { SheetFor = (id, _) => throw new InvalidOperationException("no sheet is made when no model is asked") };
        var r = await review.RunAsync(proc, dl, 10, false, false, TimeSpan.Zero, default);
        Assert.Empty(chat.Calls);
        Assert.Equal((3, 2, 1, 0, 1, 0), (r.Listed, r.Taken, r.Ai, r.Real, r.Unsure, r.NoPictures));
        VideoJson.ClearCache(s);
        JsonObject Ai(string id) => (JsonObject)VideoJson.ReadAsync(s, P, id, default).Result!.Root["ai"]!;
        Assert.Equal(("ai", AiReview.ProbesBy), ((string)Ai("ruleAi")["verdict"]!, (string)Ai("ruleAi")["verdictBy"]!)); Assert.Contains("faces 0.93 (ai)", (string)Ai("ruleAi")["verdictReason"]!);
        Assert.Equal("ai", dl.Read(st => st.Entry("ruleAi", "download")!.Hold));
        Assert.Null(Ai("ruleHeld")["verdict"]); Assert.Equal("unsure", (string)Ai("ruleHeld")["review"]!); Assert.Equal("ai", dl.Read(st => st.Entry("ruleHeld", "download")!.Hold));
        Assert.Null(Ai("noRule")["verdict"]); Assert.Null(Ai("noRule")["review"]); Assert.Equal("ai", dl.Read(st => st.Entry("noRule", "download")!.Hold));
        var next = await review.RunAsync(proc, dl, 10, false, false, TimeSpan.Zero, default);   // nothing is taken twice, and the one without a rule is not read again
        Assert.Equal((0, 0), (next.Listed, next.Taken));
    }

    [Fact]
    public void The_two_probe_rule_releases_on_a_sure_real_marks_ai_on_a_sure_ai_and_holds_the_rest()
    {
        var st = new PreCheckSettings();
        Assert.Equal((AiRule.Real, AiRule.Unsure, AiRule.Ai, AiRule.Unsure), (AiRule.FaceBand(0.19, st), AiRule.FaceBand(0.2, st), AiRule.FaceBand(0.8, st), AiRule.FaceBand(null, st)));
        Assert.Equal((AiRule.Real, AiRule.Unsure, AiRule.Ai), (AiRule.FrameBand(0.44, st), AiRule.FrameBand(0.45, st), AiRule.FrameBand(0.85, st)));
        Assert.Equal(AiRule.Release, AiRule.Decide(0.05, 0.6, st));    // faces real, frames unsure
        Assert.Equal(AiRule.Release, AiRule.Decide(0.5, 0.3, st));     // faces unsure, frames real
        Assert.Equal(AiRule.Release, AiRule.Decide(null, 0.3, st));    // no faces, frames real
        Assert.Equal(AiRule.Ai, AiRule.Decide(0.9, 0.6, st));          // faces ai, frames unsure
        Assert.Equal(AiRule.Ai, AiRule.Decide(0.5, 0.9, st));          // faces unsure, frames ai
        Assert.Equal(AiRule.Ai, AiRule.Decide(null, 0.9, st));
        Assert.Equal(AiRule.Held, AiRule.Decide(0.5, 0.6, st));        // both unsure
        Assert.Equal(AiRule.Held, AiRule.Decide(null, 0.6, st));
        Assert.Equal(AiRule.Held, AiRule.Decide(0.9, 0.3, st));        // they disagree
        Assert.Equal(AiRule.Held, AiRule.Decide(0.05, 0.9, st));
        // a check that ran no face probe (or with the rule off) keeps the frame probe's flag alone
        var a = new PreCheckAnalysis(null, 1, 60, 0, [], 0.5, new Dictionary<string, double>());
        Assert.True(AiRule.Flag(a, st)); Assert.Equal(AiRule.Held, AiRule.Outcome(a, st));
        Assert.False(AiRule.Flag(a with { AiScore = 0.3 }, st));
        var real = a with { Face = new AiFaceResult(0.05, 4, 30, [0.05], "ai-faces-v1") };
        Assert.False(AiRule.Flag(real, st)); Assert.True(AiRule.Flag(real, new PreCheckSettings { AiRule = false }));
        var lowFramesAiFaces = a with { AiScore = 0.3, Face = new AiFaceResult(0.95, 4, 30, [0.95], "ai-faces-v1") };
        Assert.True(AiRule.Flag(lowFramesAiFaces, st)); Assert.Equal(AiRule.Held, AiRule.Outcome(lowFramesAiFaces, st));   // the probes disagree: held for the owner
    }

    [Fact]
    public void The_face_probe_weights_people_by_how_often_they_are_seen_and_needs_two_faces_of_a_person()
    {
        static FaceRec F(int cluster, float seed) { var e = new float[512]; var rnd = new Random((int)(seed * 1000)); for (int i = 0; i < e.Length; i++) e[i] = (float)(rnd.NextDouble() - 0.5); FaceMath.L2(e); return new FaceRec { Cluster = cluster, Emb = e, T = seed }; }
        var none = AiFaceProbe.Score([F(0, 1), F(1, 2), F(-1, 3)]);   // one face each, one ungrouped: nobody to score
        Assert.Null(none.Score); Assert.Equal((0, 3), (none.People, none.Faces));
        var faces = new List<FaceRec> { F(0, 1), F(0, 1.1f), F(0, 1.2f), F(0, 1.3f), F(1, 2), F(1, 2.1f), F(2, 3) };
        var r = AiFaceProbe.Score(faces);
        Assert.Equal((2, 7, 2), (r.People, r.Faces, r.PersonScores.Count)); Assert.Equal("ai-faces-v1", r.Model);
        Assert.InRange(r.Score!.Value, 0, 1);
        Assert.Equal((r.PersonScores[0] * 4 + r.PersonScores[1] * 2) / 6, r.Score.Value, 9);   // weighted by faces: person 0 has four, person 1 two
    }
}
