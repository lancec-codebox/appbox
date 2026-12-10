using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.177 (owner 2026-12-09: each duplicate records where it was caught): dupAt / dupOf / dupFoundAt from the precheck and grouping sections.</summary>
public class DupCaughtAtTests
{
    static JsonObject Pre(string decision, string node, string? source = null) => new() { ["decision"] = decision, ["matchUpload"] = "ORIG", ["groupId"] = "g1", ["at"] = "2026-12-09T21:00:00Z", ["node"] = node, ["source"] = source };

    [Fact]
    public void A_check_server_duplicate_is_caught_at_sample()
    {
        var f = MediaRecords.Flat("precheck", Pre("duplicate", MediaRecords.CheckServerNode));
        Assert.Equal("sample", (string?)f["dupAt"]);
        Assert.Equal("ORIG", (string?)f["dupOf"]);
        Assert.Equal("2026-12-09T21:00:00Z", (string?)f["dupFoundAt"]);
    }

    [Fact]
    public void A_processing_node_subset_is_caught_at_preprocess()
    {
        var f = MediaRecords.Flat("precheck", Pre("subset", "node-7"));
        Assert.Equal("preprocess", (string?)f["dupAt"]);
        Assert.Equal("ORIG", (string?)f["dupOf"]);
    }

    [Fact]
    public void The_record_source_decides_over_the_node()
    {
        Assert.Equal("sample", (string?)MediaRecords.Flat("precheck", Pre("duplicate", "serve", "sample"))["dupAt"]);
        Assert.Equal("sample", (string?)MediaRecords.Flat("precheck", Pre("duplicate", "t4-2", "sample"))["dupAt"]);   // a node's check stage on the sample
        Assert.Equal("preprocess", (string?)MediaRecords.Flat("precheck", Pre("duplicate", "t4-2", "stored-video"))["dupAt"]);
        Assert.Equal("sample", (string?)MediaRecords.Flat("precheck", Pre("duplicate", "serve"))["dupAt"]);   // no source: the check server's node name
    }

    [Fact]
    public void A_new_verdict_writes_no_dup_fields()
    {
        var f = MediaRecords.Flat("precheck", Pre("new", MediaRecords.CheckServerNode));
        Assert.Null(f["dupAt"]); Assert.Null(f["dupOf"]); Assert.Null(f["dupFoundAt"]);
    }

    [Fact]
    public void A_group_join_is_caught_at_group_and_a_new_drama_is_not()
    {
        var j = MediaRecords.Flat("grouping", new JsonObject { ["seq"] = 3, ["at"] = "2026-12-09T22:00:00Z", ["proposal"] = new JsonObject { ["kind"] = "join", ["joinUpload"] = "ORIG" } });
        Assert.Equal("group", (string?)j["dupAt"]);
        Assert.Equal("ORIG", (string?)j["dupOf"]);
        Assert.Equal("2026-12-09T22:00:00Z", (string?)j["dupFoundAt"]);
        var n = MediaRecords.Flat("grouping", new JsonObject { ["seq"] = 4, ["at"] = "2026-12-09T22:00:00Z", ["proposal"] = new JsonObject { ["kind"] = "new" } });
        Assert.Null(n["dupAt"]);
    }
}
