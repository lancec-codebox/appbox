namespace IndexNode;

/// <summary>`jobs retry` for a chosen set of subjects (0.13.208): --ids &lt;file&gt; and/or --job &lt;id&gt;..., always with --stage. It selects STRICTLY the named subjects: an id whose entry in the stage is not failed (or is unknown, or failed with a classify: reason, which the classifier owns) is refused and reported; nothing else is touched.
/// Plan only reads; the lines come back for the caller to append (or, with --dry-run, to print). Like <see cref="Redo"/>, one `retry` line per id.</summary>
public static class Retry
{
    public sealed record Planned(string Id, string Queue, QLine Line);
    public sealed record Result(List<Planned> Retried, List<string> Refused, List<string> Info);

    /// <summary>One id per line; blank lines and lines starting with # ignored; surrounding blanks trimmed; duplicates dropped (first kept).</summary>
    public static List<string> ParseIds(IEnumerable<string> lines) =>
        lines.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The queues are tried in order (processing, then the full download queue): an id belongs to the first that knows it.</summary>
    public static Result Plan(IReadOnlyList<(string Name, JobQueue Q)> queues, string stage, IReadOnlyList<string> ids, string? why, string at)
    {
        var retried = new List<Planned>(); var refused = new List<string>(); var info = new List<string>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var home = queues.FirstOrDefault(x => x.Q.Read(st => st.Get(id)) != null);
            var e = home.Q?.Read(st => st.Entry(id, stage));
            if (home.Q == null || e == null) { refused.Add(id); info.Add($"refused {stage}/{id}: no {stage} entry on the queue"); continue; }
            if (e.State != "failed") { refused.Add(id); info.Add($"refused {stage}/{id}: its {stage} entry is {e.State}, not failed{(e.State == "done" ? " (use jobs redo)" : e.State is "pending" or "claimed" ? " (it will run on its own)" : "")}"); continue; }
            if (e.Job?.Reason?.StartsWith("classify:", StringComparison.Ordinal) == true) { refused.Add(id); info.Add($"refused {stage}/{id}: failed with a classify: reason (the classifier's decision; jobs retry never reopens those)"); continue; }
            var line = new QLine { T = "retry", S = id, Stage = stage, Due = at, At = at, Why = why == null ? null : "jobs retry: " + why };
            retried.Add(new Planned(id, home.Name, line));
        }
        return new Result(retried, refused, info);
    }

    /// <summary>The command: returns the exit code. Refuses (2) ids without --stage; reads only with dry; appends the planned lines, one batch per queue, otherwise.</summary>
    public static async Task<int> RunAsync(Args a, IStore store, Paths paths, Action<string> say, Action<string> err)
    {
        var stage = a.Get("stage"); var idsOpt = a.Get("ids");
        var jobs = a.Multi.TryGetValue("job", out var jl) ? jl : [];
        bool dry = a.Has("dry-run") || a.Has("dry");
        string? idsFile = idsOpt == null ? null : idsOpt != "true" ? idsOpt : a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("jobs retry --ids <file> --stage <stage> [--dry-run]");   // `ids` is a flag in Args: `--ids FILE` leaves FILE as the first positional
        bool selective = idsFile != null || jobs.Count > 0;
        const string usage = "jobs retry --stage <stage> (--ids <file> | --job <id> [<id>...]) [--why \"text\"] [--dry-run]   |   jobs retry <subject> [--stage S]   |   jobs retry --all [--stage S] [--dry-run]";
        var subject = selective ? null : a.Positional.ElementAtOrDefault(1);
        if (selective && a.Has("all")) { err("jobs retry: --all cannot be combined with --ids/--job\n" + usage); return 2; }
        if (selective && stage == null) { err("jobs retry: --stage <stage> is required with --ids/--job (so a typo cannot widen the write)\n" + usage); return 2; }
        if (!selective && subject == null && !a.Has("all")) { err("jobs retry with no subject retries EVERY failed entry of every subject and stage: add --all to do that on purpose.\n" + usage); return 2; }
        var at = Protocol.NowUtc();
        var why = a.Get("why");
        if (selective)
        {
            var ids = new List<string>();
            if (idsFile != null) ids.AddRange(ParseIds(File.ReadAllLines(idsFile)));
            ids.AddRange(jobs.Where(j => j != "true").Concat(a.Positional.Skip(idsOpt == "true" ? 2 : 1)).Select(x => x.Trim()).Where(x => x.Length > 0));
            ids = ids.Distinct(StringComparer.Ordinal).ToList();
            if (ids.Count == 0) { err("jobs retry: no ids given\n" + usage); return 2; }
            var legacy = (await JobQueue.OpenAsync(store, paths, "cli", false, default, dry));
            var queues = new List<(string, JobQueue)> { ("processing", legacy) };
            if (!(await JobQueue.ResolveAsync(store, paths, default)).IsLegacyLayout) queues.Add(("download", await JobQueue.OpenAsync(store, paths, "cli", true, default, dry)));
            var res = Plan(queues, stage!, ids, why, at);
            foreach (var l in res.Info) say(l);
            foreach (var p in res.Retried) say(dry ? $"would retry {stage}/{p.Id} in the {p.Queue} queue: {p.Line.ToJson()}" : $"requeued {stage}/{p.Id} ({p.Queue} queue)");
            if (!dry) foreach (var g in res.Retried.GroupBy(p => p.Queue)) await queues.First(x => x.Item1 == g.Key).Item2.AppendLinesAsync(g.Select(p => p.Line).ToList(), default);
            say(dry ? $"{res.Retried.Count} would be retried, {res.Refused.Count} refused (dry run: nothing written)" : $"{res.Retried.Count} job(s) moved back to pending, {res.Refused.Count} refused");
            return res.Refused.Count > 0 ? 1 : 0;
        }
        {   // the older forms: one subject (--stage optional) or --all
            var q = subject != null ? await JobQueue.OpenForVideoAsync(store, paths, "cli", subject, default, dry) : await JobQueue.OpenAsync(store, paths, "cli", false, default, dry);
            var lines = q.Read(st => st.Subjects.Values.Where(s => subject == null || s.Id == subject).SelectMany(s => s.Entries.Values.Where(e => e.State == "failed" && (stage == null || e.Stage == stage) && e.Job?.Reason?.StartsWith("classify:", StringComparison.Ordinal) != true).Select(e => new QLine { T = "retry", S = s.Id, Stage = e.Stage, Due = at, At = at, Why = why == null ? null : "jobs retry: " + why })).ToList());
            if (!dry && lines.Count > 0) await q.AppendLinesAsync(lines, default);
            foreach (var l in lines.Take(50)) say(dry ? $"would retry {l.Stage}/{l.S}: {l.ToJson()}" : $"requeued {l.Stage}/{l.S}");
            say(dry ? $"{lines.Count} would be retried (dry run: nothing written)" : $"{lines.Count} job(s) moved back to pending");
            return 0;
        }
    }
}
