using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>Ingest v3 (2026-12-08, describe-fixes item 6): the review's corrections applied first, then the v2 checks, then tags, period, faces, verdict and critic; refused unless every step finished.</summary>
public class EntryV3Tests
{
    static string Folder(bool gatePass = true, string critic = "pass", bool review = true, string wakes = "null")
    {
        var d = Directory.CreateTempSubdirectory("entryv3").FullName;
        void W(string rel, string json) { var f = Path.Combine(d, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, json); }
        W("gate.json", gatePass ? """{"v":1,"pass":true,"reasons":[],"notes":["subs.en-ocr.txt: 99 % junk lines"],"durationSeconds":3600,"lastLineSeconds":3590}""" : """{"v":1,"pass":false,"reasons":["clip: 14 s, under 10 minutes"]}""");
        W(Roster.CheckedFile, """{"v":1,"characters":[{"id":"c1","zh":"林夏","en":"Lin Xia","alt":[]},{"id":"c2","zh":"周川","en":"Zhou Chuan","alt":[]}]}""");
        W("faces/checked.json", """{"v":1,"faces":[{"face":0,"c":"c1","sure":"high","seen":200},{"face":1,"c":"c2","sure":"high","seen":120},{"face":2,"c":"?","sure":"low","seen":9}]}""");
        W("story/checked.json", """{"v":1,"claims":[{"claim":"Lin Xia is reborn on her wedding day.","times":["0:00:10"]}]}""");
        W("summary/checked.json", """{"v":1,"title":{"en":"Old Title","zh":"旧"},"officialName":null,"description":{"en":"Lin Xia wakes up on her wedding day."},"plotOutline":{"en":"Lin Xia is reborn."}}""");
        W("cast/checked.json", """{"v":1,"cast":[{"c":"c1","role":"female lead","villain":false,"who":"a bride","faces":[0]},{"c":"c2","role":"male lead","villain":false,"who":"the groom","faces":[1]}]}""");
        W("tags/reply.txt", """{"period":{"period":"modern","era":null,"why":"phones"},"tropes":[{"id":"rebirth","weight":"central","times":["0:00:10"],"why":"Lin Xia is reborn on her wedding day"},{"id":"romance","weight":"present","times":["0:30:00"],"why":"no"}],"other":[{"en":"Wedding redo","zh":"重来婚礼","times":["0:00:10"]}],"wakesAs":""" + wakes + "}");
        if (review) W("review/corrections.json", """{"corrections":[{"what":"title","field":"title.en","was":"Old Title","now":"Reborn on My Wedding Day"}],"after":{"summary":{"title":{"en":"Reborn on My Wedding Day","zh":"重生婚礼"}}}}""");
        W("critic/decision.json", $$"""{"v":1,"decision":"{{critic}}","high":{{(critic == "pass" ? 0 : 1)}},"medium":0,"steps":[{{(critic == "pass" ? "" : "\"story\"")}}]}""");
        return d;
    }

    static string NamedCast(string castJson) { var d = Folder(); File.WriteAllText(Path.Combine(d, "cast", "checked.json"), castJson); return d; }

    [Fact]
    public void A_cast_row_with_a_name_for_its_id_is_mapped_to_the_roster_id_not_dropped()
    {
        var d = NamedCast("""{"v":1,"cast":[{"c":"Lin Xia","role":"lead","villain":false,"who":"a bride","faces":[0]},{"c":"周川","role":"main","villain":false,"who":"the groom","faces":[1]}]}""");
        var (p, bad) = Entry.FromStepsV3(d, "up1", "2026-12-08T00:00:00Z", Work());
        Assert.Empty(bad); Assert.NotNull(p);
        var cast = JsonNode.Parse((string)p!.Upload.Row["entryCast"]!)!.AsArray();
        Assert.Equal(["Lin Xia", "Zhou Chuan"], cast.Select(c => (string)c!["character"]!["en"]!).ToArray());
    }

    [Fact]
    public void A_cast_row_whose_name_is_not_in_the_roster_is_kept_under_a_fresh_id_with_a_cast_roster_problem()
    {
        var d = NamedCast("""{"v":1,"cast":[{"c":"c1","role":"lead","villain":false,"who":"a bride","faces":[0]},{"c":"Mystery Man","role":"main","villain":false,"who":"a stranger","faces":[]}]}""");
        var problems = new List<JsonObject>();
        var (p, bad) = Entry.FromStepsV3(d, "up1", "2026-12-08T00:00:00Z", Work(), null, problems);
        Assert.Empty(bad); Assert.NotNull(p);
        var cast = JsonNode.Parse((string)p!.Upload.Row["entryCast"]!)!.AsArray();
        Assert.Equal(2, cast.Count); Assert.Equal("Mystery Man", (string)cast[1]!["character"]!["en"]!);
        Assert.Contains(problems, r => (string?)r["source"] == "check:cast-roster" && ((string?)r["what"] ?? "").Contains("kept as c3"));
    }

