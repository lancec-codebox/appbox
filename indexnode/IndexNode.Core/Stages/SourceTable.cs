using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.117: a source's members in the media table (docs/media-table.md). Partition <c>member-&lt;sourceId&gt;</c>, one row per video id; partition <c>source</c>, one row per source id.
/// The download service compares a refresh's full listing with the rows it reads here, writes only the changes (batches of 100) and then merges the source row once.
/// </summary>
public static class SourceTable
{
    public const string SourcePartition = "source";
    public static string MemberPartition(string sourceId) => "member-" + sourceId;
    /// <summary>A listing with fewer than this share of the previous trustworthy full listing (the source row's `listed`) is suspect (a failed or partial listing): nothing is marked missing from it.
    /// Not the members now present: members imported from members.json include videos long gone, so "present" can stay far above any real listing (root's review, 0.13.117).</summary>
    public const double ShortShare = 0.8;
    /// <summary>A member missing from this many full listings in a row is gone.</summary>
    public const int MissesToGo = 2;
    public const int BatchSize = 100;

    /// <summary>The properties of a member row (the registry test checks docs/media-table.md names each).</summary>
    public static readonly string[] MemberFields = ["firstSeen", "lastSeen", "misses", "goneAt", "title", "duration", "channelId", "pub", "pubSource"];
    /// <summary>The properties of a source row.</summary>
    /// <summary>0.13.134: the settings of a source on its row (every source has a row, listed or not): what the walk from the table orders and limits by. See TableWalk.ConfigOf.</summary>
    public static readonly string[] ConfigFields = ["priority", "url", "ytId", "tabs", "schedule", "trusted", "halted", "haltReason", "subscribers", "lookBack", "maxHeight"];
    public static readonly string[] SourceFields = ["kind", "name", "lastFullAt", "listed", "present", "added", "missed", "gone", "returned", "shortListing", "lastResult", .. ConfigFields];
    /// <summary>What a takedown adds to the upload row.</summary>
    public static readonly string[] UploadFields = ["goneAt", "goneFrom"];

    static string Q(string s) => s.Replace("'", "''");

    /// <summary>A member as the table holds it.</summary>
    public sealed record Known(string Id, string? FirstSeen, int Misses, string? GoneAt, string? Title, double? Duration, string? ChannelId, string? Pub, string? PubSource)
    {
        public bool Gone => !string.IsNullOrEmpty(GoneAt);
        public static Known Of(TableRow r) => new(r.RowKey, r.Str("firstSeen"), (int)(r.Num("misses") ?? 0), r.Str("goneAt"), r.Str("title"), r.Num("duration"), r.Str("channelId"), r.Str("pub"), r.Str("pubSource"));
    }

    /// <summary>One query of the member partition (pages of 1000 are the table client's).</summary>
    public static async Task<Dictionary<string, Known>> ReadMembersAsync(IMediaTable table, string sourceId, CancellationToken ct)
    {
        var rows = await table.QueryAsync($"PartitionKey eq '{Q(MemberPartition(sourceId))}'", MemberFields, ct);
        var res = new Dictionary<string, Known>(StringComparer.Ordinal);
        foreach (var r in rows) res[r.RowKey] = Known.Of(r);
        return res;
    }

    public sealed class Plan
    {
        public List<(string RowKey, JsonObject Props)> Changes { get; } = [];
        public List<string> New { get; } = [];
        public List<string> Returned { get; } = [];
        public List<string> Missed { get; } = [];
        public List<string> Gone { get; } = [];
        public int Listed, Present, GoneTotal; public bool Short, Full;
        public JsonObject Source { get; set; } = new();
    }

