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
        File.WriteAllText(Path.Combine(d, "cues.ocr.json"), """[{"start":5,"end":7,"text":"楚小姐，傅总到了"},{"start":700,"end":702,"text":"你别走"}]""");
        File.WriteAllText(Path.Combine(d, "cues.asr.json"), """[{"start":5,"end":7,"text":"楚小姐傅总到了"},{"start":10,"end":14,"text":"若雪你别走我求你了"},{"start":30,"end":32,"text":"啦啦啦"},{"start":700,"end":702,"text":"你别走"}]""");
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
        Assert.Contains("o2 700.0-702.0 你别走", File.ReadAllText(Path.Combine(d, Chunks.Folder, "01.prompt.md")));
    }

    [Fact]
    public void A_reply_expands_into_lines_with_our_names_in_kept_uploader_English_and_the_check_reports_what_is_off()
    {
        var d = Folder(); Chunks.Build(d);
        var reply = """
            {"v":1,"piece":0,"lines":[
              {"k":"o1","s":"c1","en":"Miss Chu, Mr. Fu is here."},
              {"t":[10,12],"zh":"若雪，你别走","from":["a2"],"e":"u1","s":"c2"},
              {"t":[12,14],"zh":"我求你了","from":["a2"],"s":"c2","en":"I'm begging you."},
              {"k":"o2","s":"c1","en":"x"},
              {"k":"a1","s":"c9","en":"Mr. Fu is here."}],
             "claims":[{"claim":"Fu Lingsheng begs Chu Ruoxue to stay","cues":["a2","zz9"]}]}
            """;
        var r = Chunks.Check(d, 0, reply);
        Assert.Empty(r.Errors);
        var lines = ((JsonArray)r.Checked["lines"]!).OfType<JsonObject>().ToList();
        Assert.Equal(4, lines.Count);
        var begs = lines.Single(l => (double)l["start"]! == 10);
        Assert.Equal(("Chu Ruoxue, don't go", "c2"), ((string)begs["en"]!, (string)begs["speaker"]!));   // the uploader's "Chloe" became our name
        Assert.Equal("?", (string)lines.Single(l => (string)l["en"]! == "Mr. Fu is here.")["speaker"]!);
        var stats = r.Checked["stats"]!;
        Assert.Equal(["a3"], ((JsonArray)stats["uncoveredSpeech"]!).Select(x => (string)x!));   // 啦啦啦: nobody's line
        Assert.Contains(r.Notes, n => n.Contains("\"c9\" is not in the roster")); Assert.Contains(r.Notes, n => n.Contains("not in this piece: o2")); Assert.Contains(r.Notes, n => n.Contains("zz9"));
        Assert.Equal(["0:00:10"], ((JsonArray)r.Checked["claims"]![0]!["times"]!).Select(x => (string)x!));
        Assert.Contains("Fu Lingsheng", r.Readable); Assert.Contains("a3 [0:00:30] 啦啦啦", r.Readable);
    }
}
