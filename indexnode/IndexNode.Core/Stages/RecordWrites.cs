using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 2026-12-10 (owner): the check server's side of POST /v1/records: the record writes of nodes that hold no table key, applied with the server's own table.
/// A record is {partition?, id, sections?, fields?, docRev?}. partition: "upload" (default) or a stage partition (stage-&lt;name&gt;); nothing else.
/// Upload sections become their s_&lt;section&gt; properties and flat fields through <see cref="MediaRecords.Props"/> (the node's own merge rules); fields are merged as given.
/// Idempotent: every write is an Insert Or Merge (a repeat writes the same values), and a record with a docRev older than the row's is skipped (a late retry never rolls a row back).
/// </summary>
public static class RecordWrites
{
    public const int MaxRecords = 100;
    public sealed record Result(int Written, int Skipped, int Reads, int Writes);
    static readonly System.Text.RegularExpressions.Regex IdRx = new("^[A-Za-z0-9_-]{1,64}$"), PartRx = new("^stage-[a-z0-9-]{1,40}$"), PropRx = new("^[A-Za-z_][A-Za-z0-9_]{0,120}(@odata\\.type)?$");

    public static JsonObject Props(JsonObject rec, out string partition, out string id, out long? docRev)
    {
        id = (string?)rec["id"] ?? throw new ArgumentException("a record has no id");
        if (!IdRx.IsMatch(id)) throw new ArgumentException($"record id '{id}' is not an upload id");
        partition = (string?)rec["partition"] ?? MediaTables.Upload;
        if (partition != MediaTables.Upload && !PartRx.IsMatch(partition)) throw new ArgumentException($"partition '{partition}': only upload and stage-<name>");
        docRev = rec["docRev"] is JsonValue dv && dv.TryGetValue<long>(out var d) ? d : rec["docRev"] is JsonValue dd && dd.TryGetValue<double>(out var df) ? (long)df : null;
        JsonObject props;
        if (rec["sections"] is JsonObject secs && secs.Count > 0)
        {
            if (partition != MediaTables.Upload) throw new ArgumentException("sections go to the upload partition only");
            var doc = new JsonObject(); foreach (var kv in secs) doc[kv.Key] = kv.Value?.DeepClone();
            props = MediaRecords.Props(doc, secs.Select(x => x.Key).ToList());
        }
        else props = new JsonObject();
        if (rec["fields"] is JsonObject f) foreach (var kv in f) { if (!PropRx.IsMatch(kv.Key) || kv.Key.StartsWith(MediaRecords.SectionPrefix, StringComparison.Ordinal) || kv.Key is "PartitionKey" or "RowKey" or "Timestamp" or MediaRecords.DocRev) throw new ArgumentException($"field '{kv.Key}' is not allowed"); props[kv.Key] = kv.Value?.DeepClone(); }
        if (docRev is { } r) { if (partition != MediaTables.Upload) throw new ArgumentException("docRev goes with an upload record"); props[MediaRecords.DocRev] = r; }
        if (props.Count == 0) throw new ArgumentException($"record {id}: nothing to write");
        return props;
    }

    /// <summary>Checks every record first (a bad one refuses the whole call, nothing written), then writes them in order.</summary>
    public static async Task<Result> ApplyAsync(IMediaTable table, JsonArray records, CancellationToken ct)
    {
        if (records.Count == 0) throw new ArgumentException("no records");
        if (records.Count > MaxRecords) throw new ArgumentException($"at most {MaxRecords} records per call");
        var plan = records.Select(x => x as JsonObject ?? throw new ArgumentException("a record is not an object")).Select(x => { var p = Props(x, out var part, out var id, out var rev); return (part, id, rev, p); }).ToList();
        int written = 0, skipped = 0, reads = 0, writes = 0;
        foreach (var (part, id, rev, p) in plan)
        {
            if (rev is { } want)
            {   // a docRev write is the whole document; an older one than the row has is a late retry: skip it (1 point read)
                var row = await table.GetAsync(part, id, [MediaRecords.DocRev], ct); reads++;
                if (row?.Num(MediaRecords.DocRev) is { } have && have > want) { skipped++; continue; }
            }
            await table.InsertOrMergeAsync(part, id, p, ct); writes++; written++;
        }
        return new Result(written, skipped, reads, writes);
    }
}
