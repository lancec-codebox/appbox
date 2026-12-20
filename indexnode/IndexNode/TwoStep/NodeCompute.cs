using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>One claimed item of a work list: its id, its source, and where the video comes from (a url for yt-dlp, `video: "stage"` = pull it from R2 staging, or a local `file`).</summary>
public sealed record WorkItem(string Id, string? Source = null, string? Url = null, string? Video = null, string? File = null, int? MaxHeight = null, string? Format = null)
{
    public static List<WorkItem> Load(string path)
    {
        var root = JsonNode.Parse(System.IO.File.ReadAllText(path)) ?? throw new InvalidDataException("empty work list");
        var arr = root is JsonArray a ? a : root["items"]?.AsArray() ?? throw new InvalidDataException("work list: expected an array or {items:[...]}");
        return arr.Select(x => new WorkItem((string)x!["id"]!, (string?)x["source"], (string?)x["url"], (string?)x["video"], (string?)x["file"], (int?)x["maxHeight"], (string?)x["format"])).ToList();
    }
}

/// <summary>The safety property of the compute step (designs/r2-staging.md: runner nodes never talk to Azure): it refuses to start when a variable in its environment looks like a storage credential (by its name or its value).</summary>
public static class StorageGuard
{
    /// <summary>Names (never values) of the environment variables that look like a storage credential, by name or by value. AZURE_EXTENSION_DIR, AZURE_CONFIG_DIR, AZURE_CORE_* and any value that is an existing directory are allowed; NODE_KEY is the stage Worker's key (not a storage credential) and is allowed.</summary>
    public static List<string> Violations(IEnumerable<KeyValuePair<string, string?>> env) =>
        env.Where(kv => !string.IsNullOrWhiteSpace(kv.Value) && Bad(kv.Key, kv.Value!)).Select(kv => kv.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    static readonly System.Text.RegularExpressions.Regex NameRx = new(@"(SAS|_KEY|TOKEN|SECRET|CONNECTION_STRING|CREDENTIAL|ACCOUNT_KEY)|^INDEXNODE_.*(SAS|TABLE|STORE)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    static readonly System.Text.RegularExpressions.Regex ValueRx = new(@"sig=|AccountKey=|SharedAccessSignature|https?://[^\s?]*\?\S", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool Bad(string name, string value)
    {
        var n = name.ToUpperInvariant();
        if (n is "AZURE_EXTENSION_DIR" or "AZURE_CONFIG_DIR" || n.StartsWith("AZURE_CORE_") || n == "NODE_KEY") return false;
        try { if (value.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Directory.Exists(value)) return false; } catch { }
        if (NameRx.IsMatch(name)) return true;

        if (ValueRx.IsMatch(value)) return true;
        return false;
    }

    public static List<string> Violations() =>
        Violations(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().Select(e => new KeyValuePair<string, string?>((string)e.Key, e.Value as string)));
}

/// <summary>The loop of the compute step: items in order, none started once the drain time has passed, the one in flight finishes; what was not done is written to released.json for the upload step to give back.</summary>
public static class ComputeLoop
{
    public sealed record Result(List<string> Done, List<(string Id, string Reason)> Released, bool Drained);

    /// <param name="process">Does one item into the work folder (<c>&lt;out&gt;/.work/&lt;id&gt;</c>); the loop moves it to <c>&lt;out&gt;/&lt;id&gt;</c> when it returns.</param>
    public static async Task<Result> RunAsync(IReadOnlyList<WorkItem> items, string outDir, DateTimeOffset? drainAt, Func<DateTimeOffset> now, Func<WorkItem, string, CancellationToken, Task> process, Action<string> say, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var done = new List<string>(); var released = new List<(string, string)>(); bool drained = false;
        foreach (var it in items)
        {
            ct.ThrowIfCancellationRequested();
            if (drainAt != null && now() >= drainAt) { drained = true; released.Add((it.Id, "drained")); continue; }
            var work = Path.Combine(outDir, ".work", it.Id); var final = Path.Combine(outDir, it.Id);
            var sw = Stopwatch.StartNew();
            try
            {
                if (Directory.Exists(work)) Directory.Delete(work, true);
                if (Directory.Exists(final)) Directory.Delete(final, true);
                Directory.CreateDirectory(work);
                await process(it, work, ct);
                Directory.Move(work, final);
                done.Add(it.Id); say($"compute {it.Id}: done in {sw.Elapsed.TotalSeconds:F1} s");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { released.Add((it.Id, "failed: " + StageClient.Scrub(e.Message))); say($"compute {it.Id}: failed ({StageClient.Scrub(e.Message)}); it will be released"); try { Directory.Delete(work, true); } catch { } }
        }
        if (released.Count > 0) File.WriteAllText(Path.Combine(outDir, NodeUpload.ReleasedFile), new JsonArray(released.Select(r => (JsonNode)new JsonObject { ["id"] = r.Item1, ["reason"] = r.Item2 }).ToArray()).ToJsonString());
        if (drained) say($"compute: drained ({released.Count(r => r.Item2 == "drained")} item(s) not started, {done.Count} done)");
        return new Result(done, released, drained);
    }
}

/// <summary>
/// `indexnode node compute --work list.json --out dir [--drain-at utc] [--stage-url base --node-key-env NODE_KEY] [--download-only | --video stage] [--mean-file f --mean-version n] [--steps a,b]`.
/// The first step of a runner node: the work is done with the same stages as `run` (download, sample, frames, sscd, centers, thumbs, clip, transcribe, ocr, cast) against a local folder, so there is no store, no
/// table and no Azure URL in the process; every output lands under `&lt;out&gt;/&lt;id&gt;/` in the shapes the store holds, plus `pieces/codes.bin` (the IXFC parts dh-search merges).
/// </summary>
public static class NodeCompute
{
    public static readonly string[] DefaultSteps = ["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "ocrsubs", "cast"];

    public static async Task<int> RunAsync(Args a)
    {
        var bad = StorageGuard.Violations();
        if (bad.Count > 0) { Console.Error.WriteLine("node compute: refusing to start: a storage credential is in the environment (" + string.Join(", ", bad) + "). A compute node never holds one; unset it."); return 3; }
        var workPath = a.Get("work") ?? throw new ArgumentException("node compute --work <list.json> --out <dir> [--drain-at <utc>] [--stage-url <base> --node-key-env NODE_KEY] [--download-only | --video stage]");
        var outDir = Path.GetFullPath(a.Get("out") ?? throw new ArgumentException("node compute needs --out <dir>"));
        var cfg = NodeConfig.Load();
        if (!string.IsNullOrWhiteSpace(cfg.Sas) || !string.IsNullOrWhiteSpace(cfg.MediaTableSas)) { Console.Error.WriteLine("node compute: refusing to start: the node config holds a storage SAS (config dir). A compute node runs with none."); return 3; }
        bool downloadOnly = a.Has("download-only"); bool stageAll = a.Get("video") == "stage";
        DateTimeOffset? drainAt = a.Get("drain-at") is { } d ? DateTimeOffset.Parse(d, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal) : null;
        var items = WorkItem.Load(workPath);
        using var http = Commands.NewHttp();
        StageClient? stage = null;
        if (a.Get("stage-url") is { } su) { var key = Environment.GetEnvironmentVariable(a.Get("node-key-env") ?? "NODE_KEY"); if (!string.IsNullOrEmpty(key)) { Redact.Register(key); stage = new StageClient(http, su, key); } }
        (float[] Mean, int Version)? mean = null;
        if (a.Get("mean-file") is { } mf) { var b = File.ReadAllBytes(mf); var m = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, m, 0, m.Length * 4); mean = (m, int.Parse(a.Get("mean-version") ?? "1")); }
        var steps = a.Get("steps")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? DefaultSteps;
        var tools = new Tools(http, cfg); var threads = a.Get("threads") is { } t ? int.Parse(t) : cfg.EffectiveThreads;
        using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var sw = Stopwatch.StartNew();
        var res = await ComputeLoop.RunAsync(items, outDir, drainAt, () => DateTimeOffset.UtcNow, (it, work, ct) => ItemAsync(it, work, cfg, tools, http, stage, downloadOnly, stageAll || it.Video == "stage", steps, threads, mean, ct), Console.WriteLine, cts.Token);
        Console.WriteLine($"compute total: {res.Done.Count} done, {res.Released.Count} to release, {sw.Elapsed.TotalSeconds:F1} s{(res.Drained ? ", drained" : "")}");
        return 0;
    }

    static async Task ItemAsync(WorkItem it, string work, NodeConfig cfg, Tools tools, HttpClient http, StageClient? stage, bool downloadOnly, bool fromStage, string[] steps, int threads, (float[] Mean, int Version)? mean, CancellationToken ct)
    {
        var id = it.Id; var storeDir = Path.Combine(work, ".store"); Directory.CreateDirectory(storeDir);
        var paths = new Paths("");
        var raw = new LocalStore(storeDir); var store = SiteCommands.ProcessStore(raw);
        var videoName = paths.Video(id, "video.mp4");
        JobContext Ctx(JobDescriptor j, string stg) => new() { Job = j, Stage = stg, Store = store, Paths = paths, NodeId = cfg.NodeId ?? "compute", Token = ct, ThreadShare = () => threads, Report = (s, p) => { } };
        var job = new JobDescriptor { Stage = "download", JobId = id, Url = it.Url ?? (it.Video == null && it.File == null ? "https://www.youtube.com/watch?v=" + id : null), MaxHeight = it.MaxHeight, Format = it.Format, AddedAt = Protocol.NowUtc() };
        if (it.File != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(storeDir, videoName))!); File.Copy(it.File, Path.Combine(storeDir, videoName), true);
        }
        else if (fromStage)
        {
            if (stage == null) throw new InvalidOperationException("a staged video needs --stage-url and the node key");
            var url = await stage.VideoUrlAsync(id, ct);
            var dest = Path.Combine(storeDir, videoName); Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            try
            {
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct); resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct); await using var dst = File.Create(dest); await src.CopyToAsync(dst, 1 << 20, ct);
            }
            catch (HttpRequestException e) { throw new StageException("video pull: " + e.Message, 502); }
        }
        else
        {
            await new DownloadStage(tools, store, new DownloadGate()).RunAsync(Ctx(job, "download"));
            if (downloadOnly) await new SampleStage(tools, store, new DownloadGate(), new PreCheckSettings()).RunAsync(Ctx(job, "sample"));
        }
        if (!downloadOnly)
        {
            if (it.File != null || fromStage)
            {   // no downloaded.json / video.json came with the video: the duration seed the process stage reads
                var dur = await Frames.DurationAsync(tools, Path.Combine(storeDir, videoName), ct);
                await VideoJson.UpdateAsync(store, paths, id, root => root["youtube"] = VideoJson.YoutubeFrom(null, id, it.Url, dur), ct);
            }
            var pj = new JobDescriptor { Stage = "process", JobId = id, Steps = steps, AddedAt = Protocol.NowUtc() };
            await new ProcessStage(tools, store, cfg, http) { Redo = true }.RunAsync(Ctx(pj, "process"));
        }
        // gather: the item's folder is what the store holds under videos/<id>/; the codes file the centers step wrote moves in as search/frames.bin
        var vdir = Path.Combine(storeDir, "videos", id); Directory.CreateDirectory(vdir);
        var ff = Path.Combine(storeDir, "search", "frames", id + ".bin");
        if (File.Exists(ff))
        {
            Directory.CreateDirectory(Path.Combine(vdir, "search")); File.Copy(ff, Path.Combine(vdir, "search", "frames.bin"), true);
            if (mean is { } m) { Directory.CreateDirectory(Path.Combine(vdir, "pieces")); File.WriteAllBytes(Path.Combine(vdir, "pieces", "codes.bin"), Pieces.CodesPiece(id, "index/search/frames/" + id + ".bin", File.ReadAllBytes(ff), m.Mean, m.Version)); }
            else Log.Info($"compute {id}: no --mean-file: no pieces written");
        }
        // the folder the loop moves to <out>/<id> holds the files, nothing of the store's bookkeeping
        var staging = Path.Combine(work, "item"); Directory.Move(vdir, staging);
        Directory.Delete(storeDir, true);
        foreach (var e in Directory.GetFileSystemEntries(work).Where(p => p != staging)) { if (Directory.Exists(e)) Directory.Delete(e, true); else File.Delete(e); }
        foreach (var e in Directory.GetFileSystemEntries(staging)) Directory.Move(e, Path.Combine(work, Path.GetFileName(e)));
        Directory.Delete(staging);
    }
}

/// <summary>The R2 piece of an upload's frame codes: exactly the parts FrameCodes.Encode writes to the codes log (IXFC: 40-byte header, id, blob, sha, 64-byte codes, offsets, times), one after the other.</summary>
public static class Pieces
{
    public static byte[] CodesPiece(string id, string blob, byte[] framesFile, float[] mean, int meanVersion)
    {
        var sha = Convert.ToHexString(SHA256.HashData(framesFile)).ToLowerInvariant();
        var parts = FrameCodes.FromFile(id, blob, sha, meanVersion, mean, framesFile);
        using var ms = new MemoryStream();
        foreach (var p in parts) ms.Write(FrameCodes.Encode(p));
        return ms.ToArray();
    }
}
