using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

public class RepairRecordTests
{
    [Fact] public void AddProblem_appends_a_repaired_row_and_keeps_the_stored_ones()
    {
        var s = RepairRecord.AddProblem("{\"found\":2,\"repaired\":1,\"standing\":1,\"open\":0,\"problems\":[{\"source\":\"critic\",\"status\":\"standing\"}]}", "repair:faces", "faces", "cast.face", "Fu: faces [3] -> [5] (why)");
        var o = JsonNode.Parse(s)!.AsObject(); var rows = o["problems"]!.AsArray();
        Assert.Equal(2, rows.Count); Assert.Equal("critic", (string?)rows[0]!["source"]);
        Assert.Equal("repair:faces", (string?)rows[1]!["source"]); Assert.Equal("repaired", (string?)rows[1]!["status"]); Assert.Contains("why", (string?)rows[1]!["what"]);
        Assert.Equal(3, (int)o["found"]!); Assert.Equal(2, (int)o["repaired"]!); Assert.Null(rows[1]!["allow"]);
    }

    [Fact] public void AddProblem_starts_a_record_when_there_is_none()
    {
        var o = JsonNode.Parse(RepairRecord.AddProblem(null, "repair:pictures", "cover", "cover", "re-cut"))!.AsObject();
        Assert.Equal(1, o["problems"]!.AsArray().Count); Assert.Equal(1, (int)o["found"]!); Assert.Equal(0, (int)o["open"]!);
    }
}
