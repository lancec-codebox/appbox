using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.164: Mark AI from the phone: searchExcluded on the drama's rows of the videos table (one merge each), its undo, the set loaded by one filtered query per index version,
/// and excluded uploads leaving the scene scans and the export (not check/precheck).</summary>
[Collection("console")]
public class MarkAiTests
{
    static readonly Paths P = new("index/");
    const string Token = "serve-tok";
    const string A0 = "mkai0000ab0", A1 = "mkai0000ab1", B0 = "mkai0000ab2";

    static Catalog Cat(params (string Id, string? Group)[] ups) => new() { Version = 1, Uploads = ups.Select(u => new CatalogUpload(u.Id, 60, "t", "c", "zh", false, null, u.Group, false, false, 0, "processed")).ToList() };

    [Fact]
    public void The_drama_of_an_upload_is_its_catalog_group()
    {
        var cat = Cat(("a", "g1"), ("b", "g1"), ("c", null));
        Assert.Equal("g1", SearchExclusions.DramaOf(cat, "b").Drama); Assert.Equal(["b", "a"], SearchExclusions.DramaOf(cat, "b").Uploads);
        Assert.Equal(["c"], SearchExclusions.DramaOf(cat, "c").Uploads); Assert.Null(SearchExclusions.DramaOf(cat, "c").Drama);
        Assert.Equal(["zz"], SearchExclusions.DramaOf(cat, "zz").Uploads);
        Assert.Null(new SearchExclusions().Skip());   // nothing excluded: no filter
    }

