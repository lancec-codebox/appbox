using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.124 the owner's hand on a source from the phone (owner, 2026-12-01): the list, trusted (the AI classify is skipped, the rules stay), priority.</summary>
public class SourceAdminTests
{
    static readonly Paths P = new("index/");
    const string At = "2026-12-01T08:00:00Z";
    static JobDescriptor Dl(string id, string? source, double? minutes, string stage = "download") => new() { Stage = stage, JobId = id, Url = "https://www.youtube.com/watch?v=" + id, AddedAt = At, Source = source, Duration = minutes * 60, Title = "t " + id };
    static QLine Add(string id, string stage, JobDescriptor job, string state = "pending", int? pri = null) => QLine.Add(id, stage, job, At, pri, At, state);
    static QLine Rejected(string id, string why) => new() { T = "cls", S = id, Stage = "download", State = "failed", Error = "classify: " + why, At = At };

    static async Task<JobQueue> QueueAsync()
    {
        var q = new JobQueue(new FakeStore(), P.DownloadQueue, "t"); await q.LoadAsync(default);
        await q.AppendLinesAsync([
            Add("ch-A", "refresh", new JobDescriptor { Stage = "refresh", JobId = "ch-A", Kind = "channel", Id = "A", Name = "Alpha", Schedule = "1d", Members = 7, Priority = 0 }),
            Add("pl-B", "refresh", new JobDescriptor { Stage = "refresh", JobId = "pl-B", Kind = "playlist", Id = "B", Name = "Beta", Priority = 200 }, pri: 200),
            Add("newLong", "download", Dl("newLong", "ch-A", 90), Tags.Unclassified), Add("newShort", "download", Dl("newShort", "ch-A", 40), Tags.Unclassified), Add("newNoLen", "download", Dl("newNoLen", "ch-A", null), Tags.Unclassified),
            Add("aiSaidNo", "download", Dl("aiSaidNo", "ch-A", 95), Tags.Unclassified), Add("ruleSaidNo", "download", Dl("ruleSaidNo", "ch-A", 30), Tags.Unclassified),
            Add("oldNoTag", "download", Dl("oldNoTag", null, 120), Tags.Unclassified),                                  // queued before jobs recorded their source: known only as a member
            Add("waiting", "sample", Dl("waiting", "ch-A", 100, "sample")), Add("held", "download", Dl("held", "ch-A", 100)),
            Add("other", "download", Dl("other", "pl-B", 90), Tags.Unclassified), Add("otherWait", "sample", Dl("otherWait", "pl-B", 90, "sample")),
        ], default);
        await q.AppendLinesAsync([Rejected("aiSaidNo", "other not a drama: a product review"), Rejected("ruleSaidNo", "short 30 min: shorter than 60 min"), Rejected("oldNoTag", "clip a scene cut"),
            new QLine { T = "hold", S = "held", Stage = "download", Hold = "ai", AiScore = 0.7, At = At }], default);
        return q;
    }

    [Fact]
    public async Task The_list_shows_each_source_with_what_waits_for_it_highest_priority_first()
    {
        var q = await QueueAsync(); var rows = SourceAdmin.List(q);
        Assert.Equal(["pl-B", "ch-A"], rows.Select(r => r.Id));
        var a = rows[1]; Assert.Equal(("Alpha", "channel", 0, "1d", false, false, 7), (a.Name, a.Kind, a.Priority, a.Schedule, a.Trusted, a.Halted, a.Members));
        Assert.Equal((1, 0, 1, 3), (a.Waiting, a.Ready, a.HeldAi, a.Unclassified)); Assert.Equal("https://www.youtube.com/channel/A", a.Url); Assert.Equal("https://www.youtube.com/playlist?list=B", rows[0].Url);
        Assert.Equal((1, 1), (rows[0].Waiting, rows[0].Unclassified));
        await q.AppendLinesAsync([new QLine { T = "failed", S = "ch-A", Stage = "refresh", State = "failed", Error = SourceHalt.Error("ch-A", "app:phone"), Permanent = true, At = At }], default);
        a = SourceAdmin.List(q).First(r => r.Id == "ch-A"); Assert.True(a.Halted); Assert.Equal("source halted: ch-A (app:phone)", a.HaltReason);
    }

