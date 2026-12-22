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
    public void Dispose() { foreach (var kv in env) Environment.SetEnvironmentVariable(kv.Key, kv.Value); StageRun.Produce = null; StageRun.ProduceProcess = null; RestStore.RefuseStorageUrl = false; try { Directory.Delete(root, true); } catch { } }

    /// <summary>The dh-table Worker's queue routes, in memory; every other host goes to the network (the fake stage is on loopback).</summary>
    sealed class Router(List<string> ids) : DelegatingHandler(new HttpClientHandler())
    {
        public List<string> Completed = [], Released = [], Claimed = []; public List<string> States = [], Queries = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            if (q.RequestUri!.Host != "table.test") return await base.SendAsync(q, ct);
            Queries.Add(q.RequestUri.AbsolutePath + q.RequestUri.Query);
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


    static Task ProcessOutputs(string storeDir, QueueItem it, CancellationToken ct)
    {
        var v = Path.Combine(storeDir, "videos", it.Id);
        Assert.True(File.Exists(Path.Combine(v, "video.mp4")) && File.Exists(Path.Combine(v, "video.json")));   // the inputs came down from staging
        Directory.CreateDirectory(Path.Combine(v, "frames")); File.WriteAllText(Path.Combine(v, "frames", "manifest.json"), "{}"); File.WriteAllText(Path.Combine(v, "processed.json"), "{}");
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Process_stage_pulls_inputs_from_staging_claims_with_stage_process_and_uploads_only_outputs()
    {
        var (stage, router) = Setup("vidP"); using var _s = stage; StageRun.ProduceProcess = ProcessOutputs;
        stage.Seed("vidP", "video.mp4", [1, 2, 3]); stage.Seed("vidP", "video.json", "{}"u8.ToArray()); stage.Seed("vidP", "info.json", "{}"u8.ToArray());
        var rc = await StageRun.RunAsync(Args.Parse(["--stages", "process", "--once"]), default, new HttpClient(router));
        Assert.Equal(0, rc);
        Assert.Contains("/claim?stage=process", router.Queries); Assert.Contains("/complete?stage=process", router.Queries);
        Assert.Equal(["vidP"], router.Completed); Assert.Empty(router.Released);
        Assert.Contains("vidP/video.mp4", stage.GetNames); Assert.Contains("vidP/video.json", stage.GetNames);
        Assert.True(stage.Has("vidP.frames", "manifest.json")); Assert.True(stage.Has("vidP", "processed.json"));
        Assert.DoesNotContain(stage.PutNames, n => n.StartsWith("vidP/video.mp4") || n.StartsWith("vidP/video.json"));   // inputs are not sent back
    }

    [Fact]
    public async Task Process_stage_without_the_descriptor_in_staging_is_released()
    {
        var (stage, router) = Setup("vidQ"); using var _s = stage; StageRun.ProduceProcess = ProcessOutputs;
        stage.Seed("vidQ", "video.mp4", [1]);
        await StageRun.RunAsync(Args.Parse(["--stages", "process", "--once"]), default, new HttpClient(router));
        Assert.Empty(router.Completed); Assert.Equal(["vidQ"], router.Released);
    }

    [Fact]
    public async Task Download_claim_keeps_its_old_route_without_a_stage_query()
    {
        var (stage, router) = Setup("vidD"); using var _s = stage; StageRun.Produce = Files;
        await StageRun.RunAsync(Args.Parse(["--stages", "sample", "--once"]), default, new HttpClient(router));
        Assert.Contains("/claim", router.Queries); Assert.DoesNotContain(router.Queries, x => x.Contains("stage="));
    }

    [Fact]
    public async Task Stage_backed_run_never_constructs_a_RestStore_and_ignores_the_region_rule()
    {
        var (stage, router) = Setup("vidR"); using var _s = stage; StageRun.ProduceProcess = ProcessOutputs;
        Env("INDEXNODE_REGION", "eastasia");   // the SAS path would refuse a process stage outside the control region; the stage-backed one reads no Azure and runs anywhere
        stage.Seed("vidR", "video.mp4", [1]); stage.Seed("vidR", "video.json", "{}"u8.ToArray());
        Assert.Equal(0, await StageRun.RunAsync(Args.Parse(["--stages", "process", "--once"]), default, new HttpClient(router)));
        Assert.True(RestStore.RefuseStorageUrl);
        var e = Assert.Throws<InvalidOperationException>(() => new RestStore(new HttpClient(), "https://acct.blob.core.windows.net/c?sv=1&sig=x"));
        Assert.Contains("no storage URL", e.Message); Assert.Equal(["vidR"], router.Completed);
    }

    [Fact]
    public async Task Process_stage_runs_alone_and_only_per_upload_steps()
    {
        var (stage, router) = Setup(); using var _s = stage;
        Assert.Equal(2, await StageRun.RunAsync(Args.Parse(["--stages", "process,sample", "--once"]), default, new HttpClient(router)));
        Assert.Equal(2, await StageRun.RunAsync(Args.Parse(["--stages", "group", "--once"]), default, new HttpClient(router)));
        Assert.Equal(["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "ocrsubs", "cast"], StageRun.ProcessSteps);
        Assert.DoesNotContain(StageRun.ProcessSteps, x => x is "group" or "actors" or "actors-index" or "check" or "describe" or "translate");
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
