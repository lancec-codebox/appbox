using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
namespace IndexNode.Tests;

/// <summary>0.13.62: the routes a person's search page uses (GET /v1/frames, /v1/actors/...). The face models and a real actor index are not here: those were checked against the store before the release.</summary>
public class LookServiceTests
{
    static readonly Paths P = new("index/");
    const string Token = "tok", Id = "vid00000001";

    static Rgb Square(int w, int h, int k)
    {
        var d = new byte[w * h * 3]; Array.Fill(d, (byte)30);
        int x0 = 10 + k % 4 * 40, y0 = 10 + k / 4 * 60;
        for (int y = y0; y < y0 + 40; y++) for (int x = x0; x < x0 + 30; x++) { int p = (y * w + x) * 3; d[p] = 240; d[p + 1] = (byte)(40 * k % 255); d[p + 2] = 60; }
        return new Rgb(d, w, h);
    }

    /// <summary>One 600 s chunk of stored JPEG frames, one every 100 s, each with its byte range.</summary>
    static async Task StoreFrames(FakeStore s)
    {
        var ms = new MemoryStream(); var frames = new List<ChunkFrame>();
        for (int k = 0; k < 6; k++) { var jpg = Imaging.EncodeJpeg(Square(180, 320, k), 90); frames.Add(new ChunkFrame(k, k * 100, k, [], null, ms.Position, jpg.Length)); ms.Write(jpg); }
        var n = FrameChunks.Name(0);
        await s.PutAsync(P.Video(Id, $"frames/{n}.json"), FrameChunks.JpegIndexJson(n, 0, 180, 320, 90, frames), null, null, false, default);
        await s.PutAsync(P.Video(Id, $"frames/{n}.mjpeg"), ms.ToArray(), null, null, false, default, "application/octet-stream");
        await s.PutAsync(P.Video(Id, "frames/manifest.json"), FrameChunks.ManifestJson("frames", 180, 320, 0, 6, [(n, 0, 6, ms.Length)], container: "mjpeg", codec: "jpeg"), null, null, false, default);
    }

    static async Task<(Microsoft.AspNetCore.Builder.WebApplication App, string Url)> Start(FakeStore s, string? searchToken = null, Action<LookServer>? setup = null)
    {
        var http = new HttpClient(); var cfg = new NodeConfig(); var tools = new Tools(http, cfg);
        var cache = new SearchIndexCache(Path.Combine(Path.GetTempPath(), "look-" + Guid.NewGuid().ToString("N")[..8], "cache"), TimeSpan.FromMinutes(5));
        var look = new LookServer(s, P, tools, http, cache, 2); setup?.Invoke(look);
        var server = new PreCheckServer(new PreCheckAnalyzer(tools, cfg, http, s, P, cache), cache, s, P, new BlockCache(1 << 20), new PreCheckSettings(), 2, "t") { Tools = tools, Token = Token, SearchToken = searchToken, Look = look };
        var app = server.Build("http://127.0.0.1:0"); await app.StartAsync();
        return (app, app.Urls.First().Replace("[::]", "127.0.0.1"));
    }

