using System.Diagnostics;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode describe prominent-faces [--ids file | ids...] [--random N [--seed S]] [--export dir] [--out-local dir] --dry-run` (owner gate 2026-12-21): for each stored entry, ranks the faces of cast/faces.json by
/// appearances and lists the prominent ones (top 6, or >= 25% of the top face) that no cast row owns: the entries the gate would stop (<see cref="ProminentFaces.Source"/>). Read-only: the entry row, then
/// cast.zip's faces.json by byte range, per id in one metered step (the 200 ops/min breaker holds). There is no live pass yet: it waits for the owner's decision on the dry-run count.
/// </summary>
public static class ProminentFacesCommand
{
    /// <summary>The ONLY fields a live pass writes: the gated cast, the problems record with the gate rows, and entryVersion + 1.</summary>
    public static JsonObject LiveProps(JsonObject gatedRow, int version) => new() { ["entryCast"] = (string?)gatedRow["entryCast"], ["entryProblems"] = (string?)gatedRow["entryProblems"], ["entryVersion"] = version + 1 };

    public static async Task<int> RunAsync(Args a)
    {
        bool live = a.Has("live");
          if (!live && !(a.Has("dry-run") || a.Has("dry"))) throw new InvalidOperationException("describe prominent-faces needs --dry-run (read-only) or --live (reviews and writes the entry's cast and problems)");
        var ids = new List<string>(); var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        var export = a.Get("export") ?? "Q:/src/workspace/drama-index/entries-export-20261219";
        if (a.Get("random") is { } rn)
        {
            var all = Directory.GetFiles(Path.Combine(export, "entries", "v1", "d"), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)).Where(x => !ids.Contains(x)).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var rng = new Random(int.TryParse(a.Get("seed"), out var sd) ? sd : 1);
            ids.AddRange(all.OrderBy(_ => rng.Next()).Take(int.Parse(rn)));
        }
        if (ids.Count == 0) throw new ArgumentException("describe prominent-faces <id>|--ids <file> [--random N] --dry-run");
        var cfg = NodeConfig.Load();
        if (a.Has("show"))
        {   // read-only: what the stored row holds (entryCast, entryFaces, entryProblems, entryVersion/Source/At) for each id
            var sh = Commands.NewHttp(); var tb = cfg.OpenCommandTable(sh, true);
            foreach (var raw0 in ids)
            {
                var id0 = RepairFacesCommand.Resolve(raw0, export);
                var r0 = await tb.GetAsync(MediaTables.Upload, id0, ["entryCast", "entryFaces", "entryVersion", "entrySource", "entryAt", "entryProblems"], default);
                Console.WriteLine($"== {raw0} ({id0}) version {r0?.Num("entryVersion")} source {r0?.Str("entrySource")} at {r0?.Str("entryAt")}");
                Console.WriteLine("entryCast: " + (r0?.Str("entryCast") ?? "(none)"));
                Console.WriteLine("entryFaces: " + (r0?.Str("entryFaces") ?? "(none)"));
                Console.WriteLine("entryProblems: " + (r0?.Str("entryProblems") ?? "(none)"));
                await Task.Delay(1500);
            }
            return 0;
        }
        if (string.IsNullOrEmpty(cfg.Sas) || !cfg.HasTable) throw new InvalidOperationException("prominent-faces needs the store SAS and the media table");
        var http = Commands.NewHttp(); var paths = new Paths(a.Get("prefix") ?? "index/");
        var store = new OpCountingStore(new RestStore(http, cfg.Sas), true); IMediaTable table = cfg.OpenCommandTable(http, !live);
        var gateRun = live ? new WindowedRun(http, DescribeRunConfig.Resolve(cfg.DescribeRun, AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable), k => a.Get(k), Environment.GetEnvironmentVariable), error: s => Console.Error.WriteLine("gate: " + RepairFacesCommand.Redact(s))) : null;
        int written = 0;
        var outDir = a.Get("out-local"); if (outDir != null) Directory.CreateDirectory(outDir);
        int stopped = 0, clean = 0, failed = 0; var report = new JsonArray();
        foreach (var raw in ids)
        {
            var id = RepairFacesCommand.Resolve(raw, export);
            try
            {
                using var step = StoreMeter.Current.BeginStep(RepairFacesCommand.StepBudget, "prominent-faces " + id, "prominent-faces", id);
                var row = await table.GetAsync(MediaTables.Upload, id, ["entryCast", "entryVersion", "entryProblems"], default) ?? throw new InvalidOperationException("no upload row");
                if (row.Num("entryVersion") is not { } v || v < 1) throw new InvalidOperationException("no entry");
                var cast = JsonNode.Parse(row.Str("entryCast") ?? "[]") as JsonArray ?? [];
                var samples = await RepairFacesCommand.ReadSamplesAsync(store, paths, id, default);
                var un = ProminentFaces.Uncast(samples, ProminentFaces.CastFaces(cast));
                var credits = ProminentFaces.UnassignedCredits(row.Str("entryProblems"), cast);
                var smell = ProminentFaces.LeadFaceSmells(cast, samples.ToDictionary(kv => kv.Key, kv => kv.Value.Count));
                if (un.Count > 0 || smell.Count > 0) stopped++; else clean++;
                var top = samples.OrderByDescending(kv => kv.Value.Count).Take(6).Select(kv => $"{kv.Key}:{kv.Value.Count}");
                Console.WriteLine($"{raw} ({id}): {(un.Count > 0 || smell.Count > 0 ? "STOP " + (un.Count > 0 ? ProminentFaces.Source + " " + ProminentFaces.Summarize(un) : "") + (smell.Count > 0 ? " " + ProminentFaces.LeadFaceSource + " lead without face: " + string.Join(", ", smell) : "") : "ok")}; top {string.Join(" ", top)}; cast faces [{string.Join(",", ProminentFaces.CastFaces(cast))}]{(credits.Count > 0 ? "; unassigned credits " + string.Join(" | ", credits) : "")}; {store.Reads} read(s)");
                if (live && (un.Count > 0 || smell.Count > 0))
                {   // the gate on the stored row: the same GateAsync as the describe write; only entryCast, entryProblems and entryVersion are written
                    var full = await table.GetAsync(MediaTables.Upload, id, ["entryCast", "entryProblems", "entryVersion"], default) ?? throw new InvalidOperationException("no upload row");
                    var urow = new JsonObject { ["entryCast"] = full.Str("entryCast") ?? "[]", ["entryProblems"] = full.Str("entryProblems") };
                    var job = new StoreJob(store, paths, id);
                    var gate = await ProminentFaces.GateAsync(urow, samples, (p, imgs) => gateRun!.FaceCallAsync(p, imgs, default), f => RepairFacesCommand.StillsAsync(store, paths, id, f.Id, default).GetAwaiter().GetResult(), async (p, imgs) => { var ans = await gateRun!.FaceCallAsync(p, imgs, default, "record_lead_face"); Console.WriteLine($"{raw}: lead reviewer answered {(ans == null ? "(nothing: the call failed)" : ans.ToJsonString())}; {imgs.Count} still(s)"); return ans; });
                    if (gate != null)
                    {
                        Console.WriteLine($"{raw}: gate: {ProminentFaces.Summarize(gate.Found)}; settled {gate.Done.Count} ({string.Join(" | ", gate.Done)}), left {gate.Left.Count}, lead without face {gate.LeadFace.Count}");
                        var origProblems = full.Str("entryProblems"); bool dupes = ProminentFaces.DedupeLead(origProblems) != origProblems;
                        if (!gate.Changed && !dupes) Console.WriteLine($"{raw}: nothing written (the reviewer changed no cast row; entryVersion stays {full.Num("entryVersion")})");
                        else
                        {
                            if (!gate.Changed) urow["entryProblems"] = ProminentFaces.DedupeLead(origProblems);   // only the stored duplicates go; nothing else changes
                            var props = LiveProps(urow, (int)(full.Num("entryVersion") ?? 0));
                            await table.MergeAsync(MediaTables.Upload, id, props, default); written++;
                            Console.WriteLine($"{raw}: written (entryVersion {full.Num("entryVersion")} -> {props["entryVersion"]}; cast {(gate.Changed ? "changed" : "unchanged, duplicate lead-face rows removed")})");
                            if ((urow["entryProblems"]?.ToString() ?? "").Contains("roles swapped"))
                            {   // the lead rows changed: re-cut the cover (repair-pictures --landscape; portrait entries are skipped by it) and clear the open entryCover row when it applied
                                var rc = await RepairPicturesCommand.RunAsync(Args.Parse(["repair-pictures", "--landscape", id]));
                                if (rc == 0 && RepairPicturesCommand.LastApplied > 0)
                                {
                                    var again = await table.GetAsync(MediaTables.Upload, id, ["entryProblems", "entryVersion"], default);
                                    var np = ProminentFaces.CoverRepaired(again?.Str("entryProblems"));
                                    await table.MergeAsync(MediaTables.Upload, id, new JsonObject { ["entryProblems"] = np, ["entryVersion"] = (again?.Num("entryVersion") ?? 0) + 1 }, default);
                                    Console.WriteLine($"{raw}: cover rebuilt after the swap; entryCover row cleared");
                                }
                                else Console.WriteLine($"{raw}: swap: the cover was not rebuilt (repair-pictures applied {RepairPicturesCommand.LastApplied}; it only re-cuts landscape entries): the entryCover row stays open");
                            }
                        }
                    }
                }
                report.Add(new JsonObject { ["id"] = raw, ["upload"] = id, ["stop"] = un.Count > 0 || smell.Count > 0, ["uncast"] = new JsonArray(un.Select(f => (JsonNode?)new JsonObject { ["face"] = f.Id, ["count"] = f.Count, ["rank"] = f.Rank, ["first"] = f.First, ["last"] = f.Last }).ToArray()), ["leadWithoutFace"] = new JsonArray(smell.Select(s => (JsonNode?)s).ToArray()), ["credits"] = new JsonArray(credits.Select(c => (JsonNode?)c).ToArray()) });
            }
            catch (Exception e) { failed++; Console.WriteLine($"{raw}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
            await Task.Delay(int.TryParse(a.Get("pace-ms"), out var pm) ? pm : 4500);   // ~9 store ops per id: about 120 ops a minute, under the 200 breaker
        }
        if (outDir != null) File.WriteAllText(Path.Combine(outDir, "prominent-faces.dry.json"), report.ToJsonString(Roster.Pretty));
        Console.WriteLine($"totals: {ids.Count} id(s), {stopped} the gate would stop, {clean} clean, {failed} failed; store reads {store.Reads} (writes {store.Writes}); {(live ? written + " written" : "dry run: nothing written")}");
        return failed == 0 ? 0 : 1;
    }
}
