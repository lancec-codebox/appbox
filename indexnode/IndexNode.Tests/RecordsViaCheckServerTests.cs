using System.Text.Json.Nodes;
namespace IndexNode.Tests;

/// <summary>2026-12-10: a runner with no table key writes its records through the check server's POST /v1/records.</summary>
public class RecordsViaCheckServerTests
{
    static readonly Paths P = new("index/");
    const string Token = "tok";

    sealed class Srv : IAsyncDisposable
    {
        public Microsoft.AspNetCore.Builder.WebApplication App = null!; public string Url = ""; public FakeMediaTable Table = new(); public FakeStore Store = new();
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    static async Task<Srv> Start(bool table = true)
    {
        var s = new Srv(); if (table) MediaTables.Attach(s.Store, s.Table);
        var http = new HttpClient(); var cfg = new NodeConfig(); var tools = new Tools(http, cfg);
        var cache = new SearchIndexCache(Path.Combine(Path.GetTempPath(), "rv-" + Guid.NewGuid().ToString("N")[..8]), TimeSpan.FromMinutes(5));
        var server = new PreCheckServer(new PreCheckAnalyzer(tools, cfg, http, s.Store, P, cache), cache, s.Store, P, new BlockCache(1 << 20), new PreCheckSettings(), 2, "t") { Tools = tools, Token = Token };
        s.App = server.Build("http://127.0.0.1:0"); await s.App.StartAsync(); s.Url = s.App.Urls.First().Replace("[::]", "127.0.0.1");
        return s;
    }

    [Theory]   // MediaRecords.CaughtBy: the inline check's record carries node precheck-service, the node's own check stage source "sample"; processing's stored-video stays preprocess
    [InlineData("{\"decision\":\"duplicate\",\"matchUpload\":\"m1\",\"at\":\"2026-12-10T09:00:01Z\",\"node\":\"precheck-service\"}", "sample")]
    [InlineData("{\"decision\":\"duplicate\",\"matchUpload\":\"m1\",\"at\":\"2026-12-10T09:00:01Z\",\"node\":\"dl-1\",\"source\":\"sample\"}", "sample")]
    [InlineData("{\"decision\":\"subset\",\"matchUpload\":\"m1\",\"at\":\"2026-12-10T09:00:01Z\",\"node\":\"t4-1\",\"source\":\"stored-video\"}", "preprocess")]
    public async Task A_runner_sample_duplicate_keeps_its_dupAt_through_the_endpoint(string precheck, string dupAt)
    {
        await using var s = await Start();
        var node = new FakeStore(); MediaTables.Attach(node, new CheckServerMediaTable(new HttpClient(), s.Url, Token, "dl-1"));
        await InlineCheckClient.RecordAsync(node, P, "vidD123", JsonNode.Parse(precheck)!.AsObject(), default);
        var row = (await s.Table.GetAsync("upload", "vidD123", null, default))!.Props;
        Assert.Equal(dupAt, (string?)row[MediaRecords.DupAt]); Assert.Equal("m1", (string?)row[MediaRecords.DupOf]);
    }
    [Fact]
    public async Task A_runner_video_json_write_reaches_the_row_with_the_same_props_a_table_node_writes()
    {
        await using var s = await Start();
        var node = new FakeStore(); var w = new CheckServerMediaTable(new HttpClient(), s.Url, Token, "dl-test-1"); MediaTables.Attach(node, w);
        await VideoJson.UpdateAsync(node, P, "vidA123", r => { r["youtube"] = new JsonObject { ["title"] = "T", ["channel"] = "C", ["durationSeconds"] = 61, ["language"] = "ko" }; r["download"] = new JsonObject { ["ok"] = true }; }, default);

        // the same document written by a node holding the table directly
        var direct = new FakeMediaTable(); var dnode = new FakeStore(); MediaTables.Attach(dnode, direct);
        await VideoJson.UpdateAsync(dnode, P, "vidA123", r => { r["youtube"] = new JsonObject { ["title"] = "T", ["channel"] = "C", ["durationSeconds"] = 61, ["language"] = "ko" }; r["download"] = new JsonObject { ["ok"] = true }; }, default);

        var got = (await s.Table.GetAsync("upload", "vidA123", null, default))!.Props; var want = (await direct.GetAsync("upload", "vidA123", null, default))!.Props;
        Assert.Equal(want.ToJsonString(), got.ToJsonString());
        Assert.Equal("T", (string?)got["title"]); Assert.Equal("ko", (string?)got["speechLanguage"]); Assert.Equal(1L, (long)got["docRev"]!);
        Assert.Equal(1, w.Calls); Assert.Equal(1, s.Table.InsertOrMerges);
        Assert.NotNull(await node.GetAsync(VideoJson.Name(P, "vidA123"), default));   // the blob stays the runner's
    }

