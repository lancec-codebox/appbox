using System.Diagnostics;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>0.13.181: a record a scan needs: where it starts in its blob, and the flavor's own tag for it (which request and item it is for).</summary>
public readonly record struct ScanRecord(long Off, int Tag);
/// <summary>0.13.181: a blob a scan reads and the records it needs there (any order; the scan sorts them). 2026-12-10: a flavor that already knows the blob's length (a block blob's block list) names it, so the scan spends no length lookup; its ETag makes every read conditional (a blob that changed under the scan fails the read, <see cref="ScanStaleException"/>).</summary>
public sealed record ScanBlob(string Name, List<ScanRecord> Records, long? Length = null, string? ETag = null);
/// <summary>0.13.181: a record whole in the buffer handed to the flavor: its place and length in the buffer, its tag.</summary>
public readonly record struct RecordAt(int Off, int Len, int Tag);
/// <summary>0.13.181: what one request saw of its scan: the scan's number, its wait from arrival to the scan's start, the scan's time, batch size, store reads (length lookups included), bytes and the length read up to.</summary>
/// <summary>2026-12-10: a blob the scan reads by ETag changed under it; the flavor plans again from fresh listings.</summary>
public sealed class ScanStaleException(string message, string? blob = null) : IOException(message) { /// <summary>The blob whose ETag no longer matched (null: unknown).</summary>
    public string? Blob { get; } = blob; }
/// <summary>0.13.181: what one request saw of its scan: the scan's number, its wait from arrival to the scan's start, the scan's time, batch size, store reads (length lookups included), bytes and the length read up to.</summary>
public sealed record ScanInfo(long Scan, double QueueMs, double ScanMs, int Batch, int Reads, long Bytes, long Length, double ReadWaitMs = 0, double CompareMs = 0, double CopyMs = 0, double ReadMs = 0);

/// <summary>
/// 0.13.181: one scan of one batch, as a flavor makes it (frame codes now; actor vectors, text-to-image vectors later): which blobs and records to read, how long a record is from its first bytes,
/// the compare of the whole records of a buffer against the batch's queries, and each request's result at the end. <see cref="BatchedBlobScan{TReq,TRes}"/> calls <see cref="Scan"/> one buffer at a time, never concurrently.
/// </summary>
public interface IScanPass<TRes>
{
    IReadOnlyList<ScanBlob> Blobs { get; }
    /// <summary>Bytes needed at a record's start to tell its length.</summary>
    int HeaderBytes { get; }
    /// <summary>No record is longer: nothing past the last needed record's start + this is read.</summary>
    int MaxRecordBytes { get; }
    /// <summary>The length of the record starting at <paramref name="at"/> (at least <see cref="HeaderBytes"/> bytes, up to the buffer's end).</summary>
    int RecordLength(ReadOnlySpan<byte> at);
    void Scan(byte[] buf, IReadOnlyList<RecordAt> records);
    TRes Result(int request, ScanInfo info);
    /// <summary>2026-12-16: an estimate of what this pass holds (candidate lists, per-request flags, the records to read), for /v1/health's memory block; (bytes, items).</summary>
    (long Bytes, long Items) State => (0, 0);
}

/// <summary>
/// 0.13.181 (owner 2026-12-10: "one generic reader, several flavors"): the reader and the batch loop, independent of the record format. One scan runs at a time; every request waiting when a scan starts is its batch,
/// requests that arrive during a scan wait for the next. A scan reads each blob the flavor names up to its length at the scan's start (Append Info, or a HEAD for a block blob) by Get Blob with Range,
/// <see cref="ChunkBytes"/> a read, <see cref="InFlight"/> at a time, and hands the flavor the records whole in each buffer as it arrives (a record cut by a chunk edge is carried into the next buffer).
/// A read that fails is tried again (<see cref="Retries"/>); if it still fails, the scan fails its own batch only.
/// </summary>
public sealed class BatchedBlobScan<TReq, TRes>(IStore store, string flavor, Func<IReadOnlyList<TReq>, IScanPass<TRes>> plan)
{
    public int ChunkBytes { get; init; } = 64 << 20;
    public int InFlight { get; init; } = 8;
    public int Retries { get; init; } = 2;
    /// <summary>Tests: called with the scan number when a scan starts (after its batch is taken), before any read.</summary>
    public Func<long, Task>? OnScanStart { get; init; }
    /// <summary>2026-12-13 (owner): reads only, the flavor's compare is never called (results empty): the read rate of the store alone. Tests and the bench.</summary>
    public bool CompareOff { get; init; }
    /// <summary>2026-12-16: where a failed scan is recorded (health's failureRing and one "serve: FAILURE" log line); the process's ring unless a test gives its own.</summary>
    public FailureRing Ring { get; init; } = FailureRing.Shared;

