using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>Owner gate 2026-12-21: prominent faces must be cast (g-EwGZwSrAjTo: two credited male leads, one face).</summary>
public class ProminentFacesTests
{
    static JsonArray Cast() => (JsonArray)JsonNode.Parse("""
        [{"role":"lead","actor":"张庭睿","actorEn":"Zhang Ting Rui","who":"the groom","character":{"en":"Zhou Chuan","zh":"周川"},"cluster":1,"faces":[1]},
         {"role":"lead","actor":null,"who":"the bride","character":{"en":"Lin Xia","zh":"林夏"},"cluster":0,"faces":[0]}]
        """)!;

    // face 0 and 1 cast; face 2 (a second man) is the third most on screen and uncast; face 9 is a bit part
    static Dictionary<int, int> Counts() => new() { [0] = 200, [1] = 150, [2] = 120, [3] = 40, [4] = 30, [5] = 20, [6] = 15, [7] = 12, [9] = 5 };
    const string Problems = """{"problems":[{"source":"credits:persons","what":"Xufeng: '张庭睿 / Zhang Ting Rui   蓝博 / Lan Bo' -> unassigned (张庭睿 / Zhang Ting Rui; 蓝博 / Lan Bo)"}]}""";

    [Fact]
    public void An_uncast_face_in_the_top_six_blocks_and_a_bit_part_does_not()
    {
        var u = ProminentFaces.Uncast(Counts(), ProminentFaces.CastFaces(Cast()));
        Assert.DoesNotContain(9, u.Select(f => f.Id));
        Assert.DoesNotContain(7, u.Select(f => f.Id));
        Assert.Contains(2, u.Select(f => f.Id));
    }

    [Fact]
    public void The_top_six_and_the_quarter_rule_pick_the_faces()
    {
        var u = ProminentFaces.Uncast(Counts(), [0, 1]);
        Assert.Equal([2, 3, 4, 5], u.Select(f => f.Id));       // top 6 by count: 0,1,2,3,4,5
        Assert.Equal(3, u[0].Rank);
        var few = new Dictionary<int, int> { [0] = 100, [1] = 90, [2] = 30, [3] = 26, [4] = 24 };
        Assert.Equal([2, 3], ProminentFaces.Uncast(few, [0, 1], null, top: 2).Select(f => f.Id));   // beyond the top 2: 30 and 26 are >= 25, 24 is not
        Assert.Empty(ProminentFaces.Uncast(new Dictionary<int, int>(), []));
    }

    [Fact]
    public void Samples_give_first_and_last_times()
    {
        var u = ProminentFaces.Uncast(new Dictionary<int, List<double>> { [0] = [1, 2, 3, 4], [2] = [10.5, 80, 300] }, [0]);
        Assert.Equal(2, Assert.Single(u).Id); Assert.Equal(10.5, u[0].First); Assert.Equal(300, u[0].Last);
    }

    [Fact]
    public void The_credited_person_no_row_has_is_a_hint()
    {
        var cast = Cast(); var un = ProminentFaces.UnassignedCredits(Problems, cast);
        Assert.Equal(["蓝博 / Lan Bo"], un);   // 张庭睿 is the actor of Zhou Chuan already
    }

    [Fact]
    public void The_reviewer_adds_the_second_man_with_the_second_credit()
    {
        var cast = Cast(); var un = ProminentFaces.UnassignedCredits(Problems, cast);
        var face = ProminentFaces.Uncast(Counts(), ProminentFaces.CastFaces(cast)).First(f => f.Id == 2);
        var prompt = ProminentFaces.Prompt(face, cast, un);
        Assert.Contains("Face 2", prompt); Assert.Contains("蓝博 / Lan Bo", prompt); Assert.Contains("Zhou Chuan", prompt);
        var how = ProminentFaces.Apply(cast, face, (JsonObject)JsonNode.Parse("""{"existing":null,"character":{"en":"lan bo","zh":"蓝博"},"role":"lead","actor":"蓝博","who":"the rival"}""")!, un);
        Assert.Contains("added as lead", how); Assert.Contains("credit", how);
        Assert.Equal(3, cast.Count);
        var row = cast.OfType<JsonObject>().Single(c => (int?)c["cluster"] == 2);
        Assert.Equal("Lan Bo", (string)row["character"]!["en"]!); Assert.Equal("蓝博", (string)row["actor"]!); Assert.Equal("Lan Bo", (string)row["actorEn"]!);
        Assert.Empty(ProminentFaces.Uncast(Counts(), ProminentFaces.CastFaces(cast)).Where(f => f.Id == 2));
    }

