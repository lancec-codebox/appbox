using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>One drama's block in a segment: its upload id (from the block id), where it starts in the blob and how long it is.</summary>
public sealed record SegBlock(string Upload, long Off, int Len, long Rev = 0);

/// <summary>A segment as its block list shows it: the ETag it was read under (every later read is conditional on it), its length and the dramas' blocks in order.</summary>
public sealed class SegInfo(string blob, string? etag, long length, SegBlock[] blocks)
{
    public string Blob { get; } = blob; public string? ETag { get; } = etag; public long Length { get; } = length; public SegBlock[] Blocks { get; private set; } = blocks;
    /// <summary>Where a scan reads the segment's bytes: the cache copy (made by Put Blob From URL, the same bytes, so the same offsets) when it is current, else null (the segment itself). ReadETag is the ETag the reads are conditional on.</summary>
    public string? ReadBlob { get; private set; } public string? ReadETag { get; private set; }
    /// <summary>A STALE cache used as a prefix (owner 2026-12-11): blocks are only appended to an open segment, so a cache made at length PrefixLen still holds bytes [0, PrefixLen) as the segment has them while the block list still starts with the blocks the cache was made from. The scan reads the blocks that end within PrefixLen from the cache and the rest, the tail, from the segment itself.</summary>
    public string? PrefixBlob { get; private set; } public string? PrefixETag { get; private set; } public long PrefixLen { get; private set; }
    /// <summary>
    /// A segment that is still being appended to (a node's open one), or one a search had to read raw after it moved: its bytes [0, Length) are read WITHOUT If-Match (appends only add blocks after Length, so those bytes do not change), and the search checks the block list again
    /// after the scan (<see cref="Full"/> must still be the start of it); only an in-place replace (re-code, removal) can differ, and then that segment is scanned again.
    /// </summary>
    public bool Loose { get; private set; }
    /// <summary>The segment's whole block list as it was read, when <see cref="Blocks"/> is a newest-block view of it (what the after-scan check compares).</summary>
    public SegBlock[] Full { get; private set; } = blocks;
    SegInfo Copy() => new(Blob, ETag, Length, Blocks) { ReadBlob = ReadBlob, ReadETag = ReadETag, PrefixBlob = PrefixBlob, PrefixETag = PrefixETag, PrefixLen = PrefixLen, Loose = Loose, Full = Full };
    public SegInfo WithCache(string? cacheBlob, string? cacheETag) { var c = Copy(); c.ReadBlob = cacheBlob; c.ReadETag = cacheETag; return c; }
    public SegInfo WithPrefix(string cacheBlob, string cacheETag, long len) { var c = Copy(); c.PrefixBlob = cacheBlob; c.PrefixETag = cacheETag; c.PrefixLen = len; return c; }
    /// <summary>The same segment with other blocks (the newest-block view), keeping how it is read.</summary>
    public SegInfo WithBlocks(SegBlock[] blocks) { var c = Copy(); c.SetBlocks(blocks); return c; }
    void SetBlocks(SegBlock[] blocks) { Blocks = blocks; byUpload = null; }
    /// <summary>Read by length without If-Match (see <see cref="Loose"/>); <paramref name="raw"/> reads the segment itself, not its cache.</summary>
    public SegInfo AsLoose(bool raw = false) { var c = Copy(); c.Loose = true; if (raw) { c.ReadBlob = null; c.ReadETag = null; c.PrefixBlob = null; c.PrefixETag = null; c.PrefixLen = 0; } return c; }
    Dictionary<string, SegBlock>? byUpload;
    public SegBlock? Find(string upload) => (byUpload ??= Blocks.GroupBy(b => b.Upload).ToDictionary(g => g.Key, g => g.Last()))!.GetValueOrDefault(upload);

    public static SegInfo From(string blob, BlockList? bl)
    {
        if (bl == null) return new SegInfo(blob, null, 0, []);
        var blocks = new List<SegBlock>(bl.Committed.Count); long off = 0;
        foreach (var c in bl.Committed) { if (VideoAggregate.Decode(c.Id) is { } d) blocks.Add(new SegBlock(d.Id, off, (int)c.Size, d.Rev)); off += c.Size; }
        return new SegInfo(blob, bl.ETag, off, [.. blocks]);
    }
}

/// <summary>
/// The per-segment index the mirror job writes beside a segment copy (seg-NNN.bin.idx.json) from Get Block List when it copies: the segment's ETag, its length and its records in order (upload, offset, length).
/// A reader with this file plans record-aligned reads exactly as one with a block list does (<see cref="ToSegInfo"/>); a reader with only the segment bytes walks them with <see cref="ClipRecord.Walk"/>.
/// </summary>
public static class ClipSegIndex
{
    public static byte[] ToJson(SegInfo s) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
    {
        v = 1, blob = s.Blob, etag = s.ETag, length = s.Length,
        records = s.Blocks.Select(b => new { upload = b.Upload, off = b.Off, len = b.Len, rev = b.Rev }),
    }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

    public static SegInfo ToSegInfo(byte[] json)
    {
        var j = JsonNode.Parse(json)!.AsObject();
        var blocks = j["records"]!.AsArray().Select(r => new SegBlock((string)r!["upload"]!, (long)r["off"]!, (int)r["len"]!, (long?)r["rev"] ?? 0)).ToArray();
        return new SegInfo((string)j["blob"]!, (string?)j["etag"], (long)j["length"]!, blocks);
    }

    /// <summary>The same plan from the segment bytes alone (no index file): ETag unknown.</summary>
    public static SegInfo FromBytes(string blob, byte[] seg) => new(blob, null, seg.Length, ClipRecord.Walk(seg));
}

/// <summary>What the check server knows of a codes segment's cache copy: the cache blob's ETag and length, and the ETag of the segment it was copied from.</summary>
public sealed record CacheState(string ETag, long Length, string SourceETag, long CopiedAtMs = 0);

/// <summary>What the cache copies did: counts for the health report and the ops report.</summary>
public sealed class CacheStats
{
    public int Copies, Failed412, Failed404, Errors, IndexPuts, CacheHits, CacheMisses, PrefixHits, PrefixMisses;  public long BytesCopied;
    public override string ToString() => $"{Copies} copies ({BytesCopied / 1048576.0:0} MB), {Failed412} source-moved (412), {Failed404} source gone, {Errors} errors, {IndexPuts} cache index puts; scans read the cache for {CacheHits} segments, cache prefix + raw tail for {PrefixHits}, the raw segment for {CacheMisses - PrefixHits} ({PrefixMisses} stale caches did not match as a prefix)";
}

