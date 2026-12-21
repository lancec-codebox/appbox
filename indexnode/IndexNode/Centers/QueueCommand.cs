using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.24 `indexnode queue import-done group [--dry-run]`: the one-time import that makes the queue the only source of completion. Every upload with a grouping record in the aggregate whose queue subject has no done group entry gets
/// "add group (state done)", its seq (when the queue has none) and its join record; an AI-flagged one that has no actors entry also gets the actors hold. Batched appends, paced under the breaker. Idempotent: what the queue already has is skipped.
/// </summary>
public static class QueueCommand
{
    public sealed record ImportReport(int Grouped, int GroupDone, int Seqs, int Joins, int Holds, int Appends);

    public static async Task<ImportReport> ImportDoneGroupAsync(JobQueue q, IStore store, Paths paths, bool dry, CancellationToken ct, OpPacer? pacer = null)
    {
        await q.PollAsync(ct);
        var docs = await VideoJson.ReadManyAsync(store, paths, new List<string>(), ct, all: true);   // the aggregate: one list + one GET
        var have = q.Read(st => st.Subjects.Values.ToDictionary(s => s.Id, s => (Done: s.Entries.TryGetValue("group", out var g) && g.State is "done" or "duplicate", s.Seq, s.JoinKind, Actors: s.Entries.ContainsKey("actors")), StringComparer.Ordinal));
        var lines = new List<QLine>(); int grouped = 0, done = 0, seqs = 0, joins = 0, holds = 0; var at = q.NowUtc();
        foreach (var (id, d) in docs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (d?.Root["grouping"] is not JsonObject g) continue; grouped++;
            have.TryGetValue(id, out var h); var hasQ = have.ContainsKey(id);
            if (!hasQ || !h.Done) { lines.Add(QLine.Add(id, "group", new JobDescriptor { Stage = "group", JobId = id, AddedAt = at }, at, null, null, "done", force: hasQ && !h.Done && false)); done++; }
            if ((!hasQ || h.Seq == null) && ActorsStage.SeqOf(g) is { } sq) { lines.Add(new QLine { T = "seq", S = id, Seq = sq, At = at }); seqs++; }
            if ((!hasQ || h.JoinKind == null) && GroupProposal.FromJson(g["proposal"] as JsonObject) is { } pr) { lines.Add(new QLine { T = "join", S = id, Join = pr.Kind == GroupProposal.JoinKind ? pr.JoinUpload : null, JoinKind = pr.Kind, At = at }); joins++; }
            if ((!hasQ || !h.Actors) && ActorsStage.AiFlag(d.Root)) { lines.Add(new QLine { T = "add", S = id, Stage = "actors", Job = new JobDescriptor { Stage = "actors", JobId = id, AddedAt = at }, At = at, Hold = "ai", Pri = 0 }); holds++; }
        }
        int appends = 0;
        if (!dry)
            foreach (var chunk in JobQueue.Chunks(lines, l => 200))
            {
                if (pacer != null) await pacer.WaitAsync(ct);
                // the append re-checks the state: a line whose subject already has what it carries is dropped (a racing import or node adds nothing twice)
                await q.AppendLinesAsync(st => chunk.Where(l => l.T switch { "add" when l.Stage == "group" => !(st.Entry(l.S, "group")?.State is "done" or "duplicate"), "add" => st.Entry(l.S, "actors") == null, "seq" => st.Get(l.S)?.Seq == null, "join" => st.Get(l.S) is not { JoinKind: not null }, _ => true }).ToList(), ct); appends++;
            }
        return new ImportReport(grouped, done, seqs, joins, holds, appends);
    }

    public sealed record ProcessImportReport(int Subjects, int NoProcess, int Imported, int Partial, int NotFull, int Claimed, int Appends);
    public static readonly string[] ProcessEvidence = ["cast", "centers", "frames", "sscd"];

