using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// The aggregate video.json: ONE block blob, index/data/videos.agg, in which every upload owns one block holding its video.json without grouping.stretches (those live in index/videos/&lt;id&gt;/stretches.json) and with a title.
/// A block id is 2-digit id length + the id ('-'→'+', '_'→'/') right-padded with 'A' to 32 + a zero-padded 10-digit rev, written directly in base64 characters (44, no '='): every id has the same length, as Azure needs (an id longer than 32 is not put in the aggregate; its per-upload video.json is the record). The rev is the upload's own video.json "rev", raised by every write inside its If-Match read-modify-write.
/// Writers: Put Block (no lease, no ETag), then Get Block List; done when the committed list has this id or a higher rev; else Put Block List (every upload's highest rev, committed or not, as Latest) If-Match on the list's ETag; a 412 backs off and looks again.
/// A crash leaves at most an uncommitted block that the next writer's commit takes. Readers never commit, lease or snapshot: Get Block List (the sizes are the offsets), then a GET If-Match on its ETag (whole blob for bulk, a range for one upload); a 412 repeats.
/// The blob is never cached locally. 50,000 committed blocks is the limit (warning from 40,000); sharding by id prefix is not built.
/// </summary>
public static partial class VideoAggregate
{
    public const int IdLen = 32, RevDigits = 10, WarnBlocks = 40000, MaxBlocks = 50000, Attempts = 60;
    public static string Name(Paths p) => p.Prefix + "data/videos.agg";
    /// <summary>Off switch for tests and emergencies (the per-upload video.json is always written either way).</summary>
    public static bool Enabled { get; set; } = true;
    /// <summary>Jittered, capped backoff before try n (1-based). Tests set this to zero.</summary>
    public static Func<int, TimeSpan> Backoff { get; set; } = n => TimeSpan.FromMilliseconds(Math.Min(2000, 25 * Math.Pow(2, n)) * (0.5 + Random.Shared.NextDouble()));

    /// <summary>What the writers did, for the store-op accounting (per process).</summary>
    public static class Stats
    {
        public static long BlocksPut, ListGets, CacheHits, NotModified, Commits, CommitConflicts, Reputs, AlreadyCommitted, Writes, BulkReads, RangeReads, ReadRetries;
        public static void Reset() { BlocksPut = ListGets = CacheHits = NotModified = Commits = CommitConflicts = Reputs = AlreadyCommitted = Writes = BulkReads = RangeReads = ReadRetries = 0; }
        public static string Describe() => $"aggregate: writes={Writes} blockPuts={BlocksPut} listGets={ListGets} commits={Commits} commitRetries(412)={CommitConflicts} reputs={Reputs} skippedCommit(already in)={AlreadyCommitted} bulkReads={BulkReads} rangeReads={RangeReads} readRetries(412)={ReadRetries}";
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IStore, object> unsupported = new();
    static IStore Identity(IStore s) { for (int i = 0; i < 8; i++) s = s switch { MeteredStore m => m.Inner, RecordingStore r => r.Inner, LocalCacheStore l => l.Inner, StageZipStore z => z.Inner, _ => s }; return s; }
    static bool Off(IStore s) => !Enabled || unsupported.TryGetValue(Identity(s), out _);

    public static bool Supports(string id) => id.Length is >= 1 and <= IdLen && id.All(c => c < 128 && (char.IsLetterOrDigit(c) || c is '_' or '-'));
    /// <summary>The block id, written directly in base64 characters (readable in the block list): 2 digits of id length + the id with '-' mapped to '+' and '_' to '/' (ids never contain those), right-padded with 'A' to 32, + the 10-digit rev = 44 characters (a multiple of 4: valid base64, no '=').</summary>
    public static string BlockId(string id, long rev) => id.Length.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + id.Replace('-', '+').Replace('_', '/').PadRight(IdLen, 'A') + rev.ToString("D" + RevDigits, System.Globalization.CultureInfo.InvariantCulture);
    public static (string Id, long Rev)? Decode(string blockId)
    {
        if (blockId.Length != 2 + IdLen + RevDigits || !int.TryParse(blockId.AsSpan(0, 2), out var n) || n < 1 || n > IdLen || !long.TryParse(blockId.AsSpan(2 + IdLen), out var rev)) return null;
        return (blockId.Substring(2, n).Replace('+', '-').Replace('/', '_'), rev);
    }