/// <summary>
/// The segment table the check server keeps in memory (owner 2026-12-11): the list of segments (a listing of the codes folder: segments are per node, so there is no segments.json) and each segment's block list, read once per ETag. A segment that changed fails its next read
/// (every read is conditional on the ETag it was listed under) and only that segment is listed again (<see cref="Invalidate"/>).
/// THE CACHE (owner 2026-12-11, measured: a segment of 673 x 390 KiB blocks reads at 85-90 MiB/s however many reads are in flight; its one-block Put Blob From URL copy reads at 366-727 MiB/s): per codes segment this server keeps <c>&lt;segment&gt;.cache.bin</c>,
/// made by one server-side copy that is conditional on the segment's ETag (x-ms-source-if-match) and carries that ETag in its own metadata (srcetag, set in the same request). A scan reads the cache while its srcetag equals the segment's current ETag; else the raw segment,
/// and a background copy refreshes the cache: one at a time per segment, and for a node's open segment (the highest number of the node; it changes with every drama) at most once every <see cref="OpenRefresh"/>. A sealed segment is copied once. The copy's bytes are the segment's, so the segment's offsets
/// (block sizes) apply; <c>&lt;segment&gt;.cache.idx.json</c> (upload, offset, length, source ETag) is put beside it for the R2 mirror and for restarts (a valid cache plus that file gives the offsets without a Get Block List). The folder listing (with metadata) shows every cache's state, so a steady-state search costs no cache op.
/// </summary>
public sealed class ClipSegmentIndex(IStore store, ClipSegmentLayout layout)
{
    /// <summary>2026-12-16: the segments' block lists (an estimate of 48 B a block) and the small maps; the segment bytes themselves are never kept.</summary>
    public MemoryHolder MemoryHolder() { long blocks = 0; foreach (var s in cache.Values) blocks += s.Blocks.Length; return new MemoryHolder("clip-segments.block-lists", blocks * 48 + (caches.Count + segETags.Count + notBefore.Count) * 200L, cache.Count, false); }
    public TimeSpan StateTtl { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>How often a node's open segment's cache may be refreshed (default 10 minutes; a sealed segment is copied once).</summary>
    public TimeSpan OpenRefresh { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Retry delay after a copy failed (a source that moved mid-copy: 412).</summary>
    public TimeSpan RetryAfterFail { get; init; } = TimeSpan.FromSeconds(30);
    public bool CacheEnabled { get; init; } = true;
    public const string CacheSuffix = ".cache.bin", CacheIndexSuffix = ".cache.idx.json";
    public static string CacheBlob(string segment) => segment + CacheSuffix;
    public static string CacheIndexBlob(string segment) => segment + CacheIndexSuffix;
    public static string SegmentOfCache(string blob) => blob.EndsWith(CacheSuffix, StringComparison.Ordinal) ? blob[..^CacheSuffix.Length] : blob;
    /// <summary>Where the cache blobs live instead of beside their segments (a folder, ending in /): a probe on live segments keeps every write under a test prefix. Null: beside the segment.</summary>
    public string? CacheDir { get; init; }
    string Where(string name) => CacheDir == null ? name : CacheDir + name[(name.LastIndexOf('/') + 1)..];
    /// <summary>The cache blob of a segment, in the cache folder when one is set.</summary>
    public string CacheOf(string segment) => Where(CacheBlob(segment));
    public string CacheIndexOf(string segment) => Where(CacheIndexBlob(segment));
    public const string SourceMeta = "srcetag", CopiedMeta = "copiedat";
    /// <summary>
    /// One copy of a segment into its cache blob: Put Blob From URL, conditional on the segment's ETag (x-ms-source-if-match; the ETag the offsets were read under), the source ETag and the copy's time in the cache's own metadata (same request); then the cache index file (the segment's
    /// full block list at that ETag, so a reader can use the cache as a prefix of the grown segment). The writer (at a seal and for an open segment every N minutes) and the reader (the fallback) both make it; a 412 (the source moved) leaves nothing written.
    /// </summary>
    public static async Task<CopyResult> CopyNowAsync(IStore store, SegInfo s, string cacheBlob, string indexBlob, DateTime now, CacheStats stats, CancellationToken ct)
    {
        var meta = new Dictionary<string, string> { [SourceMeta] = s.ETag!, [CopiedMeta] = new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeMilliseconds().ToString() };
        var r = await store.CopyBlobAsync(cacheBlob, s.Blob, s.ETag!, meta, ct);
        if (r.Outcome == CopyOutcome.SourceChanged) { Interlocked.Increment(ref stats.Failed412); return r; }
        if (r.Outcome == CopyOutcome.SourceMissing) { Interlocked.Increment(ref stats.Failed404); return r; }
        Interlocked.Increment(ref stats.Copies); Interlocked.Add(ref stats.BytesCopied, s.Length);
        await store.PutAsync(indexBlob, ClipSegIndex.ToJson(s), null, null, false, ct); Interlocked.Increment(ref stats.IndexPuts);
        return r;
    }

    /// <summary>The blocks of the segment that lie within the first <paramref name="len"/> bytes, when they are exactly the blocks the cache was made from (same upload, place, length and revision, in order): then the cache's bytes [0, len) are the segment's.</summary>
    public static bool IsPrefix(SegBlock[] current, SegBlock[] cached, long len)
    {
        if (cached.Length == 0) return false; int n = 0;
        foreach (var b in current) { if (b.Off + b.Len > len) break; if (n >= cached.Length || cached[n] != b) return false; n++; }
        return n == cached.Length;
    }
    public readonly CacheStats Stats = new();
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    readonly ConcurrentDictionary<string, SegInfo> cache = new();
    readonly ConcurrentDictionary<string, CacheState> caches = new();      // from the listing and from our own copies
    readonly ConcurrentDictionary<string, string> segETags = new();         // segment ETags as the listing showed them
    readonly ConcurrentDictionary<string, DateTime> notBefore = new();      // the next time a segment's cache may be copied
    readonly ConcurrentDictionary<string, Task> copying = new();
    HashSet<string> openSegs = [];
    long listGets; public long ListGets => Interlocked.Read(ref listGets);

    /// <summary>A segment's block list: from memory, else one Get Block List, or (a valid cache and its index file) one Get of the small index file. refresh lists it again.</summary>
    public async Task<(SegInfo Info, bool Fetched)> GetAsync(string blob, bool refresh, CancellationToken ct)
    {
        if (!refresh && cache.TryGetValue(blob, out var c)) return (c, false);
        SegInfo? info = null;
        if (CacheEnabled && caches.TryGetValue(blob, out var cs) && segETags.TryGetValue(blob, out var se) && cs.SourceETag == se)
        {
            Interlocked.Increment(ref listGets);
            var idx = (await store.GetAsync(CacheIndexOf(blob), ct))?.Data;
            if (idx != null) { try { var si = ClipSegIndex.ToSegInfo(idx); if (si.ETag == se && si.Length == cs.Length) info = new SegInfo(blob, se, si.Length, si.Blocks); } catch (Exception e) when (e is System.Text.Json.JsonException or InvalidCastException or NullReferenceException) { } }
        }
        if (info == null) { info = SegInfo.From(blob, await store.GetBlockListAsync(blob, ct)); Interlocked.Increment(ref listGets); }
        cache[blob] = info;
        return (info, true);
    }

    /// <summary>Forgets what is known of a segment that changed (null: all of them) and makes the next search list the folder again. A cache blob's name stands for its segment.</summary>
    public void Invalidate(string? blob)
    {
        if (blob == null) cache.Clear(); else { var s = SegmentOfCache(blob); cache.TryRemove(s, out _); if (s != blob) caches.TryRemove(s, out _); }
        listAt = DateTime.MinValue;
    }

    string[]? codeBlobs; DateTime listAt;
    /// <summary>The codes segments (all nodes'), from a listing of the folder (with metadata: the caches' source ETags), again at most once every <see cref="StateTtl"/>.</summary>
    public async Task<(string[] Blobs, bool Fetched)> ListAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && codeBlobs != null && DateTime.UtcNow - listAt < StateTtl) return (codeBlobs, false);
        var l = (await store.ListAsync(layout.Dir(ClipKind.Codes), false, true, ct)).ToList(); Interlocked.Increment(ref listGets);
        if (CacheDir != null) { l.AddRange(await store.ListAsync(CacheDir, false, true, ct)); Interlocked.Increment(ref listGets); }
        bool IsSeg(string n) => ClipSegmentLayout.NumberOf(n) != null && n.EndsWith(".bin", StringComparison.Ordinal) && !n.EndsWith(CacheSuffix, StringComparison.Ordinal);
        var names = l.Select(e => e.Name).Where(n => (CacheDir == null || !n.StartsWith(CacheDir, StringComparison.Ordinal)) && IsSeg(n)).Order(StringComparer.Ordinal).ToArray();
        var seen = new HashSet<string>();
        foreach (var e in l)
        {
            if (IsSeg(e.Name) && e.ETag != null) segETags[e.Name] = e.ETag;
            else if (e.Name.EndsWith(CacheSuffix, StringComparison.Ordinal) && (CacheDir == null ? SegmentOfCache(e.Name) : layout.Dir(ClipKind.Codes) + SegmentOfCache(e.Name)[(e.Name.LastIndexOf('/') + 1)..]) is var s && e.ETag != null && e.Metadata.TryGetValue(SourceMeta, out var src)) { caches[s] = new CacheState(e.ETag, e.Size, src, e.Metadata.TryGetValue(CopiedMeta, out var ca) && long.TryParse(ca, out var cms) ? cms : 0); seen.Add(s); }
        }
        foreach (var k in caches.Keys) if (!seen.Contains(k)) caches.TryRemove(k, out _);
        // a node's open segment is its highest one
        openSegs = names.GroupBy(n => ClipSegmentLayout.NodeOf(n)).Select(g => g.OrderBy(n => ClipSegmentLayout.NumberOf(n)).Last()).ToHashSet();
        codeBlobs = names; listAt = DateTime.UtcNow; return (codeBlobs, true);
    }

