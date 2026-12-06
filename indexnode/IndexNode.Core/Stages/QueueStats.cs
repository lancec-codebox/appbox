using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.126 the pipeline's counts for the phone (owner, 2026-12-01: "see the counts of the particular stages in the mobile app ... in a tabular form and also in a graph form over time").
/// <see cref="Count"/> counts every upload once, by where it stands now, from the two queues the download service already holds in memory (no store read).
/// <see cref="RecordAsync"/> keeps one row of those counts per quarter hour in the media table (partition <c>stats-yyyyMM</c>, row key the UTC time), which <see cref="HistoryAsync"/> reads back for the graph.
/// </summary>
public static class QueueStats
{
    /// <summary>The counts, in the order the page shows them. Download side first (an upload is in exactly one of them), then processing, then sources.</summary>
    public static readonly string[] Keys =
    [
        "unclassified", "sampleWaiting", "queueWaiting", "sampling", "checkWaiting", "downloadReady", "downloading", "heldAi", "downloaded", "duplicates", "rejected", "halted", "unavailable", "failed",
        "processWaiting", "processing", "processed", "processHeldAi", "describeWaiting", "actorsWaiting", "processFailed",
        "sources", "sourcesTrusted", "sourcesHalted", "listingsDue",
    ];
    public const string PartitionPrefix = "stats-";
    public static string Partition(DateTimeOffset t) => PartitionPrefix + t.UtcDateTime.ToString("yyyyMM");
    /// <summary>The quarter hour a time belongs to: one row per quarter, so a second writer or a restart merges into the same row.</summary>
    public static string RowKey(DateTimeOffset t) { var u = t.UtcDateTime; return new DateTime(u.Year, u.Month, u.Day, u.Hour, u.Minute / 15 * 15, 0, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ"); }


    /// <param name="work">The download work queue: a node's claim on a sample or a download is made there, not in the full queue, so "being sampled" and "downloading" need it.</param>
    public static SortedDictionary<string, int> Count(JobQueue full, JobQueue processing, string nowUtc, JobQueue? work = null)
    {
        var c = new SortedDictionary<string, int>(StringComparer.Ordinal); foreach (var k in Keys) c[k] = 0;
        var inHand = work?.Read(st => st.Subjects.Values.Where(s => s.ClaimBy != null).Select(s => s.Id).ToHashSet(StringComparer.Ordinal)) ?? [];
        static bool Halted(QEntry e) => e.LastError?.StartsWith("source halted: ", StringComparison.Ordinal) ?? false;
        full.Read(st =>
        {
            foreach (var s in st.Subjects.Values)
            {
                if (s.Entries.TryGetValue("refresh", out var r))
                {
                    c["sources"]++; if (r.Job?.Trusted == true) c["sourcesTrusted"]++;
                    if (r.State == "failed" && (r.LastError?.StartsWith("source halted: ", StringComparison.Ordinal) ?? false)) c["sourcesHalted"]++;
                    else if (r.State == "pending" && r.Due.Length > 0 && string.CompareOrdinal(r.Due, nowUtc) <= 0) c["listingsDue"]++;
                    continue;
                }
                var open = s.Entries.Values.Where(e => !e.Final && e.Stage is "sample" or "check" or "download").ToList();
                if (open.Count > 0)
                {
                    bool claimed = s.ClaimBy != null || inHand.Contains(s.Id);
                    if (open.Any(e => e.State == Tags.Unclassified)) c["unclassified"]++;
                    else if (open.Any(e => e.Hold == "ai")) c["heldAi"]++;
                    else if (open.Any(e => e.Stage == "download")) c[claimed ? "downloading" : "downloadReady"]++;
                    else if (open.Any(e => e.Stage == "check")) c["checkWaiting"]++;
                    else c[claimed ? "sampling" : "sampleWaiting"]++;
                    continue;
                }
                if (!s.Entries.Values.Any(e => e.State is "done" or "duplicate") && Unavailable.QueueReason(s) != null) { c["unavailable"]++; continue; }   // 0.13.156: no longer available is its own line; "failed" and "rejected" are the other reasons only
                if (!s.Entries.TryGetValue("download", out var d)) { if (s.Entries.Values.Any(e => e.State == "duplicate")) c["duplicates"]++; else if (s.Entries.Values.Any(Halted)) c["halted"]++; else if (s.Entries.Values.Any(e => e.State == "failed")) c["failed"]++; continue; }
                if (d.State == "done") c["downloaded"]++;
                else if (d.State == "duplicate" || s.Entries.Values.Any(e => e.State == "duplicate")) c["duplicates"]++;
                else if (d.LastError?.StartsWith("classify: ", StringComparison.Ordinal) ?? false) c["rejected"]++;
                else if (Halted(d)) c["halted"]++;
                else c["failed"]++;
            }
            return 0;
        });
        processing.Read(st =>
        {
            foreach (var s in st.Subjects.Values)
            {
                if (!s.Entries.TryGetValue("process", out var p))
                {
                    // 0.13.130: a downloaded upload enters this queue as "full" with no process line (0.13.26: its process stage is ready on its own, StageDeps.ReadyEntry); it waits for processing all the same.
                    // Without this the phone read "3 waiting" for hours while the boxes kept finding work (2026-12-02).
                    if (s.Data == "full" && s.Entries.GetValueOrDefault("download") is { State: "done" }) c[s.ClaimBy != null ? "processing" : "processWaiting"]++;
                    if (s.Entries.TryGetValue("describe", out var d0) && !d0.Final) c["describeWaiting"]++; continue;
                }
                if (p.State == "done") c["processed"]++;
                else if (p.Final) { if (p.State == "failed" && !Halted(p)) c["processFailed"]++; }   // a duplicate found at processing and a halted source's upload are not failures
                else if (p.Hold == "ai") c["processHeldAi"]++;
                else c[s.ClaimBy != null ? "processing" : "processWaiting"]++;
                if (s.Entries.TryGetValue("describe", out var d) && !d.Final) c["describeWaiting"]++;
                if (s.Entries.TryGetValue("actors", out var a) && !a.Final && a.Hold == null) c["actorsWaiting"]++;
            }
            return 0;
        });
        return c;
    }

    /// <summary>
    /// 0.13.135 (owner, 2026-12-02: "the app still shows ~66000 waiting for sample. In theory that should no longer be the case with our changes"): in the walk from the table what waits for a
    /// sample is what the walk has open (the members of the sources it has read that no stage was started on), not the sample entries left in the queue from before. Those are reported apart,
    /// as <c>queueWaiting</c>: they are used when the walk reaches their upload in a listing, and are not work by themselves.
    /// </summary>
    public static SortedDictionary<string, int> ForWalk(SortedDictionary<string, int> counts, int? walkOpen)
    {
        if (walkOpen is { } open) { counts["queueWaiting"] = counts.GetValueOrDefault("sampleWaiting"); counts["sampleWaiting"] = open; }
        return counts;
    }

    /// <summary>Writes the counts as the row of this quarter hour (Insert Or Merge: no read). Null table: nothing.</summary>
    public static async Task RecordAsync(IMediaTable? table, IReadOnlyDictionary<string, int> counts, DateTimeOffset now, CancellationToken ct)
    {
        if (table == null) return;
        var props = new JsonObject { ["at"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ") }; foreach (var kv in counts) props[kv.Key] = kv.Value;
        await table.InsertOrMergeAsync(Partition(now), RowKey(now), props, ct);
    }

    /// <summary>The rows of the last <paramref name="hours"/> hours, oldest first (at most two partitions: this month's and last month's).</summary>
    public static async Task<List<JsonObject>> HistoryAsync(IMediaTable? table, DateTimeOffset now, int hours, CancellationToken ct)
    {
        var res = new List<JsonObject>(); if (table == null) return res;
        hours = Math.Clamp(hours, 1, 24 * 31); var from = now.AddHours(-hours); string lo = RowKey(from);
        foreach (var part in new[] { Partition(from), Partition(now) }.Distinct())
            foreach (var r in await table.QueryAsync($"PartitionKey eq '{part}' and RowKey ge '{lo}'", null, ct))
            {
                var o = new JsonObject { ["t"] = r.RowKey };
                foreach (var k in Keys) if (r.Num(k) is { } v) o[k] = (int)v;
                res.Add(o);
            }
        return res.OrderBy(o => (string)o["t"]!, StringComparer.Ordinal).ToList();
    }
}
