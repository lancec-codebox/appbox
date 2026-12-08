using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>REPORT-1 "Stopped dramas" and findings 1, 6, 10: the checks that stopped dramas which were fine, and the summary shape that lost 13% of titles.</summary>
public class DescribeChecksTests
{
    static string Folder()
    {
        var d = Directory.CreateTempSubdirectory("checks").FullName;
        File.WriteAllText(Path.Combine(d, "manifest.json"), """{"v":1,"upload":"up1","youtube":{"title":"真假千金 全集","description":"双胞胎"}}""");
        File.WriteAllText(Path.Combine(d, "text.zh.txt"), "[0:00:01] 苏卿卿，你来了\n[0:00:05] 少夫人请坐\n[0:00:09] 君莫安到了\n[0:00:12] Lisa你好\n");
        return d;
    }

    static JsonObject Roster(string chars) => JsonNode.Parse($$"""{"v":{{Entry.V}},"upload":"up1","premise":{"en":"Twins swap places.","times":["0:00:01"]},"characters":[{{chars}}]}""")!.AsObject();
    static string C(int n, string zh, string en, string aliases = "") => $$"""{"id":"c{{n}}","zh":"{{zh}}","en":"{{en}}","alt":[],"aliases":[{{aliases}}],"who":"someone","times":["0:00:01"]}""";

    [Fact]
    public void A_shared_name_is_kept_and_flagged_not_an_error()   // N-K_pnqXgwY: a twin passes as 苏卿卿
    {
        var r = IndexNode.Roster.Check(Roster(C(1, "苏卿卿", "Su Qingqing") + "," + C(2, "苏念念", "Su Niannian", """{"zh":"苏卿卿","kind":"name"}""")), Folder());
        Assert.Empty(r.Errors);
        Assert.Contains(r.Notes, n => n.StartsWith("FLAG: c2") && n.Contains("苏卿卿"));
        Assert.Equal(2, ((JsonArray)r.Roster["characters"]!).Count);
    }

    [Fact]
    public void A_shared_title_is_a_warning()   // 少夫人, 王总 (DFn80yhXnFA)
    {
        var r = IndexNode.Roster.Check(Roster(C(1, "苏卿卿", "Su Qingqing", """{"zh":"少夫人","kind":"name"}""") + "," + C(2, "苏念念", "Su Niannian", """{"zh":"少夫人","kind":"name"}""")), Folder());
        Assert.Empty(r.Errors);
        Assert.Contains(r.Notes, n => n.StartsWith("WARNING: c2: title \"少夫人\"") || n.StartsWith("WARNING: c2 Su Niannian: title \"少夫人\""));
    }

    [Fact]
    public void The_same_person_twice_is_merged()   // ZSbHZQ_6Lrw: 君莫安 at c3 and c7
    {
        var r = IndexNode.Roster.Check(Roster(C(1, "君莫安", "Jun Mo'an") + "," + C(2, "苏卿卿", "Su Qingqing") + "," + C(3, "君莫安", "Jun Mo'an", """{"zh":"莫安","kind":"name"}""")), Folder());
        Assert.Empty(r.Errors);
        var chars = ((JsonArray)r.Roster["characters"]!).OfType<JsonObject>().ToList();
        Assert.Equal(2, chars.Count);
        Assert.Equal(["c1", "c2"], chars.Select(c => (string)c["id"]!));
        Assert.Contains(((JsonArray)chars[0]["aliases"]!).OfType<JsonObject>(), a => (string?)a["zh"] == "莫安");
        Assert.Contains(r.Notes, n => n.Contains("merged"));
    }

    [Theory]
    [InlineData("Lisa")]
    [InlineData("")]
    public void A_latin_or_empty_zh_is_allowed(string zh)   // Lisa, David, Oreo the dog
    {
        var r = IndexNode.Roster.Check(Roster(C(1, "苏卿卿", "Su Qingqing") + "," + C(2, zh, "Lisa")), Folder());
        Assert.Empty(r.Errors);
    }

