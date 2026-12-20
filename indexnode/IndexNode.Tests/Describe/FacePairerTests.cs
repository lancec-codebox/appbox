using System.Text.Json.Nodes;
using IndexNode;
using Xunit;

namespace IndexNode.Tests;

public class FacePairerTests
{
    static string Hms(double s) { var i = (int)s; return $"{i / 3600}:{i / 60 % 60:D2}:{i % 60:D2}"; }
    static List<double> Range(params (double A, double B)[] rs) => rs.SelectMany(r => Enumerable.Range(0, Math.Max(0, (int)((r.B - r.A) / 4))).Select(i => r.A + i * 4.0)).ToList();
    static JsonObject Ch(string id, string en, string who, params double[] times) => new() { ["id"] = id, ["en"] = en, ["who"] = who, ["times"] = new JsonArray(times.Select(t => (JsonNode?)Hms(t)).ToArray()) };
    static JsonObject Cl(string name, double a, double b) => new() { ["claim"] = $"{name} acts.", ["times"] = new JsonArray(Hms(a), Hms(b)) };
    static JsonObject Cast(string c, string role) => new() { ["c"] = c, ["role"] = role };
    static JsonObject Look(string g, string age = "20s") => new() { ["gender"] = g, ["age"] = age, ["phrase"] = "x" };
    static List<Dictionary<string, object>> None => [];

    static FacePairer.Input In(JsonArray roster, JsonArray claims, JsonArray cast, Dictionary<int, List<double>> samples, Dictionary<string, List<FacePairer.Candidate>>? cands = null,
        string? pov = null, Dictionary<int, JsonObject>? looks = null, HashSet<int>? mixed = null, Func<FacePairer.AliasQuestion, bool?>? confirm = null) =>
        new() { Roster = roster, Claims = Dense(claims), Cast = cast, Samples = samples, Candidates = cands ?? [], Pov = pov, Looks = looks ?? [], Mixed = mixed ?? [], Confirm = confirm };

    // real claims cover about a minute (1 to 3 times); a test claim that spans longer stands for several of them
    static JsonArray Dense(JsonArray claims)
    {
        var o = new JsonArray();
        foreach (var c in claims.OfType<JsonObject>())
        {
            var t = ((JsonArray)c["times"]!).Select(x => FacePairerTestsSecs((string)x!)).ToList();
            if (t.Count == 0) continue;
            for (double a = t[0]; a <= t[^1]; a += 60) o.Add(new JsonObject { ["claim"] = c["claim"]!.DeepClone(), ["times"] = new JsonArray(Hms(a), Hms(Math.Min(a + 40, t[^1]))) });
        }
        return o;
    }
    static double FacePairerTestsSecs(string s) { var p = s.Split(':').Select(int.Parse).ToArray(); return p[0] * 3600 + p[1] * 60 + p[2]; }

    static FacePairer.Candidate C(int f) => new(f, "model");

    // the Iit4tx9hSNk shape: the model put the heroine on her rival's face (2, 697 s) and the rival on the heroine's (0, 2,016 s)
    static (JsonArray Roster, JsonArray Claims, JsonArray Cast, Dictionary<int, List<double>> Samples) Iit()
    {
        (double, double)[] lead = [(200, 700), (1400, 1900), (3000, 3500), (4400, 4900)], rival = [(800, 1000), (2000, 2200), (3600, 3800)], dong = [(1000, 1400), (2300, 2900)];
        var samples = new Dictionary<int, List<double>> { [0] = Range(lead), [2] = Range(rival), [1] = Range(dong) };
        var roster = new JsonArray(Ch("c1", "Lin Wan", "she, the heroine"), Ch("c2", "Su Yuqing", "she, the rival"), Ch("c3", "Dong Sifan", "he, the minister"));
        var claims = new JsonArray();
        foreach (var (a, b) in lead) claims.Add(Cl("Lin Wan", a, b));
        foreach (var (a, b) in rival) claims.Add(Cl("Su Yuqing", a, b));
        foreach (var (a, b) in dong) claims.Add(Cl("Dong Sifan", a, b));
        return (roster, claims, new JsonArray(Cast("c1", "female lead"), Cast("c2", "support"), Cast("c3", "support")), samples);
    }