    sealed class Request(TReq value)
    {
        public readonly TReq Value = value;
        public readonly Stopwatch Waited = Stopwatch.StartNew();
        public readonly TaskCompletionSource<(TRes, ScanInfo)> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly object gate = new();
    List<Request> pending = [];
    bool running;
    long started, completed, failed, scanned, reads, bytes, peakWs, rented, pooled, rentedBytes, pooledBytes, curScanBytes; volatile IScanPass<TRes>? current; double lastScanSeconds = double.NaN, lastWaitMs, lastCompareMs, lastCopyMs, lastReadMs, lastReadMBps; int peakBatch;

    public int Waiting { get { lock (gate) return pending.Count; } }

    /// <summary>2026-12-16: the memory this scan holds, for /v1/health: the chunk buffers handed out (in flight, being compared) and kept in the pool (exact: counted when they are rented and returned, times the buffer size),
    /// and the running batch's own state (an estimate: its candidate lists and request flags).</summary>
    public IEnumerable<MemoryHolder> MemoryHolders()
    {
        yield return new MemoryHolder(flavor + "-scan.chunks-in-use", Interlocked.Read(ref rentedBytes), Interlocked.Read(ref rented));
        yield return new MemoryHolder(flavor + "-scan.chunk-pool", Interlocked.Read(ref pooledBytes), Interlocked.Read(ref pooled));
        var st = current?.State ?? (0, 0);
        yield return new MemoryHolder(flavor + "-scan.batch-state", st.Bytes, st.Items, false);
    }

    public JsonObject Health()
    {
        long s = Interlocked.Read(ref completed);
        return new JsonObject
        {
            ["flavor"] = flavor, ["scansRun"] = s, ["scansFailed"] = Interlocked.Read(ref failed), ["meanBatch"] = s == 0 ? null : Math.Round((double)Interlocked.Read(ref scanned) / s, 2), ["peakBatch"] = peakBatch,
            ["lastScanSeconds"] = double.IsNaN(lastScanSeconds) ? null : Math.Round(lastScanSeconds, 2), ["readWaitMs"] = Math.Round(lastWaitMs, 1), ["compareMs"] = Math.Round(lastCompareMs, 1), ["copyMs"] = Math.Round(lastCopyMs, 1), ["readMs"] = Math.Round(lastReadMs, 1), ["readMBps"] = Math.Round(lastReadMBps, 1), ["reads"] = Interlocked.Read(ref reads), ["bytes"] = Interlocked.Read(ref bytes),
            ["chunkMB"] = ChunkBytes >> 20, ["inFlight"] = InFlight, ["waiting"] = Waiting, ["peakWorkingSetMB"] = Interlocked.Read(ref peakWs) >> 20,
        };
    }

    /// <summary>Joins the next scan's batch; the result is the flavor's for this request.</summary>
    public Task<(TRes Result, ScanInfo Info)> EnqueueAsync(TReq value, CancellationToken ct)
    {
        var r = new Request(value);
        if (ct.CanBeCanceled) ct.Register(() => r.Done.TrySetCanceled(ct));
        bool start;
        lock (gate) { pending.Add(r); start = !running; running = true; }
        // 0.13.181: the loop must not run inside the first requester's execution context: its AsyncLocal step scope (StoreMeter.BeginStep) would be charged for every scan, including later
        // iterations that serve other requests, and a ~68-op scan trips max-per-step 80. The scan's ops belong to no step; they still count in the per-minute window, totals and ops log.
        if (start) { using (ExecutionContext.SuppressFlow()) { _ = Task.Run(LoopAsync); } }

        return r.Done.Task;
    }

    /// <summary>0.13.181: the call-site tag of the scan's store ops in the meter's tables and the ops log.</summary>
    public string SiteTag => flavor + "-scan";

    async Task LoopAsync()
    {
        using var _tag = StoreMeter.Tag(SiteTag);
        while (true)
        {
            List<Request> batch;
            lock (gate)
            {
                if (pending.Count == 0) { running = false; TrimPool(); return; }
                batch = pending; pending = [];
            }
            batch.RemoveAll(r => r.Done.Task.IsCompleted);   // cancelled while waiting
            if (batch.Count == 0) continue;
            long no = Interlocked.Increment(ref started);
            try { if (OnScanStart != null) await OnScanStart(no); await ScanAsync(no, batch); }
            catch (Exception e)
            {
                Interlocked.Increment(ref failed);
                // 2026-12-16: every failed scan (a read that failed after its retries, "changed under the scan", an OutOfMemoryException ...) is kept in the failure ring with its number, batch and the MB read so far; before the requests are told, so a caller that sees the failure finds the entry
                Ring.Record("scan", e, no, batch.Count, Interlocked.Read(ref curScanBytes));
                foreach (var r in batch) r.Done.TrySetException(e); Log.Info($"{flavor} scan {no}: failed for its {batch.Count} request(s): {e.Message}");
            }
            finally { current = null; }
        }
    }

