using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.173: same rows first, then renames against the merged roster; a refused fix-up correction is a problem row; the narrow relation-word check.</summary>
public class FixupGuardTests
{
    // window 1 named c8 "Chu Ruoxue's uncle"; c17 is a duplicate already called "Chu Ruoxue's father" (face 5 is c8's)
    static JsonArray Roster() => JsonNode.Parse("""
        [{"id":"c1","en":"Chu Ruoxue","zh":"楚若雪","alt":[],"aliases":[],"who":"the female lead","times":["0:02:00"],"faces":[0]},
         {"id":"c8","en":"Chu Ruoxue's uncle","zh":"","alt":[],"aliases":[],"who":"Chu Ruoxue's father and head of the Chu family","times":["0:41:57"],"faces":[5]},
         {"id":"c17","en":"Chu Ruoxue's father","zh":"","alt":[],"aliases":[],"who":"head of the Chu family","times":["1:45:33"],"faces":[]},
         {"id":"c20","en":"Han Yichen","zh":"","alt":[],"aliases":[],"who":"a researcher","times":["0:10:00"],"faces":[2]}]
        """)!.AsArray();

    const string Rename = """{"c":"c8","field":"name","to":"Chu Ruoxue's father","why":"she calls him Dad at 0:41:57 and 1:45:33","times":["0:41:57","1:45:33"]}""";
    const string Same = """{"c":"c17","field":"same","to":"c8","why":"the same man, 0:41:57 and 1:45:33","times":["0:41:57","1:45:33"]}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rename_and_same_in_one_answer_end_with_one_father_with_face_5(bool renameFirst)
    {
        var fixes = JsonNode.Parse(renameFirst ? $"[{Rename},{Same}]" : $"[{Same},{Rename}]")!.AsArray();
        var (r, listed, _) = Windowed.ApplyRosterFixes(Roster(), [], fixes, new());
        Assert.All(listed.OfType<JsonObject>(), x => Assert.True((bool)x["applied"]!, (string?)x["dropped"]));
        var fathers = r.OfType<JsonObject>().Where(c => (string?)c["en"] == "Chu Ruoxue's father").ToList();
        var f = Assert.Single(fathers);
        Assert.Equal("c8", (string?)f["id"]);
        Assert.Contains("5", f["faces"]!.AsArray().Select(x => x!.ToJsonString().Trim('"')));
        Assert.DoesNotContain(r, c => (string?)c!["id"] == "c17");
        Assert.DoesNotContain("Chu Ruoxue's father", f["alt"]!.AsArray().Select(x => (string?)x));   // the alt became the main name
    }

    [Fact]
    public void Rename_to_a_different_unmerged_characters_name_is_still_refused()
    {
        var fixes = JsonNode.Parse("""[{"c":"c8","field":"name","to":"Han Yichen","why":"x at 0:41:57","times":["0:41:57"]}]""")!.AsArray();
        var (r, listed, _) = Windowed.ApplyRosterFixes(Roster(), [], fixes, new());
        Assert.False((bool)listed[0]!["applied"]!);
        Assert.Contains("another character's name", (string)listed[0]!["dropped"]!);
        Assert.Equal("Chu Ruoxue's uncle", (string?)r.OfType<JsonObject>().First(c => (string?)c["id"] == "c8")["en"]);
    }

    [Fact]
    public void A_refused_fixup_correction_becomes_a_problem_row()
    {
        var fixes = JsonNode.Parse("""[{"c":"c8","field":"name","to":"Han Yichen","why":"x at 0:41:57","times":["0:41:57"]}]""")!.AsArray();
        var (_, listed, _) = Windowed.ApplyRosterFixes(Roster(), [], fixes, new());
        var claims = JsonNode.Parse("""[{"n":3,"applied":false,"dropped":"claim 99 does not exist","times":["0:01:00"]}]""")!.AsArray();
        var rows = DescribeProblems.RefusedFixRows(listed, claims);
        Assert.Equal(2, rows.Count);
        var r = rows[0];
        Assert.Equal("check:fixup-refused", (string?)r["source"]);
        Assert.Equal("c8", (string?)r["c"]);
        Assert.Equal(["cast.name"], r["allow"]!.AsArray().Select(x => (string)x!));
        Assert.Contains("Han Yichen", (string)r["what"]!);
        Assert.Contains("another character's name", (string)r["what"]!);
        Assert.Equal("0:41:57", (string?)r["times"]![0]);
        Assert.Equal("story", (string?)rows[1]["step"]);
        // applied corrections raise nothing
        var ok = Windowed.ApplyRosterFixes(Roster(), [], JsonNode.Parse($"[{Rename},{Same}]")!.AsArray(), new()).Listed;
        Assert.Empty(DescribeProblems.RefusedFixRows(ok, null));
    }

    [Fact]
    public void Relation_check_names_a_name_whose_who_states_another_relation()
    {
        var rows = DescribeProblems.RelationRows(Roster());
        var r = Assert.Single(rows);
        Assert.Equal("check:relation", (string?)r["source"]);
        Assert.Equal("c8", (string?)r["c"]);
        Assert.Equal(["cast.name"], r["allow"]!.AsArray().Select(x => (string)x!));
        Assert.Contains("uncle or father", (string)r["what"]!);
        // same relation, other person, or no relation word: nothing
        Assert.Empty(DescribeProblems.RelationRows(JsonNode.Parse("""[{"id":"c1","en":"Chu Ruoxue's father","who":"Chu Ruoxue's father, stern"},{"id":"c2","en":"Fu's aunt","who":"Chu's mother"},{"id":"c3","en":"Mr. Chu","who":"Chu Ruoxue's father"}]""")!.AsArray()));
    }
}
