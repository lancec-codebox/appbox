using System.Diagnostics;
using System.Globalization;
using System.Text;
using SherpaOnnx;

namespace IndexNode;

public sealed record AsrChar(double T, string Text);
public sealed record AsrSegment(double Start, double End, string Text, string Language, IReadOnlyList<AsrChar> Chars);

/// <summary>The transcribe step: 16 kHz mono audio, Silero VAD, SenseVoice-Small int8, through the sherpa-onnx .NET package.</summary>
public static class Transcribe
{
    // The managed wrapper does not expose SenseVoice's language; the C API gives the whole result as JSON (with "lang").
    [System.Runtime.InteropServices.DllImport("sherpa-onnx-c-api", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxGetOfflineStreamResultAsJson(IntPtr stream);
    [System.Runtime.InteropServices.DllImport("sherpa-onnx-c-api", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOfflineStreamResultJson(IntPtr json);

    /// <summary>The "lang" of the stream's result ("&lt;|zh|&gt;"), or "" when the native call is unavailable.</summary>
    private static string NativeLang(OfflineStream st) => NativeTags(st).Lang;

    /// <summary>The "lang" and "event" of the stream's result, bare and lower case ("zh", "speech"); "" when absent or the native call is unavailable.</summary>
    internal static (string Lang, string Event) NativeTags(OfflineStream st)
    {
        static string Bare(string? s) => (s ?? "").Trim().Trim('<', '>', '|').ToLowerInvariant();
        try
        {
            var ptr = SherpaOnnxGetOfflineStreamResultAsJson(st.Handle);
            if (ptr == IntPtr.Zero) return ("", "");
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(System.Runtime.InteropServices.Marshal.PtrToStringUTF8(ptr) ?? "{}");
                var r = doc.RootElement;
                return (r.TryGetProperty("lang", out var l) ? l.GetString() ?? "" : "", r.TryGetProperty("event", out var e) ? Bare(e.GetString()) : "");
            }
            finally { SherpaOnnxDestroyOfflineStreamResultJson(ptr); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return ("", ""); }
    }

    public const string ModelName = Protocol.AsrModelName;
    public const int SampleRate = 16000;
    /// <summary>A video is dubbed when more than this share of its speech time is in a language other than Chinese.</summary>
    public const double DubbedShare = 0.5;

    /// <summary>"&lt;|zh|&gt;" -> "zh"; Cantonese ("yue") counts as Chinese for the dubbing rule, see <see cref="IsChinese"/>.</summary>
    public static string LangCode(string? raw)
    {
        var s = (raw ?? "").Trim().Trim('<', '>', '|').ToLowerInvariant();
        return s.Length == 0 || s == "nospeech" ? "und" : s;
    }

    public static bool IsChinese(string lang) => lang is "zh" or "yue";

    /// <summary>
    /// The dubbing rule: the majority language by speech time is <c>speechLanguage</c> (Cantonese is reported as "zh" there, since it is
    /// the same written drama); the video is <c>dubbed</c> when more than half of the speech time is not Chinese. Segments with no
    /// detected language are left out of both counts.
    /// </summary>
    public static (string SpeechLanguage, bool Dubbed) Dubbing(IEnumerable<AsrSegment> segments)
    {
        var secs = new Dictionary<string, double>();
        foreach (var s in segments)
        {
            var l = s.Language; if (l == "und" || l.Length == 0) continue;
            if (l == "yue") l = "zh";
            secs[l] = secs.GetValueOrDefault(l) + Math.Max(0, s.End - s.Start);
        }
        double total = secs.Values.Sum();
        if (total <= 0) return ("und", false);
        var majority = secs.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;
        double nonZh = total - secs.GetValueOrDefault("zh");
        return (majority, nonZh / total > DubbedShare);
    }

    /// <summary>The transcript as shaped cues (<see cref="CueShaper"/>): per-character times from the recogniser tokens where they line up with the text.</summary>
    public static List<ShapeCue> Shape(IEnumerable<AsrSegment> segs, IReadOnlyCollection<string>? glossary = null) =>
        CueShaper.Shape(segs.Select(s => { var t = s.Text.Trim(); return new ShapeCue(s.Start, s.End, t, s.Chars.Count > 0 ? CueShaper.AlignTimes(t, s.Chars.Select(c => (c.T, c.Text)).ToList()) : null); }), glossary);

    public static string Vtt(IEnumerable<AsrSegment> segs) => CueShaper.ToVtt(Shape(segs));

    public static string RawVtt(IEnumerable<AsrSegment> segs)
    {
        var sb = new StringBuilder("WEBVTT\n\n");
        foreach (var s in segs.Where(s => s.Text.Trim().Length > 0))
            sb.Append(OcrCues.Timestamp(s.Start)).Append(" --> ").Append(OcrCues.Timestamp(Math.Max(s.End, s.Start + 0.05))).Append('\n').Append(s.Text.Trim()).Append("\n\n");
        return sb.ToString();
    }

    public static byte[] ToJson(IReadOnlyList<AsrSegment> segs, string speechLanguage, bool dubbed, double audioSeconds, double wallSeconds) =>
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1, model = ModelName, modelFile = Models.AsrModel.File, vad = "silero", language = speechLanguage, dubbed, shape = CueShaper.Stats(Shape(segs)).ToJson(),
            audioSeconds = Math.Round(audioSeconds, 1), seconds = Math.Round(wallSeconds, 1),
            segments = segs.Select(s => new
            {
                start = s.Start, end = s.End, text = s.Text, language = s.Language,
                words = s.Chars.Select(c => new object[] { c.T, c.Text }),
            }),
        });

    /// <summary>16 kHz mono float samples of [start, start+duration) of the file, through ffmpeg (nothing is kept on disk).</summary>
    public static async Task<float[]> ReadAudioAsync(Tools tools, string file, double start, double duration, CancellationToken ct)
    {
        var ffmpeg = await tools.FfmpegAsync(ct);
        var psi = new ProcessStartInfo(ffmpeg) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1" };
        if (start > 0) { args.Add("-ss"); args.Add(start.ToString("F3", CultureInfo.InvariantCulture)); }
        if (duration > 0) { args.Add("-t"); args.Add(duration.ToString("F3", CultureInfo.InvariantCulture)); }
        args.AddRange(["-i", file, "-vn", "-ac", "1", "-ar", "16000", "-f", "f32le", "-"]);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => Proc.Kill(p));
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0) throw new InvalidOperationException("ffmpeg audio extraction failed: " + (await err).Trim());
        var bytes = ms.GetBuffer(); int n = (int)ms.Length / 4;
        var f = new float[n]; Buffer.BlockCopy(bytes, 0, f, 0, n * 4);
        return f;
    }