    void Peak() { long w = Environment.WorkingSet, p; while (w > (p = Interlocked.Read(ref peakWs)) && Interlocked.CompareExchange(ref peakWs, w, p) != p) { } }

    readonly System.Collections.Concurrent.ConcurrentBag<byte[]> pool = new();
    /// <summary>2026-12-16: a pooled buffer is used when it is big enough (it used to be only when its size was exactly the wanted one, so after a scan that needed another size every pooled buffer was let go and a new one allocated).
    /// The counters give /v1/health's chunk figures exactly (in use and pooled, in bytes).</summary>
    byte[] Rent(int size)
    {
        byte[]? b = null;
        while (pool.TryTake(out var p)) { Interlocked.Decrement(ref pooled); Interlocked.Add(ref pooledBytes, -p.Length); if (p.Length >= size) { b = p; break; } }   // a buffer too small is let go
        b ??= GC.AllocateUninitializedArray<byte>(size);
        Interlocked.Increment(ref rented); Interlocked.Add(ref rentedBytes, b.Length); return b;
    }
    /// <summary>2026-12-16: the pooled buffers (up to InFlight + 2 of ChunkBytes: 640 MB at 64 MB x 8, in the large object heap) used to stay for ever between scans. When the loop has nothing waiting they are let go, so an idle process does not carry them; under load the pool is reused as before.</summary>
    void TrimPool() { while (pool.TryTake(out var p)) { Interlocked.Decrement(ref pooled); Interlocked.Add(ref pooledBytes, -p.Length); } }
    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    sealed class Chunk(int blob, ScanRange range, byte[] buf)
    {
        public readonly int Blob = blob; public readonly ScanRange Range = range; public readonly byte[] Buf = buf;
        public Exception? Error;
    }

    /// <summary>0.13.182: a read planned from the record list: it starts at the first record's offset, holds records [First, First+Count) of the sorted list, and ends where the last one is certainly whole.</summary>
    public readonly record struct ScanRange(int First, int Count, long Off, int Len);

    /// <summary>
    /// 0.13.182: the reads of one blob, cut on record boundaries from the sorted record list: a range takes consecutive needed records while it stays within <paramref name="chunk"/>, and ends at the next needed record's offset
    /// (records do not overlap, so the last record is whole before it) or, with no next record near, at its start + <paramref name="maxRec"/>, at most the blob's length. A record larger than a chunk gets a range of its own.
    /// A gap of more than <paramref name="gap"/> bytes that no record can fill starts a new range; a smaller one is read through. Records at or past the blob's end are left out.
    /// </summary>
    public static List<ScanRange> PlanRanges(IReadOnlyList<ScanRecord> recs, long blobLen, int chunk, int maxRec, int gap)
    {
        var res = new List<ScanRange>(); int n = recs.Count, i = 0;
        while (i < n)
        {
            long start = recs[i].Off;
            if (start >= blobLen) break;
            int g = i, last = i; long end = 0, prevOff = 0;
            while (g < n)
            {
                int ge = g; while (ge < n && recs[ge].Off == recs[g].Off) ge++;
                long off = recs[g].Off; if (off >= blobLen) break;
                long next = ge < n ? recs[ge].Off : long.MaxValue;
                long recEnd = Math.Min(blobLen, Math.Min(next, off + maxRec));
                if (g != i && (recEnd - start > chunk || off - (prevOff + maxRec) > gap)) break;
                end = recEnd; last = ge; prevOff = off; g = ge;
            }
            res.Add(new ScanRange(i, last - i, start, (int)(end - start)));
            i = last;
            if (g < n && recs[g].Off >= blobLen) break;
        }
        return res;
    }

    /// <summary>0.13.182: a gap between needed records that no record can fill, past which a new range starts instead of reading through.</summary>
    public int GapBytes { get; init; } = 1 << 20;

