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
        Assert.Contains("label the o cues", p0); Assert.Contains("[\"c2\",\"o4\",\"o9\"]", p0);   // burned-in text is there: its cues are labelled
        File.Delete(Path.Combine(d, "cues.ocr.json")); Chunks.Build(d);
        Assert.Contains("label the a cues", File.ReadAllText(Path.Combine(d, Chunks.Folder, "00.prompt.md")));   // speech recognition only
    }

    [Fact]
    public void Speaker_runs_become_labelled_cues_and_the_check_reports_what_is_off()
    {
        var d = Folder(); Chunks.Build(d);
        var reply = """
            {"v":1,"piece":0,"runs":[["c1","o1","o1"],["c2","o2","o3"],["c9","o5","o5"]],
             "claims":[{"claim":"Fu Lingsheng begs Chu Ruoxue to stay","cues":["o2","zz9"]}]}
            """;
        var r = Chunks.Check(d, 0, reply);
        Assert.Empty(r.Errors);
        var lines = ((JsonArray)r.Checked["lines"]!).OfType<JsonObject>().ToList();
        Assert.Equal([("o1", "c1"), ("o2", "c2"), ("o3", "c2")], lines.Select(l => ((string)l["id"]!, (string)l["speaker"]!)));
        Assert.Equal(["o4"], ((JsonArray)r.Checked["notSpeech"]!).Select(x => (string)x!));   // 未完待续: in no run
        var stats = r.Checked["stats"]!;
        Assert.Equal(["a3"], ((JsonArray)stats["uncoveredSpeech"]!).Select(x => (string)x!));   // 啦啦啦 falls on no labelled cue
        Assert.Equal((2, 4.0), ((int)stats["speakers"]!["c2"]!["lines"]!, (double)stats["speakers"]!["c2"]!["seconds"]!));
        Assert.Contains(r.Notes, x => x.Contains("o5-o5: not o cues of this piece")); Assert.Contains(r.Notes, x => x.Contains("zz9"));
        Assert.Equal(["0:00:10"], ((JsonArray)r.Checked["claims"]![0]!["times"]!).Select(x => (string)x!));
        Assert.Contains("Fu Lingsheng", r.Readable); Assert.Contains("| 若雪，你别走 | Chloe, don't go", r.Readable); Assert.Contains("o4    --", r.Readable); Assert.Contains("f3,7", r.Readable);
    }
}