    private static readonly Dictionary<string, Lazy<OfflineRecognizer>> recognisers = new();
    /// <summary>The SenseVoice recogniser, loaded once per process (per model file and thread count) and used by every worker at once: sherpa-onnx's OfflineRecognizer.Decode takes a stream of its own per call and the ONNX Runtime session under it allows concurrent runs, so no lock. Never disposed by the caller.</summary>
    public static OfflineRecognizer SharedRecognizer(string modelPath, string tokensPath, int threads)
    {
        var key = $"{Path.GetFullPath(modelPath)}|{Math.Max(1, threads)}|{Provider}";
        Lazy<OfflineRecognizer> l;
        lock (recognisers) { recSpecs[key] = (modelPath, tokensPath, threads); if (!recognisers.TryGetValue(key, out l!)) recognisers[key] = l = new Lazy<OfflineRecognizer>(() => NewRecognizer(modelPath, tokensPath, threads), LazyThreadSafetyMode.ExecutionAndPublication); }
        return l.Value;
    }

    static readonly Dictionary<string, (string Model, string Tokens, int Threads)> recSpecs = new();

    /// <summary>0.13.96: disposes the CUDA recognisers (sherpa cannot release only its working memory) and returns how to load each again (the caller does, in the background).</summary>
    public static List<Action> UnloadCudaReloadable()
    {
        var rs = new List<OfflineRecognizer>(); var again = new List<Action>();
        lock (recognisers)
            foreach (var k in recognisers.Keys.Where(k => k.EndsWith("|cuda", StringComparison.Ordinal)).ToList())
            {
                if (recognisers[k].IsValueCreated)
                {
                    rs.Add(recognisers[k].Value);
                    if (recSpecs.TryGetValue(k, out var sp)) again.Add(() => { using (StepDevice.Use("cuda")) SharedRecognizer(sp.Model, sp.Tokens, sp.Threads); });
                }
                recognisers.Remove(k);
            }
        foreach (var r in rs) try { r.Dispose(); } catch { }
        return again;
    }

