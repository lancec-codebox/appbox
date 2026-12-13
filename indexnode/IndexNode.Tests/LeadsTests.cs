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
    public void Check_never_throws_on_no_answer()
    {
        var r = Leads.Check(null, []);
        Assert.Null(r["male"]);
        Assert.Empty((JsonArray)r["dropped"]!);
        Assert.Equal("", Leads.Hint(r));
    }
}
