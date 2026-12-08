using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.138 step 0 of the entry pipeline: the roster prompt built whole by code, and the check of a model's reply against the folder's own text.</summary>
public class RosterTests
{
    static async Task<string> Export(params string[] hide)
    {
        var d = Directory.CreateTempSubdirectory("rosterjob").FullName;
        File.WriteAllText(Path.Combine(d, "info.json"), """{"title":"穿书女配","duration":600,"description":"💃 FL：Lin Junyi/林君怡\n🕴 ML：Li Yutong/李昱潼"}""");
        Directory.CreateDirectory(Path.Combine(d, "asr"));
        File.WriteAllText(Path.Combine(d, "asr", Transcribe.ModelName + ".zh.vtt"), "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\n楚小姐，傅总到了\n\n00:00:05.000 --> 00:00:07.000\n若雪，你别走\n\n00:01:00.000 --> 00:01:02.000\n傅凌声，我不嫁\n");
        Directory.CreateDirectory(Path.Combine(d, "ocr"));
        File.WriteAllText(Path.Combine(d, "ocr", "subs.zh.vtt"), "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\n楚小姐，傅总到了\n");   // one burned-in line; the rest is heard
        Directory.CreateDirectory(Path.Combine(d, "subs"));
        Directory.CreateDirectory(Path.Combine(d, "cast"));
        File.WriteAllText(Path.Combine(d, "cast", "clusters.json"), """{"clusters":[{"id":3,"main":true,"screenSeconds":10,"first":1},{"id":7,"main":true,"screenSeconds":5,"first":5}]}""");
        File.WriteAllText(Path.Combine(d, "cast", "faces.json"), """{"faces":[{"t":2,"cluster":3},{"t":6,"cluster":7},{"t":6,"cluster":3}]}""");
        File.WriteAllText(Path.Combine(d, "subs", "zh-Hant.vtt"), "WEBVTT\n\n00:00:05.000 --> 00:00:07.000\nChloe, don't go, I am begging you to stay here\n\n00:00:30.000 --> 00:00:31.000\nThe car is here, Chloe\n");   // an English track the uploader labelled zh-Hant (8FIX2oCdyEY)
        var outDir = Path.Combine(Directory.CreateTempSubdirectory("rosterout").FullName, "r");
        var m = await Entry.ExportAsync(new LocalJob(d, "up1"), null, outDir, default, step: "roster", hide: hide);
        Assert.Equal(("roster-export", "roster-8", "roster.json"), ((string)m["kind"]!, (string)m["promptVersion"]!, (string)m["answerFile"]!));
        return outDir;
    }

    static JsonObject Answer() => JsonNode.Parse("""
        {"v":1,"upload":"up1","source":"test","premise":{"en":"A woman wakes up as Chu Ruoxue, the novel's villainess.","times":["0:00:01"]},
         "characters":[
          {"id":"c1","zh":"楚若雪","en":"Chu Ruoxue","alt":["Chloe"],"aliases":[{"zh":"若雪","kind":"name"},{"zh":"楚小姐","kind":"title"}],"who":"the villainess the heroine wakes up as","times":["0:00:01","0:00:05"]},
          {"id":"c2","zh":"傅凌声","en":"Fu Lingsheng","alt":[],"aliases":[{"zh":"傅总","kind":"title"}],"who":"her arranged fiance","times":["0:01:00"]}]}
        """)!.AsObject();

