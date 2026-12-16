using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 2026-12-16 `indexnode sources recount --dry-run | --yes [--min-priority N] [--only-missing]`: one-off. For every source row (or those with no countsAt) one member query, <see cref="SourceCounts.FromMembers"/> against the three queues
/// (full, processing, work: loaded read-only by the caller), and with --yes one merge of the four count fields (cWaiting, cUnknown, cShort, countsAt) on the source row. Nothing else is written. Paced (about 150 store ops a minute: 2 per source).
/// The server loads the kept tallies from the rows only at its start, so a restart (the rollout) follows a recount.
/// </summary>
public static class SourceRecount
{
    public sealed record Result(int Counted, int Failed, int Skipped, long Waiting, long UnknownLength, long TooShort, long OldEstimate, long Ops, long OpsFailed, bool Wrote);

    public static async Task<Result> RunAsync(IMediaTable table, JobQueue full, JobQueue processing, JobQueue work, bool write, int? minPriority, bool onlyMissing, OpPacer? pacer, Action<string> say, string at, CancellationToken ct)
    {
        long ops = 0, opsFailed = 0;
        async Task Step() { if (pacer != null) await pacer.WaitAsync(ct); ops++; }
        var have = new HashSet<string>(StringComparer.Ordinal);
        foreach (var q in new[] { full, processing, work }) foreach (var id in q.Read(st => st.Subjects.Keys.ToList())) have.Add(id);
        var resident = new Dictionary<string, int>(StringComparer.Ordinal); var prio = new Dictionary<string, int>(StringComparer.Ordinal);
        full.Read(st =>
        {
            foreach (var s in st.Subjects.Values)
            {
                foreach (var src in SourceWalk.SourcesOf(s)) resident[src] = resident.GetValueOrDefault(src) + 1;
                if (s.Entries.TryGetValue("refresh", out var rf)) prio[s.Id] = rf.Priority;
            }
            return 0;
        });
        await Step();
        var rows = await table.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", ["present", "unavailable", "countsAt"], ct);
        var todo = rows.Where(r => !onlyMissing || string.IsNullOrEmpty(r.Str("countsAt"))).Where(r => minPriority == null || prio.GetValueOrDefault(r.RowKey) >= minPriority).OrderBy(r => r.RowKey, StringComparer.Ordinal).ToList();
        int skipped = rows.Count - todo.Count, counted = 0, failed = 0; long w = 0, u = 0, s2 = 0, old = 0;
        say($"{rows.Count} source row(s); {todo.Count} to count ({skipped} skipped by --min-priority / --only-missing); {(write ? "writing the counts" : "dry run: nothing will be written")}");
        foreach (var r in todo)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await Step();
                var members = await SourceTable.ReadMembersAsync(table, r.RowKey, ct);
                var t = SourceCounts.FromMembers(members.Values, have.Contains) with { At = at };
                w += t.Waiting; u += t.UnknownLength; s2 += t.TooShort;
                old += SourceCounts.Estimate((int)(r.Num("present") ?? 0), resident.GetValueOrDefault(r.RowKey), (int)(r.Num("unavailable") ?? 0)).Waiting;
                if (write) { await Step(); await table.MergeAsync(SourceTable.SourcePartition, r.RowKey, t.ToRow(at), ct); }
                counted++;
            }
            catch (Exception e) when (e is not OperationCanceledException) { failed++; opsFailed++; say($"  {r.RowKey}: not counted: " + Redact.Sas(e.Message).Split('\n')[0]); }
            if ((counted + failed) % 100 == 0) say($"  {counted + failed}/{todo.Count} sources; waiting so far {w}, ops {ops}");
        }
        return new Result(counted, failed, skipped, w, u, s2, old, ops, opsFailed, write);
    }

    public static IEnumerable<string> Lines(Result r) =>
    [
        $"sources counted {r.Counted}, failed {r.Failed}, skipped {r.Skipped}{(r.Wrote ? "" : " (dry run: nothing written)")}",
        $"exact: waiting {r.Waiting}, unknown length {r.UnknownLength}, too short {r.TooShort}  (waiting + unknown + short = {r.Waiting + r.UnknownLength + r.TooShort})",
        $"old estimate (present - unavailable - resident by recorded source), same sources: waiting {r.OldEstimate}; the drop is {r.OldEstimate - r.Waiting}",
        $"store ops {r.Ops}, failed {r.OpsFailed}",
    ];
}