    [Fact]
    public async Task Stage_marks_go_through_too_and_a_repeat_or_an_older_docRev_changes_nothing()
    {
        await using var s = await Start();
        var node = new FakeStore(); var w = new CheckServerMediaTable(new HttpClient(), s.Url, Token, "n"); MediaTables.Attach(node, w);
        await StageMarks.DoneAsync(w, "sample", "vidB123", 3, "full", "n", 1, DateTimeOffset.Parse("2026-12-10T08:00:00Z"), default);
        Assert.Equal("done", (string?)(await s.Table.GetAsync("stage-sample", "vidB123", null, default))!.Props["run_s"]);
        Assert.Contains("\"v\":3", (string?)(await s.Table.GetAsync("upload", "vidB123", null, default))!.Props["sample"]);

        await VideoJson.UpdateAsync(node, P, "vidB123", r => r["youtube"] = new JsonObject { ["title"] = "one" }, default);
        await VideoJson.UpdateAsync(node, P, "vidB123", r => r["youtube"] = new JsonObject { ["title"] = "two" }, default);
        var before = (await s.Table.GetAsync("upload", "vidB123", null, default))!.Props.ToJsonString();
        // a late retry of rev 1 is skipped; the same rev-2 record again writes the same values
        var stale = new JsonObject { ["records"] = new JsonArray(new JsonObject { ["id"] = "vidB123", ["docRev"] = 1, ["sections"] = new JsonObject { ["youtube"] = new JsonObject { ["title"] = "one" } } }) };
        using var http = new HttpClient(); using var req = new HttpRequestMessage(HttpMethod.Post, s.Url + "/v1/records") { Content = new StringContent(stale.ToJsonString(), System.Text.Encoding.UTF8, "application/json") }; req.Headers.Authorization = new("Bearer", Token);
        using var res = await http.SendAsync(req); var j = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        Assert.Equal(1, (int)j["skipped"]!);
        await w.InsertOrMergeAsync("upload", "vidB123", MediaRecords.Props(new JsonObject { ["youtube"] = new JsonObject { ["title"] = "two" } }, ["youtube"]).Also(p => p["docRev"] = 2), default);
        Assert.Equal(before, (await s.Table.GetAsync("upload", "vidB123", null, default))!.Props.ToJsonString());
        Assert.Equal("two", (string?)(await s.Table.GetAsync("upload", "vidB123", null, default))!.Props["title"]);
    }