    [Fact]
    public async Task The_whole_prompt_is_built_with_the_lines_inline_and_the_uploaders_lines_beside_ours_by_time()
    {
        var dir = await Export();
        var prompt = File.ReadAllText(Path.Combine(dir, Roster.PromptFileName));
        Assert.Contains("[0:00:05] ~若雪，你别走 | Chloe, don't go, I am begging you to stay here", prompt);   // heard, not read: marked
        Assert.Contains("a line that starts with ~ is from speech recognition", prompt);
        Assert.DoesNotContain("(faces ", prompt); Assert.DoesNotContain("Who is who: the faces", prompt);   // roster-8: no faces in the roster (they come in their own call)
        Assert.Equal(["[0:00:01] 楚小姐，傅总到了", "[0:00:05] 若雪，你别走", "[0:01:00] 傅凌声，我不嫁"], File.ReadAllLines(Path.Combine(dir, "asr.zh.txt")));   // the whole transcript, its own file
        Assert.Contains("[0:00:01] 楚小姐，傅总到了 | -", prompt);
        Assert.Contains("[0:00:30] - | The car is here, Chloe", prompt);   // an uploader line beside none of ours gets its own row, in time order
        Assert.True(prompt.IndexOf("[0:00:30]") < prompt.IndexOf("[0:01:00]"));
        Assert.Contains("our Chinese, the uploader's English subtitles", prompt); Assert.Contains("\"upload\":\"up1\"", prompt);
        Assert.DoesNotContain("{upload}", prompt); Assert.DoesNotContain("{example}", prompt);
        Assert.False(File.Exists(Path.Combine(dir, "prompt.md"))); Assert.False(File.Exists(Path.Combine(dir, "answer.example.json")));
    }

    [Fact]
    public async Task Hiding_the_burned_in_subtitles_and_the_uploaders_tracks_leaves_speech_recognition_alone()
    {
        var dir = await Export("ocr/subs.zh.vtt", "subs");
        var prompt = File.ReadAllText(Path.Combine(dir, Roster.PromptFileName));
        Assert.Contains("\n[0:00:05] 若雪，你别走\n", prompt.Replace("\r\n", "\n"));   // no ~: every line is heard, and no uploader column
        Assert.Contains("speech recognition only", prompt); Assert.DoesNotContain("Chloe, don't go", prompt); Assert.False(File.Exists(Path.Combine(dir, "subs.en.txt")));
        var m = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")))!;
        Assert.Equal((0, 3), ((int)m["ocrCues"]!, (int)m["asrCues"]!)); Assert.Equal(["ocr/subs.zh.vtt", "subs"], ((JsonArray)m["hidden"]!).Select(x => (string)x!));
    }

    [Fact]
    public void Name_candidates_prefer_the_whole_name_and_leave_out_forms_of_address()
    {
        var c = Roster.Candidates(["楚若雪你来了", "楚若雪", "楚若雪别走", "傅总好", "傅总再见", "老大", "老大", "小良", "小良"], ["Hi Chloe", "Bye Chloe", "Chloe."]);
        Assert.Equal([("楚若雪", 3)], c.Names); Assert.Contains(("傅总", 2), c.Titles);
        Assert.Contains(("小良", 2), c.Short); Assert.DoesNotContain(c.Short, x => x.W == "老大");
        Assert.Equal([("Chloe", 2)], c.English);   // the line-initial one is not counted
    }

    [Fact]
    public async Task A_good_roster_passes_and_counts_how_often_each_character_is_named()
    {
        var dir = await Export();
        var r = Roster.Check(Answer(), dir);
        Assert.Empty(r.Errors); Assert.Empty(r.Notes);
        var c1 = r.Roster["characters"]![0]!["named"]!;
        Assert.Equal((1, 1, 2), ((int)c1["textLines"]!, (int)c1["titleLines"]!, (int)c1["uploaderEnLines"]!));   // the name 若雪, the title 楚小姐 apart; Chloe in two English lines
        Assert.Contains("Chu Ruoxue (alt Chloe) aka 若雪 titles 楚小姐 | named in 1 lines, titles in 1, alt in 2 English lines", Roster.Table(r.Roster));
    }