    [Fact]
    public async Task Trusted_decides_the_unclassified_by_the_rules_and_opens_again_what_only_the_AI_turned_down()
    {
        var q = await QueueAsync(); string[] members = ["newLong", "newShort", "newNoLen", "aiSaidNo", "ruleSaidNo", "oldNoTag", "waiting", "held"];
        var dry = await SourceAdmin.SetTrustedAsync(q, "ch-A", true, members, true, default);
        Assert.Equal((true, 3, 1, 2, 1), (dry.Changed, dry.Decided, dry.Candidates, dry.Reopened, dry.StillRejected));
        Assert.Equal(Tags.Unclassified, q.Read(st => st.Entry("newLong", "download")!.State));   // dry: nothing written
        var r = await SourceAdmin.SetTrustedAsync(q, "ch-A", true, members, false, default);
        Assert.Equal((true, 3, 1, 2, 1), (r.Changed, r.Decided, r.Candidates, r.Reopened, r.StillRejected));
        Assert.True(q.Read(st => st.Entry("ch-A", "refresh")!.Job!.Trusted)); Assert.True(SourceAdmin.List(q).First(x => x.Id == "ch-A").Trusted);
        Assert.Equal("pending", q.Read(st => st.Entry("newLong", "download")!.State));
        var s = q.Read(st => st.Entry("newShort", "download"))!; Assert.Equal(("failed", "classify: short 40 min: shorter than 60 min"), (s.State, s.LastError));
        Assert.Equal("classify: no length no length in the listing", q.Read(st => st.Entry("newNoLen", "download")!.LastError));
        var again = q.Read(st => st.Entry("aiSaidNo", "download"))!; Assert.Equal(("pending", null, null), (again.State, again.LastError, again.Permanent)); Assert.Null(again.Job!.Reason);
        var old = q.Read(st => st.Entry("oldNoTag", "download"))!; Assert.Equal(("pending", "ch-A"), (old.State, old.Job!.Source));   // a member without a tag: opened, and tagged now
        Assert.Equal("failed", q.Read(st => st.Entry("ruleSaidNo", "download")!.State));                                                // a rule turned it down
        Assert.Equal(Tags.Unclassified, q.Read(st => st.Entry("other", "download")!.State));                                            // another source's
        // a second call changes nothing more; clearing trusted leaves the uploads as they are
        var twice = await SourceAdmin.SetTrustedAsync(q, "ch-A", true, members, false, default); Assert.Equal((false, 0, 0), (twice.Changed, twice.Decided, twice.Reopened));
        var off = await SourceAdmin.SetTrustedAsync(q, "ch-A", false, members, false, default); Assert.True(off.Changed); Assert.Null(q.Read(st => st.Entry("ch-A", "refresh")!.Job!.Trusted));
        await Assert.ThrowsAsync<ArgumentException>(() => SourceAdmin.SetTrustedAsync(q, "ch-none", true, null, false, default));
    }

    [Fact]
    public async Task A_trusted_sources_new_upload_is_decided_by_the_rules_before_a_classify_batch_and_others_are_left_for_the_AI()
    {
        var q = await QueueAsync(); await SourceAdmin.SetTrustedAsync(q, "ch-A", true, null, false, default);
        await q.AppendLinesAsync([Add("later", "download", Dl("later", "ch-A", 75), Tags.Unclassified), Add("laterShort", "download", Dl("laterShort", "ch-A", 12), Tags.Unclassified)], default);
        Assert.Equal(2, await SourceAdmin.DecideTrustedAsync(q, default));
        Assert.Equal("pending", q.Read(st => st.Entry("later", "download")!.State)); Assert.Equal("failed", q.Read(st => st.Entry("laterShort", "download")!.State));
        Assert.Equal(Tags.Unclassified, q.Read(st => st.Entry("other", "download")!.State)); Assert.Equal(0, await SourceAdmin.DecideTrustedAsync(q, default));
    }

