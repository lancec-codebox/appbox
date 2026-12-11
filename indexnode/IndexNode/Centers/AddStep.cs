namespace IndexNode;

/// <summary>
/// 2026-12-11 "indexnode jobs add-step clip [--dry-run] [--limit N] [--priority P] [--ops-per-min N]": the clip backfill. A FINISHED process entry whose upload has no clip.json for the current model
/// (none at all, or one that names another model) is re-opened with only the clip step (every other step stays done), at a priority below normal new work, so the nodes run it when nothing newer waits.
/// Uploads that already have a current clip.json, ones still in progress (they run clip as part of their normal steps), claimed, held or trashed ones, and ones with no frames.zip (clip reads the stored frames) are left alone.
/// Store cost: one listing of videos/ (names only), one GET per existing clip.json (to read its model), and one append per ~500 uploads (two lines each: the re-open and its priority), all paced under the store breaker.
/// </summary>
public static class AddStep
{
    /// <summary>Below the priority of normal new work (0 and up: sources and hand-set priorities are 0..1000), so a backfill never waits ahead of a new upload.</summary>
    public const int DefaultPriority = -100;

    public sealed record Report(string Step, int Subjects, int Processed, int Selected, int Missing, int OtherModel, int AlreadyCurrent, int NoFrames, int InProgress, int Claimed, int Held, int Limited, int Appends, long StoreOps, List<string> Examples, int Priority, bool Dry)
    {
        public string Text() =>
            $"{Subjects} subject(s), {Processed} finished process entr(ies): {Selected} {(Dry ? "would be re-opened" : "re-opened")} with only the {Step} step at priority {Priority} ({Missing} with no {Step} output, {OtherModel} with another model's), " +
            $"{AlreadyCurrent} already current, {NoFrames} without frames.zip, {InProgress} still in progress (they run {Step} themselves), {Claimed} claimed, {Held} held or trashed{(Limited > 0 ? $", {Limited} more beyond --limit" : "")}; " +
            $"{(Dry ? "dry run: nothing written" : $"{Appends} batched append(s)")}; store ops {StoreOps}";
    }

    /// <summary>The ops a real run costs for these numbers: list(s) of videos/ (about one per 5000 names, taken as videos x 25 files / 5000), one GET per existing clip.json, one append per 500 uploads.</summary>
    public static long EstimateOps(int uploads, int existingMarkers, int selected) => (long)Math.Ceiling(uploads * 25.0 / 5000) + existingMarkers + (selected + 499) / 500;

    public static async Task<Report> RunAsync(JobQueue queue, IStore store, Paths paths, string step, bool dryRun, int? limit, int priority, CancellationToken ct, OpPacer? pacer = null)
    {
        if (step != "clip") throw new ArgumentException($"jobs add-step: only the clip step has a backfill rule (got '{step}')");
        Tags.CheckPriority(priority);
        long ops0 = StoreMeter.Current.Total;
        await queue.PollAsync(ct);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in await store.ListAsync(paths.Prefix + "videos/", false, false, ct))
            if (b.Name.EndsWith("/clip.json", StringComparison.Ordinal) || b.Name.EndsWith("/frames.zip", StringComparison.Ordinal)) names.Add(b.Name);
        var items = queue.Read(st => st.Subjects.Values.Where(s => s.Entries.ContainsKey("process")).Select(s => (s.Id, s.ClaimBy, E: s.Entries["process"], s.IsFull, Held: s.Entries.Values.Any(e => e.Hold != null || e.Trash != null))).OrderBy(x => x.Id, StringComparer.Ordinal).ToList());
        int subjects = items.Count, processed = 0, missing = 0, other = 0, current = 0, noFrames = 0, inProgress = 0, claimed = 0, held = 0;
        var pick = new List<(string Id, string Why, QEntry E)>();
        foreach (var (id, claimBy, e, full, hold) in items)
        {
            if (e.State != "done") { if (e.State is "pending" or "failed") inProgress++; continue; }
            processed++;
            if (!full || hold || e.Trash != null) { held++; continue; }
            if (claimBy != null) { claimed++; continue; }
            if (!names.Contains(paths.Video(id, "frames.zip"))) { noFrames++; continue; }
            if (!names.Contains(paths.Video(id, ClipOutput.DoneFile))) { missing++; pick.Add((id, "no clip output", e)); continue; }
            if (pacer != null) await pacer.WaitAsync(ct);
            if (ClipOutput.IsCurrent((await store.GetAsync(paths.Video(id, ClipOutput.DoneFile), ct))?.Data)) { current++; continue; }
            other++; pick.Add((id, "clip marker for another model", e));
        }
        int limited = limit is { } n && pick.Count > n ? pick.Count - n : 0;
        if (limit is { } lim && pick.Count > lim) pick = pick.Take(lim).ToList();
        var at = queue.NowUtc(); var lines = new List<QLine>();
        foreach (var (id, _, e) in pick)
        {
            var done = (e.StepsDone ?? NodeEngine.StandardSteps.ToList()).Where(s => s != step).ToArray();
            lines.Add(new QLine { T = "fixsteps", S = id, Stage = "process", Done = done, State = "pending", Due = at, At = at });
            lines.Add(new QLine { T = "upd", S = id, Stage = "process", Pri = priority, At = at });
        }
        int appends = 0;
        if (!dryRun)
            foreach (var chunk in JobQueue.Chunks(lines, l => l.ToJson().Length))
            {
                if (pacer != null) await pacer.WaitAsync(ct);
                var c = chunk; await queue.AppendLinesAsync(c, ct); appends++;
            }
        var examples = pick.Take(5).Select(p => p.Id + " (" + p.Why + ")").ToList();
        return new Report(step, subjects, processed, pick.Count, missing, other, current, noFrames, inProgress, claimed, held, limited, appends, StoreMeter.Current.Total - ops0, examples, priority, dryRun);
    }
}