    [Fact]
    public async Task Both_scene_queries_leave_an_excluded_upload_out_before_the_cut()
    {
        var (f, idx, xs) = await FrameCodesTests.SeedFor(4);
        Assert.Equal(4, await FrameCodes.FillAsync(f, P, idx, 60, 0, _ => { }, default));
        int D = idx.Mean.Length; var q = xs["u1"].AsSpan(17 * D, D).ToArray();
        var dir = Path.Combine(Path.GetTempPath(), "mai-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var view = await new FrameCodesCache(dir).ViewAsync(f, P, idx, default);
            var (h0, _) = await FrameCodeSearch.QueryAsync(f, P, view, q, 10, 1, 2, default); Assert.Equal("u1", Assert.Single(h0).Upload);
            var k = new PreCheckSettings().SearchFrames;   // the default shortlist: an excluded upload takes no place in it
            var (h1, _) = await FrameCodeSearch.QueryAsync(f, P, view, q, k, 1, 2, default, skip: u => u == "u1");
            Assert.NotEqual("u1", Assert.Single(h1).Upload);
            var (c0, _) = await CenterSearch.QueryAsync(f, P, idx, q, 60, 1, 2, default); Assert.Equal("u1", Assert.Single(c0).Upload);
            var (c1, _) = await CenterSearch.QueryAsync(f, P, idx, q, 60, 1, 2, default, skip: u => u == "u1");
            Assert.NotEqual("u1", Assert.Single(c1).Upload);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static async Task<(HttpStatusCode, JsonObject)> Send(HttpMethod m, string url, object? json)
    {
        using var c = new HttpClient(); var req = new HttpRequestMessage(m, url) { Content = json == null ? null : new StringContent(System.Text.Json.JsonSerializer.Serialize(json), System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var r = await c.SendAsync(req); return (r.StatusCode, (JsonObject)JsonNode.Parse(await r.Content.ReadAsStringAsync())!);
    }

    sealed class Srv : IAsyncDisposable
    {
        public required Microsoft.AspNetCore.Builder.WebApplication App; public required string Url; public required PreCheckServer Server; public required string Dir;
        public async ValueTask DisposeAsync() { await App.StopAsync(); FramesCache.Current = null; try { Directory.Delete(Dir, true); } catch { } }
    }

    static async Task<FakeStore> Seed()
    {
        var (f, idx, _) = await FrameCodesTests.SeedFor(3);
        Assert.Equal(3, await FrameCodes.FillAsync(f, P, idx, 60, 0, _ => { }, default));
        idx.Catalog = Cat((A0, "g1"), (A1, "g1"), (B0, "g2")); idx.Catalog.Version = idx.Version;
        await idx.PublishAsync(f, P, default);
        return f;
    }

    /// <summary>A check server over the store (and its table): a fresh process each time, as after a restart.</summary>
    static async Task<Srv> Start(FakeStore f)
    {
        var dir = Path.Combine(Path.GetTempPath(), "mai-" + Guid.NewGuid().ToString("N")[..8]);
        FramesCache.Current = new FramesCache(Path.Combine(dir, "fc"), 1L << 30);
        var http = new HttpClient(); var cfg = new NodeConfig(); var tools = new Tools(http, cfg); var cache = new SearchIndexCache(Path.Combine(dir, "ix"), TimeSpan.FromMinutes(5));
        var look = new LookServer(f, P, tools, http, cache, 2);
        var server = new PreCheckServer(new PreCheckAnalyzer(tools, cfg, http, f, P, cache), cache, f, P, new BlockCache(1 << 20), new PreCheckSettings(), 2, "t") { Tools = tools, Token = Token, Look = look, Codes = new FrameCodesCache(Path.Combine(dir, "codes")) };
        Assert.NotNull(await server.IndexAsync(default));
        var app = server.Build("http://127.0.0.1:0"); await app.StartAsync();
        return new Srv { App = app, Url = app.Urls.First().Replace("[::]", "127.0.0.1"), Server = server, Dir = dir };
    }

    static async Task<string[]> Removed(Srv s) { var (_, st) = await Send(HttpMethod.Get, s.Url + "/v1/export/search/state", null); return ((JsonArray)st["removed"]!).Select(x => (string)x!).ToArray(); }

    [Fact]
    public async Task A_drama_mark_is_one_merge_per_upload_the_set_follows_survives_a_restart_and_undo_takes_it_back()
    {
        var f = await Seed(); var t = new FakeMediaTable(); MediaTables.Attach(f, t);
        await t.MergeAsync(MediaTables.Upload, A0, new JsonObject { ["title"] = "kept", ["aiScore"] = 0.4 }, default);   // another writer's properties
        t.Merges = 0; t.Queries = 0;
        await using (var s = await Start(f))
        {
            Assert.Equal(1, t.Queries);   // the start: one filtered query
            var (code, mark) = await Send(HttpMethod.Post, s.Url + "/v1/search/exclude", new { upload = A1, scope = "drama", exclude = true, by = "phone", reason = "ai" });
            Assert.True(code == HttpStatusCode.OK, mark.ToJsonString()); Assert.Equal("g1", (string)mark["drama"]!);
            Assert.Equal([A1, A0], ((JsonArray)mark["uploads"]!).Select(x => (string)x!).ToArray());
            Assert.Equal(2, t.Merges); Assert.Equal(1, t.Queries);   // one merge per upload, no read
            var row = t.Props(MediaTables.Upload, A0)!;
            Assert.True((bool)row["searchExcluded"]!); Assert.Equal("app:phone", (string)row["searchExcludedBy"]!); Assert.Equal("ai", (string)row["searchExcludedReason"]!); Assert.NotNull(row["searchExcludedAt"]);
            Assert.Equal("kept", (string)row["title"]!); Assert.Equal(0.4, (double)row["aiScore"]!);   // merge: nothing else touched
            Assert.True(s.Server.Excluded.Contains(A0) && s.Server.Excluded.Contains(A1)); Assert.False(s.Server.Excluded.Contains(B0));
            Assert.Equal([A0, A1], await Removed(s));
            Assert.Equal(1, t.Queries);   // requests on the loaded version read nothing
        }
        // restart over the same table: the set comes back from the query
        await using (var s = await Start(f))
        {
            Assert.Equal(2, t.Queries);
            Assert.Equal([A0, A1], await Removed(s));
            var (c2, undo) = await Send(HttpMethod.Post, s.Url + "/v1/search/exclude", new { upload = A0, scope = "drama", exclude = false, by = "phone" });
            Assert.Equal(HttpStatusCode.OK, c2); Assert.Equal(2, ((JsonArray)undo["uploads"]!).Count);
            Assert.Equal(4, t.Merges);
            Assert.False((bool)t.Props(MediaTables.Upload, A1)!["searchExcluded"]!);
            Assert.Empty(await Removed(s));
        }
    }

    [Fact]
    public async Task An_ai_verdict_without_the_flag_is_excluded_and_a_failed_write_is_an_error_naming_what_was_written()
    {
        var f = await Seed(); var t = new FakeMediaTable(); MediaTables.Attach(f, t);
        await t.MergeAsync(MediaTables.Upload, B0, new JsonObject { ["aiVerdict"] = "ai" }, default);   // the Review tab / ai review / the CLI
        await t.MergeAsync(MediaTables.Upload, A1, new JsonObject { ["aiVerdict"] = "real" }, default);
        await using var s = await Start(f);
        Assert.Equal([B0], await Removed(s));
        t.Fault = (p, r, _) => r == A0 ? new IOException("the table said no") : null;
        var (code, err) = await Send(HttpMethod.Post, s.Url + "/v1/search/exclude", new { upload = A1, scope = "drama", exclude = true, by = "phone" });
        Assert.NotEqual(HttpStatusCode.OK, code);
        var msg = (string)err["error"]!; Assert.Contains("1 of 2", msg); Assert.Contains(A1, msg);
        Assert.True(s.Server.Excluded.Contains(A1)); Assert.False(s.Server.Excluded.Contains(A0));   // the set follows what was written
        Assert.Equal([A1, B0], await Removed(s));
    }

    [Fact]
    public async Task The_route_takes_the_serve_token_only()
    {
        var f = await Seed(); MediaTables.Attach(f, new FakeMediaTable());
        await using var s = await Start(f);
        using var c = new HttpClient();
        using var r = await c.PostAsync(s.Url + "/v1/search/exclude", new StringContent("{\"upload\":\"" + A0 + "\",\"exclude\":true}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
}