    /// <summary>The block's document: the video.json without grouping.stretches, with a title (youtube.title) when it has none.</summary>
    public static byte[] BlockBytes(JsonObject root)
    {
        var c = (JsonObject)root.DeepClone();
        if (c["grouping"] is JsonObject g) g.Remove("stretches");
        if (c["title"] == null && (c["youtube"] as JsonObject)?["title"] is JsonNode t) c["title"] = t.DeepClone();
        return JsonSerializer.SerializeToUtf8Bytes(c);
    }

    public static long RevOf(JsonObject? root) => root?["rev"] is JsonNode n && long.TryParse(n.ToString(), out var r) ? r : 0;

    sealed record Parsed(string Id, long Rev, string BlockId);
    static List<Parsed> ParseAll(IEnumerable<BlockItem> items, string what)
    {
        var l = new List<Parsed>();
        foreach (var b in items) l.Add(Decode(b.Id) is { } d ? new Parsed(d.Id, d.Rev, b.Id) : throw new InvalidDataException($"videos.agg has a {what} block that is not <id,rev>: {b.Id}"));
        return l;
    }

    /// <summary>True when the aggregate took the block (or the store has no block blobs, or the id cannot be a block: the per-upload file is still written).</summary>
    /// <summary>
    /// 0.13.24 mixed-version safety: an old node's put replaces the per-upload file WITHOUT x-ms-meta-rev and leaves the aggregate alone, so a new write can compute a rev at or below the committed one. After the list, a committed rev &gt;= mine whose
    /// block is not my content means: <paramref name="rebase"/>(committed + 1) checks that my per-upload put is still the current one (ETag unchanged) and sets the metadata to the new rev; my block is then put again at that rev. "Done" is my content in the committed block, not just a high enough number.
    /// </summary>
    public static async Task<bool> WriteAsync(IStore store, Paths paths, string id, long rev, JsonObject root, CancellationToken ct, Func<long, CancellationToken, Task<bool>>? rebase = null)
    {
        if (ShadowStore.Find(store) is { } shadow) { shadow.NoteBlockedWrite(); return true; }   // 0.13.37: a shadow run never changes videos.agg (and its dropped block writes would loop the commit)
        if (Off(store) || !Supports(id) || rev <= 0 || rev > 9_999_999_999) return false;
        Invalidate(store);
        var name = Name(paths); var mine = BlockId(id, rev); var bytes = BlockBytes(root);
        try
        {
            Interlocked.Increment(ref Stats.Writes);
            await store.PutBlockAsync(name, mine, bytes, ct); Interlocked.Increment(ref Stats.BlocksPut);
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                BlockList? bl; using (StoreMeter.ExpectPresent()) bl = await store.GetBlockListAsync(name, ct);   // 0.13.212: after my Put Block the list must exist: a 404 here is a real failure
                Interlocked.Increment(ref Stats.ListGets);
                var com = ParseAll(bl?.Committed ?? [], "committed"); var unc = ParseAll(bl?.Uncommitted ?? [], "uncommitted");
                var comRev = com.Where(p => p.Id == id).Select(p => p.Rev).DefaultIfEmpty(0).Max();
                if (comRev >= rev)
                {
                    // done only when MY content is the committed block: the same rev with the same bytes (another writer's commit took my block) or a newer new-node write (my per-upload put is not current any more)
                    bool? same = comRev == rev ? await CommittedEqualsAsync(store, name, id, bytes, bl!, ct) : false;
                    if (same == null) { Interlocked.Increment(ref Stats.ReadRetries); await Task.Delay(Backoff(attempt), ct); continue; }   // 0.13.212: the list changed under the one-block read (412): list again
                    if (same == true) { Interlocked.Increment(ref Stats.AlreadyCommitted); return true; }
                    if (rebase == null) { Interlocked.Increment(ref Stats.AlreadyCommitted); return comRev == rev ? false : true; }
                    var nr = comRev + 1;
                    if (!await rebase(nr, ct)) { Interlocked.Increment(ref Stats.AlreadyCommitted); return true; }   // my put is no longer current: a newer write owns the content
                    rev = nr; mine = BlockId(id, rev); root["rev"] = rev; bytes = BlockBytes(root);
                    await store.PutBlockAsync(name, mine, bytes, ct); Interlocked.Increment(ref Stats.BlocksPut); Interlocked.Increment(ref Stats.Reputs); continue;
                }
                if (!unc.Any(p => p.Id == id && p.Rev >= rev))
                {   // neither mine nor a higher rev is anywhere: the block was discarded (a commit that did not name it): put it again
                    await store.PutBlockAsync(name, mine, bytes, ct); Interlocked.Increment(ref Stats.BlocksPut); Interlocked.Increment(ref Stats.Reputs); continue;
                }
                // one block per upload, the highest rev, committed order kept, new uploads appended
                var best = new Dictionary<string, Parsed>(StringComparer.Ordinal); var order = new List<string>();
                foreach (var p in com.Concat(unc)) { if (!best.TryGetValue(p.Id, out var o)) { best[p.Id] = p; order.Add(p.Id); } else if (p.Rev > o.Rev) best[p.Id] = p; }
                if (order.Count > MaxBlocks) throw new IOException($"videos.agg would hold {order.Count} blocks (limit {MaxBlocks}): shard by id prefix");
                if (order.Count >= WarnBlocks && attempt == 1) Log.Info($"warning: videos.agg holds {order.Count} of {MaxBlocks} blocks (sharding by id prefix is due)");
                if (await store.PutBlockListAsync(name, order.Select(i => best[i].BlockId).ToList(), bl?.ETag, ct)) { Invalidate(store); Invalidate(store); Interlocked.Increment(ref Stats.Commits); return true; }   // the list I committed holds my id (or a higher rev): nothing can take it out but a higher rev
                Interlocked.Increment(ref Stats.CommitConflicts);
                await Task.Delay(Backoff(attempt), ct);
            }
            throw new IOException($"{id}: videos.agg commit kept losing (412) after {Attempts} tries");
        }
        catch (NotSupportedException) { unsupported.AddOrUpdate(Identity(store), new object()); return false; }
    }

