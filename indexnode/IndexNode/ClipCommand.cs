using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode clip dry-run|write-sample|search|text-model`: the clip segments from a shell (2026-12-10).
///   dry-run &lt;upload&gt;... [--clip-prefix P] [--from-test]      what the real writer would write and where, from the current block lists (reads only; nothing is written)
///   write-sample &lt;upload&gt;... --clip-prefix index-test/...     the real writer, refused unless the prefix is under index-test/; no clip.json marker is written
///   search "&lt;text&gt;" [--clip-prefix P] [--k 20] [--per-drama 0] [--exact-local]   the same search the check server runs, from here (the text tower runs on this CPU)
///   text-model                                         downloads the text tower (2 GB) from the store's model folder
/// The vectors of dry-run and write-sample come from the owner's 104-drama test (index-test/clip-metaclip2/vec/) with --from-test; without it, from a local folder of the clip dev command (--dir).
/// </summary>
public static class ClipCommand
{
    public const string TestPrefix = "index-test/clip-segments/";
        /// <summary>The only places a sample command may write: index-test/ and index/search/test/.</summary>
        public static bool IsTestPrefix(string p) => p.StartsWith("index-test/", StringComparison.Ordinal) || p.StartsWith("index/search/test/", StringComparison.Ordinal);

    public static async Task<int> RunAsync(Args a)
    {
        var sub = a.Positional.FirstOrDefault() ?? throw new ArgumentException("clip dry-run|write-sample|search|text-model");
        var cfg = NodeConfig.Load(); var http = Commands.NewHttp();
        var store = new RestStore(http, Environment.GetEnvironmentVariable("INDEXNODE_STORE_SAS") ?? cfg.Sas);
        var paths = new Paths(a.Get("store-prefix") ?? "index/");
        var prefix = a.Get("clip-prefix") ?? ClipSegmentLayout.DefaultPrefix(paths);
        var layout = new ClipSegmentLayout(prefix, a.Get("cap-mb") is { } sg ? long.Parse(sg) << 20 : ClipSegmentLayout.DefaultCapBytes, null, ClipSegmentLayout.DefaultNode(a.Get("node-name") ?? a.Get("node")));
        var ids = a.Positional.Skip(1).ToList();
        switch (sub)
        {
            case "segments":
            {   // clip segments drop --node <name> [--dry-run]
                if (ids.FirstOrDefault() != "drop") throw new ArgumentException("clip segments drop --node <name> [--dry-run]");
                var node = a.Get("node") ?? throw new ArgumentException("clip segments drop needs --node <name>");
                bool dry = a.Has("dry-run");
                var hit = await ClipSegmentDrop.RunAsync(store, layout, node, dry, default);
                foreach (var n in hit) Console.WriteLine((dry ? "would delete " : "deleted ") + n);
                Console.WriteLine($"{(dry ? "dry run: " : "")}{hit.Count} blob(s) of node '{node}' under {layout.Prefix}{(dry ? "; nothing deleted (run again without --dry-run)" : "")}");
                return 0;
            }
            case "text-model":
            {
                var (m, t) = await ClipTextEncoder.EnsureLocalAsync(store, a.Get("model-prefix") ?? ClipTextEncoder.TestModelPrefix, default);
                Console.WriteLine($"text tower: {m} ({new FileInfo(m).Length / 1048576.0:0} MB), tokenizer {t}");
                return 0;
            }
            case "sample-run":
            {   // clip sample-run <upload>... [--device cpu|cuda] [--threads N] [--save-vectors <store prefix>] [--compare-vectors <store prefix>] --clip-prefix index-test/...
                // the step as it runs on a node: frames read from frames.zip, embedded on the device, segments written (the writer, under index-test/ only), with seconds for each part and the card's memory.
                // The frame table and the owner's test vectors come from index-test/clip-metaclip2/; --save-vectors also puts the raw float16 rows in the store, --compare-vectors reads a saved set of another run (cosine per frame).
                if (!layout.Prefix.StartsWith("index-test/", StringComparison.Ordinal)) throw new ArgumentException("sample-run writes only under index-test/");
                if (a.Get("save-vectors") is { } svp && !svp.StartsWith("index-test/", StringComparison.Ordinal)) throw new ArgumentException("sample-run writes only under index-test/ (--save-vectors)");
                OrtOptions.Device = OrtOptions.ParseDevice(a.Get("device") ?? Environment.GetEnvironmentVariable("INDEXNODE_DEVICE") ?? "cpu");
                var tools = new Tools(http, cfg); int thr = a.Get("threads") is { } tt ? int.Parse(tt) : Math.Max(1, Environment.ProcessorCount / 2);
                var vision = await Models.EnsureAsync(Models.MetaClipVision, http, default);
                long version = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var writer = new ClipSegmentWriter(store, layout); var rep = new JsonArray(); long peakMb = 0;
                long GpuMb() { try { var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("nvidia-smi", "--query-gpu=memory.used --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false })!; var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(); return long.Parse(o.Trim().Split('\n')[0]); } catch { return -1; } }
                using var poll = new Timer(_ => peakMb = Math.Max(peakMb, GpuMb()), null, 0, 1000);
                foreach (var id in ids)
                {
                    var work = Path.Combine(Path.GetTempPath(), "clipsample-" + id); if (Directory.Exists(work)) Directory.Delete(work, true);
                    var (tf16, tframes) = await LoadTestVectorsAsync(store, a.Get("test-prefix") ?? "index-test/clip-metaclip2/", id);
                    var fdir = Path.Combine(work, "frames"); Directory.CreateDirectory(fdir);
                    var sas = Environment.GetEnvironmentVariable("INDEXNODE_STORE_SAS") ?? cfg.Sas; var zf = new ClipFrames(store) { RawSas = sas, Hydrator = store as RestStore };
                    var swRead = System.Diagnostics.Stopwatch.StartNew();
                    await Parallel.ForEachAsync(Enumerable.Range(0, tframes.Count), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, ct2) =>
                    { var fr = tframes[i]; await File.WriteAllBytesAsync(Path.Combine(fdir, $"{i:D6}.jpg"), await zf.FrameAsync(paths, id, fr.Chunk.ToString("D4"), fr.Off, (int)fr.Len, ct2), ct2); });
                    double readS = swRead.Elapsed.TotalSeconds; var swEmb = System.Diagnostics.Stopwatch.StartNew();
                    var f16 = await Clip.EmbedFramesAsync(tools, vision, fdir, tframes.Count, thr, _ => { }, default); double embS = swEmb.Elapsed.TotalSeconds;
                    var swW = System.Diagnostics.Stopwatch.StartNew();
                    var allRows = Enumerable.Range(0, tframes.Count).ToArray();   // a sample drama is not joined: every row is retained
                    var oc = await ClipSync.WriteRowsAsync(store, new Paths(layout.Prefix + "sample/"), layout, id, f16, tframes, allRows, default);
                    if (a.Get("save-vectors") is { } sv) await store.PutAsync(sv + id + ".f16", f16, null, null, false, default, "application/octet-stream");
                    double wS = swW.Elapsed.TotalSeconds;
                    static string Cos(float[][] x, float[][] y) { var c = Enumerable.Range(0, Math.Min(x.Length, y.Length)).Select(i => (double)Clip.Dot(x[i], y[i])).OrderBy(v => v).ToArray(); return $"median {c[c.Length / 2]:F4} p1 {c[(int)(c.Length * 0.01)]:F4} min {c[0]:F4}"; }
                    var mine = Clip.FromF16Bytes(f16); string vsTest = Cos(mine, Clip.FromF16Bytes(tf16)), vsOther = "";
                    if (a.Get("compare-vectors") is { } cv) vsOther = Cos(mine, Clip.FromF16Bytes((await store.GetAsync(cv + id + ".f16", default))?.Data ?? throw new FileNotFoundException(cv + id + ".f16")));
                    double total = readS + embS + wS;
                    Console.WriteLine($"{id}: {tframes.Count} frames on {OrtOptions.Device}: read {readS:F1}s, embed {embS:F1}s ({tframes.Count / embS:F1} frames/s), write {wS:F1}s; {total:F1}s per drama; vs test vectors {vsTest}" + (vsOther != "" ? "; vs " + a.Get("compare-vectors") + " " + vsOther : ""));
                    rep.Add(new JsonObject { ["upload"] = id, ["frames"] = tframes.Count, ["readS"] = Math.Round(readS, 1), ["embedS"] = Math.Round(embS, 1), ["fps"] = Math.Round(tframes.Count / embS, 1), ["writeS"] = Math.Round(wS, 1), ["secondsPerDrama"] = Math.Round(total, 1) });
                    try { Directory.Delete(work, true); } catch { }
                }
                Console.WriteLine($"gpu memory peak {peakMb} MiB (nvidia-smi, whole card); writer: {writer.Stats}");
                return 0;
            }
            case "text-bench":
            {   // clip text-bench [--threads N] [--n 20]: cold (first query: files, session, tokenizer) and warm (later queries, same session) embed times
                int th = a.Get("threads") is { } tt ? int.Parse(tt) : Math.Max(1, Environment.ProcessorCount / 2), n = a.Get("n") is { } nn ? int.Parse(nn) : 20;
                var enc = new ClipTextEncoder(store, th, a.Get("model-prefix") ?? ClipTextEncoder.TestModelPrefix);
                var qs = new[] { "a person walking in the rain", "two people kissing under an umbrella", "雨中奔跑的女孩", "a man crying in a hospital corridor", "古装剧里的宴会场景", "a car chase at night" };
                var sw = System.Diagnostics.Stopwatch.StartNew(); await enc.EmbedAsync(qs[0], default); var cold = sw.Elapsed.TotalMilliseconds;
                var w = new List<double>(); for (int i = 0; i < n; i++) { sw.Restart(); await enc.EmbedAsync(qs[i % qs.Length] + (i >= qs.Length ? " " + i : ""), default); w.Add(sw.Elapsed.TotalMilliseconds); }
                w.Sort(); Console.WriteLine($"threads {th}: cold {cold:0} ms; warm n={n} median {w[n / 2]:0.0} ms, min {w[0]:0.0}, max {w[^1]:0.0}");
                return 0;
            }
            case "vision-model":
            {   // the normal model download path (Models.EnsureAsync -> Fetch.VerifiedAsync: size/sha256 checked) into --dir (default the tools dir)
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var p = await Models.EnsureAsync(Models.MetaClipVision, http, default, a.Get("dir"));
                Console.WriteLine($"vision model: {p} {new FileInfo(p).Length} bytes (pinned {Models.MetaClipVision.Size}) verified, {sw.Elapsed.TotalSeconds:0.0}s");
                return 0;
            }
            case "clear-sample":
            {   // deletes everything under the layout's prefix, only below index-test/ (a sample is rewritten from scratch)
                if (!layout.Prefix.StartsWith("index-test/", StringComparison.Ordinal)) throw new ArgumentException("clear-sample works only under index-test/");
                var all = await store.ListAsync(layout.Prefix, false, false, default); foreach (var e in all.Where(e => !e.Name.Contains("/cpuvec/"))) await store.DeleteAsync(e.Name, default);   // the CPU reference vectors of sample-run stay
                Console.WriteLine($"deleted {all.Count(e => !e.Name.Contains("/cpuvec/"))} blobs under {layout.Prefix}");
                return 0;
            }
            case "dry-run":
            case "write-sample":
            {
                bool write = sub == "write-sample";
                if (write && !layout.Prefix.StartsWith("index-test/", StringComparison.Ordinal)) throw new ArgumentException("write-sample writes only under index-test/ (the step itself writes index/search/clip/)");
                if (ids.Count == 0) throw new ArgumentException("name the uploads");
                long version = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var total = new ClipWriteStats(); var report = new JsonArray(); var writer = new ClipSegmentWriter(store, layout);
                foreach (var id in ids)
                {
                    var (f16, frames) = await LoadTestVectorsAsync(store, a.Get("test-prefix") ?? "index-test/clip-metaclip2/", id);
                    if (!write) { report.Add(await ClipStep.DryRunAsync(store, paths, id, frames, f16, layout, version, default)); continue; }
                    var b = ClipStep.Build(id, frames.Select((f, i) => f with { Row = (uint)i }).ToList(), f16, version);
                    var oc = await ClipSync.WriteRowsAsync(store, new Paths(layout.Prefix + "sample/"), layout, id, f16, frames, Enumerable.Range(0, frames.Count).ToArray(), default); var m = oc.Marker!;
                    report.Add(new JsonObject { ["upload"] = id, ["frames"] = frames.Count, ["codes"] = m.CodesBlob, ["vectors"] = m.VectorsBlob, ["vectorsBytes"] = b.Vectors.Length, ["codesBytes"] = b.Codes.Length, ["blockId"] = m.BlockId });
                }
                Console.WriteLine(new JsonObject { ["mode"] = write ? "written" : "dry run: nothing written", ["prefix"] = layout.Prefix, ["capMB"] = layout.CodesCap >> 20, ["dramas"] = report, ["writerStats"] = write ? writer.Stats.ToString() : null }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            case "embed-check":
            {
                // clip embed-check <upload>... [--threads N]: the real step's embedding (stored frames -> vision model, C#) against the owner's test vectors of the same upload (index-test/clip-metaclip2/vec/):
                // per-frame cosine (median / p1 / min) and the speed (frames/s, seconds per drama)
                var tools = new Tools(http, cfg); int thr = a.Get("threads") is { } tt ? int.Parse(tt) : Math.Max(1, Environment.ProcessorCount / 2);
                var vision = await Models.EnsureAsync(Models.MetaClipVision, http, default);
                foreach (var id in ids)
                {
                    var work = Path.Combine(Path.GetTempPath(), "clipcheck-" + id); if (Directory.Exists(work)) Directory.Delete(work, true);
                    var (tf16, tframes) = await LoadTestVectorsAsync(store, a.Get("test-prefix") ?? "index-test/clip-metaclip2/", id);
                    var fdir = Path.Combine(work, "frames"); Directory.CreateDirectory(fdir);
                    var sas = Environment.GetEnvironmentVariable("INDEXNODE_STORE_SAS") ?? cfg.Sas; var zf = new ClipFrames(store) { RawSas = sas, Hydrator = store as RestStore };
                    var dl = System.Diagnostics.Stopwatch.StartNew(); int k = 0;
                    await Parallel.ForEachAsync(Enumerable.Range(0, tframes.Count), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, ct2) =>
                    { var fr = tframes[i]; await File.WriteAllBytesAsync(Path.Combine(fdir, $"{i:D6}.jpg"), await zf.FrameAsync(paths, id, fr.Chunk.ToString("D4"), fr.Off, (int)fr.Len, ct2), ct2); Interlocked.Increment(ref k); });
                    Console.WriteLine($"{id}: {tframes.Count} frames read from frames.zip in {dl.Elapsed.TotalSeconds:F1}s");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var mine = Clip.FromF16Bytes(await Clip.EmbedFramesAsync(tools, vision, fdir, tframes.Count, thr, _ => { }, default)); var secs = sw.Elapsed.TotalSeconds;
                    var theirs = Clip.FromF16Bytes(tf16);
                    var n = Math.Min(mine.Length, theirs.Length);
                    var cs = Enumerable.Range(0, n).Select(i => (double)Clip.Dot(mine[i], theirs[i])).OrderBy(x => x).ToArray();
                    Console.WriteLine($"{id}: frames {tframes.Count} (test vectors {theirs.Length}), cosine median {cs[n / 2]:F4} p1 {cs[(int)(n * 0.01)]:F4} min {cs[0]:F4}, embed {secs:F1}s = {tframes.Count / secs:F1} frames/s on {thr} threads");
                    if (a.Get("worst") is { } wn)
                    {   // --worst N [--dump dir]: the N frames with the lowest cosine (index, second, cosine, jpeg bytes against the drama's median jpeg bytes); their jpgs are copied to --dump
                        var all = Enumerable.Range(0, n).Select(i => (I: i, C: (double)Clip.Dot(mine[i], theirs[i]), L: new FileInfo(Path.Combine(fdir, $"{i:D6}.jpg")).Length)).ToList();
                        var med = all.Select(x => x.L).OrderBy(x => x).ElementAt(n / 2);
                        Console.WriteLine($"{id}: median jpeg {med} bytes; frames under 0.99: {all.Count(x => x.C < 0.99)}, under 0.98: {all.Count(x => x.C < 0.98)}; mean jpeg bytes of those under 0.98: {(all.Any(x => x.C < 0.98) ? all.Where(x => x.C < 0.98).Average(x => x.L) : 0):0}");
                        foreach (var w in all.OrderBy(x => x.C).Take(int.Parse(wn)))
                        {
                            Console.WriteLine($"  frame {w.I} t={tframes[w.I].T:0}s cosine {w.C:F4} jpeg {w.L} bytes");
                            if (a.Get("dump") is { } dd) { Directory.CreateDirectory(dd); File.Copy(Path.Combine(fdir, $"{w.I:D6}.jpg"), Path.Combine(dd, $"{id}-{w.I:D6}-{w.C:F3}.jpg"), true); }
                        }
                    }
                    try { Directory.Delete(work, true); } catch { }
                }
                return 0;
            }
          case "live-search":
          {   // owner 2026-12-11: N real searches against the live segments while the writers append: READ-ONLY at the live store; the caches (and their index files) go under --out (index/search/test/...)
              var outDir = a.Get("out") ?? throw new ArgumentException("live-search needs --out index/search/test/<folder>/");
              if (!outDir.StartsWith("index/search/test/", StringComparison.Ordinal) || !outDir.EndsWith("/")) throw new ArgumentException("--out must be a folder under index/search/test/");
              var q = ids.Count > 0 ? string.Join(' ', ids) : "a woman crying in the rain"; int runs = a.Get("runs") is { } rn ? int.Parse(rn) : 5, gap = a.Get("gap-s") is { } gs ? int.Parse(gs) : 25;
              var enc = new ClipTextEncoder(store, Math.Max(1, Environment.ProcessorCount / 2), a.Get("model-prefix") ?? ClipTextEncoder.TestModelPrefix);
              var s = new ClipSegmentSearch(store, layout, enc.EmbedAsync) { Index = new ClipSegmentIndex(store, layout) { CacheDir = outDir } };
              int failed = 0;
              for (int i = 0; i < runs; i++)
              {
                  if (i > 0) await Task.Delay(TimeSpan.FromSeconds(gap));
                  var sw = System.Diagnostics.Stopwatch.StartNew();
                  try { var res = await s.SearchAsync(q, 20, 0, default); var tm = res["timings"]!; Console.WriteLine($"search {i + 1}: ok in {sw.Elapsed.TotalSeconds:0.0} s, {res["hits"]!.AsArray().Count} hits, {res["dramas"]} dramas, rescanned {tm["rescanned"]}, left out {tm["leftOut"]}, scan {tm["scanMs"]} ms ({tm["scanMB"]} MB), rerank {tm["rerankMs"]} ms ({tm["reranked"]} of {tm["candidates"]}), lists {tm["listOps"]}, total {tm["totalMs"]} ms"); }
                  catch (Exception e) { failed++; Console.WriteLine($"search {i + 1}: FAILED after {sw.Elapsed.TotalSeconds:0.0} s: {e.GetType().Name}: {e.Message}"); }
                  await s.Index.CopiesDoneAsync();
              }
              Console.WriteLine($"counters: {s.Counters().ToJsonString()}; {failed} of {runs} failed");
              return failed == 0 ? 0 : 1;
          }
            case "live-probe":
            {   // owner 2026-12-11: READ-ONLY at the live segments; every write (the copy, the caches, their index files) goes under --out (index/search/test/...)
                var outDir = a.Get("out") ?? throw new ArgumentException("live-probe needs --out index/search/test/<folder>/");
                if (!outDir.StartsWith("index/search/test/", StringComparison.Ordinal) || !outDir.EndsWith("/")) throw new ArgumentException("--out must be a folder under index/search/test/");
                var one = a.Get("segment");   // e.g. seg-t4-1-0000.bin: copy this one and probe live vs copy
                var runs = a.Get("runs") is { } rn ? int.Parse(rn) : 3; var lut = ClipCodes.Lut(Enumerable.Range(0, Clip.Dim).Select(i => (float)Math.Sin(i)).ToArray(), Clip.Dim);
                var ix = new ClipSegmentIndex(store, layout) { CacheDir = outDir, OpenRefresh = TimeSpan.Zero, RetryAfterFail = TimeSpan.Zero };
                async Task<(double Mibs, double Sec, long Mb, int Reads, List<ClipCand> Top)> Scan(SegInfo[] segs, int inflight, int threads = 0)
                {
                    var sc = new ClipCodesScan(store) { InFlight = inflight, Threads = threads > 0 ? threads : Math.Max(1, Environment.ProcessorCount), ChunkBytes = a.Get("chunk-mb") is { } cm ? int.Parse(cm) << 20 : 8 << 20 };
                    var sw = System.Diagnostics.Stopwatch.StartNew(); var (fo, info) = await sc.NearestAsync(segs, lut, 50, default); sw.Stop(); return ((info.Bytes >> 20) / sw.Elapsed.TotalSeconds, sw.Elapsed.TotalSeconds, info.Bytes >> 20, info.Reads, fo.Top);
                }
                var (all, _) = await ix.AllAsync(ClipKind.Codes, true, default); await ix.CopiesDoneAsync();   // lists the live segments and starts any cache copies (into --out)
                Console.WriteLine("live codes segments: " + string.Join(", ", all.Select(x => $"{x.Blob[(x.Blob.LastIndexOf('/') + 1)..]} {x.Length / 1048576.0:0} MiB {x.Blocks.Length} blocks")));
                if (one != null)
                {
                    var seg = all.Single(x => x.Blob.EndsWith("/" + one, StringComparison.Ordinal)); var plain = seg.WithCache(null, null);
                    var dst = outDir + one; var sw = System.Diagnostics.Stopwatch.StartNew();
                    var cr = await store.CopyBlobAsync(dst, seg.Blob, seg.ETag!, new Dictionary<string, string> { ["srcetag"] = seg.ETag! }, default);
                    Console.WriteLine($"copy of {one} ({seg.Length / 1048576.0:0} MiB) to {dst}: {cr.Outcome} in {sw.Elapsed.TotalSeconds:0.0} s");
                    if (cr.Outcome != CopyOutcome.Ok) return 1;
                    var viaCopy = plain.WithCache(dst, cr.ETag);
                    foreach (int fl in new[] { 8, 16 })
                        for (int r = 1; r <= runs; r++)
                        {
                            var l = await Scan([plain], fl); var c = await Scan([viaCopy], fl);
                            Console.WriteLine($"probe {fl} in flight run {r}: live segment {l.Mibs:0} MiB/s ({l.Sec:0.0} s, {l.Reads} reads)   copy {c.Mibs:0} MiB/s ({c.Sec:0.0} s, {c.Reads} reads)   same hits: {l.Top.Select(x => (x.Upload, x.Row, x.Score)).SequenceEqual(c.Top.Select(x => (x.Upload, x.Row, x.Score)))}");
                        }
                    return 0;
                }
                int fl2 = a.Get("in-flight") is { } inf2 ? int.Parse(inf2) : 8; var plains = all.Select(x => x.WithCache(null, null)).ToArray();
                async Task<(double Mibs, double Sec, long Mb, int Reads, List<ClipCand> Top)> Fresh(bool cached, int inflight)
                {   // the live segments grow: a scan that finds one changed lists again and retries, as a search does
                    for (int at = 1; ; at++)
                    {
                        var segs = (await ix.AllAsync(ClipKind.Codes, true, default)).Segs; if (!cached) segs = segs.Select(x => x.WithCache(null, null)).ToArray();
                        try { var x = await Scan(segs, inflight); Console.WriteLine($"   ({segs.Length} segments, {segs.Sum(y => y.Length) >> 20} MiB listed, {segs.Count(y => y.ReadBlob != null)} via cache, attempt {at})"); return x; }
                        catch (ScanStaleException e) when (at < 6) { Console.WriteLine("   segment moved during the scan, listing again: " + e.Message[..Math.Min(90, e.Message.Length)]); ix.Invalidate(null); }
                    }
                }
                var ops0 = ix.ListGets; var rawRuns = new List<(double, double, long, int, List<ClipCand>)>();
                for (int r = 1; r <= runs; r++) { var x = await Fresh(false, fl2); rawRuns.Add(x); Console.WriteLine($"scan of {plains.Length} live segments raw, {fl2} in flight, run {r}: {x.Mb} MiB in {x.Sec:0.0} s = {x.Mibs:0} MiB/s, {x.Reads} reads"); }
                Console.WriteLine($"cache copies so far: {ix.Stats}");
                var (cached, _) = await ix.AllAsync(ClipKind.Codes, true, default); Console.WriteLine($"{cached.Count(x => x.ReadBlob != null)} of {cached.Length} segments have a current cache (in {outDir})");
                for (int r = 1; r <= runs; r++)
                {
                    var (c2, f2) = await ix.AllAsync(ClipKind.Codes, false, default); long o0 = ix.ListGets;
                    var x = await Fresh(true, fl2); var rawNow = await Fresh(false, fl2); var same = x.Top.Select(y => (y.Upload, y.Row)).SequenceEqual(rawNow.Top.Select(y => (y.Upload, y.Row)));
                    Console.WriteLine($"scan of {c2.Length} segments via {c2.Count(y => y.ReadBlob != null)} caches, {fl2} in flight, run {r}: {x.Mb} MiB in {x.Sec:0.0} s = {x.Mibs:0} MiB/s, {x.Reads} reads; hits identical to raw: {same}");
                }
                Console.WriteLine($"table ops while probing: {ix.ListGets - ops0} (listing/block-list/index reads), copies: {ix.Stats.Copies}");
                return 0;
            }
            case "cache-bench":
            {   // owner 2026-12-11: samples + synthetic dramas written as block-blob segments under index/search/test/ (one block a drama), then a scan of the raw segments, the cache copies, a scan of the caches, and a comparison
                if (!IsTestPrefix(layout.Prefix)) throw new ArgumentException("cache-bench works only under index-test/ or index/search/test/");
                int synth = a.Get("synthetic") is { } sy ? int.Parse(sy) : 0, frames = a.Get("frames") is { } fr ? int.Parse(fr) : 4600, inflight = a.Get("in-flight") is { } inf ? int.Parse(inf) : 8;
                var writer = new ClipSegmentWriter(store, layout); long version = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); long bytes = 0; int n = 0; var rnd = new Random(a.Get("seed") is { } sd ? int.Parse(sd) : 5);
                async Task Put1(string id, byte[] f16, IReadOnlyList<ClipFrame> fs) { var b = ClipStep.Build(id, fs.Select((x, i) => new ClipFrame(x.T, x.Chunk, x.Off, x.Len, (uint)i)).ToList(), f16, version); await writer.PutAsync(id, b.Vectors, b.Codes, version, null, default); bytes += b.Codes.Length; n++; }
                if (a.Get("write") != "false")
                {
                    foreach (var id in ids) { var (f16, fs) = await LoadTestVectorsAsync(store, a.Get("test-prefix") ?? "index-test/clip-metaclip2/", id); await Put1(id, f16, fs); }
                    for (int i = 0; i < synth; i++)
                    {
                        var f16 = new byte[frames * Clip.Dim * 2]; var h = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(f16.AsSpan()); for (int j = 0; j < h.Length; j++) h[j] = (Half)(float)(rnd.NextDouble() * 2 - 1);
                        var fs = Enumerable.Range(0, frames).Select(j => new ClipFrame(j * 2f, 0, (uint)j * 300, 300)).ToList();
                        await Put1("synth" + i.ToString("D6"), f16, fs);
                    }
                    Console.WriteLine($"written {n} dramas, codes {bytes / 1048576.0:0} MB; writer: {writer.Stats}");
                }
                var ix = new ClipSegmentIndex(store, layout) { OpenRefresh = TimeSpan.Zero, RetryAfterFail = TimeSpan.Zero };
                var scan = new ClipCodesScan(store) { InFlight = inflight, Threads = Math.Max(1, Environment.ProcessorCount), ChunkBytes = a.Get("chunk-mb") is { } cm ? int.Parse(cm) << 20 : 8 << 20 };
                var lut = ClipCodes.Lut(Enumerable.Range(0, Clip.Dim).Select(i => (float)Math.Sin(i)).ToArray(), Clip.Dim);
                async Task<(List<ClipCand> Top, double Sec, long Mb, int Reads)> Scan(SegInfo[] segs) { var sw = System.Diagnostics.Stopwatch.StartNew(); var (fo, info) = await scan.NearestAsync(segs, lut, 50, default); sw.Stop(); return (fo.Top, sw.Elapsed.TotalSeconds, info.Bytes >> 20, info.Reads); }
                var (raw, _) = await ix.AllAsync(ClipKind.Codes, true, default);
                var r1 = await Scan(raw); Console.WriteLine($"scan of raw segments ({raw.Length}): {r1.Mb} MiB in {r1.Sec:0.0} s = {r1.Mb / r1.Sec:0} MiB/s, {r1.Reads} reads, {inflight} in flight");
                var sw2 = System.Diagnostics.Stopwatch.StartNew(); await ix.CopiesDoneAsync(); Console.WriteLine($"cache copies: {ix.Stats} in {sw2.Elapsed.TotalSeconds:0.0} s");
                var (cached, _) = await ix.AllAsync(ClipKind.Codes, true, default); Console.WriteLine($"{cached.Count(x => x.ReadBlob != null)} of {cached.Length} segments have a current cache");
                var r2 = await Scan(cached); Console.WriteLine($"scan of caches: {r2.Mb} MiB in {r2.Sec:0.0} s = {r2.Mb / r2.Sec:0} MiB/s, {r2.Reads} reads");
                var r3 = await Scan(cached); Console.WriteLine($"scan of caches again: {r3.Mb / r3.Sec:0} MiB/s");
                var r4 = await Scan(raw); Console.WriteLine($"scan of raw segments again: {r4.Mb / r4.Sec:0} MiB/s");
                Console.WriteLine($"same answer raw vs cache: {raw.Length == cached.Length && r1.Top.Select(c => (c.Upload, c.Row, c.Score)).SequenceEqual(r2.Top.Select(c => (c.Upload, c.Row, c.Score)))}; offsets equal: {raw.Zip(cached).All(p => p.First.Blocks.SequenceEqual(p.Second.Blocks))}");
                return 0;
            }
            case "search":
            {
                var q = string.Join(' ', ids); if (q.Length == 0) throw new ArgumentException("clip search \"<text>\"");
                var enc = new ClipTextEncoder(store, a.Get("threads") is { } t ? int.Parse(t) : Math.Max(1, Environment.ProcessorCount / 2), a.Get("model-prefix") ?? ClipTextEncoder.TestModelPrefix);
                var s = new ClipSegmentSearch(store, layout, enc.EmbedAsync);
                JsonObject res = null!;
                for (int rep = 0, reps = a.Get("repeat") is { } rp ? int.Parse(rp) : 1; rep < reps; rep++)   // --repeat N: the 2nd and later searches are the steady state (segment table in memory)
                {
                    res = await s.SearchAsync(q, a.Get("k") is { } k ? int.Parse(k) : 20, a.Get("per-drama") is { } pd ? int.Parse(pd) : 0, default, a.Get("rerank") is { } rr ? int.Parse(rr) : null);
                    var tm = res["timings"]!; if (reps > 1) Console.WriteLine($"search {rep + 1}: ops {tm["storeOps"]} (lists/state {tm["listOps"]}, scan reads {tm["scanReads"]}, rerank reads {tm["rerankReads"]}), text {tm["textMs"]} ms, total {tm["totalMs"]} ms");
                }
                foreach (var h in res["hits"]!.AsArray()) Console.WriteLine($"{(string)h!["upload"]!}  {(string)h["timestamp"]!}  {(double)h["score"]!:F4}  {(string)h["url"]!}");
                Console.WriteLine(res["timings"]!.ToJsonString());
                return 0;
            }
            default: throw new ArgumentException("clip dry-run|write-sample|search|text-model");
        }
    }

    /// <summary>The owner's test vectors of one drama (vec/&lt;id&gt;.f16 and vec/&lt;id&gt;.json: rows [t, chunk, off, len]).</summary>
    public static async Task<(byte[] F16, List<ClipFrame> Frames)> LoadTestVectorsAsync(IStore store, string testPrefix, string id)
    {
        var f16 = (await store.GetAsync(testPrefix + $"vec/{id}.f16", default))?.Data ?? throw new FileNotFoundException($"{testPrefix}vec/{id}.f16");
        var js = (await store.GetAsync(testPrefix + $"vec/{id}.json", default))?.Data ?? throw new FileNotFoundException($"{testPrefix}vec/{id}.json");
        var rows = JsonNode.Parse(Encoding.UTF8.GetString(js))!["rows"]!.AsArray();
        var frames = rows.Select(r => new ClipFrame((float)(double)r![0]!, uint.Parse((string)r[1]!), (uint)(long)r[2]!, (uint)(long)r[3]!)).ToList();
        if (f16.Length != frames.Count * Clip.Dim * 2) throw new InvalidDataException($"{id}: {f16.Length / (Clip.Dim * 2)} vectors, {frames.Count} frame rows");
        return (f16, frames);
    }
}
