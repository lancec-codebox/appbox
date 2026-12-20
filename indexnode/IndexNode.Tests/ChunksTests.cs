using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.138 step 1 of the entry pipeline: the pieces, their prompts, and a reply's rows expanded and checked into lines.</summary>
public class ChunksTests
{
    static string Folder()
    {
        var d = Directory.CreateTempSubdirectory("chunks").FullName;
        File.WriteAllText(Path.Combine(d, "manifest.json"), """{"upload":"up1","durationSeconds":1500,"youtube":{"description":""}}""");
        File.WriteAllText(Path.Combine(d, Roster.CheckedFile), """
            {"premise":{"en":"A woman wakes up as Chu Ruoxue."},"characters":[
             {"id":"c1","zh":"楚若雪","en":"Chu Ruoxue","alt":["Chloe"],"aliases":[{"zh":"若雪","kind":"name"},{"zh":"楚小姐","kind":"title"}],"who":"the heroine"},
             {"id":"c2","zh":"傅凌声","en":"Fu Lingsheng","alt":[],"aliases":[],"who":"her fiance"}]}
            """);
        File.WriteAllText(Path.Combine(d, "cues.ocr.json"), """[{"start":5,"end":7,"text":"楚小姐，傅总到了"},{"start":10,"end":12,"text":"若雪，你别走"},{"start":12,"end":14,"text":"我求你了"},{"start":40,"end":41,"text":"未完待续"},{"start":700,"end":702,"text":"你别走"}]""");
        File.WriteAllText(Path.Combine(d, "cues.asr.json"), """[{"start":5,"end":7,"text":"楚小姐傅总到了"},{"start":10,"end":14,"text":"若雪你别走我求你了"},{"start":30,"end":32,"text":"啦啦啦"},{"start":700,"end":702,"text":"你别走"}]""");
        File.WriteAllText(Path.Combine(d, "faces.json"), """[{"t":6,"cluster":3},{"t":11,"cluster":7},{"t":11,"cluster":3}]""");
        File.WriteAllText(Path.Combine(d, "cues.subs.en.json"), """[{"start":10,"end":12,"text":"Chloe, don't go"},{"start":700,"end":702,"text":"Don't go"}]""");
        return d;
    }

    [Fact]
    public void Pieces_are_ten_minute_cores_with_context_and_a_short_tail_joins_the_last()
    {
        Assert.Equal([new Chunks.Piece(0, 0, 690, 0, 600), new Chunks.Piece(1, 510, 1290, 600, 1200), new Chunks.Piece(2, 1110, 1500, 1200, 1500)], Chunks.Pieces(1500, 10, 90));
        Assert.Equal(2, Chunks.Pieces(1250, 10, 90).Count); Assert.Equal(1250, Chunks.Pieces(1250, 10, 90)[1].CoreEnd);   // 50 s left over joins piece 1
    }

    [Fact]
    public void Each_piece_gets_the_roster_and_every_sources_cues_with_ids_in_its_window()
    {
        var d = Folder();
        var ps = Chunks.Build(d);
        Assert.Equal(3, ps.Count);
        var p0 = File.ReadAllText(Path.Combine(d, Chunks.Folder, "00.prompt.md"));
        Assert.Contains("o1 5.0-7.0 楚小姐，傅总到了", p0); Assert.Contains("a2 10.0-14.0 若雪你别走我求你了", p0); Assert.Contains("u1 10.0-12.0 Chloe, don't go", p0);
        Assert.Contains("- c1 | 楚若雪 | Chu Ruoxue | names: 若雪 | titles: 楚小姐 | uploader's English: Chloe | the heroine", p0);
        Assert.Contains("between 0.0 s and 600.0 s", p0); Assert.DoesNotContain("700.0", p0); Assert.DoesNotContain("{coreStart}", p0);
        Assert.Contains("o5 700.0-702.0 你别走", File.ReadAllText(Path.Combine(d, Chunks.Folder, "01.prompt.md")));
        Assert.Contains("f 11.0 faces 3, 7", p0); Assert.True(p0.IndexOf("o2 10.0") < p0.IndexOf("f 11.0") && p0.IndexOf("f 11.0") < p0.IndexOf("o3 12.0")); Assert.Contains("faces were on screen", p0);   // the sampled faces in time order among the cues
        Assert.Contains("Who is who: the faces", p0); Assert.Contains("\"piece\": 0, \"faces\"", p0);
    }

