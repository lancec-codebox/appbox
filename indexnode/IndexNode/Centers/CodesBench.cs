using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.203 (owner 2026-12-13): `indexnode search codes-bench --dir &lt;local folder&gt; [--sync] [--cap-gb 6] [--threads 1,4,N] [--frames 60] [--k 10] [--runs 3] [--out file.json]`:
/// the streamed codes scan timed on a local copy of the codes log. `--sync` reads the codes segments the loaded search index points at from the store ONCE (a single pass, refused over `--cap-gb`)
/// into &lt;dir&gt; under their store names; nothing is written to the store. Then one scan per run is made over that copy (a <see cref="LocalStore"/>, the same <see cref="StreamedCodesScan"/> code as the check server)
/// with a query sample shaped like the check's (`--frames` real codes taken from the log, half with a few bits flipped = near copies, half with many flipped = no copy), for each thread count; the hits of every run
/// must be identical to the first run's. Reports the scan's compare, read wait and total seconds.
/// </summary>
public static class CodesBench
{
    public static async Task<int> RunAsync(Args a)
    {
        var dir = Path.GetFullPath(a.Get("dir") ?? throw new ArgumentException("codes-bench --dir <local folder>"));
        Directory.CreateDirectory(dir);
        var (cfg, store, paths, _) = CentersCommands.OpenStore(a);
        var ct = CancellationToken.None;
        StoreMeter.Current.Limits = new StorageLimits { MaxPerMinPerLane = 5000, MaxPerStep = 100000, MaxFailuresPerMin = 1000 };   // a bench reads on purpose: the breaker is for the nodes
        if (a.Has("check-bench")) return await CheckBenchAsync(a, cfg, store, paths, dir);
        if (a.Has("starve-bench")) return await StarveBenchAsync(a, cfg, store, paths, dir);
        if (a.Get("fetch-samples") is { } outDir) return await FetchSamplesAsync(a, store, paths, outDir, ct);
        var idx = await SearchData.LoadAsync(store, paths, null, ct) ?? throw new InvalidOperationException("no search index");
        var segs = idx.Uploads.Select(u => FrameCodes.ParsePointer(u.Codes)).Where(p => p != null).Select(p => p!.Value.Segment).Distinct().OrderBy(s => s).ToList();
        var names = segs.Select(s => FrameCodes.Segment(paths, idx.MeanVersion, s)).ToList();
        Console.WriteLine($"index v{idx.Version}: {idx.Uploads.Count} uploads, mean v{idx.MeanVersion}, codes in {names.Count} segment(s): {string.Join(", ", names)}");
        if (a.Has("sync"))
        {
            long cap = (long)((a.Get("cap-gb") is { } cg ? double.Parse(cg, System.Globalization.CultureInfo.InvariantCulture) : 6.0) * (1L << 30));
            var lens = new List<long>();
            foreach (var n in names) lens.Add((await store.GetAppendInfoAsync(n, ct))?.Length ?? throw new FileNotFoundException(n));
            long need = 0; for (int i = 0; i < names.Count; i++) { var f = Path.Combine(dir, names[i]); long have = File.Exists(f) ? new FileInfo(f).Length : 0; need += Math.Max(0, lens[i] - Math.Min(have, lens[i])); }
            if (lens.Sum() > cap) throw new InvalidOperationException($"the codes are {lens.Sum() / 1048576.0:N0} MB, over --cap-gb ({cap / 1048576.0:N0} MB): nothing read");
            Console.WriteLine($"sync: {lens.Sum() / 1048576.0:N0} MB in the store, {need / 1048576.0:N0} MB to read (one pass)");
            var sw0 = Stopwatch.StartNew();
            for (int i = 0; i < names.Count; i++) await DownloadAsync(store, names[i], Path.Combine(dir, names[i]), lens[i], ct);
            Console.WriteLine($"sync done in {sw0.Elapsed.TotalSeconds:F1}s");
        }
        if (a.Get("read-sweep") is { } sweep)   // 2026-12-13: the store's read rate alone: the real store, compare off, one pass per "inFlight:chunkMB"
        {
            var qs0 = new List<ulong[]> { new ulong[FrameCodes.Words] }; var rs = new JsonArray();
            foreach (var spec in sweep.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var pr = spec.Split(':'); int fl = int.Parse(pr[0]), mb = int.Parse(pr[1]);
                var scan = new StreamedCodesScan(store, paths) { InFlight = fl, ChunkBytes = mb << 20, CompareOff = true };
                var (_, info) = await scan.NearestAsync(idx, qs0, 10, ct);
                double mbps = info.ReadMs > 0 ? info.Bytes / 1048576.0 / (info.ReadMs / 1000) : 0;
                Console.WriteLine($"read only, inFlight {fl,2}, chunk {mb,3} MB: {info.Bytes / 1048576.0:N0} MB in {info.ScanMs / 1000:F2}s scan, reads alone {info.ReadMs / 1000:F2}s = {mbps:N0} MB/s ({info.Reads} reads)");
                rs.Add(new JsonObject { ["inFlight"] = fl, ["chunkMB"] = mb, ["mb"] = Math.Round(info.Bytes / 1048576.0), ["scanSeconds"] = Math.Round(info.ScanMs / 1000, 2), ["readSeconds"] = Math.Round(info.ReadMs / 1000, 2), ["mbPerSecond"] = Math.Round(mbps) });
            }
            await File.WriteAllTextAsync(a.Get("out") ?? Path.Combine(dir, "read-sweep.json"), new JsonObject { ["indexVersion"] = idx.Version, ["sweeps"] = rs }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
            return 0;
        }
        var local = new LocalStore(dir);
        foreach (var n in names) if (!File.Exists(Path.Combine(dir, n))) throw new FileNotFoundException($"{n} is not under {dir}: run with --sync once");

        int frames = a.Get("frames") is { } fr ? int.Parse(fr) : 60, k = a.Get("k") is { } kk ? int.Parse(kk) : 10, runs = a.Get("runs") is { } rr ? int.Parse(rr) : 3;
        var threadList = (a.Get("threads") ?? $"1,4,{Environment.ProcessorCount}").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
        var qs = Sample(idx, dir, paths, frames, 20261213);
        Console.WriteLine($"{qs.Count} query codes (half near copies, half far), k={k}; threads {string.Join(",", threadList)}; {runs} run(s) each; {Environment.ProcessorCount} logical cores; popcnt {System.Runtime.Intrinsics.X86.Popcnt.X64.IsSupported}, avx2 {System.Runtime.Intrinsics.X86.Avx2.IsSupported}, avx512 {System.Runtime.Intrinsics.X86.Avx512F.IsSupported}");
        var rows = new JsonArray(); List<(int, int, int)>[]? first = null; bool identical = true;
        foreach (var t in threadList)
        {
            var scan = new StreamedCodesScan(local, paths) { Threads = t, InFlight = a.Get("in-flight") is { } inf ? int.Parse(inf) : StreamedCodesScan.DefaultInFlight };
            for (int r = 0; r < runs; r++)
            {
                var (hits, info) = await scan.NearestAsync(idx, qs, k, ct);
                var sig = hits.Select(l => l.Select(h => (h.Upload, h.Row, h.Dist)).ToList()).ToArray();
                bool same = true;
                if (first == null) first = sig; else for (int i = 0; i < sig.Length; i++) same &= sig[i].SequenceEqual(first[i]);
                identical &= same;
                Console.WriteLine($"threads {t,3} run {r + 1}: scan {info.ScanMs / 1000:F2}s  compare {info.CompareMs / 1000:F2}s  read wait {info.ReadWaitMs / 1000:F2}s  {info.Bytes / 1048576.0:N0} MB, {info.Parts} parts  same-as-first {same}");
                rows.Add(new JsonObject { ["threads"] = t, ["run"] = r + 1, ["scanSeconds"] = Math.Round(info.ScanMs / 1000, 3), ["compareSeconds"] = Math.Round(info.CompareMs / 1000, 3), ["readWaitSeconds"] = Math.Round(info.ReadWaitMs / 1000, 3), ["mb"] = Math.Round(info.Bytes / 1048576.0), ["parts"] = info.Parts, ["sameAsFirst"] = same });
            }
        }
        var report = new JsonObject { ["indexVersion"] = idx.Version, ["uploads"] = idx.Uploads.Count, ["frames"] = qs.Count, ["k"] = k, ["logicalCores"] = Environment.ProcessorCount, ["identical"] = identical, ["runs"] = rows };
        await File.WriteAllTextAsync(a.Get("out") ?? Path.Combine(dir, "bench.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        Console.WriteLine($"peak working set {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB (in flight {(a.Get("in-flight") ?? StreamedCodesScan.DefaultInFlight.ToString())}, chunk 64 MB)");
        Console.WriteLine($"all runs identical: {identical}");
        return identical ? 0 : 1;
    }

    /// <summary>2026-12-13: `codes-bench --fetch-samples <folder> [--count 8] [--cap-mb 1500]`: reads the newest complete samples (index/videos/&lt;id&gt;/sample/) from the store ONCE into <folder> under their store names (so `--check-bench --samples <folder>` can use them); refused past the cap. Writes nothing to the store.</summary>
    static async Task<int> FetchSamplesAsync(Args a, IStore store, Paths paths, string outDir, CancellationToken ct)
    {
        int count = a.Get("count") is { } c ? int.Parse(c) : 8; long cap = (a.Get("cap-mb") is { } cm ? long.Parse(cm) : 1500) << 20;
        var prefix = paths.Video("", "").TrimEnd('/') + "/";
        var all = await store.ListAsync(prefix, false, false, ct);
        var marks = all.Where(b => b.Name.EndsWith("/sample/sample.json", StringComparison.Ordinal)).OrderByDescending(b => b.Created ?? DateTimeOffset.MinValue).Take(count * 3).ToList();
        Console.WriteLine($"listed {all.Count} blobs, {marks.Count} newest samples looked at");
        long total = 0; int got = 0;
        foreach (var mk in marks)
        {
            if (got >= count) break;
            var dirName = mk.Name[..^"sample.json".Length];
            var files = all.Where(b => b.Name.StartsWith(dirName, StringComparison.Ordinal)).ToList();
            long size = files.Sum(f => f.Size);
            if (!files.Any(f => f.Name.EndsWith("sample0.mp4", StringComparison.Ordinal))) continue;
            if (total + size > cap) { Console.WriteLine($"skip {dirName}: {size >> 20} MB would pass the cap"); continue; }
            foreach (var f in files) { var to = Path.Combine(outDir, f.Name.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(to)!); await store.DownloadToFileAsync(f.Name, to, ct); }
            if (await store.GetAsync(dirName.Replace("/sample/", "/") + "info.json", ct) is { } inf) { }   // not needed: the check reads info.json from sample/
            total += size; got++; Console.WriteLine($"{got}: {dirName} {files.Count} file(s), {size >> 20} MB");
        }
        Console.WriteLine($"fetched {got} sample(s), {total >> 20} MB into {outDir}");
        return 0;
    }

    /// <summary>2026-12-13: `codes-bench --check-bench --dir <codes folder> --samples <folder of synthetic0.. sample dirs> [--cores 4] [--compare 1,4] [--checks 1,4] [--gate 2] [--out f.json]`: whole sample checks (decode, SSCD, scan, face and audio steps as the check server runs them)
    /// through one shared <see cref="StreamedCodesScan"/> over a local copy of the codes, the process held to --cores cores. Per run: the wall time of each check and of the whole run, the step split and the process CPU use.</summary>
    static async Task<int> CheckBenchAsync(Args a, NodeConfig cfg, IStore real, Paths paths, string codesDir)
    {
        int cores = a.Get("cores") is { } cs ? int.Parse(cs) : 4; var gates = (a.Get("gate") ?? "2").Split(',').Select(int.Parse).ToList();
        if (cores < Environment.ProcessorCount) Process.GetCurrentProcess().ProcessorAffinity = (IntPtr)((1L << cores) - 1);
        var samples = Path.GetFullPath(a.Get("samples") ?? throw new ArgumentException("--samples <folder>"));
        var compares = (a.Get("compare") ?? "1,4").Split(',').Select(int.Parse).ToList(); var counts = (a.Get("checks") ?? "1,4").Split(',').Select(int.Parse).ToList();
        var http = Commands.NewHttp(); var tools = new Tools(http, cfg); var st = cfg.PreCheck ?? new();
        var cache = new SearchIndexCache(Path.Combine(NodeConfig.ConfigDir(), "search-cache"), TimeSpan.FromMinutes(60));
        var rep = new JsonArray();
        var sampleStore = new LocalStore(samples);
        var ids = Directory.Exists(Path.Combine(samples, "index", "videos")) ? Directory.GetDirectories(Path.Combine(samples, "index", "videos")).Select(Path.GetFileName).Where(x => File.Exists(Path.Combine(samples, "index", "videos", x!, "sample", "sample.json"))).OrderBy(x => x, StringComparer.Ordinal).ToList() : [];
        if (ids.Count == 0) throw new ArgumentException("no index/videos/<id>/sample/sample.json under --samples");
        Console.WriteLine($"{ids.Count} sample(s): {string.Join(" ", ids)}");
        int gateNow = 2;
        async Task<(double Wall, List<(double Wall, Dictionary<string, double> Split, string Decision, int Batch)> Each)> RunAsync(PreCheckAnalyzer an, int n)
        {
            var each = new (double, Dictionary<string, double>, string, int)[n]; var sw = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, n).Select(async i =>
            {
                string id = ids[i % ids.Count]!; var job = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=" + id, 360, null); job.JobId = id;
                int share = a.Has("share-div") ? Math.Max(1, cores / gateNow) : cores;
                var ctx = new JobContext { Job = job, Stage = "check", Store = sampleStore, Paths = paths, NodeId = "bench", Token = CancellationToken.None, ThreadShare = () => share, Report = (_, _) => { } };
                var stage = new PreCheckStage(tools, an, st, Commands.VersionString); var w = Stopwatch.StartNew();
                var run = await stage.AnalyzeSampleAsync(ctx, null, CancellationToken.None, strict: true);
                var secs = run!.Record["seconds"] as JsonObject; var split = PreCheckServer.StepSplit(secs); split["total"] = w.Elapsed.TotalSeconds;
                each[i] = (w.Elapsed.TotalSeconds, split, (string?)run.Record["decision"] ?? "?", (int)(secs?["scanBatch"]?.GetValue<double>() ?? 0));
            }));
            return (sw.Elapsed.TotalSeconds, each.ToList());
        }
        foreach (var gate in gates) foreach (var cmp in compares)
        {
            gateNow = gate;
            StreamedCodesScan.Current = new StreamedCodesScan(new LocalStore(codesDir), paths) { Threads = cmp };
            var an = new PreCheckAnalyzer(tools, cfg, http, real, paths, cache) { InProcess = true, CpuGate = new SemaphoreSlim(gate) };
            await an.WarmAsync(cores, CancellationToken.None);
            if (gate == gates[0] && cmp == compares[0]) { var w0 = await RunAsync(an, 1); Console.WriteLine($"warm-up check {w0.Wall:F1}s (not counted)"); }
            foreach (var n in counts)
            {
                var p = Process.GetCurrentProcess(); var cpu0 = p.TotalProcessorTime; var r = await RunAsync(an, n); p.Refresh();
                double cpuS = (p.TotalProcessorTime - cpu0).TotalSeconds;
                var mean = new Dictionary<string, double>(); foreach (var k in r.Each[0].Split.Keys) mean[k] = r.Each.Average(e => e.Split[k]);
                Console.WriteLine($"compare {cmp} thread(s), {n} check(s) at once, gate {gate}, {cores} cores: total {r.Wall:F1}s, per check {string.Join("/", r.Each.Select(e => e.Wall.ToString("F1")))}s, process cpu {cpuS:F1}s = {cpuS / r.Wall:F2} cores busy; batch {string.Join("/", r.Each.Select(e => e.Batch))}; decisions {string.Join(",", r.Each.Select(e => e.Decision).Distinct())}");
                Console.WriteLine("    mean steps (s): " + string.Join(" ", mean.Where(kv => kv.Value >= 0.05).Select(kv => kv.Key + " " + kv.Value.ToString("F1"))));
                rep.Add(new JsonObject { ["compare"] = cmp, ["checks"] = n, ["gate"] = gate, ["cores"] = cores, ["totalSeconds"] = Math.Round(r.Wall, 2), ["perCheck"] = new JsonArray(r.Each.Select(e => (JsonNode?)Math.Round(e.Wall, 2)).ToArray()), ["cpuSeconds"] = Math.Round(cpuS, 1), ["meanSteps"] = new JsonObject(mean.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)Math.Round(kv.Value, 2)))) });
            }
        }
        if (a.Get("out") is { } o) File.WriteAllText(o, rep.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    /// <summary>2026-12-13: `codes-bench --starve-bench --dir <codes> --samples <folder> [--cores 4] [--runs 3] [--lang-threads 2,1]`: the compare time of one scan alone and while background model work runs (SSCD loops, language-ID loops),
    /// and the process CPU of sherpa's language ID after a call returns (idle vs post-call). Tests whether idle model threads starve the compare.</summary>
    static async Task<int> StarveBenchAsync(Args a, NodeConfig cfg, IStore real, Paths paths, string codesDir)
    {
        int cores = a.Get("cores") is { } cs ? int.Parse(cs) : 4, runs = a.Get("runs") is { } rr ? int.Parse(rr) : 3; var ct = CancellationToken.None;
        if (cores < Environment.ProcessorCount) Process.GetCurrentProcess().ProcessorAffinity = (IntPtr)((1L << cores) - 1);
        var samples = Path.GetFullPath(a.Get("samples") ?? throw new ArgumentException("--samples <folder>"));
        var sdir = Directory.GetDirectories(Path.Combine(samples, "index", "videos")).Select(d => Path.Combine(d, "sample")).First(d => Directory.GetFiles(d, "*.mp4").Length > 0);
        var mp4 = Directory.GetFiles(sdir, "*.mp4").OrderBy(x => x, StringComparer.Ordinal).First(); var mka = Directory.GetFiles(sdir, "audio.*").FirstOrDefault() ?? mp4;
        var http = Commands.NewHttp(); var tools = new Tools(http, cfg);
        var idx = await SearchData.LoadAsync(real, paths, null, ct) ?? throw new InvalidOperationException("no search index");
        var qs = Sample(idx, codesDir, paths, 60, 20261213);
        var scan = new StreamedCodesScan(new LocalStore(codesDir), paths) { Threads = cores };
        int per = Math.Max(1, cores / 2);   // the server's check threads: threads / concurrency
        var work = Path.Combine(Path.GetTempPath(), "starve-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(work);
        var f = await PreCheckFrames.ExtractAsync(tools, cfg, mp4, work, cores, 0, _ => { }, new Dictionary<string, double>(), ct);
        var sscd = await Sscd.EnsureModelAsync(cfg, http, ct); OrtOptions.Shared(sscd, per);
        var asr = await Models.EnsureAsync(Models.AsrModel, http, ct); var tok = await Models.EnsureAsync(Models.AsrTokens, http, ct);
        var audio = await Transcribe.ReadAudioAsync(tools, mka, 0, 0, ct);
        Console.WriteLine($"sample {Path.GetFileName(Path.GetDirectoryName(sdir))}: {f.Count} frames, audio {audio.Length / 16000.0:F0} s; {cores} cores, sscd/speech threads {per}");
        foreach (var t in new[] { 1, per }.Distinct()) Transcribe.SharedRecognizer(asr, tok, t);   // loaded before anything is timed
        await Sscd.DescribeInProcessAsync(sscd, f.Dir, Math.Min(f.Count, 32), per, _ => { }, ct, f.Box); await scan.NearestAsync(idx, qs, 10, ct);   // warm
        var proc = Process.GetCurrentProcess();
        double Cpu() { proc.Refresh(); return proc.TotalProcessorTime.TotalSeconds; }
        async Task<double> CoresBusy(Func<Task> act, double seconds) { var c0 = Cpu(); var sw = Stopwatch.StartNew(); await act(); var el = Math.Max(seconds, 0.001); return (Cpu() - c0) / sw.Elapsed.TotalSeconds; }
        // sherpa after a call: idle, a call, then 5 s of quiet
        double idle = await CoresBusy(() => Task.Delay(5000), 5);
        var sw0 = Stopwatch.StartNew(); await Task.Run(() => Transcribe.LanguageId(asr, tok, audio, per, 60, ct)); Console.WriteLine($"one language-ID call ({per} thread(s)): {sw0.Elapsed.TotalSeconds:F1}s");
        double post = await CoresBusy(() => Task.Delay(5000), 5);
        Console.WriteLine($"process cores busy over 5 s: idle {idle:F2}, after a language-ID call {post:F2}");
        var rows = new JsonArray();
        async Task Condition(string name, params (string Kind, int Threads, int N)[] loads)
        {
            using var cts = new CancellationTokenSource(); var tasks = new List<Task>();
            foreach (var (kind, th, n) in loads) for (int i = 0; i < n; i++)
                tasks.Add(Task.Run(async () => { try { while (!cts.IsCancellationRequested) { if (kind == "sscd") await Sscd.DescribeInProcessAsync(sscd, f.Dir, f.Count, th, _ => { }, cts.Token, f.Box); else Transcribe.LanguageId(asr, tok, audio, th, 60, cts.Token); } } catch (OperationCanceledException) { } }));
            await Task.Delay(1500); var c0 = Cpu(); var w = Stopwatch.StartNew(); var cmp = new List<double>(); var scn = new List<double>();
            for (int r = 0; r < runs; r++) { var (_, info) = await scan.NearestAsync(idx, qs, 10, ct); cmp.Add(info.CompareMs); scn.Add(info.ScanMs); }
            double busy = (Cpu() - c0) / w.Elapsed.TotalSeconds; cts.Cancel(); await Task.WhenAll(tasks);
            Console.WriteLine($"{name,-34} compare {string.Join("/", cmp.Select(x => (x / 1000).ToString("F2")))} s (mean {cmp.Average() / 1000:F2}), scan {scn.Average() / 1000:F2} s, process {busy:F2} cores busy");
            rows.Add(new JsonObject { ["condition"] = name, ["compareSeconds"] = Math.Round(cmp.Average() / 1000, 3), ["scanSeconds"] = Math.Round(scn.Average() / 1000, 3), ["coresBusy"] = Math.Round(busy, 2) });
        }
        await Condition("scan alone");
        await Condition($"2 SSCD ({per} threads each)", ("sscd", per, 2));
        await Condition($"2 SSCD + speech ({per} threads)", ("sscd", per, 2), ("speech", per, 1));
        await Condition("2 SSCD + speech (1 thread)", ("sscd", per, 2), ("speech", 1, 1));
        await Condition("speech alone (" + per + " threads)", ("speech", per, 1));
        await Condition("speech alone (1 thread)", ("speech", 1, 1));
        if (a.Get("out") is { } o) File.WriteAllText(o, new JsonObject { ["cores"] = cores, ["idleCores"] = Math.Round(idle, 2), ["afterLangIdCores"] = Math.Round(post, 2), ["rows"] = rows }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        try { Directory.Delete(work, true); } catch { }
        return 0;
    }

    /// <summary>The query codes: real codes of random frames from the log; the even ones with 24 bits flipped (a near copy), the odd ones with 150 (no copy).</summary>
    static List<ulong[]> Sample(SearchData idx, string dir, Paths paths, int n, int seed)
    {
        var rnd = new Random(seed); var res = new List<ulong[]>(); var ups = idx.Uploads.Where(u => FrameCodes.ParsePointer(u.Codes) != null).ToList();
        while (res.Count < n)
        {
            var up = ups[rnd.Next(ups.Count)]; var p = FrameCodes.ParsePointer(up.Codes)!.Value;
            using var h = File.OpenHandle(Path.Combine(dir, FrameCodes.Segment(paths, idx.MeanVersion, p.Segment)));
            var rec = new byte[StreamedCodesScan.MaxPartBytes]; int got = RandomAccess.Read(h, rec, p.Offsets[0]);
            var head = FrameCodes.Head(rec.AsSpan(0, got)); int row = rnd.Next(head.Count);
            var code = MemoryMarshal.Cast<byte, ulong>(rec.AsSpan(head.DataOff + row * FrameCodes.CodeBytes, FrameCodes.CodeBytes)).ToArray();
            int flips = res.Count % 2 == 0 ? 24 : 150;
            for (int f = 0; f < flips; f++) { int bit = rnd.Next(512); code[bit >> 6] ^= 1UL << (bit & 63); }
            res.Add(code);
        }
        return res;
    }

    /// <summary>One pass over the blob: 64 MB ranges, four at a time, into the local file (resumes after what is already there; a blob only grows).</summary>
    static async Task DownloadAsync(IStore store, string name, string path, long length, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        long have = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (have >= length) { Console.WriteLine($"  {name}: already local ({have / 1048576.0:N0} MB)"); return; }
        const int chunk = 64 << 20;
        using var h = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous);
        var offs = new List<long>(); for (long o = have; o < length; o += chunk) offs.Add(o);
        long done = 0; var sw = Stopwatch.StartNew();
        await Parallel.ForEachAsync(offs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (o, t) =>
        {
            int len = (int)Math.Min(chunk, length - o); var b = new byte[len];
            for (int attempt = 0; ; attempt++)
            {
                try { var r = await store.GetRangeIntoAsync(name, o, b, null, t); if (r.Count != len) throw new InvalidDataException($"{name}: asked for {len} at {o}, got {r.Count}"); break; }
                catch (Exception e) when (attempt < 3 && e is IOException or HttpRequestException or InvalidDataException) { await Task.Delay(500 * (attempt + 1), t); }
            }
            await RandomAccess.WriteAsync(h, b, o, t);
            Console.WriteLine($"  {name}: {Interlocked.Add(ref done, len) / 1048576.0:N0} / {(length - have) / 1048576.0:N0} MB");
        });
        Console.WriteLine($"  {name}: {(length - have) / 1048576.0:N0} MB in {sw.Elapsed.TotalSeconds:F1}s");
    }
}
