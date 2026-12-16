namespace IndexNode;

/// <summary>
/// 0.13.132 where every upload of a source stands (owner, 2026-12-02: "even though the top playlist says that there are 25 things listed, it doesn't account for all of those 25"):
/// each upload is put in exactly ONE place, from the two queues as they are in memory, so the places of a source add up to its uploads.
/// <para>Two views: every upload whose queue entries record the source (<see cref="ByRecordedSource"/>: the whole list of sources, no table read), and the source's members from the media table
/// (<see cref="OfMembersAsync"/>: one source, its member rows). The second also covers a playlist whose videos were queued under their channels, and counts the members with no queue subject as waiting (2026-12-16: they are not queued by design).</para>
/// </summary>
public static class SourceAccount
{
    /// <summary>The places, in the order of the pipeline.</summary>
    public static readonly string[] Places =
    [
        "notQueued", "unavailable", "unclassified", "turnedDown", "waiting", "unknownLength", "tooShort", "checking", "ready", "heldAi", "duplicate", "downloaded", "processing", "processed", "failed", "halted",
    ];
    /// <summary>0.13.156: the key of the separate count of processed (or duplicate) uploads that went away since; it is not a place and is not part of the sum of the places.</summary>
    public const string ProcessedNowUnavailable = "processedNowUnavailable";

    /// <summary>0.13.156: the one place of an upload given what the queues say and whether its member row (or upload row) marks it unavailable. Processed and duplicate keep their place (the work is done; <paramref name="nowUnavailable"/> says it went away since);
    /// otherwise an unavailable upload is in "unavailable", before failed, turnedDown, waiting, checking, ready, notQueued and heldAi.</summary>
    public static string Resolve(QSubject? d, string? procPlace, bool marked, out bool nowUnavailable)
    {
        var place = procPlace ?? DownPlace(d);
        bool unav = marked || Unavailable.QueueReason(d) != null;
        nowUnavailable = false;
        if (place is "processed" or "duplicate") { nowUnavailable = unav; return place; }
        return unav && place != "downloaded" && place != "processing" ? "unavailable" : place;
    }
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

    /// <summary>2026-12-15: a waiting sample is "waiting" only when the walk will take it (a length of at least <see cref="SourceAdmin.MinMinutes"/> minutes); with no recorded length it is "unknownLength", under the floor "tooShort".</summary>
    public static string WaitingPlace(QEntry sample) => WaitingPlace(sample.Job?.Duration);
    public static string WaitingPlace(double? duration) => duration is not { } d || d <= 0 ? "unknownLength" : TableWalk.LongEnough(d) ? "waiting" : "tooShort";

    /// <summary>The lengths of a source's members as the member rows hold them (id to length), or null when they are not at hand. The walk judges a member by its row, so the counts do when they can
    /// (a job queued before a listing gave the length still records none): asked only for a sample whose job records no length; otherwise the job's own length is used.</summary>
    public delegate IReadOnlyDictionary<string, double?>? MemberLengths(string sourceId);
    /// <summary>The length the walk would see for the upload's waiting sample in this source.</summary>
    public static double? LengthFor(MemberLengths? lengths, Dictionary<string, IReadOnlyDictionary<string, double?>?> memo, string source, string id, QEntry sample)
    {
        if (sample.Job?.Duration is > 0 and var own) return own;
        if (lengths != null) { if (!memo.TryGetValue(source, out var m)) memo[source] = m = lengths(source); if (m != null && m.TryGetValue(id, out var d)) return d; }
        return sample.Job?.Duration;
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
        if (d.Entries.TryGetValue("sample", out var sm) && !sm.Final) return WaitingPlace(sm);
        if (d.Entries.Values.Any(e => e.State == "failed")) return "failed";
        return d.Entries.ContainsKey("sample") || d.Entries.ContainsKey("check") ? "checking" : "notQueued";   // sampled, its check has not decided yet
    }

    static SortedDictionary<string, int> Add(SortedDictionary<string, int>? acc, string place) { acc ??= new(StringComparer.Ordinal); acc[place] = acc.GetValueOrDefault(place) + 1; return acc; }

    /// <summary>For every source: the places of the uploads whose entries (in either queue) record it. An upload in several sources counts for each.</summary>
    public static Dictionary<string, SortedDictionary<string, int>> ByRecordedSource(JobQueue full, JobQueue processing, MemberLengths? lengths = null)
    {
        var memo = new Dictionary<string, IReadOnlyDictionary<string, double?>?>(StringComparer.Ordinal);
        var proc = processing.Read(pr => pr.Subjects.Values.Select(p => (p.Id, Place: ProcPlace(p), Sources: SourceWalk.SourcesOf(p).ToList())).Where(x => x.Place != null).ToDictionary(x => x.Id, StringComparer.Ordinal));   // one queue at a time: no lock is held across the two
        return full.Read(st =>
        {
            var res = new Dictionary<string, SortedDictionary<string, int>>(StringComparer.Ordinal);
            foreach (var s in st.Subjects.Values)
            {
                if (s.Entries.ContainsKey("refresh")) continue;
                bool inProc = proc.TryGetValue(s.Id, out var p); var srcs = SourceWalk.SourcesOf(s).ToList(); if (srcs.Count == 0 && inProc) srcs = p.Sources;
                if (srcs.Count == 0) continue;
                var place = Resolve(s, inProc ? p.Place! : null, false, out var now);
                foreach (var src in srcs)
                {
                    var here = place is "waiting" or "unknownLength" or "tooShort" && s.Entries.GetValueOrDefault("sample") is { } sm ? WaitingPlace(LengthFor(lengths, memo, src, s.Id, sm)) : place;
                    res[src] = Add(res.GetValueOrDefault(src), here); if (now) res[src] = Add(res[src], ProcessedNowUnavailable); }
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
        full.Read(st => { foreach (var kv in known) { var place = Resolve(st.Get(kv.Key), proc.GetValueOrDefault(kv.Key), kv.Value.IsUnavailable, out var now); if (place == "notQueued" && !kv.Value.Gone) place = "waiting"; if (place is "waiting" or "unknownLength" or "tooShort") place = WaitingPlace(kv.Value.Duration); Add(acc, place); if (now) Add(acc, ProcessedNowUnavailable); } return 0; });   // a waiting sample is judged by the member's row, as the walk does; 2026-12-16: a member with no subject IS waiting (TableWalk.StateOf)
        return new Members(sourceId, known.Count, known.Values.Count(k => !string.IsNullOrEmpty(k.GoneAt)), acc);
    }

    /// <summary>The uploads an account holds: the sum of the places (the separate processedNowUnavailable count is not one).</summary>
    public static int Total(IReadOnlyDictionary<string, int> a) => a.Where(k => k.Key != ProcessedNowUnavailable).Sum(k => k.Value);

    /// <summary>"12 processed, 6 duplicates, ..." in the order of the pipeline (the CLI's line).</summary>
    public static string Text(IReadOnlyDictionary<string, int> a) => string.Join(", ", Places.Where(k => a.GetValueOrDefault(k) > 0).Select(k => $"{a[k]} {k}")) + (a.GetValueOrDefault(ProcessedNowUnavailable) > 0 ? $" ({a[ProcessedNowUnavailable]} processed now unavailable)" : "");
}
