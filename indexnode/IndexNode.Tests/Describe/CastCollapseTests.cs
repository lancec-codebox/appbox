using System.Text.Json.Nodes;
using IndexNode;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.172: after a same-person merge (window, fix-up or repair) the cast has exactly one row per character.</summary>
public class CastCollapseTests
{
    static JsonArray Roster() => (JsonArray)JsonNode.Parse("""[{"id":"c1","en":"Fu Lingsheng","times":["0:01:00"]},{"id":"c5","en":"Fu Lingsheng's friend","times":["0:10:00"]},{"id":"c9","en":"Master Ling","times":["0:20:00"]}]""")!;
    static JsonArray CastRows() => (JsonArray)JsonNode.Parse("""[{"c":"c1","role":"supporting","faces":[1]},{"c":"c5","role":"minor","faces":[7]},{"c":"c9","role":"male lead","villain":true,"faces":[9]},{"c":"c5","role":"minor","faces":[7]}]""")!;

    /// <summary>The run's own test: no two cast rows share an id.</summary>
    public static void AssertOneRowPerId(JsonArray cast)
    {
        var ids = cast.OfType<JsonObject>().Select(m => (string?)m["c"]).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    static void AssertMerged(JsonArray cast, JsonArray faces)
    {
        AssertOneRowPerId(cast);
        var c1 = cast.OfType<JsonObject>().Single(m => (string?)m["c"] == "c1");
        Assert.Equal("male lead", (string?)c1["role"]);           // the higher role
        Assert.True((bool?)c1["villain"]);                         // villain if either was
        Assert.Equal(new[] { 1, 9 }, ((JsonArray)c1["faces"]!).Select(x => (int)x!).OrderBy(x => x));
        Assert.DoesNotContain(faces.OfType<JsonObject>(), f => (string?)f["c"] == "c9");
    }

    static JsonArray Faces() => (JsonArray)JsonNode.Parse("""[{"face":1,"c":"c1"},{"face":7,"c":"c5"},{"face":9,"c":"c9"}]""")!;

    [Fact]
    public void Duplicate_rows_of_one_id_become_one()
    {
        var cast = CastRows(); Cast.Collapse(cast, null);
        AssertOneRowPerId(cast);
        Assert.Single(cast.OfType<JsonObject>(), m => (string?)m["c"] == "c5");
    }

    [Fact]
    public void Window_same_merge_leaves_one_row()
    {
        var roster = Roster(); var gone = new Dictionary<string, string>();
        var same = (JsonArray)JsonNode.Parse("""[{"keep":"c1","drop":"c9","why":"Master Ling is Fu Lingsheng","times":["0:20:00"]}]""")!;
        Windowed.ApplySame(roster, gone, same, "window 2");
        Assert.Equal("c1", gone["c9"]);
        var cast = CastRows(); var faces = Faces();
        Cast.Collapse(cast, gone, faces);
        AssertMerged(cast, faces);
    }

    [Fact]
    public void Fixup_same_merge_leaves_one_row()
    {
        var gone = new Dictionary<string, string>();
        var fixes = (JsonArray)JsonNode.Parse("""[{"c":"c9","field":"same","to":"c1","why":"same actor at 0:20:00","times":["0:20:00"]}]""")!;
        Windowed.ApplyRosterFixes(Roster(), [], fixes, gone);
        Assert.Equal("c1", gone["c9"]);
        var cast = CastRows(); var faces = Faces();
        Cast.Collapse(cast, gone, faces);
        AssertMerged(cast, faces);
    }

    [Fact]
    public void Repair_same_merge_leaves_one_row()
    {
        var cast = new JsonObject { ["cast"] = CastRows() }; var faces = new JsonObject { ["faces"] = Faces() };
        var repairs = (JsonArray)JsonNode.Parse("""[{"field":"cast.same","c":"c9","to":"c1","why":"same person","applied":true}]""")!;
        DescribeProblems.Overlay(new JsonObject(), new JsonObject(), cast, faces, repairs, new JsonObject { ["characters"] = Roster() });
        Cast.Collapse((JsonArray)cast["cast"]!, null, (JsonArray)faces["faces"]!);   // as WindowedEntry.Build does after the overlay
        AssertMerged((JsonArray)cast["cast"]!, (JsonArray)faces["faces"]!);
    }
}