    [Fact]
    public void An_unknown_role_is_main_and_an_unlisted_credit_is_not_taken()
    {
        var cast = Cast(); var face = new ProminentFaces.Face(2, 120, 3, 5, 90);
        ProminentFaces.Apply(cast, face, (JsonObject)JsonNode.Parse("""{"character":{"en":"Lan Bo"},"role":"hero","actor":"王五"}""")!, ["蓝博 / Lan Bo"]);
        var row = cast.OfType<JsonObject>().Single(c => (int?)c["cluster"] == 2);
        Assert.Equal("main", (string)row["role"]!); Assert.Null((string?)row["actor"]);
    }

    [Fact]
    public void A_second_face_of_an_existing_character_joins_its_row_and_an_empty_answer_leaves_the_face()
    {
        var cast = Cast(); var face = new ProminentFaces.Face(2, 120, 3, 5, 90);
        Assert.Null(ProminentFaces.Apply(cast, face, (JsonObject)JsonNode.Parse("{}")!, []));
        Assert.StartsWith("face 2 given to", ProminentFaces.Apply(cast, face, (JsonObject)JsonNode.Parse("""{"existing":"Zhou Chuan"}""")!, []));
        Assert.Equal(2, cast.Count); Assert.Equal([1, 2], ((JsonArray)cast[0]!["faces"]!).Select(x => (int)x!));
    }

    [Fact]
    public void A_lead_with_no_face_while_a_second_lead_has_a_prominent_face_is_a_smell()
    {   // g-MdxT1FgxP3E: Yun Jinchen (male lead, credit, no face); Huo Xiao (face 1) made second lead
        var cast = (JsonArray)JsonNode.Parse("""
            [{"role":"lead","actor":"一航","character":{"en":"Yun Jinchen"},"faces":[]},
             {"role":"second lead","actor":null,"character":{"en":"Huo Xiao"},"cluster":1,"faces":[1]},
             {"role":"lead","character":{"en":"Lin Xia"},"faces":[0]}]
            """)!;
        Assert.Equal(["Yun Jinchen"], ProminentFaces.LeadFaceSmells(cast, new Dictionary<int, int> { [0] = 300, [1] = 280, [2] = 10 }));
        Assert.Empty(ProminentFaces.LeadFaceSmells(cast, new Dictionary<int, int> { [0] = 300, [1] = 20, [2] = 10 }, top: 1));
        Assert.Empty(ProminentFaces.LeadFaceSmells(Cast(), Counts()));
        var how = ProminentFaces.Apply(cast, new ProminentFaces.Face(2, 250, 3, 1, 90), (JsonObject)JsonNode.Parse("""{"existing":"Yun Jinchen"}""")!, []);
        Assert.StartsWith("face 2 given to Yun Jinchen", how); Assert.Equal(2, (int)cast[0]!["cluster"]!);
    }

    [Fact]
    public async Task Review_asks_once_per_face_and_reports_the_ones_left()
    {
        var cast = Cast(); var faces = new List<ProminentFaces.Face> { new(2, 120, 3, 5, 90), new(3, 40, 4, 5, 90) }; int calls = 0;
        var (done, left) = await ProminentFaces.ReviewAsync((p, _) => Task.FromResult<JsonObject?>(++calls == 1 ? (JsonObject)JsonNode.Parse("""{"character":{"en":"Lan Bo"},"actor":"蓝博"}""")! : null), cast, faces, ["蓝博 / Lan Bo"]);
        Assert.Equal(2, calls); Assert.Single(done); Assert.Equal(3, Assert.Single(left).Id);
    }

