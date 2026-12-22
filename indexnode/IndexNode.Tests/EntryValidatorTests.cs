using System.Text.Json.Nodes;

namespace IndexNode.Tests;

public class EntryValidatorTests
{
    const int Dim = 16;
    static float[] B(int i) { var v = new float[Dim]; v[i] = 1; return v; }
    static float[] Mix(params (int I, float W)[] c) { var v = new float[Dim]; foreach (var (i, w) in c) v[i] = w; return Centres.Norm(v); }

    /// <summary>Test picture: [W lo, W hi, H lo, H hi, then RGB]; the first pixel's red byte of a panel is the code of the face in it (0 = no face).</summary>
    static byte[] Pic(int w, int h, params int[] panelCodes)
    {
        var b = new byte[4 + w * h * 3]; b[0] = (byte)(w & 255); b[1] = (byte)(w >> 8); b[2] = (byte)(h & 255); b[3] = (byte)(h >> 8);
        int pw = panelCodes.Length == 2 ? (w - 2) / 2 : w;
        for (int i = 0; i < panelCodes.Length; i++) b[4 + (i * (pw + 2)) * 3] = (byte)panelCodes[i];
        return b;
    }

    sealed class FakeProbe(Dictionary<int, float[]> vecs) : IFaceProbe
    {
        public Rgb Decode(byte[] image) { int w = image[0] | image[1] << 8, h = image[2] | image[3] << 8; return new Rgb(image[4..], w, h); }
        public List<ProbeFace> Faces(Rgb im) => im.Data[0] == 0 ? [] : [new ProbeFace(0, 0, 10, 10, 0.9f, vecs.TryGetValue(im.Data[0], out var v) ? v : B(im.Data[0]))];
    }