    /// <summary>0.13.32 queue import-done process [--dry-run|--out-local FILE]: a processing subject whose download is done but that has NO process entry (processed before the queue tracked process) and whose stored outputs show it was processed (cast.zip, centers.zip, frames.zip, sscd.zip, from ONE listing of videos/, names only) gets
    /// "enter data=full" (when it has no data fact), "add process (state done)" and a "fixsteps" line with the steps whose output is present (cast stays v1: a done line without a version). Batched, paced; idempotent (the append drops what the queue has meanwhile).</summary>
    public static async Task<ProcessImportReport> ImportDoneProcessAsync(JobQueue q, IStore store, Paths paths, bool dry, CancellationToken ct, OpPacer? pacer = null, string? outLocal = null)
    {
        await q.PollAsync(ct);
        var zips = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in await store.ListAsync(paths.Prefix + "videos/", false, false, ct)) if (b.Name.EndsWith(".zip", StringComparison.Ordinal)) zips.Add(b.Name);
        var at = q.NowUtc(); var lines = new List<QLine>(); int subjects = 0, noProc = 0, imported = 0, partial = 0, notFull = 0, claimed = 0;
        var items = q.Read(st => st.Subjects.Values.Where(s => s.Id != ActorsIndexJobs.Subject && !s.Id.StartsWith("ch-") && !s.Id.StartsWith("pl-")).OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => (s.Id, s.IsFull, s.Data, Has: s.Entries.ContainsKey("process"), s.ClaimBy, Pri: s.Entries.GetValueOrDefault("download")?.Priority ?? 0)).ToList());
        foreach (var (id, full, data, has, claimBy, pri) in items)
        {
            subjects++; if (has) continue; noProc++;
            if (!full) { notFull++; continue; }
            if (claimBy != null) { claimed++; continue; }
            var present = NodeEngine.StandardSteps.Where(s => s != "sync" && zips.Contains(paths.Video(id, s + ".zip"))).ToList();
            if (!ProcessEvidence.All(e => present.Contains(e))) { partial++; continue; }
            var done = NodeEngine.StandardSteps.Where(s => s == "sync" || present.Contains(s)).ToArray();
            if (data == null) lines.Add(new QLine { T = "enter", S = id, Data = "full", At = at });
            lines.Add(QLine.Add(id, "process", new JobDescriptor { Stage = "process", JobId = id, Priority = pri, AddedAt = at }, at, pri, null, "done"));
            lines.Add(new QLine { T = "fixsteps", S = id, Stage = "process", Done = done, At = at });
            imported++;
        }
        int appends = 0;
        if (outLocal != null) File.WriteAllLines(outLocal, lines.Select(l => l.ToJson()));
        else if (!dry)
            foreach (var chunk in JobQueue.Chunks(lines, l => l.ToJson().Length))
            {
                if (pacer != null) await pacer.WaitAsync(ct);
                await q.AppendLinesAsync(st => chunk.Where(l => l.T switch { "add" => st.Entry(l.S, "process") == null, "fixsteps" => st.Entry(l.S, "process") is { State: "done" } pe && pe.StepsDone == null, "enter" => st.Get(l.S)?.Data == null, _ => true }).ToList(), ct); appends++;
            }
        return new ProcessImportReport(subjects, noProc, imported, partial, notFull, claimed, appends);
    }

    /// <summary>queue split [--dry-run] [--out-local DIR | --from-local DIR] [--work-max N]: --out-local writes the plan (three snapshots) to DIR for inspection and changes nothing in the store; --from-local applies that folder to the store. Without either, plans in memory (--dry-run) or plans and applies in one go.</summary>
    static async Task<int> SplitAsync(Args a, IStore store, Paths paths, bool dry, CancellationToken ct)
    {
        int workMax = a.Get("work-max") is { } wm ? int.Parse(wm) : QueueSplit.DefaultWorkMax; long ops0 = StoreMeter.Current.Total;
        string? outDir = a.Get("out-local"), fromDir = a.Get("from-local");
        if (fromDir != null)
        {
            var r = await QueueSplit.ApplyAsync(store, paths, fromDir, () => DateTimeOffset.UtcNow, ct);
            Console.WriteLine(r.Message + $"; store ops {StoreMeter.Current.Total - ops0}"); return r.Written > 0 || r.AlreadySplit ? 0 : 1;
        }
        if (await store.HeadAsync(paths.Moved, ct) != null) { Console.WriteLine("already split: index/jobs/moved.json exists, nothing to do"); return 0; }
        await JobQueue.RequireSnapshotAsync(store, paths, ct); var q = new JobQueue(store, paths, "cli"); await q.LoadAsync(ct);
        string dir = outDir ?? Path.Combine(Path.GetTempPath(), "indexnode-split-" + Guid.NewGuid().ToString("N")[..8]);
        var rep = await QueueSplit.WriteLocalAsync(q, paths, dir, dry, workMax, ct);
        Console.WriteLine(rep.Text(dry) + (dry ? "" : $"\nplan written to {dir}"));
        if (dry || outDir != null) return 0;
        var ap = await QueueSplit.ApplyAsync(store, paths, dir, () => DateTimeOffset.UtcNow, ct);
        Console.WriteLine(ap.Message + $"; store ops {StoreMeter.Current.Total - ops0}"); return ap.Written > 0 ? 0 : 1;
    }

    /// <summary>0.13.32 queue whatif --stage S [--set k=v]... [--top N] [--ids]: read-only readiness check with in-memory control overrides (see <see cref="WhatIf"/>).</summary>
    static async Task<int> WhatIfAsync(Args a, IStore store, Paths paths, CancellationToken ct)
    {
        var stage = a.Get("stage") ?? throw new ArgumentException("queue whatif --stage <stage or step> [--set versions.cast=2] [--set stage.actors=run] [--top N] [--ids]");
        int top = a.Get("top") is { } t ? int.Parse(t) : 20; long ops0 = StoreMeter.Current.Total;
        var q = await JobQueue.OpenAsync(store, paths, "whatif", a.Has("download"), ct);
        var ctl = WhatIf.Apply(ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data), a.Multi.GetValueOrDefault("set") ?? []);
        var liveLeases = new HashSet<string>(StringComparer.Ordinal);   // a claim counts only while its active file holds a live lease (or is brand new): a node that stopped leaves the file behind and the lease lapses
        foreach (var b in await store.ListAsync(paths.ActiveDir, false, false, ct)) if (b.LeaseState == "leased" || b.Created is { } cr && DateTimeOffset.UtcNow - cr < JobQueue.NewActiveGrace) liveLeases.Add(Path.GetFileNameWithoutExtension(b.Name));
        var rep = q.Read(st => WhatIf.Run(st, stage, ctl, Protocol.Utc(DateTimeOffset.UtcNow), new ReadyOptions { RepairOnly = a.Has("repair-only") }, top, liveLeases.Contains));
        Console.WriteLine($"whatif {rep.Stage} (read-only; overrides: {(a.Multi.GetValueOrDefault("set") is { Count: > 0 } sets ? string.Join(", ", sets) : "none")}): {rep.Ready} of {rep.Total} subject(s) would be READY now");
        foreach (var n in rep.Notes) Console.WriteLine("  " + n);
        if (rep.Ready > 0) Console.WriteLine($"  first {rep.First.Count}: " + (a.Has("ids") ? string.Join(", ", rep.First) : $"{rep.First.Count} shown (add --ids to list them)"));
        Console.WriteLine($"  not ready: {rep.Total - rep.Ready}");
        foreach (var (why, n) in rep.Blockers) Console.WriteLine($"    {n,7}  {why}");
        Console.WriteLine($"store ops {StoreMeter.Current.Total - ops0}");
        if (a.Get("hold-seconds") is { } hs)
        {   // 2026-12-16 (measurement): load the three queues the download service holds (read-only: Open/Load only write nothing), report what each holds and keep them alive for a heap dump (dotnet-gcdump collect -p <pid>)
            static long Heap() { GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Forced, true, true); return GC.GetTotalMemory(true); }
            var qs = new List<(string Name, JobQueue Q)>(); long h0 = Heap();
            foreach (var (n, open) in new (string, Func<Task<JobQueue>>)[] { ("full", () => JobQueue.OpenAsync(store, paths, "whatif", true, ct, true)), ("work", () => OpenWorkAsync(store, paths, ct)), ("processing", () => JobQueue.OpenAsync(store, paths, "whatif", false, ct, true)) })
            {
                var q2 = await open(); var h1 = Heap(); var (subj, ent) = q2.Read(st => (st.Subjects.Count, st.Subjects.Values.Sum(x => (long)x.Entries.Count)));
                var jobs = q2.Read(st => st.Subjects.Values.Sum(x => (long)x.Entries.Values.Count(e => e.Job != null)));
                Console.WriteLine($"MEASURED queue {n}: subjects {subj}, entries {ent}, with job descriptor {jobs}, live heap +{(h1 - h0) / 1048576.0:0.0} MiB = {(subj + ent > 0 ? (h1 - h0) / (double)(subj + ent) : 0):0} B per (subject+entry), {(subj > 0 ? (h1 - h0) / (double)subj : 0):0} B per subject; estimate {q2.MemoryHolder("x").Bytes / 1048576.0:0.0} MiB");
                qs.Add((n, q2)); h0 = h1;
            }
            Console.WriteLine($"HOLD pid={Environment.ProcessId} for {hs} s");
            await Task.Delay(TimeSpan.FromSeconds(int.Parse(hs)), ct); GC.KeepAlive(qs);
        }
        return 0;
    }
    /// <summary>
    /// 2026-12-16 `queue compact --dry-run | --yes [--out-local DIR]` on the FULL download queue: the waiting-only subjects (a lone pending sample: the member table says the same) leave the snapshot (see <see cref="QueueCompact"/>).
    /// --dry-run reads the queue (read-only: it writes nothing to the store) and reports; --out-local DIR keeps a local copy of the new snapshot (queue.snapshot.json.gz) and the report. --yes does the rollover.
    /// It refuses when a node holds a claim on a subject that would leave, or when the check server's fleet lists a downloader that is not stopped.
    /// </summary>
    static async Task<int> CompactAsync(Args a, IStore store, Paths paths, CancellationToken ct)
    {
        bool yes = a.Has("yes"), dry = a.Has("dry-run"); long ops0 = StoreMeter.Current.Total;
        if (yes == dry) throw new ArgumentException("queue compact --dry-run | --yes [--out-local <dir>] [--no-fleet-check: only with --dry-run]");
        var root = await JobQueue.ResolveAsync(store, paths, ct); if (root.IsLegacyLayout) throw new InvalidOperationException("the queue is not split: there is no full download queue to compact");
        var q = await JobQueue.OpenAsync(store, paths, "compact", true, ct, readOnly: dry);
        var leaving = q.Read(QueueCompact.Leaving);
        var rep = q.Read(st => QueueCompact.Plan(st, leaving));
        byte[] snap = q.Read(st => QueueCompact.SnapshotWithout(st, leaving, q.Segment, q.Offset, q.Blocks, q.NowUtc(), q.Now, 2));
        rep = rep with { SnapshotBytesAfter = snap.Length };
        var lines = rep.Lines().Where(l => l.Length > 0).ToList();
        foreach (var l in lines) Console.WriteLine(l);
        if (a.Get("out-local") is { } dir)
        {
            Directory.CreateDirectory(dir); File.WriteAllBytes(Path.Combine(dir, "queue.snapshot.json.gz"), snap); File.WriteAllLines(Path.Combine(dir, "compact-report.txt"), lines);
            Console.WriteLine("local copy of the new snapshot: " + Path.Combine(Path.GetFullPath(dir), "queue.snapshot.json.gz") + " (nothing written to the store)");
        }
        async Task<string?> Refuse(HashSet<string> going) => await RefusalAsync(going, await OpenWorkAsync(store, paths, ct), () => FleetCommand.RunningDownloadersAsync(a));
        if (dry)
        {
            string? why = a.Has("no-fleet-check") ? null : await Refuse(leaving);
            Console.WriteLine(why == null ? "--yes would go ahead" : "--yes would be " + why);
            Console.WriteLine($"dry run: nothing written to the store; store ops {StoreMeter.Current.Total - ops0}");
            return 0;
        }
        int n = await q.CompactAsync(QueueCompact.Leaving, Refuse, ct);
        Console.WriteLine($"compacted: {n} subject(s) left the snapshot of segment {q.Segment}; the sealed segments are kept; a running server follows at its next poll, a restart loads the small snapshot; store ops {StoreMeter.Current.Total - ops0}");
        return 0;
    }
    /// <summary>Why --yes must not go ahead (null: it may): a downloader holds a claim on a subject that would leave, or the fleet list shows a downloader that is not stopped.</summary>
    public static async Task<string?> RefusalAsync(HashSet<string> going, JobQueue workQueue, Func<Task<List<string>>> runningDownloaders)
    {
        var held = workQueue.Read(w => going.Where(id => w.Get(id) is { ClaimBy: not null }).Take(5).ToList());
        if (held.Count > 0) return $"refused: a downloader holds a claim on {held.Count}+ subject(s) that would leave ({string.Join(", ", held)}); wait until no downloader runs";
        var run = await runningDownloaders();
        return run.Count > 0 ? $"refused: fleet list shows {run.Count} downloader(s) not stopped ({string.Join(", ", run.Take(5))}); drain or stop them first" : null;
    }
    static async Task<JobQueue> OpenWorkAsync(IStore store, Paths paths, CancellationToken ct)
    {
        var root = await JobQueue.ResolveAsync(store, paths, ct); var q = new JobQueue(store, root.DownloadWork, "whatif") { ReadOnly = true }; await q.LoadAsync(ct); return q;
    }

    /// <summary>`queue claim --n 25 --out list.json [--node id] [--timeout-minutes 350]`: the work list of a two-step node. The next runnable download entries of the queue (in claim order) are RESERVED on their member rows in the media table
    /// (resNode / resRound / resAt / resUntil, the D1 spec's names; resUntil = now + the job's timeout, no heartbeat) with a compare-and-swap on the row's ETag: a 412 means another claimer took it, so it is skipped and the next candidate is tried. Only the reserved ones are listed.</summary>
    static async Task<int> ClaimListAsync(Args a, IStore? store, Paths paths, CancellationToken ct)
    {
        int n = int.Parse(a.Get("n") ?? "25"); var outFile = a.Get("out") ?? throw new ArgumentException("queue claim --n 25 --out list.json [--node id] [--timeout-minutes 350]");
        var cfg = NodeConfig.Load(); if (!cfg.HasTable) throw new InvalidOperationException("queue claim needs the media table SAS (INDEXNODE_MEDIA_TABLE_SAS_URL) or the dh-table Worker (INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY)");
        using var http = Commands.NewHttp();
        var node = ReservingNode(a, cfg);
        var ttl = a.Get("ttl-seconds") is { } ts ? TimeSpan.FromSeconds(int.Parse(ts)) : TimeSpan.FromMinutes(int.Parse(a.Get("timeout-minutes") ?? "350"));
        if (cfg.OpenQueue(http) is { } wq) return await ClaimViaWorkerAsync(a, wq, store, paths, n, outFile, node, ttl, ct);
          if (store == null) throw new InvalidOperationException("queue claim without a SAS needs the dh-table Worker (INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY)");
          var table = cfg.OpenTable(http);
        var q = await JobQueue.OpenAsync(store, paths, "claim-list", true, ct, true);
        var look = await q.LookAsync(s => s == "download", null, ct);
        var cands = look.Candidates.SelectMany(c => c.Runnable.Where(e => e.Stage == "download").Select(e => (c.Subject, e))).Take(Math.Max(n * 4, n + 20)).ToList();
        var got = await Reservations.ClaimAsync(table, cands.Select(x => x.Subject.Id).ToList(), n, node, ttl, () => DateTimeOffset.UtcNow, a.Get("round"), ct);
        var byId = cands.ToDictionary(x => x.Subject.Id, x => x.e);
        var items = got.Select(g => new System.Text.Json.Nodes.JsonObject { ["id"] = g.Id, ["source"] = g.Source, ["url"] = byId[g.Id].Job?.Url ?? "https://www.youtube.com/watch?v=" + g.Id, ["maxHeight"] = byId[g.Id].Job?.MaxHeight, ["format"] = byId[g.Id].Job?.Format }).ToArray();
        File.WriteAllText(outFile, new System.Text.Json.Nodes.JsonArray(items).ToJsonString());
        Console.WriteLine($"queue claim: {items.Length} item(s) reserved for {node} until {Reservations.Iso(DateTimeOffset.UtcNow + ttl)} ({cands.Count} candidates), list in {outFile}");
        return 0;
    }

    /// <summary>The Worker backend: POST /claim (one atomic statement per call, at most 100 rows) in place of the per-row compare-and-swap. The candidates are the queue's runnable download entries, as on the Azure path (sent as the claim's ids, kept in order);
    /// with --no-queue the Worker's own queue order is used and --source is required (a claim over every source is never made by accident).</summary>
    static async Task<int> ClaimViaWorkerAsync(Args a, TableQueue wq, IStore? store, Paths paths, int n, string outFile, string node, TimeSpan ttl, CancellationToken ct)
    {
        var source = a.Get("source"); List<string>? cands = null; Func<string, (string? Url, int? MaxHeight, string? Format)> job = _ => default;
        if (store == null) { }   // no SAS: no blob queue to take candidates from; the Worker's own queue order (D1 is the queue)
          else if (a.Has("no-queue")) { if (source == null) throw new ArgumentException("queue claim --no-queue needs --source <sourceId> (the Worker would otherwise claim over every source)"); }
        else
        {
            var q = await JobQueue.OpenAsync(store, paths, "claim-list", true, ct, true);
            var look = await q.LookAsync(s => s == "download", null, ct);
            var list = look.Candidates.SelectMany(c => c.Runnable.Where(e => e.Stage == "download").Select(e => (c.Subject, e))).Take(Math.Min(400, Math.Max(n * 4, n + 20))).ToList();
            cands = list.Select(x => x.Subject.Id).ToList(); var byId = list.ToDictionary(x => x.Subject.Id, x => x.e); job = id => (byId[id].Job?.Url, byId[id].Job?.MaxHeight, byId[id].Job?.Format);
        }
        var got = new List<QueueItem>();
        for (int call = 0; call < 8 && got.Count < n; call++)
        {
            var left = cands?.Where(c => got.All(g => g.Id != c)).ToList();
            if (left is { Count: 0 }) break;
            var part = await wq.ClaimAsync(node, n - got.Count, ttl, source, left, a.Get("round"), ct);
            if (part.Count == 0) break; got.AddRange(part);
        }
        var items = got.Select(g => { var e = cands != null ? job(g.Id) : default; return new System.Text.Json.Nodes.JsonObject { ["id"] = g.Id, ["source"] = g.Source, ["url"] = e.Url ?? g.Props["url"]?.GetValue<string>() ?? "https://www.youtube.com/watch?v=" + g.Id, ["maxHeight"] = e.MaxHeight ?? g.MaxHeight, ["format"] = e.Format }; }).ToArray();
        File.WriteAllText(outFile, new System.Text.Json.Nodes.JsonArray(items).ToJsonString());
        Console.WriteLine($"queue claim: {items.Length} item(s) reserved for {node} until {Reservations.Iso(DateTimeOffset.UtcNow + ttl)} (dh-table Worker{(cands != null ? $", {cands.Count} candidates" : ", Worker queue order")}), list in {outFile}");
        return 0;
    }

    /// <summary>`queue release --ids file.json [--node id]`: clears resNode/resRound/resAt/resUntil on the ids (a JSON list of ids or of {id} objects) this node holds; without --ids, all of this node's reservations (the drain path, a failed upload).</summary>
    static async Task<int> ReleaseListAsync(Args a, CancellationToken ct)
    {
        var cfg = NodeConfig.Load(); if (!cfg.HasTable) throw new InvalidOperationException("queue release needs the media table SAS (INDEXNODE_MEDIA_TABLE_SAS_URL) or the dh-table Worker (INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY)");
        using var http = Commands.NewHttp();
        var node = ReservingNode(a, cfg);
        if (cfg.OpenQueue(http) is { } wq)
        {
            var items = IdsFile(a) is { } wf ? ReleaseItems(File.ReadAllText(wf)) : null;
            int c = await wq.ReleaseAsync(node, items, ct);
            Console.WriteLine($"queue release: {c} reservation(s) of {node} cleared{(items != null ? $" (of {items.Count} id(s) named)" : "")} (dh-table Worker)");
            return 0;
        }
        var table = cfg.OpenTable(http);
        List<string>? ids = IdsFile(a) is { } f ? ReleaseIds(File.ReadAllText(f)) : null;
        int n = await Reservations.ReleaseAsync(table, node, ids, ct);
        Console.WriteLine($"queue release: {n} reservation(s) of {node} cleared{(ids != null ? $" (of {ids.Count} id(s) named)" : "")}");
        return 0;
    }
    /// <summary>The --ids file: "ids" is one of the parser's value-less flags, so `--ids file.json` leaves the file as the next positional (and `--ids=file.json` gives it as the value).</summary>
    static string? IdsFile(Args a) => !a.Has("ids") ? null : a.Get("ids") is { } v && v != "true" ? v : a.Positional.Skip(1).FirstOrDefault() ?? throw new ArgumentException("queue release --ids <file.json>");
    static string ReservingNode(Args a, NodeConfig cfg) => a.Get("node") ?? (Environment.GetEnvironmentVariable("GITHUB_RUN_ID") is { Length: > 0 } rid ? "gh-" + rid + "-" + (Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") ?? "1") : cfg.NodeId ?? Environment.MachineName);
    /// <summary>The release list for the Worker: ids, or {id, source} objects (a claim's output list); a missing source = the id in whichever source the node holds it.</summary>
    public static List<(string? Source, string Id)> ReleaseItems(string json) => (System.Text.Json.Nodes.JsonNode.Parse(json)?.AsArray() ?? []).Select(x => x is System.Text.Json.Nodes.JsonValue ? ((string?)null, (string)x!) : ((string?)x!["source"], (string)x!["id"]!)).ToList();
    public static List<string> ReleaseIds(string json) => (System.Text.Json.Nodes.JsonNode.Parse(json)?.AsArray() ?? []).Select(x => x is System.Text.Json.Nodes.JsonValue ? (string)x! : (string)x!["id"]!).ToList();


    public static async Task<int> RunAsync(Args a, IStore? remote = null)
    {
        // claim / release work from the dh-table Worker alone: no SAS, no store (the fleet's two-step runners hold only the table key)
        if (remote == null && a.Positional.FirstOrDefault() is "claim" or "release" && NodeConfig.Load() is { } c0 && string.IsNullOrWhiteSpace(c0.Sas) && !string.IsNullOrWhiteSpace(c0.TableUrl))
        {
            using var cts0 = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts0.Cancel(); };
            return a.Positional[0] == "claim" ? await ClaimListAsync(a, null, new Paths(a.Get("prefix") ?? "index/"), cts0.Token) : await ReleaseListAsync(a, cts0.Token);
        }
        var (_, store, paths, _) = CentersCommands.OpenStore(a, remote);
        bool dry = a.Has("dry-run"); using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        if (a.Positional.FirstOrDefault() == "split") return await SplitAsync(a, store, paths, dry, cts.Token);
        if (a.Positional.FirstOrDefault() == "whatif") return await WhatIfAsync(a, store, paths, cts.Token);
        if (a.Positional.FirstOrDefault() == "claim") return await ClaimListAsync(a, store, paths, cts.Token);
        if (a.Positional.FirstOrDefault() == "release") return await ReleaseListAsync(a, cts.Token);
          if (a.Positional.FirstOrDefault() == "compact") return await CompactAsync(a, store, paths, cts.Token);
        if (a.Positional.FirstOrDefault() == "rebuild-snapshot")
        {   // 0.13.35: replay the sealed segments and put back the done entries the old compaction dropped (conditional on the snapshot's ETag)
            long rbOps = StoreMeter.Current.Total; var rb = await QueueRebuild.RunAsync(store, paths, !dry, cts.Token);
            Console.Write(rb.Text(dry)); Console.WriteLine($"store ops {StoreMeter.Current.Total - rbOps}"); return rb.SegmentsOk && (dry || rb.Written || rb.EntriesRestored == 0) ? 0 : 1;
        }
        if (a.Positional.FirstOrDefault() == "import-done" && a.Positional.Skip(1).FirstOrDefault() == "process")
        {
            await JobQueue.RequireSnapshotAsync(store, paths, cts.Token); var pq = new JobQueue(store, paths, "cli"); await pq.LoadAsync(cts.Token); long pops = StoreMeter.Current.Total;
            var pr = await ImportDoneProcessAsync(pq, store, paths, dry, cts.Token, new OpPacer(() => StoreMeter.Current.Total, () => StoreMeter.Current.Limits.MaxPerMin), a.Get("out-local"));
            Console.WriteLine($"{(dry || a.Get("out-local") != null ? "dry run, nothing written: " : "")}{pr.Subjects} subjects, {pr.NoProcess} without a process entry: {pr.Imported} {(dry ? "would be " : "")}imported as processed (done process, data full), {pr.Partial} lack one of cast/centers/frames/sscd.zip, {pr.NotFull} not a fully downloaded upload, {pr.Claimed} claimed; {pr.Appends} append(s); store ops {StoreMeter.Current.Total - pops}");
            return 0;
        }
        if (a.Positional.FirstOrDefault() != "import-done" || a.Positional.Skip(1).FirstOrDefault() != "group") throw new ArgumentException("queue import-done group [--dry-run]");
        await JobQueue.RequireSnapshotAsync(store, paths, cts.Token); var q = new JobQueue(store, paths, "cli"); await q.LoadAsync(cts.Token); long ops0 = StoreMeter.Current.Total;
        var r = await ImportDoneGroupAsync(q, store, paths, dry, cts.Token, new OpPacer(() => StoreMeter.Current.Total, () => StoreMeter.Current.Limits.MaxPerMin));
        Console.WriteLine($"{(dry ? "dry run, nothing written: " : "")}{r.Grouped} uploads with a grouping record; {r.GroupDone} group done {(dry ? "would be " : "")}added, {r.Seqs} seq, {r.Joins} join, {r.Holds} AI holds on actors; {r.Appends} append(s); store ops {StoreMeter.Current.Total - ops0}");
        return 0;
    }
}