    /// <summary>
    /// Compares a listing with the members the table holds. New: not a member. Back: listed again after misses or goneAt (cleared). Missing (full, not short listings only): a first miss sets misses=1, a second in a row sets goneAt.
    /// Only rows that change are in <see cref="Plan.Changes"/>; lastSeen is written with another change or a reset, never on its own. <paramref name="at"/> is a storage server time.
    /// </summary>
    public static Plan Compute(IReadOnlyDictionary<string, Known> known, IReadOnlyList<ListedEntry> listed, bool full, string kind, string name, string at, int? previousListed = null)
    {
        var p = new Plan { Full = full };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = listed.Where(e => e.Id.Length > 0 && seen.Add(e.Id)).ToList();
        int presentBefore = known.Values.Count(k => !k.Gone);
        p.Listed = list.Count;
        p.Short = full && previousListed is int pl && pl > 0 && list.Count < ShortShare * pl;   // no previous full listing: nothing to judge by (a first miss only marks misses=1)
        foreach (var e in list)
        {
            if (!known.TryGetValue(e.Id, out var k))
            {
                p.New.Add(e.Id);
                var o = new JsonObject { ["firstSeen"] = at, ["lastSeen"] = at, ["misses"] = 0 };
                Meta(o, e, null);
                p.Changes.Add((e.Id, o));
                continue;
            }
            var props = new JsonObject();
            if (k.Gone || k.Misses > 0)
            {
                props["misses"] = 0; props["lastSeen"] = at;
                if (k.Gone) { props["goneAt"] = ""; p.Returned.Add(e.Id); }   // a merge cannot drop a property: the empty string is "not gone"
            }
            Meta(props, e, k);
            if (props.Count > 0) p.Changes.Add((e.Id, props));
        }
        int newlyGone = 0;
        if (full && !p.Short)
            foreach (var k in known.Values.OrderBy(x => x.Id, StringComparer.Ordinal))
            {
                if (k.Gone || seen.Contains(k.Id)) continue;
                if (k.Misses + 1 >= MissesToGo) { p.Changes.Add((k.Id, new JsonObject { ["misses"] = Math.Max(1, k.Misses), ["goneAt"] = at })); p.Gone.Add(k.Id); newlyGone++; }
                else { p.Changes.Add((k.Id, new JsonObject { ["misses"] = k.Misses + 1 })); p.Missed.Add(k.Id); }
            }
        p.Present = presentBefore + p.New.Count + p.Returned.Count - newlyGone;
        p.GoneTotal = known.Values.Count(k => k.Gone) - p.Returned.Count + newlyGone;
        var s = new JsonObject { ["kind"] = kind, ["name"] = name };
        if (full)
        {
            s["lastFullAt"] = at; if (!p.Short) s["listed"] = p.Listed;   // a short listing keeps the last trustworthy count
            s["present"] = p.Present; s["added"] = p.New.Count; s["missed"] = p.Missed.Count; s["gone"] = p.GoneTotal; s["returned"] = p.Returned.Count; s["shortListing"] = p.Short;
            s["lastResult"] = p.Short ? $"short listing ({p.Listed} vs {previousListed} at the last full listing): nothing marked missing; {p.New.Count} new, {p.Returned.Count} back"
                : $"{p.Listed} listed: {p.New.Count} new, {p.Missed.Count} missed, {p.Gone.Count} gone, {p.Returned.Count} back";
        }
        else s["lastResult"] = $"older node (new videos only): {p.New.Count} new; nothing marked missing";
        p.Source = s;
        return p;
    }

    static void Meta(JsonObject o, ListedEntry e, Known? k)
    {
        if (e.Title != null && e.Title != k?.Title) o["title"] = e.Title;
        if (e.Duration != null && e.Duration != k?.Duration) o["duration"] = e.Duration.Value;
        if (e.ChannelId != null && e.ChannelId != k?.ChannelId) o["channelId"] = e.ChannelId;
        if (e.Pub != null && (k == null || (k.Pub == null && e.PubSource != PubTime.Estimate) || (e.PubSource == PubTime.Listing && k.PubSource != PubTime.Listing)))
        { o["pub"] = e.Pub; if (e.PubSource != null) o["pubSource"] = e.PubSource; }
    }

    /// <summary>Writes the plan: the changed member rows in batches of 100 (one partition), then the source row (one merge). Returns the table requests made (batches + 1).</summary>
    public static async Task<int> ApplyAsync(IMediaTable table, string sourceId, Plan plan, CancellationToken ct)
    {
        int ops = 0;
        for (int i = 0; i < plan.Changes.Count; i += BatchSize)
        {
            await table.BatchInsertOrMergeAsync(MemberPartition(sourceId), plan.Changes.GetRange(i, Math.Min(BatchSize, plan.Changes.Count - i)), ct); ops++;
        }
        await table.MergeAsync(SourcePartition, sourceId, plan.Source, ct); ops++;
        return ops;
    }

    /// <summary>A channel takedown: the upload row of a video gone from its uploader's channel gets goneAt and goneFrom (only when the row exists: a merge would otherwise create it); a video back clears them.</summary>
    public static async Task<int> MarkUploadsAsync(IMediaTable table, string sourceId, IEnumerable<string> gone, IEnumerable<string> returned, string at, CancellationToken ct)
    {
        int n = 0;
        foreach (var id in gone)
            if (await table.GetAsync(MediaTables.Upload, id, ["goneAt"], ct) != null) { await table.MergeAsync(MediaTables.Upload, id, new JsonObject { ["goneAt"] = at, ["goneFrom"] = sourceId }, ct); n++; }
        foreach (var id in returned)
            if (await table.GetAsync(MediaTables.Upload, id, ["goneAt", "goneFrom"], ct) is { } r && r.Str("goneFrom") == sourceId && !string.IsNullOrEmpty(r.Str("goneAt")))
            { await table.MergeAsync(MediaTables.Upload, id, new JsonObject { ["goneAt"] = "", ["goneFrom"] = "" }, ct); n++; }
        return n;
    }

