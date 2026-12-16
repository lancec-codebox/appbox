namespace IndexNode;

/// <summary>
/// 2026-12-16 `indexnode queue compact`: the full download queue holds only active work; a member that waits for its first sample lives in the member table and has no subject
/// (see TableWalk.StateOf). The subjects that Dec 6's "queue all members" appended (a lone pending sample entry: no claim, no hold, no attempt, nobody's own priority) are not needed any more. This plans which
/// subjects leave and writes the snapshot without them (JobQueue.CompactAsync, the rollover protocol); sealed log segments stay, so the old entries remain in the log for the record.
/// </summary>
public static class QueueCompact
{
    /// <summary>A subject only waiting for its first sample: nothing was ever started, nobody holds it, and it is not an upload someone asked for by hand (its own priority, explicit).</summary>
    public static bool IsWaitingOnly(QSubject s) =>
        s.ClaimBy == null && s.Id.Length > 0 && !s.Id.StartsWith("ch-", StringComparison.Ordinal) && !s.Id.StartsWith("pl-", StringComparison.Ordinal) && s.Entries.Count == 1
        && s.Entries.GetValueOrDefault("sample") is { State: "pending", Hold: null, Attempts: 0, Trash: null } e && e.Job?.OwnPriority == null && e.Job?.Explicit != true && s.Seq == null && s.JoinKind == null;

    /// <summary>The one row of the table a subject is counted in (the order of the checks is the order of the rows).</summary>
    public static string Row(QSubject s)
    {
        if (s.Entries.ContainsKey("refresh")) return "source (refresh entry)";
        if (IsWaitingOnly(s)) return "waiting sample only (leaves)";
        if (s.ClaimBy != null) return "claimed";
        if (s.Entries.Values.Any(e => e.State == "duplicate")) return "duplicate";
        if (s.Entries.Values.Any(e => e.Hold != null)) return "held";
        if (s.Entries.TryGetValue("download", out var d)) return d.State == "done" ? "download done" : d.State == "failed" ? "failed download" : "download pending";
        if (s.Entries.TryGetValue("sample", out var sm)) return sm.State == "failed" ? "failed sample" : sm.State == "done" ? "sample done" : "sample pending (attempts or retry due)";
        return "other";
    }

    public sealed record Report(int Subjects, int Entries, int Leaving, int Staying, int StayingEntries, SortedDictionary<string, int> ByRow, long BytesBefore, long BytesAfter, long SnapshotBytesAfter = 0)
    {
        public IEnumerable<string> Lines() =>
        [
            "full download queue, subjects by state:",
            .. ByRow.Select(kv => $"  {kv.Value,9}  {kv.Key}"),
            $"  {Subjects,9}  subjects, {Entries} entries: about {BytesBefore / 1048576.0:0.0} MiB in memory ({JobQueue.BytesPerItem} B per subject-or-entry)",
            $"  {Leaving,9}  subjects would leave the snapshot (waiting only); {Staying} stay ({StayingEntries} entries): about {BytesAfter / 1048576.0:0.0} MiB in memory",
            SnapshotBytesAfter > 0 ? $"  new snapshot: {SnapshotBytesAfter / 1048576.0:0.00} MiB (gzip)" : "",
        ];
    }

    public static HashSet<string> Leaving(QueueState st) => st.Subjects.Values.Where(IsWaitingOnly).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

    public static Report Plan(QueueState st, HashSet<string> leaving)
    {
        var by = new SortedDictionary<string, int>(StringComparer.Ordinal); int entries = 0, stayingEntries = 0;
        foreach (var s in st.Subjects.Values)
        {
            by[Row(s)] = by.GetValueOrDefault(Row(s)) + 1; entries += s.Entries.Count;
            if (!leaving.Contains(s.Id)) stayingEntries += s.Entries.Count;
        }
        int staying = st.Subjects.Count - leaving.Count;
        return new Report(st.Subjects.Count, entries, leaving.Count, staying, stayingEntries, by, (st.Subjects.Count + entries) * JobQueue.BytesPerItem, (staying + stayingEntries) * JobQueue.BytesPerItem);
    }

    /// <summary>The snapshot (packed) the queue would have without <paramref name="leaving"/>, pointing at <paramref name="seg"/>/<paramref name="off"/>. The state is cloned through its own snapshot, so nothing in <paramref name="st"/> changes.</summary>
    public static byte[] SnapshotWithout(QueueState st, HashSet<string> leaving, int seg, long off, int blocks, string at, DateTimeOffset now, int version)
    {
        var (clone, _) = QueueState.FromSnapshot(st.ToSnapshot(seg, off, blocks, at, now, version));
        foreach (var id in leaving) clone.Subjects.Remove(id);
        return QueueState.Pack(clone.ToSnapshot(seg, off, blocks, at, now, version));
    }
}
