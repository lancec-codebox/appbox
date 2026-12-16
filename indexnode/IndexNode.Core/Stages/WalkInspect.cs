using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.156: what the walk's queueing of never-queued members would do, without doing it (`indexnode sources walk --dry-run`). 2026-12-16: the download service no longer queues members (a member with no subject IS waiting;
/// its subject is made at hand-out), so "wouldQueue" is what a hand-out would make subjects for, not a periodic queueing; this only reads the queues (in memory) and the source and member rows, and writes nothing to the store or the queue.
/// </summary>
public static class WalkInspect
{
    /// <summary>The members the walk queues for a source: not gone, not marked unavailable, in no queue; newest first. The service and the inspection share it.</summary>
    public static List<SourceTable.Known> ToQueue(IEnumerable<SourceTable.Known> members, Func<string, bool> known) =>
        members.Where(k => !k.Gone && !k.IsUnavailable).OrderByDescending(k => k.Pub ?? "", StringComparer.Ordinal).ThenBy(k => k.Id, StringComparer.Ordinal).Where(k => !known(k.Id)).ToList();

    public sealed record Row(string Id, string? Name, int Priority, int Members, int NeverQueued, int WouldQueue, int Gone, int Unavailable, SortedDictionary<string, int> UnavailableByReason, int WouldMarkUnavailable, SortedDictionary<string, int> WouldMarkByReason, int QueueAppends);
    public sealed class Report { public List<Row> Rows { get; } = []; public int Reads; public int QueueAppends => Rows.Sum(r => r.QueueAppends); }

    /// <param name="perAppend">Uploads per queue append (the service appends in chunks; ~300 sample adds fit one).</param>
    public static async Task<Report> RunAsync(JobQueue full, JobQueue processing, IMediaTable table, int minPriority, CancellationToken ct, int perAppend = 300)
    {
        var rep = new Report();
        var rows = await table.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", null, ct); rep.Reads++;
        var ordered = TableWalk.Order(rows.Select(r => TableWalk.SrcOf(r.RowKey, TableWalk.ConfigOf(r), r.Str("lastFullAt")))).Where(s => s.Priority >= minPriority).ToList();
        bool Known(string id) => full.Read(st => st.Get(id) != null) || processing.Read(pr => pr.Get(id) != null);
        foreach (var s in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var members = (await SourceTable.ReadMembersAsync(table, s.Id, ct)).Values.ToList(); rep.Reads++;
            var never = members.Where(k => !Known(k.Id)).ToList();
            var todo = ToQueue(members, Known);
            var unav = new SortedDictionary<string, int>(StringComparer.Ordinal); var mark = new SortedDictionary<string, int>(StringComparer.Ordinal); int wouldMark = 0;
            foreach (var k in members)
            {
                if (k.IsUnavailable) { var kind = Unavailable.Kind(k.UnavailableReason); unav[kind] = unav.GetValueOrDefault(kind) + 1; }
                else if (full.Read(st => Unavailable.QueueReason(st.Get(k.Id))) is { } qr) { var kind = Unavailable.Kind(qr); mark[kind] = mark.GetValueOrDefault(kind) + 1; wouldMark++; }   // known in the queue, not yet on the row
                else if (k.Gone) { mark["gone from listing"] = mark.GetValueOrDefault("gone from listing") + 1; wouldMark++; }
            }
            rep.Rows.Add(new Row(s.Id, s.Name, s.Priority, members.Count, never.Count, todo.Count, members.Count(k => k.Gone), unav.Values.Sum(), unav, wouldMark, mark, (todo.Count + perAppend - 1) / perAppend));
        }
        return rep;
    }

    /// <summary>The report as text lines, and (outLocal) a JSON file with the rows.</summary>
    public static List<string> Text(Report rep)
    {
        var l = new List<string> { "priority  members  neverQueued  wouldQueue  gone  unavailable  wouldMark  source" };
        foreach (var r in rep.Rows) l.Add($"{r.Priority,8}  {r.Members,7}  {r.NeverQueued,11}  {r.WouldQueue,10}  {r.Gone,4}  {r.Unavailable,11}  {r.WouldMarkUnavailable,9}  {r.Id} {r.Name}" + (r.Unavailable + r.WouldMarkUnavailable > 0 ? $"  [{Unavailable.Text(r.UnavailableByReason.Concat(r.WouldMarkByReason).GroupBy(k => k.Key).Select(g => KeyValuePair.Create(g.Key, g.Sum(x => x.Value))))}]" : ""));
        var all = rep.Rows.SelectMany(r => r.WouldMarkByReason).GroupBy(k => k.Key).Select(g => KeyValuePair.Create(g.Key, g.Sum(x => x.Value)));
        var had = rep.Rows.SelectMany(r => r.UnavailableByReason).GroupBy(k => k.Key).Select(g => KeyValuePair.Create(g.Key, g.Sum(x => x.Value)));
        l.Add($"{rep.Rows.Count} source(s): {rep.Rows.Sum(r => r.Members)} members, {rep.Rows.Sum(r => r.NeverQueued)} never queued, {rep.Rows.Sum(r => r.WouldQueue)} would be queued in {rep.QueueAppends} queue append(s); {rep.Rows.Count(r => r.WouldQueue > 0)} source(s) with something to queue");
        l.Add($"  already marked unavailable: {rep.Rows.Sum(r => r.Unavailable)}{(had.Any() ? " (" + Unavailable.Text(had) + ")" : "")}; would be marked: {rep.Rows.Sum(r => r.WouldMarkUnavailable)}{(all.Any() ? " (" + Unavailable.Text(all) + ")" : "")}");
        l.Add($"  store requests: {rep.Reads} table read(s) (1 source query + 1 member query per source), 0 writes (dry run)");
        return l;
    }

    public static JsonObject Json(Report rep) => new()
    {
        ["reads"] = rep.Reads, ["queueAppends"] = rep.QueueAppends,
        ["sources"] = new JsonArray(rep.Rows.Select(r => (JsonNode)new JsonObject
        {
            ["id"] = r.Id, ["name"] = r.Name, ["priority"] = r.Priority, ["members"] = r.Members, ["neverQueued"] = r.NeverQueued, ["wouldQueue"] = r.WouldQueue, ["gone"] = r.Gone,
            ["unavailable"] = r.Unavailable, ["unavailableByReason"] = Obj(r.UnavailableByReason), ["wouldMarkUnavailable"] = r.WouldMarkUnavailable, ["wouldMarkByReason"] = Obj(r.WouldMarkByReason),
        }).ToArray()),
    };
    static JsonObject Obj(SortedDictionary<string, int> d) { var o = new JsonObject(); foreach (var kv in d) o[kv.Key] = kv.Value; return o; }
}
