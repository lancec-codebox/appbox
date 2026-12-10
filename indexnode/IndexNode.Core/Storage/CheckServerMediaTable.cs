using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>A media table that only writes, and whose writes another process makes (the check server). <see cref="MediaTables.ForRead"/> never hands one to a reader.</summary>
public interface IWriteOnlyMediaTable : IMediaTable { }

/// <summary>
/// 2026-12-10 (owner: "they would just go to the check server"): the record writer of a node that holds NO table key (the runner downloaders: sample, download).
/// Every write becomes one POST /v1/records to the check server (bearer INDEXNODE_CHECK_TOKEN), which writes the row with its own table SAS.
/// An upload-row write is sent as sections (s_&lt;section&gt; decoded) + plain fields + docRev; the server rebuilds the section properties and their flat fields with
/// <see cref="MediaRecords.Props"/>, so the merge rules are the node's own. A stage mark (partition stage-&lt;name&gt;) is sent as fields. A batch is one call.
/// Reads are not served (the runner reads its blobs): GetAsync answers null, a query throws.
/// </summary>
public sealed class CheckServerMediaTable(HttpClient http, string url, string? token, string node, TimeSpan? timeout = null) : IWriteOnlyMediaTable
{
    public string Url => url.TrimEnd('/');
    public long Calls;

    /// <summary>The record of one row write: {partition?, id, sections?, fields?, docRev?}. The derived flat fields of a sent section are left out (the server derives them again).</summary>
    public static JsonObject ToRecord(string partition, string rowKey, JsonObject props)
    {
        var rec = new JsonObject { ["id"] = rowKey };
        if (partition != MediaTables.Upload) rec["partition"] = partition;
        var sections = new JsonObject(); var fields = new JsonObject(); var derived = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in props)
        {
            if (partition == MediaTables.Upload && kv.Key.StartsWith(MediaRecords.SectionPrefix, StringComparison.Ordinal) && kv.Key.Length > MediaRecords.SectionPrefix.Length
                && kv.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.StartsWith('{'))
            {
                var name = kv.Key[MediaRecords.SectionPrefix.Length..];
                try { if (JsonNode.Parse(s) is JsonObject o) { sections[name] = o; if (MediaRecords.FlatNames.TryGetValue(name, out var fn)) derived.UnionWith(fn); continue; } } catch (System.Text.Json.JsonException) { }
            }
        }
        foreach (var kv in props)
        {
            if (partition == MediaTables.Upload && kv.Key.StartsWith(MediaRecords.SectionPrefix, StringComparison.Ordinal) && sections.ContainsKey(kv.Key[MediaRecords.SectionPrefix.Length..])) continue;
            if (kv.Key == MediaRecords.DocRev) { rec["docRev"] = kv.Value?.DeepClone(); continue; }
            if (derived.Contains(kv.Key) || (kv.Key == "speechLanguage" && sections.ContainsKey("youtube"))) continue;
            fields[kv.Key] = kv.Value?.DeepClone();
        }
        if (sections.Count > 0) rec["sections"] = sections;
        if (fields.Count > 0) rec["fields"] = fields;
        return rec;
    }

    public Task MergeAsync(string p, string r, JsonObject props, CancellationToken ct) => SendAsync([ToRecord(p, r, props)], ct);
    public Task InsertOrMergeAsync(string p, string r, JsonObject props, CancellationToken ct) => SendAsync([ToRecord(p, r, props)], ct);
    public Task BatchInsertOrMergeAsync(string p, IReadOnlyList<(string RowKey, JsonObject Props)> rows, CancellationToken ct) => SendAsync(rows.Select(x => ToRecord(p, x.RowKey, x.Props)).ToList(), ct);
    public Task<TableRow?> GetAsync(string p, string r, IReadOnlyCollection<string>? select, CancellationToken ct) => Task.FromResult<TableRow?>(null);
    public Task<List<TableRow>> QueryAsync(string? filter, IReadOnlyCollection<string>? select, CancellationToken ct) => Task.FromResult(new List<TableRow>());

    /// <summary>One POST of the records (a retry sends the same body: every write is a merge, and an older docRev is skipped by the server, so a repeat changes nothing).</summary>
    async Task SendAsync(List<JsonObject> records, CancellationToken ct)
    {
        if (records.Count == 0) return;
        var body = new JsonObject { ["node"] = node, ["records"] = new JsonArray(records.Select(x => (JsonNode)x).ToArray()) }.ToJsonString();
        for (int attempt = 1; ; attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, Url + "/v1/records") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var res = await http.SendAsync(req, cts.Token); Interlocked.Increment(ref Calls);
                if (res.IsSuccessStatusCode) return;
                var text = Redact.Sas(await res.Content.ReadAsStringAsync(cts.Token)); if (text.Length > 200) text = text[..200];
                if ((int)res.StatusCode < 500 && res.StatusCode != HttpStatusCode.TooManyRequests || attempt >= 3) throw new IOException($"check server /v1/records: {(int)res.StatusCode} {text}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < 3) { }
            catch (HttpRequestException) when (attempt < 3) { }
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
        }
    }
}
