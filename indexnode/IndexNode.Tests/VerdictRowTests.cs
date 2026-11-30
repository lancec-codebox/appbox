using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.115 (owner 2026-11-30: verdicts in the table): the ai section's verdict becomes query fields of the upload row, and `media reflat` fills them in on rows written before.</summary>
public class VerdictRowTests
{
    [Fact]
    public void The_ai_section_owns_the_verdict_fields()
    {
        var f = MediaRecords.Flat("ai", new JsonObject { ["flag"] = true, ["score"] = 0.7, ["verdict"] = "ai", ["verdictBy"] = "ai-review:sonnet", ["verdictAt"] = "2026-11-30T21:00:00Z" });
        Assert.Equal(("ai", "ai-review:sonnet", "2026-11-30T21:00:00Z"), ((string?)f["aiVerdict"], (string?)f["aiVerdictBy"], (string?)f["aiVerdictAt"]));
        Assert.Null(MediaRecords.Flat("ai", new JsonObject { ["flag"] = false })["aiVerdict"]);   // no verdict: no field (a merge never erases one)
    }

    [Fact]
    public async Task Reflat_writes_only_the_rows_and_fields_that_differ()
    {
        var t = new FakeMediaTable();
        await t.InsertOrMergeAsync("upload", "v1", new JsonObject { ["s_ai"] = """{"flag":true,"score":0.7,"verdict":"real","verdictBy":"app:lance-phone","verdictAt":"2026-11-29T10:00:00Z"}""", ["aiFlag"] = true, ["aiScore"] = 0.7, ["title"] = "keep" }, default);
        await t.InsertOrMergeAsync("upload", "v2", new JsonObject { ["s_ai"] = """{"flag":true,"score":0.6}""", ["aiFlag"] = true, ["aiScore"] = 0.6 }, default);
        await t.InsertOrMergeAsync("upload", "v3", new JsonObject { ["title"] = "no ai section" }, default);
        await t.InsertOrMergeAsync("selftest-x", "v4", new JsonObject { ["s_ai"] = """{"verdict":"ai"}""" }, default);
        var (rows, changes, batches) = await MediaCommand.ReflatRunAsync(t, "ai", MediaRecords.FlatNames["ai"], false, default);
        Assert.Equal(3, rows);   // the upload partition only
        Assert.Equal("v1", Assert.Single(changes).Id);
        Assert.Equal(["aiVerdict", "aiVerdictAt", "aiVerdictBy"], changes[0].Props.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(1, batches);
        var v1 = t.Props("upload", "v1")!;
        Assert.Equal(("real", "app:lance-phone", "keep"), ((string?)v1["aiVerdict"], (string?)v1["aiVerdictBy"], (string?)v1["title"]));
        var again = await MediaCommand.ReflatRunAsync(t, "ai", MediaRecords.FlatNames["ai"], false, default);
        Assert.Empty(again.Changes); Assert.Equal(0, again.Batches);   // idempotent
    }

    [Fact]
    public async Task A_verdict_set_through_video_json_lands_in_the_row_with_its_query_fields()
    {
        var s = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(s, t); var p = new Paths("index/");
        await VideoJson.UpdateAsync(s, p, "u1", root => root["ai"] = new JsonObject { ["flag"] = true, ["score"] = 0.66 }, default);
        await VideoJson.UpdateAsync(s, p, "u1", root => { var ai = (JsonObject)root["ai"]!; ai["verdict"] = "ai"; ai["verdictBy"] = "ai-review:deepseek+haiku"; ai["verdictAt"] = "2026-11-30T21:00:00Z"; }, default);
        var row = t.Props("upload", "u1")!;
        Assert.Equal(("ai", "ai-review:deepseek+haiku"), ((string?)row["aiVerdict"], (string?)row["aiVerdictBy"]));
        Assert.Equal("ai", (string?)JsonNode.Parse((string)row["s_ai"]!)!["verdict"]);
    }
}
