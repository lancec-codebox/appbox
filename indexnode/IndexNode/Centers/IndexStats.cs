using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.177 (owner 2026-12-09: "how many uploads are in the respective indexes on the status page of the mobile app ... how many have been described"): index/stats.json, written by the
/// search-index and actors-index jobs right after they publish (never on a timer). The phone reads this one blob. Every number says where it comes from:
/// search: index/search/head.yaml (version, builtAt, uploads; 0.13.177 heads carry them); actors: index/actors/head.json (version, builtAt, uploads, actors);
/// fresh: the queue's memory (uploads whose centers finished after the search index's builtAt); described / dupAt: ONE query of the media table (upload rows with an entry or a dupAt, two fields selected),
/// described dramas: drama rows with a describedUpload come from the same pass only when the table is attached; nothing lists blobs.
/// </summary>
public static class IndexStats
{
    public static string File(Paths p) => p.Prefix + "stats.json";

    public static async Task WriteAsync(IStore store, Paths paths, JobQueue? queue, CancellationToken ct)
    {
        try
        {
            var o = new JsonObject { ["v"] = 1, ["at"] = Protocol.NowUtc() };
            DateTimeOffset? searchBuilt = null;
            if (await store.GetAsync(SearchData.HeadName(paths), ct) is { } sh)
            {
                var y = Encoding.UTF8.GetString(sh.Data); searchBuilt = SearchData.ParseBuiltAt(y);
                o["search"] = new JsonObject { ["version"] = SearchData.ParseHead(sh.Data), ["builtAt"] = searchBuilt is { } sb ? Protocol.Utc(sb) : null, ["uploads"] = HeadInt(y, "uploads"), ["from"] = "index/search/head.yaml" };
            }
            if (await store.GetAsync(ActorsData.HeadFile(paths), ct) is { } ah && JsonNode.Parse(ah.Data) is JsonObject a)
                o["actors"] = new JsonObject { ["version"] = (int?)a["version"], ["builtAt"] = (string?)a["builtAt"], ["uploads"] = (int?)a["uploads"], ["actors"] = (int?)a["actors"], ["from"] = "index/actors/head.json" };
            if (queue != null && searchBuilt is { } cut)
            {
                var c = Protocol.Utc(cut);
                o["fresh"] = new JsonObject { ["uploads"] = queue.Read(st => st.Subjects.Values.Count(s => s.CentersAt != null && string.CompareOrdinal(s.CentersAt, c) > 0)), ["from"] = "queue: centers finished after the search index's builtAt" };
            }
            if (MediaTables.For(store) is { } t)   // the table itself, not the media-table-read switch: one query per publish, counts only
            {
                var rows = await t.QueryAsync($"PartitionKey eq '{MediaTables.Upload}' and (entryVersion ge 1 or {MediaRecords.DupAt} ne '')", ["entryVersion", MediaRecords.DupAt], ct);
                var dup = new JsonObject(); foreach (var k in new[] { MediaRecords.Sample, MediaRecords.Preprocess, MediaRecords.Group }) dup[k] = rows.Count(r => r.Str(MediaRecords.DupAt) == k);
                o["described"] = new JsonObject { ["uploads"] = rows.Count(r => r.Num("entryVersion") >= 1), ["from"] = "media table: upload rows with entryVersion >= 1 (one query)" };
                o["dupAt"] = dup; dup["from"] = "media table: upload rows by dupAt (same query)";
            }
            await store.PutAsync(File(paths), Encoding.UTF8.GetBytes(o.ToJsonString()), null, null, false, ct, "application/json");
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info("index stats: not written (" + Redact.Sas(e.Message) + ")"); }   // never fails the publish
    }

    static int? HeadInt(string yaml, string key) { foreach (var l in yaml.Split('\n')) if (l.StartsWith(key + ":") && int.TryParse(l[(key.Length + 1)..].Trim(), out var n)) return n; return null; }
}
