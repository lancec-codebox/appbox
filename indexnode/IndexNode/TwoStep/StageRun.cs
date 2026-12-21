using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>`indexnode run` with INDEXNODE_STAGE_URL + INDEXNODE_STAGE_KEY and no SAS: the PhoneNode flow on a console node.
/// Claim on the dh-table Worker (D1), compute into a local folder (download, then sample), upload through dh-stage (R2 staging; the Worker copies to Azure),
/// complete / release on D1, a heartbeat on the stage Worker. The node holds no storage credential and makes no Azure call.
/// The blob existence checks of the SAS flow (a stored video / downloaded.json / sample.json) are not made: D1 row state (the claim) decides what is worked.</summary>
public static class StageRun
{
    public const string UrlEnv = "INDEXNODE_STAGE_URL", KeyEnv = "INDEXNODE_STAGE_KEY";
    public static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(90);
    /// <summary>Tests replace the gate's wait and the idle wait.</summary>
    public static Func<TimeSpan, CancellationToken, Task>? GateDelay { get; set; }
    /// <summary>Tests replace the download + sample step: it fills the local store's videos/&lt;id&gt; folder.</summary>
    public static Func<string, QueueItem, CancellationToken, Task>? Produce { get; set; }
    public static Func<TimeSpan, CancellationToken, Task> IdleDelay { get; set; } = (t, ct) => Task.Delay(t, ct);

