using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>0.13.181: one frame of the k nearest by code, with what the reads after the scan need (where its vector is in the upload's frames file, its time), so nothing of the log is kept after the scan.</summary>
public sealed record CodeHit(int Upload, int Row, int Dist, uint Offset, float Time);

/// <summary>0.13.181: what one request saw of its scan.</summary>
public sealed record CodesScanInfo(long Scan, double QueueMs, double ScanMs, int Batch, int Reads, long Bytes, long Length, int Parts, int Missing, double ReadWaitMs = 0, double CompareMs = 0, double CopyMs = 0, double ReadMs = 0);

/// <summary>
/// 0.13.181 (owner 2026-12-10): the frame codes flavor of <see cref="BatchedBlobScan{TReq,TRes}"/>: the codes scanned straight from the log in standard blob, no local copy. A request names its index version,
/// its query codes and k; the scan reads the parts its uploads point at (per mean version and segment) and keeps each query's k nearest exactly as <see cref="FrameCodesView.NearestMany"/> does:
/// (distance, upload, row) order, every tie at the cut kept until the final sort.
/// </summary>
public sealed class StreamedCodesScan(IStore store, Paths paths)
{
    /// <summary>The process's scanner when `serve` streams the codes (null: the mmap view of the local copy).</summary>
    public static StreamedCodesScan? Current { get; set; }

    public int ChunkBytes { get; init; } = 64 << 20;
    public int InFlight { get; init; } = DefaultInFlight;
    /// <summary>0.13.204: reads in flight per scan, 8 unless env INDEXNODE_CODES_IN_FLIGHT says otherwise (16 reads faster alone, 659 -> 986 MB/s here, but each in-flight chunk is 64 MB of memory and under load the server's cores and memory are shared, so the server is tuned by env, not by a new default).</summary>
    public const int DefaultInFlight = 8;
    /// <summary>The in-flight count to use: the command-line value (--codes-in-flight), else env INDEXNODE_CODES_IN_FLIGHT, else <see cref="DefaultInFlight"/>; a value that is not a whole number from 1 to 64 is ignored.</summary>
    public static int InFlightFrom(string? arg)
    {
        foreach (var s in new[] { arg, Environment.GetEnvironmentVariable("INDEXNODE_CODES_IN_FLIGHT") })
            if (int.TryParse(s?.Trim(), out var n) && n is >= 1 and <= 64) return n;
        return DefaultInFlight;
    }
    /// <summary>2026-12-13: the compare's workers (serve option codes-compare-threads; default every logical core).</summary>
    public int Threads { get; init; } = Math.Max(1, Environment.ProcessorCount);
    /// <summary>Rows a worker takes at a time (one part is at most 50,000 rows).</summary>
    public const int UnitRows = 4096;
    /// <summary>Rows compared against all queries before the next rows: 256 x 64 B = 16 KB, inside the L1 cache.</summary>
    public const int TileRows = 256;
    public int Retries { get; init; } = 2;
    /// <summary>2026-12-13: reads only, no compare (the store's read rate alone); the hits are empty. Tests and the bench.</summary>
    public bool CompareOff { get; init; }
    /// <summary>A part is at most 50,000 frames (3.6 MB) and its header.</summary>
    public const int MaxPartBytes = 4 << 20;
    /// <summary>Tests: called with the scan number when a scan starts (after its batch is taken), before any read.</summary>
    public Func<long, Task>? OnScanStart { get; init; }

    public sealed record Query(SearchData Idx, IReadOnlyList<ulong[]> Qs, int K, int Exclude, Func<string, bool>? Skip);
    public sealed record Found(List<CodeHit>[] Hits, int Parts, int Missing);

    readonly object gate = new();
    BatchedBlobScan<Query, Found>? loop;
    BatchedBlobScan<Query, Found> Loop { get { lock (gate) return loop ??= new(store, "codes", batch => new Pass(batch, paths, Math.Max(1, Threads))) { ChunkBytes = ChunkBytes, InFlight = InFlight, Retries = Retries, CompareOff = CompareOff, OnScanStart = OnScanStart }; } }

    public int Waiting => Loop.Waiting;
    public JsonObject Health() => Loop.Health();
    /// <summary>2026-12-16: the scan's buffers and batch state (see <see cref="BatchedBlobScan{TReq,TRes}.MemoryHolders"/>).</summary>
    public IEnumerable<MemoryHolder> MemoryHolders() { lock (gate) { if (loop == null) return []; } return Loop.MemoryHolders(); }

    /// <summary>The <paramref name="k"/> nearest frames of each query code, from the next scan. <paramref name="exclude"/>: an upload index left out; <paramref name="skip"/>: upload ids left out.</summary>
    public async Task<(List<CodeHit>[] Hits, CodesScanInfo Info)> NearestAsync(SearchData idx, IReadOnlyList<ulong[]> qs, int k, CancellationToken ct, int exclude = -1, Func<string, bool>? skip = null)
    {
        var (f, i) = await Loop.EnqueueAsync(new Query(idx, qs, k, exclude, skip), ct);
        return (f.Hits, new CodesScanInfo(i.Scan, i.QueueMs, i.ScanMs, i.Batch, i.Reads, i.Bytes, i.Length, f.Parts, f.Missing, i.ReadWaitMs, i.CompareMs, i.CopyMs, i.ReadMs));
    }

    /// <summary>Per stripe and request and query: the candidates and the threshold.</summary>
    sealed class Lane(int queries, int k)
    {
        public readonly List<CodeHit>[] Mine = Enumerable.Range(0, queries).Select(_ => new List<CodeHit>(4 * k + 64)).ToArray();
        public readonly int[] Thr = Enumerable.Repeat(int.MaxValue, queries).ToArray();
        /// <summary>The size of Mine[q] that triggers the next cut of the candidates.</summary>
        public readonly int[] Lim = Enumerable.Repeat(4 * k, queries).ToArray();
    }

    /// <summary>One scan of the frame codes for one batch.</summary>
    sealed unsafe class Pass : IScanPass<Found>
    {
        readonly IReadOnlyList<Query> batch; readonly int threads;
        readonly bool[][] skipped, found; readonly Lane[][] lanes;
        readonly List<(int Req, int Upload)> items = [];   // a record's tag: which request's which upload
        int parts;
        public IReadOnlyList<ScanBlob> Blobs { get; }
        /// <summary>An estimate: per worker, request and query the candidate list's capacity (8 B a slot) and its hits (a CodeHit is 40 B), the flags and the planned records (16 B each).</summary>
        public (long Bytes, long Items) State
        {
            get
            {
                long b = 0, items = 0;
                foreach (var worker in lanes) foreach (var l in worker) foreach (var m in l.Mine) { b += 24 + 8L * m.Capacity + 40L * m.Count; items += m.Count; }
                foreach (var f in found) b += f.Length; foreach (var sk in skipped) b += sk.Length;
                foreach (var bl in Blobs) { b += 16L * bl.Records.Count; items += bl.Records.Count; }
                return (b + 24L * this.items.Count, items);
            }
        }
        public int HeaderBytes => FrameCodes.Fixed;
        public int MaxRecordBytes => MaxPartBytes;
        public int RecordLength(ReadOnlySpan<byte> at) => FrameCodes.LengthAt(at);

        public Pass(IReadOnlyList<Query> batch, Paths paths, int threads)
        {
            this.batch = batch; this.threads = threads;
            skipped = batch.Select(r => r.Idx.Uploads.Select((u, i) => i == r.Exclude || (r.Skip != null && r.Skip(u.Id))).ToArray()).ToArray();
            found = batch.Select(r => new bool[r.Idx.Uploads.Count]).ToArray();
            lanes = Enumerable.Range(0, threads).Select(_ => batch.Select(r => new Lane(r.Qs.Count, r.K)).ToArray()).ToArray();
            var byName = new SortedDictionary<string, List<ScanRecord>>(StringComparer.Ordinal);   // every request keeps its own version (and mean version); one is the usual case
            for (int ri = 0; ri < batch.Count; ri++)
            {
                var idx = batch[ri].Idx;
                for (int ui = 0; ui < idx.Uploads.Count; ui++)
                {
                    if (skipped[ri][ui] || FrameCodes.ParsePointer(idx.Uploads[ui].Codes) is not { } p) continue;
                    var name = FrameCodes.Segment(paths, idx.MeanVersion, p.Segment);
                    if (!byName.TryGetValue(name, out var l)) byName[name] = l = [];
                    int tag = items.Count; items.Add((ri, ui));
                    foreach (var o in p.Offsets) l.Add(new ScanRecord(o, tag));
                }
            }
            Blobs = byName.Select(kv => new ScanBlob(kv.Key, kv.Value)).ToList();
        }

        public void Scan(byte[] buf, IReadOnlyList<RecordAt> records)
        {
            var here = new List<(int Off, int DataOff, int Count, int First, int Req, int Upload)>();
            foreach (var r in records)
            {
                var (ri, ui) = items[r.Tag]; var up = batch[ri].Idx.Uploads[ui];
                var h = FrameCodes.Head(buf.AsSpan(r.Off, r.Len));
                if (h.Id == up.Id && h.Sha == up.Sha) { here.Add((r.Off, h.DataOff, h.Count, h.First, ri, ui)); found[ri][ui] = true; }
                else Log.Info($"codes scan: {up.Id}: the entry at {up.Codes} is for {h.Id}, not this upload: treated as missing");
            }
            parts += here.Count;
            if (here.Count == 0) return;
            // 2026-12-13: the compare of a buffer by every worker. The buffer's parts are cut into units of at most UnitRows rows, handed out one at a time (a worker that is done takes the next, so a buffer of one part
            // still uses every core); inside a unit the rows go TileRows at a time (the tile's codes stay in the L1 cache) against every query of the request. Each worker keeps its own candidates and thresholds
            // (lanes[worker]); the lanes are merged by Result, which sorts by (distance, upload, row): the k nearest do not depend on who compared what.
            var units = new List<(int Part, int Row, int Count)>();
            for (int pi = 0; pi < here.Count; pi++) for (int r0 = 0; r0 < here[pi].Count; r0 += UnitRows) units.Add((pi, r0, Math.Min(UnitRows, here[pi].Count - r0)));
            int workers = Math.Min(threads, units.Count), next = -1;
            Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, s =>
            {
                var hist = new int[FrameCodes.CodeBytes * 8 + 1];
                fixed (byte* b0 = buf)
                {
                    int u;
                    while ((u = Interlocked.Increment(ref next)) < units.Count)
                    {
                        var (pi, r0, n) = units[u]; var p = here[pi]; var r = batch[p.Req]; var lane = lanes[s][p.Req]; int k = r.K; if (k <= 0) continue;
                        byte* d = b0 + p.Off + p.DataOff; byte* offs = d + (long)p.Count * FrameCodes.CodeBytes; byte* times = offs + (long)p.Count * 4;
                        for (int t0 = 0; t0 < n; t0 += TileRows)
                        {
                            int tn = Math.Min(TileRows, n - t0); int rowBase = r0 + t0; byte* c0 = d + (long)rowBase * FrameCodes.CodeBytes;
                            for (int qi = 0; qi < r.Qs.Count; qi++)
                            {
                                var q = r.Qs[qi]; ulong q0 = q[0], q1 = q[1], q2 = q[2], q3 = q[3], q4 = q[4], q5 = q[5], q6 = q[6], q7 = q[7]; int t = lane.Thr[qi], lim = lane.Lim[qi]; var m = lane.Mine[qi]; byte* c = c0;
                                for (int row = rowBase; row < rowBase + tn; row++, c += FrameCodes.CodeBytes)
                                {
                                    int dist = FrameCodesUpload.Dist(c, q0, q1, q2, q3, q4, q5, q6, q7);
                                    if (dist > t) continue;
                                    m.Add(new CodeHit(p.Upload, p.First + row, dist, Unsafe.ReadUnaligned<uint>(offs + 4L * row), Unsafe.ReadUnaligned<float>(times + 4L * row)));
                                    if (m.Count > lim)
                                    {
                                        Array.Clear(hist); foreach (var h in m) hist[h.Dist]++;
                                        int tt = 0, cum = 0; while (tt < hist.Length - 1 && cum + hist[tt] < k) { cum += hist[tt]; tt++; }
                                        m.RemoveAll(h => h.Dist > tt); t = tt;
                                        lim = Math.Max(4 * k, 2 * m.Count);   // 2026-12-13: with many ties at the cut (a flat or repeated frame) m stays over 4k: the next cut waits until it doubles, not for every add
                                    }
                                }
                                lane.Thr[qi] = t; lane.Lim[qi] = lim;
                            }
                        }
                    }
                }
            });
        }

        public Found Result(int ri, ScanInfo info)
        {
            var r = batch[ri]; var res = new List<CodeHit>[r.Qs.Count];
            for (int qi = 0; qi < res.Length; qi++)
                res[qi] = r.K <= 0 ? [] : lanes.SelectMany(l => l[ri].Mine[qi]).OrderBy(h => h.Dist).ThenBy(h => h.Upload).ThenBy(h => h.Row).Take(r.K).ToList();
            int missing = 0; for (int ui = 0; ui < found[ri].Length; ui++) if (!found[ri][ui] && !skipped[ri][ui] && r.Idx.Uploads[ui].Codes != null) missing++;
            return new Found(res, parts, missing);
        }
    }
}