    /// <summary>Disposes the shared recognisers (a batch does this after the transcribe stage).</summary>
    public static int UnloadRecognizers(bool cudaOnly = false)
    {   // 0.13.96: cudaOnly: only the recognisers on the card
        List<OfflineRecognizer> rs = new();
        lock (recognisers)
        {
            foreach (var k in recognisers.Keys.Where(k => !cudaOnly || k.EndsWith("|cuda", StringComparison.Ordinal)).ToList())
            { if (recognisers[k].IsValueCreated) rs.Add(recognisers[k].Value); recognisers.Remove(k); }
        }
        foreach (var r in rs) try { r.Dispose(); } catch { }
        return rs.Count;
    }

    static OfflineRecognizer NewRecognizer(string modelPath, string tokensPath, int threads)
    {
        var rc = new OfflineRecognizerConfig();
        rc.ModelConfig.SenseVoice.Model = modelPath;
        rc.ModelConfig.SenseVoice.Language = "auto";
        rc.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        rc.ModelConfig.Tokens = tokensPath;
        rc.ModelConfig.NumThreads = Math.Max(1, threads);
        rc.ModelConfig.Provider = Provider;
        rc.ModelConfig.Debug = 0;
        return new OfflineRecognizer(rc);
    }

    /// <summary>0.13.83: the sherpa-onnx provider: "cuda" when the node runs on CUDA (the GPU build ships sherpa's CUDA package), else "cpu".</summary>
    public static string Provider => OrtOptions.Cuda ? "cuda" : "cpu";

    /// <summary>0.13.83: on CUDA, segments are decoded in batches of at most this much audio (longest first, so a batch pads little). A T4 (16 GB) took
    /// 14 x 30 s at once and ran out of memory at 112 x 30 s.</summary>
    public static double GpuBatchSeconds = 240; public static int GpuBatchMax = 64;
    /// <summary>0.13.93: batches that came back all empty (a decode sherpa failed and swallowed) and were decoded again one segment at a time.</summary>
    public static int EmptyBatchRetries;

    /// <summary>The order and grouping of segments for batched decoding: indices longest first, cut into batches of at most <paramref name="maxSeconds"/>
    /// of audio and <paramref name="maxCount"/> segments (a single longer segment is a batch of its own).</summary>
    public static List<List<int>> Batches(IReadOnlyList<int> lengths, double maxSeconds, int maxCount)
    {
        var order = Enumerable.Range(0, lengths.Count).OrderByDescending(i => lengths[i]).ThenBy(i => i).ToList();
        var batches = new List<List<int>>(); var cur = new List<int>(); double secs = 0;
        foreach (var i in order)
        {
            double s = lengths[i] / (double)SampleRate;
            if (cur.Count > 0 && (secs + s > maxSeconds || cur.Count >= maxCount)) { batches.Add(cur); cur = []; secs = 0; }
            cur.Add(i); secs += s;
        }
        if (cur.Count > 0) batches.Add(cur);
        return batches;
    }

    static VoiceActivityDetector NewVad(string vadPath)
    {
        var vc = new VadModelConfig();
        vc.SileroVad.Model = vadPath;
        vc.SileroVad.Threshold = 0.5f;
        vc.SileroVad.MinSilenceDuration = 0.5f;
        vc.SileroVad.MinSpeechDuration = 0.25f;
        vc.SileroVad.MaxSpeechDuration = 20f;
        vc.SampleRate = SampleRate;
        vc.NumThreads = 1;
        return new VoiceActivityDetector(vc, 60);
    }

    /// <summary>The segment's result as an AsrSegment (null when it read nothing): character times are the segment start plus the token times.</summary>
    static AsrSegment? ToSegment(OfflineStream st, double start, double end)
    {
        var r = st.Result; var text = r.Text.Trim();
        if (text.Length == 0) return null;
        var chars = new List<AsrChar>();
        if (r.Tokens != null && r.Timestamps != null)
            for (int i = 0; i < Math.Min(r.Tokens.Length, r.Timestamps.Length); i++) chars.Add(new AsrChar(Math.Round(start + r.Timestamps[i], 3), r.Tokens[i]));
        return new AsrSegment(Math.Round(start, 3), Math.Round(end, 3), text, LangCode(NativeLang(st)), chars);
    }

