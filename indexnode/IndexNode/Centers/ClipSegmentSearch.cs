using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>One drama's block in a segment: its upload id (from the block id), where it starts in the blob and how long it is.</summary>
public sealed record SegBlock(string Upload, long Off, int Len, long Rev = 0);

/// <summary>A segment as its block list shows it: the ETag it was read under (every later read is conditional on it), its length and the dramas' blocks in order.</summary>
public sealed class SegInfo(string blob, string? etag, long length, SegBlock[] blocks)
{
    public string Blob { get; } = blob; public string? ETag { get; } = etag; public long Length { get; } = length; public SegBlock[] Blocks { get; } = blocks;
    Dictionary<string, SegBlock>? byUpload;
    public SegBlock? Find(string upload) => (byUpload ??= Blocks.ToDictionary(b => b.Upload))!.GetValueOrDefault(upload);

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

/// <summary>
/// The segment table the check server keeps in memory (owner 2026-12-11): the list of segments (a listing of the codes folder: the segments are per node, so there is no segments.json) and each segment's block list. A block list is read once and kept: every read of a segment
/// is conditional on the ETag it was listed under, so a segment that changed (a node's open one on a build, any one on a re-code or removal) fails its next read and only that segment is listed again (<see cref="Invalidate"/>). The folder is listed again at most once
/// every <see cref="StateTtl"/> (and after an invalidation, or when a candidate's vectors segment is not one it knows). In steady state a search costs no list and no block-list read.
/// </summary>
public sealed class ClipSegmentIndex(IStore store, ClipSegmentLayout layout)
{
    public TimeSpan StateTtl { get; init; } = TimeSpan.FromMinutes(1);
    readonly ConcurrentDictionary<string, SegInfo> cache = new();
    long listGets; public long ListGets => Interlocked.Read(ref listGets);

    /// <summary>A segment's block list: from memory, else one Get Block List. refresh lists it again.</summary>
    public async Task<(SegInfo Info, bool Fetched)> GetAsync(string blob, bool refresh, CancellationToken ct)
    {
        if (!refresh && cache.TryGetValue(blob, out var c)) return (c, false);
        var info = SegInfo.From(blob, await store.GetBlockListAsync(blob, ct)); Interlocked.Increment(ref listGets);
        cache[blob] = info;
        return (info, true);
    }

    /// <summary>Forgets what is known of a segment that changed (null: all of them) and makes the next search list the folder again.</summary>
    public void Invalidate(string? blob)
    {
        if (blob == null) cache.Clear(); else cache.TryRemove(blob, out _);
        listAt = DateTime.MinValue;
    }

