using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>0.13.200: the describe progress record (counts per 10-minute bucket, totals, one write a minute), the Describe block built from it or from the queue, and the ETA.</summary>
public class DescribeProgressTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T08:00:00Z");
    static DateTimeOffset Ago(int min) => Now.AddMinutes(-min);

    static DescribeProgress Tracker() => new("dw-cfg", "0.13.200", 20);

    [Fact]
    public void Buckets_count_last_hour_and_24_hours_and_the_totals_and_drop_what_is_older_than_a_day()
    {
        var p = Tracker();
        for (int i = 0; i < 3; i++) p.Record("written", Ago(5));          // in the last hour
        p.Record("written", Ago(50));                                      // still in the hour (its bucket starts at 07:00)
        p.Record("written", Ago(120)); p.Record("written", Ago(23 * 60)); // in the day, not the hour
        p.Record("failed", Ago(30)); p.Record("failed", Ago(26 * 60));     // one in the day, one gone
        p.Record("held", Ago(90)); p.Record("skipped", Ago(10));
        var s = DescribeProgress.Summarize([p.ToJson(Now, 8000)], Now);
        Assert.Equal("progress", s.Source);
        Assert.Equal(6, s.Written); Assert.Equal(4, s.Written1h); Assert.Equal(6, s.Written24h);
        Assert.Equal(1, s.Failed24h); Assert.Equal(1, s.Held24h); Assert.Equal(8000, s.Left);
        var doc = p.ToJson(Now, 1); Assert.Equal(6, ((JsonObject)doc["buckets"]!).Count);   // the 26 h old bucket is trimmed (25 h kept)
        Assert.Equal(2, (long)doc["failed"]!);                                            // the total still counts it
    }

    [Fact]
    public void Eta_is_the_candidates_left_at_the_last_hour_rate_and_none_without_a_rate()
    {
        Assert.Equal(47.6, DescribeProgress.Eta(8088, 170));
        Assert.Null(DescribeProgress.Eta(8088, null)); Assert.Null(DescribeProgress.Eta(null, 170)); Assert.Null(DescribeProgress.Eta(100, 0));
        var p = Tracker(); for (int i = 0; i < 170; i++) p.Record("written", Ago(i % 55));
        var s = DescribeProgress.Summarize([p.ToJson(Now, 8088)], Now);
        Assert.Equal(170, s.Written1h); Assert.Equal(47.6, s.EtaHours);
        var j = DescribeProgress.ToJson(s, Now); Assert.Equal("2026-12-15T07:36:00Z", (string)j["etaAt"]!); Assert.Equal("progress", (string)j["source"]!);
        var idle = DescribeProgress.Summarize([Tracker().ToJson(Now, 50)], Now); Assert.Null(idle.EtaHours); Assert.Contains("ETA n/a", string.Join('\n', DescribeProgress.Lines(idle, Now)));
    }

    [Fact]
    public void Several_nodes_add_up_and_left_comes_from_the_newest_record()
    {
        var a = Tracker(); var b = new DescribeProgress("n2", "0.13.199", 4);
        a.Record("written", Ago(5)); a.Record("written", Ago(6)); b.Record("written", Ago(7)); b.Record("failed", Ago(8));
        var da = a.ToJson(Now.AddMinutes(-3), 900); var db = b.ToJson(Now.AddMinutes(-1), 880);
        var s = DescribeProgress.Summarize([da, db], Now);
        Assert.Equal(3, s.Written); Assert.Equal(3, s.Written1h); Assert.Equal(1, s.Failed24h); Assert.Equal(880, s.Left);
        Assert.Equal(["dw-cfg", "n2"], s.Nodes.Select(n => n.Node)); Assert.All(s.Nodes, n => Assert.True(n.Active));
        var stale = DescribeProgress.Summarize([a.ToJson(Now.AddMinutes(-30), 900)], Now); Assert.False(stale.Nodes[0].Active);   // a record over 5 minutes old: not running
    }

    [Fact]
    public async Task Flush_writes_this_nodes_own_file_at_most_once_a_minute_and_a_restart_continues_the_totals()
    {
        var s = new FakeStore(); var paths = new Paths("index/"); var p = Tracker();
        p.Record("written", DateTimeOffset.UtcNow);
        await p.FlushAsync(s, paths, 10, false, default);
        Assert.Equal("index/describe/progress/dw-cfg.json", Assert.Single(s.Names("index/describe/")));
        p.Record("written", DateTimeOffset.UtcNow); await p.FlushAsync(s, paths, 9, false, default);   // inside the minute: no second write
        Assert.Equal(1, (long)JsonNode.Parse(s.Blobs["index/describe/progress/dw-cfg.json"].Data)!["written"]!);
        await p.FlushAsync(s, paths, 9, true, default);                                                 // forced
        var doc = JsonNode.Parse(s.Blobs["index/describe/progress/dw-cfg.json"].Data)!; Assert.Equal(2, (long)doc["written"]!); Assert.Equal(9, (int)doc["left"]!); Assert.Equal("0.13.200", (string)doc["version"]!); Assert.Equal(20, (int)doc["lanes"]!);
        var again = Tracker(); again.Record("written", DateTimeOffset.UtcNow); await again.FlushAsync(s, paths, 8, true, default);   // a new process: loads its own record once
        Assert.Equal(3, (long)JsonNode.Parse(s.Blobs["index/describe/progress/dw-cfg.json"].Data)!["written"]!);
    }

    [Fact]
    public async Task Without_a_progress_record_the_block_comes_from_the_queue_and_says_so()
    {
        var s = new FakeStore(); var paths = new Paths("index/");
        await s.AddJob(paths, "describe", "a", Ago(600).ToString("yyyy-MM-ddTHH:mm:ssZ")); await s.AddJob(paths, "describe", "b", Ago(600).ToString("yyyy-MM-ddTHH:mm:ssZ")); await s.AddJob(paths, "describe", "c", Ago(600).ToString("yyyy-MM-ddTHH:mm:ssZ")); await s.AddJob(paths, "describe", "d", Ago(600).ToString("yyyy-MM-ddTHH:mm:ssZ"));
        string T(int m) => Ago(m).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var info = await s.GetAppendInfoAsync(paths.QueueLog, default);
        await s.AppendBlockAsync(paths.QueueLog, System.Text.Encoding.UTF8.GetBytes(string.Concat(new[]
        {
            new QLine { T = "claim", S = "a", Stages = ["describe"], By = "dw-cfg", Epoch = 1, At = T(21) },
            new QLine { T = "done", S = "a", Stage = "describe", By = "dw-cfg", Epoch = 1, Fin = true, At = T(20) },
            new QLine { T = "claim", S = "b", Stages = ["describe"], By = "dw-cfg", Epoch = 1, At = T(400) },
            new QLine { T = "done", S = "b", Stage = "describe", By = "dw-cfg", Epoch = 1, Fin = true, At = T(399) },
            new QLine { T = "claim", S = "c", Stages = ["describe"], By = "dw-cfg", Epoch = 1, At = T(31) },
            new QLine { T = "failed", S = "c", Stage = "describe", State = "failed", By = "dw-cfg", Epoch = 1, Fin = true, At = T(30), Attempt = 3, Permanent = true, Error = "boom" },
        }.Select(l => l.ToJson() + "\n"))), info!.Length, default);
        s.Blobs[paths.Node("dw-cfg")] = new FakeStore.Blob { Data = new NodeInfo { NodeId = "dw-cfg", Name = "dw", Kind = "desktop", Version = "0.13.199", Workers = 20, Stages = ["describe"], LastSeen = Now.ToString("yyyy-MM-ddTHH:mm:ssZ"), State = "working" }.ToBytes() };
        var q = new JobQueue(s, paths, "t"); await q.LoadAsync(default);
        var nodes = new List<NodeInfo> { NodeInfo.Parse(s.Blobs[paths.Node("dw-cfg")].Data)! };
        var before = s.Puts.Values.Sum();
        var sum = await DescribeProgress.BuildAsync(s, paths, nodes, q, Now, default);
        Assert.Equal(before, s.Puts.Values.Sum());   // read only
        Assert.Equal("queue", sum.Source); Assert.Equal(2, sum.Written); Assert.Equal(1, sum.Written1h); Assert.Equal(1, sum.Written24h.Equals(2) ? 1 : 0); Assert.Equal(1, sum.Failed24h); Assert.Equal(1, sum.Left);
        Assert.Equal(1.0, sum.EtaHours);
        Assert.Equal("0.13.199", sum.Nodes[0].Version); Assert.Equal(20, sum.Nodes[0].Lanes);
        var lines = DescribeProgress.Lines(sum, Now); Assert.Contains("from the queue", lines[0]);
        var snap = await StatusSnapshot.BuildAsync(s, paths, Now, default); Assert.Equal("queue", (string)snap["describe"]!["source"]!); Assert.Equal(1, (int)snap["describe"]!["left"]!);
    }

    [Fact]
    public async Task With_a_progress_record_the_snapshot_and_the_block_use_it()
    {
        var s = new FakeStore(); var paths = new Paths("index/"); var p = Tracker();
        for (int i = 0; i < 12; i++) p.Record("written", Ago(i)); p.Record("failed", Ago(3)); p.Record("held", Ago(4));
        s.Blobs[DescribeProgress.File(paths, "dw-cfg")] = new FakeStore.Blob { Data = System.Text.Encoding.UTF8.GetBytes(p.ToJson(Now, 120).ToJsonString()) };
        s.Blobs[paths.Node("dw-cfg")] = new FakeStore.Blob { Data = new NodeInfo { NodeId = "dw-cfg", Name = "dw", Kind = "desktop", Version = "0.13.200", Workers = 20, Stages = ["describe"], LastSeen = Now.ToString("yyyy-MM-ddTHH:mm:ssZ"), State = "working" }.ToBytes() };
        var snap = await StatusSnapshot.BuildAsync(s, paths, Now, default); var d = snap["describe"]!;
        Assert.Equal("progress", (string)d["source"]!); Assert.Equal(12, (long)d["written"]!); Assert.Equal(12, (int)d["writtenLastHour"]!); Assert.Equal(1, (int)d["failedLast24h"]!); Assert.Equal(1, (int)d["heldLast24h"]!); Assert.Equal(120, (int)d["left"]!); Assert.Equal(10.0, (double)d["etaHours"]!);
        var sum = DescribeProgress.Summarize([p.ToJson(Now, 120)], Now);
        Assert.Equal(
            ["Describe",
             "  written 12   1h 12   24h 12   left 120   ETA 10 h (~Dec 13 18:00 UTC at 12/h)",
             "  failed 24h 1   held 24h 1",
             "  node dw-cfg  v0.13.200  lanes 20  running  seen just now"], DescribeProgress.Lines(sum, Now));
    }

    [Fact]
    public void No_data_yet_says_so()
    {
        var s = DescribeProgress.FromQueue([], [], Now);
        Assert.Equal(["Describe: no data yet (no describe node has written a progress record, and the queue has no describe entries)"], DescribeProgress.Lines(s, Now));
    }

    // ---- the stage: one event per job

    static JobContext Ctx(FakeStore s, string id) => new() { Job = JobDescriptor.NewStep("describe", id), Stage = "describe", BlobName = id, Store = s, Paths = new Paths("index/"), NodeId = "dw-cfg", Token = default, ThreadShare = () => 1, Report = (_, _) => { } };
    static string G(string n) => Path.Combine(AppContext.BaseDirectory, "Describe", "golden", n);

    [Fact]
    public async Task The_stage_records_held_failed_gated_and_skipped_jobs_and_an_exception_as_failed()
    {
        var s = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(s, t);
        await s.PutAsync("index/search/head.yaml", System.Text.Encoding.UTF8.GetBytes("version: 1\n"), null, null, false, default);
        await GroupStore.WriteAsync(s, new Paths("index/"), new GroupSet(), 1, default);
        string state = "held";
        var st = new DescribeStage(new HttpClient(), new DescribeRunConfig(), DescribeRules.Load(G("rules.json")), Directory.CreateTempSubdirectory("dw").FullName)
        {
            Progress = Tracker(),
            ModelRun = (id, src, run, from, ct) => state == "boom" ? throw new InvalidOperationException("boom") : Task.FromResult(new JsonObject { ["state"] = state, ["why"] = "x" }),
        };
        foreach (var x in new[] { "held", "failed", "gated", "gated" }) { state = x; await st.RunAsync(Ctx(s, "u" + Guid.NewGuid().ToString("N")[..4])); }
        state = "boom"; await Assert.ThrowsAsync<InvalidOperationException>(() => st.RunAsync(Ctx(s, "ux")));
        var doc = st.Progress!.ToJson(DateTimeOffset.UtcNow, null);
        Assert.Equal((0L, 2L, 1L, 2L), ((long)doc["written"]!, (long)doc["failed"]!, (long)doc["held"]!, (long)doc["skipped"]!));
        Assert.Equal("index/describe/progress/dw-cfg.json", Assert.Single(s.Names("index/describe/")));   // the one file, written on the first job
    }
}
