using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.126 the pipeline's counts for the phone (owner, 2026-12-01): each upload counted once by where it stands, and one stored row per quarter hour for the graph.</summary>
public class QueueStatsTests
{
    static readonly Paths P = new("index/");
    const string At = "2026-12-01T08:00:00Z", Later = "2026-12-01T09:00:00Z";
    static QLine Add(string id, string stage, string state = "pending", string? hold = null, string due = At) => new() { T = "add", S = id, Stage = stage, State = state == "pending" ? null : state, Job = new JobDescriptor { Stage = stage, JobId = id, AddedAt = At }, At = At, Due = due, Hold = hold, AiScore = hold == null ? null : 0.7 };
    static QLine Done(string id, string stage, string state = "done") => new() { T = "done", S = id, Stage = stage, State = state, At = At, Fin = true };
    static QLine Failed(string id, string stage, string why) => new() { T = "failed", S = id, Stage = stage, State = "failed", Error = why, Permanent = true, At = At };

    [Fact]
    public async Task Every_upload_is_counted_once_by_where_it_stands()
    {
        var s = new FakeStore();
        var full = new JobQueue(s, P.DownloadQueue, "t"); await full.LoadAsync(default);
        var proc = new JobQueue(s, P, "t"); await proc.LoadAsync(default);
        var work = new JobQueue(s, P.DownloadWork, "t"); await work.LoadAsync(default);
        await work.AppendLinesAsync([Add("sampled", "download"), Add("wait2", "sample"), new QLine { T = "claim", S = "sampled", By = "node-2", Epoch = 1, At = At, Stages = ["download"] }], default);   // a claim made on the work queue
        await full.AppendLinesAsync([
            Add("ch-A", "refresh"), Add("ch-B", "refresh", due: "2026-12-05T00:00:00Z"), Add("ch-H", "refresh"),
            Add("unc", "download", Tags.Unclassified), Add("wait1", "sample"), Add("wait2", "sample"), Add("busy", "sample"),
            Add("sampled", "sample"), Add("sampled", "download"), Add("heldx", "sample"), Add("heldx", "download", hold: "ai"),
            Add("got", "sample"), Add("got", "download"), Add("dup", "sample"), Add("dup", "check"), Add("no", "download", Tags.Unclassified), Add("gone", "sample"), Add("bad", "sample"),
        ], default);
        await full.AppendLinesAsync([
            Failed("ch-H", "refresh", SourceHalt.Error("ch-H")), new QLine { T = "upd", S = "ch-A", Stage = "refresh", Job = new JobDescriptor { Stage = "refresh", JobId = "ch-A", Trusted = true } },
            new QLine { T = "claim", S = "busy", By = "node-1", Epoch = 1, At = At, Stages = ["sample"] },
            Done("sampled", "sample"), Done("heldx", "sample"), Done("got", "sample"), Done("got", "download"), Done("dup", "sample"), Done("dup", "check", "duplicate"),
            new QLine { T = "cls", S = "no", Stage = "download", State = "failed", Error = "classify: short 12 min", At = At }, Failed("gone", "sample", SourceHalt.Error("ch-H")), Failed("bad", "sample", "yt-dlp: private video"),
        ], default);
        await proc.AppendLinesAsync([Add("got", "process"), Add("p-done", "process"), Add("p-done", "describe"), Add("p-held", "process", hold: "ai"), Add("p-fail", "process"), Add("p-act", "process"), Add("p-act", "actors")], default);
        await proc.AppendLinesAsync([Add("p-halt", "process"), Add("p-dup", "process")], default);
        await proc.AppendLinesAsync([Done("p-done", "process"), Failed("p-fail", "process", "boom"), Done("p-act", "process"), Failed("p-halt", "process", SourceHalt.Error("ch-H")), Done("p-dup", "process", "duplicate")], default);
        // 0.13.130: downloaded uploads handed to processing with no process line: one nobody has taken, one a node holds
        await proc.AppendLinesAsync([new QLine { T = "enter", S = "e-wait", Data = "full", At = At }, new QLine { T = "enter", S = "e-busy", Data = "full", At = At }, new QLine { T = "claim", S = "e-busy", By = "proc-1", Epoch = 1, At = At, Stages = ["process"] }], default);
        var c = QueueStats.Count(full, proc, Later, work);
        Assert.Equal((1, 2, 1, 0), (c["unclassified"], c["sampleWaiting"], c["sampling"], c["checkWaiting"]));
        Assert.Equal((0, 1, 1, 1, 1, 1, 1, 1), (c["downloadReady"], c["downloading"], c["heldAi"], c["downloaded"], c["duplicates"], c["rejected"], c["halted"], c["failed"] + c["unavailable"]));   // 0.13.156: bad (private) is "unavailable", not "failed"
          Assert.Equal((1, 0), (c["unavailable"], c["failed"]));   // sampled is in a node's hands (the work queue's claim); gone was halted with its source, bad failed
        Assert.Equal(1, QueueStats.Count(full, proc, Later)["downloadReady"]);   // without the work queue the claim is not seen
        Assert.Equal((2, 1, 2, 1, 1, 1, 1), (c["processWaiting"], c["processing"], c["processed"], c["processHeldAi"], c["describeWaiting"], c["actorsWaiting"], c["processFailed"]));
        Assert.Equal((3, 1, 1, 1), (c["sources"], c["sourcesTrusted"], c["sourcesHalted"], c["listingsDue"]));   // ch-B is not due yet, ch-H is halted
        Assert.Equal(QueueStats.Keys.OrderBy(k => k, StringComparer.Ordinal), c.Keys);   // every key is always there, so the page's table has no holes
        // 0.13.135: in the walk from the table, what waits is what the walk has open; the queue's own waiting entries are reported apart
        var w = QueueStats.ForWalk(QueueStats.Count(full, proc, Later, work), 7); Assert.Equal((7, 2), (w["sampleWaiting"], w["queueWaiting"])); Assert.Equal(0, c["queueWaiting"]);
    }

