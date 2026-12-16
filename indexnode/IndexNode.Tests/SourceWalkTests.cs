using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.128 the source walk (owner, 2026-12-01): work is handed out by the place of an upload's source, newest first within it; a source never listed in full is listed first.</summary>
public class SourceWalkTests
{
    static readonly Paths P = new("index/");
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
    static string At => Protocol.Utc(T0);
    static QLine Src(string id, int pri = 0, long? subs = null, bool listed = true, string? polled = null) => QLine.Add(id, "refresh", new JobDescriptor { Stage = "refresh", JobId = id, Kind = id.StartsWith("pl-") ? "playlist" : "channel", Id = id[3..], Name = id, Schedule = "once", AddedAt = At, Priority = pri, Subscribers = subs, ListedFull = listed ? At : null, LastPolled = polled, Run = "refresh" }, At, pri, At, "done");
    static QLine Up(string id, string? source, string day, int pri = 0, string stage = "sample", string? state = null, int? own = null) => QLine.Add(id, stage, new JobDescriptor { Stage = stage, JobId = id, Url = "https://www.youtube.com/watch?v=" + id, AddedAt = At, Pub = day + "T00:00:00Z", Source = source, Sources = source == null ? null : [source], Priority = pri, OwnPriority = own, Duration = 4000 }, At, pri, At, state);

    /// <summary>ch-H is the owner's pick (200); at 0: one video added by hand, a playlist, ch-B (5,000 subscribers), ch-A (100). "none" records no source and keeps its stamped 50; x1's only source is halted.</summary>
    static QLine[] Lines() =>
    [
        Src("ch-A", subs: 100), Src("ch-B", subs: 5000), Src("pl-P"), Src("ch-H", 200), Src("ch-X", 900),
        new QLine { T = "failed", S = "ch-X", Stage = "refresh", State = "failed", Error = SourceHalt.Error("ch-X", "test"), Permanent = true, At = At },
        Up("a1", "ch-A", "2026-11-01"), Up("b1", "ch-B", "2026-11-02"), Up("b2", "ch-B", "2026-11-09"), Up("p1", "pl-P", "2026-10-01"), Up("h1", "ch-H", "2026-09-01", 200),
        Up("own", null, "2026-08-01", own: 0), Up("none", null, "2026-11-20", 50), Up("x1", "ch-X", "2026-11-25", 900),
        Up("bd", "ch-B", "2026-11-03", state: "done"), Up("bd", null, "2026-11-03", stage: "download"),   // sampled and checked: its download is ready
    ];

    sealed class Rig
    {
        public FakeStore S = new() { Clock = () => T0 }; public JobQueue Full = null!, Work = null!, Proc = null!; public DownloadService Svc = null!;
        public static async Task<Rig> Make(bool walk, params QLine[] lines)
        {
            var r = new Rig();
            r.Full = new JobQueue(r.S, P.DownloadQueue, "svc", () => T0); await r.Full.LoadAsync(default);
            r.Work = new JobQueue(r.S, P.DownloadWork, "svc", () => T0); await r.Work.LoadAsync(default);
            r.Proc = new JobQueue(r.S, P.ProcessQueue, "svc", () => T0); await r.Proc.LoadAsync(default);
            await r.Full.AppendLinesAsync(lines, default);
            r.Svc = new DownloadService(r.Full, r.Work, r.Proc, (id, ct) => Task.FromResult<JsonObject?>(new JsonObject { ["decision"] = "new" }), 10) { WalkOverride = walk, Clock = () => T0 };
            return r;
        }
        public async Task<List<string>> Take(int n, params string[] stages)
        {
            var got = new List<string>();
            for (int i = 0; i < n; i++) if (await Svc.NextAsync("n" + i, stages, default) is { } c) got.Add(c.Subject + "/" + c.Stage);
            return got;
        }
    }

