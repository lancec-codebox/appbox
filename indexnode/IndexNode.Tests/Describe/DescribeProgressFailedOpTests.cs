namespace IndexNode.Tests;

/// <summary>0.13.201: the describe progress flush against the real RestStore and the StoreMeter: which ops it makes and whether any of them counts as a failed store op.</summary>
public class DescribeProgressFailedOpTests
{
    [Fact]
    public async Task Flushing_the_progress_record_every_minute_counts_no_failed_op()
    {
        var fs = new FakeStore(); var m = new StoreMeter { Limits = new StorageLimits { MaxPerMin = 1000000, WarnPerMin = 1000000, MaxPerStep = 1000000, MaxFailuresPerMin = 1000000 } };
        var rest = FakeBlobHttp.Rest(fs, m, out var http); var paths = new Paths("index/");
        var p = new DescribeProgress("dw-cfg", "0.13.200", 20);
        for (int i = 0; i < 5; i++) { p.Record("written", DateTimeOffset.UtcNow); await p.FlushAsync(rest, paths, 10, true, default); }
        var rows = string.Join("\n", m.Table().Select(r => r.Op + " " + r.Count + " failed " + r.Failed + " " + r.Site));
        Assert.True(m.TotalFailed == 0, "failed ops:\n" + rows + "\nrequests:\n" + string.Join("\n", http.Log));
        Assert.Equal(1, m.Table().Single(r => r.Op == "get?404").Count);   // the first read of a node's own record: absent, once
        Assert.Equal(5, m.Table().Single(r => r.Op == "put").Count);       // the writes are plain successes
    }

    [Fact]
    public void The_per_job_line_names_each_failed_op_with_its_site_blob_and_status()
    {
        var m = new StoreMeter(); var sw = new StringWriter(); var was = Log.Out; Log.Out = sw;
        try { using (m.BeginStep(0, "describe job")) { m.Before("put", "a", "Entry.WriteAsync"); m.Failed("Entry.WriteAsync", "put", "drama/d1.json", 409); m.Before("get", "b", "Other"); } }
        finally { Log.Out = was; }
        var line = sw.ToString(); Assert.Contains("1 failed", line); Assert.Contains("failed: Entry.WriteAsync put[drama/d1.json]!409", line);
        Assert.Equal("", StoreMeter.FailedText([]));
    }

    [Fact]
    public async Task Lanes_reaching_the_flush_together_make_one_write_and_one_caller_is_due()
    {
        var fs = new FakeStore(); var paths = new Paths("index/"); var p = new DescribeProgress("dw-cfg", "0.13.201", 20);
        p.Record("written", DateTimeOffset.UtcNow);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => p.FlushAsync(fs, paths, 5, false, default))));
        Assert.Single(fs.Blobs.Keys.Where(k => k.Contains("describe/progress")));
        var later = DateTimeOffset.UtcNow.AddMinutes(5); int winners = 0;
        Parallel.For(0, 200, _ => { if (p.TryBegin(later)) Interlocked.Increment(ref winners); });
        Assert.Equal(1, winners);
    }

    [Fact]
    public void Status_lifts_its_own_breaker_limit_above_a_one_lane_node_and_leaves_a_higher_one()
    {
        var l = new StorageLimits(); Commands.StatusLimits(l); Assert.Equal(2000, l.MaxPerMin); Assert.Equal(1500, l.WarnPerMin);
        var big = new StorageLimits { Lanes = 20 }; Commands.StatusLimits(big); Assert.Equal(4000, big.MaxPerMin);
    }
}