    [Fact]
    public void Swapped_model_ties_are_corrected_by_the_evidence()
    {
        var (roster, claims, cast, samples) = Iit();
        var cands = new Dictionary<string, List<FacePairer.Candidate>> { ["c1"] = [C(2)], ["c2"] = [C(0)], ["c3"] = [C(1)] };
        var r = FacePairer.Pair(In(roster, claims, cast, samples, cands));
        Assert.Equal(0, r.Picks["c1"].Face); Assert.Equal(2, r.Picks["c2"].Face); Assert.Equal(1, r.Picks["c3"].Face);
        Assert.All(r.Picks.Values, p => Assert.Equal("paired", p.Status));
        Assert.Contains(r.Picks["c1"].Excluded, e => e.Face == 2);   // the rival's face is excluded with a reason, not just outscored
        Assert.NotEmpty(r.Picks["c1"].Excluded.First(e => e.Face == 2).Reason);
        Assert.NotNull(r.ToJson(In(roster, claims, cast, samples, cands))["characters"]);
    }

    [Fact]
    public void Without_candidates_all_main_faces_are_scored()
    {
        var (roster, claims, cast, samples) = Iit();
        var r = FacePairer.Pair(In(roster, claims, cast, samples));
        Assert.Equal(0, r.Picks["c1"].Face); Assert.Equal(2, r.Picks["c2"].Face);
    }

    [Fact]
    public void Model_order_only_breaks_ties()
    {
        // two characters with no evidence at all: the first listed face wins; a strong evidence pair is never overruled by the list
        var samples = new Dictionary<int, List<double>> { [1] = Range((0, 800)), [2] = Range((900, 1700)) };
        var roster = new JsonArray(Ch("c1", "Aa Bb", "she"), Ch("c2", "Cc Dd", "he"));
        var claims = new JsonArray(Cl("Cc Dd", 900, 1700));
        var cast = new JsonArray(Cast("c1", "main"), Cast("c2", "main"));
        var r = FacePairer.Pair(In(roster, claims, cast, samples, new() { ["c1"] = [C(2), C(1)], ["c2"] = [C(1)] }));
        Assert.Equal(2, r.Picks["c2"].Face);   // evidence beats the list
        Assert.Equal(1, r.Picks["c1"].Face);   // 2 is held; the next listed face
    }

    // the alias shape: Lai Shun (f3, 365 s, no claim names him) is Zhao Yunzhou; the model tied Zhao to a tiny face 17

    [Fact]
    public void Same_best_face_asks_the_model_and_merges_on_yes()
    {
        var samples = new Dictionary<int, List<double>> { [3] = Range((400, 560), (4500, 4700)), [17] = Range((1800, 1810)), [0] = Range((600, 4400)) };
        var roster = new JsonArray(Ch("c1", "Lin Wan", "she"), Ch("c4", "Zhao Yunzhou", "he, the Crown Prince"), Ch("c5", "Lai Shun", "he, a servant"));
        var claims = new JsonArray(Cl("Lin Wan", 600, 4400), Cl("Zhao Yunzhou", 4500, 4700));
        var cast = new JsonArray(Cast("c1", "female lead"), Cast("c4", "male lead"), Cast("c5", "support"));
        var asked = new List<FacePairer.AliasQuestion>();
        var r = FacePairer.Pair(In(roster, claims, cast, samples, new() { ["c4"] = [C(17)], ["c5"] = [C(3)], ["c1"] = [C(0)] }, confirm: q => { asked.Add(q); return true; }));
        var q = Assert.Single(asked);
        Assert.Equal("c4", q.KeepId); Assert.Equal("c5", q.DropId); Assert.Equal(3, q.Face);
        Assert.Equal(3, r.Picks["c4"].Face); Assert.Equal("merged", r.Picks["c5"].Status);
        var m = Assert.Single(r.Merges); Assert.Equal(("c4", "c5"), (m.Keep, m.Drop));
        Assert.Equal(0, r.Picks["c1"].Face);
    }