    [Fact]
    public async Task One_row_per_quarter_hour_is_kept_and_read_back_oldest_first()
    {
        var t = new FakeMediaTable(); var counts = new SortedDictionary<string, int> { ["sampleWaiting"] = 10, ["downloaded"] = 3 };
        var t0 = new DateTimeOffset(2026, 11, 30, 23, 50, 12, TimeSpan.Zero);
        await QueueStats.RecordAsync(t, counts, t0, default); counts["downloaded"] = 4;
        await QueueStats.RecordAsync(t, counts, t0.AddMinutes(4), default);            // the same quarter: merged into its row
        counts["downloaded"] = 9; await QueueStats.RecordAsync(t, counts, t0.AddMinutes(20), default);   // 00:10 of the next month: another partition
        Assert.Equal("2026-11-30T23:45:00Z", QueueStats.RowKey(t0)); Assert.Equal("stats-202611", QueueStats.Partition(t0)); Assert.Equal("stats-202612", QueueStats.Partition(t0.AddMinutes(20)));
        var h = await QueueStats.HistoryAsync(t, t0.AddMinutes(25), 2, default);
        Assert.Equal(["2026-11-30T23:45:00Z", "2026-12-01T00:00:00Z"], h.Select(o => (string)o["t"]!)); Assert.Equal((4, 9, 10), ((int)h[0]["downloaded"]!, (int)h[1]["downloaded"]!, (int)h[1]["sampleWaiting"]!));
        Assert.Empty(await QueueStats.HistoryAsync(t, t0.AddDays(3), 1, default)); Assert.Empty(await QueueStats.HistoryAsync(null, t0, 2, default)); await QueueStats.RecordAsync(null, counts, t0, default);
    }
}
