using System.Text.Json.Nodes;
using IndexNode;
using Xunit;

namespace IndexNode.Tests;

public class FaceLooksSpanTests
{
    static JsonArray Blocks(params int[] faces) => new(faces.Select(f => (JsonNode)new JsonObject { ["type"] = "image", ["path"] = $"faces/f{f}_0.jpg" }).ToArray());

    [Fact]
    public void Fold_keeps_each_faces_look_and_mixed()
    {
        var fv = (JsonObject)JsonNode.Parse("""{"faces":[{"face":3,"c":"c4","sure":"high","times":[],"looks":{"gender":"woman","age":"20s","phrase":"long hair, period dress"}},{"face":12,"c":"c13","sure":"high","times":[],"looks":{"gender":"woman","age":"50s","phrase":"bun"},"mixed":true}]}""")!;
        var fold = Windowed.FoldFaces(fv, Blocks(3, 12), new JsonArray());
        var f = ((JsonArray)fold["faces"]!).OfType<JsonObject>().ToDictionary(x => (int)x["face"]!);
        Assert.Equal("20s", (string?)f[3]["looks"]!["age"]);
        Assert.False((bool)f[3]["mixed"]!);
        Assert.True((bool)f[12]["mixed"]!);
    }

    static JsonArray Roster() => (JsonArray)JsonNode.Parse("""[{"id":"c1","en":"Lin Xia","times":[]},{"id":"c2","en":"Aunt Wang","times":[]}]""")!;
    static JsonArray Claims() => (JsonArray)JsonNode.Parse("""[{"claim":"Lin Xia arrives.","times":["0:10:00","0:40:00"]},{"claim":"Aunt Wang scolds her.","times":["1:20:00"]}]""")!;
    static Dictionary<int, List<double>> Samples() => new() { [3] = Enumerable.Range(0, 60).Select(i => 600.0 + i * 30).ToList(), [7] = Enumerable.Range(0, 40).Select(i => 650.0 + i * 40).ToList() };

    [Fact]
    public void Weak_pairing_raises_a_span_row_naming_the_best_fit()
    {
        var cast = (JsonArray)JsonNode.Parse("""[{"c":"c1","role":"female lead","faces":[7]},{"c":"c2","role":"support","faces":[3]}]""")!;
        var rows = DescribeSpan.Check(Samples(), cast, Roster(), Claims(), new DescribeSpan.Settings());
        var r = Assert.Single(rows, x => (string?)x["source"] == "check:span");
        Assert.Equal("c2", (string?)r["c"]); Assert.Equal(3, (int)r["face"]!);
        Assert.Contains("c1 Lin Xia", (string)r["what"]!);
    }

    [Fact]
    public void Good_pairing_raises_nothing_and_thresholds_are_settings()
    {
        var cast = (JsonArray)JsonNode.Parse("""[{"c":"c1","role":"female lead","faces":[3]}]""")!;
        Assert.Empty(DescribeSpan.Check(Samples(), cast, Roster(), Claims(), new DescribeSpan.Settings()));
        Assert.NotEmpty(DescribeSpan.Check(Samples(), cast, Roster(), Claims(), new DescribeSpan.Settings(MinNear: 1.01)));
    }

    [Fact]
    public void Lead_without_a_face_gets_a_row_naming_the_unpaired_face_that_fits()
    {
        var cast = (JsonArray)JsonNode.Parse("""[{"c":"c1","role":"female lead","faces":[]},{"c":"c2","role":"support","faces":[]}]""")!;
        var rows = DescribeSpan.Check(Samples(), cast, Roster(), Claims(), new DescribeSpan.Settings());
        var r = Assert.Single(rows);
        Assert.Equal("check:span-unpaired", (string?)r["source"]); Assert.Equal("c1", (string?)r["c"]);
    }
}
