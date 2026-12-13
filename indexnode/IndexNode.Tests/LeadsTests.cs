using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

public class LeadsTests
{
    static Entry.Comment C(string id, string text, string parent = "root") => new(id, parent, text);

    [Fact]
    public void Pack_dedupes_nests_replies_and_caps()
    {
        var cs = new List<Entry.Comment> { C("a", "Zhao Lusi plays the female lead"), C("b", "zhao lusi plays the female lead"), C("c", "agree!", "a"), C("d", new string('x', 5000)) };
        var p = Leads.Pack(cs);
        Assert.Equal(3, p.Unique);
        Assert.Contains("  [c] agree!", p.Text);
        Assert.DoesNotContain("[b]", p.Text);
        Assert.True(p.Text.Split('\n').First(l => l.StartsWith("[d]")).Length < 700);
        var small = Leads.Pack(cs, 60);
        Assert.True(small.Truncated);
        Assert.True(small.Characters <= 60);
    }

    [Fact]
    public void Check_keeps_cited_names_and_drops_the_rest_as_problems()
    {
        var cs = new List<Entry.Comment> { C("1", "Male lead is Xiao Zhan (肖战)"), C("2", "she was great in Other Drama") };
        var ans = JsonNode.Parse("""{"male":{"name":"xiao zhan","comments":["1"]},"female":{"name":"Zhao Lusi","comments":["2"]},"others":[{"role":"villain","name":"Nobody","comments":[]}]}""") as JsonObject;
        var r = Leads.Check(ans, cs);
        Assert.Equal("xiao zhan", (string?)r["male"]!["name"]);
        Assert.Null(r["female"]);
        Assert.Equal(2, ((JsonArray)r["dropped"]!).Count);
        Assert.Equal(2, Leads.ProblemRows(r).Count());
    }

    [Fact]
    public void Check_folds_traditional_and_simplified_the_same()
    {
        var cs = new List<Entry.Comment> { C("1", "男主：希尔力♥ 女主：张紫琳♥ 男二：翟兆星") };
        var ans = JsonNode.Parse("""{"female":{"name":"張紫琳","comments":["1"]},"others":[{"role":"second lead","name":"翟兆星","comments":["1"]}]}""") as JsonObject;
        var r = Leads.Check(ans, cs);
        Assert.Equal("張紫琳", (string?)r["female"]!["name"]);
        Assert.Single((JsonArray)r["others"]!);
        Assert.Empty((JsonArray)r["dropped"]!);
    }

    [Fact]
    public void Check_compares_romanised_names_without_spaces_hyphens_or_apostrophes()
    {
        var cs = new List<Entry.Comment> { C("1", "Female lead is Song Yi Fan"), C("2", "ML: Ou-Yang Zi'an") };
        var ans = JsonNode.Parse("""{"female":{"name":"Song Yifan","comments":["1"]},"male":{"name":"Ouyang Zian","comments":["2"]}}""") as JsonObject;
        var r = Leads.Check(ans, cs);
        Assert.Equal("Song Yifan", (string?)r["female"]!["name"]);
        Assert.Equal("Ouyang Zian", (string?)r["male"]!["name"]);
        Assert.Empty((JsonArray)r["dropped"]!);
    }

    [Fact]
    public void Check_recites_a_name_whose_cited_id_was_not_shown_and_does_not_drop_it()
    {
        var cs = new List<Entry.Comment> { C("real1", "Male lead is Xiao Zhan"), C("real2", "other chatter") };
        var ans = JsonNode.Parse("""{"male":{"name":"Xiao Zhan","comments":["real1NUB4AABAg"]},"female":{"name":"Nobody Here","comments":["zzz"]}}""") as JsonObject;
        var r = Leads.Check(ans, cs, ["real1", "real2"]);
        Assert.Equal("real1", (string?)r["male"]!["comments"]![0]);
        Assert.Equal(1, ((JsonArray)r["recited"]!).Count);
        Assert.Equal("check:lead-recited", Leads.RecitedRows(r).Single()["kind"]?.ToString() ?? "check:lead-recited");
        Assert.Null(r["female"]);
        Assert.Equal(1, ((JsonArray)r["dropped"]!).Count);
    }

    [Fact]
    public void Check_still_drops_alternate_spellings_that_are_in_no_comment()
    {
        var cs = new List<Entry.Comment> { C("1", "ML is Yang Mei Mei") };
        var ans = JsonNode.Parse("""{"female":{"name":"Yang Mei Mei","other":"杨伊璐","comments":["1"]}}""") as JsonObject;
        var r = Leads.Check(ans, cs);
        Assert.Null(r["female"]!["other"]);
        Assert.Single((JsonArray)r["dropped"]!);
    }