    [Fact]
    public void The_windowed_folder_is_read_for_uncast_faces()
    {
        var d = Directory.CreateTempSubdirectory("prom").FullName;
        Directory.CreateDirectory(Path.Combine(d, "faces")); Directory.CreateDirectory(Path.Combine(d, "cast"));
        File.WriteAllText(Path.Combine(d, "faces", "checked.json"), """{"faces":[{"face":0,"c":"c1","seen":200},{"face":1,"c":"c2","seen":150},{"face":2,"c":"?","seen":120}]}""");
        File.WriteAllText(Path.Combine(d, "cast", "checked.json"), """{"cast":[{"c":"c1","faces":[0]},{"c":"c2","faces":[1]}]}""");
        Assert.Equal(2, Assert.Single(ProminentFaces.UncastFromSteps(d)).Id);
        Assert.Equal(ProminentFaces.Source, (string)ProminentFaces.Row("x")["source"]!);
    }

    [Fact]
    public async Task The_gate_gives_the_uncast_face_a_row_and_records_gate_rows()
    {
        var row = new JsonObject { ["entryCast"] = Cast().ToJsonString(), ["entryProblems"] = Problems };
        var samples = Counts().ToDictionary(kv => kv.Key, kv => Enumerable.Range(0, kv.Value).Select(i => i * 2.0).ToList());
        var asked = new List<string>();
        var o = await ProminentFaces.GateAsync(row, samples, (p, imgs) => { asked.Add(p); return Task.FromResult<JsonObject?>(asked.Count == 1 ? (JsonObject)JsonNode.Parse("""{"character":{"en":"Lan Bo","zh":"蓝博"},"role":"lead","actor":"蓝博","who":"the rival"}""")! : null); }, f => [[1, 2, 3]]);
        Assert.NotNull(o); Assert.True(o!.Changed);
        Assert.Contains("蓝博 / Lan Bo", asked[0]);
        var cast = (JsonArray)JsonNode.Parse((string)row["entryCast"]!)!;
        Assert.Equal("蓝博", (string)cast.OfType<JsonObject>().Single(c => (int?)c["cluster"] == 2)["actor"]!);
        var pr = (string)row["entryProblems"]!;
        Assert.Contains(ProminentFaces.Source, pr); Assert.Contains("open", pr);   // faces 3..5 got no answer: open rows
        Assert.Null(await ProminentFaces.GateAsync(new JsonObject { ["entryCast"] = Cast().ToJsonString() }, new Dictionary<int, List<double>> { [0] = [1, 2], [1] = [3] }, (p, i) => Task.FromResult<JsonObject?>(null)));
    }

    [Fact]
    public async Task A_live_pass_writes_only_the_cast_the_problems_and_the_next_entry_version()
    {
        var row = new JsonObject { ["entryCast"] = Cast().ToJsonString(), ["entryProblems"] = Problems };
        var samples = Counts().ToDictionary(kv => kv.Key, kv => Enumerable.Range(0, kv.Value).Select(i => i * 2.0).ToList());
        await ProminentFaces.GateAsync(row, samples, (p, imgs) => Task.FromResult<JsonObject?>((JsonObject)JsonNode.Parse("""{"character":{"en":"Wei Ming","zh":"魏明"},"role":"main","actor":null,"who":"the rival"}""")!), f => []);
        var props = ProminentFacesCommand.LiveProps(row, 4);
        Assert.Equal(["entryCast", "entryProblems", "entryVersion"], props.Select(kv => kv.Key).ToArray());
        Assert.Equal(5, (int)props["entryVersion"]!);
        Assert.Contains(ProminentFaces.Source, (string)props["entryProblems"]!);
        Assert.Contains("Wei Ming", (string)props["entryCast"]!);
    }

    static JsonArray LeadCast() => (JsonArray)JsonNode.Parse("""
        [{"role":"lead","actor":null,"actorEn":null,"who":"the groom","character":{"en":"Yun Jinchen","zh":"云锦宸"},"cluster":null,"faces":[]},
         {"role":"second lead","actor":"一航","actorEn":"Yi Hang","who":"the rival","character":{"en":"Huo Xiao","zh":"霍骁"},"cluster":1,"faces":[1]}]
        """)!;
    static Dictionary<int, List<double>> LeadSamples() => new() { [1] = Enumerable.Range(0, 50).Select(x => (double)x * 10).ToList(), [2] = [5, 6, 7] };
    static JsonObject Row(string cast) => new() { ["entryCast"] = cast, ["entryProblems"] = null };
    static Func<string, IReadOnlyList<byte[]>, Task<JsonObject?>> Says(string d) => (p, s) => Task.FromResult<JsonObject?>(new JsonObject { ["decision"] = d, ["why"] = "w" });
    static Task<JsonObject?> No(string p, IReadOnlyList<byte[]> s) => Task.FromResult<JsonObject?>(null);

