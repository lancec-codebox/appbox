using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.181: the frame codes scanned straight from the store, one batched scan at a time (<see cref="StreamedCodesScan"/>).</summary>
public class StreamedCodesScanTests
{
    static readonly Paths P = new("index/");
    const int D = CentersFile.Dim;

    static async Task<(FakeStore F, SearchData Idx, Dictionary<string, float[]> X)> Filled(int n)
    {
        var (f, idx, xs) = await FrameCodesTests.SeedFor(n);
        await FrameCodes.FillAsync(f, P, idx, 60, 0, _ => { }, default);
        return (f, idx, xs);
    }

    static List<ulong[]> Codes(SearchData idx, Dictionary<string, float[]> xs, params (string Id, int Row)[] at) =>
        at.Select(x => { var q = xs[x.Id].AsSpan(x.Row * D, D).ToArray(); Vec.Normalize(q); return FrameCodes.Code(q, idx.Mean); }).ToList();

    static string Seg(SearchData idx) => FrameCodes.Segment(P, idx.MeanVersion, FrameCodes.ParsePointer(idx.Uploads[0].Codes)!.Value.Segment);

    static async Task<List<FrameCodesView.Near>[]> Mapped(FakeStore f, SearchData idx, List<ulong[]> qs, int k, int exclude = -1)
    {
        var dir = Path.Combine(Path.GetTempPath(), "scs-" + Guid.NewGuid().ToString("N")[..8]);
        try { return (await new FrameCodesCache(dir).ViewAsync(f, P, idx, default)).NearestMany(qs, k, 2, exclude); }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static void Same(List<FrameCodesView.Near>[] want, List<CodeHit>[] got)
    {
        Assert.Equal(want.Length, got.Length);
        for (int i = 0; i < want.Length; i++) Assert.Equal(want[i].Select(h => (h.Upload, h.Row, h.Dist)), got[i].Select(h => (h.Upload, h.Row, h.Dist)));
    }

    [Theory]
    [InlineData(1 << 20, 4)]
    [InlineData(1000, 3)]   // a part is ~4.6 KB: every part is cut across ranges
    public async Task The_streamed_scan_finds_exactly_what_the_mapped_scan_finds(int chunk, int inFlight)
    {
        var (f, idx, xs) = await Filled(4);
        var qs = Codes(idx, xs, ("u0", 3), ("u2", 40), ("u1", 59), ("u3", 0));
        var scan = new StreamedCodesScan(f, P) { ChunkBytes = chunk, InFlight = inFlight, Threads = 3 };
        var (hits, info) = await scan.NearestAsync(idx, qs, 7, default);
        Same(await Mapped(f, idx, qs, 7), hits);
        Assert.Equal(0, info.Missing); Assert.Equal(4, info.Parts); Assert.Equal(1, info.Batch);
        // the offsets and times are those of the mapped view
        var dir = Path.Combine(Path.GetTempPath(), "scs-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var view = await new FrameCodesCache(dir).ViewAsync(f, P, idx, default);
            foreach (var h in hits.SelectMany(x => x)) { Assert.Equal(view.Uploads[h.Upload]!.Offset(h.Row), h.Offset); Assert.Equal(view.Uploads[h.Upload]!.Time(h.Row), h.Time); }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        // the excluded upload is left out as in the mapped scan
        int u2 = idx.Uploads.FindIndex(u => u.Id == "u2");
        Same(await Mapped(f, idx, qs, 7, u2), (await scan.NearestAsync(idx, qs, 7, default, u2)).Hits);
    }

    [Fact]
    public async Task Requests_arriving_mid_scan_wait_for_the_next_scan_and_each_gets_its_own_result()
    {
        var (f, idx, xs) = await Filled(3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = new StreamedCodesScan(f, P) { ChunkBytes = 4096, OnScanStart = async no => { if (no == 1) { started.SetResult(); await release.Task; } } };
        var qa = Codes(idx, xs, ("u0", 3)); var qb = Codes(idx, xs, ("u1", 10), ("u2", 20)); var qc = Codes(idx, xs, ("u2", 59));
        var a = scan.NearestAsync(idx, qa, 5, default);
        await started.Task;
        var b = scan.NearestAsync(idx, qb, 5, default); var c = scan.NearestAsync(idx, qc, 3, default);
        Assert.Equal(2, scan.Waiting); Assert.False(a.IsCompleted);
        release.SetResult();
        var (ra, ia) = await a; var (rb, ib) = await b; var (rc, ic) = await c;
        Assert.Equal((1L, 1), (ia.Scan, ia.Batch)); Assert.Equal((2L, 2), (ib.Scan, ib.Batch)); Assert.Equal((2L, 2), (ic.Scan, ic.Batch));
        Same(await Mapped(f, idx, qa, 5), ra); Same(await Mapped(f, idx, qb, 5), rb); Same(await Mapped(f, idx, qc, 3), rc);
        Assert.True(ib.QueueMs >= 0 && ib.Reads > 0 && ib.Bytes > 0);
        var h = scan.Health(); Assert.Equal(2L, (long)h["scansRun"]!); Assert.Equal(1.5, (double)h["meanBatch"]!);
    }

    [Fact]
    public async Task A_scan_reads_up_to_the_length_at_its_start_and_an_append_meanwhile_is_the_next_scans()
    {
        var (f, idx, xs) = await Filled(2);
        var name = Seg(idx); long len0 = (await f.GetAppendInfoAsync(name, default))!.Length;
        var extra = FrameCodes.Encode(new FrameCodes.Part("zz", "b", "s", idx.MeanVersion, 0, 0, [], [], []));
        f.BeforeRange = n => { var i = f.GetAppendInfoAsync(n, default).Result!; f.AppendBlockAsync(n, extra, i.Length, default).Wait(); };   // lands after the scan took its length
        var qs = Codes(idx, xs, ("u1", 7));
        var scan = new StreamedCodesScan(f, P) { ChunkBytes = 1 << 20 };
        var (hits, info) = await scan.NearestAsync(idx, qs, 5, default);
        Assert.Equal(len0, info.Length); Assert.True(info.Bytes <= len0);
        Same(await Mapped(f, idx, qs, 5), hits);
        var (_, next) = await scan.NearestAsync(idx, qs, 5, default);
        Assert.Equal(len0 + extra.Length, next.Length);
    }

    [Fact]
    public async Task A_failed_read_is_retried_and_one_that_keeps_failing_fails_only_its_scans_requests()
    {
        var (f, idx, xs) = await Filled(2);
        var qs = Codes(idx, xs, ("u0", 1));
        var want = await Mapped(f, idx, qs, 4);
        var retrying = new StreamedCodesScan(f, P) { ChunkBytes = 4096, Retries = 2 };
        f.BeforeRange = _ => throw new IOException("reset");
        Same(want, (await retrying.NearestAsync(idx, qs, 4, default)).Hits);
        var strict = new StreamedCodesScan(f, P) { ChunkBytes = 4096, Retries = 0 };
        f.BeforeRange = _ => throw new IOException("reset");
        await Assert.ThrowsAsync<IOException>(() => strict.NearestAsync(idx, qs, 4, default));
        Same(want, (await strict.NearestAsync(idx, qs, 4, default)).Hits);   // the next scan reads again

    }

    sealed class NoPass : IScanPass<int>
    {
        public IReadOnlyList<ScanBlob> Blobs => [];
        public int HeaderBytes => 1; public int MaxRecordBytes => 1;
        public int RecordLength(ReadOnlySpan<byte> at) => 1;
        public void Scan(byte[] buf, IReadOnlyList<RecordAt> records) { }
        public int Result(int request, ScanInfo info) => request;
    }

    [Fact]
    public async Task A_scan_is_not_charged_to_the_step_of_the_request_that_started_its_loop()
    {
        // 0.13.181: the loop used to run in the first requester's AsyncLocal step scope: a ~68-op scan (and every later one of the same loop) counted against max-per-step 80
        var meter = new StoreMeter { Limits = new StorageLimits { MaxPerStep = 80, MaxPerMin = 100000, WarnPerMin = 100000, MaxFailuresPerMin = 100000 } };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = new BatchedBlobScan<int, int>(null!, "codes", _ => new NoPass())
        {
            OnScanStart = async no =>
            {
                for (int i = 0; i < 68; i++) meter.Before("range", "blob" + i);   // what a scan costs
                if (no == 1) { started.SetResult(); await release.Task; }
            }
        };
        using (meter.BeginStep(0, null))
        {
            for (int i = 0; i < 5; i++) meter.Before("get", "own" + i);
            var a = scan.EnqueueAsync(1, default);
            await started.Task;
            var b = scan.EnqueueAsync(2, default);   // joins the loop's second iteration
            release.SetResult();
            Assert.Equal(1, (await a).Info.Scan); Assert.Equal(2, (await b).Info.Scan);   // two loop iterations
            Assert.Equal(5, meter.StepOps);   // only its own reads
        }
        Assert.False(meter.Tripped);
        Assert.Equal(136, meter.Table().Where(r => r.Site == "codes-scan").Sum(r => r.Count));
    }
}
