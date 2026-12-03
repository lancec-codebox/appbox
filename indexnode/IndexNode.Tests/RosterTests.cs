using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.138 step 0 of the entry pipeline: the roster export and the check of an answer against the folder's own text.</summary>
public class RosterTests
{
    static async Task<string> Export()
    {
        var d = Directory.CreateTempSubdirectory("rosterjob").FullName;
        File.WriteAllText(Path.Combine(d, "info.json"), """{"title":"穿书女配","duration":600,"description":""}""");
        Directory.CreateDirectory(Path.Combine(d, "asr"));
        File.WriteAllText(Path.Combine(d, "asr", Transcribe.ModelName + ".zh.vtt"), "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\n楚小姐，傅总到了\n\n00:00:05.000 --> 00:00:07.000\n弱雪，你别走\n\n00:01:00.000 --> 00:01:02.000\n傅凌声，我不嫁\n");
        Directory.CreateDirectory(Path.Combine(d, "subs"));
        File.WriteAllText(Path.Combine(d, "subs", "zh-Hant.vtt"), "WEBVTT\n\n00:00:05.000 --> 00:00:07.000\nChloe, don't go, I am begging you to stay here\n");   // an English track the uploader labelled zh-Hant (8FIX2oCdyEY)
        var outDir = Path.Combine(Directory.CreateTempSubdirectory("rosterout").FullName, "r");
        var m = await Entry.ExportAsync(new LocalJob(d, "up1"), null, outDir, default, step: "roster");
        Assert.Equal(("roster-export", "roster-1", "roster.json"), ((string)m["kind"]!, (string)m["promptVersion"]!, (string)m["answerFile"]!));
        return outDir;
    }

    static JsonObject Answer() => JsonNode.Parse("""
        {"v":1,"upload":"up1","source":"test","premise":{"en":"A woman wakes up as Chu Ruoxue, the novel's villainess.","times":["0:00:01"]},
         "characters":[
          {"id":"c1","role":"female lead","zh":"楚若雪","en":"Chu Ruoxue","alt":["Chloe"],"aliases":["楚小姐"],"variants":["弱雪"],"who":"the villainess the heroine wakes up as","times":["0:00:01","0:00:05"]},
          {"id":"c2","role":"male lead","zh":"傅凌声","en":"Fu Lingsheng","alt":[],"aliases":["傅总"],"variants":[],"who":"her arranged fiance","times":["0:01:00"]}]}
        """)!.AsObject();

    [Fact]
    public async Task The_roster_export_has_its_own_prompt_and_template_and_leaves_the_entry_files_alone()
    {
        var dir = await Export();
        var prompt = File.ReadAllText(Path.Combine(dir, Roster.PromptFileName));
        Assert.Contains("roster.json", prompt); Assert.Contains("`subs.en.txt` (en, 1 lines; labelled zh-Hant by the uploader)", prompt); Assert.DoesNotContain("{upload}", prompt);
        Assert.True(File.Exists(Path.Combine(dir, Roster.ExampleFile))); Assert.False(File.Exists(Path.Combine(dir, "prompt.md"))); Assert.False(File.Exists(Path.Combine(dir, "answer.example.json")));
    }

    [Fact]
    public async Task A_good_roster_passes_and_counts_how_often_each_character_is_named()
    {
        var dir = await Export();
        var r = Roster.Check(Answer(), dir);
        Assert.Empty(r.Errors); Assert.Empty(r.Notes);
        var c1 = r.Roster["characters"]![0]!["named"]!;
        Assert.Equal((2, 1), ((int)c1["textLines"]!, (int)c1["uploaderEnLines"]!));   // 楚小姐 and the variant 弱雪; Chloe in the English track
        Assert.Contains("Chu Ruoxue (alt Chloe) aka 楚小姐 variants 弱雪 | named in 2 lines, alt in 1 English lines", Roster.Table(r.Roster));
    }

    [Fact]
    public async Task Ids_out_of_order_unknown_roles_Chinese_in_English_a_shared_alias_and_times_not_in_the_text_are_reported()
    {
        var dir = await Export();
        var a = Answer(); var c = (JsonArray)a["characters"]!;
        c[1]!["id"] = "c3"; c[1]!["role"] = "hero"; c[1]!["en"] = "傅 Lingsheng"; ((JsonArray)c[1]!["aliases"]!).Add("楚小姐"); ((JsonArray)c[1]!["times"]!).Add("0:09:59");
        var r = Roster.Check(a, dir);
        Assert.Contains(r.Errors, e => e.Contains("expected \"c2\"")); Assert.Contains(r.Errors, e => e.Contains("role \"hero\""));
        Assert.Contains(r.Errors, e => e.Contains("has Chinese")); Assert.Contains(r.Errors, e => e.Contains("\"楚小姐\" also belongs to c1"));
        Assert.Contains(r.Notes, n => n.Contains("0:09:59"));
    }
}
