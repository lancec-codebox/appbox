using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode vectors-parity --out &lt;dir (on Q:)&gt; (--idfile &lt;file&gt; | --pick N [--prefixes aa,ab,...]) [--node-threads 2] [--server-threads 4] [--exclude-self]`: for real samples already in the store (READ-ONLY: it lists and downloads, never writes),
/// the node way (2 threads) and the server way (4 threads) vectors, compared frame by frame (cosine, frame codes, AI score, face score), and the check verdict with and without the vectors file
/// (the sample files are copied to a local store under --out; the search index and the frame codes are read from the real store). Prints a table and writes parity.json.
/// </summary>
public static class VectorsParity
{
    static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static async Task<int> RunAsync(Args a)
    {
        var o = Console.Out; var cfg = NodeConfig.Load(); var http = Commands.NewHttp(); var paths = new Paths(a.Get("prefix") ?? "index/");
        if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS (read-only use)");
        var outDir = Path.GetFullPath(a.Get("out") ?? throw new ArgumentException("--out <dir> (on Q:)"));
        Directory.CreateDirectory(outDir);
        IStore store = StageZipStore.Wrap(new RestStore(http, cfg.Sas), null);
        int nodeThreads = a.Get("node-threads") is { } nt ? int.Parse(nt) : 2, serverThreads = a.Get("server-threads") is { } stt ? int.Parse(stt) : 4;
        var st = cfg.PreCheck ?? new(); var tools = new Tools(http, cfg);
        var ids = new List<string>();
        if ((a.Get("idfile") ?? a.Get("ids")) is { } idf) ids.AddRange(File.ReadAllLines(idf).Select(x => x.Trim()).Where(x => x.Length > 0));
        if (a.Get("pick") is { } pk)
        {
            int want = int.Parse(pk);
            foreach (var pre in (a.Get("prefixes") ?? "aa,ab,ac,ad,ae,af,ag,ah,ai,aj,ak,al,am,an,ao,ap,aq,ar,as,at,au,av,aw,ax,ay,az,ba,bb,bc,bd,be,bf").Split(','))
            {
                if (ids.Count >= want) break;
                var list = await store.ListAsync(paths.Prefix + "videos/" + pre, false, false, default);
                foreach (var e in list.Where(e => e.Name.EndsWith("/sample/sample.json", StringComparison.Ordinal))) { var id = e.Name.Split('/')[^3]; if (!ids.Contains(id) && ids.Count < want) ids.Add(id); }
                o.WriteLine($"pick: prefix {pre}: {ids.Count}/{want}");
            }
        }
        if (ids.Count == 0) throw new ArgumentException("no ids");
        var analyzer = new PreCheckAnalyzer(tools, cfg, http, store, paths, new SearchIndexCache(Path.Combine(NodeConfig.ConfigDir(), "search-cache"), TimeSpan.FromMinutes(st.IndexRecheckMinutes))) { InProcess = true };
        if (await analyzer.UnavailableAsync(st, default) is { } why) { o.WriteLine("cannot run: " + why); return 1; }
        StreamedCodesScan.Current = new StreamedCodesScan(store, paths) { ChunkBytes = 64 << 20, InFlight = 8, Threads = serverThreads };
        var idx = await new SearchIndexCache(Path.Combine(NodeConfig.ConfigDir(), "search-cache"), TimeSpan.FromMinutes(st.IndexRecheckMinutes)).GetAsync(store, paths, default) ?? throw new InvalidOperationException("no search index");
        var local = new LocalStore(Path.Combine(outDir, "store"));
        var stage = new PreCheckStage(tools, analyzer, st, Commands.VersionString);
        var identity = await analyzer.VectorsIdentityAsync(st, default);
        o.WriteLine($"identity: {identity.ToJson().ToJsonString()}");
        var rows = new JsonArray(); double worstCos = 1; string worstWhere = "-"; int codeDiffs = 0, verdictDiffs = 0;
        o.WriteLine($"{"id",-12} {"frames",6} {"minCos",9} {"codes",6} {"aiΔ",8} {"faceΔ",8} {"node s",7} (frames/sscd/faces) {"check A s",9} {"check B s",9} verdict");
        int pause = a.Get("pause-seconds") is { } ps ? int.Parse(ps) : 20;   // the storage breaker allows 200 store ops a minute: a sample's two checks scan the codes (about 130 reads)
        foreach (var id in ids)
        {
            if (rows.Count > 0 && pause > 0) await Task.Delay(TimeSpan.FromSeconds(pause));
            try
            {
                // the sample's files, read from the store into the local store and a work folder (the only writes are local, on Q:)
                var m = JsonNode.Parse((await store.GetAsync(paths.Video(id, SampleStage.Dir + "sample.json"), default))!.Data)!.AsObject();
                var work = Path.Combine(outDir, "work", id); Directory.CreateDirectory(work);
                var names = new List<string> { "sample.json", "info.json" }; names.AddRange((m["segments"] as JsonArray)!.Select(x => (string)x!["file"]!)); if ((string?)m["audio"] is { Length: > 0 } au) names.Add(au);
                foreach (var n in names)
                {
                    var f = Path.Combine(work, n);
                    if (await store.HeadAsync(paths.Video(id, SampleStage.Dir + n), default) == null) continue;
                    await store.DownloadToFileAsync(paths.Video(id, SampleStage.Dir + n), f, default);
                    await local.PutFileAsync(paths.Video(id, SampleStage.Dir + n), f, "application/octet-stream", null, default);
                }
                var segs = (m["segments"] as JsonArray)!.Select(sg => new SampleSegment(Path.Combine(work, (string)sg!["file"]!), (double)sg["start"]!, (double)sg["end"]!, (double?)sg["position"] ?? 0.5)).ToList();
                // node way (the node's thread count) and server way (the server's)
                var sw = Stopwatch.StartNew(); var node = await analyzer.ComputeVectorsAsync(segs, st, nodeThreads, _ => { }, default); double nodeSecs = sw.Elapsed.TotalSeconds;
                var srv = await analyzer.ComputeVectorsAsync(segs, st, serverThreads, _ => { }, default);
                var rn = AiProbe.RowsFromF16(node.F16); var rs = AiProbe.RowsFromF16(srv.F16);
                if (rn.Length != rs.Length) throw new InvalidOperationException($"frame counts differ: {rn.Length} vs {rs.Length}");
                double minCos = 1; int worstFrame = -1, codeDiff = 0;
                for (int i = 0; i < rn.Length; i++)
                {
                    var x = (float[])rn[i].Clone(); var y = (float[])rs[i].Clone(); Sscd.L2Normalize(x); Sscd.L2Normalize(y);
                    double dot = 0; for (int d = 0; d < x.Length; d++) dot += (double)x[d] * y[d];
                    if (dot < minCos) { minCos = dot; worstFrame = i; }
                    if (!FrameCodes.Code(x, idx.Mean).AsSpan().SequenceEqual(FrameCodes.Code(y, idx.Mean))) codeDiff++;
                }
                foreach (var r in rn) Sscd.L2Normalize(r); foreach (var r in rs) Sscd.L2Normalize(r);
                double aiD = Math.Abs(AiProbe.Default.Score(rn) - AiProbe.Default.Score(rs));
                double faceD = node.Face?.Score is { } fn && srv.Face?.Score is { } fs ? Math.Abs(fn - fs) : (node.Face?.Score == srv.Face?.Score ? 0 : double.NaN);
                if (minCos < worstCos) { worstCos = minCos; worstWhere = $"{id} frame {worstFrame}"; }
                codeDiffs += codeDiff;
                // the verdict, without and with the vectors file (both on the local copy of the sample files; the lookup reads the real store)
                async Task<(PreCheckStage.Run? Run, double Secs)> Check()
                {
                    var job = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=" + id, 360, null); job.JobId = id;
                    var ctx = new JobContext { Job = job, Stage = "check", Store = local, Paths = paths, NodeId = "parity", Token = default, ThreadShare = () => serverThreads, Report = (_, _) => { }, ExcludeId = a.Has("exclude-self") ? id : null };
                    var s2 = Stopwatch.StartNew(); var run = await stage.AnalyzeSampleAsync(ctx, null, default, strict: true); return (run, s2.Elapsed.TotalSeconds);
                }
                var A = await Check();
                var outp = SampleVectorsIo.Build(node, identity, Commands.VersionString, "parity", Protocol.NowUtc());
                await local.PutAsync(paths.Video(id, SampleStage.Dir + SampleVectorsFile.BinName), outp.Bin, null, null, false, default, "application/octet-stream");
                await local.PutAsync(paths.Video(id, SampleStage.Dir + SampleVectorsFile.JsonName), JsonSerializer.SerializeToUtf8Bytes(outp.Meta), null, null, false, default);
                var B = await Check();
                bool usedFile = (double?)B.Run!.Record["seconds"]?["vectorsFromNode"] == 1;
                string Canon(JsonObject r) { var c = (JsonObject)r.DeepClone(); foreach (var k in new[] { "seconds", "threads", "source", "at", "version", "node" }) c.Remove(k); return c.ToJsonString(); }
                var diffKeys = new List<string>(); var ra = A.Run!.Record; var rb = B.Run.Record;
                foreach (var k in ra.Select(x => x.Key).Union(rb.Select(x => x.Key)).Distinct()) if (k is not ("seconds" or "threads" or "source" or "at" or "version" or "node") && ra[k]?.ToJsonString() != rb[k]?.ToJsonString()) diffKeys.Add(k);
                bool same = Canon(ra) == Canon(rb) && usedFile; if (!same) verdictDiffs++;
                var dec = $"{(string?)ra["decision"]}/{(string?)rb["decision"]} {(same ? "identical" : "DIFF[" + string.Join(",", diffKeys) + (usedFile ? "" : ", file not used") + "]")}";
                o.WriteLine($"{id,-12} {rn.Length,6} {minCos,9:0.000000} {codeDiff,6} {aiD,8:0.0000} {faceD,8:0.0000} {nodeSecs,7:0.0} ({F(node.Secs.GetValueOrDefault("frames"))}/{F(node.Secs.GetValueOrDefault("sscd"))}/{F(node.Secs.GetValueOrDefault("aiFaces"))}) {A.Secs,9:0.0} {B.Secs,9:0.0} {dec}");
                rows.Add(new JsonObject { ["id"] = id, ["frames"] = rn.Length, ["minCosine"] = minCos, ["worstFrame"] = worstFrame, ["codeDiffs"] = codeDiff, ["aiDelta"] = aiD, ["faceDelta"] = double.IsNaN(faceD) ? null : faceD, ["nodeSeconds"] = nodeSecs, ["nodeFrames"] = node.Secs.GetValueOrDefault("frames"), ["nodeSscd"] = node.Secs.GetValueOrDefault("sscd"), ["nodeFaces"] = node.Secs.GetValueOrDefault("aiFaces"), ["checkWithoutFile"] = A.Secs, ["checkWithFile"] = B.Secs, ["decisionWithout"] = (string?)ra["decision"], ["decisionWith"] = (string?)rb["decision"], ["verdictIdentical"] = same, ["differingKeys"] = new JsonArray(diffKeys.Select(k => (JsonNode)k).ToArray()), ["fileUsed"] = usedFile, ["vectorsBytes"] = outp.Bin.Length });
                try { Directory.Delete(work, true); } catch { }
            }
            catch (Exception e) when (e is not OperationCanceledException) { o.WriteLine($"{id,-12} FAILED: {Redact.Sas(e.Message)}"); rows.Add(new JsonObject { ["id"] = id, ["error"] = Redact.Sas(e.Message) }); }
        }
        o.WriteLine($"worst frame over {rows.Count(r => r!["error"] == null)} samples: cosine {worstCos:0.000000} at {worstWhere}; frame-code differences {codeDiffs}; verdicts that differ {verdictDiffs}");
        File.WriteAllText(Path.Combine(outDir, "parity.json"), new JsonObject { ["worstCosine"] = worstCos, ["worstFrame"] = worstWhere, ["codeDiffs"] = codeDiffs, ["verdictDiffs"] = verdictDiffs, ["nodeThreads"] = nodeThreads, ["serverThreads"] = serverThreads, ["samples"] = rows }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        http.Dispose();
        return codeDiffs == 0 && verdictDiffs == 0 && worstCos >= 0.9999 ? 0 : 4;
    }
}
