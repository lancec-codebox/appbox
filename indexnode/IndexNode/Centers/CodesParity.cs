using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.181: `indexnode search codes-parity --out &lt;dir&gt; [--day yyyy-MM-dd] [--max N] [--frames 100] [--top 20] [--codes-chunk-mb 64] [--codes-in-flight 8]`: every captured scene search (captures/ of the index)
/// run through the memory-mapped local copy and through the streamed scan (<see cref="StreamedCodesScan"/>); the k nearest and the hits must be identical. All captures are then sent to the streamed scan at once
/// (one batch) and compared again. Reads the store only; the report goes to &lt;dir&gt;/parity.json.
/// </summary>
public static class CodesParity
{
    public static async Task<int> RunAsync(Args a)
    {
        var (cfg, store, paths, http) = CentersCommands.OpenStore(a);
        var outDir = a.Get("out") ?? throw new ArgumentException("codes-parity --out <dir>"); Directory.CreateDirectory(outDir);
        int k = a.Get("frames") is { } fk ? int.Parse(fk) : (cfg.PreCheck ?? new()).SearchFrames, top = a.Get("top") is { } tp ? int.Parse(tp) : 20, max = a.Get("max") is { } mx ? int.Parse(mx) : int.MaxValue;
        int threads = a.Get("threads") is { } t ? int.Parse(t) : cfg.EffectiveThreads;
        var ct = CancellationToken.None; var tools = new Tools(http, cfg);
        var idx = await SearchData.LoadAsync(store, paths, null, ct) ?? throw new InvalidOperationException("no search index");
        Console.WriteLine($"index v{idx.Version}: {idx.Uploads.Count} uploads, codes missing {idx.CodesMissing}");
        var prefix = SearchCapture.Dir(paths) + (a.Get("day") is { } day ? day + "/" : "");
        var docs = (await store.ListAsync(prefix, false, false, ct)).Select(b => b.Name).Where(n => n.EndsWith(".json", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal).Take(max).ToList();
        Console.WriteLine($"{docs.Count} captures under {prefix}");
        var sw = Stopwatch.StartNew();
        var view = await new FrameCodesCache(Path.Combine(NodeConfig.ConfigDir(), "frame-codes")).ViewAsync(store, paths, idx, ct);
        Console.WriteLine($"local copy: {view.Frames:N0} frames, {view.Missing} uploads without codes, {sw.Elapsed.TotalSeconds:F1}s");
        var scan = new StreamedCodesScan(store, paths) { ChunkBytes = (a.Get("codes-chunk-mb") is { } cm ? int.Parse(cm) : 64) << 20, InFlight = StreamedCodesScan.InFlightFrom(a.Get("codes-in-flight")), Threads = threads };
        var tmp = Path.Combine(outDir, "img"); Directory.CreateDirectory(tmp);
        var rows = new JsonArray(); var queries = new List<(string Doc, float[] Q, ulong[] Code)>(); int failed = 0;
        long peakWs = 0; void Ws() { var w = Process.GetCurrentProcess().WorkingSet64; if (w > peakWs) peakWs = w; }
        foreach (var name in docs)   // phase 1: embed every captured picture (2 store reads each)
        {
            try
            {
                var doc = JsonNode.Parse((await store.GetAsync(name, ct))!.Data)!.AsObject();
                if ((string?)doc["route"] != "search") continue;
                var blob = (string)doc["image"]!["blob"]!; var fl = doc["fields"] as JsonObject;
                bool trim = fl?["trim"] is { } tr && ((string?)tr.ToString()) is "true" or "1";
                var local = Path.Combine(tmp, Path.GetFileName(blob)); await File.WriteAllBytesAsync(local, (await store.GetAsync(blob, ct))!.Data, ct);
                var q = await CentersCommands.EmbedImageAsync(tools, cfg, http, local, ct, trim);
                var qn = (float[])q.Clone(); Vec.Normalize(qn);
                queries.Add((name, q, FrameCodes.Code(qn, idx.Mean)));
            }
            catch (Exception e) { failed++; rows.Add(new JsonObject { ["capture"] = name, ["error"] = e.Message }); Console.WriteLine($"FAIL  {name}: {e.Message}"); }
        }
        Console.WriteLine($"{queries.Count} captures embedded; one streamed batch next");
        // phase 2: every capture is its own request, all sent at once = one scan; plus one request with all of them (the check's many-frames way)
        var codes = queries.Select(x => x.Code).ToList();
        var bsw = Stopwatch.StartNew();
        var oneReq = scan.NearestAsync(idx, codes, k, ct);
        var each = queries.Select(x => scan.NearestAsync(idx, [x.Code], k, ct)).ToList();
        var (mr, mi) = await oneReq; var eachR = await Task.WhenAll(each); Ws();
        double batchSec = bsw.Elapsed.TotalSeconds;
        var many = view.NearestMany(codes, k, threads);
        int same = 0, diff = 0; bool manySame = true;
        for (int i = 0; i < codes.Count; i++)
        {
            var want = many[i].Select(h => (h.Upload, h.Row, h.Dist)).ToList();
            bool one = want.SequenceEqual(eachR[i].Hits[0].Select(h => (h.Upload, h.Row, h.Dist)));
            bool inMany = want.SequenceEqual(mr[i].Select(h => (h.Upload, h.Row, h.Dist)));
            manySame &= inMany; if (one) same++; else diff++;
            var o = eachR[i].Hits[0].Select(h => h.Upload).Distinct().Count();
            rows.Add(new JsonObject { ["capture"] = queries[i].Doc, ["nearSame"] = one, ["inManySame"] = inMany, ["uploadsInNearest"] = o });
            Console.WriteLine($"{(one && inMany ? "same" : "DIFF")}  {queries[i].Doc}");
        }
        // offsets/times of the streamed hits equal the mapped view's
        int offDiff = 0;
        for (int i = 0; i < codes.Count; i++) foreach (var h in eachR[i].Hits[0]) if (view.Uploads[h.Upload]!.Offset(h.Row) != h.Offset || view.Uploads[h.Upload]!.Time(h.Row) != h.Time) offDiff++;
        // phase 3: the final hits of the first capture, both ways (after a pause so the store-ops breaker stays closed)
        bool hitsSame = true; string? topM = null, topS = null;
        if (queries.Count > 0)
        {
            Console.WriteLine("pausing 70 s for the store-ops window"); await Task.Delay(70_000, ct);
            var (hm, _) = await FrameCodeSearch.QueryAsync(store, paths, view, queries[0].Q, k, top, threads, ct, true, threads);
            await Task.Delay(70_000, ct);
            var (hs, _, _) = await FrameCodeSearch.QueryStreamedAsync(store, paths, scan, idx, queries[0].Q, k, top, threads, ct, true); Ws();
            hitsSame = hm.Select(h => (h.Upload, h.Row, h.Score, h.Time)).SequenceEqual(hs.Select(h => (h.Upload, h.Row, h.Score, h.Time)));
            topM = hm.FirstOrDefault()?.Upload; topS = hs.FirstOrDefault()?.Upload;
        }
        var report = new JsonObject
        {
            ["indexVersion"] = idx.Version, ["captures"] = queries.Count, ["same"] = same, ["different"] = diff, ["failed"] = failed, ["k"] = k, ["top"] = top,
            ["manyQueriesSame"] = manySame, ["offsetTimeDifferences"] = offDiff, ["firstCaptureHitsSame"] = hitsSame, ["firstTopMapped"] = topM, ["firstTopStreamed"] = topS,
            ["batch"] = new JsonObject { ["requests"] = each.Count + 1, ["seconds"] = Math.Round(batchSec, 2), ["maxBatch"] = eachR.Select(r => r.Info.Batch).Append(mi.Batch).Max(), ["scans"] = eachR.Select(r => r.Info.Scan).Append(mi.Scan).Distinct().Count(), ["maxQueueMs"] = Math.Round(eachR.Select(r => r.Info.QueueMs).Append(mi.QueueMs).Max(), 1), ["mb"] = Math.Round(mi.Bytes / 1048576.0, 0), ["reads"] = mi.Reads },
            ["chunkMB"] = scan.ChunkBytes >> 20, ["inFlight"] = scan.InFlight, ["peakWorkingSetMB"] = peakWs >> 20, ["health"] = scan.Health(), ["rows"] = rows,
        };

        await File.WriteAllTextAsync(Path.Combine(outDir, "parity.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        Console.WriteLine($"parity: {same} same, {diff} different, {failed} failed; many-queries same {manySame}; offset/time diffs {offDiff}; first-capture hits same {hitsSame}; batch {each.Count + 1} requests in {batchSec:F1}s; peak working set {peakWs >> 20} MB");
        return diff == 0 && failed == 0 && manySame && offDiff == 0 && hitsSame ? 0 : 1;
    }
}