    /// <summary>
    /// 0.13.182: every blob's ranges are planned on record boundaries (<see cref="PlanRanges"/>), so no record straddles a read: no carry, no stitch, no copy. A producer issues the reads in order into a ring of reusable
    /// buffers (<see cref="InFlight"/> reads at once, InFlight + 2 buffers), across blob boundaries, and never waits for the compare beyond the ring being full; each read hands its chunk over when it lands, and the
    /// consumer compares chunks in the order they arrive, records in place.
    /// </summary>
    async Task ScanAsync(long no, List<Request> batch)
    {
        var sw = Stopwatch.StartNew();
        var waitMs = batch.Select(r => r.Waited.Elapsed.TotalMilliseconds).ToArray();
        Interlocked.Exchange(ref curScanBytes, 0); Interlocked.Exchange(ref rented, 0); Interlocked.Exchange(ref rentedBytes, 0); current = null;   // a failed scan's unconsumed chunks are never returned: the count starts again here
        var pass = plan(batch.Select(r => r.Value).ToList()); current = pass;
        int scanReads = 0; long scanBytes = 0, length = 0, waitT = 0, cmpT = 0, cpyT = 0;
        var blobs = pass.Blobs.Where(x => x.Records.Count > 0).ToList();
        foreach (var bl in blobs) bl.Records.Sort((x, y) => x.Off != y.Off ? x.Off.CompareTo(y.Off) : x.Tag.CompareTo(y.Tag));
        var lens = await Task.WhenAll(blobs.Select(bl => bl.Length is { } known ? Task.FromResult((Length: known, Ops: 0)) : LengthAsync(bl.Name)));   // the scan's cut-off: what is appended from here on is the next scan's
        var ranges = new List<(int Blob, ScanRange R)>();
        for (int i = 0; i < blobs.Count; i++)
        {
            scanReads += lens[i].Ops; length += lens[i].Length;
            foreach (var r in PlanRanges(blobs[i].Records, lens[i].Length, ChunkBytes, pass.MaxRecordBytes, GapBytes)) ranges.Add((i, r));
        }

        // 2026-12-16: no buffer bigger than this scan's biggest read (a scan of a few small ranges used to rent buffers of the full chunk size)
        int bufSize = ranges.Count == 0 ? 0 : ranges.Max(x => (int)x.R.Len);
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;
        var slots = new SemaphoreSlim(Math.Max(1, InFlight) + 2);
        var readGate = new SemaphoreSlim(Math.Max(1, InFlight));
        var ch = System.Threading.Channels.Channel.CreateUnbounded<Chunk>(new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true });
        void Release(Chunk c) { Interlocked.Decrement(ref rented); Interlocked.Add(ref rentedBytes, -c.Buf.Length); Interlocked.Increment(ref pooled); Interlocked.Add(ref pooledBytes, c.Buf.Length); pool.Add(c.Buf); slots.Release(); }

        async Task ProduceAsync()
        {
            try
            {
                foreach (var (bi, r) in ranges)
                {
                    await slots.WaitAsync(ct);
                    await readGate.WaitAsync(ct);
                    Chunk chunk;
                    try { chunk = new Chunk(bi, r, Rent(bufSize)); }
                    catch (Exception e) when (e is not OperationCanceledException) { ch.Writer.TryWrite(new Chunk(bi, r, []) { Error = e }); return; }   // 2026-12-16: a failed allocation (OutOfMemoryException) used to end this task unseen and leave the scan waiting for a chunk that never came; now the scan fails with it
                    var name = blobs[bi].Name;
                    _ = Task.Run(async () =>
                    {
                        ReadStart();
                        try { await ReadAsync(name, r.Off, chunk.Buf, r.Len, ct, blobs[bi].ETag); }
                        catch (Exception e) { chunk.Error = e; }
                        finally { ReadEnd(); readGate.Release(); ch.Writer.TryWrite(chunk); }
                    });
                }
            }
            catch (OperationCanceledException) { }
        }

