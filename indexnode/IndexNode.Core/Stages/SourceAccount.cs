namespace IndexNode;

/// <summary>
/// 0.13.132 where every upload of a source stands (owner, 2026-12-02: "even though the top playlist says that there are 25 things listed, it doesn't account for all of those 25"):
/// each upload is put in exactly ONE place, from the two queues as they are in memory, so the places of a source add up to its uploads.
/// <para>Two views: every upload whose queue entries record the source (<see cref="ByRecordedSource"/>: the whole list of sources, no table read), and the source's members from the media table
/// (<see cref="OfMembersAsync"/>: one source, its member rows). The second also covers a playlist whose videos were queued under their channels, and says which members were never queued.</para>
/// </summary>
public static class SourceAccount
{
    /// <summary>The places, in the order of the pipeline.</summary>
    public static readonly string[] Places =
    [
        "notQueued", "unclassified", "turnedDown", "waiting", "checking", "ready", "heldAi", "duplicate", "downloaded", "processing", "processed", "failed", "halted",
    ];
    static bool Halted(QEntry e) => e.LastError?.StartsWith("source halted: ", StringComparison.Ordinal) ?? false;

    /// <summary>The one place of an upload: <paramref name="d"/> its subject in the download queue, <paramref name="p"/> in the processing queue (either may be null).</summary>
    public static string Where(QSubject? d, QSubject? p) => (p == null ? null : ProcPlace(p)) ?? DownPlace(d);

    /// <summary>The place the processing queue gives an upload; null when it says nothing (a sample-only subject).</summary>
    public static string? ProcPlace(QSubject p)
    {
        if (p.Entries.TryGetValue("process", out var pe))
        {
            if (pe.State == "done") return "processed";
            if (pe.State == "duplicate") return "duplicate";
            if (pe.Final) return Halted(pe) ? "halted" : "failed";
            return pe.Hold == "ai" ? "heldAi" : p.ClaimBy != null ? "processing" : "downloaded";
        }
        return p.Data == "full" && p.Entries.GetValueOrDefault("download") is { State: "done" } ? (p.ClaimBy != null ? "processing" : "downloaded") : null;   // handed over, no process line yet
    }

    /// <summary>The place the download queue gives an upload.</summary>
    public static string DownPlace(QSubject? d)
    {
        if (d == null) return "notQueued";
        if (d.Entries.Values.Any(e => e.State == "duplicate")) return "duplicate";
        if (d.Entries.TryGetValue("download", out var dl))
        {
            if (dl.State == Tags.Unclassified) return "unclassified";
            if (dl.State == "done") return "downloaded";
            if (dl.State == "failed") return (dl.LastError?.StartsWith("classify: ", StringComparison.Ordinal) ?? false) ? "turnedDown" : Halted(dl) ? "halted" : "failed";
            return dl.Hold == "ai" ? "heldAi" : "ready";
        }
        if (d.Entries.Values.Any(Halted)) return "halted";
        if (d.Entries.TryGetValue("sample", out var sm) && !sm.Final) return "waiting";
        if (d.Entries.Values.Any(e => e.State == "failed")) return "failed";
        return d.Entries.ContainsKey("sample") || d.Entries.ContainsKey("check") ? "checking" : "notQueued";   // sampled, its check has not decided yet
    }

    static SortedDictionary<string, int> Add(SortedDictionary<string, int>? acc, string place) { acc ??= new(StringComparer.Ordinal); acc[place] = acc.GetValueOrDefault(place) + 1; return acc; }

    /// <summary>For every source: the places of the uploads whose entries (in either queue) record it. An upload in several sources counts for each.</summary>
    public static Dictionary<string, SortedDictionary<string, int>> ByRecordedSource(JobQueue full, JobQueue processing)
    {
        var proc = processing.Read(pr => pr.Subjects.Values.Select(p => (p.Id, Place: ProcPlace(p), Sources: SourceWalk.SourcesOf(p).ToList())).Where(x => x.Place != null).ToDictionary(x => x.Id, StringComparer.Ordinal));   // one queue at a time: no lock is held across the two
        return full.Read(st =>
        {
            var res = new Dictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
            foreach (var s in st.Subjects.Values)
            {
                if (s.Entries.ContainsKey("refresh")) continue;
                bool inProc = proc.TryGetValue(s.Id, out var p); var srcs = SourceWalk.SourcesOf(s).ToList(); if (srcs.Count == 0 && inProc) srcs = p.Sources;
                if (srcs.Count == 0) continue;
                var place = inProc ? p.Place! : DownPlace(s);
                foreach (var src in srcs) res[src] = Add(res.GetValueOrDefault(src), place);
            }
            return res;
        });
    }

    public sealed record Members(string Id, int Listed, int Gone, SortedDictionary<string, int> Account);

    /// <summary>One source by its member rows in the media table: every member (the ones marked gone too) in its one place. Null: no table, or no member rows (the source was never listed in full).</summary>
    public static async Task<Members?> OfMembersAsync(JobQueue full, JobQueue processing, IMediaTable? table, string sourceId, CancellationToken ct)
    {
        if (table == null) return null;
        var known = await SourceTable.ReadMembersAsync(table, sourceId, ct); if (known.Count == 0) return null;
        var acc = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var proc = processing.Read(pr => known.Keys.Select(id => (id, Place: pr.Get(id) is { } p ? ProcPlace(p) : null)).Where(x => x.Place != null).ToDictionary(x => x.id, x => x.Place!, StringComparer.Ordinal));
        full.Read(st => { foreach (var id in known.Keys) Add(acc, proc.TryGetValue(id, out var pl) ? pl : DownPlace(st.Get(id))); return 0; });
        return new Members(sourceId, known.Count, known.Values.Count(k => !string.IsNullOrEmpty(k.GoneAt)), acc);
    }

    /// <summary>"12 processed, 6 duplicates, ..." in the order of the pipeline (the CLI's line).</summary>
    public static string Text(IReadOnlyDictionary<string, int> a) => string.Join(", ", Places.Where(k => a.GetValueOrDefault(k) > 0).Select(k => $"{a[k]} {k}"));
}
