using System.Text.Json.Nodes;
using IndexNode;
using Xunit;

namespace IndexNode.Tests;

/// <summary>P2: the portrait candidates ranked by closeness to the face's centroid, the floor, the cap of 8, the code pick kept and marked C, the reduced sheet's numbering.</summary>
public class PortraitRankTests
{
    static List<(int, double)> C(params double[] cos) => cos.Select((c, k) => (k, c)).ToList();

    [Fact]
    public void Ranks_closest_first_and_drops_under_the_floor()
    {
        var kept = PortraitRank.Rank(C(0.70, 0.50, 0.90, 0.64, 0.80), null, 0.65);
        Assert.Equal([2, 4, 0], kept.Select(c => c.K));
        Assert.All(kept, c => Assert.False(c.Code));
    }

    [Fact]
    public void Never_more_than_eight()
    {
        var kept = PortraitRank.Rank(C(0.9, 0.89, 0.88, 0.87, 0.86, 0.85, 0.84, 0.83, 0.82, 0.81, 0.80, 0.79), null, 0.65);
        Assert.Equal(8, kept.Count); Assert.Equal(Enumerable.Range(0, 8), kept.Select(c => c.K));
    }

    [Fact]
    public void The_code_pick_is_kept_when_it_passes_even_past_the_cap()
    {
        var kept = PortraitRank.Rank(C(0.9, 0.89, 0.88, 0.87, 0.86, 0.85, 0.84, 0.83, 0.82, 0.81, 0.80, 0.70), (11, 0.70), 0.65);
        Assert.Equal(8, kept.Count); Assert.Contains(kept, c => c.K == 11 && c.Code); Assert.DoesNotContain(kept, c => c.K == 7);
        Assert.Equal("7", PortraitRank.Labels(kept)[7]);
    }

    [Fact]
    public void A_code_pick_that_is_not_a_candidate_gets_its_own_tile()
    {
        var kept = PortraitRank.Rank(C(0.7, 0.8), (PortraitRank.CodeOnly, 0.75), 0.65);
        Assert.Equal([1, PortraitRank.CodeOnly, 0], kept.Select(c => c.K));
        Assert.Equal(["0", "1", "2"], PortraitRank.Labels(kept));
    }

    [Fact]
    public void A_code_pick_under_the_floor_is_left_out_and_none_passing_gives_nothing()
    {
        Assert.DoesNotContain(PortraitRank.Rank(C(0.8, 0.6), (1, 0.6), 0.65), c => c.Code);
        Assert.Empty(PortraitRank.Rank(C(0.5, 0.6), (0, 0.5), 0.65));
    }

    [Fact]
    public void Sheet_numbers_map_back_to_candidates()
    {
        var kept = PortraitRank.Rank(C(0.70, 0.50, 0.90, 0.80), (PortraitRank.CodeOnly, 0.85), 0.65);   // sheet: 2, C, 3, 0
        var f = new JsonObject { ["face"] = 4, ["portrait"] = 2, ["unfit"] = new JsonArray(1, 3, 9) };
        PortraitRank.Remap(f, kept);
        Assert.Equal(3, (int)f["portrait"]!); Assert.Equal(2, (int)f["pickSheet"]!);
        Assert.Equal([0], (f["unfit"] as JsonArray)!.Select(x => (int)x!));   // the C tile has no k; 9 is outside
        var g = new JsonObject { ["face"] = 4, ["portrait"] = 1, ["unfit"] = new JsonArray() };
        PortraitRank.Remap(g, kept);
        Assert.Null(g["portrait"]); Assert.True((bool)g["pickCode"]!);   // the model kept the code pick: it stands
        Assert.Equal(4, (g["pickCands"] as JsonArray)!.Count);
    }

    [Fact]
    public void The_reduced_sheet_has_one_tile_per_kept_candidate_in_rank_order()
    {
        byte[] Tile(byte v) { var im = Rgb.Blank(320, 400, v); return Imaging.EncodeJpeg(im, 90); }
        var jpg = PortraitRank.Sheet([Tile(10), Tile(120), Tile(240), Tile(60), Tile(200)], ["0", "1 C", "2", "3", "4"], 10000);
        var im = Imaging.DecodeJpeg(jpg);
        Assert.Equal(3 * 160 + 4 * 4, im.W); Assert.Equal(2 * 200 + 3 * 4, im.H);   // 0.13.171 P2: 5 tiles: 3 columns, 2 rows
        int Px(int x, int y) => im.Data[(y * im.W + x) * 3];
        Assert.InRange(Px(168 + 80, 4 + 150), 100, 140);      // tile 1 (second) where the sheet says 1
        Assert.InRange(Px(168 + 80, 208 + 150), 180, 220);    // tile 4 is row 2, column 2
        Assert.True(Imaging.DecodeJpeg(PortraitRank.Sheet([Tile(1), Tile(2)], ["0", "1"], 300)).W <= 300);
    }

    [Fact]
    public void Sheet_columns_keep_tiles_at_least_130_px_wide_at_400()
    {
        Assert.Equal(1, PortraitRank.Cols(1)); Assert.Equal(2, PortraitRank.Cols(2)); Assert.Equal(2, PortraitRank.Cols(4));
        Assert.Equal(3, PortraitRank.Cols(5)); Assert.Equal(3, PortraitRank.Cols(6)); Assert.Equal(3, PortraitRank.Cols(8));
        byte[] Tile(byte v) => Imaging.EncodeJpeg(Rgb.Blank(160, 200, v), 90);
        for (int n = 2; n <= 8; n++)
        {
            var c = PortraitRank.Cols(n); var gridW = c * 160 + (c + 1) * 4;
            Assert.True(400.0 / gridW * 160 >= 128, $"{n} tiles: {400.0 / gridW * 160:0} px a tile");
            var w = Imaging.DecodeJpeg(PortraitRank.Sheet(Enumerable.Range(0, n).Select(i => Tile((byte)(i * 20))).ToList(), Enumerable.Range(0, n).Select(i => i.ToString()).ToList(), 400)).W;
            Assert.Equal(Math.Min(400, gridW), w);
        }
        // four tiles (the owner's lIh1mz4qH-M face 8): two by two, about 195 px a tile against 97 in one row
        Assert.Equal(2 * 160 + 3 * 4, Imaging.DecodeJpeg(PortraitRank.Sheet([Tile(1), Tile(2), Tile(3), Tile(4)], ["0", "1", "2", "3"], 10000)).W);
    }