    readonly ConcurrentDictionary<string, (string CacheETag, SegBlock[] Blocks)> cacheBlocks = new();   // the block lists the caches were made from (their index files), per segment

    /// <summary>
    /// Points a segment's scan reads at its cache when the cache is current (its srcetag equals the segment's ETag and it has the segment's length). A STALE cache is used as a prefix when the segment's block list still starts with the blocks the cache was made from (read once per
    /// cache ETag from its index file): the scan reads the cache for [0, its length) and the segment for the tail. A copy is started when the cache is missing or stale, unless the cache is younger than <see cref="OpenRefresh"/> (the writer refreshes it: the reader then leaves it alone, so the two do not race).
    /// </summary>
    async Task<SegInfo> ResolveAsync(SegInfo s, CancellationToken ct)
    {
        if (!CacheEnabled || s.Blocks.Length == 0 || s.ETag == null) return s;
        bool have = caches.TryGetValue(s.Blob, out var cs);
        if (have && cs!.SourceETag == s.ETag && cs.Length == s.Length) { Interlocked.Increment(ref Stats.CacheHits); return s.WithCache(CacheOf(s.Blob), cs.ETag); }
        Interlocked.Increment(ref Stats.CacheMisses); SegInfo res = s;
        if (have && cs!.Length < s.Length)
        {
            if (!cacheBlocks.TryGetValue(s.Blob, out var cb) || cb.CacheETag != cs.ETag)
            {
                SegBlock[]? bl = null; Interlocked.Increment(ref listGets);
                var idx = (await store.GetAsync(CacheIndexOf(s.Blob), ct))?.Data;
                if (idx != null) { try { var si = ClipSegIndex.ToSegInfo(idx); if (si.ETag == cs.SourceETag && si.Length == cs.Length) bl = si.Blocks; } catch (Exception e) when (e is System.Text.Json.JsonException or InvalidCastException or NullReferenceException) { } }
                cb = (cs.ETag, bl ?? []); cacheBlocks[s.Blob] = cb;
            }
            if (IsPrefix(s.Blocks, cb.Blocks, cs.Length)) { Interlocked.Increment(ref Stats.PrefixHits); res = s.WithPrefix(CacheOf(s.Blob), cs.ETag, cs.Length); }
            else Interlocked.Increment(ref Stats.PrefixMisses);
        }
        else if (have) Interlocked.Increment(ref Stats.PrefixMisses);
        StartCopy(s); return res;
    }

    void StartCopy(SegInfo s)
    {
        var now = Clock();
        if (notBefore.TryGetValue(s.Blob, out var nb) && now < nb) return;
        var t = new TaskCompletionSource();
        if (!copying.TryAdd(s.Blob, t.Task)) return;   // one copy at a time per segment
        _ = Task.Run(async () =>
        {
            try { await CopyAsync(s, default); }
            catch (Exception e) when (e is not OperationCanceledException) { Interlocked.Increment(ref Stats.Errors); notBefore[s.Blob] = Clock() + RetryAfterFail; Log.Info($"clip segments: cache copy of {s.Blob} failed: {e.Message}; later"); }
            finally { copying.TryRemove(s.Blob, out _); t.SetResult(); }
        });
    }

    /// <summary>The copies in flight (a test, or a shutdown, waits for them).</summary>
    public Task CopiesDoneAsync() => Task.WhenAll(copying.Values.ToArray());

