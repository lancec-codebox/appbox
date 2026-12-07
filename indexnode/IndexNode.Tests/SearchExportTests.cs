using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.159: the search export routes (GET /v1/export/search/state|codes|vectors) for the Cloudflare search copy.</summary>
[Collection("console")]
public class SearchExportTests
{
    static readonly Paths P = new("index/");
    const string Token = "serve-tok", SearchTok = "search-tok";

    sealed class Svc : IAsyncDisposable
    {
        public required Microsoft.AspNetCore.Builder.WebApplication App; public required string Url; public required FakeStore F; public required SearchData Idx; public required string Dir; public long ExtraAt;
        public async ValueTask DisposeAsync() { await App.StopAsync(); FramesCache.Current = null; try { Directory.Delete(Dir, true); } catch { } }
    }

    static async Task<Svc> Start()
    {
        var (f, idx, _) = await FrameCodesTests.SeedFor(4);
        Assert.Equal(4, await FrameCodes.FillAsync(f, P, idx, 60, 0, _ => { }, default));
        idx.Catalog = new Catalog { Version = idx.Version, Uploads = [new CatalogUpload("u1", 120, "Love in Spring EP 3", "ChanA", "zh", false, null, "g7", true, false, 0, "processed")] };
        await idx.PublishAsync(f, P, default);
        // a later build's part appended after the version: never handed out
        var seg0 = FrameCodes.Segment(P, idx.MeanVersion, 0); var info = (await f.GetAppendInfoAsync(seg0, default))!;
        var extra = FrameCodes.Encode(new FrameCodes.Part("later", "b", "s", idx.MeanVersion, 0, 1, new ulong[8], [0], [0f]));
        await f.AppendBlockAsync(seg0, extra, info.Length, default);
        var dir = Path.Combine(Path.GetTempPath(), "se-" + Guid.NewGuid().ToString("N")[..8]);
        FramesCache.Current = new FramesCache(Path.Combine(dir, "fc"), 1L << 30);
        var http = new HttpClient(); var cfg = new NodeConfig(); var tools = new Tools(http, cfg); var cache = new SearchIndexCache(Path.Combine(dir, "ix"), TimeSpan.FromMinutes(5));
        var server = new PreCheckServer(new PreCheckAnalyzer(tools, cfg, http, f, P, cache), cache, f, P, new BlockCache(1 << 20), new PreCheckSettings(), 2, "t") { Tools = tools, Token = Token, SearchToken = SearchTok, Codes = new FrameCodesCache(Path.Combine(dir, "codes")) };
        Assert.NotNull(await server.IndexAsync(default));
        var app = server.Build("http://127.0.0.1:0"); await app.StartAsync();
        return new Svc { App = app, Url = app.Urls.First().Replace("[::]", "127.0.0.1"), F = f, Idx = idx, Dir = dir, ExtraAt = info.Length };
    }

    static async Task<HttpResponseMessage> Get(Svc s, string path, string? bearer = Token, Action<HttpRequestMessage>? more = null)
    {
        var http = new HttpClient();
        var req = new HttpRequestMessage(HttpMethod.Get, s.Url + path); if (bearer != null) req.Headers.Authorization = new("Bearer", bearer); more?.Invoke(req);
        return await http.SendAsync(req);
    }