    [Fact]
    public async Task Update_members_makes_the_listing_due_now_ahead_of_everything_and_a_halted_source_is_refused()
    {
        var q = await QueueAsync();
        await q.AppendLinesAsync([new QLine { T = "done", S = "ch-A", Stage = "refresh", State = "done", At = At }], default);   // listed before: nothing due
        Assert.True(await SourceAdmin.ListNowAsync(q, "ch-A", default));
        var e = q.Read(st => st.Entry("ch-A", "refresh"))!; Assert.Equal(("pending", Protocol.RefreshNowPriority), (e.State, e.Priority)); Assert.Equal("refresh", e.Job!.Run);
        await Assert.ThrowsAsync<ArgumentException>(() => SourceAdmin.ListNowAsync(q, "ch-none", default));
        await q.AppendLinesAsync([new QLine { T = "failed", S = "pl-B", Stage = "refresh", State = "failed", Error = SourceHalt.Error("pl-B"), Permanent = true, At = At }], default);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => SourceAdmin.ListNowAsync(q, "pl-B", default)); Assert.Contains("halted", ex.Message);
        Assert.Equal("failed", q.Read(st => st.Entry("pl-B", "refresh")!.State));
    }

    [Fact]
    public async Task The_list_takes_a_listings_outcome_from_the_table_and_says_when_a_listing_is_queued()
    {
        var q = await QueueAsync(); var t = new FakeMediaTable();
        await t.InsertOrMergeAsync(SourceTable.SourcePartition, "ch-A", new System.Text.Json.Nodes.JsonObject { ["lastFullAt"] = "2026-12-02T07:44:04Z", ["listed"] = 25, ["present"] = 24, ["lastResult"] = "25 listed: 25 new, 0 missed, 0 gone, 0 back" }, default);
        var rows = await SourceAdmin.WithListingsAsync(SourceAdmin.List(q), t, default); var a = rows.First(r => r.Id == "ch-A"); var b = rows.First(r => r.Id == "pl-B");
        Assert.Equal(("2026-12-02T07:44:04Z", 24, "25 listed: 25 new, 0 missed, 0 gone, 0 back"), (a.LastListed, a.Members, a.LastResult)); Assert.Null(b.LastListed); Assert.Null(b.LastResult);
        Assert.Same(rows, await SourceAdmin.WithListingsAsync(rows, null, default));
        Assert.False(a.ListingQueued); await SourceAdmin.ListNowAsync(q, "ch-A", default);
        a = SourceAdmin.List(q).First(r => r.Id == "ch-A"); Assert.True(a.ListingQueued); Assert.Equal(0, a.Priority);   // the 500 of a hand-made listing is not the source's priority
    }

    [Fact]
    public async Task A_source_whose_listing_is_finished_takes_a_new_priority_and_the_list_gives_its_place_in_the_walk()
    {
        var q = await QueueAsync();
        await q.AppendLinesAsync([new QLine { T = "done", S = "pl-B", Stage = "refresh", State = "done", At = At }], default);   // schedule once: its entry is final
        await SourceAdmin.SetPriorityAsync(q, "pl-B", 250, null, false, default);
        Assert.Equal(250, q.Read(st => st.Entry("pl-B", "refresh")!.Job!.Priority));
        var rows = SourceAdmin.List(q); Assert.Equal((250, 1), (rows.First(r => r.Id == "pl-B").Priority, rows.First(r => r.Id == "pl-B").Walk)); Assert.Equal(2, rows.First(r => r.Id == "ch-A").Walk);
        // a listing asked for by hand keeps its place at the front when the priority is set
        await SourceAdmin.ListNowAsync(q, "ch-A", default); await SourceAdmin.SetPriorityAsync(q, "ch-A", 300, null, false, default);
        var a = q.Read(st => st.Entry("ch-A", "refresh"))!; Assert.Equal((Protocol.RefreshNowPriority, 300), (a.Priority, a.Job!.Priority));
        rows = SourceAdmin.List(q); Assert.Equal((300, 1, true), (rows.First(r => r.Id == "ch-A").Priority, rows.First(r => r.Id == "ch-A").Walk, rows.First(r => r.Id == "ch-A").ListingQueued));
    }

    [Fact]
    public async Task Priority_goes_to_the_source_and_to_everything_of_it_that_is_waiting()
    {
        var q = await QueueAsync();
        Assert.Equal(5, await SourceAdmin.SetPriorityAsync(q, "ch-A", 300, ["oldNoTag"], true, default)); Assert.Equal(0, q.Read(st => st.Entry("waiting", "sample")!.Priority));   // dry
        int n = await SourceAdmin.SetPriorityAsync(q, "ch-A", 300, ["oldNoTag"], false, default); Assert.Equal(5, n);   // the 4 unclassified with a tag + waiting + held; ruleSaidNo, aiSaidNo, oldNoTag are final
        Assert.Equal(300, q.Read(st => st.Entry("waiting", "sample")!.Priority)); Assert.Equal(300, q.Read(st => st.Entry("held", "download")!.Priority)); Assert.Equal(300, q.Read(st => st.Entry("newLong", "download")!.Priority));
        Assert.Equal(300, q.Read(st => st.Entry("ch-A", "refresh")!.Job!.Priority)); Assert.Equal(0, q.Read(st => st.Entry("otherWait", "sample")!.Priority));
        Assert.Equal(["ch-A", "pl-B"], SourceAdmin.List(q).Select(r => r.Id));
        Assert.Equal(0, await SourceAdmin.SetPriorityAsync(q, "ch-A", 300, null, false, default));
    }

    [Fact]
    public async Task A_channel_source_gets_its_handle_and_title_from_the_listing_line_and_from_the_uploads_records()
    {
        // 0.13.151 (owner 2026-12-05): youtube.com/@Heart-beating-Screening was a source already, stored as 花间短剧场, and the app's filter could not find it
        var a = RefreshStage.ParseAbout(RefreshStage.SubsMark + "\t20900\t@Heart-beating-Screening\t花间短剧场")!; Assert.Equal((20900L, "@Heart-beating-Screening", "花间短剧场"), (a.Subscribers, a.Handle, a.Title));
        var na = RefreshStage.ParseAbout(RefreshStage.SubsMark + "\tNA\tNA\tNA")!; Assert.Null(na.Subscribers); Assert.Null(na.Handle); Assert.Null(na.Title);
        Assert.Equal(12345, RefreshStage.ParseAbout(RefreshStage.SubsMark + "\t12345")!.Subscribers);   // an older node's line
        Assert.Null(RefreshStage.ParseAbout("abcdefghijk\tUCx\tChan\t100\tpublic\tNA\tNA\tT"));
        Assert.Equal("@甜椰子剧场", Sources.HandleOf("https://m.youtube.com/@%E7%94%9C%E6%A4%B0%E5%AD%90%E5%89%A7%E5%9C%BA/videos")); Assert.Null(Sources.HandleOf("https://www.youtube.com/channel/UCx"));
        static System.Text.Json.Nodes.JsonObject Rec(string channel, string date, string? handle, string? title) => new() { ["youtube"] = new System.Text.Json.Nodes.JsonObject { ["channelId"] = channel, ["uploadDate"] = date, ["channel"] = title, ["info"] = handle == null ? null : new System.Text.Json.Nodes.JsonObject { ["uploader_id"] = handle } } };
        var names = SourceAdmin.NamesFromRecords([Rec("A", "20260801", "@old-handle", "Old Title"), Rec("A", "20260907", "@alpha", "Alpha Short Drama"), Rec("A", "20260910", null, null), Rec("B", "20260101", "@beta", "Beta"), new()]);
        Assert.Equal(("@alpha", "Alpha Short Drama"), names["A"]);                                        // the channel's newest upload says it
        var q = await QueueAsync();
        Assert.Equal((1, 1), await SourceAdmin.SetNamesAsync(q, names, true, default)); Assert.Null(q.Read(st => st.Entry("ch-A", "refresh")!.Job!.Handle));   // dry
        Assert.Equal((1, 1), await SourceAdmin.SetNamesAsync(q, names, false, default));
        var row = SourceAdmin.List(q).First(r => r.Id == "ch-A"); Assert.Equal(("@alpha", "Alpha Short Drama", "Alpha", 0), (row.Handle, row.Title, row.Name, row.Priority));
        Assert.Null(SourceAdmin.List(q).First(r => r.Id == "pl-B").Handle);                                   // a playlist is left alone
        Assert.Equal((1, 0), await SourceAdmin.SetNamesAsync(q, new Dictionary<string, (string? Handle, string? Title)> { ["A"] = ("@other", "Other") }, false, default));   // what a source has is kept
    }
}
