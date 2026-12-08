using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.172 D (briefs/describe-stage-problems-repair.md, Roster): the roster so far, same rows and their guards, the fix-up's same, the D5 checks, the repair's cast.same.</summary>
public class RosterMergeTests
{
    static JsonArray Roster() => JsonNode.Parse("""
        [{"id":"c1","en":"Fu Lingsheng","zh":"傅凌生","alt":[],"aliases":[],"who":"the male lead","times":["0:01:00","0:20:00"],"faces":["f1"]},
         {"id":"c2","en":"Master Ling","zh":"凌爷","alt":[],"aliases":[],"who":"a rich man","times":["0:40:00"],"faces":["f7"]},
         {"id":"c3","en":"Chen Wanting","zh":"陈婉婷","alt":[],"aliases":[],"who":"the female lead","times":["0:02:00"],"faces":[]}]
        """)!.AsArray();

    [Fact]
    public void Roster_so_far_is_one_line_per_character()
    {
        var b = Windowed.RosterBlock(Roster(), "ROSTER");
        Assert.Contains("c2 Master Ling (凌爷)", b);
        Assert.Contains("faces: f1", b);
        Assert.Contains("seen 0:01:00 to 0:20:00", b);
        Assert.Equal(4, b.Trim().Split('\n').Length);
    }

    [Fact]
    public void Window_instructions_say_check_before_adding_and_same()
    {
        Assert.Contains("Check before adding", Windowed.CheckBeforeAdding);
        Assert.Contains("**same**", Windowed.CheckBeforeAdding);
    }