    static Task<(HttpStatusCode Code, JsonObject Body)> Get(string url, string? token) => Send(HttpMethod.Get, url, token, null);
    static async Task<(HttpStatusCode Code, JsonObject Body)> Send(HttpMethod method, string url, string? token, object? json)
    {
        using var c = new HttpClient(); var req = new HttpRequestMessage(method, url);
        if (json != null) req.Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(json), System.Text.Encoding.UTF8, "application/json");
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var r = await c.SendAsync(req); var text = await r.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrEmpty(text), $"{url} answered {(int)r.StatusCode} with an empty body");   // the route's answer was thrown away (a lambda bound to RequestDelegate)
        return (r.StatusCode, (JsonObject)JsonNode.Parse(text)!);
    }

    /// <summary>0.13.146: with the people lookup on, an actor is an identity of the people index ("P" and its number); the old ids are not answered.</summary>
    [Fact]
    public async Task With_the_people_lookup_on_an_actor_is_an_identity_of_the_people_index()
    {
        var s = new FakeStore();
        await PeopleIndexTests.PutActorIndex(s, 1, ("u1aaaa", "e1", new[] { ("u1aaaa#0", 80, PeopleIndexTests.V(0)), ("u1aaaa#1", 60, PeopleIndexTests.V(1)) }), ("u2bbbb", "e2", new[] { ("u2bbbb#0", 70, PeopleIndexTests.V(0, 5, 0.3)) }));
        Assert.Equal(2, (await PeopleIndex.BuildAsync(new ActorsIO(s, P), default, null, null, 1)).Identities);
        var (app, url) = await Start(s, setup: l => l.People = true);
        try
        {
            var (code, body) = await Get(url + "/v1/actors/P1", Token);
            Assert.Equal(HttpStatusCode.OK, code); Assert.Equal("P000001", (string)body["actor"]!);
            Assert.Equal(["u1aaaa", "u2bbbb"], ((JsonArray)body["dramas"]!).Select(d => (string)d!["drama"]!).OrderBy(x => x).ToArray());
            Assert.Equal(HttpStatusCode.BadRequest, (await Get(url + "/v1/actors/A000001", Token)).Code);
            Assert.Equal(HttpStatusCode.NotFound, (await Get(url + "/v1/actors/P99", Token)).Code);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }

    sealed class NoFaces : IFaceDetector { public List<FaceDet> Detect(Rgb im) => []; public void Dispose() { } }
    sealed class CountingEmbedder : IFaceEmbedder
    {
        public int Runs; public int Dim => 3;
        public float[] Embed(Rgb a) { Interlocked.Increment(ref Runs); return [1, 0, 0]; }
        public float[][] EmbedBatch(IReadOnlyList<Rgb> f) => f.Select(Embed).ToArray();
        public void Dispose() { }
    }

    /// <summary>0.13.149: the warm-up loads the people index and runs w600k_r50 once, so the first actor search loads nothing; with the lookup off it does nothing.</summary>
    [Fact]
    public async Task The_people_warm_up_loads_the_index_and_runs_the_r50_model_once()
    {
        var s = new FakeStore();
        await PeopleIndexTests.PutActorIndex(s, 1, ("u1aaaa", "e1", new[] { ("u1aaaa#0", 80, PeopleIndexTests.V(0)), ("u1aaaa#1", 60, PeopleIndexTests.V(1)) }));
        await PeopleIndex.BuildAsync(new ActorsIO(s, P), default, null, null, 1);
        var http = new HttpClient(); var tools = new Tools(http, new NodeConfig());
        var cache = new SearchIndexCache(Path.Combine(Path.GetTempPath(), "look-" + Guid.NewGuid().ToString("N")[..8], "cache"), TimeSpan.FromMinutes(5));
        var r50 = new CountingEmbedder();
        var off = new LookServer(s, P, tools, http, cache, 2) { R50ForTests = r50, FaceModelsForTests = (new NoFaces(), new CountingEmbedder()) };
        Assert.Contains("off", await off.WarmPeopleAsync(default)); Assert.Equal(0, r50.Runs); Assert.Null(off.Counters()["peopleIndex"]);
        var look = new LookServer(s, P, tools, http, cache, 2) { People = true, R50ForTests = r50, FaceModelsForTests = (new NoFaces(), new CountingEmbedder()) };
        var note = await look.WarmPeopleAsync(default);
        Assert.Contains("people index v1 (1 uploads, 2 people)", note); Assert.Equal(1, r50.Runs); Assert.Equal(1, (int)look.Counters()["peopleIndex"]!);
    }

    /// <summary>0.13.150: with the capture on, an actor search leaves its picture (the bytes as sent) and a record of the request and the answer; the answer's own pictures are not stored.</summary>
    [Fact]
    public async Task A_captured_actor_search_keeps_the_picture_and_the_answer()
    {
        var s = new FakeStore();
        await PeopleIndexTests.PutActorIndex(s, 1, ("u1aaaa", "e1", new[] { ("u1aaaa#0", 80, PeopleIndexTests.V(0)) }));
        await PeopleIndex.BuildAsync(new ActorsIO(s, P), default, null, null, 1);
        var cap = new SearchCapture(s, P, "9.9.9"); var jpg = Imaging.EncodeJpeg(Square(180, 320, 1), 90);
        var (app, url) = await Start(s, setup: l => { l.People = true; l.Capture = cap; l.R50ForTests = new CountingEmbedder(); l.FaceModelsForTests = (new NoFaces(), new CountingEmbedder()); });
        try
        {
            using var c = new HttpClient(); var req = new HttpRequestMessage(HttpMethod.Post, url + "/v1/actors/search?top=3");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            var img = new ByteArrayContent(jpg); img.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg"); req.Content = new MultipartFormDataContent { { img, "image", "shot.jpg" } };
            using var r = await c.SendAsync(req); Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            await cap.Last;
            var kept = s.Blobs.Keys.Where(k => k.StartsWith("index/captures/", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.Equal(2, kept.Count); Assert.EndsWith(".jpg", kept[0]); Assert.EndsWith(".json", kept[1]); Assert.Contains("-actors-", kept[0]);
            Assert.Equal(jpg, s.Blobs[kept[0]].Data);
            var doc = (JsonObject)JsonNode.Parse(s.Blobs[kept[1]].Data)!;
            Assert.Equal("actors", (string)doc["route"]!); Assert.Equal("9.9.9", (string)doc["service"]!); Assert.Equal(kept[0], (string)doc["image"]!["blob"]!); Assert.Equal("shot.jpg", (string)doc["image"]!["fileName"]!);
            Assert.Equal(3, (int)doc["fields"]!["top"]!); Assert.True((bool)doc["answer"]!["people"]!); Assert.Equal(1, (long)cap.Counters()["saved"]!);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
        var stripped = SearchCapture.Strip(new JsonObject { ["faces"] = new JsonArray(new JsonObject { ["jpeg"] = "abc", ["score"] = 1 }), ["n"] = 2 });
        Assert.Equal("{\"faces\":[{\"score\":1}],\"n\":2}", stripped.ToJsonString());
    }

    [Fact]
    public async Task Every_look_route_needs_a_token_and_answers_with_a_body()
    {
        var s = new FakeStore(); await StoreFrames(s);
        var (app, url) = await Start(s, searchToken: "site");
        try
        {
            foreach (var path in new[] { $"/v1/frames?upload={Id}&at=300", "/v1/actors/A000001", $"/v1/actors/shots?upload={Id}&unit={Id}%230" })
            {
                Assert.Equal(HttpStatusCode.Unauthorized, (await Get(url + path, null)).Code);
                Assert.Equal(HttpStatusCode.Unauthorized, (await Get(url + path, "wrong")).Code);
            }
            Assert.Equal(HttpStatusCode.OK, (await Get(url + $"/v1/frames?upload={Id}&at=300", Token)).Code);     // the serve token
            Assert.Equal(HttpStatusCode.OK, (await Get(url + $"/v1/frames?upload={Id}&at=300", "site")).Code);    // or the search token
            // no actor index in this store: said plainly, not an empty answer
            var (code, body) = await Get(url + "/v1/actors/A000001", Token);
            Assert.Equal(HttpStatusCode.NotFound, code); Assert.Contains("no actor index", (string)body["error"]!);
            Assert.Equal(HttpStatusCode.NotFound, (await Get(url + $"/v1/actors/shots?upload={Id}&unit={Id}%230", Token)).Code);   // no units file
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Frames_gives_the_moment_and_the_frames_around_it()
    {
        var s = new FakeStore(); await StoreFrames(s);
        var (app, url) = await Start(s);
        try
        {
            var (code, body) = await Get(url + $"/v1/frames?upload={Id}&at=310&around=1&step=100&width=90", Token);
            Assert.Equal(HttpStatusCode.OK, code);
            var frames = ((JsonArray)body["frames"]!).Select(f => (T: (double)f!["t"]!, Hit: (bool)f["hit"]!, Im: Imaging.DecodeJpeg(Convert.FromBase64String((string)f["jpeg"]!)))).ToList();
            Assert.Equal([200.0, 300.0, 400.0], frames.Select(f => f.T).ToArray());                        // in time order: one before, the moment, one after
            Assert.Equal([false, true, false], frames.Select(f => f.Hit).ToArray());
            Assert.All(frames, f => Assert.Equal((90, 160), (f.Im.W, f.Im.H)));                            // no wider than asked for
            Assert.True(SheetCommand.Similarity(frames[1].Im, Thumbs.BoxResize(Square(180, 320, 3), 90, 160)) > 0.9);
            Assert.Equal(Id, (string)body["info"]!["upload"]!); Assert.Equal("0:05:00", (string)((JsonArray)body["frames"]!)[1]!["timestamp"]!);
            // the first frame has nothing before it; neighbours that land on the same stored frame are given once
            var (_, first) = await Get(url + $"/v1/frames?upload={Id}&at=0&around=2&step=30", Token);
            Assert.Equal([0.0, 100.0], ((JsonArray)first["frames"]!).Select(f => (double)f!["t"]!).ToArray());
            // not a video id, and an upload with no stored frames
            Assert.Equal(HttpStatusCode.BadRequest, (await Get(url + "/v1/frames?upload=../x&at=1", Token)).Code);
            Assert.Equal(HttpStatusCode.NotFound, (await Get(url + "/v1/frames?upload=nothere0000&at=1", Token)).Code);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }

    // ---- 0.13.63: the owner's review of AI holds

    static QLine Add(string id, string stage, string? hold = null, double score = 0.7) => new() { T = "add", S = id, Stage = stage, Job = new JobDescriptor { Stage = stage, JobId = id, AddedAt = "2026-11-24T08:00:00Z" }, At = "2026-11-24T08:00:00Z", Due = "2026-11-24T08:00:00Z", Hold = hold, AiScore = hold == null ? null : score };
    static async Task Doc(FakeStore s, string id, double score) => await VideoJson.UpdateAsync(s, P, id, r => { r["youtube"] = new JsonObject { ["title"] = "Title of " + id, ["channel"] = "Chan" }; VideoJson.SetAi(r, score, true, "precheck"); }, default);

    [Fact]
    public async Task The_owner_sees_the_ai_holds_and_a_verdict_is_written_to_the_store()
    {
        const string A = "hold0000001", B = "hold0000002", C = "hold0000003";
        var s = new FakeStore(); await Doc(s, A, 0.81); await Doc(s, B, 0.63); await Doc(s, C, 0.70);
        var proc = new JobQueue(s, P, "t"); await proc.LoadAsync(default); var dl = new JobQueue(s, P.DownloadQueue, "t"); await dl.LoadAsync(default);
        await dl.AppendLinesAsync([Add(A, "download", "ai", 0.81), Add(B, "download", "ai", 0.63), Add("free0000001", "download")], default);
        await proc.AppendLinesAsync([Add(C, "actors", "ai", 0.70)], default);
        var (app, url) = await Start(s, searchToken: "site", setup: l => l.Queues = _ => Task.FromResult((proc, dl)));
        try
        {
            // the list: only the held ones, the lowest score first, with what a person needs to judge them
            var (code, body) = await Get(url + "/v1/ai/holds", Token);
            Assert.Equal(HttpStatusCode.OK, code); Assert.Equal(3, (int)body["count"]!); Assert.Equal(3, (int)body["toReview"]!);
            var holds = (JsonArray)body["holds"]!;
            Assert.Equal([B, C, A], holds.Select(h => (string)h!["upload"]!).ToArray());
            Assert.Equal(0.63, (double)holds[0]!["score"]!); Assert.Equal("Title of " + B, (string)holds[0]!["title"]!); Assert.Equal("Chan", (string)holds[0]!["channel"]!);
            Assert.Equal("download/download", (string)((JsonArray)holds[0]!["held"]!)[0]!); Assert.Equal("processing/actors", (string)((JsonArray)holds[1]!["held"]!)[0]!);
            Assert.Equal("https://www.youtube.com/watch?v=" + B, (string)holds[0]!["url"]!); Assert.Null(holds[0]!["verdict"]);
            // a verdict writes: the serve token only (the search token reads the list, and is refused here)
            Assert.Equal(HttpStatusCode.OK, (await Get(url + "/v1/ai/holds", "site")).Code);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, url + "/v1/ai/verdict", "site", new { upload = B, verdict = "real" })).Code);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, url + "/v1/ai/verdict", null, new { upload = B, verdict = "real" })).Code);
            Assert.Equal("ai", dl.Read(st => st.Entry(B, "download")!.Hold));
            // real: the hold is released in the queue and video.json carries the verdict and who gave it
            var (c2, real) = await Send(HttpMethod.Post, url + "/v1/ai/verdict", Token, new { upload = B, verdict = "real", reason = "looked at the frames", by = "s20 fe!" });
            Assert.Equal(HttpStatusCode.OK, c2); Assert.True((bool)real["recorded"]!); Assert.Equal("download/download", (string)((JsonArray)real["released"]!)[0]!);
            Assert.Null(dl.Read(st => st.Entry(B, "download")!.Hold));
            VideoJson.ClearCache(s);
            var ai = (JsonObject)(await VideoJson.ReadAsync(s, P, B, default))!.Root["ai"]!;
            Assert.Equal("real", (string)ai["verdict"]!); Assert.Equal("app:s20fe", (string)ai["verdictBy"]!); Assert.Equal("looked at the frames", (string)ai["verdictReason"]!); Assert.Equal(0.63, (double)ai["score"]!);
            // ai: it stays held and is listed after the ones not yet judged
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, url + "/v1/ai/verdict", Token, new { upload = A, verdict = "ai" })).Code);
            var (_, after) = await Get(url + "/v1/ai/holds", Token);
            Assert.Equal(2, (int)after["count"]!); Assert.Equal(1, (int)after["toReview"]!);
            Assert.Equal([C, A], ((JsonArray)after["holds"]!).Select(h => (string)h!["upload"]!).ToArray()); Assert.Equal("ai", (string)((JsonArray)after["holds"]!)[1]!["verdict"]!);
            // changing one's mind: real after ai releases it; anything but real or ai is refused
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, url + "/v1/ai/verdict", Token, new { upload = A, verdict = "real" })).Code);
            Assert.Null(dl.Read(st => st.Entry(A, "download")!.Hold));
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, url + "/v1/ai/verdict", Token, new { upload = C, verdict = "maybe" })).Code);
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, url + "/v1/ai/verdict", Token, new { verdict = "real" })).Code);
            Assert.Equal("ai", proc.Read(st => st.Entry(C, "actors")!.Hold));
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }
}
