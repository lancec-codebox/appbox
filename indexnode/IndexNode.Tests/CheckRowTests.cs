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
    public async Task A_check_also_puts_the_youtube_section_of_video_json_into_the_row()
    {   // 0.13.141 (owner 2026-12-03): the runner's sample wrote the youtube metadata into video.json only; a duplicate never got it into the table
        var s = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(s, t); var paths = new Paths("index/");
        await VideoJson.UpdateAsync(s, paths, "u2", root => root["youtube"] = new JsonObject { ["title"] = "A drama", ["channel"] = "Chan", ["channelId"] = "UCx", ["durationSeconds"] = 5400 }, default);
        MediaTables.Attach(s, t = new FakeMediaTable());   // a fresh table: only the check writes it
        await PreCheckServer.RecordRowAsync(s, "u2", new JsonObject { ["decision"] = "duplicate", ["at"] = "2026-12-03T20:00:00Z" }, default, paths);
        var row = (await t.GetAsync(MediaTables.Upload, "u2", null, default))!;
        Assert.Equal(("duplicate", "A drama", "Chan", "UCx"), (row.Str("checkDecision"), row.Str("title"), row.Str("channel"), row.Str("channelId")));
        Assert.NotNull(row.Str("s_youtube")); Assert.Equal(1, t.Merges);
        await PreCheckServer.RecordRowAsync(s, "u3", new JsonObject { ["decision"] = "new" }, default, paths);   // no video.json: the record alone, no failure
        Assert.Equal("new", (await t.GetAsync(MediaTables.Upload, "u3", null, default))!.Str("checkDecision"));
    }

    [Fact]
    public async Task Without_a_table_the_check_writes_nothing_and_does_not_fail()
    {
        var s = new FakeStore();
        await PreCheckServer.RecordRowAsync(s, "u1", new JsonObject { ["decision"] = "new" }, default);
        Assert.Empty(s.Blobs);
    }
}
