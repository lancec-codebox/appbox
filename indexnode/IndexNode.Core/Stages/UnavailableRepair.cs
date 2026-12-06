using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.156 (one-off): `indexnode sources mark-unavailable [--dry-run] [--per-minute N]` stamps what is already known as no longer available: final failed or turned-down queue entries whose error is an unavailability,
/// member rows (and channel takedown upload rows) with goneAt, and the latest availability sweep's unavailable list. The queue is only read; the member rows and upload rows are written in batches of 100 (insert-or-merge of the marks).
/// Owner 2026-12-03: a one-off repair may go above the per-box storage limit, paced by --per-minute.
/// </summary>
public static class UnavailableRepair
{
    public sealed record Found(string Id, string Reason, string From, string At, IReadOnlyCollection<string> Sources);
    public sealed class Report
    {
        public List<Found> Items { get; } = [];
        public int QueueEntries, GoneMembers, GoneUploads, SweepEntries, Reads, Writes, AlreadyMarked, MemberLookups, UploadBatches, MemberBatches;
        public int WithSource => Items.Count(i => i.Sources.Count > 0);
        public int Operations => Reads + Writes;
        public SortedDictionary<string, int> ByReason => Count(Items.Select(i => Unavailable.Kind(i.Reason)));
        public SortedDictionary<string, int> ByFrom => Count(Items.Select(i => i.From));
        public SortedDictionary<string, int> BySource => Count(Items.SelectMany(i => i.Sources));
        static SortedDictionary<string, int> Count(IEnumerable<string> keys) { var d = new SortedDictionary<string, int>(StringComparer.Ordinal); foreach (var k in keys) d[k] = d.GetValueOrDefault(k) + 1; return d; }
    }