    string[]? codeBlobs; DateTime listAt;
    /// <summary>The codes segments (all nodes'), from a listing of the folder, again at most once every <see cref="StateTtl"/>.</summary>
    public async Task<(string[] Blobs, bool Fetched)> ListAsync(bool refresh, CancellationToken ct)
    {
        if (!refresh && codeBlobs != null && DateTime.UtcNow - listAt < StateTtl) return (codeBlobs, false);
        var l = await store.ListAsync(layout.Dir(ClipKind.Codes), false, false, ct); Interlocked.Increment(ref listGets);
        codeBlobs = l.Select(e => e.Name).Where(n => ClipSegmentLayout.NumberOf(n) != null && n.EndsWith(".bin", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray(); listAt = DateTime.UtcNow; return (codeBlobs, true);
    }

    public async Task<(SegInfo[] Segs, int Fetched)> AllAsync(ClipKind kind, bool refresh, CancellationToken ct)
    {
        var (names, sf) = await ListAsync(refresh, ct);
        var r = await Task.WhenAll(names.Select(n => GetAsync(n, refresh, ct)));
        return (Dedupe(r.Select(x => x.Info).ToArray()), r.Count(x => x.Fetched) + (sf ? 1 : 0));
    }

    /// <summary>A drama may have a block in more than one segment (a re-code lands in the re-coding node's own segment while an older copy stays where it was, e.g. the first copies written before the marker was kept). Only its newest block (highest revision; the later segment name on a tie) is searched, so it can never be returned twice. The segments keep their length and ETag, so reads stay conditional.</summary>
    public static SegInfo[] Dedupe(SegInfo[] segs)
    {
        var best = new Dictionary<string, (long Rev, string Blob)>();
        foreach (var s in segs) foreach (var b in s.Blocks)
                if (!best.TryGetValue(b.Upload, out var w) || b.Rev > w.Rev || b.Rev == w.Rev && string.CompareOrdinal(s.Blob, w.Blob) > 0) best[b.Upload] = (b.Rev, s.Blob);
        return segs.Select(s => s.Blocks.All(b => best[b.Upload].Blob == s.Blob) ? s : new SegInfo(s.Blob, s.ETag, s.Length, s.Blocks.Where(b => best[b.Upload].Blob == s.Blob).ToArray())).ToArray();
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
            var groups = new Dictionary<(string, string?), Group>(); var blobs = new List<ScanBlob>();
            for (int ri = 0; ri < batch.Count; ri++)
                foreach (var seg in batch[ri].Segs)
                {
                    if (seg.Blocks.Length == 0) continue;
                    if (!groups.TryGetValue((seg.Blob, seg.ETag), out var g))
                    {
                        groups[(seg.Blob, seg.ETag)] = g = new Group(seg);
                        var recs = new List<ScanRecord>(seg.Blocks.Length);
                        foreach (var b in seg.Blocks) { recs.Add(new ScanRecord(b.Off, items.Count)); items.Add((g, b)); }
                        blobs.Add(new ScanBlob(seg.Blob, recs, seg.Length, seg.ETag));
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
        for (int attempt = 0; ; attempt++)
        {
            try { return await OnceAsync(q, k, perDrama, rr, v, textMs, sw, false, ct); }
            catch (ScanStaleException e) when (attempt < 3) { Interlocked.Increment(ref stale); Index.Invalidate(e.Blob); Log.Info("serve: clip search: " + e.Message + "; listing that segment again"); }
        }
    }

    async Task<JsonObject> OnceAsync(string q, int k, int perDrama, int rr, float[] v, double textMs, Stopwatch sw, bool refresh, CancellationToken ct)
    {
        double t0 = sw.Elapsed.TotalMilliseconds;
        // the block lists (a cache fill, one Get Block List a segment when older than the TTL) are read outside the step, like the codes scan's reads: their number grows with the segments, not with the query
          SegInfo[] codes; int fetched; using (StoreMeter.Current.OutsideStep()) (codes, fetched) = await Index.AllAsync(ClipKind.Codes, refresh, ct); int listOps = fetched;
        double listMs = sw.Elapsed.TotalMilliseconds - t0; double t1 = sw.Elapsed.TotalMilliseconds;
        var (found, info) = await Scan.NearestAsync(codes, ClipCodes.Lut(v, Clip.Dim), rr, ct);
        double scanMs = sw.Elapsed.TotalMilliseconds - t1; double t2 = sw.Elapsed.TotalMilliseconds;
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
        foreach (var c in cands)
        {
            var seg = vecInfos[vecBlobOf(c)]; var blk = seg.Find(c.Upload);
            if (blk == null) { noBlock.Add(c.Upload); continue; }   // its vectors are not there (yet): no rerank for it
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
                var rd = await store.GetRangeAsync(x.R.Seg.Blob, x.R.From, len, x.R.Seg.ETag, ct);
                Interlocked.Increment(ref reads);
                if (rd.Mismatch || rd.Data == null || rd.Data.Length != len) throw new ScanStaleException($"{x.R.Seg.Blob} changed or is short at {x.R.From}", x.R.Seg.Blob);
                Interlocked.Add(ref rerankBytes, len);
                foreach (var it in x.Items)
                {
                    var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(rd.Data.AsSpan((int)(it.Off - x.R.From), rowBytes)); float acc = 0;
                    for (int d = 0; d < Clip.Dim; d++) acc += (float)row[d] * v[d];
                    exact.Add((it.C, acc));
                }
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
                ["candidates"] = tm.Candidates, ["reranked"] = tm.Reranked, ["droppedDramas"] = tm.DroppedDramas, ["missingRecords"] = tm.Missing, ["scan"] = info.Scan, ["batch"] = info.Batch,
            },
        };
    }

    public JsonObject Counters() => new() { ["searches"] = Interlocked.Read(ref searches), ["staleRetries"] = Interlocked.Read(ref stale), ["listGets"] = Index.ListGets, ["scan"] = Scan.Health() };
}

/// <summary>The serve command's wiring of the clip search: the segments' folder (env INDEXNODE_CLIP_PREFIX or --clip-prefix, default index/search/clip/), the segment count and the text tower's model folder (--clip-model-prefix).</summary>
public static class ClipServing
{
    public static ClipSegmentSearch Create(IStore store, Paths paths, Args a, int threads)
    {
        var layout = new ClipSegmentLayout(a.Get("clip-prefix") ?? ClipSegmentLayout.DefaultPrefix(paths), a.Get("clip-cap-mb") is { } n ? long.Parse(n) << 20 : ClipSegmentLayout.DefaultCapBytes, null, ClipSegmentLayout.DefaultNode(a.Get("node-name") ?? a.Get("node")));
        var enc = new ClipTextEncoder(store, threads, a.Get("clip-model-prefix") ?? ClipTextEncoder.TestModelPrefix);
        Console.WriteLine($"serve: clip search over {layout.Prefix} (a node's own open segments, cap {layout.CodesCap >> 20} MB), text tower from {a.Get("clip-model-prefix") ?? ClipTextEncoder.TestModelPrefix}");
        return new ClipSegmentSearch(store, layout, enc.EmbedAsync) { Scan = new ClipCodesScan(store) { Threads = threads, OpBudget = a.Get("clip-op-budget") is { } ob ? int.Parse(ob) : 80 }, OpBudget = a.Get("clip-op-budget") is { } ob2 ? int.Parse(ob2) : 80 };
    }
}
