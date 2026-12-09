using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.174: the portrait pick in the faces call: guards by code, the entry's reference, the problem rows.</summary>
public class PortraitPickTests
{
    static JsonObject Fold(string rows) => new() { ["faces"] = JsonNode.Parse(rows)!.AsArray() };
    static readonly Dictionary<int, int> Twelve = new() { [5] = 12 };

    [Fact]
    public void Pick_is_applied_and_unfit_kept()
    {
        var f = Fold("""[{"face":5,"c":"c2","portrait":7,"unfit":[0,3]}]""");
        Assert.Empty(Windowed.GuardPicks(f, Twelve));
        var r = (JsonObject)f["faces"]![0]!;
        Assert.Equal(7, (int)r["portrait"]!);
        Assert.Equal([0, 3], r["unfit"]!.AsArray().Select(x => (int)x!));
        var p = Entry.PortraitOf(r)!;
        Assert.Equal("cast/cand_hs_5_7.jpg", (string?)p["headShot"]);
        Assert.Equal("cast/cand_5_7.jpg", (string?)p["still"]);
    }

    [Fact]
    public void Out_of_range_numbers_are_dropped()
    {
        var f = Fold("""[{"face":5,"c":"c2","portrait":12,"unfit":[1,14,-1]}]""");
        var notes = Windowed.GuardPicks(f, Twelve);
        var r = (JsonObject)f["faces"]![0]!;
        Assert.Null(r["portrait"]);
        Assert.Equal([1], r["unfit"]!.AsArray().Select(x => (int)x!));
        Assert.Contains("outside 0..11", (string)r["pickDropped"]!);
        Assert.Single(notes);
        Assert.Null(Entry.PortraitOf(r));
    }

    [Fact]
    public void A_pick_that_is_also_unfit_moves_to_the_best_tile_not_unfit()
    {   // 0.13.171 (owner, lIh1mz4qH-M face 8): portrait 2, unfit [0,1,3] of 4 -> 2 is fine; portrait 2 with unfit [1,2,3] -> 0
        var f = Fold("""[{"face":5,"c":"c2","portrait":2,"unfit":[1,2,3]}]""");
        var notes = Windowed.GuardPicks(f, new Dictionary<int, int> { [5] = 4 });
        var r = (JsonObject)f["faces"]![0]!;
        Assert.Equal(0, (int)r["portrait"]!);
        Assert.Contains("took 0", (string)r["pickDropped"]!);
        Assert.Single(notes);
    }

    [Fact]
    public void Blind_sheet_fallback_uses_the_hidden_match_order_not_the_sheet_order()
    {   // blind pick: tiles are in time order; the guard falls back to the best-matching tile, which the model never sees
        var f = Fold("""[{"face":5,"c":"c2","portrait":2,"unfit":[2]}]""");
        var notes = Windowed.GuardPicks(f, new Dictionary<int, int> { [5] = 4 }, new Dictionary<int, IReadOnlyList<int>> { [5] = [2, 3, 0, 1] });
        Assert.Equal(3, (int)f["faces"]![0]!["portrait"]!);
        Assert.Single(notes);
    }

    [Fact]
    public void The_why_is_kept_in_the_fold_and_remap_keeps_pickCode_and_pickCands()
    {
        var blocks = JsonNode.Parse("""[{"type":"image","path":"f5_0.jpg"}]""")!.AsArray();
        var fv = JsonNode.Parse("""{"faces":[{"face":5,"c":"c2","sure":"high","portrait":1,"portraitWhy":"eyes open, frontal, calm","unfit":[]}]}""")!.AsObject();
        var fold = Windowed.FoldFaces(fv, blocks, new JsonArray());
        var r = (JsonObject)fold["faces"]![0]!;
        Assert.Equal("eyes open, frontal, calm", (string?)r["portraitWhy"]);
        Windowed.GuardPicks(fold, new Dictionary<int, int> { [5] = 2 });
        PortraitRank.Remap(r, [new PortraitRank.Cand(4, 0.9, true), new PortraitRank.Cand(1, 0.8, false)]);
        Assert.Equal(1, (int)r["portrait"]!); Assert.Null(r["pickCode"]); Assert.Equal(2, r["pickCands"]!.AsArray().Count);
        Assert.Equal("eyes open, frontal, calm", (string?)r["portraitWhy"]);
    }

    [Fact]
    public void A_pick_that_is_also_unfit_is_dropped_when_every_tile_is_unfit()
    {
        var f = Fold("""[{"face":5,"c":"c2","portrait":4,"unfit":[0,1,2,3,4]}]""");
        Windowed.GuardPicks(f, new Dictionary<int, int> { [5] = 5 });
        var r = (JsonObject)f["faces"]![0]!;
        Assert.Null(r["portrait"]);
        Assert.Contains("also unfit", (string)r["pickDropped"]!);
        var rows = DescribeProblems.PickRows(f["faces"] as JsonArray, JsonNode.Parse("""[{"id":"c2","en":"Shen Ruchu"}]""")!.AsArray());
        Assert.Contains(rows, x => (string?)x["source"] == "check:no-clear-picture" && ((string)x["what"]!).Contains("Shen Ruchu (face 5)"));
    }

    [Fact]
    public void No_sheet_sent_drops_the_pick()
    {
        var f = Fold("""[{"face":8,"c":"c3","portrait":2,"unfit":[]}]""");
        Windowed.GuardPicks(f, Twelve);
        Assert.Null(f["faces"]![0]!["portrait"]);
        Assert.False((bool)f["faces"]![0]!["pickAsked"]!);
        Assert.Empty(DescribeProblems.PickRows(f["faces"] as JsonArray, []));   // not asked: no row
    }

    [Fact]
    public void Null_pick_falls_back_with_a_problem_row_and_mixed_keeps_the_pick_with_a_row()
    {
        var f = Fold("""[{"face":5,"c":"c2","portrait":null,"unfit":[]},{"face":6,"c":"c4","portrait":3,"unfit":[],"mixed":true}]""");
        Windowed.GuardPicks(f, new Dictionary<int, int> { [5] = 12, [6] = 12 });
        var faces = (JsonArray)f["faces"]!;
        Assert.Null(Entry.PortraitOf((JsonObject)faces[0]!));   // the entry then lists cast/portrait_5.jpg
        Assert.Equal(3, (int)faces[1]!["portrait"]!);
        var rows = DescribeProblems.PickRows(faces, JsonNode.Parse("""[{"id":"c2","en":"Shen Ruchu"},{"id":"c4","en":"Lin Yi"}]""")!.AsArray());
        Assert.Equal(2, rows.Count);
        Assert.Equal("no clear picture of Shen Ruchu (face 5): none of its candidate head shots qualifies; the cast step's own portrait stands", (string?)rows[0]["what"]);
        Assert.Equal("check:mixed-face", (string?)rows[1]["source"]);
    }

    [Fact]
    public void Numbered_sheet_is_shrunk_to_the_width()
    {
        var tile = Rgb.Blank(160, 200, 128);
        var sheet = Imaging.EncodeJpeg(Imaging.Grid(Enumerable.Repeat(tile, 12).ToList(), 4));
        var small = Imaging.DecodeJpeg(Windowed.NumberedSheet(sheet, 12, 264));
        Assert.Equal(264, small.W);
        Assert.InRange(small.H, 245, 248);   // 660 x 616 -> 264 x 246
    }
}