    [Fact]
    public async Task Face_pairings_are_checked_against_the_faces_seen_and_the_roster()
    {
        var dir = await Export();
        var a = Answer();
        a["faces"] = JsonNode.Parse("""[{"face":3,"c":"c1","times":["0:00:01"],"sure":"high"},{"face":7,"c":"c9","times":["0:00:05"]},{"face":8,"c":"c2","times":[]},{"face":3,"c":"c2"}]""");
        var r = Roster.Check(a, dir);
        Assert.Empty(r.Errors);
        var f = ((JsonArray)r.Roster["faces"]!).OfType<JsonObject>().ToList();
        Assert.Equal([(3, "c1", "high", 2), (7, "?", "low", 1)], f.Select(x => ((int)x["face"]!, (string)x["c"]!, (string)x["sure"]!, (int)x["seen"]!)));
        Assert.Contains(r.Notes, n => n.Contains("face 8: never seen")); Assert.Contains(r.Notes, n => n.Contains("face 3: paired twice")); Assert.Contains(r.Notes, n => n.Contains("\"c9\" is not a character"));
        Assert.Contains("face 3   -> c1  Chu Ruoxue", Roster.Table(r.Roster));
    }

    [Fact]
    public async Task Actor_names_as_other_names_and_forms_of_address_as_aliases_are_removed_with_a_note()
    {
        var dir = await Export();
        var a = Answer(); var c1 = a["characters"]![0]!;
        ((JsonArray)c1["alt"]!).Add("Lin Junyi"); ((JsonArray)c1["alt"]!).Add("Miss Chu"); ((JsonArray)c1["aliases"]!).Add(new JsonObject { ["zh"] = "老板", ["kind"] = "title" });
        a["characters"]![1]!["zh"] = "大伯";
        var r = Roster.Check(a, dir);
        Assert.Empty(r.Errors);
        var c = r.Roster["characters"]![0]!;
        Assert.Equal(["Chloe"], ((JsonArray)c["alt"]!).Select(x => (string)x!)); Assert.Equal(["若雪", "楚小姐"], ((JsonArray)c["aliases"]!).Select(x => (string)x!["zh"]!));
        Assert.Contains(r.Notes, n => n.Contains("\"Lin Junyi\" removed (an actor's name")); Assert.Contains(r.Notes, n => n.Contains("\"Miss Chu\" removed (a title"));
        Assert.Equal("", (string)r.Roster["characters"]![1]!["zh"]!); Assert.Contains(r.Notes, n => n.Contains("zh \"大伯\" is a form of address"));   // the description credits her: "FL：Lin Junyi/林君怡" (a fullwidth colon) Assert.Contains(r.Notes, n => n.Contains("\"老板\" removed"));
    }

    [Fact]
    public async Task Ids_out_of_order_Chinese_in_English_a_shared_alias_and_times_not_in_the_text_are_reported()
    {
        var dir = await Export();
        var a = Answer(); var c = (JsonArray)a["characters"]!;
        c[1]!["id"] = "c3"; c[1]!["en"] = "傅 Lingsheng"; ((JsonArray)c[1]!["aliases"]!).Add(new JsonObject { ["zh"] = "若雪", ["kind"] = "name" }); ((JsonArray)c[1]!["aliases"]!).Add(new JsonObject { ["zh"] = "楚小姐", ["kind"] = "title" }); ((JsonArray)c[1]!["times"]!).Add("0:09:59");
        var r = Roster.Check(a, dir);
        Assert.Contains(r.Errors, e => e.Contains("expected \"c2\""));
        Assert.Contains(r.Errors, e => e.Contains("has Chinese")); Assert.Contains(r.Notes, n => n.StartsWith("FLAG:") && n.Contains("\"若雪\" is shared with c1")); Assert.DoesNotContain(r.Errors, e => e.Contains("若雪"));   // REPORT-1: a shared name is kept and flagged Assert.DoesNotContain(r.Errors, e => e.Contains("楚小姐"));   // a name is one person's; a title may be shared
        Assert.Contains(r.Notes, n => n.Contains("0:09:59"));
    }

    [Fact]
    public void A_reply_is_read_with_a_code_fence_or_words_around_the_JSON()
    {
        Assert.Equal("up1", (string)Roster.ParseReply("Here it is:\n```json\n{\"upload\":\"up1\"}\n```")!["upload"]!);
        Assert.Null(Roster.ParseReply("no json"));
    }
}