    [Fact]
    public async Task The_walk_goes_by_source_priority_then_video_playlist_channel_then_subscribers()
    {
        var r = await Rig.Make(true, Lines());
        var plan = r.Full.Read(st => SourceWalk.Plan(st, At));
        Assert.Equal(["ch-H", "(no source recorded)", "(added by hand)", "pl-P", "ch-B", "ch-A"], plan.Select(p => p.Source.Id));
        var b = plan.First(p => p.Source.Id == "ch-B"); Assert.Equal((2, 1, "2026-11-09T00:00:00Z"), (b.Waiting, b.Ready, b.Newest));
        Assert.Equal(2, plan.First(p => p.Source.Id == "(no source recorded)").Waiting);   // none, and x1 whose source is halted
        var src = r.Full.Read(st => SourceWalk.Sources(st, At)); Assert.False(src.ContainsKey("ch-X"));
        Assert.Equal(SourceWalk.Key.Last, r.Full.Read(st => SourceWalk.KeyOf(st.Get("x1")!, src)));
    }

    [Fact]
    public async Task In_walk_mode_nodes_are_handed_work_in_the_walks_order_and_in_queue_mode_by_the_stamped_priority()
    {
        var r = await Rig.Make(true, Lines());
        // the owner's pick; the upload with no source (stamped 50); the video added by hand; the playlist; ch-B: its ready download, then newest first; ch-A; last the upload of the halted source
        Assert.Equal(["h1/sample", "none/sample", "own/sample", "p1/sample", "bd/download", "b2/sample", "b1/sample", "a1/sample", "x1/sample"], await r.Take(10, "sample", "download"));
        var q = await Rig.Make(false, Lines());
        Assert.Equal(["x1/sample", "h1/sample", "none/sample"], await q.Take(3, "sample", "download"));   // as before 0.13.128
    }

    [Fact]
    public async Task The_walk_lists_source_by_source_and_not_the_sources_further_down()
    {
        // ch-A (300) has nothing waiting and was never listed; ch-H (200, listed) has more uploads waiting than the window holds; ch-Z (0) was never listed either, far down the walk
        var lines = new List<QLine> { Src("ch-A", 300, listed: false), Src("ch-H", 200), Src("ch-Z", listed: false), Up("z1", "ch-Z", "2026-11-01") };
        for (int i = 0; i < SourceWalk.Window + 20; i++) lines.Add(Up("h" + i.ToString("D4"), "ch-H", "2026-11-" + (1 + i % 28).ToString("D2"), 200));
        var r = await Rig.Make(true, lines.ToArray());
        await r.Svc.TopUpAsync(default);
        Assert.Equal(Protocol.RefreshNowPriority, r.Full.Read(f => f.Entry("ch-A", "refresh"))!.Priority); Assert.NotNull(r.Work.Read(w => w.Entry("ch-A", "refresh")));   // reached: listed first
        var z = r.Full.Read(f => f.Entry("ch-Z", "refresh"))!; Assert.Equal(("done", 0), (z.State, z.Priority)); Assert.Null(r.Work.Read(w => w.Entry("ch-Z", "refresh")));   // not reached: not listed ahead
        Assert.Equal(["ch-A/refresh", "h0027/sample"], await r.Take(2, "refresh", "sample"));   // the listing, then ch-H's newest
    }