    public static async Task<Report> RunAsync(JobQueue full, IStore store, Paths paths, IMediaTable table, bool dry, int perMinute, string at, CancellationToken ct)
    {
        var rep = new Report();
        var gap = perMinute > 0 ? TimeSpan.FromMinutes(1.0 / perMinute) : TimeSpan.Zero;
        async Task Pace() { if (gap > TimeSpan.Zero) await Task.Delay(gap, ct); }
        var found = new Dictionary<string, Found>(StringComparer.Ordinal);
        void Add(string id, string reason, string from, string when, IEnumerable<string> sources)
        {
            if (found.TryGetValue(id, out var have)) { found[id] = have with { Sources = have.Sources.Union(sources, StringComparer.Ordinal).ToList() }; return; }
            found[id] = new Found(id, reason, from, when.Length > 0 ? when : at, sources.Distinct(StringComparer.Ordinal).ToList());
        }
        // 1. the queue (in memory, no request): a final failed or turned-down entry whose error is an unavailability, and nothing finished for the upload
        foreach (var (id, reason, from, when, srcs) in full.Read(st => st.Subjects.Values.Where(s => !s.Entries.ContainsKey("refresh") && !s.Entries.Values.Any(e => e.State is "done" or "duplicate"))
            .SelectMany(s => s.Entries.Values.Where(e => e.State == "failed" && Unavailable.ReasonOf(e.LastError) != null).Take(1).Select(e => (s.Id, Unavailable.ReasonOf(e.LastError)!, (e.LastError?.StartsWith("classify: ", StringComparison.Ordinal) ?? false) ? Unavailable.FromListing : e.Stage == "sample" ? Unavailable.FromSample : Unavailable.FromDownload, e.FinishedAt ?? "", SourceWalk.SourcesOf(s).ToList()))).ToList()))
        { Add(id, reason, from, when, srcs); rep.QueueEntries++; }
        // 2. member rows gone from two full listings (one filtered query over the member partitions), and the channel takedowns on upload rows
        var goneMembers = await table.QueryAsync("PartitionKey ge 'member-' and PartitionKey lt 'member.' and goneAt ne ''", ["goneAt", "unavailableAt"], ct); rep.Reads++; await Pace();
        foreach (var r in goneMembers)
        {
            if (!string.IsNullOrEmpty(r.Str("unavailableAt"))) { rep.AlreadyMarked++; continue; }
            Add(r.RowKey, "missing from two full listings in a row", Unavailable.FromGone, r.Str("goneAt") ?? "", [r.PartitionKey["member-".Length..]]); rep.GoneMembers++;
        }
        var goneUploads = await table.QueryAsync($"PartitionKey eq '{MediaTables.Upload}' and goneAt ne ''", ["goneAt", "goneFrom", "unavailableAt"], ct); rep.Reads++; await Pace();
        foreach (var r in goneUploads)
        {
            if (!string.IsNullOrEmpty(r.Str("unavailableAt"))) { rep.AlreadyMarked++; continue; }
            Add(r.RowKey, "missing from two full listings in a row", Unavailable.FromGone, r.Str("goneAt") ?? "", r.Str("goneFrom") is { Length: > 0 } gf ? [gf] : []); rep.GoneUploads++;
        }
        // 3. the latest availability sweep
        if (await store.GetAsync(AvailabilityStage.SummaryBlob(paths), ct) is { } sum && JsonNode.Parse(sum.Data) is JsonObject doc)
        {
            rep.Reads++; await Pace();
            foreach (var o in (doc["unavailable"] as JsonArray ?? []).OfType<JsonObject>().Where(o => o["id"] != null))
            {
                var id = o["id"]!.ToString();
                var srcs = full.Read(st => st.Get(id) is { } s ? SourceWalk.SourcesOf(s).ToList() : new List<string>());
                Add(id, o["reason"]?.ToString() ?? "unavailable", Unavailable.FromSweep, o["since"]?.ToString() ?? "", srcs); rep.SweepEntries++;
            }
        }
        // 3b. the sources of each upload from the member rows that list it (older queue subjects record none)
        var (mem, q) = await SourceTable.MemberSourcesAsync(table, found.Keys.ToList(), ct, Pace); rep.Reads += q; rep.MemberLookups = q;
        foreach (var id in found.Keys.ToList()) if (mem.TryGetValue(id, out var ss)) found[id] = found[id] with { Sources = found[id].Sources.Union(ss, StringComparer.Ordinal).ToList() };
        rep.Items.AddRange(found.Values.OrderBy(f => f.Id, StringComparer.Ordinal));
        // 4. the writes: batches of 100 on the upload partition and on each source's member partition (a dry run only counts them)
        int ups = (rep.Items.Count + SourceTable.BatchSize - 1) / SourceTable.BatchSize;
        var perSource = rep.Items.SelectMany(i => i.Sources.Select(s => (Source: s, Item: i))).GroupBy(x => x.Source, StringComparer.Ordinal).ToList();
        rep.UploadBatches = ups; rep.MemberBatches = perSource.Sum(g => (g.Count() + SourceTable.BatchSize - 1) / SourceTable.BatchSize);
        if (dry) { rep.Writes = rep.UploadBatches + rep.MemberBatches; return rep; }
        for (int i = 0; i < rep.Items.Count; i += SourceTable.BatchSize)
        {
            var chunk = rep.Items.Skip(i).Take(SourceTable.BatchSize).Select(f => (f.Id, Unavailable.Props(f.Reason, f.From, f.At))).ToList();
            await table.BatchInsertOrMergeAsync(MediaTables.Upload, chunk, ct); rep.Writes++; await Pace();
        }
        foreach (var g in perSource)
            for (int i = 0; i < g.Count(); i += SourceTable.BatchSize)
            {
                var chunk = g.Skip(i).Take(SourceTable.BatchSize).Select(x => (x.Item.Id, Unavailable.Props(x.Item.Reason, x.Item.From, x.Item.At))).ToList();
                await table.BatchInsertOrMergeAsync(SourceTable.MemberPartition(g.Key), chunk, ct); rep.Writes++; await Pace();
            }
        return rep;
    }
}