    [Fact]
    public void Faces_instruction_states_the_portrait_criteria()
    {   // owner 2026-12-09: blind pick by the stated criteria, number plus a one-line why
        var h = Windowed.IFacesHead;
        Assert.Contains("eyes open, face toward the camera, in focus", h);
        Assert.Contains("not ill, hurt, crying, asleep, drunk or in a heavy-makeup or disguise scene", h);
        Assert.Contains("no hands, objects or subtitles over it", h);
        Assert.Contains("the character's usual appearance", h);
        Assert.Contains("look like a different person", h);
        Assert.Contains("portraitWhy = one line", h);
    }

    [Fact]
    public void The_sheet_and_prompt_carry_no_hint_of_rank_score_or_code_pick()
    {
        var kept = PortraitRank.Rank(C(0.70, 0.90, 0.80), (PortraitRank.CodeOnly, 0.85), 0.65);
        double?[] t = [300, 100, 200]; var sheet = PortraitRank.ByTime(kept, k => k == PortraitRank.CodeOnly ? 50 : t[k]);
        Assert.Equal([PortraitRank.CodeOnly, 1, 2, 0], sheet.Select(c => c.K));   // time order, not cosine order
        var labels = PortraitRank.Labels(sheet);
        Assert.Equal(["0", "1", "2", "3"], labels);
        Assert.All(labels, l => Assert.Matches("^[0-9]+$", l));
        var h = Windowed.IFacesHead;
        Assert.DoesNotMatch(@"\bC\b", h); Assert.DoesNotContain("cast step's own pick", h);
        foreach (var w in new[] { "cosine", "score", "quality", "rank", "face match", "preferred", "our pick" }) Assert.DoesNotContain(w, h, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1, 0, 2, 3], PortraitRank.Preference(sheet));   // the hidden fallback order stays with us
    }

    [Fact]
    public void Late_candidates_are_dropped_before_ranking()
    {
        var input = JsonNode.Parse("""{"cands":[{"k":0,"t":100,"cos":0.8},{"k":1,"t":2250,"cos":0.9},{"k":2,"t":2251,"cos":0.95}],"code":{"k":2,"t":2251,"cos":0.95}}""")!.AsObject();
        var late = PortraitRank.Late(input, 3000);   // limit 2250: at the limit stays, after it goes
        Assert.Equal([2], late);
        var (cs, code) = PortraitRank.Parse(input);
        var kept = PortraitRank.Rank(cs.Where(c => !late.Contains(c.Item1)).ToList(), code is { } c0 && !late.Contains(c0.K) ? code : null);
        Assert.Equal([1, 0], kept.Select(c => c.K)); Assert.DoesNotContain(kept, c => c.Code);   // the late code pick is not offered
        Assert.Empty(PortraitRank.Late(input, 0));   // duration unknown: nothing late
        Assert.Equal(2251, PortraitRank.TimeOf(input, 2));
    }

    [Fact]
    public void All_late_leaves_no_candidate()
    {
        var input = JsonNode.Parse("""{"cands":[{"k":0,"t":2900,"cos":0.8}],"code":{"k":-1,"t":2950,"cos":0.9}}""")!.AsObject();
        var late = PortraitRank.Late(input, 3000);
        Assert.Equal([0, -1], late.OrderByDescending(x => x));
        Assert.Empty(PortraitRank.Rank([], null));
    }

    [Fact]
    public void Inputs_score_each_candidate_against_its_centroid()
    {
        const int dim = 4;
        float[][] v = [[1, 0, 0, 0], [0.6f, 0.8f, 0, 0], [0, 1, 0, 0]];
        var f16 = new byte[v.Length * dim * 2]; for (int i = 0; i < v.Length; i++) for (int d = 0; d < dim; d++) BitConverter.TryWriteBytes(f16.AsSpan((i * dim + d) * 2, 2), (Half)v[i][d]);
        var faces = JsonNode.Parse("""{"dim":4,"faces":[{"t":1,"box":[0,0,10,10],"cluster":0,"quality":0.9,"masked":false},{"t":2,"box":[0,0,10,10],"cluster":0,"quality":0.5,"masked":false},{"t":3,"box":[0,0,10,10],"cluster":0,"quality":0.4,"masked":false}]}""")!.AsObject();
        var cl = JsonNode.Parse("""{"clusters":[{"id":0,"main":true,"centroid":[1,0,0,0]}]}""")!.AsObject();
        var cand = JsonNode.Parse("""[{"k":0,"t":3,"box":[0,0,10,10]},{"k":1,"t":2,"box":[0,0,10,10]}]""")!.AsArray();
        var r = PortraitRank.Inputs(cl, faces, f16, _ => cand)[0];
        var (cs, code) = PortraitRank.Parse(r);
        Assert.Equal(0.0, cs[0].Item2, 3); Assert.Equal(0.6, cs[1].Item2, 3);
        Assert.Equal((PortraitRank.CodeOnly, 1.0), (code!.Value.K, Math.Round(code.Value.Cos, 3)));   // the best-quality face (t=1) is not a candidate
    }
}