    [Fact]
    public void Face_pairings_are_checked_per_piece_and_joined_into_one_vote_per_face()
    {
        var d = Folder(); Chunks.Build(d);
        var r = Chunks.Check(d, 0, """
            {"v":1,"piece":0,"faces":[{"face":3,"c":"c1","cues":["o1","o2"],"sure":"high"},{"face":7,"c":"c2","cues":["o3"],"sure":"low"},{"face":9,"c":"c1","cues":["o1"],"sure":"high"},{"face":3,"c":"c2","cues":[],"sure":"low"}],
             "claims":[{"claim":"Fu Lingsheng begs Chu Ruoxue to stay","cues":["o2","zz9"]}]}
            """);
        Assert.Empty(r.Errors);
        var faces = ((JsonArray)r.Checked["faces"]!).OfType<JsonObject>().ToList();
        Assert.Equal([(3, "c1", 2), (7, "c2", 1)], faces.Select(f => ((int)f["face"]!, (string)f["c"]!, (int)f["seen"]!)));   // face 3 seen at 6 s and 11 s
        Assert.Contains(r.Notes, x => x.Contains("face 9: not seen")); Assert.Contains(r.Notes, x => x.Contains("face 3: paired twice")); Assert.Contains(r.Notes, x => x.Contains("zz9"));
        Assert.Contains("face 3   -> c1  Chu Ruoxue", r.Readable); Assert.Contains("o2 [0:00:10] 若雪，你别走 (Chloe, don't go)", r.Readable);
        File.WriteAllText(Path.Combine(d, Chunks.Folder, "00.checked.json"), r.Checked.ToJsonString());
        var r1 = Chunks.Check(d, 1, """{"v":1,"piece":1,"faces":[],"claims":[{"claim":"Later","cues":["o5"]}]}""");
        File.WriteAllText(Path.Combine(d, Chunks.Folder, "01.checked.json"), r1.Checked.ToJsonString());
        var text = Chunks.Join(d);
        var joined = JsonNode.Parse(File.ReadAllText(Path.Combine(d, "faces.characters.json")))!["faces"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(("c1", 1.0, 2), ((string)joined.Single(f => (int)f["face"]! == 3)["character"]!, (double)joined.Single(f => (int)f["face"]! == 3)["share"]!, (int)joined.Single(f => (int)f["face"]! == 3)["votes"]!));
        Assert.Equal(["Fu Lingsheng begs Chu Ruoxue to stay", "Later"], JsonNode.Parse(File.ReadAllText(Path.Combine(d, "claims.json")))!["claims"]!.AsArray().Select(c => (string)c!["claim"]!));
        Assert.Contains("=> c1 100%", text);
    }

    [Fact]
    public void The_faces_call_shows_each_face_with_scenes_in_one_language_and_its_reply_is_checked()
    {
        var d = Folder();
        Assert.Equal([3, 7], Chunks.FacesPrompt(d));   // face 3 seen twice, face 7 once
        var md = File.ReadAllText(Path.Combine(d, "faces", "prompt.md")).Replace("\r\n", "\n");
        Assert.Contains("### Face 3 (seen 2 times)", md); Assert.Contains("the uploader's English subtitles", md);
        Assert.Contains("[0:00:10] Chloe, don't go\n[0:00:11] (faces 3, 7)", md); Assert.DoesNotContain("若雪，你别走", md);   // one language: the English track, no Chinese lines
        Assert.All(JsonNode.Parse(File.ReadAllText(Path.Combine(d, "faces", "prompt.json")))!.AsArray(), b => Assert.Equal("text", (string)b!["type"]!));   // no sheets in this folder: text only
        var r = Chunks.FacesCheck(d, """{"faces":[{"face":3,"c":"c1","times":["0:00:10"],"sure":"high"},{"face":9,"c":"c2"},{"face":3,"c":"c2"}]}""");
        Assert.Empty(r.Errors);
        Assert.Equal([(3, "c1")], ((JsonArray)r.Checked["faces"]!).Select(f => ((int)f!["face"]!, (string)f["c"]!)));
        Assert.Contains(r.Notes, n => n.Contains("face 9: never seen")); Assert.Contains(r.Notes, n => n.Contains("face 7 (1x): not paired"));
    }

    [Fact]
    public void A_face_can_play_a_second_character_and_a_few_OCR_captions_do_not_replace_speech_recognition()
    {
        var d = Folder();
        var r = Chunks.FacesCheck(d, """{"faces":[{"face":3,"c":"c1","also":"c2","sure":"high"},{"face":7,"c":"?","also":"c1"}]}""");
        var f = ((JsonArray)r.Checked["faces"]!).OfType<JsonObject>().ToList();
        Assert.Equal("c2", (string?)f[0]["also"]); Assert.Null(f[1]["also"]);   // face 7 has no first character: no also
        r = Chunks.FacesCheck(d, """{"faces":[{"face":3,"c":"c1","also":"c2"},{"face":7,"c":"c2"}]}""");
        Assert.Null(((JsonArray)r.Checked["faces"]!)[0]!["also"]);   // c2 is face 7: face 3 does not also play them
        static Chunks.Cue C(string id) => new(id, 0, 1, "x");
        Assert.Equal('a', Chunks.BaseOf([.. Enumerable.Repeat(C("o1"), 13), .. Enumerable.Repeat(C("a1"), 2170)]));
        Assert.Equal('o', Chunks.BaseOf([.. Enumerable.Repeat(C("o1"), 4211), .. Enumerable.Repeat(C("a1"), 2722)]));
        Assert.Equal('o', Chunks.BaseOf([C("o1")])); Assert.Equal('a', Chunks.BaseOf([]));
    }

    [Fact]
    public void The_story_prompt_has_the_whole_drama_in_one_language_with_who_is_on_screen_and_its_reply_is_checked()
    {
        var d = Folder();
        Directory.CreateDirectory(Path.Combine(d, "faces"));
        File.WriteAllText(Path.Combine(d, "faces", "checked.json"), """{"faces":[{"face":3,"c":"c1"},{"face":7,"c":"?"}]}""");
        var md = File.ReadAllText(Story.BuildPrompt(d)).Replace("\r\n", "\n");
        Assert.Contains("[0:00:06] (on screen: Chu Ruoxue)\n[0:00:10] Chloe, don't go\n[0:00:11] (on screen: Chu Ruoxue, someone)", md);
        Assert.DoesNotContain("若雪，你别走", md); Assert.Contains("the uploader's English subtitles", md);
        var more = string.Concat(Enumerable.Range(1, 5).Select(i => $$""",{"claim":"Chu Ruoxue acts {{i}}","times":["0:00:10"]}"""));   // REPORT-1: under Story.MinClaims is no answer
        var r = Story.Check(d, """{"claims":[{"claim":"Fu Lingsheng begs Chu Ruoxue to stay","times":["0:00:10","0:05:00"]}""" + more + "]}");
        Assert.Empty(r.Errors); Assert.Contains(r.Notes, n => n.Contains("0:05:00")); Assert.Contains("- [0:00:10, 0:05:00] Fu Lingsheng begs", r.Readable);
    }

    [Fact]
    public void The_description_sees_only_the_opening_claims_and_the_plot_outline_sees_them_all()
    {
        var d = Folder();
        Directory.CreateDirectory(Path.Combine(d, Story.Folder));
        File.WriteAllText(Path.Combine(d, Story.Folder, "checked.json"), """{"claims":[{"claim":"Chu Ruoxue agrees to the 99 conditions","times":["0:01:17"]},{"claim":"The twist: Han Yichen is behind the fire","times":["0:20:00","0:01:00"]},{"claim":"The ending: they marry","times":["0:24:00"]}]}""");
        var (pf, df) = Summary.BuildPrompts(d);   // 1,500 s: the opening is the first 500 s
        var plot = File.ReadAllText(pf); var desc = File.ReadAllText(df);
        Assert.Contains("The ending: they marry", plot); Assert.Contains("The twist", plot);
        Assert.Contains("agrees to the 99 conditions", desc); Assert.DoesNotContain("they marry", desc);
        Assert.Contains("The twist", desc);   // a claim counts by its first time (0:01:00 is in the opening)
        var r = Summary.Check("""{"plotOutline":{"en":"Too short."}}""", """{"description":{"en":"One. Two."},"title":{"en":"A Villainess Rewrites Her Fate","zh":"恶毒女配改写命运"},"officialName":{"zh":"黑千金","en":"The Dark Heiress"}}""");
        Assert.Empty(r.Errors); Assert.Contains(r.Notes, n => n.Contains("words (at least 300)"));
        Assert.Contains("300 to 700 words", plot);   // the soft limit is what the prompt asks for
        var longPlot = string.Join(" ", Enumerable.Repeat("word", 1103));
        var lr = Summary.Check("{\"plotOutline\":{\"en\":\"" + longPlot + "\"}}", """{"description":{"en":"One. Two."},"title":{"en":"T","zh":"标题"}}""");
        Assert.True((bool)lr.Checked["stats"]!["needsShortening"]!); Assert.Contains(lr.Notes, n => n.Contains("over the hard limit 1000"));
        Assert.Contains("has 1103 words; it is too long. Cut it to HALF its length: about 551 words", Summary.ShortenPrompt(longPlot));
        // the marked way: sentences numbered, kept by importance under the soft limit, the important ones always
        var outline = "Mr. Fu sets up the date. Chu Ruoxue agrees to 99 conditions! A long side event about a vineyard and an island happens here.\nThey marry in the end.";
        Assert.Equal(["Mr. Fu sets up the date.", "Chu Ruoxue agrees to 99 conditions!", "A long side event about a vineyard and an island happens here.", "They marry in the end."], Summary.Sentences(outline));
        Assert.Contains("2. Chu Ruoxue agrees to 99 conditions!", Summary.RankPrompt(outline));
        var (kept, kw) = Summary.Keep(outline, """{"importance":[2,1,3,1]}""", soft: 17);
        Assert.Equal(["Mr. Fu sets up the date.", "Chu Ruoxue agrees to 99 conditions!", "They marry in the end."], kept); Assert.Equal(17, kw);
        Assert.Contains("- They marry in the end.", Summary.RewritePrompt(outline, kept, 17));
        Assert.Equal("黑千金", (string)r.Checked["officialName"]!["zh"]!); Assert.Contains("A Villainess Rewrites Her Fate", r.Readable);
    }

    [Fact]
    public void The_cast_gets_presence_numbers_and_an_actor_survives_only_when_the_uploader_named_them()
    {
        var d = Folder();
        File.WriteAllText(Path.Combine(d, "manifest.json"), """{"upload":"up1","durationSeconds":1500,"youtube":{"description":"💃 FL：Lin Junyi/林君怡"},"credits":[]}""");
        Directory.CreateDirectory(Path.Combine(d, "faces"));
        File.WriteAllText(Path.Combine(d, "faces", "checked.json"), """{"faces":[{"face":3,"c":"c1"},{"face":7,"c":"c2"}]}""");
        Directory.CreateDirectory(Path.Combine(d, Story.Folder));
        File.WriteAllText(Path.Combine(d, Story.Folder, "checked.json"), """{"claims":[{"claim":"Fu Lingsheng sets 99 conditions and Chu Ruoxue agrees","times":["0:00:10"]}]}""");
        var prompt = File.ReadAllText(Cast.BuildPrompt(d));
        Assert.Contains("- c1 | 楚若雪 | Chu Ruoxue | the heroine | face on screen in 2 frames, named in 0 lines, in 1 facts", prompt); Assert.Contains("FL：Lin Junyi/林君怡", prompt);
        var r = Cast.Check(d, """{"cast":[{"c":"c1","role":"female lead","villain":false,"actor":"Lin Junyi","who":"the heroine"},{"c":"c2","role":"male lead","villain":false,"actor":"Li Yutong","who":"her fiance"},{"c":"c9","role":"main"}]}""");
        Assert.Empty(r.Errors);
        var cast = ((JsonArray)r.Checked["cast"]!).OfType<JsonObject>().ToList();
        Assert.Equal("Lin Junyi", (string)cast[0]["actor"]!); Assert.Null(cast[1]["actor"]);   // Li Yutong is not in the uploader's words here
        Assert.Contains(r.Notes, n => n.Contains("\"Li Yutong\" is not in the uploader")); Assert.Contains(r.Notes, n => n.Contains("\"c9\" is not in the roster"));
        Assert.Contains("female lead", r.Readable); Assert.Contains("actor Lin Junyi", r.Readable);
    }

    [Fact]
    public void A_cast_answer_that_writes_names_for_ids_is_mapped_by_name_and_noted_and_unknown_names_still_drop()
    {
        var d = Folder();
        File.WriteAllText(Path.Combine(d, "manifest.json"), """{"upload":"up1","durationSeconds":1500,"youtube":{"description":""},"credits":[]}""");
        File.WriteAllText(Path.Combine(d, Roster.CheckedFile), """{"premise":{"en":"p"},"characters":[{"id":"c1","zh":"楚若雪","en":"Chu Ruoxue","alt":["Chloe"]},{"id":"c2","zh":"傅凌声","en":"Fu Lingsheng","alt":[]}]}""");
        Directory.CreateDirectory(Path.Combine(d, "faces")); File.WriteAllText(Path.Combine(d, "faces", "checked.json"), """{"faces":[{"face":3,"c":"c1"}]}""");
        Directory.CreateDirectory(Path.Combine(d, Story.Folder)); File.WriteAllText(Path.Combine(d, Story.Folder, "checked.json"), """{"claims":[]}""");
        var r = Cast.Check(d, """{"cast":[{"c":"chu  ruoxue","role":"female lead"},{"c":"傅凌声","role":"male lead"},{"c":"Chloe","role":"main"},{"c":"Nobody","role":"minor"}]}""");
        var cast = ((JsonArray)r.Checked["cast"]!).OfType<JsonObject>().ToList();
        Assert.Equal(["c1", "c2"], cast.Select(c => (string)c["c"]!));
        Assert.Equal("female lead", (string)cast[0]["role"]!);
        Assert.Contains(r.Notes, n => n.Contains("mapped to c1 (repaired)")); Assert.Contains(r.Notes, n => n.Contains("mapped to c2 (repaired)"));
        Assert.Contains(r.Notes, n => n.Contains("\"Nobody\" is not in the roster: dropped")); Assert.Contains(r.Notes, n => n.Contains("c1: twice"));
    }

    [Fact]
    public void MapNames_turns_names_in_a_raw_cast_into_roster_ids_and_leaves_unknown_ones()
    {
        var roster = (JsonObject)JsonNode.Parse("""{"characters":[{"id":"c1","zh":"楚若雪","en":"Chu Ruoxue","alt":["Chloe"]},{"id":"c2","zh":"傅凌声","en":"Fu Lingsheng"}]}""")!;
        var cast = (JsonArray)JsonNode.Parse("""[{"c":"Chu Ruoxue"},{"c":"c2"},{"c":"傅凌声"},{"c":"Nobody"}]""")!;
        var lines = Cast.MapNames(cast, roster);
        Assert.Equal(["c1", "c2", "c2", "Nobody"], cast.Select(x => (string)x!["c"]!));
        Assert.Equal(2, lines.Count); Assert.Contains("mapped to c1", lines[0]);
    }

    [Fact]
    public void The_entry_comes_from_the_step_outputs_and_is_refused_until_the_steps_agree()
    {
        var d = Folder();
        var (none, why) = Entry.FromSteps(d, "up1", "2026-12-03T00:00:00Z");
        Assert.Null(none); Assert.Contains(why, w => w.Contains("faces") && w.Contains("missing"));
        File.WriteAllText(Path.Combine(d, Roster.CheckedFile), """{"premise":{"en":"p"},"characters":[{"id":"c1","zh":"楚若雪","en":"Chu Ruoxue","alt":["Chloe"]},{"id":"c2","zh":"傅凌声","en":"Fu Lingsheng","alt":[]}]}""");
        foreach (var f in new[] { "faces", Story.Folder, Summary.Folder, Cast.Folder }) Directory.CreateDirectory(Path.Combine(d, f));
        File.WriteAllText(Path.Combine(d, "faces", "checked.json"), """{"faces":[{"face":3,"c":"c1"}]}""");
        File.WriteAllText(Path.Combine(d, Story.Folder, "checked.json"), """{"claims":[{"claim":"Fu Lingsheng sets 99 conditions","times":["0:00:10"]}]}""");
        File.WriteAllText(Path.Combine(d, Summary.Folder, "checked.json"), """{"title":{"en":"A Title","zh":"标题"},"officialName":null,"description":{"en":"A woman wakes up as Chu Ruoxue."},"plotOutline":{"en":"The story."},"stats":{"needsShortening":false}}""");
        File.WriteAllText(Path.Combine(d, Cast.Folder, "checked.json"), """{"cast":[{"c":"c1","role":"female lead","villain":false,"actor":"Lin Junyi","who":"the heroine","faces":[3]},{"c":"c2","role":"male lead","villain":false,"actor":null,"who":"her husband","faces":[]}]}""");
        var (p1, w1) = Entry.FromSteps(d, "up1", "2026-12-03T00:00:00Z");
        Assert.Null(p1); Assert.Equal(["cast: the male lead Fu Lingsheng has no face (the faces step paired none with them)"], w1);   // across the steps: a lead without a face stops the write
        File.WriteAllText(Path.Combine(d, Cast.Folder, "checked.json"), """{"cast":[{"c":"c1","role":"female lead","villain":false,"actor":"Lin Junyi","who":"the heroine","faces":[3]},{"c":"c2","role":"male lead","villain":false,"actor":null,"who":"her husband","faces":[7]}]}""");
        var (p2, w2) = Entry.FromSteps(d, "up1", "2026-12-03T00:00:00Z");
        Assert.Empty(w2);
        Assert.Equal(("A Title", 2, "entry/claims.en.json"), ((string)p2!.Row["entryTitle"]!, (int)p2.Row["entryVersion"]!, (string)p2.Row["entryClaimsBlob"]!));
        var c = JsonNode.Parse((string)p2.Row["entryCast"]!)!.AsArray();
        Assert.Equal(("female lead", 3, "Chloe"), ((string)c[0]!["role"]!, (int)c[0]!["cluster"]!, (string)c[0]!["character"]!["alt"]![0]!)); Assert.Null(c[0]!["portrait"]);   // no portrait in the entry (owner): the site takes the cast stage's
        Assert.True(p2.Blobs.ContainsKey("entry/claims.en.json")); Assert.StartsWith("pipeline: roster-", (string)p2.Row["entrySource"]!);
    }

    [Fact]
    public void A_face_the_vote_leaves_split_is_asked_about_alone_and_the_answer_replaces_the_vote()
    {
        var d = Folder(); Chunks.Build(d);
        var r = Chunks.Check(d, 0, """{"v":1,"piece":0,"faces":[{"face":3,"c":"c1","cues":["o1"],"sure":"high"},{"face":7,"c":"c2","cues":["o3"],"sure":"low"}],"claims":[]}""");
        File.WriteAllText(Path.Combine(d, Chunks.Folder, "00.checked.json"), r.Checked.ToJsonString());
        var r1 = Chunks.Check(d, 1, """{"v":1,"piece":1,"faces":[],"claims":[]}""");
        File.WriteAllText(Path.Combine(d, Chunks.Folder, "01.checked.json"), r1.Checked.ToJsonString());
        Assert.Contains("UNRESOLVED", Chunks.Join(d));   // face 7: one low vote
        Assert.Equal([7], Chunks.FaceAsk(d, minSamples: 1));   // face 3 is settled (one high vote counts 2)
        var prompt = File.ReadAllText(Path.Combine(d, Chunks.Folder, "face_07.prompt.md"));
        Assert.Contains("face 3 = c1 Chu Ruoxue", prompt); Assert.Contains("### Scene at 0:00:11", prompt); Assert.Contains("f 11.0 faces 3, 7", prompt); Assert.Contains("\"face\": 7", prompt);
        var fr = Chunks.FaceCheck(d, 7, """{"face":7,"c":"c2","cues":["o2"],"sure":"high"}""");
        Assert.Empty(fr.Errors);
        File.WriteAllText(Path.Combine(d, Chunks.Folder, "face_07.checked.json"), fr.Checked.ToJsonString());
        var text = Chunks.Join(d);
        Assert.Contains("=> c2 Fu Lingsheng (tie-break, high)", text); Assert.DoesNotContain("UNRESOLVED", text);
        var f7 = JsonNode.Parse(File.ReadAllText(Path.Combine(d, "faces.characters.json")))!["faces"]!.AsArray().OfType<JsonObject>().Single(f => (int)f["face"]! == 7);
        Assert.Equal(("c2", true), ((string)f7["character"]!, (bool)f7["resolved"]!));
    }
}
