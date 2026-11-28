using System.Diagnostics;
using System.Text.Json;

namespace IndexNode;

/// <summary>
/// The stages as single functions, shared by the job path (ProcessStage) and `indexnode stages run`, so a local or canary run
/// executes exactly what production executes. Each writes its outputs through <paramref name="put"/> (store-relative names).
/// </summary>
public static class StageSteps
{
    public delegate Task Put(string name, byte[] data, string contentType);

    static string TypeOf(string f) => f.EndsWith(".json") ? "application/json" : f.EndsWith(".jpg") ? "image/jpeg" : f.EndsWith(".vtt") ? "text/vtt" : "application/octet-stream";

    /// <summary>Speech to Chinese text: audio read in parallel parts, voice detection on pieces, segments decoded by <paramref name="threads"/> workers sharing one model.</summary>
    public static async Task<string> TranscribeAsync(Tools tools, HttpClient http, string video, double duration, int threads, Put put, Action<string> progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var m = await Models.EnsureAsync(OrtOptions.Cuda ? Models.AsrModelFp32 : Models.AsrModel, http, ct); var tk = await Models.EnsureAsync(Models.AsrTokens, http, ct); var vad = await Models.EnsureAsync(Models.Vad, http, ct);   // 0.13.83: fp32 on CUDA
        if (duration <= 0) duration = await Frames.DurationAsync(tools, video, ct);
        var audio = await Transcribe.ReadAudioParallelAsync(tools, video, duration, threads, ct);
        progress($"audio read in {sw.Elapsed.TotalSeconds:F1}s ({audio.Length / (double)Transcribe.SampleRate:F0}s)");
        var segs = Transcribe.RunParallel(m, tk, vad, audio, Math.Max(1, threads), 1, 1, progress, ct);
        var (lang, dubbed) = Transcribe.Dubbing(segs);
        await put("asr/" + Transcribe.ModelName + ".zh.vtt", System.Text.Encoding.UTF8.GetBytes(Transcribe.Vtt(segs)), "text/vtt");
        await put("asr/" + Transcribe.ModelName + ".zh.json", Transcribe.ToJson(segs, lang, dubbed, audio.Length / (double)Transcribe.SampleRate, sw.Elapsed.TotalSeconds), "application/json");
        return $"{segs.Count} segments, language {lang}, dubbed {dubbed}, {sw.Elapsed.TotalSeconds:F1}s";
    }

    /// <summary>Burned-in subtitles: find the band, read it every 0.5 s with the style gate, at most <paramref name="threads"/> parts at once.</summary>
    public static async Task<string> TextAsync(Tools tools, HttpClient http, string video, double duration, int threads, Put put, Action<string> progress, CancellationToken ct, string? tapId = null)
    {
        var sw = Stopwatch.StartNew();
        var det = await Models.EnsureAsync(Models.OcrDet, http, ct); var rec = await Models.EnsureAsync(Models.OcrRec, http, ct); var dict = await Models.EnsureAsync(Models.OcrDict, http, ct);
        if (duration <= 0) duration = await Frames.DurationAsync(tools, video, ct);
        var (w, h) = await OcrSubs.SizeAsync(tools, video, ct);
        int workers = Math.Max(1, threads);
        // 0.13.94: the frames step on this node may have found the band and decoded it already (OcrBandTap); anything that does not match and OCR decodes the video itself
        var tap = tapId != null && OcrBandTap.On ? OcrBandTap.Load(tapId, w, h, duration) : null;
        if (tapId != null) Log.Info($"ocrsubs {tapId}: {(tap == null ? "no band from the frames step's decode: decoding the video" : tap.NoBand ? "the frames step found no subtitle band" : $"the band from the frames step's decode ({tap.Parts.Count} parts)")}");
        OcrResult res;
        var section = await GpuGate.SectionAsync(OrtOptions.Device, "ocrsubs", ct);   // 0.13.98: the band search and the reading; the result files are written after it
        try
        {
        var band = tap != null ? (tap.NoBand ? null : ((int Y, int H)?)(tap.Y, tap.H)) : await OcrSubs.FindBandAsync(tools, det, rec, dict, video, w, h, 0, duration, workers, _ => { }, ct);
        if (band == null) { progress("no subtitle band: no burned-in subtitles"); res = new OcrResult([], [], 0, 0, w, 0, 0); }
        else
        {
            progress($"subtitle band y={band.Value.Y} h={band.Value.H} in {sw.Elapsed.TotalSeconds:F1}s");
            res = await OcrSubs.ReadAsync(tools, video, det, rec, dict, w, h, band.Value.Y, band.Value.H, 0, duration, workers, progress, ct, exactSegments: true, bandParts: tap?.Parts.ToList());
        }
        }
        finally { section?.Dispose(); if (tapId != null) OcrBandTap.Delete(tapId); }
        var enc = System.Text.Encoding.UTF8;
        await put("ocr/subs.zh.vtt", enc.GetBytes(OcrCues.ToVtt(res.Zh, false)), "text/vtt");
        await put("ocr/subs.zh-Hans.vtt", enc.GetBytes(OcrCues.ToVtt(res.Zh, true)), "text/vtt");
        await put("ocr/lines.json", OcrCues.ToJson(res.Zh, res.En, res.BandY, res.BandH, res.Width), "application/json");
        if (res.En.Count > 0) await put("ocr/subs.en.vtt", enc.GetBytes(OcrCues.ToVtt(res.En, false)), "text/vtt");
        return $"{res.Zh.Count} zh cues, {res.En.Count} en cues, {sw.Elapsed.TotalSeconds:F1}s";
    }

