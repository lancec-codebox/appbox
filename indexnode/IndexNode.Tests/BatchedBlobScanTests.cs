using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.182: the pipelined reader: records cut by a chunk edge at every position, and reads that go on while a compare is slow.</summary>
public class BatchedBlobScanTests
{
    const string Blob = "t/blob.bin";

    /// <summary>Records back to back: 4 bytes of total length (LE), then filler bytes that name the record.</summary>
    static (byte[] Data, List<(long Off, int Len)> Recs) Build(int count)
    {
        var ms = new MemoryStream(); var recs = new List<(long, int)>();
        for (int i = 0; i < count; i++)
        {
            int len = 4 + (i * 7) % 13 + 1; recs.Add((ms.Position, len));
            ms.Write(BitConverter.GetBytes(len)); for (int b = 4; b < len; b++) ms.WriteByte((byte)(i * 11 + b));
        }
        return (ms.ToArray(), recs);
    }

    sealed class Pass(List<(long Off, int Len)> recs, Action? onScan = null) : IScanPass<int>
    {
        public readonly List<(long Off, byte[] Bytes, int Tag)> Got = [];
        long[] offs = [];
        public IReadOnlyList<ScanBlob> Blobs => [new ScanBlob(Blob, recs.Select((r, i) => new ScanRecord(r.Off, i)).Reverse().ToList())];
        public int HeaderBytes => 4; public int MaxRecordBytes => 32;
        public int RecordLength(ReadOnlySpan<byte> at) => BitConverter.ToInt32(at);
        public void Scan(byte[] buf, IReadOnlyList<RecordAt> records)
        {
            onScan?.Invoke();
            foreach (var r in records) Got.Add((recs[r.Tag].Off, buf.AsSpan(r.Off, r.Len).ToArray(), r.Tag));
        }
        public int Result(int request, ScanInfo info) => Got.Count;
    }

    static async Task<FakeStore> Seeded(byte[] data) { var f = new FakeStore(); await f.PutAsync(Blob, data, null, null, false, default); return f; }

    [Theory]
    [InlineData(1)] [InlineData(3)]
    public async Task A_record_cut_by_a_chunk_edge_is_whole_at_every_position(int inFlight)
    {
        var (data, recs) = Build(40);
        var f = await Seeded(data);
        for (int chunk = 3; chunk <= 70; chunk++)
        {
            var pass = new Pass(recs);
            var scan = new BatchedBlobScan<int, int>(f, "t", _ => pass) { ChunkBytes = chunk, InFlight = inFlight };
            await scan.EnqueueAsync(0, default);
            Assert.Equal(recs.Count, pass.Got.Count);
            foreach (var g in pass.Got.OrderBy(x => x.Tag))
            {
                var (off, len) = recs[g.Tag];
                Assert.True(data.AsSpan((int)off, len).SequenceEqual(g.Bytes), $"chunk {chunk}: record {g.Tag} at {off} differs");
            }
        }
    }

