using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.113: the check service puts each check's decision into the upload's media table row (the sample node that asked writes only video.json).</summary>
public class CheckRowTests
{
    [Fact]
    public async Task A_check_merges_its_decision_what_it_matched_and_when_into_the_row_with_no_read()
    {
        var s = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(s, t);
        var rec = new JsonObject { ["decision"] = "duplicate", ["matchUpload"] = "m1", ["groupId"] = "g-1", ["at"] = "2026-11-29T20:00:00Z", ["frames"] = 60 };
        await PreCheckServer.RecordRowAsync(s, "u1", rec, default);
        var row = await t.GetAsync(MediaTables.Upload, "u1", null, default);
        Assert.NotNull(row);
        Assert.Equal(("duplicate", "m1", "g-1", "2026-11-29T20:00:00Z"), (row!.Str("checkDecision"), row.Str("checkMatch"), row.Str("checkGroup"), row.Str("checkAt")));
        Assert.Equal("duplicate", row.Section("s_precheck")?["decision"]?.ToString() ?? JsonNode.Parse(row.Str("s_precheck")!)!["decision"]!.ToString());
        Assert.Equal(1, t.Merges); Assert.Equal(1, t.Gets);   // the one Merge, and this test's own read
    }

    [Fact]
    public async Task Without_a_table_the_check_writes_nothing_and_does_not_fail()
    {
        var s = new FakeStore();
        await PreCheckServer.RecordRowAsync(s, "u1", new JsonObject { ["decision"] = "new" }, default);
        Assert.Empty(s.Blobs);
    }
}