    [Fact]
    public void Same_row_merges_drop_into_keep_and_the_dropped_id_is_redirected()
    {
        var r = Roster(); var gone = new Dictionary<string, string>();
        var rec = new JsonObject { ["characters"] = new JsonArray(new JsonObject { ["id"] = "c2" }) };
        var same = JsonNode.Parse("""[{"keep":"c1","drop":"c2","why":"Master Ling is revealed as Fu Lingsheng","times":["0:40:00"]}]""")!.AsArray();
        var listed = Windowed.ApplySame(r, gone, same, "window 2", [rec], 1800, 3600);
        Assert.True((bool)listed[0]!["applied"]!);
        Assert.Equal(2, r.Count);
        var c1 = r.OfType<JsonObject>().First(c => (string?)c["id"] == "c1");
        Assert.Contains("Master Ling", c1["alt"]!.AsArray().Select(x => (string?)x));
        Assert.Contains("凌爷", c1["alt"]!.AsArray().Select(x => (string?)x));
        Assert.Equal(["f1", "f7"], c1["faces"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("c1", (string?)rec["characters"]![0]!["id"]);
        // a later window that re-sends c2 updates c1; c2 is never reused
        Windowed.Merge(r, JsonNode.Parse("""[{"id":"c2","en":"Master Ling","zh":"凌爷","alt":["Lord Ling"],"who":"x","times":["0:50:00"]}]""")!.AsArray(), gone);
        Assert.Equal(2, r.Count);
        Assert.DoesNotContain(r, c => (string?)c!["id"] == "c2");
        Assert.Equal("c3", WindowedRun.LastId(r, gone));   // c2 stays retired
    }

    [Theory]
    [InlineData("c1", "c9", "why", "0:40:00", "no character c9")]
    [InlineData("c1", "c1", "why", "0:40:00", "same id")]
    [InlineData("c1", "c2", "", "0:40:00", "no why")]
    [InlineData("c1", "c2", "why", "later", "not a clock")]
    [InlineData("c1", "c2", "why", "1:30:00", "outside this section")]
    public void Same_row_guards_refuse_and_change_nothing(string keep, string drop, string why, string t, string err)
    {
        var r = Roster(); var gone = new Dictionary<string, string>();
        var same = new JsonArray(new JsonObject { ["keep"] = keep, ["drop"] = drop, ["why"] = why, ["times"] = new JsonArray(t) });
        var listed = Windowed.ApplySame(r, gone, same, "window 2", null, 1800, 3600);
        Assert.False((bool)listed[0]!["applied"]!);
        Assert.Contains(err, (string)listed[0]!["dropped"]!);
        Assert.Equal(3, r.Count); Assert.Empty(gone);
    }

    [Fact]
    public void Fixup_same_uses_the_same_merge()
    {
        var fixes = JsonNode.Parse("""[{"c":"c2","field":"same","to":"c1","why":"same actor, 0:40:00","times":["0:40:00"]},{"c":"c2","field":"who","to":"x","why":"y","times":[]}]""")!.AsArray();
        var gone = new Dictionary<string, string>();
        var (res, listed, _) = Windowed.ApplyRosterFixes(Roster(), [], fixes, gone);
        Assert.Equal(2, res.Count);
        Assert.True((bool)listed[0]!["applied"]!);
        Assert.Equal("c1", gone["c2"]);
        // the second correction names c2, which now means c1
        Assert.Equal("x", (string?)res.OfType<JsonObject>().First(c => (string?)c["id"] == "c1")["who"]);
    }

    static JsonObject Member(string role, string en, string zh, params int[] faces) => new()
    {
        ["role"] = role, ["character"] = new JsonObject { ["en"] = en, ["zh"] = zh, ["alt"] = new JsonArray() },
        ["faces"] = new JsonArray(faces.Select(f => (JsonNode?)f).ToArray()),
    };

    [Fact]
    public void D5_checks_raise_rows_with_both_ids()
    {
        var cast = new JsonArray(Member("female lead", "Chen Wanting", "陈婉婷", 4), Member("main", "Mu Yunze", "慕云泽", 5), Member("main", "Wei Qixuan", "魏启轩", 5),
            Member("female lead", "Mrs. Fu", "陈婉婷"), Member("minor", "the shop's craftsmen", "工匠们"));
        var claims = JsonNode.Parse("""[{"claim":"Chen Wanting meets Mu Yunze and Wei Qixuan."}]""")!.AsArray();
        var rows = Entry.RosterChecks(cast, ["c1", "c2", "c3", "c4", "c5"], claims);
        string[] src = rows.Select(r => (string)r["source"]!).ToArray();
        Assert.Contains("check:no-male-lead", src);
        Assert.Contains("check:two-female-lead", src);
        Assert.Contains("check:shared-face", src);
        Assert.Contains("check:same-name", src);
        Assert.Contains(rows, r => (string?)r["source"] == "check:unnamed-in-claims" && (string?)r["c"] == "c5");
        var two = rows.First(r => (string?)r["source"] == "check:two-female-lead");
        Assert.Equal("c4", (string?)two["c"]); Assert.Equal("c1", (string?)two["other"]);
    }

    [Fact]
    public void Leads_present_and_distinct_raise_no_rows()
    {
        var cast = new JsonArray(Member("female lead", "Chen Wanting", "陈婉婷", 4), Member("male lead", "Fu Lingsheng", "傅凌生", 1));
        var claims = JsonNode.Parse("""[{"claim":"Chen Wanting marries Fu Lingsheng."}]""")!.AsArray();
        Assert.Empty(Entry.RosterChecks(cast, ["c1", "c2"], claims));
    }

    [Fact]
    public void Repair_cast_same_merges_cast_and_faces_and_is_guarded()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rm-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "cast.json"), """{"cast":[{"c":"c1","role":"male lead"},{"c":"c2","role":"male lead"},{"c":"c3","role":"female lead"}]}""");
            File.WriteAllText(Path.Combine(dir, "faces.json"), """{"faces":[{"face":1,"c":"c1"},{"face":7,"c":"c2"}]}""");
            var rows = DescribeProblems.Number([DescribeProblems.Row("check:two-male-lead", "cast", "cast.role", "two male leads", "c2", ["cast.role", "cast.same"])]);
            var bad = DescribeProblems.Apply(dir, rows, JsonNode.Parse("""[{"n":1,"action":"repair","field":"cast.same","c":"c2","to":"c9","why":"x"}]""")!.AsArray());
            Assert.False((bool)bad[0]!["applied"]!);
            var ok = DescribeProblems.Apply(dir, rows, JsonNode.Parse("""[{"n":1,"action":"repair","field":"cast.same","c":"c2","to":"c1","why":"same actor at 0:40:00"}]""")!.AsArray());
            Assert.True((bool)ok[0]!["applied"]!);
            var cast = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "cast.json")))!.AsObject(); var faces = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "faces.json")))!.AsObject();
            var roster = new JsonObject { ["characters"] = Roster() };
            DescribeProblems.Overlay(new JsonObject(), new JsonObject(), cast, faces, ok, roster);
            Assert.Equal(["c1", "c3"], cast["cast"]!.AsArray().Select(m => (string)m!["c"]!));
            Assert.All(faces["faces"]!.AsArray(), f => Assert.Equal("c1", (string?)f!["c"]));
            Assert.Equal(2, roster["characters"]!.AsArray().Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Roster_setting_defaults_to_windowed()
    {
        var c = DescribeRunConfig.Resolve(null, new AiConfig(), _ => null, _ => null);
        Assert.Equal("windowed", c.Roster);
        var w = DescribeRunConfig.Resolve(null, new AiConfig(), f => f == "roster" ? "whole" : null, _ => null);
        Assert.Equal("whole", w.Roster);
    }
}
