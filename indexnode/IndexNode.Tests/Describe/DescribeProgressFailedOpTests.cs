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
}