    [Fact]
    public void Alias_refused_gives_the_face_to_the_higher_lift_and_leaves_the_other_unpaired_with_a_problem_row()
    {
        var samples = new Dictionary<int, List<double>> { [3] = Range((2000, 2300), (3000, 3200)), [9] = Range((300, 1500), (3600, 4500)) };
        var roster = new JsonArray(Ch("c4", "Zhao Yunzhou", "he"), Ch("c5", "Lai Shun", "he"));
        var claims = new JsonArray(Cl("Zhao Yunzhou", 2000, 2300), Cl("Lai Shun", 3000, 3200));
        var cast = new JsonArray(Cast("c4", "male lead"), Cast("c5", "support"));
        var inp = In(roster, claims, cast, samples, confirm: _ => false);
        var r = FacePairer.Pair(new FacePairer.Input { Roster = inp.Roster, Claims = inp.Claims, Cast = inp.Cast, Samples = inp.Samples, Confirm = inp.Confirm, Settings = new(TimeTolerance: 1e9) });   // the clock rule off: both names really are on this face
        Assert.Equal(3, r.Picks["c4"].Face); Assert.Null(r.Picks["c5"].Face); Assert.Empty(r.Merges);
        Assert.Contains(r.Problems, p => (string?)p["c"] == "c5");
        Assert.Single(r.AliasQuestions);
    }

    [Fact]
    public void A_face_the_clock_excluded_for_the_later_name_stays_with_the_earlier_name_when_the_model_says_no()
    {
        var samples = new Dictionary<int, List<double>> { [3] = Range((400, 560), (4500, 4700)), [9] = Range((600, 4400)) };
        var roster = new JsonArray(Ch("c4", "Zhao Yunzhou", "he"), Ch("c5", "Lai Shun", "he"));
        var claims = new JsonArray(Cl("Zhao Yunzhou", 4500, 4700));
        var r = FacePairer.Pair(In(roster, claims, new JsonArray(Cast("c4", "male lead"), Cast("c5", "support")), samples, new() { ["c5"] = [C(3)] }, confirm: _ => false));
        Assert.Equal(3, r.Picks["c5"].Face); Assert.Null(r.Picks["c4"].Face); Assert.Empty(r.Merges);
    }

    // a female-POV drama: the male lead has few shots, a villain many. No swap, and no pov row while the heroine holds the most-seen face

    [Fact]
    public void Male_lead_with_few_shots_is_not_swapped_with_a_big_villain_in_a_female_pov_drama()
    {
        var samples = new Dictionary<int, List<double>> { [4] = Range((100, 1500), (3000, 4000)), [5] = Range((1600, 1700), (4100, 4200)), [6] = Range((1700, 2900), (4300, 4800)) };
        var roster = new JsonArray(Ch("c1", "Lin Wan", "she, heroine"), Ch("c2", "Zhou Ran", "he, the hero"), Ch("c3", "Duke Mo", "he, the villain"));
        var claims = new JsonArray(Cl("Lin Wan", 100, 1500), Cl("Lin Wan", 3000, 4000), Cl("Zhou Ran", 1600, 1700), Cl("Zhou Ran", 4100, 4200), Cl("Duke Mo", 1700, 2900), Cl("Duke Mo", 4300, 4800));
        var cast = new JsonArray(Cast("c1", "female lead"), Cast("c2", "male lead"), Cast("c3", "support"));
        var cands = new Dictionary<string, List<FacePairer.Candidate>> { ["c2"] = [C(5), C(6)], ["c3"] = [C(6)], ["c1"] = [C(4)] };
        var r = FacePairer.Pair(In(roster, claims, cast, samples, cands, pov: "female-pov"));
        Assert.Equal(5, r.Picks["c2"].Face); Assert.Equal(6, r.Picks["c3"].Face); Assert.Equal(4, r.Picks["c1"].Face);
        Assert.Equal(4, r.MostSeen);
        Assert.Empty(r.Problems);
    }

