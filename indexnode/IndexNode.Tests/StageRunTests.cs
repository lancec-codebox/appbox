using System.Net;
using System.Text.Json.Nodes;
using Xunit;
namespace IndexNode.Tests;

[CollectionDefinition("stage-run", DisableParallelization = true)] public class StageRunCollection { }

/// <summary>`indexnode run` on the stage path: D1 claim/complete/release (fake table Worker), uploads through a fake dh-stage, no storage credential.</summary>
[Collection("stage-run")]
public class StageRunTests : IDisposable
{
    const string StageKey = "stage-key-1", TableKey = "table-key-1";
    readonly string root = Path.Combine(Path.GetTempPath(), "stagerun-" + Guid.NewGuid().ToString("N")[..8]);
    readonly Dictionary<string, string?> env = new();
    public StageRunTests() { Directory.CreateDirectory(root); }
    void Env(string k, string? v) { if (!env.ContainsKey(k)) env[k] = Environment.GetEnvironmentVariable(k); Environment.SetEnvironmentVariable(k, v); }
    public void Dispose() { foreach (var kv in env) Environment.SetEnvironmentVariable(kv.Key, kv.Value); StageRun.Produce = null; try { Directory.Delete(root, true); } catch { } }

    /// <summary>The dh-table Worker's queue routes, in memory; every other host goes to the network (the fake stage is on loopback).</summary>
    sealed class Router(List<string> ids) : DelegatingHandler(new HttpClientHandler())
    {
        public List<string> Completed = [], Released = [], Claimed = []; public List<string> States = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            if (q.RequestUri!.Host != "table.test") return await base.SendAsync(q, ct);
            var body = q.Content == null ? null : JsonNode.Parse(await q.Content.ReadAsStringAsync(ct))!.AsObject();
            JsonObject r;
            switch (q.RequestUri.AbsolutePath)
            {
                case "/claim":
                    var take = ids.Take((int)body!["n"]!).ToList(); ids.RemoveAll(take.Contains); Claimed.AddRange(take);
                    r = new JsonObject { ["items"] = new JsonArray(take.Select(i => (JsonNode)new JsonObject { ["source"] = "src", ["id"] = i, ["props"] = new JsonObject { ["url"] = "https://www.youtube.com/watch?v=" + i } }).ToArray()) }; break;
                case "/complete":
                    var its = body!["items"]!.AsArray(); foreach (var i in its) { Completed.Add((string)i!["id"]!); States.Add((string)i["state"]! + ":" + (string?)i["uploadId"]); }
                    r = new JsonObject { ["items"] = new JsonArray(its.Select(i => (JsonNode)new JsonObject { ["source"] = (string)i!["source"]!, ["id"] = (string)i["id"]!, ["result"] = "ok" }).ToArray()) }; break;
                case "/release":
                    foreach (var i in body!["items"]!.AsArray()) Released.Add((string)i!["id"]!); r = new JsonObject { ["released"] = body["items"]!.AsArray().Count }; break;
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(r.ToJsonString()) };
        }
    }

    (FakeStage Stage, Router R) Setup(params string[] ids)
    {
        var stage = new FakeStage(Path.Combine(root, "fake"), StageKey); var router = new Router(ids.ToList());
        Env("INDEXNODE_DATA_DIR", Path.Combine(root, "data")); Env("INDEXNODE_SAS_URL", null); Env("INDEXNODE_MEDIA_TABLE_SAS_URL", null);
        Env("INDEXNODE_TABLE_URL", "https://table.test"); Env("INDEXNODE_TABLE_KEY", TableKey); Env(StageRun.UrlEnv, stage.Url); Env(StageRun.KeyEnv, StageKey);
        StageRun.GateDelay = (_, _) => Task.CompletedTask;
        return (stage, router);
    }

    static Task Files(string storeDir, QueueItem it, CancellationToken ct)
    {
        var v = Path.Combine(storeDir, "videos", it.Id); Directory.CreateDirectory(Path.Combine(v, "sample"));
        File.WriteAllText(Path.Combine(v, "info.json"), "{\"id\":\"" + it.Id + "\"}"); File.WriteAllText(Path.Combine(v, "sample", "seg0.mp4"), "segment-" + it.Id);
        return Task.CompletedTask;
    }

    [Fact]
    public void Wanted_only_with_stage_url_and_key_and_no_sas()
    {
        Env("INDEXNODE_STAGE_URL", "https://s.example"); Env("INDEXNODE_STAGE_KEY", "k");
        Assert.True(StageRun.Wanted(new NodeConfig()));
        Assert.False(StageRun.Wanted(new NodeConfig { Sas = "https://x/c?sig=1" }));
        Env("INDEXNODE_STAGE_KEY", null); Assert.False(StageRun.Wanted(new NodeConfig()));
    }

    [Fact]
    public async Task Claims_computes_uploads_through_stage_and_completes_with_the_upload_id()
    {
        var (stage, router) = Setup("vidA", "vidB"); using var _s = stage; StageRun.Produce = Files;
        var rc = await StageRun.RunAsync(Args.Parse(["--stages", "sample", "--max-jobs", "2", "--once"]), default, new HttpClient(router));
        Assert.Equal(0, rc);
        Assert.Equal(["vidA", "vidB"], router.Completed); Assert.All(router.States, s => Assert.StartsWith("done:vid", s)); Assert.Empty(router.Released);
        Assert.True(stage.Has("vidA", "info.json")); Assert.True(stage.Has("vidB", "info.json"));
        Assert.True(stage.Has("vidA.sample", "seg0.mp4")); Assert.True(stage.Has("vidB.sample", "seg0.mp4"));
        Assert.NotEmpty(stage.Heartbeats);
    }

    [Fact]
    public async Task A_failed_item_is_released_not_completed()
    {
        var (stage, router) = Setup("bad"); using var _s = stage;
        StageRun.Produce = (_, _, _) => throw new InvalidOperationException("download blew up");
        var rc = await StageRun.RunAsync(Args.Parse(["--max-jobs", "1", "--once"]), default, new HttpClient(router));
        Assert.Equal(1, rc); Assert.Empty(router.Completed); Assert.Equal(["bad"], router.Released);
    }

    [Fact]
    public async Task Without_table_url_it_refuses_and_never_touches_the_network()
    {
        var (stage, router) = Setup("x"); using var _s = stage; Env("INDEXNODE_TABLE_URL", null); Env("INDEXNODE_TABLE_KEY", null);
        Assert.Equal(2, await StageRun.RunAsync(Args.Parse(["--once"]), default, new HttpClient(router)));
        Assert.Empty(router.Claimed); Assert.Equal(0, stage.Presigns);
    }
}
