using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>0.13.181: one frame of the k nearest by code, with what the reads after the scan need (where its vector is in the upload's frames file, its time), so nothing of the log is kept after the scan.</summary>
public sealed record CodeHit(int Upload, int Row, int Dist, uint Offset, float Time);

/// <summary>0.13.181: what one request saw of its scan.</summary>
public sealed record CodesScanInfo(long Scan, double QueueMs, double ScanMs, int Batch, int Reads, long Bytes, long Length, int Parts, int Missing, double ReadWaitMs = 0, double CompareMs = 0, double CopyMs = 0);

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
    public int InFlight { get; init; } = 8;
    public int Threads { get; init; } = Math.Max(1, Environment.ProcessorCount);
    public int Retries { get; init; } = 2;
    /// <summary>A part is at most 50,000 frames (3.6 MB) and its header.</summary>
    public const int MaxPartBytes = 4 << 20;
    /// <summary>Tests: called with the scan number when a scan starts (after its batch is taken), before any read.</summary>
    public Func<long, Task>? OnScanStart { get; init; }

    public sealed record Query(SearchData Idx, IReadOnlyList<ulong[]> Qs, int K, int Exclude, Func<string, bool>? Skip);
    public sealed record Found(List<CodeHit>[] Hits, int Parts, int Missing);

    readonly object gate = new();
    BatchedBlobScan<Query, Found>? loop;
    BatchedBlobScan<Query, Found> Loop { get { lock (gate) return loop ??= new(store, "codes", batch => new Pass(batch, paths, Math.Max(1, Threads))) { ChunkBytes = ChunkBytes, InFlight = InFlight, Retries = Retries, OnScanStart = OnScanStart }; } }

    public int Waiting => Loop.Waiting;
    public JsonObject Health() => Loop.Health();

    /// <summary>The <paramref name="k"/> nearest frames of each query code, from the next scan. <paramref name="exclude"/>: an upload index left out; <paramref name="skip"/>: upload ids left out.</summary>
    public async Task<(List<CodeHit>[] Hits, CodesScanInfo Info)> NearestAsync(SearchData idx, IReadOnlyList<ulong[]> qs, int k, CancellationToken ct, int exclude = -1, Func<string, bool>? skip = null)
    {
        var (f, i) = await Loop.EnqueueAsync(new Query(idx, qs, k, exclude, skip), ct);
        return (f.Hits, new CodesScanInfo(i.Scan, i.QueueMs, i.ScanMs, i.Batch, i.Reads, i.Bytes, i.Length, f.Parts, f.Missing, i.ReadWaitMs, i.CompareMs, i.CopyMs));
    }

    /// <summary>Per stripe and request and query: the candidates and the threshold.</summary>
    sealed class Lane(int queries, int k)
    {
        public readonly List<CodeHit>[] Mine = Enumerable.Range(0, queries).Select(_ => new List<CodeHit>(4 * k + 64)).ToArray();
        public readonly int[] Thr = Enumerable.Repeat(int.MaxValue, queries).ToArray();
    }

    /// <summary>One scan of the frame codes for one batch.</summary>
    sealed unsafe class Pass : IScanPass<Found>
    {
        readonly IReadOnlyList<Query> batch; readonly int threads;
        readonly bool[][] skipped, found; readonly Lane[][] lanes;
        readonly List<(int Req, int Upload)> items = [];   // a record's tag: which request's which upload
        int parts;
        public IReadOnlyList<ScanBlob> Blobs { get; }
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
            int stripes = Math.Min(threads, here.Count);
            Parallel.For(0, stripes, new ParallelOptions { MaxDegreeOfParallelism = stripes }, s =>
            {
                var hist = new int[FrameCodes.CodeBytes * 8 + 1];
                fixed (byte* b0 = buf)
                {
                    for (int pi = s; pi < here.Count; pi += stripes)
                    {
                        var p = here[pi]; var r = batch[p.Req]; var lane = lanes[s][p.Req]; int k = r.K; if (k <= 0) continue;
                        byte* d = b0 + p.Off + p.DataOff; byte* offs = d + (long)p.Count * FrameCodes.CodeBytes; byte* times = offs + (long)p.Count * 4;
                        for (int qi = 0; qi < r.Qs.Count; qi++)
                        {
                            var q = r.Qs[qi]; ulong q0 = q[0], q1 = q[1], q2 = q[2], q3 = q[3], q4 = q[4], q5 = q[5], q6 = q[6], q7 = q[7]; int t = lane.Thr[qi]; var m = lane.Mine[qi]; byte* c = d;
                            for (int row = 0; row < p.Count; row++, c += FrameCodes.CodeBytes)
                            {
                                int dist = FrameCodesUpload.Dist(c, q0, q1, q2, q3, q4, q5, q6, q7);
                                if (dist > t) continue;
                                m.Add(new CodeHit(p.Upload, p.First + row, dist, Unsafe.ReadUnaligned<uint>(offs + 4L * row), Unsafe.ReadUnaligned<float>(times + 4L * row)));
                                if (m.Count > 4 * k)
                                {
                                    Array.Clear(hist); foreach (var h in m) hist[h.Dist]++;
                                    int tt = 0, cum = 0; while (tt < hist.Length - 1 && cum + hist[tt] < k) { cum += hist[tt]; tt++; }
                                    m.RemoveAll(h => h.Dist > tt); t = tt;
                                }
                            }
                            lane.Thr[qi] = t;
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