    /// <summary>0.13.94: the subtitle band for the frames step's decode to write (OcrBandTap): the OCR step's own band search, run before the frames decode. Null when the shared decode
    /// is off or this ffmpeg cannot write the lossless band; a tap with NoBand when the video has no burned-in subtitles.</summary>
    public static async Task<OcrBandTap?> BandTapAsync(Tools tools, HttpClient http, string video, double duration, int threads, string id, CancellationToken ct)
    {
        if (!OcrBandTap.On || !await OcrBandTap.EncoderAvailableAsync(await tools.FfmpegAsync(ct), ct)) return null;
        var sw = Stopwatch.StartNew();
        var det = await Models.EnsureAsync(Models.OcrDet, http, ct); var rec = await Models.EnsureAsync(Models.OcrRec, http, ct); var dict = await Models.EnsureAsync(Models.OcrDict, http, ct);
        if (duration <= 0) duration = await Frames.DurationAsync(tools, video, ct);
        var (w, h) = await OcrSubs.SizeAsync(tools, video, ct);
        var band = await OcrSubs.FindBandAsync(tools, det, rec, dict, video, w, h, 0, duration, Math.Max(1, threads), _ => { }, ct);
        OcrBandTap.Delete(id); Directory.CreateDirectory(OcrBandTap.DirFor(id));
        Log.Info($"frames {id}: subtitle band for the OCR step {(band == null ? "not found" : $"y={band.Value.Y} h={band.Value.H}")} in {sw.Elapsed.TotalSeconds:F1}s");
        return new OcrBandTap { Y = band?.Y ?? 0, H = band?.H ?? 0, SrcW = w, SrcH = h, Duration = duration, NoBand = band == null, Dir = OcrBandTap.DirFor(id) };
    }

    /// <summary>Faces from the stored frames (one per shot, buffalo_s), plus the credits read from the stored frames of the first and last 3 minutes.</summary>
    public static async Task<string> CastAsync(Tools tools, HttpClient http, ChunkDir frames, byte[]? shots, double duration, int threads, string work, Put put, Action<string> progress, CancellationToken ct,
        string? det = null, string? rec = null, string? alsoRec = null, byte[]? ocrLines = null)
    {
        var sw = Stopwatch.StartNew();
        if (det == null || rec == null) { var s = await Models.EnsureBuffaloSAsync(http, ct); det ??= s.Det; rec ??= s.Rec; }
        var cm = CastLogic.BuffaloS; var outDir = Path.Combine(work, "cast-out"); if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
        var msg = await CastFrames.RunAsync(tools, frames, shots, outDir, new CastFrames.Settings(det, rec, cm.Id, cm.Threshold, cm.Merge, Math.Max(1, threads), AlsoRec: alsoRec), progress, ct, null, ocrLines);
        // 0.13.87 (owner 2026-11-27: "I don't think credits is really worth it for ocr. Ultimately actual attribution has to be handled by describe anyway"):
        // no credits OCR and no cast/credits.json unless CastStage.Credits is set; describe reads credits.json only when it exists
        List<(double Start, double End, string Text)> credits = [];
        if (CastStage.Credits)
        {
            credits = await CastFrames.CreditsAsync(tools, http, frames, duration, Math.Max(1, threads), progress, ct);
            await File.WriteAllTextAsync(Path.Combine(outDir, "cast", "credits.json"), JsonSerializer.Serialize(new { v = 1, source = "frames", lines = credits.Select(c => new { start = c.Start, end = c.End, text = c.Text }) }), ct);
        }
        foreach (var f in Directory.GetFiles(Path.Combine(outDir, "cast"))) await put("cast/" + Path.GetFileName(f), await File.ReadAllBytesAsync(f, ct), TypeOf(f));
        return $"{msg}{(CastStage.Credits ? $", {credits.Count} credit lines" : "")}, {sw.Elapsed.TotalSeconds:F1}s";
    }

    /// <summary>English subtitles from the Chinese (OCR or transcript) with a glossary: subs/ai/en.vtt and en.json. Skipped when the source text and the glossary seed are unchanged (unless <paramref name="force"/>).</summary>
    public static async Task<string> TranslateAsync(IChat chat, AiConfig ai, IJobSource src, Put put, bool force, Action<string> progress, CancellationToken ct, bool readExisting = true)
    {
        var input = await Translate.GatherAsync(src, ct);
        var existing = force || !readExisting ? null : await src.ReadAsync(Translate.OutJson, ct);
        var r = await Translate.RunAsync(chat, ai, input, existing, force, progress, ct);
        if (r.Skipped) return "skipped: " + r.Reason;
        await put(Translate.OutVtt, r.Vtt!, "text/vtt");
        await put(Translate.OutJson, r.Json!, "application/json");
        return $"{r.Stats!.Cues} cues, {r.Batches} batches, {r.Calls} AI calls, {r.Seconds:F1}s, shaping over6s {r.Stats.Over6s} overChars {r.Stats.OverChars} overlaps {r.Stats.Overlaps} shortRead {r.Stats.ShortRead}";
    }

    /// <summary>True when the job's frames are the JPEG chunks with a shot list (0.7 frames): cast can read them instead of the video.</summary>
    public static bool FramesAreJpeg(ChunkDir frames, byte[]? shots) => frames.Container == "mjpeg" && shots != null;

    /// <summary>The A/V offset from the OCR subtitles against the transcript; null when either is missing.</summary>
    public static async Task<SyncResult?> SyncAsync(byte[]? lines, byte[]? asr, Put put)
    {
        if (lines == null || asr == null || AvSync.FromFiles(lines, asr) is not { } r) return null;
        await put("sync.json", AvSync.ToJson(r), "application/json");
        return r;
    }
}