    /// <summary>
    /// The parallel transcribe: voice detection runs on <paramref name="workers"/> pieces of the audio at once (each piece read 25 s past its end, longer
    /// than the longest segment, so a sentence crossing a cut is finished by the piece it started in; the next piece drops what it overlaps), then
    /// <paramref name="workers"/> recognisers of <paramref name="threadsPer"/> threads take the segments from one queue, <paramref name="batch"/> at a time.
    /// Same models and settings as <see cref="Run"/>.
    /// </summary>
    /// <summary>Voice detection in parallel: each piece's detector starts this long before the piece (grid-aligned), and pieces are at least PieceSeconds long.
    /// On the 10-min window (1-min pieces): no warm-up 18.6% CER against the burned-in subtitles, 60 s 17.7%, one sequential pass 17.1%.</summary>
    public static int WarmUpSeconds = 60, PieceSeconds = 600;
    public static bool SharedModel = true; // one loaded model serves every worker (same text as separate copies, no 5 s / 3 GB of loading)

    /// <summary>The audio of the whole file read by <paramref name="parts"/> ffmpeg processes at once (each seeks to its part), joined.</summary>
    public static async Task<float[]> ReadAudioParallelAsync(Tools tools, string file, double duration, int parts, CancellationToken ct)
    {
        parts = Math.Max(1, Math.Min(parts, (int)(duration / 60)));
        if (parts == 1) return await ReadAudioAsync(tools, file, 0, 0, ct);
        var cuts = Enumerable.Range(0, parts + 1).Select(k => Math.Round(duration * k / parts)).ToArray();
        var got = await Task.WhenAll(Enumerable.Range(0, parts).Select(k => ReadAudioAsync(tools, file, cuts[k], k == parts - 1 ? 0 : cuts[k + 1] - cuts[k], ct)));
        // each part is cut to exactly its sample count (the last keeps what it has), so the parts join without a gap or an overlap
        var lens = Enumerable.Range(0, parts).Select(k => k == parts - 1 ? got[k].Length : Math.Min(got[k].Length, (int)((cuts[k + 1] - cuts[k]) * SampleRate))).ToArray();
        var all = new float[lens.Sum()]; int o = 0;
        for (int k = 0; k < parts; k++) { Array.Copy(got[k], 0, all, o, lens[k]); o += lens[k]; }
        return all;
    }

    public static List<AsrSegment> RunParallel(string modelPath, string tokensPath, string vadPath, float[] audio, int workers, int threadsPer, int batch, Action<string> progress, CancellationToken ct, double offset = 0)
    {
        const int window = 512; int overlap = 25 * SampleRate, warm = WarmUpSeconds * SampleRate; var wall = Stopwatch.StartNew();
        // pieces of at least PieceSeconds: the detector carries memory across the track, so each cut changes the segmentation for a while after it
        int pieces = Math.Max(1, Math.Min(workers, audio.Length / (PieceSeconds * SampleRate)));
        var bounds = Enumerable.Range(0, pieces + 1).Select(k => k == pieces ? audio.Length : (int)((long)audio.Length * k / pieces / window * window)).ToArray();
        // the recognisers load while voice detection runs (12 copies of the 234 MB model took ~5.5 s)
        // SharedModel: one loaded recogniser, called from every worker at once (ONNX Runtime sessions allow concurrent runs; each stream is its own)
        int nrec = SharedModel ? 1 : Math.Max(1, workers); var recs = new OfflineRecognizer[nrec]; long loadTicks = Stopwatch.GetTimestamp();
        // 0.13.98: on the card the recogniser is taken inside the GPU section (after voice detection); the background reload after the last section has it loaded already
        bool onCard = Provider == "cuda";
        var loading = onCard ? Task.CompletedTask : Task.Run(() => Parallel.For(0, nrec, i => recs[i] = SharedModel ? SharedRecognizer(modelPath, tokensPath, threadsPer) : NewRecognizer(modelPath, tokensPath, threadsPer)), ct);
        var found = new List<(int Start, float[] Samples)>[pieces];
        Parallel.For(0, pieces, new ParallelOptions { MaxDegreeOfParallelism = pieces, CancellationToken = ct }, k =>
        {
            using var vad = NewVad(vadPath); var list = found[k] = []; var chunk = new float[window];
            // the detector starts WarmUpSeconds before the piece (its memory settles; what it finds there is dropped) and reads 25 s past the piece's end
            int s0 = Math.Max(0, bounds[k] - warm) / window * window, s1 = k == pieces - 1 ? audio.Length : Math.Min(audio.Length, bounds[k + 1] + overlap);
            void Drain() { while (!vad.IsEmpty()) { var seg = vad.Front(); vad.Pop(); int st = s0 + (int)seg.Start; if (st >= bounds[k] && (k == pieces - 1 || st < bounds[k + 1])) list.Add((st, seg.Samples)); } }
            for (int pos = s0; pos < s1; pos += window)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(window, s1 - pos);
                if (n < window) { Array.Clear(chunk); Array.Copy(audio, pos, chunk, 0, n); } else Array.Copy(audio, pos, chunk, 0, window);
                vad.AcceptWaveform(chunk); Drain();
            }
            vad.Flush(); Drain();
        });
        var segs = new List<(int Start, float[] Samples)>();
        foreach (var piece in found)
            foreach (var s in piece.OrderBy(x => x.Start))
                if (segs.Count == 0 || s.Start >= segs[^1].Start + segs[^1].Samples.Length) segs.Add(s); // a piece's first segment may be the tail of the previous piece's last one
        double vadSecs = wall.Elapsed.TotalSeconds, speech = segs.Sum(s => s.Samples.Length) / (double)SampleRate;
        progress($"voice detection: {segs.Count} segments, {speech:F0}s of speech in {vadSecs:F1}s ({pieces} pieces)");