    static string Lines(int n) => string.Join("\n", Enumerable.Range(0, n).Select(i => $"[0:{i / 60:D2}:{i % 60:D2}] line {i}"));

    static string StoryFolder(int lines)
    {
        var d = Folder(); Directory.CreateDirectory(Path.Combine(d, "story"));
        File.WriteAllText(Path.Combine(d, "cues.asr.json"), "[" + string.Join(",", Enumerable.Range(0, lines).Select(i => $$"""{"start":{{i}},"end":{{i + 0.5}},"text":"台词{{i}}"}""")) + "]");
        return d;
    }

    [Theory]
    [InlineData("""{"claims": []}""")]   // oL3rq4X0f6o, after 4-6 s
    [InlineData("""{"claims": [{"claim":"Lin Na meets Su Wan.","times":["0:00:01"]}]}""")]   // 6tOonZfTyGU: 1 claim
    public void Empty_or_near_empty_claims_are_no_answer(string reply)
    {
        var r = Story.Check(StoryFolder(60), reply);
        Assert.NotEmpty(r.Errors);
    }

    [Fact]
    public void A_claim_about_the_subtitles_is_an_error()   // "The supplied subtitle track is corrupted..."
    {
        var claims = string.Join(",", Enumerable.Range(1, 6).Select(i => $$"""{"claim":"Lin Na does thing {{i}}.","times":["0:00:0{{i}}"]}""")) + "," + """{"claim":"The supplied subtitle track is corrupted and unreadable.","times":["0:00:07"]}""";
        var r = Story.Check(StoryFolder(60), "{\"claims\":[" + claims + "]}");
        Assert.Contains(r.Errors, e => e.StartsWith("a claim about the text"));
    }

    [Fact]
    public void Enough_claims_pass()
    {
        var claims = string.Join(",", Enumerable.Range(1, 8).Select(i => $$"""{"claim":"Lin Na does thing {{i}}.","times":["0:00:0{{i}}"]}"""));
        Assert.Empty(Story.Check(StoryFolder(60), "{\"claims\":[" + claims + "]}").Errors);
    }

    const string Plot = """{"plotOutline":{"en":"One. Two. Three."}}""";

    [Fact]
    public void A_title_nested_in_the_description_is_lifted()   // -4OChd4qYIU
    {
        var r = Summary.Check(Plot, """{"description":{"en":"Ye Chuan rents rooms. Three tenants arrive.","title":{"en":"Mistaken for an Immortal, I Help Three Tenants","zh":"被误认成仙人"}},"oops":"extra"}""");
        Assert.DoesNotContain("title.en is empty", r.Errors);
        Assert.Equal("Mistaken for an Immortal, I Help Three Tenants", (string?)r.Checked["title"]?["en"]);
        Assert.Contains(r.Notes, n => n.Contains("stray key \"oops\""));
    }

    [Fact]
    public void Official_zh_name_only_as_given()   // 7811w4JKFAM 浸梨花 from pinyin, hYMg5tp8FIg 思美人
    {
        var d = Folder();
        var r = Summary.Check(Plot, """{"description":{"en":"One. Two."},"title":{"en":"T","zh":"标题"},"officialName":{"zh":"浸梨花","en":"Jin Li Hua"}}""", dir: d);
        Assert.Null(r.Checked["officialName"]);
        Assert.Contains(r.Notes, n => n.Contains("浸梨花") && n.Contains("dropped"));
        var kept = Summary.Check(Plot, """{"description":{"en":"One. Two."},"title":{"en":"T","zh":"标题"},"officialName":{"zh":"真假千金","en":"Real and Fake Heiress"}}""", dir: d);
        Assert.Equal("真假千金", (string?)kept.Checked["officialName"]?["zh"]);
    }

    [Fact]
    public void A_cast_who_line_that_tells_what_comes_later_is_noted()   // finding 6
    {
        using var s = typeof(PromptFile).Assembly.GetManifestResourceStream("prompts/cast.yaml")!;
        Assert.Contains("AS FIRST SHOWN", new StreamReader(s).ReadToEnd());
        Assert.Equal("cast-6", PromptFile.Load("cast").Version);
    }
}