    /// <summary>One copy of a segment into its cache (see <see cref="CopyNowAsync"/>); a source that moved (412) is tried later.</summary>
    public async Task<CopyOutcome> CopyAsync(SegInfo s, CancellationToken ct)
    {
        var cr = await CopyNowAsync(store, s, CacheOf(s.Blob), CacheIndexOf(s.Blob), Clock(), Stats, ct); var r = cr.Outcome;
        if (r != CopyOutcome.Ok) { notBefore[s.Blob] = Clock() + RetryAfterFail; if (r == CopyOutcome.SourceChanged) Log.Info($"clip segments: {s.Blob} moved during its cache copy; trying later"); return r; }
        // an open segment is refreshed at most every OpenRefresh; a sealed one is copied once (not again unless its ETag moved)
        notBefore[s.Blob] = openSegs.Contains(s.Blob) ? Clock() + OpenRefresh : Clock();
        if (cr.ETag != null) caches[s.Blob] = new CacheState(cr.ETag, s.Length, s.ETag!, new DateTimeOffset(Clock(), TimeSpan.Zero).ToUnixTimeMilliseconds());
        if (cr.ETag != null) cacheBlocks[s.Blob] = (cr.ETag, s.Blocks);
        return r;
    }

    public async Task<(SegInfo[] Segs, int Fetched)> AllAsync(ClipKind kind, bool refresh, CancellationToken ct)
    {
        var (names, sf) = await ListAsync(refresh, ct);
        var r = await Task.WhenAll(names.Select(n => GetAsync(n, refresh, ct)));
        // the cache is resolved on each segment's own full block list (the cache index file holds that list); the newest-block view is applied after, so the cache's offsets come from the same view
        return (Dedupe(await Task.WhenAll(r.Select(async x => { var s = await ResolveAsync(x.Info, ct); return openSegs.Contains(s.Blob) ? s.AsLoose() : s; }))), r.Count(x => x.Fetched) + (sf ? 1 : 0));
    }

    /// <summary>A drama may have a block in more than one segment (a re-code lands in the re-coding node's own segment while an older copy stays where it was, e.g. the first copies written before the marker was kept). Only its newest block (highest revision; the later segment name on a tie) is searched, so it can never be returned twice. The segments keep their length and ETag, so reads stay conditional.</summary>
    public static SegInfo[] Dedupe(SegInfo[] segs)
    {
        var best = new Dictionary<string, (long Rev, string Blob)>();
        foreach (var s in segs) foreach (var b in s.Blocks)
                if (!best.TryGetValue(b.Upload, out var w) || b.Rev > w.Rev || b.Rev == w.Rev && string.CompareOrdinal(s.Blob, w.Blob) > 0) best[b.Upload] = (b.Rev, s.Blob);
        return segs.Select(s => s.Blocks.All(b => best[b.Upload].Blob == s.Blob) ? s : s.WithBlocks(s.Blocks.Where(b => best[b.Upload].Blob == s.Blob).ToArray())).ToArray();
    }
}

/// <summary>One candidate of the codes pass: its code score and the frame (time and where its JPEG lies), so the vectors read after the scan needs nothing of the codes.</summary>
public sealed record ClipCand(float Score, string Upload, int Row, ClipFrame Frame, int VectorsSeg, string CodesBlob);

/// <summary>
/// The second flavor of <see cref="BatchedBlobScan{TReq,TRes}"/> (the first is <see cref="StreamedCodesScan"/>): the clip codes segments. A request is a query's lookup table and K; the scan reads every drama's record in every codes segment
/// (offsets from the block lists, record-aligned ranges, conditional on the segments' ETags) and keeps each query's K best frames by the asymmetric code score.
/// </summary>
public sealed class ClipCodesScan(IStore store)
{
    public int InFlight { get; init; } = 3;
    public int Threads { get; init; } = Math.Max(1, Environment.ProcessorCount);
    public int Retries { get; init; } = 2;
    /// <summary>When set, the range size of every read; else <see cref="ChunkFor"/> of the codes' size.</summary>
    public int? ChunkBytes { get; init; }
    /// <summary>The check server's reads in one step (max-per-step 80) and what the codes scan may take of them (block lists, rerank reads and a margin stay outside).</summary>
    public int OpBudget { get; init; } = 80;
    public int ScanReadBudget { get; init; } = 32;
    public const int MaxRecordBytes = 32 << 20, MinChunk = 16 << 20, MaxChunk = 256 << 20;

    public sealed record Query(SegInfo[] Segs, float[] Lut, int K);
    public sealed record Found(List<ClipCand> Top, int Records, int Missing);

    /// <summary>The range size that keeps the codes in <paramref name="totalBytes"/> within <see cref="ScanReadBudget"/> reads.</summary>
    public int ChunkFor(long totalBytes) => ChunkBytes ?? (int)Math.Clamp((totalBytes / Math.Max(1, ScanReadBudget) + (1 << 20)) >> 20 << 20, MinChunk, MaxChunk);

    readonly object gate = new();
    BatchedBlobScan<Query, Found>? loop; int loopChunk;
    BatchedBlobScan<Query, Found> LoopFor(int chunk)
    {
        lock (gate)
        {
            if (loop == null || chunk > loopChunk) { loopChunk = chunk; loop = new(store, "clipcodes", batch => new Pass(batch, Math.Max(1, Threads))) { ChunkBytes = chunk, InFlight = InFlight, Retries = Retries }; }
            return loop;
        }
    }
    public JsonObject Health() => loop?.Health() ?? new JsonObject();

    public async Task<(Found Found, ScanInfo Info)> NearestAsync(SegInfo[] segs, float[] lut, int k, CancellationToken ct)
    {
        var chunk = ChunkFor(segs.Sum(s => s.Length));
        return await LoopFor(chunk).EnqueueAsync(new Query(segs, lut, k), ct);
    }

    sealed class Group(SegInfo seg) { public readonly SegInfo Seg = seg; public readonly List<int> Reqs = []; }

    sealed class Pass : IScanPass<Found>
    {
        readonly IReadOnlyList<Query> batch; readonly int threads;
        readonly List<(Group G, SegBlock B)> items = [];
        readonly PriorityQueue<ClipCand, float>[][] lanes;   // stripe, request
        int records, missing;
        public IReadOnlyList<ScanBlob> Blobs { get; }
        public int HeaderBytes => ClipRecord.HeaderBytes;
        public int MaxRecordBytes => ClipCodesScan.MaxRecordBytes;
        public int RecordLength(ReadOnlySpan<byte> at) => ClipRecord.LengthAt(at);

