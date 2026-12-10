using System.Globalization;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>Where the queue meets the actors stage: the manual add line, `actors add`, `actors run`, `actors index` and the options of the node's stage.</summary>
public static class ActorsAdd
{
    public static bool AiFlagged(JsonObject? root) => AiHold.Flagged(root);

    /// <summary>The add line of a manual add: the job's reason marks it as added by hand (the stage keeps such an upload in even when it is flagged); a finished or failed entry is queued again (force).</summary>
    public static QLine ManualLine(string id, QEntry? existing, int priority) => QLine.Add(id, "actors", new JobDescriptor { Stage = "actors", JobId = id, Priority = priority, AddedAt = Protocol.NowUtc(), Reason = ActorsStage.ManualReason }, Protocol.NowUtc(), null, null, null, force: existing != null);
}

public static class ActorsCommandCast
{
}

public static class ActorsCommandSupport
{
    /// <summary>--preds listed: the predecessors of <paramref name="id"/> (lower grouping.seq, seq order) restricted to the listed ids.</summary>
    public static async Task<IReadOnlyList<string>> ListedAsync(IStore store, Paths paths, string id, IReadOnlyList<string> listed, CancellationToken ct)
    {
        var vj = await VideoJson.ReadAsync(store, paths, id, ct); var all = await ActorsStage.PredecessorsAsync(store, paths, id, ActorsStage.SeqOf(vj?.Root["grouping"] as JsonObject), listed, ct);
        var set = listed.ToHashSet(StringComparer.Ordinal); return all.Where(set.Contains).ToList();
    }
}

public static class ActorsCommand
{
    /// <summary>2026-12-10: what the AI check of the actors indexes reads from the rows (Verdict and the probe flag both live in s_ai).</summary>
    static readonly string[] AiSelect = [MediaRecords.Prop("ai")];
    const string Use = "actors build --ids <file> --out-local <dir> [...]  |  actors add <id>... [--dry-run]  |  actors run <id>... [--dry-run] [--out-local <dir>] [--prefix <p>] [--manual] [--preds all|listed]  |  actors index [--dry-run] [--out-local <dir>] [--prefix <p>]  |  actors who <image>... [--people-lookup] [--top 5] [--input-local <dir>]  |  actors people [--dry-run] [--out-local <dir>] [--again] [--from-scratch] [--rows] [--threads <n>]  |  actors rows [--dry-run]   (0.13.38: the actor count of the published index, and one row per actor into the media table)   (shared: [--child-probe <file>] [--tiebreak-cut 0.64] [--threads N])";

    /// <summary>0.13.32: the cast step's repair mode for the claimed upload: the repaired cast state under index/actors/; false when its grouping record is not there yet (the step then records v1).</summary>
    public static async Task<bool> CastRepairAsync(ActorsStage stage, JobContext ctx, CancellationToken ct)
    {
        var vj = await VideoJson.ReadAsync(ctx.Store, ctx.Paths, ctx.BlobName, ct); if (vj?.Root["grouping"] is not System.Text.Json.Nodes.JsonObject) return false;
        var q = ctx.Queue; var io = new ActorsIO(ctx.Store, ctx.Paths);
        var r = await stage.RepairAsync(io, ctx.BlobName, false, Math.Max(1, ctx.ThreadShare()), ct, q == null ? null : up => q.Read(st => st.Get(up) is { } sub && sub.Entries.Values.Any(e => e.Hold == "ai")), q?.Read(ActorsStage.GroupOfQueue));
        Log.Info($"cast repair {r.Id}: " + (r.Skipped ?? (r.Reused ? $"already repaired ({r.Units} units)" : $"{r.Units} units ({r.FacesUsed} faces, {r.ChildUnits} child), {r.R50Units} r50 vectors")));
        return r.Skipped == null;
    }

    public static ActorsStage NewStage(IStore store, HttpClient http, Args a, bool dry, string? outLocal, ActorsBuild.Probe? probe)
    {
        double cut = a.Get("tiebreak-cut") is { } tc ? double.Parse(tc, CultureInfo.InvariantCulture) : 0.64; string? path = null; var gate = new object();
        string Path_() { lock (gate) return path ??= CastReembed.ModelPathAsync("w600k_r50", http, default).GetAwaiter().GetResult(); }
        return new ActorsStage(store, probe, cut, dry, outLocal) { MakeR50 = () => new ArcFace(Path_(), 1), Rebuild = a.Has("rebuild"), SplitUnits = !a.Has("no-unit-split") };   // 0.13.101
    }