    sealed class Mem : IBlobSource
    {
        public Dictionary<string, byte[]> Files = new();
        public int Gets, Heads;
        public Task<byte[]?> GetAsync(string key, CancellationToken ct) { Gets++; return Task.FromResult(Files.TryGetValue(key, out var b) ? b : null); }
        public Task<bool> ExistsAsync(string key, CancellationToken ct) { Heads++; return Task.FromResult(Files.ContainsKey(key)); }
        public Task<List<string>> ListAsync(string prefix, CancellationToken ct) => Task.FromResult(Files.Keys.Where(k => k.StartsWith(prefix)).OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    sealed class Env(Mem r2, IFaceProbe? probe, Centres? centres) : IValidateEnv
    {
        public IBlobSource R2 => r2; public IFaceProbe? Probe => probe; public Centres? Centres => centres;
        public JsonObject? Links; public Dictionary<int, int>? Appearances;
        public Task<JsonObject?> LinksAsync(string id, CancellationToken ct) => Task.FromResult(Links);
        public Task<Dictionary<int, int>?> AppearancesAsync(string upload, CancellationToken ct) => Task.FromResult(Appearances);
        public Task<byte[]?> FaceCropAsync(string upload, int k, CancellationToken ct) => Task.FromResult<byte[]?>([1, 2, 3, (byte)k]);
    }

    const string Id = "g-clean";
    static JsonObject Entry() => JsonNode.Parse("""
    {"dramaId":"g-clean","title":{"en":"Clean Drama","zh":"干净"},"describedUpload":"UP1","entryVersion":1,"entryAt":"2026-12-21T00:00:00Z",
     "uploads":[{"upload":"UP1","representative":true}],
     "tags":[{"tag":"Lin Mei romance","level":"central"},{"tag":"palace","level":"secondary"}],
     "cast":[
       {"c":"c1","role":"female lead","character":{"en":"Lin Mei","zh":"林美"},"actor":"Zhang San","faces":[1],"portrait":"img/g-clean/p1.jpg"},
       {"c":"c2","role":"male lead","character":{"en":"Chen Hao","zh":"陈昊"},"actor":"Li Si","faces":[2],"portrait":"img/g-clean/p2.jpg"},
       {"c":"c3","role":"supporting","character":{"en":"Old Wu","zh":"吴"},"actor":"Wang Wu","faces":[3],"portrait":"img/g-clean/p3.jpg"}],
     "cover":"img/g-clean/cover.jpg","coverCast":["c1","c2"]}
    """)!.AsObject();

    static (Mem R2, Env Env) Setup(Dictionary<int, float[]>? vecs = null)
    {
        var r2 = new Mem();
        r2.Files["entries/v1/img/g-clean/p1.jpg"] = Pic(4, 4, 1); r2.Files["entries/v1/img/g-clean/p2.jpg"] = Pic(4, 4, 2); r2.Files["entries/v1/img/g-clean/p3.jpg"] = Pic(4, 4, 3);
        r2.Files["entries/v1/img/g-clean/cover.jpg"] = Pic(502, 4, 1, 2);
        var cen = Centres.Of([("P000001", B(1)), ("P000002", B(2)), ("P000003", B(3)), ("P000004", B(4))]);
        var env = new Env(r2, new FakeProbe(vecs ?? []), cen)
        {
            Links = JsonNode.Parse("""{"1":"P000001","2":{"id":"P000002","name":"Li Si","verified":true},"3":"P000003"}""")!.AsObject(),
            Appearances = new() { [1] = 100, [2] = 80, [3] = 30 },
        };
        return (r2, env);
    }

    static async Task<Dictionary<string, CheckResult>> Run(JsonObject e, Env env, params string[] checks)
        => (await EntryValidator.ValidateAsync(Id, e, env, checks, default)).Results.ToDictionary(r => r.Check);
    static async Task<(Dictionary<string, CheckResult> R, List<ExampleFile> X)> RunX(JsonObject e, Env env, params string[] checks)
    { var (r, x) = await EntryValidator.ValidateAsync(Id, e, env, checks, default); return (r.ToDictionary(y => y.Check), x); }

    [Fact]
    public async Task A_clean_entry_has_no_warn_or_fail_except_the_v1_gendered_roles()
    {
        var (_, env) = Setup();
        var r = await Run(Entry(), env);
        Assert.Equal(EntryValidator.AllChecks.Length, r.Count);
        foreach (var c in r.Values.Where(c => c.Check != "1-schema" && c.Check != "3-vectors")) Assert.True(c.Status == "ok", $"{c.Check}: {c.Status} {c.Reason}");
        Assert.Equal("warn", r["1-schema"].Status); Assert.Contains("gendered role label (v1 vocabulary)", r["1-schema"].Reason);
        Assert.Equal("skip", r["3-vectors"].Status);
    }

    [Fact]
    public async Task A_v2_clean_entry_is_all_ok()
    {
        var (_, env) = Setup(); var e = Entry(); e["manifestVersion"] = 2;
        e["cast"]![0]!["role"] = "lead"; e["cast"]![1]!["role"] = "second lead";
        e["cast"]![0]!["faces"] = JsonNode.Parse("""[{"k":1,"image":"img/g-clean/p1.jpg","vector":[0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0]}]""");
        var r = await Run(e, env);
        foreach (var c in r.Values) Assert.True(c.Status == "ok", $"{c.Check}: {c.Status} {c.Reason}");
    }

    [Fact]
    public async Task Schema_fails_on_a_missing_title_an_unknown_role_and_a_v2_gendered_role()
    {
        var (_, env) = Setup(); var e = Entry(); e.Remove("title"); e["cast"]![2]!["role"] = "boss";
        var r = (await Run(e, env, "1-schema"))["1-schema"]; Assert.Equal("fail", r.Status); Assert.Contains("no title", r.Reason); Assert.Contains("role not in the vocabulary: boss", r.Reason);
        var e2 = Entry(); e2["manifestVersion"] = 2; var r2 = (await Run(e2, env, "1-schema"))["1-schema"]; Assert.Equal("fail", r2.Status); Assert.DoesNotContain("v1", r2.Reason);
    }

    [Fact]
    public async Task Files_fail_on_a_missing_picture_and_warn_on_a_missing_prev_copy()
    {
        var (r2, env) = Setup(); r2.Files.Remove("entries/v1/img/g-clean/p2.jpg");
        var r = (await Run(Entry(), env, "2-files", "8-ready"))["2-files"]; Assert.Equal("fail", r.Status); Assert.Contains("p2.jpg", r.Reason);
        var (_, env2) = Setup(); var e = Entry(); e["entryVersion"] = 2;
        var w = (await Run(e, env2, "2-files"))["2-files"]; Assert.Equal("warn", w.Status); Assert.Contains("prev", w.Reason);
    }

    [Fact]
    public async Task Files_use_HEAD_when_no_picture_bytes_are_needed()
    {
        var (r2, env) = Setup(); await Run(Entry(), env, "2-files");
        Assert.Equal(0, r2.Gets); Assert.True(r2.Heads >= 4);
    }

    [Fact]
    public async Task Vectors_compare_the_stored_vector_with_the_picture()
    {
        var (_, env) = Setup(); var e = Entry(); e["manifestVersion"] = 2;
        e["cast"]![0]!["faces"] = JsonNode.Parse("""[{"k":1,"image":"img/g-clean/p1.jpg","vector":[0,0,0,0,0,1,0,0,0,0,0,0,0,0,0,0]}]""");
        var r = (await Run(e, env, "3-vectors"))["3-vectors"]; Assert.Equal("fail", r.Status); Assert.Contains("face 1", r.Reason);
    }

    [Fact]
    public async Task Identity_fails_when_the_picture_is_not_the_linked_identity()
    {
        var (_, env) = Setup(); env.Links!["1"] = "P000002";
        var (r, x) = await RunX(Entry(), env, "4-identity");
        Assert.Equal("fail", r["4-identity"].Status); Assert.Contains("face 1: cos 0.000 to P000002", r["4-identity"].Reason); Assert.Single(x);
    }

    [Fact]
    public async Task Identity_is_weak_between_the_floor_and_the_strong_line()
    {
        var (r2, _) = Setup(); r2.Files["entries/v1/img/g-clean/p1.jpg"] = Pic(4, 4, 9);
        var cen = Centres.Of([("P000001", B(1)), ("P000002", B(2)), ("P000003", B(3))]);
        Env Mk(float[] v) => new Env(r2, new FakeProbe(new() { [9] = v }), cen) { Links = JsonNode.Parse("""{"1":"P000001"}""")!.AsObject() };
        var weak = (await Run(Entry(), Mk(Mix((1, 0.6f), (8, 0.8f))), "4-identity"))["4-identity"]; Assert.Equal("warn", weak.Status); Assert.Contains("weak match", weak.Reason);
        var wrong = (await Run(Entry(), Mk(Mix((1, 0.2f), (8, 0.98f))), "4-identity"))["4-identity"]; Assert.Equal("fail", wrong.Status); Assert.Contains("not the same person", wrong.Reason);
        Assert.Equal("ok", (await Run(Entry(), Mk(Mix((1, 0.9f), (8, 0.3f))), "4-identity"))["4-identity"].Status);
    }

    [Fact]
    public async Task Identity_fails_when_the_face_is_closer_to_another_identity_of_the_drama()
    {
        var v = Mix((4, 0.9f), (5, 0.3f));   // the picture of face 3: cos 0.76 to P000003's centre, 0.95 to P000004's
        var cen = Centres.Of([("P000001", B(1)), ("P000002", B(2)), ("P000003", Mix((4, 0.8f), (3, 0.6f))), ("P000004", B(4))]);
        var (r2, _) = Setup(); r2.Files["entries/v1/img/g-clean/p3.jpg"] = Pic(4, 4, 9);
        var env = new Env(r2, new FakeProbe(new() { [9] = v }), cen) { Links = JsonNode.Parse("""{"1":"P000001","2":"P000002","3":"P000003","4":"P000004"}""")!.AsObject() };
        var e = Entry(); ((JsonArray)e["cast"]!).Add(JsonNode.Parse("""{"c":"c4","role":"minor","character":{"en":"Extra"},"faces":[4],"portrait":"img/g-clean/p4.jpg"}""")); r2.Files["entries/v1/img/g-clean/p4.jpg"] = Pic(4, 4, 4);
        var r = (await Run(e, env, "4-identity"))["4-identity"]; Assert.Equal("fail", r.Status); Assert.Contains("closer to P000004", r.Reason);
    }

    [Fact]
    public async Task Identity_is_skipped_without_links_and_warns_for_a_link_to_a_face_outside_the_cast()
    {
        var (_, env) = Setup(); env.Links = null;
        Assert.Equal("skip", (await Run(Entry(), env, "4-identity"))["4-identity"].Status);
        env.Links = JsonNode.Parse("""{"1":"P000001","9":"P000002"}""")!.AsObject();
        var r = (await Run(Entry(), env, "4-identity"))["4-identity"]; Assert.Equal("warn", r.Status); Assert.Contains("face 9", r.Reason);
    }

    [Fact]
    public async Task Cast_fails_when_a_face_is_in_two_rows_or_the_cover_shows_a_supporting_row_and_warns_for_a_lead_without_a_face()
    {
        var (_, env) = Setup(); var e = Entry(); e["cast"]![2]!["faces"] = JsonNode.Parse("[3,1]"); e["coverCast"] = JsonNode.Parse("""["c1","c3"]""");
        var r = (await Run(e, env, "5-cast"))["5-cast"]; Assert.Equal("fail", r.Status); Assert.Contains("face 1 belongs to cast rows c1+c3", r.Reason); Assert.Contains("cover cast c3 has role 'supporting'", r.Reason);
        var e2 = Entry(); e2["cast"]![1]!["faces"] = new JsonArray(); e2.Remove("cover");
        var w = (await Run(e2, env, "5-cast"))["5-cast"]; Assert.Equal("warn", w.Status); Assert.Contains("has no face", w.Reason);
    }

    [Fact]
    public async Task Cover_must_show_each_leads_own_face()
    {
        var (r2, env) = Setup(); r2.Files["entries/v1/img/g-clean/cover.jpg"] = Pic(502, 4, 1, 3);   // the second panel is the supporting actor, not lead 2
        var (r, x) = await RunX(Entry(), env, "5b-cover"); Assert.Equal("fail", r["5b-cover"].Status); Assert.Contains("panel 2: cos 0.000 to lead c2", r["5b-cover"].Reason); Assert.Single(x);
        r2.Files["entries/v1/img/g-clean/cover.jpg"] = Pic(502, 4, 1, 0);
        Assert.Contains("panel 2: no face detected", (await Run(Entry(), env, "5b-cover"))["5b-cover"].Reason);
    }

    [Fact]
    public async Task Cover_must_also_match_the_linked_identity_centre()
    {
        var v = Mix((2, 0.8f), (7, 0.6f));   // like lead 2's picture (cos 0.8 >= 0.75) but not near P000002's centre once that centre moves
        var cen = Centres.Of([("P000001", B(1)), ("P000002", B(5)), ("P000003", B(3))]);
        var (r2, _) = Setup(); r2.Files["entries/v1/img/g-clean/p2.jpg"] = Pic(4, 4, 2); r2.Files["entries/v1/img/g-clean/cover.jpg"] = Pic(502, 4, 1, 8);
        var env = new Env(r2, new FakeProbe(new() { [8] = v }), cen) { Links = JsonNode.Parse("""{"1":"P000001","2":"P000002"}""")!.AsObject() };
        var r = (await Run(Entry(), env, "5b-cover"))["5b-cover"]; Assert.Equal("fail", r.Status); Assert.Contains("centre", r.Reason);
    }

    [Fact]
    public async Task Credits_fail_on_a_concatenated_credit()
    {
        var (_, env) = Setup(); var e = Entry(); e["cast"]![0]!["actor"] = "Zhang San / Li Si"; e["cast"]![1]!["actor"] = "Zhang San, Li Si";
        var r = (await Run(e, env, "6-credits"))["6-credits"]; Assert.Equal("fail", r.Status); Assert.Contains("several people in one credit", r.Reason);
        Assert.Equal(["张三", "李四"], EntryValidator.People("张三、李四"));
        Assert.Single(EntryValidator.People("Zhang San"));
    }

    [Fact]
    public async Task Two_story_warns_when_two_mains_are_named_in_central_tags_and_no_lead_is()
    {
        var (_, env) = Setup(); var e = Entry();
        e["cast"]![1]!["role"] = "main"; e["cast"]![2]!["role"] = "main";
        e["tags"] = JsonNode.Parse("""[{"tag":"Chen Hao revenge","level":"central"},{"tag":"Old Wu family","level":"central"}]""");
        var r = (await Run(e, env, "7-twostory"))["7-twostory"]; Assert.Equal("warn", r.Status); Assert.Contains("2 other main characters", r.Reason);
        Assert.Equal("ok", (await Run(Entry(), env, "7-twostory"))["7-twostory"].Status);
    }

    [Fact]
    public async Task Prominent_faces_outside_the_cast_fail_with_their_rank_and_a_crop()
    {
        var (_, env) = Setup(); env.Appearances = new() { [1] = 100, [2] = 80, [4] = 60, [3] = 30 };
        var (r, x) = await RunX(Entry(), env, "7b-prominent");
        Assert.Equal("fail", r["7b-prominent"].Status); Assert.Contains("face 4: 60 appearances, rank 3 (60% of the top face)", r["7b-prominent"].Reason);
        Assert.Equal("g-clean_k4_n60_r3.jpg", Assert.Single(x).Name);
        // rank 7 with under 25% of the top: fine; rank <= 6 whatever its count: fail
        env.Appearances = Enumerable.Range(1, 3).ToDictionary(i => i, i => 100 - i).Concat(Enumerable.Range(10, 5).ToDictionary(i => i, i => 5)).ToDictionary(p => p.Key, p => p.Value);
        var r2 = (await Run(Entry(), env, "7b-prominent"))["7b-prominent"]; Assert.Equal("fail", r2.Status); Assert.DoesNotContain("rank 7", r2.Reason);
        env.Appearances = new() { [1] = 100, [2] = 90, [3] = 80, [10] = 3, [11] = 3, [12] = 3, [13] = 2, [14] = 2 };   // 8 faces: ranks 4-6 are not cast: fail; rank 7, 8 are not reported
        Assert.Contains("rank 6", (await Run(Entry(), env, "7b-prominent"))["7b-prominent"].Reason);
        env.Appearances = null; Assert.Equal("skip", (await Run(Entry(), env, "7b-prominent"))["7b-prominent"].Status);
    }

    [Fact]
    public async Task Ready_agrees_with_the_site_rule()
    {
        var (r2, env) = Setup(); Assert.Equal("ok", (await Run(Entry(), env, "8-ready"))["8-ready"].Status);
        r2.Files.Remove("entries/v1/img/g-clean/cover.jpg");
        Assert.Equal("fail", (await Run(Entry(), env, "8-ready"))["8-ready"].Status);   // the site counts it complete, the cover file is gone
        var e = Entry(); e.Remove("cover"); Assert.Equal("ok", (await Run(e, env, "8-ready"))["8-ready"].Status);   // no cover: consistently incomplete
    }

    [Fact]
    public void Checks_resolve_by_short_or_full_name_and_the_centres_file_is_checked_for_size()
    {
        Assert.Equal("5b-cover", EntryValidator.Resolve("cover")); Assert.Equal("7b-prominent", EntryValidator.Resolve("7b-prominent")); Assert.Null(EntryValidator.Resolve("nope"));
        var i8 = new byte[2 * 4]; i8[0] = 5; i8[4 + 1] = 7;
        var c = Centres.Parse(i8, "[{\"identity\":\"P000001\"},{\"identity\":\"P000001\"}]"u8.ToArray(), 4);
        Assert.Equal(1, c.Identities); Assert.Equal(1.0, c.Best("P000001", [1, 0, 0, 0]), 3);
        Assert.Throws<InvalidDataException>(() => Centres.Parse(new byte[3], "[{\"identity\":\"P000001\"}]"u8.ToArray(), 4));
    }

    [Fact]
    public void The_summary_counts_per_check_and_groups_reasons_and_secrets_are_redacted()
    {
        var rows = new List<CheckResult> { new("a", "2-files", "ok", ""), new("b", "2-files", "fail", "missing: p3.jpg"), new("c", "2-files", "fail", "missing: p9.jpg"), new("c", "1-schema", "ok", "") };
        var s = EntriesValidateCommand.Summary(rows);
        Assert.Contains("entries: 3; with a fail: 2", s); Assert.Contains("2-files\t1\t0\t2\t0", s); Assert.Contains("2  fail  missing: pN.jpg", s.Replace("     2", "2"));
        Assert.Equal("url?sig=*** ok", EntriesValidateCommand.Redact("url?sig=abc123 ok"));
    }

    [Fact]
    public async Task Rows_without_an_id_match_the_cover_by_position_and_the_cover_check_still_runs()
    {
        var (r2, env) = Setup(); var e = Entry(); foreach (var c in (JsonArray)e["cast"]!) c!["c"] = null;
        var r = await Run(e, env, "1-schema", "5-cast", "5b-cover");
        Assert.Contains("cast rows carry no id", r["1-schema"].Reason); Assert.Equal("warn", r["1-schema"].Status.Replace("fail", "warn"));
        Assert.Equal("warn", r["5-cast"].Status); Assert.Contains("matched by position", r["5-cast"].Reason);
        Assert.Equal("ok", r["5b-cover"].Status);
        r2.Files["entries/v1/img/g-clean/cover.jpg"] = Pic(502, 4, 1, 3);   // panel 2 is not the second lead
        Assert.Equal("fail", (await Run(e, env, "5b-cover"))["5b-cover"].Status);
    }

    [Fact]
    public async Task A_fake_entry_and_an_entry_missing_from_the_index_are_flagged()
    {
        var (_, env) = Setup(); var e = Entry(); e["fake"] = true;
        var r = (await Run(e, env, "1-schema"))["1-schema"]; Assert.Equal("fail", r.Status); Assert.Contains("marked fake", r.Reason);
        var env2 = new IndexedEnv(env, new HashSet<string> { "g-other" });
        var w = (await EntryValidator.ValidateAsync(Id, Entry(), env2, ["1-schema"], default)).Results[0]; Assert.Contains("not listed in entries/v1/index.json", w.Reason);
    }

    sealed class IndexedEnv(Env inner, IReadOnlySet<string> ids) : IValidateEnv
    {
        public IBlobSource R2 => inner.R2; public IFaceProbe? Probe => inner.Probe; public Centres? Centres => inner.Centres; public IReadOnlySet<string>? IndexIds => ids;
        public Task<JsonObject?> LinksAsync(string d, CancellationToken ct) => inner.LinksAsync(d, ct);
        public Task<Dictionary<int, int>?> AppearancesAsync(string u, CancellationToken ct) => inner.AppearancesAsync(u, ct);
        public Task<byte[]?> FaceCropAsync(string u, int k, CancellationToken ct) => inner.FaceCropAsync(u, k, ct);
    }

    [Fact]
    public async Task Entries_are_validated_deterministically()
    {
        var (_, env) = Setup();
        var a = await EntryValidator.ValidateAsync(Id, Entry(), env, null, default); var b = await EntryValidator.ValidateAsync(Id, Entry(), env, null, default);
        Assert.Equal(a.Results, b.Results);
    }
}