    [Fact]
    public async Task A_source_never_listed_in_full_is_listed_first_and_its_listing_records_the_subscribers()
    {
        var r = await Rig.Make(true, Src("ch-L"), Src("ch-N", listed: false), Src("ch-M", 100, listed: false), Src("ch-T", 300, listed: false, polled: Protocol.Utc(T0.AddHours(-2))), Up("l1", "ch-L", "2026-11-01"));
        Assert.Equal(["ch-M", "ch-N"], r.Full.Read(st => SourceWalk.FirstListings(st, At, Protocol.Utc(T0 - SourceWalk.ListAgain)).ToList()));   // ch-T was tried two hours ago (its listing did not come back full): not again today
        await r.Svc.TopUpAsync(default);
        foreach (var id in new[] { "ch-M", "ch-N" }) Assert.Equal(("pending", Protocol.RefreshNowPriority), (r.Work.Read(w => w.Entry(id, "refresh"))!.State, r.Work.Read(w => w.Entry(id, "refresh"))!.Priority));
        Assert.Null(r.Work.Read(w => w.Entry("ch-L", "refresh"))); Assert.Null(r.Work.Read(w => w.Entry("ch-T", "refresh")));
        // a downloader lists ch-M in full and reports 4,200 subscribers
        var dl = new JobQueue(r.S, P.DownloadWork, "dl1", () => T0, downloader: true); await dl.LoadAsync(default);
        var h = await dl.TryClaimAsync("ch-M", s => ["refresh"], default); Assert.NotNull(h);
        var body = Sources.Clone(r.Work.Read(w => w.Entry("ch-M", "refresh"))!.Job!); body.LastPolled = At; body.Result = new RunResult { Full = true, Subscribers = 4200, Listed = [new ListedEntry { Id = "m0000000001", Title = "t", Duration = 4000, Pub = "2026-11-30T00:00:00Z" }] };
        await h!.AppendAsync([new QLine { T = "done", Stage = "refresh", Job = body, State = "pending", Due = Protocol.Utc(T0.AddDays(1)) }], true, default);   // as a refresh ends on a downloader: due again at its next time
        await r.Svc.FoldRunsAsync(default);
        var m = r.Full.Read(f => f.Entry("ch-M", "refresh"))!; Assert.Equal((4200L, At, 100), (m.Job!.Subscribers, m.Job.ListedFull, m.Priority));
        Assert.Equal(4200, r.Full.Read(st => SourceWalk.Sources(st, At))["ch-M"].Key.Subscribers);
        Assert.Empty(r.Full.Read(st => SourceWalk.FirstListings(st, At, Protocol.Utc(T0 - SourceWalk.ListAgain)).ToList()));   // ch-M is listed, ch-N is asked for already
        Assert.Equal(Protocol.RefreshNowPriority, r.Full.Read(f => f.Entry("ch-N", "refresh"))!.Priority);
        Assert.Equal(["ch-N/refresh", "l1/sample"], await r.Take(3, "refresh", "sample"));   // the listing before any upload
    }

    [Fact]
    public async Task A_listing_only_node_is_always_given_the_next_listing_whether_the_walk_is_on_or_not()
    {
        // walk off: nothing is listed for a node that also samples, but a node that asks for listings alone gets the never-listed sources in walk order, one per ask
        var r = await Rig.Make(false, Src("ch-L"), Src("ch-N", listed: false), Src("ch-M", 100, listed: false), Up("l1", "ch-L", "2026-11-01"));
        Assert.Equal(["l1/sample"], await r.Take(2, "refresh", "sample"));
        Assert.Equal(["ch-M/refresh", "ch-N/refresh"], await r.Take(3, "refresh"));   // then nothing: ch-L is listed and not due
        Assert.Equal(Protocol.RefreshNowPriority, r.Full.Read(f => f.Entry("ch-M", "refresh"))!.Priority);
    }

