using System.Globalization;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// The reservation of a claimed item, ON ITS MEMBER ROW (media table, partition `member-&lt;sourceId&gt;`), in the field names of the D1 spec (dramahound-table workers/table/QUEUE.md, branch d1-table):
/// `resNode` (node/job id), `resRound` (informational), `resAt`, `resUntil` (ISO UTC, 7 digits). A reservation is a lease for the job's lifetime (until = now + the job's timeout, default 350 min): no heartbeat.
/// Taking one is a compare-and-swap (If-Match on the row's ETag): a 412 means another claimer took the row first, so it is skipped. A row whose `resUntil` is past is claimable again.
/// </summary>
public static class Reservations
{
    public const string Node = "resNode", Round = "resRound", At = "resAt", Until = "resUntil";
    public static readonly string[] Fields = [Node, Round, At, Until];
    public static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
    static bool TryTime(string? s, out DateTimeOffset t) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out t);

    /// <summary>The ETag of a row as Azure Table forms it from the row's Timestamp.</summary>
    public static string ETagOf(TableRow r) => "W/\"datetime'" + Uri.EscapeDataString(r.Timestamp ?? "") + "'\"";

    /// <summary>Held by a node right now (a node and an end in the future).</summary>
    public static bool Held(TableRow r, DateTimeOffset now) => !string.IsNullOrEmpty(r.Str(Node)) && TryTime(r.Str(Until), out var u) && u > now;

    static string Q(string s) => s.Replace("'", "''");

    /// <summary>The member rows of these video ids (one row per id and source), in id order of <paramref name="ids"/>; the first source's row when an id is a member of several.</summary>
    public static async Task<Dictionary<string, TableRow>> MembersAsync(IMediaTable t, IEnumerable<string> ids, CancellationToken ct)
    {
        var res = new Dictionary<string, TableRow>(StringComparer.Ordinal);
        foreach (var chunk in ids.Distinct().Chunk(15))
        {
            var f = "PartitionKey ge 'member-' and PartitionKey lt 'member.' and (" + string.Join(" or ", chunk.Select(id => $"RowKey eq '{Q(id)}'")) + ")";
            foreach (var r in (await t.QueryAsync(f, null, ct)).OrderBy(r => r.PartitionKey, StringComparer.Ordinal)) res.TryAdd(r.RowKey, r);
        }
        return res;
    }

    public sealed record Claimed(string Id, string Source);

    /// <summary>Reserves up to <paramref name="n"/> of the candidates (in order) for <paramref name="node"/> until now + ttl. Skips what is held, gone, unavailable, or lost to another claimer (412).</summary>
    public static async Task<List<Claimed>> ClaimAsync(IReservableTable t, IReadOnlyList<string> candidates, int n, string node, TimeSpan ttl, Func<DateTimeOffset> clock, string? round, CancellationToken ct)
    {
        var rows = await MembersAsync(t, candidates, ct); var got = new List<Claimed>();
        foreach (var id in candidates)
        {
            if (got.Count >= n) break;
            if (!rows.TryGetValue(id, out var row)) continue;
            var now = clock();
            if (Held(row, now) || !string.IsNullOrEmpty(row.Str("goneAt")) || !string.IsNullOrEmpty(row.Str("unavailableAt"))) continue;
            var props = new JsonObject { [Node] = node, [At] = Iso(now), [Until] = Iso(now + ttl) }; if (round != null) props[Round] = round;
            if (await t.MergeIfAsync(row.PartitionKey, row.RowKey, props, ETagOf(row), ct)) got.Add(new Claimed(id, row.PartitionKey["member-".Length..]));
        }
        return got;
    }

    /// <summary>Clears the reservation fields of these ids that <paramref name="node"/> holds (all of its own when ids is null). Returns how many were cleared. A row someone else took in between (412) is left to them.</summary>
    public static async Task<int> ReleaseAsync(IReservableTable t, string node, IReadOnlyList<string>? ids, CancellationToken ct)
    {
        IEnumerable<TableRow> rows;
        if (ids != null) rows = (await MembersAsync(t, ids, ct)).Values;
        else rows = await t.QueryAsync($"PartitionKey ge 'member-' and PartitionKey lt 'member.' and {Node} eq '{Q(node)}'", null, ct);
        int n = 0;
        foreach (var row in rows)
        {
            if (row.Str(Node) != node) continue;
            var keep = new JsonObject(); foreach (var kv in row.Props) if (!Fields.Contains(kv.Key)) keep[kv.Key] = kv.Value?.DeepClone();
            if (await t.ReplaceIfAsync(row.PartitionKey, row.RowKey, keep, ETagOf(row), ct)) n++;
        }
        return n;
    }
}