    static string Work() => Path.Combine(Directory.CreateTempSubdirectory("entryv3work").FullName, "w");

    [Fact]
    public void The_review_correction_is_applied_and_the_v3_properties_are_written()
    {
        var d = Folder(); var before = File.ReadAllText(Path.Combine(d, "summary", "checked.json"));
        var (p, bad) = Entry.FromStepsV3(d, "up1", "2026-12-08T00:00:00Z", Work());
        Assert.Empty(bad); Assert.NotNull(p);
        var row = p!.Upload.Row;
        Assert.Equal("Reborn on My Wedding Day", (string)row["entryTitle"]!);
        Assert.Equal(Entry.EntryVersion, (int)row["entryVersion"]!);   // 0.13.174: 4, the pictures
        var tags = JsonNode.Parse((string)row["entryTags"]!)!.AsArray();
        Assert.Single(tags);   // "romance" has a why of one word: dropped
        Assert.Equal(("rebirth", "central"), ((string)tags[0]!["tag"]!, (string)tags[0]!["level"]!));
        Assert.Equal("Wedding redo", (string)JsonNode.Parse((string)row["entryTagsOther"]!)![0]!["en"]!);
        Assert.Equal("modern", (string)JsonNode.Parse((string)row["entryPeriod"]!)!["period"]!);
        Assert.Equal(2, JsonNode.Parse((string)row["entryFaces"]!)!.AsArray().Count);   // the "?" face is left out
        Assert.Equal("pass", (string)JsonNode.Parse((string)row["entryCritic"]!)!["decision"]!);
        Assert.Equal("up1", (string)p.DramaRow["describedUpload"]!);
        Assert.Equal(["cast/portrait_0.jpg", "cast/portrait_1.jpg"], p.Portraits);
        Assert.Equal(before, File.ReadAllText(Path.Combine(d, "summary", "checked.json")));   // the entry folder is never changed
    }

    [Fact]
    public void Wakes_as_is_written_with_its_role_why_and_times()
    {
        var (p, bad) = Entry.FromStepsV3(Folder(wakes: """{"role":"Villainess","why":"Lin Xia wakes as the villainess of the novel","times":["0:00:10"]}"""), "up1", "2026-12-08T00:00:00Z", Work());
        Assert.Empty(bad);
        var w = JsonNode.Parse((string)p!.Upload.Row["entryWakesAs"]!)!;
        Assert.Equal(["villainess"], w["roles"]!.AsArray().Select(x => (string)x!));   // an old single "role" is read as a list of one
        Assert.Equal("Lin Xia wakes as the villainess of the novel", (string)w["why"]!);
        Assert.Equal("0:00:10", (string)w["times"]![0]!);
    }

    [Fact]
    public void Wakes_as_keeps_two_roles_stronger_first_and_no_more()
    {
        var (p, bad) = Entry.FromStepsV3(Folder(wakes: """{"roles":["Villainess","cannon fodder","supporting character"],"why":"Lin Xia wakes as the scheming supporting woman the novel kills off","times":["0:00:10"]}"""), "up1", "2026-12-08T00:00:00Z", Work());
        Assert.Empty(bad);
        Assert.Equal(["villainess", "cannon fodder"], JsonNode.Parse((string)p!.Upload.Row["entryWakesAs"]!)!["roles"]!.AsArray().Select(x => (string)x!));
    }

    [Fact]
    public void Wakes_as_is_empty_when_the_drama_has_no_such_premise()
    {
        var (p, bad) = Entry.FromStepsV3(Folder(), "up1", "2026-12-08T00:00:00Z", Work());
        Assert.Empty(bad);
        Assert.Equal("", (string)p!.Upload.Row["entryWakesAs"]!);
    }

    [Theory]
    [InlineData(false, "pass", true, "gated: clip")]
    [InlineData(true, "escalate", true, "critic: escalate")]
    [InlineData(true, "pass", false, "review/corrections.json is missing")]
    public void A_drama_that_did_not_finish_every_step_is_refused(bool gatePass, string critic, bool review, string reason)
    {
        var (p, bad) = Entry.FromStepsV3(Folder(gatePass, critic, review), "up1", "2026-12-08T00:00:00Z", Work());
        Assert.Null(p);
        Assert.Contains(bad, b => b.StartsWith(reason));
    }
}