        public Pass(IReadOnlyList<Query> batch, int threads)
        {
            this.batch = batch; this.threads = threads;
            lanes = Enumerable.Range(0, threads).Select(_ => batch.Select(_ => new PriorityQueue<ClipCand, float>()).ToArray()).ToArray();
            var groups = new Dictionary<(string, string?, string?, string?), Group>(); var blobs = new List<ScanBlob>();
            for (int ri = 0; ri < batch.Count; ri++)
                foreach (var seg in batch[ri].Segs)
                {
                    if (seg.Blocks.Length == 0) continue;
                    if (!groups.TryGetValue((seg.Blob, seg.ETag, seg.ReadBlob, seg.PrefixBlob), out var g))
                    {
                        groups[(seg.Blob, seg.ETag, seg.ReadBlob, seg.PrefixBlob)] = g = new Group(seg);
                        var recs = new List<ScanRecord>(seg.Blocks.Length); var pre = new List<ScanRecord>();
                        foreach (var b in seg.Blocks) { (seg.PrefixBlob != null && b.Off + b.Len <= seg.PrefixLen ? pre : recs).Add(new ScanRecord(b.Off, items.Count)); items.Add((g, b)); }
                        if (pre.Count > 0) blobs.Add(new ScanBlob(seg.PrefixBlob!, pre, seg.PrefixLen, seg.Loose ? null : seg.PrefixETag));   // a stale cache's bytes [0, its length)
                        blobs.Add(new ScanBlob(seg.ReadBlob ?? seg.Blob, recs, seg.Length, seg.Loose ? null : seg.ReadETag ?? seg.ETag));
                    }
                    g.Reqs.Add(ri);
                }
            Blobs = blobs;
        }

        public void Scan(byte[] buf, IReadOnlyList<RecordAt> recs)
        {
            var here = new List<(RecordAt R, Group G, SegBlock B, ClipHead H)>();
            foreach (var r in recs)
            {
                var (g, b) = items[r.Tag];
                try
                {
                    var h = ClipRecord.Parse(buf.AsSpan(r.Off, r.Len));
                    if (h.Kind != ClipKind.Codes || h.Upload != b.Upload || h.Model != Clip.ModelId || h.Scheme != ClipCodes.Scheme || h.Dim != Clip.Dim || h.Total != r.Len || r.Len != b.Len) throw new InvalidDataException($"the block of {b.Upload} holds a record for {h.Upload} ({h.Model} {h.Scheme} {h.Kind})");
                    here.Add((r, g, b, h));
                }
                catch (InvalidDataException e) { Interlocked.Increment(ref missing); Log.Info($"clip codes scan: {g.Seg.Blob} at {b.Off}: {e.Message}: skipped"); }
            }
            Interlocked.Add(ref records, here.Count);
            if (here.Count == 0) return;
            int stripes = Math.Min(threads, here.Count);
            Parallel.For(0, stripes, new ParallelOptions { MaxDegreeOfParallelism = stripes }, s =>
            {
                for (int pi = s; pi < here.Count; pi += stripes)
                {
                    var (r, g, b, h) = here[pi]; var rec = buf.AsSpan(r.Off, r.Len);
                    foreach (var ri in g.Reqs)
                    {
                        var q = batch[ri]; var heap = lanes[s][ri]; int k = q.K; if (k <= 0) continue;
                        for (int row = 0; row < h.Frames; row++)
                        {
                            float sc = ClipCodes.Score(rec.Slice(ClipRecord.HeaderBytes + row * h.RowBytes, h.RowBytes), q.Lut);
                            if (heap.Count >= k) { if (!heap.TryPeek(out _, out var min) || sc <= min) continue; heap.Dequeue(); }
                            heap.Enqueue(new ClipCand(sc, b.Upload, row, ClipRecord.Frame(rec, h, row), h.Link, g.Seg.Blob), sc);
                        }
                    }
                }
            });
        }

        public Found Result(int ri, ScanInfo info)
        {
            var all = lanes.SelectMany(l => l[ri].UnorderedItems.Select(x => x.Element)).OrderByDescending(c => c.Score).ThenBy(c => c.Upload, StringComparer.Ordinal).ThenBy(c => c.Row).Take(Math.Max(0, batch[ri].K)).ToList();
            return new Found(all, records, missing);
        }
    }
}

/// <summary>The text tower on the check server's CPU (ONNX, as clip-serve did): the files come once from the store's model folder and stay in a local folder.</summary>
public sealed class ClipTextEncoder(IStore store, int threads, string modelPrefix)
{
    public const string TestModelPrefix = "index-test/clip-metaclip2/model/";
    public static string ModelDir => Path.Combine(NodeConfig.ConfigDir(), "clip-metaclip2");
    /// <summary>The text tower files in a local folder (default <see cref="ModelDir"/>): the body (metaclip2-b32.text_body_fp16.onnx), the token table beside it and sentencepiece.bpe.model.</summary>
    public static (string Model, string Tokenizer) LocalPaths(string? dir = null)
    {
        dir ??= ModelDir; var m = Path.Combine(dir, Models.MetaClipTextBody.File); var t = Path.Combine(dir, "sentencepiece.bpe.model");
        if (!File.Exists(m) || !File.Exists(t) || !File.Exists(Clip.TablePathNextTo(m))) throw new FileNotFoundException($"the MetaCLIP text tower (body, token table, tokenizer) is not in {dir}");
        return (m, t);
    }

    /// <summary>Gets what is missing into <see cref="ModelDir"/>: the tokenizer from the store's model folder, the body and the token table from their pinned URLs (sha256 checked).</summary>
    public static async Task<(string Model, string Tokenizer)> EnsureLocalAsync(IStore store, string modelPrefix, CancellationToken ct)
    {
        Directory.CreateDirectory(ModelDir);
        var tokPath = Path.Combine(ModelDir, "sentencepiece.bpe.model");
        if (!File.Exists(tokPath)) { await store.DownloadToFileAsync(modelPrefix + "sentencepiece.bpe.model", tokPath + ".part", ct); File.Move(tokPath + ".part", tokPath, true); }
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        foreach (var m in Models.ClipText)
        {
            var path = Path.Combine(ModelDir, m.File); if (File.Exists(path)) continue;
            var sw = Stopwatch.StartNew(); await Fetch.VerifiedAsync(http, m.Url, path, m.Sha256, ct);
            Log.Info($"clip: {m.File} downloaded ({new FileInfo(path).Length / 1048576.0:0} MB) in {sw.Elapsed.TotalSeconds:0.0}s");
        }
        return LocalPaths();
    }

    readonly SemaphoreSlim gate = new(1, 1);
    Microsoft.ML.OnnxRuntime.InferenceSession? text; Microsoft.ML.Tokenizers.SentencePieceTokenizer? tok; Clip.TokenTable? table;

    public async Task<float[]> EmbedAsync(string q, CancellationToken ct)
    {
        if (text == null || tok == null)
        {
            await gate.WaitAsync(ct);
            try
            {
                if (text == null || tok == null)
                {
                    var (model, tokPath) = await EnsureLocalAsync(store, modelPrefix, ct);
                    tok = Clip.LoadTokenizer(tokPath); table = new Clip.TokenTable(Clip.TablePathNextTo(model));
                    var so = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = Math.Max(1, threads), GraphOptimizationLevel = Microsoft.ML.OnnxRuntime.GraphOptimizationLevel.ORT_ENABLE_ALL };
                    text = new Microsoft.ML.OnnxRuntime.InferenceSession(model, so);   // CPU: the CUDA provider stays with the stages
                }
            }
            finally { gate.Release(); }
        }
        return Clip.EmbedText(text, table!, tok, q);
    }
}

