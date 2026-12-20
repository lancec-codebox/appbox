namespace IndexNode;

/// <summary>
/// 0.13.119 `sources halt` / `sources resume` (owner, 2026-12-01: a channel that is not what the index is for: "this causes any actions on that to be halted").
/// Halt: the source is no longer listed (its refresh entry is failed for good with the reason), and everything of its uploads that is still waiting stops: in the full download queue and in the
/// processing queue every entry that is not final (pending, unclassified, held as AI, ...) becomes failed + permanent with the error "source halted: &lt;id&gt;"; in the download work queue the same
/// uploads are dropped, so no node is handed one. A subject somebody holds a claim on is left alone and counted (run it again when the node is done).
/// What is already downloaded, processed or indexed stays as it is: nothing is deleted. Idempotent.
/// Resume: exactly the entries that carry this source's halt error go back to pending (an AI hold they had is still on them), and the source is listed again.
/// </summary>
public static class SourceHalt
{
    public sealed record Report(int Members, int Download, int Work, int Process, int Claimed, bool Source, IReadOnlyDictionary<string, int> ByEntry, List<string> Ids);
    public static string Error(string sourceId, string? reason = null) => $"source halted: {sourceId}" + (string.IsNullOrWhiteSpace(reason) ? "" : $" ({reason.Trim()})");
    public static bool IsHalted(QEntry? e) => e is { State: "failed" } && (e.LastError?.StartsWith("source halted: ", StringComparison.Ordinal) ?? false);
    static bool Ours(string? error, string sourceId) => error != null && (error == Error(sourceId) || error.StartsWith(Error(sourceId) + " (", StringComparison.Ordinal));

    public static async Task<Report> HaltAsync(JobQueue full, JobQueue? work, JobQueue? processing, string sourceId, IReadOnlyCollection<string> members, string? reason, bool dry, CancellationToken ct, bool claimedToo = false)
    {
        // claimedToo (0.13.121, `--claimed`): a claim left behind by a node that is gone (2026-12-01: one from 2026-11-22 whose lease blob no longer existed) is ended by the same line; only for when no node is working on the source
        var set = members.ToHashSet(StringComparer.Ordinal); var by = new SortedDictionary<string, int>(StringComparer.Ordinal); var ids = new SortedSet<string>(StringComparer.Ordinal); int claimed = 0; var err = Error(sourceId, reason);
        async Task<int> StopAsync(JobQueue q, string name)
        {
            await q.PollAsync(ct); var at = q.NowUtc();
            var found = q.Read(st => st.Subjects.Values.Where(s => set.Contains(s.Id)).Select(s => (s.Id, Claimed: s.ClaimBy != null, Open: s.Entries.Values.Where(e => !e.Final).Select(e => (e.Stage, e.State, e.Hold)).ToList())).ToList());
            var lines = new List<QLine>();
            foreach (var (id, isClaimed, open) in found)
            {
                if (open.Count == 0) continue;
                if (isClaimed && !claimedToo) { claimed++; continue; }
                foreach (var (stage, state, hold) in open)
                {
                    lines.Add(new QLine { T = "failed", S = id, Stage = stage, State = "failed", Error = err, Permanent = true, At = at, Fin = isClaimed ? true : null });
                    var k = $"{name}: {stage} {state}{(hold != null ? " held:" + hold : "")}"; by[k] = by.GetValueOrDefault(k) + 1;
                }
                ids.Add(id);
            }
            if (!dry) foreach (var chunk in JobQueue.Chunks(lines, _ => 300)) await q.AppendLinesAsync(chunk, ct);
            return lines.Count;
        }
        // the source itself first: once it is failed for good nothing lists it again while its uploads are being stopped
        await full.PollAsync(ct); bool src = false;
        var se = full.Read(st => st.Get(sourceId) is { } s && s.Entries.TryGetValue("refresh", out var e) ? (Claimed: s.ClaimBy != null, e.Final, e.LastError) : ((bool Claimed, bool Final, string? LastError)?)null);
        if (se is { } x && !(x.Final && Ours(x.LastError, sourceId)))
        {
            if (x.Claimed) claimed++;
            else { src = true; if (!dry) await full.AppendLinesAsync([new QLine { T = "failed", S = sourceId, Stage = "refresh", State = "failed", Error = err, Permanent = true, At = full.NowUtc() }], ct); }
        }
        int dl = await StopAsync(full, "download queue"), w = 0;
        if (work != null)
        {
            await work.PollAsync(ct);
            var live = work.Read(st => st.Subjects.Values.Where(s => set.Contains(s.Id) || s.Id == sourceId).Select(s => (s.Id, Claimed: s.ClaimBy != null)).ToList());
            if (!claimedToo) claimed += live.Count(l => l.Claimed);
            var drop = live.Where(l => claimedToo || !l.Claimed).Select(l => new QLine { T = "drop", S = l.Id }).ToList(); w = drop.Count;   // 0.13.122: --claimed drops a claimed work item too (the claim left behind on 2026-12-01 was one)
            if (w > 0) by["work queue: dropped"] = w;
            if (!dry) foreach (var chunk in JobQueue.Chunks(drop, _ => 120)) await work.AppendLinesAsync(chunk, ct);
        }
        int pr = processing == null ? 0 : await StopAsync(processing, "processing queue");
        return new Report(set.Count, dl, w, pr, claimed, src, by, ids.ToList());
    }

    public static async Task<Report> ResumeAsync(JobQueue full, JobQueue? processing, string sourceId, IReadOnlyCollection<string> members, bool dry, CancellationToken ct)
    {
        var set = members.ToHashSet(StringComparer.Ordinal); set.Add(sourceId); var by = new SortedDictionary<string, int>(StringComparer.Ordinal); var ids = new SortedSet<string>(StringComparer.Ordinal); bool src = false;
        async Task<int> OpenAsync(JobQueue q, string name)
        {
            await q.PollAsync(ct); var at = q.NowUtc();
            var found = q.Read(st => st.Subjects.Values.Where(s => set.Contains(s.Id)).SelectMany(s => s.Entries.Values.Where(e => e.State == "failed" && Ours(e.LastError, sourceId)).Select(e => (s.Id, e.Stage))).ToList());
            var lines = found.Select(f => new QLine { T = "retry", S = f.Id, Stage = f.Stage, Due = at, At = at }).ToList();
            foreach (var f in found) { if (f.Id == sourceId) src = true; else ids.Add(f.Id); var k = $"{name}: {f.Stage}"; by[k] = by.GetValueOrDefault(k) + 1; }
            if (!dry) foreach (var chunk in JobQueue.Chunks(lines, _ => 200)) await q.AppendLinesAsync(chunk, ct);
            return lines.Count;
        }
        int dl = await OpenAsync(full, "download queue"); int pr = processing == null ? 0 : await OpenAsync(processing, "processing queue");
        return new Report(members.Count, dl, 0, pr, 0, src, by, ids.ToList());
    }
}
