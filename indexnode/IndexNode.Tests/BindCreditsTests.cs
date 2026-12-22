using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-21 (owner): unassigned credited persons are bound to the cast row that owns the face of the identity bearing their name.</summary>
public class BindCreditsTests
{
    const string Desc = "ML：张庭睿 / Zhang Ting Rui           蓝博 / Lan Bo\n\n💕 thanks";
    const string Cast = """[{"c":"c1","character":{"en":"Jinmi"},"actor":"Wang Yun yun","actorEn":"Wang Yun yun","faces":[0,7]},{"c":"c2","character":{"en":"Xufeng"},"actor":null,"actorEn":null,"faces":[1]},{"c":"c3","character":{"en":"Runyu"},"actor":null,"faces":[]}]""";
    static JsonObject L(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void A_person_goes_to_the_row_owning_the_face_of_the_identity_with_that_name()
    {
        var links = L("""{"0":{"id":"P1","name":"Wang Yun yun"},"1":{"id":"P2","name":"Lan Bo","nameZh":"蓝博"}}""");
        var (text, ch) = BindCreditsCommand.Bind(Cast, Desc, links);
        var rows = JsonNode.Parse(text)!.AsArray();
        Assert.Equal("蓝博", (string?)rows[1]!["actor"]); Assert.Equal("Lan Bo", (string?)rows[1]!["actorEn"]);
        Assert.Null((string?)rows[2]!["actor"]); Assert.Equal("Wang Yun yun", (string?)rows[0]!["actor"]);
        Assert.Contains(ch, c => c.Contains("Xufeng") && c.Contains("蓝博"));   // Zhang Ting Rui has no identity here: stays unassigned
    }

    [Fact]
    public void Names_match_folded_across_script_and_spacing_and_through_the_identitys_aliases()
    {
        Assert.Equal(BindCreditsCommand.FoldName("刘诗诗"), BindCreditsCommand.FoldName("劉詩詩")); Assert.Equal(BindCreditsCommand.FoldName("Lan  Bo"), BindCreditsCommand.FoldName("lan-bo"));
        var links = L("""{"1":{"id":"P2"}}""");
        var (text, _) = BindCreditsCommand.Bind(Cast, Desc, links, id => id == "P2" ? ["LAN BO", "兰博"] : []);
        Assert.Equal("蓝博", (string?)JsonNode.Parse(text)!.AsArray()[1]!["actor"]);
    }

    [Fact]
    public void No_matching_identity_or_two_rows_or_an_assigned_row_leaves_everything_as_it_is()
    {
        var other = L("""{"1":{"id":"P9","name":"Someone Else"}}""");
        Assert.Equal(Cast, BindCreditsCommand.Bind(Cast, Desc, other).Text);
        Assert.Equal(Cast, BindCreditsCommand.Bind(Cast, Desc, null).Text);
        var two = """[{"c":"c1","actor":null,"faces":[1]},{"c":"c2","actor":null,"faces":[2]}]""";
        var (t2, ch2) = BindCreditsCommand.Bind(two, Desc, L("""{"1":{"id":"P2","name":"Lan Bo"},"2":{"id":"P2","name":"Lan Bo"}}"""));
        Assert.Equal(two, t2); Assert.Contains(ch2, c => c.Contains("2 cast rows"));
        var done = """[{"c":"c1","actor":"蓝博","actorEn":"Lan Bo","faces":[1]}]""";
        Assert.Equal(done, BindCreditsCommand.Bind(done, Desc, L("""{"1":{"id":"P2","name":"Lan Bo"}}""")).Text);
    }

    [Fact]
    public void A_rerun_changes_nothing()
    {
        var links = L("""{"1":{"id":"P2","name":"Lan Bo"}}""");
        var (t1, _) = BindCreditsCommand.Bind(Cast, Desc, links);
        Assert.Equal(t1, BindCreditsCommand.Bind(t1, Desc, links).Text);
    }
}
