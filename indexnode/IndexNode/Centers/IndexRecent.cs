using System.Globalization;

namespace IndexNode;

/// <summary>One upload that entered the search index (<see cref="IndexRecent.Build"/>). Orientation is not recorded anywhere yet (a pending decision): its slot is in the shape and stays null.</summary>
public sealed record RecentRow(string Id, string? EnteredAt, int IndexVersion, bool VersionExact, string? Title, string? SourceId, string? SourceName, int? SourcePriority, string? SourceKind, string? Channel,
    double? DurationSeconds, string? Published, bool NewDrama, string? GroupId, double? AiScore, bool AiHeld, string? Orientation = null);

/// <summary>The rows of one source (<see cref="IndexRecent.BySource"/>): how many entered, and how many of them are new dramas or further copies.</summary>
public sealed record RecentSource(string? SourceId, string? Name, int? Priority, string? Kind, bool Halted, int Count, int NewDramas, int Copies, string? NewestAt, string? SampleTitle);

/// <summary>
/// 2026-12-16 (owner, 2026-12-15: "what things are entering the index over time ... just to see what is going in"): the newest uploads of the published search catalog
/// (index/search/v&lt;N&gt;/catalog.json.gz, state "processed"), newest first. The catalog itself carries no time, so "when it entered" is the group step's <c>processedAt</c> of the upload
/// (index/groups/v&lt;N&gt;.json, one read per index version); an upload with none sorts last. Which source it came from and its publish date come from the queues in memory (a job records its source); nothing is read per upload.
/// A "new drama" is the first member of its group by processedAt; later members are further copies of a drama already indexed.
/// </summary>
public static class IndexRecent
{
    public sealed record Src(string Id, string? Name, int Priority, string? Kind, bool Halted);