    [Fact]
    public async Task State_lists_every_live_row_the_version_lengths_and_the_catalog()
    {
        await using var s = await Start();
        using var res = await Get(s, "/v1/export/search/state", more: r => r.Headers.AcceptEncoding.ParseAdd("gzip"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode); Assert.Contains("gzip", res.Content.Headers.ContentEncoding);
        using var gz = new System.IO.Compression.GZipStream(await res.Content.ReadAsStreamAsync(), System.IO.Compression.CompressionMode.Decompress);
        var j = JsonNode.Parse(gz)!.AsObject();
        Assert.Equal(s.Idx.Version, (int)j["version"]!); Assert.Equal(s.Idx.MeanVersion, (int)j["meanVersion"]!);
        var logs = j["logs"]!.AsArray(); var log = Assert.Single(logs);
        Assert.Equal(0, (int)log!["seg"]!); Assert.Equal(s.ExtraAt, (long)log["length"]!);   // the version's length: not the later part
        var live = j["live"]!.AsArray(); Assert.Equal(4, live.Count);
        foreach (var u in s.Idx.Uploads)
        {
            var row = live.Single(r => (string)r!["id"]! == u.Id)!; var p = FrameCodes.ParsePointer(u.Codes)!.Value;
            Assert.Equal(p.Segment, (int)row["seg"]!); Assert.Equal(p.Offsets, row["offsets"]!.AsArray().Select(x => (long)x!)); Assert.Equal(u.Frames, (int)row["frames"]!); Assert.Equal(u.Sha, (string)row["sha"]!);
        }
        var cat = j["catalog"]!.AsArray(); Assert.Equal(4, cat.Count);
        var c1 = cat.Single(r => (string)r!["id"]! == "u1")!; Assert.Equal("g7", (string)c1["drama"]!); Assert.Equal("Love in Spring EP 3", (string)c1["title"]!); Assert.Equal("ChanA", (string)c1["channel"]!);
    }

    [Fact]
    public async Task Codes_return_whole_parts_from_0_and_from_a_middle_part_respect_max_and_stop_at_the_version_length()
    {
        await using var s = await Start();
        var starts = s.Idx.Uploads.Select(u => FrameCodes.ParsePointer(u.Codes)!.Value.Offsets[0]).OrderBy(x => x).ToArray();
        var log = (await s.F.GetAsync(FrameCodes.Segment(P, s.Idx.MeanVersion, 0), default))!.Data;
        using (var all = await Get(s, "/v1/export/search/codes?seg=0&from=0"))
        {
            Assert.Equal(HttpStatusCode.OK, all.StatusCode); var b = await all.Content.ReadAsByteArrayAsync();
            Assert.Equal(log[..(int)s.ExtraAt], b);   // everything of the version, nothing past it
            Assert.Equal(s.ExtraAt.ToString(), all.Headers.GetValues("X-Log-Length").Single()); Assert.Equal(s.ExtraAt.ToString(), all.Headers.GetValues("X-Next-Offset").Single());
        }
        int partLen = (int)(starts[2] - starts[1]);
        using (var mid = await Get(s, $"/v1/export/search/codes?seg=0&from={starts[1]}&max={partLen * 2 - 1}"))
        {
            var b = await mid.Content.ReadAsByteArrayAsync();
            Assert.Equal(log[(int)starts[1]..(int)starts[2]], b);   // one whole part: two do not fit in max
            Assert.Equal(starts[2].ToString(), mid.Headers.GetValues("X-Next-Offset").Single());
            Assert.Equal(b.Length, FrameCodes.Head(b).Length);
        }
        using (var end = await Get(s, $"/v1/export/search/codes?seg=0&from={s.ExtraAt}"))
        { Assert.Equal(HttpStatusCode.OK, end.StatusCode); Assert.Empty(await end.Content.ReadAsByteArrayAsync()); }
        using (var bad = await Get(s, $"/v1/export/search/codes?seg=0&from={starts[1] + 8}")) Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using (var past = await Get(s, $"/v1/export/search/codes?seg=0&from={s.ExtraAt + 8}")) Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
        using (var noseg = await Get(s, "/v1/export/search/codes?seg=5&from=0")) Assert.Equal(HttpStatusCode.NotFound, noseg.StatusCode);
    }

    [Fact]
    public async Task Vectors_return_the_exact_bytes_and_a_range_gives_206()
    {
        await using var s = await Start();
        var want = (await s.F.GetAsync(P.FramesFile("u2"), default))!.Data;
        using (var all = await Get(s, "/v1/export/search/vectors/u2"))
        { Assert.Equal(HttpStatusCode.OK, all.StatusCode); Assert.Equal(want, await all.Content.ReadAsByteArrayAsync()); }
        using (var part = await Get(s, "/v1/export/search/vectors/u2", more: r => r.Headers.Range = new(100, 1099)))
        {
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode); Assert.Equal(want[100..1100], await part.Content.ReadAsByteArrayAsync());
            Assert.Equal($"bytes 100-1099/{want.Length}", part.Content.Headers.ContentRange!.ToString());
        }
        using (var tail = await Get(s, "/v1/export/search/vectors/u2", more: r => r.Headers.Range = new(null, 10)))
        { Assert.Equal(HttpStatusCode.PartialContent, tail.StatusCode); Assert.Equal(want[^10..], await tail.Content.ReadAsByteArrayAsync()); }
        using (var nope = await Get(s, "/v1/export/search/vectors/nope")) Assert.Equal(HttpStatusCode.NotFound, nope.StatusCode);
    }

    [Fact]
    public async Task Every_route_needs_the_serve_token_the_search_token_is_401_and_health_counts_the_calls()
    {
        await using var s = await Start();
        foreach (var path in new[] { "/v1/export/search/state", "/v1/export/search/codes?seg=0&from=0", "/v1/export/search/vectors/u0" })
        {
            using (var none = await Get(s, path, null)) Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
            using (var st = await Get(s, path, SearchTok)) Assert.Equal(HttpStatusCode.Unauthorized, st.StatusCode);
            using (var ok = await Get(s, path)) Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        using var h = await Get(s, "/v1/health", null);
        var j = JsonNode.Parse(await h.Content.ReadAsStringAsync())!;
        Assert.Equal(3L, (long)j["export"]!["requests"]!); Assert.True((long)j["export"]!["bytes"]! > 0);
    }
}