    [Fact]
    public async Task The_endpoint_refuses_a_bad_token_other_partitions_and_section_props_and_writes_nothing()
    {
        await using var s = await Start();
        async Task<int> Post(string body, string? tok = Token)
        {
            using var http = new HttpClient(); using var req = new HttpRequestMessage(HttpMethod.Post, s.Url + "/v1/records") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            if (tok != null) req.Headers.Authorization = new("Bearer", tok); using var res = await http.SendAsync(req); return (int)res.StatusCode;
        }
        Assert.Equal(401, await Post("""{"records":[{"id":"vidC123","fields":{"a":1}}]}""", "nope"));
        Assert.Equal(400, await Post("""{"records":[{"id":"vidC123","partition":"source","fields":{"a":1}}]}"""));
        Assert.Equal(400, await Post("""{"records":[{"id":"vidC123","fields":{"a":1}},{"id":"vidC124","fields":{"s_youtube":"{}"}}]}"""));   // one bad record: none written
        Assert.Equal(0, s.Table.Requests);
        Assert.Equal(200, await Post("""{"records":[{"id":"vidC123","fields":{"unavailableAt":"2026-12-10T00:00:00Z","unavailableBy":"download"}}]}"""));
        Assert.Equal("download", (string?)(await s.Table.GetAsync("upload", "vidC123", null, default))!.Props["unavailableBy"]);
    }

    [Fact]
    public async Task A_serve_without_a_table_answers_503_and_the_runner_write_fails_loudly()
    {
        await using var s = await Start(table: false);
        var node = new FakeStore(); var w = new CheckServerMediaTable(new HttpClient(), s.Url, Token, "n"); MediaTables.Attach(node, w);
        await Assert.ThrowsAsync<IOException>(() => w.MergeAsync("upload", "vidD123", new JsonObject { ["a"] = 1 }, default));
    }

    [Fact]
    public async Task A_sample_step_costs_the_same_table_writes_as_a_key_holder_in_three_calls()
    {
        await using var s = await Start();
        var node = new FakeStore(); var w = new CheckServerMediaTable(new HttpClient(), s.Url, Token, "dl-proof-1"); MediaTables.Attach(node, w);
        var direct = new FakeMediaTable(); var dnode = new FakeStore(); MediaTables.Attach(dnode, direct);
        foreach (var (st, tb) in new (FakeStore, IMediaTable)[] { (node, w), (dnode, direct) })
        {   // the sample step of a runner: start mark, the video.json update (youtube + the inline check's precheck), done mark
            await StageMarks.RunAsync(tb, "sample", "vidP123", "running", 3, "full", "n", 1, DateTimeOffset.Parse("2026-12-10T09:00:00Z"), default);
            await VideoJson.UpdateAsync(st, P, "vidP123", r => { r["youtube"] = new JsonObject { ["title"] = "T", ["language"] = "ko" }; r["precheck"] = new JsonObject { ["decision"] = "duplicate", ["at"] = "2026-12-10T09:00:01Z" }; }, default);
            await StageMarks.DoneAsync(tb, "sample", "vidP123", 3, "full", "n", 1, DateTimeOffset.Parse("2026-12-10T09:00:02Z"), default);
        }
        Console.WriteLine($"PROOF endpoint calls={w.Calls} served table requests={s.Table.Requests} (reads={s.Table.Gets}, writes={s.Table.InsertOrMerges + s.Table.Merges}); key holder table requests={direct.Requests}");
        Assert.Equal(4, w.Calls);   // start, update, done (stage row), done (upload row)
        Assert.Equal(direct.InsertOrMerges + direct.Merges, s.Table.InsertOrMerges + s.Table.Merges);
        Assert.Equal(1, s.Table.Gets);   // the docRev check of the one docRev write
        foreach (var p in new[] { "upload", "stage-sample" }) Assert.Equal((await direct.GetAsync(p, "vidP123", null, default))!.Props.ToJsonString(), (await s.Table.GetAsync(p, "vidP123", null, default))!.Props.ToJsonString());
    }
    [Fact]
    public void Readers_never_get_the_write_only_table()
    {
        var node = new FakeStore(); MediaTables.Attach(node, new CheckServerMediaTable(new HttpClient(), "http://127.0.0.1:1", Token, "n")); MediaTables.SetReads(node, true);
        Assert.Null(MediaTables.ForRead(node)); Assert.NotNull(MediaTables.For(node));
    }
}

static class JsonObjectExt { public static JsonObject Also(this JsonObject o, Action<JsonObject> f) { f(o); return o; } }
