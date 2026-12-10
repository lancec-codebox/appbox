using System.Diagnostics;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>0.13.181: a record a scan needs: where it starts in its blob, and the flavor's own tag for it (which request and item it is for).</summary>
public readonly record struct ScanRecord(long Off, int Tag);
/// <summary>0.13.181: a blob a scan reads and the records it needs there (any order; the scan sorts them).</summary>
public sealed record ScanBlob(string Name, List<ScanRecord> Records);
/// <summary>0.13.181: a record whole in the buffer handed to the flavor: its place and length in the buffer, its tag.</summary>
public readonly record struct RecordAt(int Off, int Len, int Tag);
/// <summary>0.13.181: what one request saw of its scan: the scan's number, its wait from arrival to the scan's start, the scan's time, batch size, store reads (length lookups included), bytes and the length read up to.</summary>
public sealed record ScanInfo(long Scan, double QueueMs, double ScanMs, int Batch, int Reads, long Bytes, long Length);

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
    public int InFlight { get; init; } = 4;
    public int Retries { get; init; } = 2;
    /// <summary>Tests: called with the scan number when a scan starts (after its batch is taken), before any read.</summary>
    public Func<long, Task>? OnScanStart { get; init; }

    sealed class Request(TReq value)
    {
        public readonly TReq Value = value;
        public readonly Stopwatch Waited = Stopwatch.StartNew();
        public readonly TaskCompletionSource<(TRes, ScanInfo)> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly object gate = new();
    List<Request> pending = [];
    bool running;
    long started, completed, failed, scanned, reads, bytes, peakWs; double lastScanSeconds = double.NaN; int peakBatch;

    public int Waiting { get { lock (gate) return pending.Count; } }

    public JsonObject Health()
    {
        long s = Interlocked.Read(ref completed);
        return new JsonObject
        {
            ["flavor"] = flavor, ["scansRun"] = s, ["scansFailed"] = Interlocked.Read(ref failed), ["meanBatch"] = s == 0 ? null : Math.Round((double)Interlocked.Read(ref scanned) / s, 2), ["peakBatch"] = peakBatch,
            ["lastScanSeconds"] = double.IsNaN(lastScanSeconds) ? null : Math.Round(lastScanSeconds, 2), ["reads"] = Interlocked.Read(ref reads), ["bytes"] = Interlocked.Read(ref bytes),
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
                if (pending.Count == 0) { running = false; return; }
                batch = pending; pending = [];
            }
            batch.RemoveAll(r => r.Done.Task.IsCompleted);   // cancelled while waiting
            if (batch.Count == 0) continue;
            long no = Interlocked.Increment(ref started);
            try { if (OnScanStart != null) await OnScanStart(no); await ScanAsync(no, batch); }
            catch (Exception e) { Interlocked.Increment(ref failed); foreach (var r in batch) r.Done.TrySetException(e); Log.Info($"{flavor} scan {no}: failed for its {batch.Count} request(s): {e.Message}"); }
        }
    }

    void Peak() { long w = Environment.WorkingSet, p; while (w > (p = Interlocked.Read(ref peakWs)) && Interlocked.CompareExchange(ref peakWs, w, p) != p) { } }

    async Task ScanAsync(long no, List<Request> batch)
    {
        var sw = Stopwatch.StartNew();
        var waitMs = batch.Select(r => r.Waited.Elapsed.TotalMilliseconds).ToArray();
        var pass = plan(batch.Select(r => r.Value).ToList());
        int scanReads = 0; long scanBytes = 0, length = 0;
        foreach (var blob in pass.Blobs)
        {
            var list = blob.Records; if (list.Count == 0) continue;
            list.Sort((a, b) => a.Off != b.Off ? a.Off.CompareTo(b.Off) : a.Tag.CompareTo(b.Tag));
            var (len, ops) = await LengthAsync(blob.Name); scanReads += ops; length += len;   // the scan's cut-off: what is appended from here on is the next scan's
            long from = list[0].Off, end = Math.Min(len, list[^1].Off + pass.MaxRecordBytes);   // past the last record it needs nothing is read
            var ranges = new List<(long Off, int Len)>();
            for (long o = from; o < end; o += ChunkBytes) ranges.Add((o, (int)Math.Min(ChunkBytes, end - o)));
            var inflight = new Queue<Task<byte[]>>(); int next = 0;
            void Fill() { while (inflight.Count < Math.Max(1, InFlight) && next < ranges.Count) { var rg = ranges[next++]; inflight.Enqueue(Task.Run(() => ReadAsync(blob.Name, rg.Off, rg.Len))); } }
            Fill();
            byte[] carry = []; long carryAt = from; int li = 0;
            try
            {
                for (int ci = 0; ci < ranges.Count; ci++)
                {
                    var chunk = await inflight.Dequeue(); Fill();
                    scanReads++; scanBytes += chunk.Length;
                    byte[] buf; long bufAt;
                    if (carry.Length == 0) { buf = chunk; bufAt = ranges[ci].Off; }
                    else { buf = new byte[carry.Length + chunk.Length]; carry.CopyTo(buf, 0); chunk.CopyTo(buf, carry.Length); bufAt = carryAt; }
                    long bufEnd = bufAt + buf.Length;
                    var here = new List<RecordAt>();
                    while (li < list.Count)
                    {
                        long off = list[li].Off;
                        if (off < bufAt) { li++; continue; }
                        if (off + pass.HeaderBytes > bufEnd) break;
                        int rl;
                        try { rl = pass.RecordLength(buf.AsSpan((int)(off - bufAt))); } catch (Exception e) when (e is InvalidDataException or ArgumentException) { rl = -1; }
                        if (rl < pass.HeaderBytes || rl > pass.MaxRecordBytes) { Log.Info($"{flavor} scan {no}: {blob.Name}: no record at {off}: skipped"); li++; continue; }
                        if (off + rl > bufEnd) break;
                        here.Add(new RecordAt((int)(off - bufAt), rl, list[li].Tag)); li++;
                    }
                    if (here.Count > 0) pass.Scan(buf, here);
                    Peak();
                    // keep from the first record still to come that starts in this buffer, else nothing
                    long keepFrom = li < list.Count && list[li].Off < bufEnd ? list[li].Off : bufEnd;
                    carry = keepFrom < bufEnd ? buf[(int)(keepFrom - bufAt)..] : []; carryAt = keepFrom;
                    if (li >= list.Count) break;   // nothing more this blob needs
                }
            }
            finally { while (inflight.Count > 0) { try { await inflight.Dequeue(); } catch { } } }
        }
        double scanMs = sw.Elapsed.TotalMilliseconds;
        Interlocked.Increment(ref completed); Interlocked.Add(ref scanned, batch.Count); Interlocked.Add(ref reads, scanReads); Interlocked.Add(ref bytes, scanBytes);
        lastScanSeconds = scanMs / 1000; if (batch.Count > peakBatch) peakBatch = batch.Count;
        Log.Info($"{flavor} scan {no}: {batch.Count} request(s), {scanReads} reads, {scanBytes / 1048576.0:0} MB in {scanMs / 1000:0.00} s");
        for (int i = 0; i < batch.Count; i++)
        {
            var info = new ScanInfo(no, waitMs[i], scanMs, batch.Count, scanReads, scanBytes, length);
            try { batch[i].Done.TrySetResult((pass.Result(i, info), info)); } catch (Exception e) { batch[i].Done.TrySetException(e); }
        }
    }

    async Task<(long Length, int Ops)> LengthAsync(string name)
    {
        if (await store.GetAppendInfoAsync(name, default) is { } a) return (a.Length, 1);
        var p = await store.HeadAsync(name, default) ?? throw new FileNotFoundException(name);   // a block blob (a later flavor)
        return (p.Size, 2);
    }

    async Task<byte[]> ReadAsync(string name, long off, int len)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var r = await store.GetRangeAsync(name, off, len, null, default);
                return r.Data is { } d && d.Length == len ? d : throw new InvalidDataException($"{name}: asked for {len} bytes at {off}, got {r.Data?.Length.ToString() ?? "none"}");
            }
            catch (Exception e) when (attempt < Retries && e is IOException or HttpRequestException or InvalidDataException or TaskCanceledException)
            {
                Log.Info($"{flavor} scan: read of {len} bytes at {off} failed ({e.Message}); again"); await Task.Delay(200 * (attempt + 1));
            }
        }
    }
}
