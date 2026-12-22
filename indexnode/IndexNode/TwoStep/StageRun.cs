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
    /// <summary>Tests replace the process steps: it fills the local store's videos/&lt;id&gt; folder with the step outputs (the models are not in the test run).</summary>
    public static Func<string, QueueItem, CancellationToken, Task>? ProduceProcess { get; set; }
    /// <summary>Phase 1 of the fleet process stage: the per-upload steps only. The cross-upload steps (group, actors, actors-index, precheck/check against the search index) and describe/translate/compress/dino are not run here and their marks stay unset.</summary>
    public static readonly string[] ProcessSteps = ["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "ocrsubs", "cast"];
    /// <summary>What the download stage left in staging and the process stage reads (the rest of videos/&lt;id&gt;/ is this run's own output and goes up).</summary>
    static readonly string[] Inputs = ["video.mp4", "compact.mp4", "video.json", "info.json"];
    public static Func<TimeSpan, CancellationToken, Task> IdleDelay { get; set; } = (t, ct) => Task.Delay(t, ct);

    public static bool Wanted(NodeConfig cfg) => string.IsNullOrWhiteSpace(cfg.Sas)
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UrlEnv)) && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyEnv));

    public static async Task<int> RunAsync(Args a, CancellationToken ct = default, HttpClient? httpIn = null)
    {
        RestStore.RefuseStorageUrl = true;   // a fleet node holds no storage address: constructing any RestStore from here on throws
        var cfg = NodeConfig.Load();
        var url = Environment.GetEnvironmentVariable(UrlEnv)!.Trim(); var key = Environment.GetEnvironmentVariable(KeyEnv)!.Trim(); Redact.Register(key);
        if (!cfg.HasTable || string.IsNullOrWhiteSpace(cfg.TableUrl)) { Console.Error.WriteLine("indexnode: the stage-backed run reads its work from D1: set INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY"); return 2; }
        var http = httpIn ?? Commands.NewHttp();
        var (nodeId, name) = cfg.ResolveIdentity(a.Get("node-name"), Environment.GetEnvironmentVariable(NodeConfig.NodeNameEnv));
        var queue = cfg.OpenQueue(http)!; var table = cfg.OpenTable(http); var stage = new StageClient(http, url, key);
        var stages = (a.Get("stages") ?? "download,sample").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var s in stages) if (s is not ("download" or "sample" or "process")) { Console.Error.WriteLine($"indexnode: the stage-backed run does only the download, sample and process stages (not '{s}')"); return 2; }
        bool process = stages.Contains("process");
        if (process && stages.Length > 1) { Console.Error.WriteLine("indexnode: the stage-backed process stage runs alone (--stages process)"); return 2; }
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
            var items = await queue.ClaimAsync(name, Math.Min(Math.Min(maxJobs - started, 5), 100), ClaimTtl, null, null, round, ct, process ? "process" : null);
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
                        var uploadId = process ? await ProcessAndUploadAsync(cfg, tools, http, table, stage, work, it, ct) : await ComputeAndUploadAsync(cfg, tools, http, table, stage, work, it, maxHeight, sample, ct);
                        var res = await queue.CompleteAsync(name, [(it.Source, it.Id, "done", uploadId)], ct, process ? "process" : null);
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

    /// <summary>The process stage of one item, whole: pull the download stage's files from staging (presigned GET), run every per-upload step to local disk (later steps read earlier outputs from disk), upload the outputs by presigned PUT under the Azure layout's names. A restarted item starts from zero and overwrites its staged outputs. Returns the upload id.</summary>
    public static async Task<string> ProcessAndUploadAsync(NodeConfig cfg, Tools tools, HttpClient http, IMediaTable table, StageClient stage, string work, QueueItem it, CancellationToken ct)
    {
        var root = Path.Combine(work, it.Id); if (Directory.Exists(root)) Directory.Delete(root, true);
        var storeDir = Path.Combine(root, ".store"); Directory.CreateDirectory(storeDir);
        try
        {
            var vdir = Path.Combine(storeDir, "videos", it.Id); Directory.CreateDirectory(vdir);
            bool gotVideo = false;
            foreach (var n in Inputs)
            {
                try { await stage.DownloadAsync(it.Id, n, Path.Combine(vdir, n), ct); if (n is "video.mp4" or "compact.mp4") gotVideo = true; }
                catch (StageException e) when (e.Status == 404 && n is not "video.json") { }   // a missing input is fine except video.json (the descriptor)
                catch (StageException e) when (e.Status == 404) { throw new InvalidOperationException($"{it.Id}: video.json is not staged (the download stage has not finished, or the 7-day lifecycle removed it)"); }
            }
            if (!gotVideo) throw new InvalidOperationException($"{it.Id}: no video.mp4 or compact.mp4 in staging");
            var raw = new LocalStore(storeDir); MediaTables.Attach(raw, table);   // the stage marks: D1 through dh-table
            var store = StageZipStore.Wrap(raw, Path.Combine(root, "zips"));
            var paths = new Paths("");
            var job = new JobDescriptor { Stage = "process", JobId = it.Id, Steps = ProcessSteps, Url = it.Props["url"]?.GetValue<string>() ?? "", AddedAt = Protocol.NowUtc() };
            var ctx = new JobContext { Job = job, Stage = "process", Store = store, Paths = paths, NodeId = cfg.NodeId ?? "stage-run", Token = ct, ThreadShare = () => 1, Report = (s, p) => { } };
            if (ProduceProcess != null) await ProduceProcess(storeDir, it, ct);
            else await new ProcessStage(tools, store, cfg, http) { Whole = true }.RunAsync(ctx);
            var up = Path.Combine(root, "up"); var udir = Path.Combine(up, it.Id); Directory.CreateDirectory(udir);
            foreach (var f in Directory.GetFiles(vdir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(vdir, f).Replace('\\', '/');
                if (Inputs.Contains(rel, StringComparer.Ordinal)) continue;   // what staging already holds is not sent back
                var dst = Path.Combine(udir, rel.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(dst)!); File.Move(f, dst);
            }
            if (NodeUpload.FilesOf(up, it.Id).Count == 0) throw new InvalidOperationException("the process stage left no outputs");
            await NodeUpload.UploadOneAsync(stage, up, it.Id, new UploadOptions(), ct);
            return it.Id;
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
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