    /// <summary>
    /// 0.13.25, for the migration only (live writers use <see cref="WriteAsync"/>): Put Block for many uploads, then ONE commit for all of them (Get Block List, Put Block List of the highest rev per upload, If-Match, 412 looks again).
    /// Nothing may Put Block while a commit runs (a list discards the uncommitted blocks it does not name): the caller commits between its parallel rounds.
    /// </summary>
    public sealed class Batch(IStore store, Paths paths)
    {
        readonly Dictionary<string, (long Rev, byte[] Bytes)> pending = new(StringComparer.Ordinal); readonly object gate = new();
        public int Commits, Conflicts;
        /// <summary>Put Block of one upload (parallel-safe). False when the store has no aggregate or the id cannot be a block.</summary>
        public async Task<bool> PutAsync(string id, long rev, JsonObject root, CancellationToken ct)
        {
            if (Off(store) || !Supports(id) || rev <= 0 || rev > 9_999_999_999) return false;
            var bytes = BlockBytes(root);
            try { await store.PutBlockAsync(Name(paths), BlockId(id, rev), bytes, ct); }
            catch (NotSupportedException) { unsupported.AddOrUpdate(Identity(store), new object()); return false; }
            Interlocked.Increment(ref Stats.BlocksPut); lock (gate) pending[id] = (rev, bytes); return true;
        }
        /// <summary>One commit for everything put since the last one (nothing pending: nothing to do).</summary>
        public async Task CommitAsync(CancellationToken ct)
        {
            Dictionary<string, (long Rev, byte[] Bytes)> mine; lock (gate) { if (pending.Count == 0) return; mine = new(pending, StringComparer.Ordinal); }
            var name = Name(paths);
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                var bl = await store.GetBlockListAsync(name, ct); Interlocked.Increment(ref Stats.ListGets);
                var com = ParseAll(bl?.Committed ?? [], "committed"); var unc = ParseAll(bl?.Uncommitted ?? [], "uncommitted");
                var best = new Dictionary<string, Parsed>(StringComparer.Ordinal); var order = new List<string>();
                foreach (var p in com.Concat(unc)) { if (!best.TryGetValue(p.Id, out var o)) { best[p.Id] = p; order.Add(p.Id); } else if (p.Rev > o.Rev) best[p.Id] = p; }
                foreach (var (id, m) in mine)
                {   // my block must be in the list at my rev or higher (a higher rev is a newer write: that one stays); one that was discarded is put again
                    if (best.TryGetValue(id, out var b) && b.Rev >= m.Rev) continue;
                    await store.PutBlockAsync(name, BlockId(id, m.Rev), m.Bytes, ct); Interlocked.Increment(ref Stats.BlocksPut); Interlocked.Increment(ref Stats.Reputs);
                    if (!best.ContainsKey(id)) order.Add(id); best[id] = new Parsed(id, m.Rev, BlockId(id, m.Rev));
                }
                if (order.Count > MaxBlocks) throw new IOException($"videos.agg would hold {order.Count} blocks (limit {MaxBlocks}): shard by id prefix");
                if (await store.PutBlockListAsync(name, order.Select(i => best[i].BlockId).ToList(), bl?.ETag, ct)) { Invalidate(store); Invalidate(store); Interlocked.Increment(ref Stats.Commits); Commits++; lock (gate) pending.Clear(); return; }
                Interlocked.Increment(ref Stats.CommitConflicts); Conflicts++; await Task.Delay(Backoff(attempt), ct);
            }
            throw new IOException($"videos.agg batch commit kept losing (412) after {Attempts} tries");
        }
    }

    /// <summary>0.13.212: whether the committed block of <paramref name="id"/> holds my document (rev ignored), from the block list the writer already holds: ONE ranged GET of that block, If-Match on that list's ETag, no new list and no read of the file.
    /// The bytes are compared (a block id and size alone do not prove the content). Null: the ETag moved (412) or the blob is gone, so the caller lists again.</summary>
    static async Task<bool?> CommittedEqualsAsync(IStore store, string name, string id, byte[] bytes, BlockList bl, CancellationToken ct)
    {
        long at = 0; BlockItem? mine = null; long off = 0;
        foreach (var b in bl.Committed) { if (Decode(b.Id) is { } p && p.Id == id) { mine = b; off = at; } at += b.Size; }
        if (mine == null || bl.ETag == null) return false;
        var rr = await store.GetRangeAsync(name, off, (int)mine.Size, bl.ETag, ct);
        if (rr.Data == null || rr.Data.Length < mine.Size) return null;
        var got = JsonNode.Parse(rr.Data.AsSpan(0, (int)mine.Size)) as JsonObject ?? throw new InvalidDataException($"videos.agg block {id} is not a JSON object");
        return RevFree(BlockBytes(got)).AsSpan().SequenceEqual(RevFree(bytes));
    }
    /// <summary>Whether the block of <paramref name="id"/> holds the same document as <paramref name="root"/> (rev ignored).</summary>
    public static bool SameContent(JsonObject block, JsonObject root) => RevFree(BlockBytes(block)).AsSpan().SequenceEqual(RevFree(BlockBytes(root)));
    static byte[] RevFree(byte[] b) { var o = (JsonObject)JsonNode.Parse(b)!; o.Remove("rev"); return JsonSerializer.SerializeToUtf8Bytes(o); }

    /// <summary>The committed documents of the aggregate (the given ids, or every upload): Get Block List, then ONE GET If-Match on its ETag for the whole blob (or the covering range); a 412 repeats. Null when the store has no aggregate (or it does not exist yet).</summary>
    public static async Task<Dictionary<string, VideoJson.Doc>?> ReadManyAsync(IStore store, Paths paths, IReadOnlyCollection<string>? ids, CancellationToken ct)
    {
        if (Off(store)) return null;
        if (CacheTtl <= TimeSpan.Zero) return await ReadFreshAsync(store, paths, ids, ct);
        var key = Identity(store); var ce = caches.GetValue(key, _ => new CacheEntry()); var name0 = Name(paths);
        await ce.Gate.WaitAsync(ct);
        try
        {
            var now = Clock(); int gen = Volatile.Read(ref ce.Gen);
            if (ce.Docs != null && ce.Name == name0)
            {
                bool fresh = now - ce.CheckedAt < CacheTtl;
                bool missing = ids != null && ids.Any(i => !ce.Docs.ContainsKey(i));
                if (fresh && !(missing && now - ce.CheckedAt >= MissRevalidate)) { Interlocked.Increment(ref Stats.CacheHits); return Pick(ce.Docs, ids); }
                // revalidate: ONE Get Block List; the same ETag is the 304 (no GET of the whole blob)
                var bl = await store.GetBlockListAsync(name0, ct); Interlocked.Increment(ref Stats.ListGets);
                if (bl != null && bl.ETag != null && bl.ETag == ce.ETag) { ce.CheckedAt = now; Interlocked.Increment(ref Stats.NotModified); return Pick(ce.Docs, ids); }
            }
            // 0.13.212: a cold copy and a few ids (a writer's check of its own upload, a one-video look): read those blocks only, not the file, and leave the cache cold
            if (ce.Docs == null && ids is { Count: > 0 and <= SmallRead }) return await ReadFreshAsync(store, paths, ids, ct);
            var all = await ReadFreshAsync(store, paths, null, ct, ce);
            if (Volatile.Read(ref ce.Gen) == gen) { ce.Name = name0; ce.CheckedAt = now; ce.Docs = all; } else ce.Docs = null;
            return all == null ? null : Pick(all, ids);
        }
        finally { ce.Gate.Release(); }
    }

    static Dictionary<string, VideoJson.Doc> Pick(Dictionary<string, VideoJson.Doc> all, IReadOnlyCollection<string>? ids)
    {
        if (ids == null) return all;
        var r = new Dictionary<string, VideoJson.Doc>(StringComparer.Ordinal); foreach (var i in ids) if (all.TryGetValue(i, out var d)) r[i] = d; return r;
    }

    /// <summary>0.13.27: one copy of the whole aggregate per process (per store). Revalidated by one Get Block List at most every <see cref="CacheTtl"/> (an unchanged ETag is the 304), or when a reader asks for an upload the copy lacks (at most once per <see cref="MissRevalidate"/>). A write through this process drops the copy. Zero turns the cache off.</summary>
    /// <summary>A cold-cache read of at most this many ids reads their blocks only. 8: the ranged reads cost at most 8 ops for 8 ids (usually one: ids near each other share a range) against a whole-file GET of every upload's block (megabytes, and a 412 anywhere in it repeats the lot); more ids than that, a whole read and a filled cache pay back.</summary>
    public const int SmallRead = 8;
    /// <summary>Two picked blocks closer than this share one ranged request (1 MiB: a block is a few KB, so most neighbours do).</summary>
    public const long RangeGap = 1 << 20;
    public static TimeSpan CacheTtl { get; set; } = TimeSpan.FromSeconds(60);
    public static TimeSpan MissRevalidate { get; set; } = TimeSpan.FromSeconds(5);
    public static Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    sealed class CacheEntry { public readonly SemaphoreSlim Gate = new(1, 1); public Dictionary<string, VideoJson.Doc>? Docs; public string? ETag, Name; public DateTime CheckedAt; public int Gen; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IStore, CacheEntry> caches = new();
    static void Invalidate(IStore store) { if (caches.TryGetValue(Identity(store), out var e)) { Interlocked.Increment(ref e.Gen); e.Docs = null; } }
    public static void ClearCache() { foreach (var kv in caches) { kv.Value.Docs = null; } }

    static async Task<Dictionary<string, VideoJson.Doc>?> ReadFreshAsync(IStore store, Paths paths, IReadOnlyCollection<string>? ids, CancellationToken ct, CacheEntry? ce = null)
    {
        if (Off(store)) return null;
        var name = Name(paths); var want = ids == null ? null : new HashSet<string>(ids, StringComparer.Ordinal);
        try
        {
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                var bl = await store.GetBlockListAsync(name, ct); Interlocked.Increment(ref Stats.ListGets);
                if (bl == null || bl.Committed.Count == 0 || bl.ETag == null) return null;
                if (ce != null) ce.ETag = bl.ETag;
                var items = new List<(Parsed P, long Off, long Len)>(); long at = 0;
                foreach (var b in bl.Committed) { var p = Decode(b.Id) ?? throw new InvalidDataException($"videos.agg has a committed block that is not <id,rev>: {b.Id}"); items.Add((new Parsed(p.Id, p.Rev, b.Id), at, b.Size)); at += b.Size; }
                var pick = want == null ? items : items.Where(i => want.Contains(i.P.Id)).ToList();
                if (pick.Count == 0) return [];
                // 0.13.212: the picked blocks in runs: neighbours (a gap under RangeGap) share one request, a far one gets its own, so a few ids never pull the bytes between them
                var runs = new List<(long From, long To, List<(Parsed P, long Off, long Len)> Items)>();
                foreach (var i in pick.OrderBy(i => i.Off))
                {
                    if (runs.Count > 0 && i.Off - runs[^1].To <= RangeGap) runs[^1] = (runs[^1].From, i.Off + i.Len, runs[^1].Items.Append(i).ToList());
                    else runs.Add((i.Off, i.Off + i.Len, [i]));
                }
                var datas = new List<byte[]>(); bool again = false, gone = false;
                foreach (var run in runs)
                {
                    var rr = await store.GetRangeAsync(name, run.From, (int)(run.To - run.From), bl.ETag, ct);
                    if (rr.Data == null && !rr.Mismatch) { gone = true; break; }
                    if (rr.Mismatch || rr.Data == null || rr.Data.Length < run.To - run.From) { again = true; break; }
                    datas.Add(rr.Data);
                }
                if (gone) return null;
                if (again) { Interlocked.Increment(ref Stats.ReadRetries); await Task.Delay(Backoff(attempt), ct); continue; }   // committed meanwhile: look again
                if (pick.Count == items.Count) Interlocked.Increment(ref Stats.BulkReads); else Interlocked.Increment(ref Stats.RangeReads);
                var res = new Dictionary<string, VideoJson.Doc>(StringComparer.Ordinal);
                for (int ri = 0; ri < runs.Count; ri++)
                foreach (var i in runs[ri].Items)
                {
                    var slice = datas[ri].AsSpan((int)(i.Off - runs[ri].From), (int)i.Len).ToArray();
                    res[i.P.Id] = JsonNode.Parse(slice) is JsonObject o ? new VideoJson.Doc("\"agg:" + i.P.Rev + "\"", o, i.P.Rev) : throw new InvalidDataException($"videos.agg block {i.P.Id} is not a JSON object");
                }
                return res;
            }
            throw new IOException("videos.agg kept changing under the read (412)");
        }
        catch (NotSupportedException) { unsupported.AddOrUpdate(Identity(store), new object()); return null; }
    }

    public static string ETagOf(long rev) => "\"agg:" + rev + "\"";

    /// <summary>A bulk job's view of the aggregate: the revs of every upload from ONE Get Block List (no GET), and the whole documents from ONE GET the first time a job really needs one. Null from <see cref="OpenViewAsync"/> when the store has no aggregate yet.</summary>
    public sealed class AggView
    {
        readonly IStore store; readonly Paths paths; readonly Dictionary<string, long> revs; Task<Dictionary<string, VideoJson.Doc>?>? docs; readonly object gate = new();
        internal AggView(IStore s, Paths p, Dictionary<string, long> r) { store = s; paths = p; revs = r; }
        /// <summary>0.13.37: a view over the media table: every upload row read by ONE query (the aggregate is not read).</summary>
        internal AggView(Dictionary<string, VideoJson.Doc> rows) { store = null!; paths = null!; revs = new(StringComparer.Ordinal); preloaded = rows; }
        readonly Dictionary<string, VideoJson.Doc>? preloaded;
        /// <summary>True when the view is the media table (its "etag" is the row Timestamp).</summary>
        public bool FromTable => preloaded != null;
        public bool Has(string id) => preloaded != null ? preloaded.ContainsKey(id) : revs.ContainsKey(id);
        public int Count => preloaded?.Count ?? revs.Count;
        /// <summary>Every upload the view holds.</summary>
        public IEnumerable<string> Ids => preloaded != null ? preloaded.Keys : revs.Keys;
        /// <summary>The ETag a carried record is compared by when the aggregate holds the upload (its rev), else the per-upload file's.</summary>
        public string EtagFor(string id, string? fileETag = null) => preloaded != null ? (preloaded.TryGetValue(id, out var pd) ? pd.ETag ?? "" : fileETag ?? "") : revs.TryGetValue(id, out var r) ? ETagOf(r) : fileETag ?? "";
        public Task<Dictionary<string, VideoJson.Doc>?> AllAsync(CancellationToken ct) { if (preloaded != null) return Task.FromResult<Dictionary<string, VideoJson.Doc>?>(preloaded); lock (gate) return docs ??= ReadManyAsync(store, paths, null, ct); }
        public async Task<VideoJson.Doc?> DocAsync(string id, CancellationToken ct) => (await AllAsync(ct))?.GetValueOrDefault(id);
    }

    /// <summary>The sections the bulk jobs read from a view (their $select when the view is the media table).</summary>
    public static readonly string[] ViewSelect = ["s_youtube", "s_download", "s_precheck", "s_grouping", "s_speech", "s_ai", "inBlob", "docRev"];
    public static async Task<AggView?> OpenViewAsync(IStore store, Paths paths, CancellationToken ct, IReadOnlyCollection<string>? select = null)
    {
        if (MediaTables.ForRead(store) is { } table)
        {
            var rows = await VideoJson.QueryUploadsAsync(table, null, null, select ?? ViewSelect, ct);
            // 2026-12-10: a row's "etag" is its docRev (the blob rev it mirrors in full), not the row Timestamp: a carried record stays valid until the document changes
            return new AggView(rows.Where(MediaRecords.IsFull).ToDictionary(r => r.RowKey, r => new VideoJson.Doc(RowEtag(r), MediaRecords.DocOf(r), (long)(r.Num(MediaRecords.DocRev) ?? 0)), StringComparer.Ordinal));
        }
        if (Off(store)) return null;
        try
        {
            var bl = await store.GetBlockListAsync(Name(paths), ct); Interlocked.Increment(ref Stats.ListGets);
            if (bl == null || bl.Committed.Count == 0) return null;
            var revs = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var b in bl.Committed) if (Decode(b.Id) is { } d) revs[d.Id] = d.Rev;
            return new AggView(store, paths, revs);
        }
        catch (NotSupportedException) { unsupported.AddOrUpdate(Identity(store), new object()); return null; }
    }

    /// <summary>The carry-forward key of a full row: "rev:" + docRev.</summary>
    public static string RowEtag(TableRow r) => "rev:" + (long)(r.Num(MediaRecords.DocRev) ?? 0);

    public static async Task<VideoJson.Doc?> ReadOneAsync(IStore store, Paths paths, string id, CancellationToken ct) => (await ReadManyAsync(store, paths, [id], ct))?.GetValueOrDefault(id);
}
