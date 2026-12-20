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
    public static readonly string[] MemberFields = ["firstSeen", "lastSeen", "misses", "goneAt", "title", "duration", "channelId", "pub", "pubSource", "unavailableAt", "unavailableReason", "unavailableFrom", "availableAgainAt"];
    /// <summary>The properties of a source row.</summary>
    /// <summary>0.13.134: the settings of a source on its row (every source has a row, listed or not): what the walk from the table orders and limits by. See TableWalk.ConfigOf.</summary>
    public static readonly string[] ConfigFields = ["priority", "url", "ytId", "tabs", "schedule", "trusted", "halted", "haltReason", "subscribers", "lookBack", "maxHeight", "verdict", "verdictAt", "verdictReason", "verdictModel", "verdictSample", "verdictCap", "verdictBy", "verdictAiHeld", "verdictAiProbed"];
    public static readonly string[] SourceFields = ["kind", "name", "lastFullAt", "listed", "present", "unavailable", "cWaiting", "cUnknown", "cShort", "countsAt", "added", "missed", "gone", "returned", "shortListing", "lastResult", .. ConfigFields];
    /// <summary>What a takedown adds to the upload row.</summary>
    public static readonly string[] UploadFields = ["goneAt", "goneFrom", "unavailableAt", "unavailableReason", "unavailableFrom", "availableAgainAt"];

    static string Q(string s) => s.Replace("'", "''");

    /// <summary>A member as the table holds it.</summary>
    public sealed record Known(string Id, string? FirstSeen, int Misses, string? GoneAt, string? Title, double? Duration, string? ChannelId, string? Pub, string? PubSource, string? UnavailableAt = null, string? UnavailableReason = null, string? UnavailableFrom = null)
    {
        public bool IsUnavailable => !string.IsNullOrEmpty(UnavailableAt);
        public bool Gone => !string.IsNullOrEmpty(GoneAt);
        public static Known Of(TableRow r) => new(r.RowKey, r.Str("firstSeen"), (int)(r.Num("misses") ?? 0), r.Str("goneAt"), r.Str("title"), r.Num("duration"), r.Str("channelId"), r.Str("pub"), r.Str("pubSource"), r.Str("unavailableAt"), r.Str("unavailableReason"), r.Str("unavailableFrom"));
    }

    /// <summary>One query of the member partition (pages of 1000 are the table client's).</summary>
    public static async Task<Dictionary<string, Known>> ReadMembersAsync(IMediaTable table, string sourceId, CancellationToken ct)
    {
        var rows = await table.QueryAsync($"PartitionKey eq '{Q(MemberPartition(sourceId))}'", MemberFields, ct);
        var res = new Dictionary<string, Known>(StringComparer.Ordinal);
        foreach (var r in rows) res[r.RowKey] = Known.Of(r);
        return res;
    }

    /// <summary>The members as the table will hold them once <paramref name="plan"/>'s changes are written (what a tally of the source counts, without reading the table again).</summary>
    public static List<Known> After(IReadOnlyDictionary<string, Known> known, Plan plan)
    {
        var res = new Dictionary<string, Known>(known, StringComparer.Ordinal);
        foreach (var (id, p) in plan.Changes)
        {
            var k = res.GetValueOrDefault(id) ?? new Known(id, null, 0, null, null, null, null, null, null);
            string? S(string n, string? cur) => p.ContainsKey(n) ? p[n]?.ToString() : cur;
            res[id] = k with { Misses = p["misses"] is { } m ? (int)m : k.Misses, GoneAt = S("goneAt", k.GoneAt), Title = S("title", k.Title), Duration = p["duration"] is { } d ? (double)d : k.Duration,
                UnavailableAt = S("unavailableAt", k.UnavailableAt), UnavailableReason = S("unavailableReason", k.UnavailableReason), UnavailableFrom = S("unavailableFrom", k.UnavailableFrom) };
        }
        return res.Values.ToList();
    }

    public sealed class Plan
    {
        public List<(string RowKey, JsonObject Props)> Changes { get; } = [];
        public List<string> New { get; } = [];
        public List<string> Returned { get; } = [];
        public List<string> Missed { get; } = [];
        public List<string> Gone { get; } = [];
        /// <summary>0.13.156: members the listing itself shows unavailable (its availability), with the reason; and members found available again (their unavailable marks cleared).</summary>
        public List<(string Id, string Reason)> Unavailable { get; } = [];
        public List<string> BackAvailable { get; } = [];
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
                if (Dead(e, out var nr)) { foreach (var kv in Unavailable.Props(nr, Unavailable.FromListing, at)) o[kv.Key] = kv.Value?.DeepClone(); p.Unavailable.Add((e.Id, nr)); }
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
            if (Dead(e, out var dr)) { if (!k.IsUnavailable) { foreach (var kv in Unavailable.Props(dr, Unavailable.FromListing, at)) props[kv.Key] = kv.Value?.DeepClone(); p.Unavailable.Add((e.Id, dr)); } }
            else if (k.IsUnavailable && (IsPositive(e) || k.UnavailableFrom is Unavailable.FromListing or Unavailable.FromGone))
            { foreach (var kv in Unavailable.Cleared(at)) props[kv.Key] = kv.Value?.DeepClone(); p.BackAvailable.Add(e.Id); }
            if (props.Count > 0) p.Changes.Add((e.Id, props));
        }
        int newlyGone = 0;
        if (full && !p.Short)
            foreach (var k in known.Values.OrderBy(x => x.Id, StringComparer.Ordinal))
            {
                if (k.Gone || seen.Contains(k.Id)) continue;
                if (k.Misses + 1 >= MissesToGo) { p.Changes.Add((k.Id, new JsonObject { ["misses"] = Math.Max(1, k.Misses), ["goneAt"] = at }.WithAll(k.IsUnavailable ? null : Unavailable.Props("missing from two full listings in a row", Unavailable.FromGone, at)))); p.Gone.Add(k.Id); newlyGone++; }
                else { p.Changes.Add((k.Id, new JsonObject { ["misses"] = k.Misses + 1 })); p.Missed.Add(k.Id); }
            }
        p.Present = presentBefore + p.New.Count + p.Returned.Count - newlyGone;
        p.GoneTotal = known.Values.Count(k => k.Gone) - p.Returned.Count + newlyGone;
        // 2026-12-16: members of this source that are marked unavailable and not gone, after this plan (the count estimate subtracts it from "present"; as fresh as this listing)
        var goneNow = new HashSet<string>(p.Gone, StringComparer.Ordinal); var back = new HashSet<string>(p.BackAvailable, StringComparer.Ordinal);
        int unavailNow = known.Values.Count(k => !goneNow.Contains(k.Id) && (!k.Gone || p.Returned.Contains(k.Id)) && k.IsUnavailable && !back.Contains(k.Id)) + p.Unavailable.Count(x => !goneNow.Contains(x.Id));
        var s = new JsonObject { ["kind"] = kind, ["name"] = name };
        if (full)
        {
            s["lastFullAt"] = at; if (!p.Short) s["listed"] = p.Listed;   // a short listing keeps the last trustworthy count
            s["present"] = p.Present; s["unavailable"] = unavailNow; s["added"] = p.New.Count; s["missed"] = p.Missed.Count; s["gone"] = p.GoneTotal; s["returned"] = p.Returned.Count; s["shortListing"] = p.Short;
            s["lastResult"] = p.Short ? $"short listing ({p.Listed} vs {previousListed} at the last full listing): nothing marked missing; {p.New.Count} new, {p.Returned.Count} back"
                : $"{p.Listed} listed: {p.New.Count} new, {p.Missed.Count} missed, {p.Gone.Count} gone, {p.Returned.Count} back";
        }
        else s["lastResult"] = $"older node (new videos only): {p.New.Count} new; nothing marked missing";
        p.Source = s;
        return p;
    }

    static readonly string[] DeadAvailability = ["private", "deleted", "unavailable"], DeadTitles = ["[Private video]", "[Deleted video]"];
    /// <summary>The listing shows the video dead (the classifier's rule): private, deleted or unavailable by its availability, or a placeholder title with no duration.</summary>
    public static bool Dead(ListedEntry e, out string reason)
    {
        reason = "";
        if (e.Availability != null && DeadAvailability.Contains(e.Availability.Trim().ToLowerInvariant())) { reason = "listed as " + e.Availability.Trim().ToLowerInvariant(); return true; }
        if (e.Duration == null && e.Title != null && DeadTitles.Contains(e.Title.Trim(), StringComparer.OrdinalIgnoreCase)) { reason = "listed as " + e.Title; return true; }
        return false;
    }
    /// <summary>The listing says the video is there (a public, unlisted or other live availability): it clears a mark of any origin.</summary>
    static bool IsPositive(ListedEntry e) => e.Availability is { Length: > 0 } a && !DeadAvailability.Contains(a.Trim().ToLowerInvariant());
    static JsonObject WithAll(this JsonObject o, JsonObject? more) { if (more != null) foreach (var kv in more) o[kv.Key] = kv.Value?.DeepClone(); return o; }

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

    /// <summary>0.13.156: stamps unavailable ids on their upload rows and on the member rows of every source that lists them (batches of 100 per partition). Returns the table requests made.
    /// <paramref name="sourcesOf"/> gives the sources whose member rows get the mark (the member row is created if it is not there: a merge of the marks only).</summary>
    public static async Task<int> MarkUnavailableAsync(IMediaTable table, IReadOnlyList<(string Id, string Reason, string From, IReadOnlyCollection<string> Sources)> items, string at, CancellationToken ct, Func<Task>? pace = null)
    {
        int ops = 0;
        var up = items.Select(x => (x.Id, Unavailable.Props(x.Reason, x.From, at))).ToList();
        for (int i = 0; i < up.Count; i += BatchSize) { await table.BatchInsertOrMergeAsync(MediaTables.Upload, up.GetRange(i, Math.Min(BatchSize, up.Count - i)), ct); ops++; if (pace != null) await pace(); }
        foreach (var g in items.SelectMany(x => x.Sources.Select(s => (Source: s, x.Id, x.Reason, x.From))).GroupBy(x => x.Source, StringComparer.Ordinal))
        {
            var rows = g.Select(x => (x.Id, Unavailable.Props(x.Reason, x.From, at))).ToList();
            for (int i = 0; i < rows.Count; i += BatchSize) { await table.BatchInsertOrMergeAsync(MemberPartition(g.Key), rows.GetRange(i, Math.Min(BatchSize, rows.Count - i)), ct); ops++; if (pace != null) await pace(); }
        }
        return ops;
    }

    /// <summary>Ids per member query: the filter is part of the URL (each id adds ~25 characters).</summary>
    public const int IdsPerMemberQuery = 40;

    /// <summary>0.13.156: the sources whose member rows list each id (older queue subjects record no Sources). One query over the member partitions per <see cref="IdsPerMemberQuery"/> ids; returns the sources and the queries made.</summary>
    public static async Task<(Dictionary<string, List<string>> Sources, int Queries)> MemberSourcesAsync(IMediaTable table, IEnumerable<string> ids, CancellationToken ct, Func<Task>? pace = null)
    {
        var res = new Dictionary<string, List<string>>(StringComparer.Ordinal); int q = 0;
        foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Chunk(IdsPerMemberQuery))
        {
            var f = "PartitionKey ge 'member-' and PartitionKey lt 'member.' and (" + string.Join(" or ", chunk.Select(id => $"RowKey eq '{Q(id)}'")) + ")";
            foreach (var r in await table.QueryAsync(f, ["firstSeen"], ct))
                (res.TryGetValue(r.RowKey, out var l) ? l : res[r.RowKey] = []).Add(r.PartitionKey["member-".Length..]);
            q++; if (pace != null) await pace();
        }
        return (res, q);
    }

    /// <summary>The marks cleared on the upload rows and the member rows of the sources (an upload seen available again).</summary>
    public static async Task<int> ClearUnavailableAsync(IMediaTable table, IReadOnlyList<(string Id, IReadOnlyCollection<string> Sources)> items, string at, CancellationToken ct)
    {
        int ops = 0;
        var up = items.Select(x => (x.Id, Unavailable.Cleared(at))).ToList();
        for (int i = 0; i < up.Count; i += BatchSize) { await table.BatchInsertOrMergeAsync(MediaTables.Upload, up.GetRange(i, Math.Min(BatchSize, up.Count - i)), ct); ops++; }
        foreach (var g in items.SelectMany(x => x.Sources.Select(s => (Source: s, x.Id))).GroupBy(x => x.Source, StringComparer.Ordinal))
        {
            var rows = g.Select(x => (x.Id, Unavailable.Cleared(at))).ToList();
            for (int i = 0; i < rows.Count; i += BatchSize) { await table.BatchInsertOrMergeAsync(MemberPartition(g.Key), rows.GetRange(i, Math.Min(BatchSize, rows.Count - i)), ct); ops++; }
        }
        return ops;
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