    public static async Task<int> RunAsync(Args a)
    {
        var sub = a.Positional.FirstOrDefault(); if (sub == "build") return await ActorsBuild.Main2(a);
        if (sub is not ("add" or "run" or "index" or "rows" or "announce" or "people" or "who")) throw new ArgumentException(Use);
        if (sub == "who")
        {   // 0.13.146 (dev, read-only): the service's actor search for local pictures, without a server: the faces of each picture and the nearest actors (the actor index, or with --people-lookup the people index); --input-local reads the index from a folder (what `actors people --out-local` wrote)
            var wcfg = NodeConfig.Load(); using var whttp = Commands.NewHttp(); var wpaths = new Paths(a.Get("prefix") ?? "index/");
            IStore wstore = a.Get("input-local") is { } il ? new LocalStore(Path.GetFullPath(il)) : CentersCommands.OpenStore(a).Item2;
            var look = new LookServer(wstore, wpaths, new Tools(whttp, wcfg), whttp, new SearchIndexCache(Path.Combine(Path.GetTempPath(), "who-" + Guid.NewGuid().ToString("N")[..8]), TimeSpan.FromMinutes(5)), a.Get("threads") is { } wt ? int.Parse(wt) : wcfg.EffectiveThreads) { People = a.Has("people-lookup") };
            if (look.People) Console.WriteLine("warm: " + await look.WarmPeopleAsync(CancellationToken.None));   // 0.13.149: the load `serve` does at start, so the first picture's timings are a search, not the load
            foreach (var img in a.Positional.Skip(1))
            {
                var r = await look.ActorsSearchAsync(await File.ReadAllBytesAsync(img), a.Get("top") is { } tp ? int.Parse(tp) : 5, CancellationToken.None);
                Console.WriteLine($"{Path.GetFileName(img)}: index v{r["actorIndex"]}, {(r["faces"] as System.Text.Json.Nodes.JsonArray)!.Count} face(s), {r["timings"]!.ToJsonString()}");
                foreach (var f in (r["faces"] as System.Text.Json.Nodes.JsonArray)!) Console.WriteLine("  face: " + string.Join("; ", (f!["actors"] as System.Text.Json.Nodes.JsonArray)!.Select(x => $"{x!["actor"]} {x["cosine"]} ({x["dramas"]} dramas, {x["upload"]} {x["unit"]})")));
            }
            return 0;
        }
        var (cfg, store, paths, http) = CentersCommands.OpenStore(a); using var _h = http; bool dry = a.Has("dry-run"); var ct = CancellationToken.None; var outLocal = a.Get("out-local");
        if (outLocal != null) outLocal = Path.GetFullPath(outLocal);
        var ids = a.Positional.Skip(1).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList(); var ops0 = StoreMeter.Current.Total;
        if (sub == "add")
        {
            if (ids.Count == 0) throw new ArgumentException(Use);
            await JobQueue.RequireSnapshotAsync(store, paths, ct); var q = new JobQueue(store, paths, "cli"); await q.LoadAsync(ct); var lines = new List<QLine>();
            foreach (var id in ids)
            {
                var vj = await VideoJson.ReadAsync(store, paths, id, ct); var ex = q.Read(st => st.Entry(id, "actors")); var ai = ActorsAdd.AiFlagged(vj?.Root);
                if (vj == null) { Console.WriteLine($"  {id}: no video.json (skipped)"); continue; }
                if (!q.Read(st => st.Entry(id, "group")?.Final == true)) { Console.WriteLine($"  {id}: its group step is not done (skipped)"); continue; }
                lines.Add(ActorsAdd.ManualLine(id, ex, q.Read(st => st.Entry(id, "group")?.Priority ?? 0))); Console.WriteLine($"  {id}: {(dry ? "would queue" : "queued")} actors, added by hand{(ai ? " (AI-flagged: kept in)" : "")}{(ex != null ? $" (was {ex.State})" : "")}");
            }
            if (!dry && lines.Count > 0) await q.AppendLinesAsync(lines, ct);
            Console.WriteLine($"{(dry ? "dry run, nothing written: " : "")}{lines.Count} of {ids.Count} upload(s) {(dry ? "would be " : "")}queued; store ops {StoreMeter.Current.Total - ops0}");
            return lines.Count == ids.Count ? 0 : 1;
        }
        var io = new ActorsIO(store, paths, dry, outLocal);
        if (sub == "people")
        {   // 0.13.145: the people index (the new actor index, built beside the old one from its head: uploads.json + r50.f16); AI uploads are left out by their video.json (the aggregate, read once)
            Dictionary<string, VideoJson.Doc?>? aiDocs = null; int pth = a.Get("threads") is { } pt ? int.Parse(pt) : 0;   // 2026-12-10: with the table, ONE query ($select ai, aiFlag) covers every upload; an id it lacks has no record (no per-upload read) int pth = a.Get("threads") is { } pt ? int.Parse(pt) : 0;
            if (a.Has("rows"))
            {   // 0.13.146: every identity of the published people index gets (or refreshes) its row; nothing is built. With --dry-run or no table only the counts are printed
                var (px, _) = await PeopleIndex.LoadAsync(new ActorsIO(store, paths), ct, vec: false);
                if (px == null) { Console.WriteLine("no people index yet"); return 1; }
                var pstate = PeopleRows.State(px.Reg); var prows = PeopleRows.Rows(null, px.Reg);
                Console.WriteLine($"people index v{px.Version}: {px.Uploads.Count} uploads, {px.Count} people, {pstate.Count} identities ever made, {pstate.Values.Count(v => v.Into != 0)} of them merged into another, {px.Reg.ById.Values.Sum(i => i.AnchorKeys.Count)} anchors");
                if (dry || outLocal != null || MediaTables.For(store) is not { } ptable) { Console.WriteLine($"{(dry ? "dry run" : outLocal != null ? "--out-local" : "no media table configured")}: {prows.Count} rows not written; store ops {StoreMeter.Current.Total - ops0}"); return 0; }
                int preqs = await PeopleRows.WriteAsync(ptable, prows, ct);
                Console.WriteLine($"{prows.Count} identity rows written to partition '{PeopleRows.Partition}' ({preqs} table requests); store ops {StoreMeter.Current.Total - ops0}"); return 0;
            }
            var rep = await PeopleIndex.BuildAsync(io, ct, async id => { aiDocs ??= await VideoJson.ReadManyAsync(store, paths, new List<string>(), ct, all: true, select: AiSelect); return ActorsStage.AiFlag((aiDocs.TryGetValue(id, out var d) ? d : MediaTables.ForRead(store) != null ? null : await VideoJson.ReadAsync(store, paths, id, ct))?.Root); }, null, pth, 2, a.Has("again"), a.Has("from-scratch"));
            Console.WriteLine(rep.Note); foreach (var l in io.Log) Console.WriteLine("  " + l);
            Console.WriteLine($"{(dry ? "dry run, nothing written; " : outLocal != null ? $"written under {outLocal}, the store was only read; " : "")}store ops {StoreMeter.Current.Total - ops0}"); return 0;
        }
        if (sub == "rows")
        {   // 0.13.38: every actor of the published index gets (or refreshes) its row; with --dry-run or no table only the counts are printed
            var (ix, _) = await ActorsIndex.LoadAsync(new ActorsIO(store, paths), ct, withVec: false);
            if (ix == null) { Console.WriteLine("no actor index yet"); return 1; }
            var stats = ActorRows.Stats(ix.Uploads); var rows = ActorRows.Rows(null, stats, ix.Version);
            Console.WriteLine($"actor index v{ix.Version}: {ix.Uploads.Count} uploads, {ix.Uploads.Sum(u => u.Units.Count)} units, {stats.Count} actors, {ActorRows.Multi(stats)} in 2+ productions (most productions for one actor: {stats.Values.Select(s => s.Prods).DefaultIfEmpty(0).Max()})");
            foreach (var g in stats.Values.GroupBy(s => Math.Min(s.Prods, 6)).OrderBy(g => g.Key)) Console.WriteLine($"  in {g.Key}{(g.Key == 6 ? "+" : "")} production(s): {g.Count()} actors");
            if (dry || MediaTables.For(store) is not { } table) { Console.WriteLine($"{(dry ? "dry run" : "no media table configured")}: {rows.Count} rows not written; store ops {StoreMeter.Current.Total - ops0}"); return 0; }
            int reqs = await ActorRows.WriteAsync(table, rows, ct);
            Console.WriteLine($"{rows.Count} actor rows written to partition '{ActorRows.Partition}' ({reqs} table requests); store ops {StoreMeter.Current.Total - ops0}"); return 0;
        }
        if (sub == "announce")
        {   // 0.13.75: announce an actor index version in the processing queue (as the actors-index stage's done line does), for a version built by hand: nodes follow the queue's announcement, and an announced version that was pruned leaves them with no index at all (2026-11-26: v217 announced, gone; every actors job read every predecessor's units file and hit its budget)
            int v = int.Parse(a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("actors announce <version>"));
            var head = await store.GetAsync(paths.Prefix + "actors/head.json", ct) ?? throw new InvalidOperationException("no actors/head.json");
            int hv = (int?)System.Text.Json.Nodes.JsonNode.Parse(head.Data)?["version"] ?? 0;
            if (hv != v) throw new ArgumentException($"head.json is at v{hv}, not v{v}: announce the head's version");
            var annQ = await JobQueue.OpenAsync(store, paths, "cli", false, ct); int was = annQ.Read(st => st.ActorsIndexVer);
            await annQ.AppendLinesAsync([new QLine { T = "done", S = "actors-index", Stage = "actors-index", Ver = v, At = Protocol.NowUtc() }], ct);
            Console.WriteLine($"actor index v{v} announced (was v{was}); store ops {StoreMeter.Current.Total - ops0}"); return 0;
        }
        if (sub == "index")
        {
            Dictionary<string, VideoJson.Doc?>? aiDocs = null;   // the whole aggregate, read once on the first check (no per-upload reads for the uploads it holds)
            var rep = await ActorsIndex.BuildAsync(io, ct, async id => { aiDocs ??= await VideoJson.ReadManyAsync(store, paths, new List<string>(), ct, all: true, select: AiSelect); return ActorsStage.AiFlag((aiDocs.TryGetValue(id, out var d) ? d : MediaTables.ForRead(store) != null ? null : await VideoJson.ReadAsync(store, paths, id, ct))?.Root); }, 2);
            Console.WriteLine(rep.Note); foreach (var l in io.Log) Console.WriteLine("  " + l);
            // 0.13.75: a build by hand announces its version in the processing queue too (the stage's done line does it for the stage): an unannounced build left v217 announced until it was pruned (2026-11-26)
            if (!a.Has("dry-run") && a.Get("out-local") == null && await store.GetAsync(paths.Prefix + "actors/head.json", ct) is { } hj && (int?)System.Text.Json.Nodes.JsonNode.Parse(hj.Data)?["version"] is int built and > 0)
            {
                var annQ2 = await JobQueue.OpenAsync(store, paths, "cli", false, ct);
                if (annQ2.Read(st => st.ActorsIndexVer) < built) { await annQ2.AppendLinesAsync([new QLine { T = "done", S = "actors-index", Stage = "actors-index", Ver = built, At = Protocol.NowUtc() }], ct); Console.WriteLine($"actor index v{built} announced in the queue"); }
            }
            Console.WriteLine($"store ops {StoreMeter.Current.Total - ops0}"); return 0;
        }
        if (ids.Count == 0) throw new ArgumentException(Use);
        var probe = await ActorsBuild.ResolveProbeAsync(store, paths, a.Get("child-probe"), ct) ?? throw new InvalidOperationException($"no child probe: give --child-probe <file> or upload it to {ActorsBuild.StoreProbe(paths)} (without it no child unit is left out)");
        var stage = NewStage(store, http, a, dry, outLocal, probe); int rc = 0; Func<string, IReadOnlyList<string>?> predsOf = _ => null;   // null: the stage reads every upload with a lower grouping.seq from the aggregate
        var predsMode = a.Get("preds"); if (predsMode is not (null or "all" or "listed")) throw new ArgumentException("--preds is all (default) or listed");
        // test option "listed": only the ids on the command line that have a lower seq, in seq order (AI predecessors are still skipped by the stage)
        // 0.13.28: the CLI runs the node's code path: the processing queue (snapshot + tail) is loaded once, read-only, and feeds predecessors, AI flags and groups; --preds listed keeps its test behaviour
        var pq = await JobQueue.OpenAsync(store, paths, "cli", false, ct);
         int threads = a.Get("threads") is { } th ? int.Parse(th) : cfg.EffectiveThreads;
        foreach (var id in ids)
        {
            try
            {
                var preds = predsMode == "listed" ? await ActorsCommandSupport.ListedAsync(store, paths, id, ids, ct) : predsOf(id);
                var r = predsMode == "listed" ? await stage.RunAsync(io, id, a.Has("manual"), threads, ct, preds, null, up => pq.Read(st => st.Entry(up, "actors")?.Hold == "ai" || st.Entry(up, "process")?.Hold == "ai"), pq.Read(ActorsStage.GroupOfQueue), pq.Read(st => st.ActorsIndexVer)) : await stage.RunWithQueueAsync(io, pq, id, a.Has("manual"), threads, ct);
                Console.WriteLine(r.Skipped != null ? $"  {id}: skipped: {r.Skipped}" : $"  {id}: {r.Kind} (production {r.Prod}); {r.FacesUsed} faces, {r.Units} units ({r.ChildUnits} child units left out); {r.Links} links ({r.BandLinked}/{r.Band} band pairs linked, {r.R50Units} r50 units computed); {r.Predecessors} predecessor upload(s) read, {r.PredecessorsAi} AI-flagged ignored; actors {string.Join(",", r.Actors)}");
            }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or System.Text.Json.JsonException) { Console.Error.WriteLine($"  {id}: {e.Message}"); rc = 1; }
        }
        foreach (var l in io.Log) Console.WriteLine("  " + l);
        Console.WriteLine($"{(dry ? "dry run, nothing written to the store; " : outLocal != null ? $"written under {outLocal}, the store was only read; " : "")}store ops {StoreMeter.Current.Total - ops0} ({StoreMeter.Current.TotalFailed} failed)");
        return rc;
    }
}