    [Fact]
    public async Task Reads_go_on_while_a_slow_compare_runs()
    {
        var (data, recs) = Build(200);
        var f = new OpCountingStore(await Seeded(data), true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int calls = 0;
        var pass = new Pass(recs, () => { if (Interlocked.Increment(ref calls) == 1) release.Task.Wait(); });
        var scan = new BatchedBlobScan<int, int>(f, "t", _ => pass) { ChunkBytes = 64, InFlight = 3 };
        var run = scan.EnqueueAsync(0, default);
        int Reads() => f.Ops.GetValueOrDefault("GetRangeAsync");
        for (int i = 0; i < 200 && Reads() < 4; i++) await Task.Delay(25);
        int whileBlocked = Reads();
        Assert.False(run.IsCompleted);
        release.SetResult();
        var (n, info) = await run;
        Assert.True(whileBlocked >= 4, $"only {whileBlocked} reads were issued while the first compare was stuck");
        Assert.Equal(recs.Count, n);
        Assert.True(info.CompareMs >= 0 && info.ReadWaitMs >= 0 && info.CopyMs >= 0);
    }

    static ScanRecord[] At(params long[] offs) => offs.Select((o, i) => new ScanRecord(o, i)).ToArray();

    [Fact]
    public void Planned_ranges_end_on_record_boundaries_and_cover_every_record_once()
    {
        long[] offs = Enumerable.Range(0, 10).Select(i => i * 10L).ToArray(); var set = offs.Append(100).ToHashSet();
        var plan = BatchedBlobScan<int, int>.PlanRanges(At(offs), 100, 35, 10, 1000);
        Assert.All(plan, r => { Assert.Contains(r.Off, set); Assert.Contains(r.Off + r.Len, set); Assert.True(r.Len <= 30); });
        Assert.Equal(10, plan.Sum(r => r.Count)); Assert.Equal(0, plan[0].First); Assert.Equal(100, plan.Sum(r => r.Len));
    }

    [Fact]
    public void A_record_bigger_than_a_chunk_gets_a_range_of_its_own()
    {
        var plan = BatchedBlobScan<int, int>.PlanRanges(At(0, 50), 100, 10, 50, 1000);
        Assert.Equal([(0, 1, 0L, 50), (1, 1, 50L, 50)], plan.Select(r => (r.First, r.Count, r.Off, r.Len)).ToArray());
    }

    [Fact]
    public void A_gap_nothing_can_fill_starts_a_new_range_and_a_small_one_is_read_through()
    {
        var far = BatchedBlobScan<int, int>.PlanRanges(At(0, 10, 5000, 5010), 6000, 1000, 10, 100);
        Assert.Equal([(0, 2, 0L, 20), (2, 2, 5000L, 20)], far.Select(r => (r.First, r.Count, r.Off, r.Len)).ToArray());
        var near = BatchedBlobScan<int, int>.PlanRanges(At(0, 10, 60, 70), 80, 1000, 10, 100);
        Assert.Equal([(0, 4, 0L, 80)], near.Select(r => (r.First, r.Count, r.Off, r.Len)).ToArray());
    }

    [Fact]
    public async Task A_subset_of_the_records_is_whole_at_every_chunk_size_with_gaps_split_off()
    {
        var (data, all) = Build(60); var recs = all.Where((_, i) => i % 3 == 0 || i % 7 == 0).ToList();
        var f = await Seeded(data);
        for (int chunk = 3; chunk <= 90; chunk += 3)
        {
            var pass = new Pass(recs);
            var scan = new BatchedBlobScan<int, int>(f, "t", _ => pass) { ChunkBytes = chunk, InFlight = 2, GapBytes = 0 };
            await scan.EnqueueAsync(0, default);
            Assert.Equal(recs.Count, pass.Got.Count);
            foreach (var g in pass.Got) Assert.True(data.AsSpan((int)recs[g.Tag].Off, recs[g.Tag].Len).SequenceEqual(g.Bytes), $"chunk {chunk}: record {g.Tag}");
        }
    }

    [Fact]
    public void The_codes_scan_reads_16_in_flight_unless_told_otherwise()
    {
        var old = Environment.GetEnvironmentVariable("INDEXNODE_CODES_IN_FLIGHT");
        try
        {
            Environment.SetEnvironmentVariable("INDEXNODE_CODES_IN_FLIGHT", null);
            Assert.Equal(16, StreamedCodesScan.DefaultInFlight);
            Assert.Equal(16, StreamedCodesScan.InFlightFrom(null));
            Assert.Equal(16, new StreamedCodesScan(new FakeStore(), new Paths("")).InFlight);
            Assert.Equal(4, StreamedCodesScan.InFlightFrom("4"));                 // the command line wins
            Environment.SetEnvironmentVariable("INDEXNODE_CODES_IN_FLIGHT", "24");
            Assert.Equal(24, StreamedCodesScan.InFlightFrom(null));               // then the environment
            Assert.Equal(4, StreamedCodesScan.InFlightFrom("4"));
            foreach (var bad in new[] { "0", "-3", "65", "many", "" }) { Environment.SetEnvironmentVariable("INDEXNODE_CODES_IN_FLIGHT", bad); Assert.Equal(16, StreamedCodesScan.InFlightFrom(null)); }   // not a whole number 1..64: ignored
        }
        finally { Environment.SetEnvironmentVariable("INDEXNODE_CODES_IN_FLIGHT", old); }
    }
}