    /// <param name="srcOf">The queues' record of an upload: its source id (null when none) and publish time.</param>
    /// <param name="srcInfo">A source by id (name, priority, kind, halted); null when unknown.</param>
    /// <param name="seenIn">The index version the server first saw an upload in (null: unknown; the catalog's version is used and the version is not exact).</param>
    public static List<RecentRow> Build(Catalog cat, GroupSet? groups, Func<string, (string? Source, string? Pub)>? srcOf, Func<string, Src?>? srcInfo, string? since = null, int top = 0, Func<string, int?>? seenIn = null)
    {
        var at = new Dictionary<string, string?>(StringComparer.Ordinal); var first = new Dictionary<string, string>(StringComparer.Ordinal);
        if (groups != null)
            foreach (var g in groups.Groups)
            {
                var ms = g.Members.OrderBy(m => m.ProcessedAt ?? "\uffff", StringComparer.Ordinal).ThenBy(m => m.Upload, StringComparer.Ordinal).ToList();
                foreach (var m in g.Members) at[m.Upload] = m.ProcessedAt;
                if (ms.Count > 0) first[g.Id] = ms[0].Upload;
            }
        var rows = new List<RecentRow>();
        foreach (var u in cat.Uploads)
        {
            if (u.State != Catalog.Processed) continue;
            at.TryGetValue(u.Id, out var entered);
            if (since != null && (entered == null || string.CompareOrdinal(entered, since) < 0)) continue;
            var (sid, pub) = srcOf?.Invoke(u.Id) ?? (null, null); var s = sid == null ? null : srcInfo?.Invoke(sid);
            bool isNew = u.GroupId == null || !first.TryGetValue(u.GroupId, out var f) ? u.Canonical || u.GroupId == null : f == u.Id;
            int? seen = seenIn?.Invoke(u.Id);
            rows.Add(new RecentRow(u.Id, entered, seen ?? cat.Version, seen != null, u.Title, sid, s?.Name, s?.Priority, s?.Kind, u.Channel, u.DurationSeconds, pub, isNew, u.GroupId, u.Ai?.Score, u.Held == Catalog.HeldAi || u.Ai?.Flag == true));
        }
        rows = rows.OrderByDescending(r => r.EnteredAt ?? "", StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
        return top > 0 && rows.Count > top ? rows.GetRange(0, top) : rows;
    }

    /// <summary>The same rows grouped by source, largest first (ties: newest entry first, then name). An upload with no recorded source is grouped by its channel name, under no source id.</summary>
    public static List<RecentSource> BySource(IEnumerable<RecentRow> rows, Func<string, Src?>? srcInfo = null) =>
        rows.GroupBy(r => r.SourceId ?? ("channel:" + (r.Channel ?? "?")), StringComparer.Ordinal)
            .Select(g => { var a = g.First(); var info = a.SourceId == null ? null : srcInfo?.Invoke(a.SourceId);
                return new RecentSource(a.SourceId, a.SourceName ?? (a.SourceId == null ? a.Channel : null), a.SourcePriority, a.SourceKind, info?.Halted ?? false, g.Count(), g.Count(x => x.NewDrama), g.Count(x => !x.NewDrama),
                    g.Max(x => x.EnteredAt ?? ""), g.FirstOrDefault(x => x.Title != null)?.Title); })
            .OrderByDescending(s => s.Count).ThenByDescending(s => s.NewestAt ?? "", StringComparer.Ordinal).ThenBy(s => s.Name ?? s.SourceId, StringComparer.Ordinal).ToList();

    /// <summary>What the member rows say about an upload: the sources that list it and its publish time. Kept by <see cref="RecentCache"/> (an upload's sources do not change often; asked once per upload).</summary>
    public sealed record Where(List<string> Sources, string? Pub);

    /// <summary>The rows from a snapshot. Sources and publish times come from the queues in memory when they record them, else from the member rows of the media table: one query per 40 of the rows kept (never one per upload, never the whole table), remembered in <paramref name="memo"/>.</summary>
    public static async Task<(List<RecentRow> Rows, Func<string, Src?> Info)> OfAsync(RecentCache.Snapshot snap, JobQueue full, JobQueue processing, IMediaTable? table, IDictionary<string, Where> memo, string? since, int top, CancellationToken ct)
    {
        var info = new Dictionary<string, Src>(StringComparer.Ordinal);
        foreach (var r in SourceAdmin.List(full)) info[r.Id] = new Src(r.Id, r.Name, r.Priority, r.Kind, r.Halted);
        Src? Info(string id) => info.GetValueOrDefault(id);
        var keep = Build(snap.Catalog, snap.Groups, null, null, since, top, snap.SeenIn);
        var need = keep.Select(r => r.Id).Where(id => !memo.ContainsKey(id)).ToList();
        foreach (var id in need.ToList())   // the queues first: a job records its source
        {
            var s = full.Read(st => st.Get(id)); var ps = s == null ? processing.Read(p => p.Get(id)) : null; var subj = s ?? ps;
            var srcs = subj == null ? [] : SourceWalk.SourcesOf(subj).Where(info.ContainsKey).ToList();
            if (srcs.Count > 0) { memo[id] = new Where(srcs, subj!.Pub ?? subj.Entries.Values.Select(e => e.Job?.Pub).FirstOrDefault(p => !string.IsNullOrEmpty(p))); need.Remove(id); }
        }
        if (table != null)
            foreach (var chunk in need.Chunk(SourceTable.IdsPerMemberQuery))
            {
                var f = "PartitionKey ge 'member-' and PartitionKey lt 'member.' and (" + string.Join(" or ", chunk.Select(id => $"RowKey eq '{id.Replace("'", "''")}'")) + ")";
                var got = new Dictionary<string, Where>(StringComparer.Ordinal);
                foreach (var r in await table.QueryAsync(f, ["pub"], ct))
                {
                    if (!got.TryGetValue(r.RowKey, out var w)) got[r.RowKey] = w = new Where([], null);
                    w.Sources.Add(r.PartitionKey["member-".Length..]); if (w.Pub == null) got[r.RowKey] = w with { Pub = r.Str("pub") };
                }
                foreach (var id in chunk) memo[id] = got.GetValueOrDefault(id) ?? new Where([], null);
            }
        (string?, string?) SrcOf(string id)
        {
            if (!memo.TryGetValue(id, out var w)) return (null, null);
            var best = w.Sources.OrderByDescending(x => info.GetValueOrDefault(x)?.Priority ?? int.MinValue).ThenBy(x => x, StringComparer.Ordinal).FirstOrDefault();   // in several sources: the one with the highest priority
            return (best, w.Pub);
        }
        return (Build(snap.Catalog, snap.Groups, SrcOf, Info, since, top, snap.SeenIn), Info);
    }

    /// <summary>A day (2026-12-10) or a time as a UTC ISO string that compares with the catalog's times; null for none; throws on text that is neither.</summary>
    public static string? ParseSince(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (!DateTimeOffset.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)) throw new ArgumentException("--since: a date like 2026-12-10 or a time like 2026-12-10T08:00:00Z");
        return t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    static string Mins(double? s) => s is { } d ? $"{(int)(d / 60)}m" : "?";
    static string Cut(string? t, int n) { t ??= ""; t = new string(t.Select(c => char.IsControl(c) ? ' ' : c).ToArray()); return t.Length <= n ? t : t[..(n - 1)] + "\u2026"; }

    /// <summary>One dense line per upload: entered (version, time), id, new drama or copy (group), AI score, length, published, source (priority), title.</summary>
    public static string Line(RecentRow r) =>
        $"{(r.VersionExact ? "v" : "<=v")}{r.IndexVersion,-4} {(r.EnteredAt is { Length: >= 16 } e ? e[..16].Replace('T', ' ') : "?"),-16}  {r.Id,-11}  {(r.NewDrama ? "new drama" : "copy of " + r.GroupId),-22}  {(r.AiScore is { } a ? "ai " + a.ToString("0.00", CultureInfo.InvariantCulture) + (r.AiHeld ? " HELD" : "") : "ai -"),-12}  {Mins(r.DurationSeconds),5}  {(r.Published is { Length: >= 10 } p ? p[..10] : "?"),-10}  {Cut(r.SourceName ?? r.Channel ?? r.SourceId, 28)} ({(r.SourcePriority?.ToString() ?? "-")}{(r.SourceKind == "playlist" ? ", playlist, channel " + Cut(r.Channel, 20) : "")})  {Cut(r.Title, 70)}";

    public static string Line(RecentSource s) =>
        $"{s.Count,5}  new {s.NewDramas,5}  copies {s.Copies,5}  priority {(s.Priority?.ToString() ?? "-"),4}  {(s.Halted ? "HALTED  " : "")}{s.Kind ?? "-",-8}  newest {(s.NewestAt is { Length: >= 10 } n ? n[..10] : "?")}  {s.SourceId ?? "(no source recorded)"}  {Cut(s.Name, 40)}  e.g. {Cut(s.SampleTitle, 50)}";
}

/// <summary>
/// The catalog and the group set of the current index version, read once per version and kept in memory (owner: no periodic scans of the store, server time only). head.yaml is looked at
/// at most once per <paramref name="recheck"/>; a new version reads its catalog.json.gz and its groups file (two blobs) and notes which uploads are new in it.
/// </summary>
public sealed class RecentCache(TimeSpan recheck, Func<DateTimeOffset>? clock = null)
{
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow); readonly SemaphoreSlim gate = new(1, 1);
    DateTimeOffset checkedAt = DateTimeOffset.MinValue; string? headEtag; Catalog? cat; GroupSet? groups; readonly Dictionary<string, int> firstSeen = new(StringComparer.Ordinal);
    public int Reads { get; private set; }
    /// <summary>2026-12-16: the catalog, the group set and the first-seen and sources maps (estimates: a typical size per record).</summary>
    public MemoryHolder MemoryHolder() { var c = cat; return new MemoryHolder("recent-cache.catalog+groups+memo", (c?.Uploads.Count ?? 0) * 300L + (groups?.Groups.Sum(g => 100L + 80L * g.Members.Count) ?? 0) + firstSeen.Count * 90L + Memo.Count * 300L, c?.Uploads.Count ?? 0, false); }
    /// <summary>Per upload: its sources and publish time, once asked (see <see cref="IndexRecent.OfAsync"/>).</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, IndexRecent.Where> Memo = new(StringComparer.Ordinal);
    public sealed record Snapshot(Catalog Catalog, GroupSet? Groups, Func<string, int?> SeenIn);

    public async Task<Snapshot?> GetAsync(IStore store, Paths paths, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (cat != null && now() - checkedAt < recheck) return Snap();
            var head = await store.GetIfChangedAsync(SearchData.HeadName(paths), headEtag, ct); Reads++; checkedAt = now();
            if (!head.Exists) return cat == null ? null : Snap();
            if (!head.Changed && cat != null) return Snap();
            var version = SearchData.ParseHead(head.Data ?? (await store.GetAsync(SearchData.HeadName(paths), ct))?.Data ?? throw new FileNotFoundException("head.yaml")); headEtag = head.ETag;
            if (cat?.Version == version) return Snap();
            var c = await Catalog.ReadAsync(store, paths, version, ct) ?? throw new FileNotFoundException("catalog of search index v" + version); Reads++;
            var g = await GroupStore.LoadAsync(store, paths, version, ct); Reads++;
            bool first = cat == null;   // at start-up every upload is already in: its version is "this one or earlier"
            foreach (var u in c.Uploads) if (u.State == Catalog.Processed && !firstSeen.ContainsKey(u.Id)) firstSeen[u.Id] = first ? 0 : version;
            cat = c; groups = g; return Snap();
        }
        finally { gate.Release(); }
    }
    Snapshot Snap() => new(cat!, groups, id => firstSeen.TryGetValue(id, out var v) && v > 0 ? v : null);
}