    [Fact]
    public async Task Every_upload_of_a_source_is_in_exactly_one_place()
    {
        var r = await Rig.Make(false, Lines());
        await r.Full.AppendLinesAsync([Up("a2", "ch-A", "2026-10-01", stage: "download", state: "unclassified"), Up("a3", "ch-A", "2026-10-02", stage: "download"),
            new QLine { T = "cls", S = "a3", Stage = "download", State = "failed", Error = "classify: clip", At = At }, Up("a4", "ch-A", "2026-10-03"), Up("a4", "ch-A", "2026-10-03", stage: "check"),
            new QLine { T = "done", S = "a4", Stage = "sample", State = "done", At = At, Fin = true }, new QLine { T = "done", S = "a4", Stage = "check", State = "duplicate", At = At, Fin = true }], default);
        // a5 was downloaded and processed, a6 was handed over and waits for a box, a7 is held as AI at processing: the processing queue says where they are
        await r.Proc.AppendLinesAsync([new QLine { T = "enter", S = "a5", Data = "full", At = At, Job = new JobDescriptor { Stage = "download", JobId = "a5", Source = "ch-A" } }, new QLine { T = "enter", S = "a6", Data = "full", At = At, Job = new JobDescriptor { Stage = "download", JobId = "a6", Source = "ch-A" } },
            QLine.Add("a5", "process", new JobDescriptor { Stage = "process", JobId = "a5" }, At, 0, At), new QLine { T = "done", S = "a5", Stage = "process", State = "done", At = At, Fin = true },
            new QLine { T = "enter", S = "a7", Data = "full", At = At, Job = new JobDescriptor { Stage = "download", JobId = "a7", Source = "ch-A" } }, new QLine { T = "add", S = "a7", Stage = "process", Job = new JobDescriptor { Stage = "process", JobId = "a7" }, At = At, Due = At, Hold = "ai" }], default);
        var by = SourceAccount.ByRecordedSource(r.Full, r.Proc);
        Assert.Equal("1 unclassified, 1 turnedDown, 1 waiting", SourceAccount.Text(by["ch-A"].Where(k => k.Key is "unclassified" or "turnedDown" or "waiting").ToDictionary(k => k.Key, k => k.Value)));
        Assert.Equal((1, 2, 1, 1), (by["ch-A"]["duplicate"], by["ch-B"]["waiting"], by["ch-B"]["ready"], by["ch-H"]["waiting"]));
        // by members: the table's rows for a playlist whose videos were queued under their channels, one never queued, one marked gone
        var t = new FakeMediaTable();
        foreach (var id in new[] { "a1", "a3", "a4", "a5", "a6", "a7", "b1", "bd", "zz" }) await t.InsertOrMergeAsync("member-pl-X", id, new JsonObject { ["firstSeen"] = At, ["duration"] = 4000, ["goneAt"] = id == "zz" ? At : "" }, default);
        var m = (await SourceAccount.OfMembersAsync(r.Full, r.Proc, t, "pl-X", default))!;
        Assert.Equal((9, 1), (m.Listed, m.Gone)); Assert.Equal(9, m.Account.Values.Sum());
        Assert.Equal("1 notQueued, 1 turnedDown, 2 waiting, 1 ready, 1 heldAi, 1 duplicate, 1 downloaded, 1 processed", SourceAccount.Text(m.Account));
        Assert.Null(await SourceAccount.OfMembersAsync(r.Full, r.Proc, t, "pl-none", default)); Assert.Null(await SourceAccount.OfMembersAsync(r.Full, r.Proc, null, "pl-X", default));
    }

    [Fact]
    public async Task The_listing_reports_the_subscriber_count_and_control_switches_the_walk()
    {
        Assert.Equal(12345, RefreshStage.ParseSubs(RefreshStage.SubsMark + "\t12345")); Assert.Null(RefreshStage.ParseSubs(RefreshStage.SubsMark + "\tNA")); Assert.Null(RefreshStage.ParseSubs("abcdefghijk\tUCx\tname"));
        Assert.Null(RefreshStage.ParseLine(RefreshStage.SubsMark + "\t12345"));   // an older parser skips the line
        var s = new FakeStore();
        Assert.False(ControlFile.Parse(null).WalkOn);
        Assert.True((await ControlWatcher.SetDownloadSourceAsync(s, P, "walk", "t", default)).WalkOn);
        var c = await ControlWatcher.SetYoutubeGapAsync(s, P, "45", "t", default); c = await ControlWatcher.SetYoutubeGapAsync(s, P, "off", "t", default);
        Assert.True(c.WalkOn);   // turning one download setting off leaves the others
        c = await ControlWatcher.SetDownloadSourceAsync(s, P, "queue", "t", default); Assert.False(c.WalkOn); Assert.Null(c.Downloads);
        await Assert.ThrowsAsync<ArgumentException>(() => ControlWatcher.SetDownloadSourceAsync(s, P, "fast", "t", default));
    }
}