    public static bool Wanted(NodeConfig cfg) => string.IsNullOrWhiteSpace(cfg.Sas)
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UrlEnv)) && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyEnv));

    public static async Task<int> RunAsync(Args a, CancellationToken ct = default, HttpClient? httpIn = null)
    {
        var cfg = NodeConfig.Load();
        var url = Environment.GetEnvironmentVariable(UrlEnv)!.Trim(); var key = Environment.GetEnvironmentVariable(KeyEnv)!.Trim(); Redact.Register(key);
        if (!cfg.HasTable || string.IsNullOrWhiteSpace(cfg.TableUrl)) { Console.Error.WriteLine("indexnode: the stage-backed run reads its work from D1: set INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY"); return 2; }
        var http = httpIn ?? Commands.NewHttp();
        var (nodeId, name) = cfg.ResolveIdentity(a.Get("node-name"), Environment.GetEnvironmentVariable(NodeConfig.NodeNameEnv));
        var queue = cfg.OpenQueue(http)!; var table = cfg.OpenTable(http); var stage = new StageClient(http, url, key);
        var stages = (a.Get("stages") ?? "download,sample").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var s in stages) if (s is not ("download" or "sample")) { Console.Error.WriteLine($"indexnode: the stage-backed run does only the download and sample stages (not '{s}')"); return 2; }
        bool sample = stages.Contains("sample"); bool once = a.Has("once");
        int maxJobs = a.Get("max-jobs") is { } mj ? Math.Max(1, int.Parse(mj)) : int.MaxValue; int maxHeight = a.Get("max-height") is { } mh ? int.Parse(mh) : 480;
        var tools = new Tools(http, cfg);
        var work = Path.Combine(DataRoot.Dir(), "stage-run", nodeId);
        int done = 0, failed = 0, released = 0, started = 0;
        var round = PhoneRound();
        Console.Error.WriteLine($"indexnode: stage-backed run as {name}: claims from D1, uploads through dh-stage (no storage credential)");
        await HeartbeatAsync(stage, name, round, null, null, ct);
        while (started < maxJobs && !ct.IsCancellationRequested)
        {
            var items = await queue.ClaimAsync(name, Math.Min(Math.Min(maxJobs - started, 5), 100), ClaimTtl, null, null, round, ct);
            Console.WriteLine($"claim: {items.Count} item(s) reserved for {name}");
            if (items.Count == 0) { if (once) break; await IdleDelay(TimeSpan.FromSeconds(60), ct); continue; }
            var left = items.ToList();
            try
            {
                foreach (var it in items)
                {
                    ct.ThrowIfCancellationRequested(); started++;
                    try
                    {
                        var uploadId = await ComputeAndUploadAsync(cfg, tools, http, table, stage, work, it, maxHeight, sample, ct);
                        var res = await queue.CompleteAsync(name, [(it.Source, it.Id, "done", uploadId)], ct);
                        if (res.Count > 0 && res[0].Ok) done++; else Console.WriteLine($"complete {it.Id}: lost (the reservation was taken over or the row is final)");
                        left.Remove(it);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        failed++; Console.Error.WriteLine($"item {it.Id}: {Redact.Sas(e.Message)}");
                        if (e is PermanentFailure) { await queue.CompleteAsync(name, [(it.Source, it.Id, "unavailable", null)], ct); left.Remove(it); }
                    }
                    await HeartbeatAsync(stage, name, round, done, released, ct);
                }
            }
            finally
            {
                if (left.Count > 0) try { released += await queue.ReleaseAsync(name, left.Select(i => ((string?)i.Source, i.Id)).ToList(), CancellationToken.None); } catch (Exception e) { Console.Error.WriteLine("release: " + Redact.Sas(e.Message)); }
                await HeartbeatAsync(stage, name, round, done, released, CancellationToken.None);
            }
            if (once) break;
        }
        Console.WriteLine($"stage run: {done} done, {failed} failed, {released} released");
        return failed > 0 && done == 0 ? 1 : 0;
    }

    static string PhoneRound() => "n" + DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture);

    static async Task HeartbeatAsync(StageClient stage, string node, string round, int? done, int? released, CancellationToken ct)
    {
        var o = new JsonObject { ["schema"] = 1, ["node"] = node, ["round"] = round, ["at"] = Protocol.NowUtc(), ["version"] = Commands.VersionString, ["kind"] = "run", ["work"] = done == null ? null : new JsonObject { ["done"] = done, ["released"] = released ?? 0 } };
        try { await stage.CallAsync(HttpMethod.Put, "/stage/status/nodes/" + Uri.EscapeDataString(node), o, ct); }
        catch (Exception e) when (e is StageException or HttpRequestException) { Console.Error.WriteLine("heartbeat: " + Redact.Sas(e.Message)); }   // a missed heartbeat never stops the node
    }

    /// <summary>Download (and sample) into a local store, the item's rows go to D1 through the attached media table, the item's folder goes up through dh-stage. Returns the upload id.</summary>
    public static async Task<string> ComputeAndUploadAsync(NodeConfig cfg, Tools tools, HttpClient http, IMediaTable table, StageClient stage, string work, QueueItem it, int maxHeight, bool sample, CancellationToken ct)
    {
        var root = Path.Combine(work, it.Id); if (Directory.Exists(root)) Directory.Delete(root, true);
        var storeDir = Path.Combine(root, ".store"); Directory.CreateDirectory(storeDir);
        try
        {
            var paths = new Paths("");
            var raw = new LocalStore(storeDir); MediaTables.Attach(raw, table);   // the upload's record rows: D1 through dh-table
            var store = StageZipStore.Wrap(raw, Path.Combine(root, "zips"));
            var gate = new DownloadGate(GateDelay);
            var job = new JobDescriptor { Stage = "download", JobId = it.Id, Url = it.Props["url"]?.GetValue<string>() ?? "https://www.youtube.com/watch?v=" + it.Id, MaxHeight = it.MaxHeight ?? maxHeight, Format = it.Props["format"]?.GetValue<string>(), AddedAt = Protocol.NowUtc() };
            JobContext Ctx(string stg) => new() { Job = job, Stage = stg, Store = store, Paths = paths, NodeId = cfg.NodeId ?? "stage-run", Token = ct, ThreadShare = () => 1, Report = (s, p) => { } };
            if (Produce != null) await Produce(storeDir, it, ct);
            else
            {
                await new DownloadStage(tools, store, gate).RunAsync(Ctx("download"));
                if (sample) await new SampleStage(tools, store, gate, new PreCheckSettings()).RunAsync(Ctx("sample"));
            }
            var vdir = Path.Combine(storeDir, "videos", it.Id);
            if (!Directory.Exists(vdir)) throw new InvalidOperationException("the download left no files");
            var up = Path.Combine(root, "up"); Directory.CreateDirectory(up); Directory.Move(vdir, Path.Combine(up, it.Id));
            await NodeUpload.UploadOneAsync(stage, up, it.Id, new UploadOptions(), ct);
            return it.Id;
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
