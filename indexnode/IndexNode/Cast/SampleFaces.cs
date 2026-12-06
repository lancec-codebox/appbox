using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode ai faces &lt;id&gt;...|--ids=&lt;file&gt; --out-local=&lt;dir&gt; [--fps 1] [--parallel 4] [--threads N] [--prefix index/]`
/// (owner 2026-12-04: the AI face probe "runs on the frames with faces detected from the sample range"; no LLM).
/// For each upload its stored sample segments (videos/&lt;id&gt;/sample/: sample.json and the segment files) are fetched once, frames are cut at --fps,
/// and the faces are found, filtered and embedded exactly as the cast step does it (buffalo_s: det_500m + w600k_mbf, CastFrames' filters), then grouped
/// as the cast step groups them (core clustering at the model's threshold, attach, centroid merge).
/// Read-only: store reads only. Output is local, in the shape of the cast step's stored faces so the same scripts read both:
/// &lt;id&gt;.faces.json ({v, model, source, segments, faces: [{i, t, box, score, blur, quality, cluster}]}) and &lt;id&gt;.faces.f16 (one 512-d row per face, in i order).
/// An upload with no sample is listed in skipped.txt. Resumable: an upload whose faces.json exists is not done again.
/// </summary>
public static class SampleFaces
{
    static string? KeepSegments;
    /// <summary>--probe: do not write faces; run the check's own face probe (its 60 frames: 30 per segment, as the check extracts them) and write one line per upload to probe.tsv.</summary>
    static bool Probe; static NodeConfig? Cfg; static Tools? ToolsRef;
    const string Use = "ai faces <id>...|--ids=<file> --out-local=<dir> [--fps 1] [--parallel 4] [--threads N] [--prefix index/]";

    public static async Task<int> RunAsync(Args a)
    {
        var ids = new List<string>(); if (a.Get("ids") is { } f) ids.AddRange(File.ReadAllLines(f).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')));
        ids.AddRange(a.Positional.Skip(1));   // Positional[0] is "faces"
        var outDir = a.Get("out-local") ?? throw new ArgumentException(Use);
        if (ids.Count == 0) throw new ArgumentException(Use);
        Directory.CreateDirectory(outDir); KeepSegments = a.Get("keep-segments"); Probe = a.Has("probe");
        double fps = a.Get("fps") is { } fs ? double.Parse(fs, CultureInfo.InvariantCulture) : 1.0;
        int par = a.Get("parallel") is { } ps ? Math.Max(1, int.Parse(ps, CultureInfo.InvariantCulture)) : 4;
        int threads = a.Get("threads") is { } ts ? Math.Max(1, int.Parse(ts, CultureInfo.InvariantCulture)) : Math.Max(1, Environment.ProcessorCount / par);
        var cfg = NodeConfig.Load(); if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        var http = Commands.NewHttp(); var tools = new Tools(http, cfg); var ct = CancellationToken.None; Cfg = cfg; ToolsRef = tools;
        var store = StageZipStore.Wrap(new RestStore(http, cfg.Sas)); var paths = new Paths(a.Get("prefix") ?? "index/");
        var (detPath, recPath) = await Models.EnsureBuffaloSAsync(http, ct);
        var ffmpeg = await tools.FfmpegAsync(ct);
        var probed = Probe && File.Exists(Path.Combine(outDir, "probe.tsv")) ? File.ReadAllLines(Path.Combine(outDir, "probe.tsv")).Select(l => l.Split((char)9)[0]).ToHashSet(StringComparer.Ordinal) : [];
        var todo = new ConcurrentQueue<string>(ids.Distinct(StringComparer.Ordinal).Where(id => Probe ? !probed.Contains(id) : !File.Exists(Path.Combine(outDir, id + ".faces.json"))));
        int total = todo.Count, done = 0, ok = 0, skipped = 0, failed = 0;
        Console.Error.WriteLine($"ai faces: {total} upload(s) to do ({ids.Count - total} already done), {par} at once, {threads} model threads each, {fps} fps");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, par).Select(_ => Task.Run(async () =>
        {
            using var det = new Scrfd(detPath, threads); using var emb = new ArcFace(recPath, threads);
            while (todo.TryDequeue(out var id))
            {
                try
                {
                    var r = await OneAsync(store, paths, tools, ffmpeg, det, emb, id, fps, outDir, ct);
                    if (r == null) { Interlocked.Increment(ref skipped); lock (outDir) File.AppendAllText(Path.Combine(outDir, "skipped.txt"), id + "\tno sample\n"); }
                    else Interlocked.Increment(ref ok);
                }
                catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or JsonException or HttpRequestException)
                {
                    Interlocked.Increment(ref failed); lock (outDir) File.AppendAllText(Path.Combine(outDir, "failed.txt"), id + "\t" + Redact.Sas(e.Message).Split('\n')[0] + "\n");
                }
                int n = Interlocked.Increment(ref done);
                if (n % 25 == 0 || n == total) Console.Error.WriteLine($"ai faces: {n}/{total} ({ok} ok, {skipped} without a sample, {failed} failed) in {sw.Elapsed.TotalMinutes:F1} min");
            }
        })));
        Console.WriteLine($"ai faces: {ok} written, {skipped} without a sample, {failed} failed, {sw.Elapsed.TotalMinutes:F1} min; output in {outDir}");
        return failed == 0 ? 0 : 1;
    }

    public sealed record ProbeResult(AiFaceResult Result, int Frames, double ExtractSeconds, double ProbeSeconds);

    /// <summary>
    /// 0.13.157: the check's own face probe on an upload's STORED sample (no YouTube, no download): <paramref name="frames"/> (precheck.frames, 60) split evenly over the sample segments,
    /// each segment's frames extracted exactly as the live check extracts them (<see cref="PreCheckFrames.ExtractSampleAsync"/>), numbered on in one folder, then <see cref="AiFaceProbe.FromFramesAsync"/>.
    /// Null: no stored sample (no sample.json, no segments, or a segment that is missing or reads as 0 bytes). Reads only.
    /// </summary>
    public static async Task<ProbeResult?> ProbeAsync(IStore store, Paths paths, Tools tools, NodeConfig cfg, string id, int frames, Scrfd det, ArcFace emb, CancellationToken ct)
    {
        await using var sample = await SheetCommand.SampleSource.OpenAsync(store, paths, id, tools, ct);
        if (sample == null) return null;
        var tmp = Path.Combine(Path.GetTempPath(), "indexnode-aiprobe-" + Guid.NewGuid().ToString("N")[..8]);
        var all = Path.Combine(tmp, "all"); Directory.CreateDirectory(all);
        try
        {
            int n = 0, per = Math.Max(1, frames / Math.Max(1, sample.Segments.Count));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int s = 0; s < sample.Segments.Count; s++)
            {
                var file = sample.Segments[s].File;
                var data = await FrameChunks.ReadAsync(store, paths.Video(id, "sample/" + file), ct);
                if (data == null || data.Length == 0) return null;
                var local = Path.Combine(tmp, "seg" + s + Path.GetExtension(file)); await File.WriteAllBytesAsync(local, data, ct);
                var ex = await PreCheckFrames.ExtractSampleAsync(tools, cfg, local, Path.Combine(tmp, "s" + s), 0, 0, per, 2, _ => { }, new Dictionary<string, double>(), ct);
                for (int k = 0; k < ex.Count; k++) File.Move(Path.Combine(ex.Dir, $"{k:D6}.jpg"), Path.Combine(all, $"{n++:D6}.jpg"));
            }
            double extract = sw.Elapsed.TotalSeconds; sw.Restart();
            var res = await AiFaceProbe.FromFramesAsync(all, n, det, emb, ct);
            return new ProbeResult(res, n, extract, sw.Elapsed.TotalSeconds);
        }
        finally { try { Directory.Delete(tmp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>One upload: null when it has no stored sample.</summary>
    static async Task<int?> OneAsync(IStore store, Paths paths, Tools tools, string ffmpeg, Scrfd det, ArcFace emb, string id, double fps, string outDir, CancellationToken ct)
    {
        await using var sample = await SheetCommand.SampleSource.OpenAsync(store, paths, id, tools, ct);
        if (sample == null) return null;
        var tmp = Path.Combine(Path.GetTempPath(), "indexnode-sfaces-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            if (Probe)
            {
                var pr = await ProbeAsync(store, paths, ToolsRef!, Cfg!, id, new PreCheckSettings().Frames, det, emb, ct) ?? throw new InvalidOperationException($"{id}: a sample segment is missing");
                var res = pr.Result;
                var line = string.Join((char)9, id, res.Score is { } sc ? sc.ToString("0.0000", CultureInfo.InvariantCulture) : "", res.People, res.Faces, pr.Frames, pr.ProbeSeconds.ToString("0.00", CultureInfo.InvariantCulture), pr.ExtractSeconds.ToString("0.00", CultureInfo.InvariantCulture), string.Join(",", res.PersonScores.Select(x => x.ToString("0.000", CultureInfo.InvariantCulture))));
                lock (outDir) File.AppendAllText(Path.Combine(outDir, "probe.tsv"), line + Environment.NewLine);
                return res.Faces;
            }
            var faces = new List<FaceRec>(); var segs = new JsonArray(); int frames = 0;
            for (int s = 0; s < sample.Segments.Count; s++)
            {
                var (file, start, end) = sample.Segments[s];
                var blob = paths.Video(id, "sample/" + file);
                var data = await FrameChunks.ReadAsync(store, blob, ct) ?? throw new InvalidOperationException($"{id}: sample/{file} is missing");
                if (data.Length == 0) throw new InvalidOperationException($"{id}: sample/{file} reads as 0 bytes (a ghost that could not be made readable)");
                var local = Path.Combine(tmp, "seg" + s + Path.GetExtension(file)); await File.WriteAllBytesAsync(local, data, ct);
                if (KeepSegments != null) { Directory.CreateDirectory(KeepSegments); File.Copy(local, Path.Combine(KeepSegments, id + "-seg" + s + Path.GetExtension(file)), true); }   // --keep-segments: for a person to look at the frames
                var dir = Path.Combine(tmp, "f" + s); Directory.CreateDirectory(dir);
                var r = await Proc.RunAsync(ffmpeg, ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-i", local, "-vf", "fps=" + fps.ToString(CultureInfo.InvariantCulture), "-f", "image2", Path.Combine(dir, "%05d.png")], ct);
                if (r.ExitCode != 0) throw new InvalidOperationException($"{id}: ffmpeg could not cut frames of sample/{file} (exit {r.ExitCode})");
                var pngs = Directory.GetFiles(dir, "*.png").OrderBy(p => p, StringComparer.Ordinal).ToList();
                segs.Add(new JsonObject { ["file"] = file, ["start"] = start, ["end"] = end, ["frames"] = pngs.Count });
                for (int k = 0; k < pngs.Count; k++)
                {
                    double t = Math.Round(start + (k + 0.5) / fps, 3);
                    if (t > end + 1) break;
                    var im = InProcessMedia.DecodeImage(await File.ReadAllBytesAsync(pngs[k], ct)); frames++;
                    faces.AddRange(FacesOf(det, emb, im, t));
                }
                File.Delete(local); Directory.Delete(dir, true);
            }
            Group(faces, CastLogic.BuffaloS);
            var fj = new JsonObject
            {
                ["v"] = 1, ["model"] = CastLogic.BuffaloS.Id, ["dim"] = CastLogic.BuffaloS.Dim, ["threshold"] = CastLogic.BuffaloS.Threshold,
                ["source"] = new JsonObject { ["frames"] = $"sample segments at {fps.ToString(CultureInfo.InvariantCulture)} fps", ["rows"] = frames, ["detector"] = "buffalo_s.det_500m.onnx", ["embedder"] = "buffalo_s.w600k_mbf.onnx" },
                ["duration"] = sample.Duration, ["segments"] = segs,
                ["faces"] = new JsonArray(faces.Select((x, i) => (JsonNode?)new JsonObject
                {
                    ["i"] = i, ["t"] = x.T, ["box"] = new JsonArray(Math.Round(x.X, 1), Math.Round(x.Y, 1), Math.Round(x.W, 1), Math.Round(x.H, 1)),
                    ["score"] = Math.Round(x.Score, 3), ["blur"] = x.Blur, ["quality"] = Math.Round(x.Quality, 4), ["cluster"] = x.Cluster,
                }).ToArray()),
            };
            await File.WriteAllBytesAsync(Path.Combine(outDir, id + ".faces.f16"), faces.Count == 0 ? [] : CastStage.FacesF16(faces, CastLogic.BuffaloS.Dim), ct);
            await File.WriteAllTextAsync(Path.Combine(outDir, id + ".faces.json"), fj.ToJsonString(), ct);   // last: its presence marks the upload done
            return faces.Count;
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    /// <summary>The kept faces of one frame, as CastFrames keeps them (height, score, blur, pose filters), embedded and with their quality.</summary>
    public static List<FaceRec> FacesOf(IFaceDetector det, IFaceEmbedder emb, Rgb im, double t)
    {
        int minH = (int)Math.Round(CastLogic.MinHeight * im.H / 854.0);   // the cast filter was tuned on 854-high frames
        var dets = det.Detect(im); var pass = new List<(FaceRec F, Rgb A)>();
        foreach (var d in dets)
        {
            if (d.H < minH || d.Score < CastLogic.MinScore) continue;
            var (yaw, roll) = FaceMath.Pose(d.Kps);
            var f = new FaceRec { T = t, X = d.X, Y = d.Y, W = d.W, H = d.H, Score = d.Score, Yaw = Math.Round(yaw, 3), Roll = Math.Round(roll, 1), Kps = d.Kps, Blur = Math.Round(CastStage.FaceBlur(im, d), 1), Pitch = Math.Round(FaceMath.Pitch(d.Kps), 3) };
            if (f.Blur < CastLogic.MinBlur || f.Yaw > CastLogic.MaxYaw || f.Roll > CastLogic.MaxRoll || Math.Abs(f.Pitch) > CastLogic.MaxPitch) continue;
            pass.Add((f, Imaging.AlignFace(im, d.Kps)));
        }
        if (pass.Count == 0) return [];
        var e = emb.EmbedBatch(pass.Select(x => x.A).ToList());
        for (int i = 0; i < pass.Count; i++) { pass[i].F.Emb = e[i]; pass[i].F.Quality = CastLogic.QualityOf(pass[i].F, im.H); }
        return pass.Select(x => x.F).ToList();
    }

    /// <summary>The cast step's grouping: the best MaxCluster faces clustered exactly at the model's threshold, the rest attached to the nearest centroid within it, then the centroid merge.</summary>
    public static void Group(List<FaceRec> faces, CastModel model)
    {
        if (faces.Count == 0) return;
        var core = faces.OrderByDescending(f => f.Quality).Take(CastStage.MaxCluster).ToList();
        var ids = CastLogic.Cluster(core.Select(f => f.Emb).ToList(), model.Threshold);
        for (int i = 0; i < core.Count; i++) core[i].Cluster = ids[i];
        var cents = core.GroupBy(f => f.Cluster).ToDictionary(g => g.Key, g => CastLogic.Centroid(g.Select(f => f.Emb)));
        foreach (var f in faces.Where(f => f.Cluster < 0))
        {
            int bc = -1; double bd = model.Threshold; foreach (var (c, v) in cents) { var dd = 1 - CastLogic.Cosine(f.Emb, v); if (dd <= bd) { bd = dd; bc = c; } }
            f.Cluster = bc;
        }
        faces.Sort((x, y) => x.T != y.T ? x.T.CompareTo(y.T) : x.X.CompareTo(y.X));
        CastLogic.MergeClusters(faces, model.Merge);
    }
}
