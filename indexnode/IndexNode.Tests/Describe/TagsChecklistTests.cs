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
        Assert.Contains("no reason", Windowed.Checklist(2));
    }

    [Fact]
    public void The_tool_schema_is_the_checklist()
    {
        var p = DescribeTools.Steps.First(s => s.Step == "tags").Parameters();
        Assert.NotNull(p["properties"]!["yes"]); Assert.NotNull(p["properties"]!["no"]); Assert.Null(p["properties"]!["list"]); Assert.Null(p["properties"]!["tropes"]);
        Assert.Equal("string", (string)p["properties"]!["no"]!["items"]!["type"]!);   // T5: no rows are bare ids, no reasons
    }

    [Fact]
    public void T5_slim_answer_yes_rows_and_no_ids_fold_like_the_checklist()
    {
        var ans = JsonNode.Parse("""{"period":null,"yes":[{"id":"ceo","weight":"present","times":[],"why":"b"},{"id":"revenge","weight":"central","times":["0:10"],"why":"a"}],"no":["hidden-identity","romance"],"other":[],"wakesAs":null}""")!.AsObject();
        var (t, miss, unk) = Windowed.FromChecklist(ans, Ids);
        Assert.Equal([("revenge", "central"), ("ceo", "present")], t["tropes"]!.AsArray().Select(x => ((string)x!["id"]!, (string)x["weight"]!)).ToList());   // list order
        Assert.Empty(miss); Assert.Empty(unk);
        Assert.Equal(4, t["checklist"]!.AsArray().Count);   // tags.json keeps its shape
        Assert.False(Windowed.HasListTags(Windowed.FromChecklist(JsonNode.Parse("""{"yes":[],"no":["revenge"]}""")!.AsObject(), Ids).Tags));   // no-tags retry still sees all-no
    }

    [Fact]
    public void T5_ids_in_neither_list_are_asked_once_and_merged_still_missing_count_as_no()
    {
        var first = JsonNode.Parse("""{"yes":[{"id":"revenge","weight":"central","times":[],"why":"a"}],"no":["hidden-identity"],"other":[]}""")!.AsObject();
        var (_, miss, _) = Windowed.FromChecklist(first, Ids);
        Assert.Equal(["ceo", "romance"], miss);
        var ask = Windowed.Followup(miss);
        Assert.Contains("ceo, romance", ask); Assert.DoesNotContain("revenge", ask);
        var more = JsonNode.Parse("""{"yes":[{"id":"ceo","weight":"present","times":[],"why":"b"}],"no":[]}""")!.AsObject();
        var (t, miss2, _) = Windowed.FromChecklist(Windowed.MergeFollowup(first, more), Ids);
        Assert.Equal(["revenge", "ceo"], t["tropes"]!.AsArray().Select(x => (string)x!["id"]!));
        Assert.Equal(["romance"], miss2);   // still absent: no, named once by the run's log line
        Assert.Equal(first.ToJsonString(), Windowed.MergeFollowup(first, null).ToJsonString());   // a failed follow-up leaves the first answer
    }

    [Fact]
    public void C1_shared_text_splits_after_K_so_K_is_its_own_cached_part()
    {
        var k = "\n# K. Tag rules and trope list (used by the tags step)\n- revenge | Revenge\n" + Windowed.KEnd;
        var (head, rest) = Windowed.SplitK(k + "# H. header\n# W1\n");
        Assert.Equal(k, head); Assert.Equal("# H. header\n# W1\n", rest);
        Assert.Equal(("", "# H. x\n" + k), Windowed.SplitK("# H. x\n" + k));   // K not first: one part as before
    }
}