    public sealed record ImportReport(int Sources, int Members, int MemberBatches, int SourceRows, int Operations, int SkippedSourceCounts);

    /// <summary>
    /// 0.13.117 (one-off): every sources/&lt;id&gt;/members.json becomes member-&lt;id&gt; rows (firstSeen and the listing's metadata; no misses, no goneAt) and a source row. Each file is read once;
    /// the rows go in batches of 100 as insert-or-merge of the fields the import owns, so a second run changes nothing. A source row a full listing has already written keeps its counts.
    /// </summary>
    public static async Task<ImportReport> ImportAsync(IStore store, Paths paths, IMediaTable table, bool dry, CancellationToken ct, int perMinute = 0)
    {
        // --per-minute N (root, 0.13.117): a pause after every request so a run stays under a box's storage limit (200/min); 0 = no pause
        var gap = perMinute > 0 ? TimeSpan.FromMinutes(1.0 / perMinute) : TimeSpan.Zero;
        async Task Pace() { if (gap > TimeSpan.Zero) await Task.Delay(gap, ct); }
        var files = (await store.ListAsync(paths.Prefix + "sources/", false, false, ct)).Select(b => b.Name).Where(n => n.EndsWith("/members.json", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var have = (await table.QueryAsync($"PartitionKey eq '{SourcePartition}'", ["lastFullAt"], ct)).Where(r => !string.IsNullOrEmpty(r.Str("lastFullAt"))).Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
        int ops = 1, members = 0, batches = 0, skipped = 0, sources = 0;
        var srcRows = new List<(string, JsonObject)>();
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            var got = await store.GetAsync(f, ct); await Pace();
            if (got is not { } c || JsonNode.Parse(c.Data) is not JsonObject doc) continue;
            var sid = f[(paths.Prefix + "sources/").Length..^"/members.json".Length];
            var list = (doc["members"]?.Deserialize<List<SourceMember>>(Protocol.Json) ?? []).GroupBy(m => m.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
            var rows = list.Select(m =>
            {
                var o = new JsonObject();
                if (m.FirstSeen != null) o["firstSeen"] = m.FirstSeen;
                if (m.Title != null) o["title"] = m.Title;
                if (m.Duration != null) o["duration"] = m.Duration.Value;
                if (m.ChannelId != null) o["channelId"] = m.ChannelId;
                if (m.Pub != null) { o["pub"] = m.Pub; if (m.PubSource != null) o["pubSource"] = m.PubSource; }
                return (m.Id, (JsonObject)o);
            }).ToList();
            for (int i = 0; i < rows.Count; i += BatchSize)
            {
                if (!dry) { await table.BatchInsertOrMergeAsync(MemberPartition(sid), rows.GetRange(i, Math.Min(BatchSize, rows.Count - i)), ct); await Pace(); }
                batches++; ops++;
            }
            var s = new JsonObject();
            if (doc["kind"]?.GetValue<string>() is { } k) s["kind"] = k;
            if (doc["name"]?.GetValue<string>() is { } nm) s["name"] = nm;
            if (have.Contains(sid)) skipped++; else { s["present"] = list.Count; s["lastResult"] = $"imported {list.Count} members from members.json"; }
            srcRows.Add((sid, s)); members += list.Count; sources++;
        }
        int sb = 0;
        for (int i = 0; i < srcRows.Count; i += BatchSize)
        {
            if (!dry) await table.BatchInsertOrMergeAsync(SourcePartition, srcRows.GetRange(i, Math.Min(BatchSize, srcRows.Count - i)), ct);
            sb++; ops++;
        }
        return new ImportReport(sources, members, batches, srcRows.Count, ops, skipped);
    }

    /// <summary>Time-ordered pub estimates of a source's members from the table: its own time, else its firstSeen as an estimate; newest first.</summary>
    public static Dictionary<string, (string Pub, string Source)> PubEstimates(IReadOnlyDictionary<string, Known> members)
    {
        var list = members.Values.OrderByDescending(m => m.Pub ?? m.FirstSeen ?? "", StringComparer.Ordinal).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
        var filled = PubTime.Fill(list.Select(x => x.Pub != null ? (x.Pub, x.PubSource ?? PubTime.Listing) : x.FirstSeen != null ? (x.FirstSeen, PubTime.Estimate) : ((string?)null, (string?)null)).ToList(), DateTimeOffset.UtcNow);
        return list.Select((x, i) => (x.Id, filled[i])).ToDictionary(x => x.Id, x => x.Item2, StringComparer.Ordinal);
    }
}