/// <summary>
/// Text-to-image search over the clip segments on the check server (owner design 2026-12-10): the text tower on the CPU, a codes scan over every codes segment (<see cref="ClipCodesScan"/>, top K by the asymmetric sign code score),
/// then the full vectors of those K frames from the vectors segments (ranged reads, coalesced per drama block) for the exact score, best first. A search stays inside <see cref="OpBudget"/> store operations (the check step's
/// max-per-step 80): its block-list reads and the scan's range reads are counted, and the rerank gets what is left, best candidates' dramas first; a candidate whose drama does not fit is dropped and the answer says so.
/// There is no `exact` mode here: it would read every vector (about 1 KB a frame), far beyond the step's operations; `indexnode clip search --exact` does it on a local copy.
/// </summary>
public sealed class ClipSegmentSearch(IStore store, ClipSegmentLayout layout, Func<string, CancellationToken, Task<float[]>> embed)
{
    public const int MaxK = 200;
    public int OpBudget { get; init; } = 80;
    public int Rerank { get; init; } = 200;
    public int ReadParallel { get; init; } = 8;
    /// <summary>Rows further apart than this (in frames) are read with separate ranges; each range is one operation.</summary>
    public int GapRows { get; init; } = 256;
    /// <summary>The most one rerank read takes when ranges are merged to fit the step's operations.</summary>
    public int StepMargin { get; init; } = 8;
    public long MaxRangeBytes { get; init; } = 16L << 20;
    /// <summary>The rerank's range buffers (at most 16 MiB each, 8 kept = ReadParallel); ArrayPool.Shared keeps nothing over 1 MiB.</summary>
    static readonly System.Buffers.ArrayPool<byte> RerankPool = System.Buffers.ArrayPool<byte>.Create(16 << 20, 8);
    public ClipSegmentIndex Index { get; init; } = new(store, layout);
    public ClipCodesScan Scan { get; init; } = new(store);
    long searches, stale;

    public sealed record Timings(double TextMs, double ListMs, double ScanMs, double RerankMs, double TotalMs, int ListOps, int ScanReads, int RerankReads, int Ops, int Candidates, int Reranked, int DroppedDramas, long ScanBytes, long RerankBytes, int Records, int Missing);

    public async Task<JsonObject> SearchAsync(string q, int k, int perDrama, CancellationToken ct, int? rerank = null)
    {
        if (string.IsNullOrWhiteSpace(q)) throw new ArgumentException("q is empty");
        if (q.Length > 500) throw new ArgumentException("q is too long");
        k = Math.Clamp(k, 1, MaxK); perDrama = Math.Max(0, perDrama);
        int rr = Math.Clamp(rerank ?? Rerank, k, MaxK);
        var sw = Stopwatch.StartNew();
        var v = await embed(q, ct); double textMs = sw.Elapsed.TotalMilliseconds;
        var dropped = new HashSet<string>();   // segments a search gave up on (gone, or moved under it twice): never a request failure
        for (int attempt = 0; ; attempt++)
        {
            try { return await OnceAsync(q, k, perDrama, rr, v, textMs, sw, false, dropped, ct); }
            catch (ScanStaleException e) when (attempt < 4 || (e.Blob != null && !dropped.Contains(e.Blob)))
            {
                Interlocked.Increment(ref stale); Index.Invalidate(e.Blob);
                if (attempt >= 1 && e.Blob != null) { dropped.Add(e.Blob); Log.Info("serve: clip search: " + e.Message + "; its hits are left out of this search"); }
                else Log.Info("serve: clip search: " + e.Message + "; listing that segment again");
            }
        }
    }