    [Fact]
    public void The_lead_case_names_the_faceless_lead_and_the_face_holder()
    {
        var c = ProminentFaces.LeadCase(LeadCast(), LeadSamples());
        Assert.Equal("Yun Jinchen", (string?)c!.Value.Lead["character"]!["en"]);
        Assert.Equal("Huo Xiao", (string?)c.Value.Holder["character"]!["en"]);
        Assert.Equal(1, c.Value.Face.Id);
        Assert.Null(ProminentFaces.LeadCase(Cast(), LeadSamples()));
    }

    [Fact]
    public async Task Move_gives_the_face_to_the_lead_and_the_credit_follows_it()
    {
        var row = Row(LeadCast().ToJsonString());
        var g = await ProminentFaces.GateAsync(row, LeadSamples(), No, null, Says("move"));
        var cast = JsonNode.Parse((string)row["entryCast"]!)!.AsArray();
        Assert.Equal([1], cast[0]!["faces"]!.AsArray().Select(x => (int)x!));
        Assert.Empty(cast[1]!["faces"]!.AsArray());
        Assert.Equal("一航", (string?)cast[0]!["actor"]); Assert.Null((string?)cast[1]!["actor"]);
        Assert.Contains("repaired", (string)row["entryProblems"]!); Assert.Contains(ProminentFaces.LeadDecisionSource, (string)row["entryProblems"]!);
        Assert.True(g!.Changed);
    }

    [Fact]
    public async Task Swap_exchanges_the_roles_and_leaves_the_face_and_the_credit_with_its_row()
    {
        var row = Row(LeadCast().ToJsonString());
        await ProminentFaces.GateAsync(row, LeadSamples(), No, null, Says("swap"));
        var cast = JsonNode.Parse((string)row["entryCast"]!)!.AsArray();
        Assert.Equal("second lead", (string?)cast[0]!["role"]); Assert.Equal("lead", (string?)cast[1]!["role"]);
        Assert.Equal("一航", (string?)cast[1]!["actor"]);
        Assert.Contains("entryCover", (string)row["entryProblems"]!);   // the cover follows by a picture repair: recorded open
    }

    [Fact]
    public async Task Leave_and_no_answer_change_nothing_and_stay_open()
    {
        foreach (var ask in new[] { Says("leave"), (Func<string, IReadOnlyList<byte[]>, Task<JsonObject?>>)No })
        {
            var row = Row(LeadCast().ToJsonString()); var before = row["entryCast"]!.ToString();
            var g = await ProminentFaces.GateAsync(row, LeadSamples(), No, null, ask);
            Assert.Equal(before, (string)row["entryCast"]!); Assert.False(g!.Changed);
            Assert.Contains("open", (string)row["entryProblems"]!); Assert.Contains(ProminentFaces.LeadDecisionSource, (string)row["entryProblems"]!);
        }
    }

    [Fact]
    public void Dedupe_keeps_one_of_each_lead_face_row_and_the_counts_follow()
    {
        var p = (string?)null;
        for (int k = 0; k < 3; k++) { p = RepairRecord.AddProblem(p, ProminentFaces.LeadFaceSource, "cast", "cast.face", "lead has no face", "open"); p = RepairRecord.AddProblem(p, ProminentFaces.LeadDecisionSource, "cast", "cast.face", "left", "open"); }
        var d = JsonNode.Parse(ProminentFaces.DedupeLead(p)!)!;
        Assert.Equal(2, d["problems"]!.AsArray().Count); Assert.Equal(2, (int)d["open"]!); Assert.Equal(2, (int)d["found"]!);
    }

    [Fact]
    public void Cover_repaired_closes_the_open_entryCover_row()
    {
        var p = RepairRecord.AddProblem(null, ProminentFaces.LeadDecisionSource, "pictures", "entryCover", "cover not rebuilt", "open");
        var d = JsonNode.Parse(ProminentFaces.CoverRepaired(p)!)!;
        Assert.Equal("repaired", (string?)d["problems"]![0]!["status"]); Assert.Equal(0, (int)d["open"]!); Assert.Equal(1, (int)d["repaired"]!);
    }
}