        var section = onCard ? GpuGate.SectionSync(OrtOptions.Device, "transcribe", ct) : null;
        try
        {
        if (onCard) { loadTicks = Stopwatch.GetTimestamp(); for (int i = 0; i < nrec; i++) recs[i] = SharedModel ? SharedRecognizer(modelPath, tokensPath, threadsPer) : NewRecognizer(modelPath, tokensPath, threadsPer); }
        loading.Wait(ct); double loadSecs = (Stopwatch.GetTimestamp() - loadTicks) / (double)Stopwatch.Frequency, waitLoad = wall.Elapsed.TotalSeconds - vadSecs;
        var res = new AsrSegment?[segs.Count]; int next = -1, done = 0; batch = Math.Max(1, batch); long decodeSum = 0;
        // 0.13.83: on CUDA one recogniser decodes batches by audio length (longest first); on the CPU the workers take fixed-size batches in order, as before
        bool gpu = Provider == "cuda";
        var plan = gpu ? Batches(segs.Select(s => s.Samples.Length).ToList(), GpuBatchSeconds, GpuBatchMax) : null;
        int decoders = gpu ? 1 : Math.Max(1, workers);
        Parallel.For(0, decoders, new ParallelOptions { MaxDegreeOfParallelism = decoders, CancellationToken = ct }, w =>
        {
            var rec = recs[SharedModel ? 0 : w];
            while (true)
            {
                var idx = new List<int>(); int i;
                if (plan != null) { int b = Interlocked.Increment(ref next); if (b < plan.Count) idx.AddRange(plan[b]); }
                else while (idx.Count < batch && (i = Interlocked.Increment(ref next)) < segs.Count) idx.Add(i);
                if (idx.Count == 0) break;
                ct.ThrowIfCancellationRequested();
                var streams = idx.Select(j => { var st = rec.CreateStream(); st.AcceptWaveform(SampleRate, segs[j].Samples); return st; }).ToList();
                long d0 = Stopwatch.GetTimestamp(); if (streams.Count == 1) rec.Decode(streams[0]); else rec.Decode(streams); Interlocked.Add(ref decodeSum, Stopwatch.GetTimestamp() - d0);
                if (streams.Count > 1 && streams.All(s => s.Result.Text.Trim().Length == 0))
                {   // 0.13.93: sherpa catches a failed batch decode itself ("Caught exception ... Return an empty result", e.g. a CUDA arena that cannot grow) and hands back empty
                    // text for every stream: speech segments the voice detection found do not all come back empty. Decode them again one at a time (a fraction of the memory).
                    Log.Info($"transcribe: a batch of {streams.Count} speech segments came back empty (a failed decode): decoding them one at a time");
                    foreach (var s in streams) s.Dispose();
                    streams = idx.Select(j => { var st = rec.CreateStream(); st.AcceptWaveform(SampleRate, segs[j].Samples); rec.Decode(st); return st; }).ToList();
                    Interlocked.Increment(ref EmptyBatchRetries);
                }
                for (int q = 0; q < idx.Count; q++)
                {
                    var (s0, sm) = segs[idx[q]]; double start = offset + (double)s0 / SampleRate;
                    res[idx[q]] = ToSegment(streams[q], start, start + (double)sm.Length / SampleRate);
                    streams[q].Dispose();
                }
                int n = Interlocked.Add(ref done, idx.Count);
                if (n / 200 != (n - idx.Count) / 200 || n == segs.Count) progress($"recognition: {n}/{segs.Count} segments");
            }
        });
        if (!SharedModel) foreach (var rr in recs) rr.Dispose(); // the shared one lives as long as the process
        Log.Info($"transcribe: provider {Provider}, {(SharedModel ? "one shared model, " : "")}voice detection {vadSecs:F1}s ({pieces} pieces), recognition {wall.Elapsed.TotalSeconds - vadSecs:F1}s ({segs.Count} segments, {speech:F0}s of speech; {(plan != null ? $"1 recogniser, {plan.Count} batches of <= {GpuBatchSeconds:F0}s" : $"{workers} recognisers x {threadsPer} thread(s), batch {batch}")}), wall {wall.Elapsed.TotalSeconds:F1}s; model load {loadSecs:F1}s (alongside voice detection; {waitLoad:F1}s waited after it), decode time summed over recognisers {decodeSum / (double)Stopwatch.Frequency:F1}s");
        return res.Where(r => r != null).Select(r => r!).ToList();
        }
        finally { section?.Dispose(); }
    }

    public const double LanguageChunkSeconds = 15;

    /// <summary>
    /// Language ID for the download pre-check, no VAD: the audio is cut into ~15 s chunks, tried from the middle outwards, each one SenseVoice pass. Each chunk is reported with SenseVoice's own audio-event tag
    /// and language token (language "und" for nospeech or empty text). Stops once <paramref name="langSeconds"/> of audio has been tagged Speech with a language (<= 0: no limit) or the window runs out.
    /// The verdict (<see cref="PreCheck.LanguageVerdict"/>) counts only Speech chunks, so music cannot make a language call.
    /// </summary>
    public static List<LangChunk> LanguageId(string modelPath, string tokensPath, float[] audio, int threads, double langSeconds, CancellationToken ct)
    {
        int size = (int)(LanguageChunkSeconds * SampleRate); double total = audio.Length / (double)SampleRate, mid = total / 2;
        var chunks = new List<(int Pos, int Len)>();
        for (int p = 0; p < audio.Length; p += size) { int n = Math.Min(size, audio.Length - p); if (n >= 2 * SampleRate || chunks.Count == 0) chunks.Add((p, n)); }
        var rec = SharedRecognizer(modelPath, tokensPath, threads); var res = new List<LangChunk>(); double got = 0;
        foreach (var (pos, len) in chunks.OrderBy(c => Math.Abs((c.Pos + c.Len / 2.0) / SampleRate - mid)))
        {
            if (langSeconds > 0 && got >= langSeconds) break;
            ct.ThrowIfCancellationRequested();
            var st = rec.CreateStream(); st.AcceptWaveform(SampleRate, audio.AsSpan(pos, len).ToArray()); rec.Decode(st);
            var text = st.Result.Text.Trim(); var (l, ev) = NativeTags(st); var lang = LangCode(l); st.Dispose();
            if (text.Length == 0) lang = "und";
            double secs = len / (double)SampleRate;
            res.Add(new LangChunk(Math.Round(pos / (double)SampleRate, 3), secs, ev, lang));
            if (ev == "speech" && lang != "und") got += secs;
        }
        return res.OrderBy(c => c.Start).ToList();
    }

    /// <summary>The pre-check's rule: the majority language by speech time (Cantonese counts as zh); dubbed = the majority is not zh/yue. (null, false) when nothing was recognised.</summary>
    public static (string? Language, bool Dubbed, double SpeechSeconds) Majority(IEnumerable<AsrSegment> segments)
    {
        var secs = new Dictionary<string, double>();
        foreach (var s in segments) { var l = s.Language; if (l == "und" || l.Length == 0) continue; if (l == "yue") l = "zh"; secs[l] = secs.GetValueOrDefault(l) + Math.Max(0, s.End - s.Start); }
        if (secs.Count == 0) return (null, false, 0);
        var maj = secs.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;
        return (maj, !IsChinese(maj), secs.Values.Sum());
    }

    /// <summary>Segments by Silero VAD, each recognised by SenseVoice; the character times are the segment start plus the token times.</summary>
    public static List<AsrSegment> Run(string modelPath, string tokensPath, string vadPath, float[] audio, int threads, Action<string> progress, CancellationToken ct, double offset = 0)
    {
        var rc = new OfflineRecognizerConfig();
        rc.ModelConfig.SenseVoice.Model = modelPath;
        rc.ModelConfig.SenseVoice.Language = "auto";
        rc.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        rc.ModelConfig.Tokens = tokensPath;
        rc.ModelConfig.NumThreads = Math.Max(1, threads);
        rc.ModelConfig.Provider = Provider;   // 0.13.83
        rc.ModelConfig.Debug = 0;
        using var rec = new OfflineRecognizer(rc);

        var vc = new VadModelConfig();
        vc.SileroVad.Model = vadPath;
        vc.SileroVad.Threshold = 0.5f;
        vc.SileroVad.MinSilenceDuration = 0.5f;
        vc.SileroVad.MinSpeechDuration = 0.25f;
        vc.SileroVad.MaxSpeechDuration = 20f;
        vc.SampleRate = SampleRate;
        vc.NumThreads = 1;
        using var vad = new VoiceActivityDetector(vc, 60);

        var segs = new List<AsrSegment>();
        long tVad = 0, tRec = 0, tPost = 0; double speech = 0; var wall = Stopwatch.StartNew();
        string Times() => $"voice detection {tVad / (double)Stopwatch.Frequency:F1}s, recognition {tRec / (double)Stopwatch.Frequency:F1}s ({segs.Count} segments, {speech:F0}s of speech), results {tPost / (double)Stopwatch.Frequency:F1}s, wall {wall.Elapsed.TotalSeconds:F1}s";
        void Drain()
        {
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                vad.Pop();
                long r0 = Stopwatch.GetTimestamp();
                var st = rec.CreateStream();
                st.AcceptWaveform(SampleRate, seg.Samples);
                rec.Decode(st);
                long r1 = Stopwatch.GetTimestamp(); tRec += r1 - r0; speech += seg.Samples.Length / (double)SampleRate;
                var r = st.Result;
                double start = offset + (double)seg.Start / SampleRate, end = start + (double)seg.Samples.Length / SampleRate;
                var text = r.Text.Trim();
                if (text.Length == 0) continue;
                var chars = new List<AsrChar>();
                if (r.Tokens != null && r.Timestamps != null)
                    for (int i = 0; i < Math.Min(r.Tokens.Length, r.Timestamps.Length); i++) chars.Add(new AsrChar(Math.Round(start + r.Timestamps[i], 3), r.Tokens[i]));
                segs.Add(new AsrSegment(Math.Round(start, 3), Math.Round(end, 3), text, LangCode(NativeLang(st)), chars));
                tPost += Stopwatch.GetTimestamp() - r1;
            }
        }
        const int window = 512; var chunk = new float[window];
        for (int pos = 0; pos < audio.Length; pos += window)
        {
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(window, audio.Length - pos);
            if (n < window) { Array.Clear(chunk); Array.Copy(audio, pos, chunk, 0, n); } else Array.Copy(audio, pos, chunk, 0, window);
            long v0 = Stopwatch.GetTimestamp(); vad.AcceptWaveform(chunk); tVad += Stopwatch.GetTimestamp() - v0;
            if (pos % (window * 1000) == 0) { Drain(); progress($"{(offset + (double)pos / SampleRate) / 60:F1} min of audio; {Times()}"); }
        }
        long f0 = Stopwatch.GetTimestamp(); vad.Flush(); tVad += Stopwatch.GetTimestamp() - f0;
        Drain();
        Log.Info($"transcribe: {Times()}");
        return segs;
    }
}