    async Task<JsonObject> OnceAsync(string q, int k, int perDrama, int rr, float[] v, double textMs, Stopwatch sw, bool refresh, HashSet<string> skip, CancellationToken ct)
    {
        double t0 = sw.Elapsed.TotalMilliseconds;
        // the block lists (a cache fill, one Get Block List a segment when older than the TTL) are read outside the step, like the codes scan's reads: their number grows with the segments, not with the query
          SegInfo[] codes; int fetched; using (StoreMeter.Current.OutsideStep()) (codes, fetched) = await Index.AllAsync(ClipKind.Codes, refresh, ct); int listOps = fetched;
          if (skip.Count > 0) codes = codes.Where(s => !skip.Contains(s.Blob)).ToArray();
        double listMs = sw.Elapsed.TotalMilliseconds - t0; double t1 = sw.Elapsed.TotalMilliseconds;
        var loose = codes.Where(s => s.Loose).ToList(); List<(SegInfo Old, BlockList? Now)> pre = [];
        ClipCodesScan.Found found; ScanInfo info;
        try { (found, info) = await Scan.NearestAsync(codes, ClipCodes.Lut(v, Clip.Dim), rr, ct); }
        catch (Exception e) when (loose.Count > 0 && e is InvalidDataException or IOException && e is not ScanStaleException)
        {
            // an open segment replaced in place (a block moved or shrank) can make a read by length come up short: those segments are the ones to scan again, the rest give their hits now
            pre = await ChangedAsync(loose, ct); if (pre.Count == 0) throw;
            Log.Info("serve: clip search: a read failed (" + e.Message + ") on a segment that was replaced in place; scanning it again");
            var keep = codes.Where(s => !pre.Any(c => c.Old.Blob == s.Blob)).ToArray();
            (found, info) = keep.Length > 0 ? await Scan.NearestAsync(keep, ClipCodes.Lut(v, Clip.Dim), rr, ct) : (new ClipCodesScan.Found([], 0, 0), new ScanInfo(0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        }
        double scanMs = sw.Elapsed.TotalMilliseconds - t1; double t2 = sw.Elapsed.TotalMilliseconds;
        // Snapshot by length: the open segments were read without If-Match, [0, length) as the block list had it. Appends do not change those bytes; an in-place replace (re-code, removal) does, so each is checked once against a fresh block list, and a segment that differs is scanned again once;
        // when it moved again it is left out of this search (logged). A search never fails because writers append.
        int rescanned = 0, leftOut = 0;
        if (loose.Count > 0)
        {
            var changed = pre.Concat(await ChangedAsync(loose.Where(s => !pre.Any(c => c.Old.Blob == s.Blob)).ToList(), ct)).ToList(); listOps += loose.Count;
            if (changed.Count > 0)
            {
                var lut = ClipCodes.Lut(v, Clip.Dim); var again = new List<SegInfo>(); var gone = new HashSet<string>(changed.Select(c => c.Old.Blob));
                foreach (var (old, bl) in changed)
                {
                    if (bl == null) { leftOut++; Log.Info($"serve: clip search: {old.Blob} is gone; left out"); continue; }
                    var uploads = old.Blocks.Select(b => b.Upload).ToHashSet(); var fresh = SegInfo.From(old.Blob, bl);
                    again.Add(fresh.WithBlocks(fresh.Blocks.Where(b => uploads.Contains(b.Upload)).ToArray()).AsLoose(true));
                }
                var add = new List<ClipCand>(); int records = found.Records, missingRecs = found.Missing;
                if (again.Count > 0)
                {
                    rescanned = again.Count; var (f2, i2) = await Scan.NearestAsync(again.ToArray(), lut, rr, ct); info = i2; listOps += again.Count;
                    var changed2 = (await ChangedAsync(again, ct)).Select(c => c.Old.Blob).ToHashSet();
                    foreach (var b in changed2) { leftOut++; Log.Info($"serve: clip search: {b} moved again during its second scan; left out"); }
                    add = f2.Top.Where(c => !changed2.Contains(c.CodesBlob)).ToList();
                }
                Log.Info($"serve: clip search: {changed.Count} open segment(s) were replaced in place during the scan: {rescanned} scanned again, {leftOut} left out");
                var merged = found.Top.Where(c => !gone.Contains(c.CodesBlob)).Concat(add).OrderByDescending(c => c.Score).ThenBy(c => c.Upload, StringComparer.Ordinal).ThenBy(c => c.Row).Take(rr).ToList();
                found = new ClipCodesScan.Found(merged, records, missingRecs);
            }
        }
        var cands = found.Top;

        // the vectors segments that hold candidates: their block lists (cached), then one read per run of rows of a drama's block
        var vecBlobOf = (ClipCand c) => layout.VectorsOf(c.CodesBlob, c.VectorsSeg);
        var segsNeeded = cands.Select(vecBlobOf).Distinct().ToList();
        var vecInfos = new Dictionary<string, SegInfo>();
        using (StoreMeter.Current.OutsideStep())
            foreach (var r in await Task.WhenAll(segsNeeded.Select(async s => (s, (await Index.GetAsync(s, refresh, ct))))))
            { vecInfos[r.s] = r.Item2.Info; if (r.Item2.Fetched) listOps++; }
        int left = OpBudget - StepMargin;   // in the step: the rerank's reads (+ the segments.json state read and a few spare); lists and the scan are outside it
        int rowBytes = Clip.Dim * 2;
        // Every candidate is a row at an absolute byte offset of a vectors segment. Rows of one segment are merged into ranges (gap allowance GapRows rows); when there are still more ranges than the step has operations
        // left, the cheapest gaps (fewest bytes) are merged too, up to MaxRangeBytes a read. So the reads are bounded by the segments the candidates touch, not by how many dramas the top K spans.
        var items = new List<(ClipCand C, SegInfo Seg, long Off)>(); var noBlock = new HashSet<string>();
        var relisted = new HashSet<string>();
        foreach (var c in cands)
        {
            var vb = vecBlobOf(c); var seg = vecInfos[vb]; var blk = seg.Find(c.Upload);
            if (blk == null && relisted.Add(vb))   // appended after the listing: the block list is read again once
            {
                Index.Invalidate(vb); using (StoreMeter.Current.OutsideStep()) { var (ni, fe) = await Index.GetAsync(vb, true, ct); vecInfos[vb] = ni; if (fe) listOps++; }
                seg = vecInfos[vb]; blk = seg.Find(c.Upload);
            }
            else if (blk == null && vecInfos[vb].Find(c.Upload) is { } b2) { seg = vecInfos[vb]; blk = b2; }
            if (blk == null) { noBlock.Add(c.Upload); continue; }   // its vectors are still not there: no rerank for it   // its vectors are not there (yet): no rerank for it
            items.Add((c, seg, blk.Off + ClipRecord.HeaderBytes + (long)c.Row * rowBytes));
        }
        int dropped = noBlock.Count;
        var ranges = new List<(SegInfo Seg, long From, long To)>();
        foreach (var g in items.GroupBy(i => i.Seg.Blob))
        {
            var seg = g.First().Seg; int cur = -1;
            foreach (var it in g.OrderBy(i => i.Off))
            {
                if (cur >= 0 && it.Off - ranges[cur].To <= (long)GapRows * rowBytes) ranges[cur] = (seg, ranges[cur].From, Math.Max(ranges[cur].To, it.Off + rowBytes));
                else { ranges.Add((seg, it.Off, it.Off + rowBytes)); cur = ranges.Count - 1; }
            }
        }
        while (ranges.Count > Math.Max(1, left))
        {
            int best = -1; long bestGap = long.MaxValue;
            for (int i = 0; i + 1 < ranges.Count; i++)
            {
                if (ranges[i].Seg.Blob != ranges[i + 1].Seg.Blob || ranges[i + 1].To - ranges[i].From > MaxRangeBytes) continue;
                long gap = ranges[i + 1].From - ranges[i].To; if (gap < bestGap) { bestGap = gap; best = i; }
            }
            if (best < 0) break;
            ranges[best] = (ranges[best].Seg, ranges[best].From, ranges[best + 1].To); ranges.RemoveAt(best + 1);
        }
        // the ranges holding the best candidates are read inside the step; what still does not fit is read outside it ("clip-rerank", like the codes scan: still counted per minute)
        var ordered = ranges.Select(r => (R: r, Items: items.Where(i => i.Seg.Blob == r.Seg.Blob && i.Off >= r.From && i.Off < r.To).ToList())).OrderByDescending(x => x.Items.Max(i => i.C.Score)).ToList();
        var exact = new ConcurrentBag<(ClipCand C, float Score)>(); long rerankBytes = 0; int reads = 0, outsideReads = 0;
        using var gate = new SemaphoreSlim(Math.Max(1, ReadParallel));
        Task ReadRange(((SegInfo Seg, long From, long To) R, List<(ClipCand C, SegInfo Seg, long Off)> Items) x) => Task.Run(async () =>
        {
            await gate.WaitAsync(ct);
            try
            {
                int len = (int)(x.R.To - x.R.From);
                // 2026-12-16: read into a rented buffer (private pool) instead of a new array per range: the rerank's ranges were LOH garbage at once
                var rent = RerankPool.Rent(len);
                try
                {
                    var rd = await store.GetRangeIntoAsync(x.R.Seg.Blob, x.R.From, rent.AsMemory(0, len), null, ct);   // by length, no If-Match: appends do not change the bytes before the length the listing knew
                    Interlocked.Increment(ref reads);
                    if (rd.Count != len) { Log.Info($"serve: clip search: {x.R.Seg.Blob} has no bytes at {x.R.From} (+{len}); those candidates are skipped"); return; }
                    Interlocked.Add(ref rerankBytes, len);
                    foreach (var it in x.Items)
                    {
                        var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(rent.AsSpan((int)(it.Off - x.R.From), rowBytes)); float acc = 0;
                        for (int d = 0; d < Clip.Dim; d++) acc += (float)row[d] * v[d];
                        exact.Add((it.C, acc));
                    }
                }
                finally { RerankPool.Return(rent); }
            }
            finally { gate.Release(); }
        }, ct);
        var inside = ordered.Take(Math.Max(0, left)).Select(ReadRange).ToList();
        await Task.WhenAll(inside);
        var rest = ordered.Skip(Math.Max(0, left)).ToList(); outsideReads = rest.Count;
        if (rest.Count > 0) using (StoreMeter.Current.OutsideStep()) await Task.WhenAll(rest.Select(ReadRange).ToList());
        double rerankMs = sw.Elapsed.TotalMilliseconds - t2;

        var taken = new Dictionary<string, int>(); var hits = new JsonArray();
        foreach (var (c, score) in exact.OrderByDescending(x => x.Score).ThenBy(x => x.C.Upload, StringComparer.Ordinal).ThenBy(x => x.C.Row))
        {
            if (perDrama > 0 && taken.GetValueOrDefault(c.Upload) >= perDrama) continue;
            taken[c.Upload] = taken.GetValueOrDefault(c.Upload) + 1; var f = c.Frame;
            hits.Add(new JsonObject
            {
                ["upload"] = c.Upload, ["t"] = Math.Round(f.T, 2), ["timestamp"] = SheetCommand.Clock(f.T), ["score"] = Math.Round(score, 4), ["codeScore"] = Math.Round(c.Score, 4),
                ["frame"] = $"/v1/clip/frame?upload={c.Upload}&chunk={FrameChunks.Name((int)f.Chunk)}&off={f.Off}&len={f.Len}", ["url"] = $"https://www.youtube.com/watch?v={c.Upload}&t={(int)f.T}s",
            });
            if (hits.Count >= k) break;
        }
        Interlocked.Increment(ref searches);
        int ops = listOps + info.Reads + reads; double total = sw.Elapsed.TotalMilliseconds;
        var tm = new Timings(textMs, listMs, scanMs, rerankMs, total, listOps, info.Reads, reads, ops, cands.Count, exact.Count, dropped, info.Bytes, rerankBytes, found.Records, found.Missing);
        Log.Info($"serve: clip search {q.Length} chars: text {textMs:0} ms, lists {listOps}, scan {scanMs:0} ms ({info.Reads} reads, {info.Bytes / 1048576.0:0} MB, {found.Records} dramas), rerank {rerankMs:0} ms ({reads} reads, {exact.Count} of {cands.Count} candidates), {ops} ops, total {total:0} ms");
        return new JsonObject
        {
            ["q"] = q, ["k"] = k, ["mode"] = "codes", ["rerank"] = rr, ["dramas"] = found.Records, ["hits"] = hits,
            ["timings"] = new JsonObject
            {
                ["textMs"] = Math.Round(tm.TextMs, 1), ["listMs"] = Math.Round(tm.ListMs, 1), ["scanMs"] = Math.Round(tm.ScanMs, 1), ["rerankMs"] = Math.Round(tm.RerankMs, 1), ["totalMs"] = Math.Round(tm.TotalMs, 1),
                ["storeOps"] = tm.Ops, ["opBudget"] = OpBudget, ["listOps"] = tm.ListOps, ["scanReads"] = tm.ScanReads, ["rerankReads"] = tm.RerankReads, ["rerankOutsideStep"] = outsideReads, ["scanMB"] = Math.Round(tm.ScanBytes / 1048576.0, 1), ["rerankMB"] = Math.Round(tm.RerankBytes / 1048576.0, 2),
                ["candidates"] = tm.Candidates, ["reranked"] = tm.Reranked, ["droppedDramas"] = tm.DroppedDramas, ["rescanned"] = rescanned, ["leftOut"] = leftOut, ["missingRecords"] = tm.Missing, ["scan"] = info.Scan, ["batch"] = info.Batch,
            },
        };
    }

    /// <summary>The loose segments whose block list no longer starts with the one the scan used (an in-place replace), or that vanished (list null): one Get Block List each, in parallel.</summary>
    async Task<List<(SegInfo Old, BlockList? Now)>> ChangedAsync(List<SegInfo> segs, CancellationToken ct)
    {
        using var _ = StoreMeter.Current.OutsideStep(); var now = await Task.WhenAll(segs.Select(async s => (s, bl: await store.GetBlockListAsync(s.Blob, ct))));
        var res = new List<(SegInfo, BlockList?)>();
        foreach (var (s, bl) in now)
        {
            if (bl == null) { res.Add((s, null)); continue; }
            var cur = SegInfo.From(s.Blob, bl).Blocks; var was = s.Full;
            bool same = cur.Length >= was.Length; for (int i = 0; same && i < was.Length; i++) same = cur[i] == was[i];
            if (!same) res.Add((s, bl));
        }
        return res;
    }

    public JsonObject Counters() => new() { ["searches"] = Interlocked.Read(ref searches), ["staleRetries"] = Interlocked.Read(ref stale), ["listGets"] = Index.ListGets, ["cache"] = Index.Stats.ToString(), ["scan"] = Scan.Health() };
}

/// <summary>The serve command's wiring of the clip search: the segments' folder (env INDEXNODE_CLIP_PREFIX or --clip-prefix, default index/search/clip/), the segment count and the text tower's model folder (--clip-model-prefix).</summary>
public static class ClipServing
{
    public static ClipSegmentLayout LayoutOf(Paths paths, Args a) => new(a.Get("clip-prefix") ?? ClipSegmentLayout.DefaultPrefix(paths), a.Get("clip-cap-mb") is { } n ? long.Parse(n) << 20 : ClipSegmentLayout.DefaultCapBytes, null, ClipSegmentLayout.DefaultNode(a.Get("node-name") ?? a.Get("node")));
    public static ClipSegmentSearch Create(IStore store, Paths paths, Args a, int threads)
    {
        var layout = LayoutOf(paths, a);
        var enc = new ClipTextEncoder(store, threads, a.Get("clip-model-prefix") ?? ClipTextEncoder.TestModelPrefix);
        Console.WriteLine($"serve: clip search over {layout.Prefix} (a node's own open segments, cap {layout.CodesCap >> 20} MB), text tower from {a.Get("clip-model-prefix") ?? ClipTextEncoder.TestModelPrefix}");
        return new ClipSegmentSearch(store, layout, enc.EmbedAsync) { Scan = new ClipCodesScan(store) { Threads = threads, OpBudget = a.Get("clip-op-budget") is { } ob ? int.Parse(ob) : 80 }, OpBudget = a.Get("clip-op-budget") is { } ob2 ? int.Parse(ob2) : 80 };
    }
}
