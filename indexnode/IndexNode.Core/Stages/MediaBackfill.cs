using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.177 "media backfill [--dry-run] [--limit N]": makes every upload row full from its video.json blob (every section as s_&lt;section&gt;, the flat fields, docRev).
/// One query of the upload partition, then for each row that is not full (<see cref="MediaRecords.IsFull"/>) one paced blob read; a full row is skipped (idempotent).
/// Sections over the property limit stay blob-only, named in inBlob. Rows only: blobs are never written or deleted. A dry run reads and counts, writes nothing.
/// </summary>
public static class MediaBackfill
{
    public sealed class Report
    {
        public int Rows, Full, NotFull, NoBlob, Unreadable, Planned, InBlobRows, Batches, BlobReads;
        public SortedDictionary<string, int> MissingSections = new(StringComparer.Ordinal), StaleSections = new(StringComparer.Ordinal), InBlobSections = new(StringComparer.Ordinal);
        public SortedDictionary<string, int> MissingSets = new(StringComparer.Ordinal), NoBlobShapes = new(StringComparer.Ordinal);
        public List<string> Examples = new(), NoBlobIds = new(), StaleIds = new();
        public long Bytes;
    }

    public static async Task<(Report Rep, List<(string Id, JsonObject Props)> Rows)> PlanAsync(IMediaTable table, IStore store, Paths paths, int? limit, Func<CancellationToken, Task>? pace, CancellationToken ct)
    {
        var rep = new Report(); var plan = new List<(string, JsonObject)>();
        var rows = (await table.QueryAsync($"PartitionKey eq '{MediaTables.Upload}'", null, ct)).OrderBy(r => r.RowKey, StringComparer.Ordinal).ToList();
        rep.Rows = rows.Count;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (MediaRecords.IsFull(row)) { rep.Full++; continue; }
            rep.NotFull++;
            if (limit is { } n && rep.BlobReads >= n) continue;
            if (pace != null) await pace(ct);
            VideoJson.Doc? blob; rep.BlobReads++;
            try { blob = await VideoJson.ReadBlobAsync(store, paths, row.RowKey, ct, fresh: true); }
            catch (InvalidDataException) { rep.Unreadable++; continue; }
            if (blob == null) { Bump(rep.NoBlobShapes, string.Join(',', row.Props.Select(k => k.Key).Where(k => k.StartsWith(MediaRecords.SectionPrefix)).OrderBy(k => k, StringComparer.Ordinal)) is { Length: > 0 } sh ? sh : "(no sections)"); rep.NoBlob++; if (rep.NoBlobIds.Count < 20) rep.NoBlobIds.Add(row.RowKey); continue; }
            var root = blob.Root;
            var names = root.Select(k => k.Key).Where(k => k is not ("v" or "id" or "rev")).ToList();
            var full = MediaRecords.Props(root, names);
            var missing = new List<string>(); var stale = new List<string>();
            foreach (var name in names)
            {
                var have = row.Props[MediaRecords.Prop(name)]; var want = full[MediaRecords.Prop(name)];
                if (want == null) continue;   // too big: blob-only (inBlob)
                if (have == null) { missing.Add(name); Bump(rep.MissingSections, name); }
                else if ((string?)have != (string?)want) { stale.Add(name); Bump(rep.StaleSections, name); }
            }
            if (stale.Count > 0) rep.StaleIds.Add($"{row.RowKey}:{string.Join(',', stale)}");
            // owner 2026-12-10: fill ONLY missing sections; a section the row has is kept (the table can be newer: the check service, refresh)
            var props = MediaRecords.Props(root, missing); props[MediaRecords.DocRev] = blob.Rev;
            if (full[MediaRecords.InBlob] is { } ib) { rep.InBlobRows++; props[MediaRecords.InBlob] = ib.DeepClone(); foreach (var s in ((string)ib!).Split(',')) Bump(rep.InBlobSections, s); }
            Bump(rep.MissingSets, missing.Count == 0 ? "(none: docRev only)" : string.Join(',', missing.OrderBy(x => x, StringComparer.Ordinal)));
            if (rep.Examples.Count < 10) rep.Examples.Add($"{row.RowKey}: row has [{string.Join(',', row.Props.Select(k => k.Key).Where(k => k.StartsWith(MediaRecords.SectionPrefix)))}], adds [{string.Join(',', missing)}], docRev {blob.Rev}");
            rep.Bytes += props.ToJsonString().Length;
            plan.Add((row.RowKey, props));
        }
        rep.Planned = plan.Count; rep.Batches = (plan.Count + MediaImport.BatchSize - 1) / MediaImport.BatchSize;
        return (rep, plan);
    }

    static void Bump(SortedDictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;

    public static string Text(Report r, bool dry)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{(dry ? "dry run, nothing written: " : "")}upload rows {r.Rows}: {r.Full} full (skipped), {r.NotFull} not full; {r.BlobReads} blob read(s)");
        sb.AppendLine($"  no blob {r.NoBlob}, unreadable blob {r.Unreadable}, rows to merge {r.Planned}, of which with a section left in the blob (inBlob) {r.InBlobRows}");
        sb.AppendLine("  sections missing from the row (rows):"); foreach (var kv in r.MissingSections.OrderByDescending(k => k.Value)) sb.AppendLine($"    s_{kv.Key}  {kv.Value}");
        sb.AppendLine("  sections present but different from the blob, kept as the table has it (rows):"); foreach (var kv in r.StaleSections.OrderByDescending(k => k.Value)) sb.AppendLine($"    s_{kv.Key}  {kv.Value}");
        sb.AppendLine("  sections too big, staying blob-only (rows):"); foreach (var kv in r.InBlobSections) sb.AppendLine($"    {kv.Key}  {kv.Value}");
        sb.AppendLine("  missing-section sets (rows):"); foreach (var kv in r.MissingSets.OrderByDescending(k => k.Value)) sb.AppendLine($"    {kv.Value,6}  {kv.Key}");
        sb.AppendLine($"  planned table ops: {r.Batches} batch(es) of up to {MediaImport.BatchSize} Insert-Or-Merge (about {r.Bytes / 1024} KB); blobs: 0 writes, 0 deletes");
        sb.AppendLine("  rows with no blob, by the sections the row has:"); foreach (var kv in r.NoBlobShapes.OrderByDescending(k => k.Value)) sb.AppendLine($"    {kv.Value,6}  {kv.Key}");
        if (r.NoBlobIds.Count > 0) sb.AppendLine("  rows with no blob (first 20): " + string.Join(' ', r.NoBlobIds));
        sb.AppendLine($"  rows with a section kept as the table has it ({r.StaleIds.Count}): " + string.Join(' ', r.StaleIds));
        sb.AppendLine("  examples:"); foreach (var e in r.Examples) sb.AppendLine("    " + e);
        return sb.ToString();
    }
}