        // read-only time: the wall time with at least one read in flight (reads overlap each other and the compare)
        int active = 0; long activeSince = 0, readTicks = 0; var readLock = new object();
        void ReadStart() { lock (readLock) { if (active++ == 0) activeSince = Stopwatch.GetTimestamp(); } }
        void ReadEnd() { lock (readLock) { if (--active == 0) readTicks += Stopwatch.GetTimestamp() - activeSince; } }
        var producer = Task.Run(ProduceAsync);
        try
        {
            var here = new List<RecordAt>();
            for (int got = 0; got < ranges.Count; got++)
            {
                long t0 = Stopwatch.GetTimestamp();
                var c = await ch.Reader.ReadAsync();
                waitT += Stopwatch.GetTimestamp() - t0;
                if (c.Error != null) throw c.Error;
                scanReads++; scanBytes += c.Range.Len; Interlocked.Exchange(ref curScanBytes, scanBytes);
                long tl = Stopwatch.GetTimestamp();
                var list = blobs[c.Blob].Records; var rg = c.Range; var blobName = blobs[c.Blob].Name;
                here.Clear(); long lastOff = -1; int rl = -1;
                for (int k = rg.First; k < rg.First + rg.Count; k++)
                {
                    long off = list[k].Off;
                    if (off != lastOff)
                    {
                        lastOff = off; int rel = (int)(off - rg.Off); rl = -1;
                        if (rel + pass.HeaderBytes <= rg.Len) rl = SafeLength(pass, c.Buf.AsSpan(rel, rg.Len - rel));
                        if (rl < pass.HeaderBytes || rl > pass.MaxRecordBytes || rel + rl > rg.Len) { Log.Info($"{flavor} scan {no}: {blobName}: no record at {off}: skipped"); rl = -1; }
                    }
                    if (rl > 0) here.Add(new RecordAt((int)(off - rg.Off), rl, list[k].Tag));
                }
                if (here.Count > 0 && !CompareOff) pass.Scan(c.Buf, here);
                cmpT += Stopwatch.GetTimestamp() - tl;
                Peak();
                Release(c);
            }
        }
        finally
        {
            cts.Cancel();
            try { await producer; } catch { }
        }

        double scanMs = sw.Elapsed.TotalMilliseconds, readWaitMs = Ms(waitT), compareMs = Ms(cmpT), copyMs = Ms(cpyT);
        Interlocked.Increment(ref completed); Interlocked.Add(ref scanned, batch.Count); Interlocked.Add(ref reads, scanReads); Interlocked.Add(ref bytes, scanBytes);
        lastScanSeconds = scanMs / 1000; lastWaitMs = readWaitMs; lastCompareMs = compareMs; lastCopyMs = copyMs; double readMs; lock (readLock) readMs = Ms(readTicks); double readMBps = readMs > 0 ? scanBytes / 1048576.0 / (readMs / 1000) : 0; lastReadMs = readMs; lastReadMBps = readMBps; if (batch.Count > peakBatch) peakBatch = batch.Count;
        Log.Info($"{flavor} scan {no}: {batch.Count} request(s), {scanReads} reads, {scanBytes / 1048576.0:0} MB in {scanMs / 1000:0.00} s (read wait {readWaitMs:0} ms, compare {compareMs:0} ms, copy {copyMs:0} ms; reads alone {readMs:0} ms = {readMBps:0} MB/s)");
        for (int i = 0; i < batch.Count; i++)
        {
            var info = new ScanInfo(no, waitMs[i], scanMs, batch.Count, scanReads, scanBytes, length, readWaitMs, compareMs, copyMs, readMs);
            try { batch[i].Done.TrySetResult((pass.Result(i, info), info)); } catch (Exception e) { batch[i].Done.TrySetException(e); }
        }
    }

    static int SafeLength(IScanPass<TRes> pass, ReadOnlySpan<byte> at)
    {
        try { return pass.RecordLength(at); } catch (Exception e) when (e is InvalidDataException or ArgumentException) { return -1; }
    }


    async Task<(long Length, int Ops)> LengthAsync(string name)
    {
        try { if (await store.GetAppendInfoAsync(name, default) is { } a) return (a.Length, 1); }
          catch (NotSupportedException) { }   // 2026-12-13: a store with no append blobs (a local folder): length by Head, as for a block blob
        var p = await store.HeadAsync(name, default) ?? throw new FileNotFoundException(name);   // a block blob (a later flavor)
        return (p.Size, 2);
    }

    async Task<int> ReadAsync(string name, long off, byte[] buf, int len, CancellationToken ct, string? etag = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var r = await store.GetRangeIntoAsync(name, off, buf.AsMemory(0, len), etag, ct);
                if (etag != null && r.Mismatch) throw new ScanStaleException($"{name} changed during the scan (its ETag is no longer {etag})", name);
                return r.Count == len ? len : throw new InvalidDataException($"{name}: asked for {len} bytes at {off}, got {(r.Count < 0 ? "none" : r.Count.ToString())}");
            }
            catch (Exception e) when (attempt < Retries && !ct.IsCancellationRequested && e is not ScanStaleException && e is IOException or HttpRequestException or InvalidDataException or TaskCanceledException)
            {
                Log.Info($"{flavor} scan: read of {len} bytes at {off} failed ({e.Message}); again"); await Task.Delay(200 * (attempt + 1), ct);
            }
        }
    }
}

