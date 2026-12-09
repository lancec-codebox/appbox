using System.Text.Json.Nodes;
using IndexNode;
using Xunit;

namespace IndexNode.Tests;

/// <summary>T4: the checklist is the tags form; skipped rows count as no, ids outside the list are dropped, the no-tags check still sees an all-no answer.</summary>
public class TagsChecklistTests
{
    static readonly string[] Ids = ["revenge", "hidden-identity", "ceo", "romance"];

    [Fact]
    public void Yes_rows_become_tropes_in_list_order()
    {
        var ans = JsonNode.Parse("""{"period":null,"list":[{"id":"revenge","yes":true,"weight":"central","times":["0:10"],"why":"a"},{"id":"hidden-identity","yes":false,"weight":null,"times":[],"why":null},{"id":"ceo","yes":true,"weight":null,"times":[],"why":"b"},{"id":"romance","yes":false,"weight":null,"times":[],"why":null}],"other":[],"wakesAs":null}""")!.AsObject();
        var (t, miss, unk) = Windowed.FromChecklist(ans, Ids);
        var tr = t["tropes"]!.AsArray().Select(x => ((string)x!["id"]!, (string)x["weight"]!)).ToList();
        Assert.Equal([("revenge", "central"), ("ceo", "present")], tr);
        Assert.Empty(miss); Assert.Empty(unk); Assert.True(Windowed.HasListTags(t));
        Assert.Equal(4, t["checklist"]!.AsArray().Count);
    }

    [Fact]
    public void Skipped_rows_are_no_and_named_unknown_ids_dropped()
    {
        var ans = JsonNode.Parse("""{"list":[{"id":"revenge","yes":true,"weight":"present","times":[],"why":"a"},{"id":"made-up","yes":true,"weight":"central","times":[],"why":"x"}],"other":[]}""")!.AsObject();
        var (t, miss, unk) = Windowed.FromChecklist(ans, Ids);
        Assert.Equal(["revenge"], t["tropes"]!.AsArray().Select(x => (string)x!["id"]!));
        Assert.Equal(["hidden-identity", "ceo", "romance"], miss);
        Assert.Equal(["made-up"], unk);
    }

    [Fact]
    public void All_no_is_no_tags_for_the_check()
    {
        var ans = JsonNode.Parse("""{"list":[{"id":"revenge","yes":false,"weight":null,"times":[],"why":null}]}""")!.AsObject();
        Assert.False(Windowed.HasListTags(Windowed.FromChecklist(ans, Ids).Tags));
    }

    [Fact]
    public void Ids_come_from_K_and_the_instruction_asks_for_all()
    {
        var k = "# K. Tag rules\n- revenge | Revenge\n- ceo | CEO\n- revenge | again\n";
        Assert.Equal(["revenge", "ceo"], Windowed.TagIds(k));
        Assert.Contains("all 2 of them", Windowed.Checklist(2));
    }

    [Fact]
    public void The_tool_schema_is_the_checklist()
    {
        var p = DescribeTools.Steps.First(s => s.Step == "tags").Parameters();
        Assert.NotNull(p["properties"]!["list"]); Assert.Null(p["properties"]!["tropes"]);
    }
}