    [Fact]
    public void Pov_lead_without_the_most_seen_face_is_a_row_not_a_swap()
    {
        var samples = new Dictionary<int, List<double>> { [4] = Range((100, 1500)), [6] = Range((1700, 4800)) };
        var roster = new JsonArray(Ch("c1", "Lin Wan", "she"), Ch("c3", "Duke Mo", "he"));
        var claims = new JsonArray(Cl("Lin Wan", 100, 1500), Cl("Duke Mo", 1700, 4800));
        var cast = new JsonArray(Cast("c1", "female lead"), Cast("c3", "support"));
        var r = FacePairer.Pair(In(roster, claims, cast, samples, pov: "female-pov"));
        Assert.Equal(4, r.Picks["c1"].Face); Assert.Equal(6, r.Picks["c3"].Face);
        var p = Assert.Single(r.Problems); Assert.Contains("pov lead is not the most-seen face", (string)p["what"]!);
    }

    [Fact]
    public void A_face_long_on_screen_before_the_characters_first_story_time_is_excluded()
    {
        var samples = new Dictionary<int, List<double>> { [1] = Range((0, 1500), (3000, 3100)), [2] = Range((3000, 3600)) };
        var roster = new JsonArray(Ch("c1", "Aa Bb", "she"), Ch("c2", "Cc Dd", "she"));
        var claims = new JsonArray(Cl("Aa Bb", 0, 1500), Cl("Cc Dd", 3000, 3600));
        var r = FacePairer.Pair(In(roster, claims, new JsonArray(Cast("c1", "main"), Cast("c2", "main")), samples, new() { ["c2"] = [C(1), C(2)] }));
        Assert.Equal(2, r.Picks["c2"].Face);
        Assert.Contains(r.Picks["c2"].Excluded, e => e.Face == 1 && e.Reason.Contains("before the character's first story time"));
    }

    [Fact]
    public void A_face_after_the_characters_last_story_time_is_excluded()
    {
        var samples = new Dictionary<int, List<double>> { [1] = Range((0, 600), (2000, 3000)), [2] = Range((100, 500)) };
        var roster = new JsonArray(Ch("c1", "Aa Bb", "she"));
        var claims = new JsonArray(Cl("Aa Bb", 0, 600));
        var r = FacePairer.Pair(In(roster, claims, new JsonArray(Cast("c1", "main")), samples, new() { ["c1"] = [C(1), C(2)] }));
        Assert.Equal(2, r.Picks["c1"].Face);
        Assert.Contains(r.Picks["c1"].Excluded, e => e.Face == 1 && e.Reason.Contains("after the character's last"));
    }

    [Fact]
    public void A_mixed_cluster_is_excluded_even_when_listed_first()
    {
        var samples = new Dictionary<int, List<double>> { [1] = Range((0, 800)), [2] = Range((0, 700)) };
        var roster = new JsonArray(Ch("c1", "Aa Bb", "she"));
        var claims = new JsonArray(Cl("Aa Bb", 0, 700));
        var r = FacePairer.Pair(In(roster, claims, new JsonArray(Cast("c1", "main")), samples, new() { ["c1"] = [C(1), C(2)] }, mixed: [1]));
        Assert.Equal(2, r.Picks["c1"].Face);
        Assert.Contains(r.Picks["c1"].Excluded, e => e.Face == 1 && e.Reason.Contains("mixed"));
    }

    [Fact]
    public void Looks_that_contradict_the_roster_exclude_the_face()
    {
        var samples = new Dictionary<int, List<double>> { [1] = Range((0, 800)), [2] = Range((0, 700)), [9] = Range((1000, 4000)) };
        var roster = new JsonArray(Ch("c1", "Aa Bb", "she, a young woman"));
        var claims = new JsonArray(Cl("Aa Bb", 0, 700));
        var looks = new Dictionary<int, JsonObject> { [1] = Look("man", "40s"), [2] = Look("woman") };
        var r = FacePairer.Pair(In(roster, claims, new JsonArray(Cast("c1", "female lead")), samples, new() { ["c1"] = [C(1)] }, looks: looks));
        Assert.Equal(2, r.Picks["c1"].Face);
        Assert.Contains(r.Picks["c1"].Excluded, e => e.Face == 1 && e.Reason.Contains("looks man"));
    }

    // a female-POV drama: the male lead has few shots, a villain many. No swap, and no pov row while the heroine holds the most-seen face
}