    [Fact]
    public void CharacterOf_matches_pinyin_and_chinese_character_names()
    {
        string[] chars = ["Gu Chen", "顾辰", "Lin Feng"];
        Assert.Equal("Gu Chen", Leads.CharacterOf("Gu Chen", chars));
        Assert.Equal("Gu Chen", Leads.CharacterOf("guchen", chars));
        Assert.Equal("Lin Feng", Leads.CharacterOf("Lin-Feng", chars));
        Assert.Equal("顾辰", Leads.CharacterOf("顧辰", chars));            // traditional form of a simplified character name
        Assert.Null(Leads.CharacterOf("顾辰哥", chars));                    // 0.13.199: a two-character name is equality only
        Assert.Null(Leads.CharacterOf("Gu Chenxi", chars));              // a different person: not whole words
        Assert.Null(Leads.CharacterOf("Liang Wen Jing", ["Wen Jing"]));  // shared given name: kept as an actor
        Assert.Null(Leads.CharacterOf("梁文静", ["文静"]));
        Assert.Equal("Gu Chen Yi", Leads.CharacterOf("Gu Chen Yi", ["Gu Chen Yi"]));
        Assert.Equal("顾晨逸", Leads.CharacterOf("顾晨逸", ["顾晨逸"]));
        Assert.Equal("顾晨逸", Leads.CharacterOf("顧晨逸", ["顾晨逸"]));     // t2s equality
        Assert.Equal("Gu Chen Yi", Leads.CharacterOf("Gu Chen Yi Hao", ["Gu Chen Yi"]));   // a full 3-word name stands inside
        Assert.Equal("顾晨逸", Leads.CharacterOf("顾晨逸哥", ["顾晨逸"]));    // a full 3-character name stands inside
        Assert.Null(Leads.CharacterOf("Gu Chen Yin", ["Gu Chen Yi"]));
        Assert.Null(Leads.CharacterOf("Liu Yuhang", chars));
        Assert.Null(Leads.CharacterOf("刘宇航", chars));
        Assert.StartsWith("the title", Leads.CharacterOf("Xu Mingyue", [], "Xu Mingyue Returns"));
        Assert.Null(Leads.CharacterOf("黄天崎", [], "新剧全集| 摄政王冷血无情 #黄天崎 #刘蓝鸽 #短剧"));   // hashtags in a title are actors
        Assert.NotNull(Leads.CharacterOf("摄政王", [], "新剧全集| 摄政王冷血无情 #黄天崎"));
    }

    [Fact]
    public void Check_drops_an_actor_that_is_a_character_and_keeps_the_pair_field()
    {
        var cs = new List<Entry.Comment> { C("1", "ML: Liu Yuhang as Gu Chen"), C("2", "Lin Feng is so cold"), C("3", "女主：苏念 饰 林晚") };
        var ans = JsonNode.Parse("""{"male":{"name":"Liu Yuhang","character":"Gu Chen","comments":["1"]},"female":{"name":"Lin Feng","comments":["2"]},"others":[{"role":"villain","name":"林晚","comments":["3"]}]}""") as JsonObject;
        var r = Leads.Check(ans, cs, null, ["林晚", "Lin Feng"]);
        Assert.Equal("Liu Yuhang", (string?)r["male"]!["name"]);
        Assert.Equal("Gu Chen", (string?)r["male"]!["character"]);
        Assert.Null(r["female"]);                                         // Lin Feng is a roster character
        Assert.Empty((JsonArray)r["others"]!);
        Assert.Equal(2, ((JsonArray)r["dropped"]!).Count);
        Assert.All(Leads.ProblemRows(r), p => Assert.Contains("lead-is-character", p.ToJsonString()));
    }

    [Fact]
    public void Check_drops_a_lead_actor_that_is_in_the_title_or_the_roster()
    {
        var cs = new List<Entry.Comment> { C("1", "FL is Lin Feng, ML is Zhou Yue") };
        var ans = JsonNode.Parse("""{"male":{"name":"Zhou Yue","comments":["1"]},"female":{"name":"Lin Feng","comments":["1"]}}""") as JsonObject;
        var r = Leads.Check(ans, cs, null, ["Lin Feng"], "Zhou Yue's Revenge");
        Assert.Null(r["male"]);   // the title names Zhou Yue
        Assert.Null(r["female"]); // the roster has Lin Feng as a character
        Assert.Equal(2, ((JsonArray)r["dropped"]!).Count);
    }

    [Fact]
    public void Check_never_throws_on_no_answer()
    {
        var r = Leads.Check(null, []);
        Assert.Null(r["male"]);
        Assert.Empty((JsonArray)r["dropped"]!);
        Assert.Equal("", Leads.Hint(r));
    }
}
