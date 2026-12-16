using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.117: the download service compares a refresh's full listing with the member rows of the media table; the downloader only reports; the one-off import.</summary>
public class SourceMembershipTests
{
    static readonly Paths P = new("index/");
    static string Vid(int i) => "v" + i.ToString("D10");
    static ListedEntry L(int i) => new() { Id = Vid(i), Title = "t" + i, Duration = 60, ChannelId = "UCx", Pub = "2026-11-" + (1 + i % 20).ToString("D2") + "T00:00:00Z", PubSource = PubTime.Listing };

    sealed class Rig
    {
        public DateTimeOffset Clock = DateTimeOffset.Parse("2026-11-22T12:00:00Z");
        public FakeStore S = null!; public FakeMediaTable T = new(); public JobQueue Full = null!, Work = null!, Proc = null!, Dl = null!; public DownloadService Svc = null!; public string Source = "";
        int n;
        public static async Task<Rig> Make(string source, string kind = "channel", int? backfill = null, string? lastRun = null)
        {
            var r = new Rig { Source = source }; r.S = new FakeStore { Clock = () => r.Clock };
            MediaTables.Attach(r.S, r.T);
            r.Full = new JobQueue(r.S, P.DownloadQueue, "svc", () => r.Clock); await r.Full.LoadAsync(default);
            r.Work = new JobQueue(r.S, P.DownloadWork, "svc", () => r.Clock); await r.Work.LoadAsync(default);
            r.Proc = new JobQueue(r.S, P.ProcessQueue, "svc", () => r.Clock); await r.Proc.LoadAsync(default);
            r.Dl = new JobQueue(r.S, P.DownloadWork, "dl1", () => r.Clock, downloader: true); await r.Dl.LoadAsync(default);
            var body = Body(r, kind, backfill, lastRun);
            await r.Full.AppendLinesAsync([QLine.Add(source, "refresh", body, Protocol.Utc(r.Clock), 0, Protocol.Utc(r.Clock))], default);
            r.Svc = new DownloadService(r.Full, r.Work, r.Proc, (id, ct) => Task.FromResult<JsonObject?>(new JsonObject { ["decision"] = "new" }), 10, r.S);
            return r;
        }
        static JobDescriptor Body(Rig r, string kind, int? backfill, string? lastRun) => new() { Stage = "refresh", JobId = r.Source, Kind = kind, Id = r.Source[3..], Name = r.Source, Schedule = "1d", AddedAt = Protocol.Utc(r.Clock), Run = "refresh", LastRun = lastRun, Backfill = backfill };
        /// <summary>One refresh: the downloader finishes the item with this result; the service folds it. The clock moves a day first (the server time of the fold).</summary>
        public async Task<int> Fold(RunResult res, string? lastRun = null)
        {
            Clock = Clock.AddDays(1);
            await Svc.TopUpAsync(default);
            var body = Full.Read(f => f.Entry(Source, "refresh"))!.Job!; body = Sources.Clone(body); body.LastPolled = Protocol.Utc(Clock) + (n++); body.Result = await RunResults.SpillAsync(S, P, Source, res, default); body.LastRun = lastRun ?? body.LastRun;
            await Dl.PollAsync(default);
            var h = await Dl.TryClaimAsync(Source, s => ["refresh"], default); Assert.NotNull(h);
            await h!.AppendAsync([new QLine { T = "done", Stage = "refresh", Job = body, State = "pending", Due = Protocol.Utc(Clock) }], true, default);
            return await Svc.FoldRunsAsync(default);
        }
        public JsonObject Row(int i) => T.Props("member-" + Source, Vid(i))!;
        /// <summary>2026-12-16: the member rows of the source (a listing makes these and no queue entry).</summary>
    public int MemberRows => T.Keys().Count(k => k.P == "member-" + Source);
    public int Samples => Full.Read(f => f.Subjects.Values.Count(s => s.Entries.ContainsKey("sample")));
        public string Now => Protocol.Utc(Clock);
    }

    static RunResult Full(IEnumerable<int> ids) => new() { Full = true, Listed = ids.Select(L).ToList() };

    [Fact]
    public async Task A_member_is_new_then_missing_once_then_gone_after_two_misses_then_back()
    {
        var r = await Rig.Make("ch-UCaaaaaaaaaaaaaaaaaaaaaa");
        await r.Fold(Full(Enumerable.Range(0, 10)));
        Assert.Equal(0, r.Samples); Assert.Equal(10, r.MemberRows);                                                                   // new members become member rows, no subjects (2026-12-16)
        var firstAt = r.Now; Assert.Equal(firstAt, r.Row(0)["firstSeen"]!.GetValue<string>()); Assert.Equal(0, r.Row(0)["misses"]!.GetValue<int>()); Assert.Null(r.Row(0)["goneAt"]);
        Assert.Equal("t0", r.Row(0)["title"]!.GetValue<string>()); Assert.Equal("UCx", r.Row(0)["channelId"]!.GetValue<string>());
        var src = r.T.Props("source", r.Source)!; Assert.Equal(10, src["listed"]!.GetValue<int>()); Assert.Equal(10, src["added"]!.GetValue<int>()); Assert.Equal(firstAt, src["lastFullAt"]!.GetValue<string>()); Assert.False(src["shortListing"]!.GetValue<bool>());

        await r.Fold(Full(Enumerable.Range(0, 9)));                                                    // v9 missing once
        Assert.Equal(1, r.Row(9)["misses"]!.GetValue<int>()); Assert.Null(r.Row(9)["goneAt"]);
        Assert.Equal(firstAt, r.Row(0)["firstSeen"]!.GetValue<string>());                              // untouched rows are not rewritten
        Assert.Equal(1, r.T.Props("source", r.Source)!["missed"]!.GetValue<int>());

        await r.Fold(Full(Enumerable.Range(0, 9)));                                                    // missing twice in a row: gone
        Assert.Equal(r.Now, r.Row(9)["goneAt"]!.GetValue<string>());
        var s2 = r.T.Props("source", r.Source)!; Assert.Equal(1, s2["gone"]!.GetValue<int>()); Assert.Equal(9, s2["present"]!.GetValue<int>());

        await r.Fold(Full(Enumerable.Range(0, 10)));                                                   // back
        Assert.Equal(0, r.Row(9)["misses"]!.GetValue<int>()); Assert.Equal("", r.Row(9)["goneAt"]!.GetValue<string>());
        var s3 = r.T.Props("source", r.Source)!; Assert.Equal(0, s3["gone"]!.GetValue<int>()); Assert.Equal(1, s3["returned"]!.GetValue<int>()); Assert.Equal(10, s3["present"]!.GetValue<int>());
        Assert.Equal(0, r.Samples); Assert.Equal(10, r.MemberRows);                                                                   // nothing queued at all
    }

    [Fact]
    public async Task A_listing_handed_straight_to_the_service_is_folded_with_no_queue_item()
    {
        var r = await Rig.Make("ch-UCdddddddddddddddddddddd");
        await r.Svc.TopUpAsync(default); Assert.NotNull(r.Work.Read(w => w.Entry(r.Source, "refresh")));   // its listing is due: a copy waits on the work queue for a node
        var spec = await r.Svc.ListingSpecAsync(r.Source, default); Assert.Equal(("channel", r.Source[3..]), (spec!.Kind, spec.Id));
        var res = Full(Enumerable.Range(0, 5)); res.Subscribers = 1234; res.Handle = "@delta-drama"; res.ChannelTitle = "Delta Drama";
        var said = await r.Svc.FoldDirectListingAsync(r.Source, res, "phone-1", default);
        Assert.Contains("5 listed", said);
        Assert.Equal(0, r.Samples); Assert.Equal(5, r.MemberRows); Assert.Equal(r.Now, r.Row(0)["firstSeen"]!.GetValue<string>()); Assert.Equal(5, r.T.Props("source", r.Source)!["listed"]!.GetValue<int>());
        var e = r.Full.Read(f => f.Entry(r.Source, "refresh"))!; Assert.Equal(("pending", 1234L, r.Now), (e.State, e.Job!.Subscribers, e.Job.ListedFull));
        Assert.Equal(("@delta-drama", "Delta Drama"), (e.Job.Handle, e.Job.ChannelTitle));                 // 0.13.151: the listing's handle and title stay on the source
        var listedRow = (await r.Svc.SourcesAsync(default)).First(x => x.Id == r.Source); Assert.Equal(("@delta-drama", "Delta Drama"), (listedRow.Handle, listedRow.Title));
        Assert.True(string.CompareOrdinal(e.Due, r.Now) > 0);                                            // satisfied: due again at its schedule's next time (1d), not now
        Assert.Null(r.Work.Read(w => w.Entry(r.Source, "refresh")));                                    // the copy that waited for a node is gone
        await r.Svc.FoldDirectListingAsync(r.Source, Full(Enumerable.Range(0, 6)), "phone-1", default); // again, one more video: only that one is new
        Assert.Equal(0, r.Samples); Assert.Equal(6, r.MemberRows);
        await Assert.ThrowsAsync<ArgumentException>(() => r.Svc.FoldDirectListingAsync(r.Source, new RunResult { Videos = [] }, "x", default));   // not a full listing
        await Assert.ThrowsAsync<ArgumentException>(() => r.Svc.FoldDirectListingAsync("ch-none", res, "x", default));
        Assert.Null(await r.Svc.ListingSpecAsync("ch-none", default));
    }

    [Fact]
    public async Task A_source_is_added_from_an_address_that_says_what_it_is_or_from_what_the_phone_resolved()
    {
        var r = await Rig.Make("ch-UCeeeeeeeeeeeeeeeeeeeeee");
        var p = await r.Svc.AddSourceAsync("https://www.youtube.com/playlist?list=PLnewlist123", null, null, null, 250, "phone-1", default);
        Assert.Equal(("pl-PLnewlist123", "playlist", true, 250), (p.Id, p.Kind, p.Added, p.Priority));
        var e = r.Full.Read(f => f.Entry("pl-PLnewlist123", "refresh"))!; Assert.Equal(("pending", Protocol.RefreshNowPriority, "dynamic", 250), (e.State, e.Priority, e.Job!.Schedule, e.Job.Priority));   // its first listing is due now
        var c = await r.Svc.AddSourceAsync("https://www.youtube.com/@somehandle", "channel", "UCresolved0000000000000", "Some Channel", 0, "phone-1", default);   // the phone resolved the handle through Medusa
        Assert.Equal(("ch-UCresolved0000000000000", "Some Channel", true), (c.Id, c.Name, c.Added));
        Assert.Equal("@somehandle", r.Full.Read(f => f.Entry(c.Id, "refresh"))!.Job!.Handle);                // 0.13.151: the handle the phone resolved is kept
        Assert.Null(r.Full.Read(f => f.Entry(r.Source, "refresh"))!.Job!.Handle);
        var known = await r.Svc.AddSourceAsync("https://m.youtube.com/@%E8%8A%B1%E9%97%B4", "channel", r.Source[3..], "x", 0, "phone-1", default);   // a source that is there and has no handle yet gets it
        Assert.False(known.Added); Assert.Equal("@花间", r.Full.Read(f => f.Entry(r.Source, "refresh"))!.Job!.Handle);
        var again = await r.Svc.AddSourceAsync("https://www.youtube.com/playlist?list=PLnewlist123", null, null, null, 0, "phone-1", default);
        Assert.Equal((false, 250), (again.Added, again.Priority));                                        // there already: left as it is
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => r.Svc.AddSourceAsync("https://www.youtube.com/@somehandle", null, null, null, 0, "x", default)); Assert.Contains("@handle", ex.Message);
        await r.Svc.TopUpAsync(default);
        Assert.Equal((250, "playlist", 0), ((int)r.T.Props("source", "pl-PLnewlist123")!["priority"]!, (string)r.T.Props("source", "pl-PLnewlist123")!["kind"]!, (int)r.T.Props("source", "pl-PLnewlist123")!["lookBack"]!));   // its row is in the table after the next pass
    }

    [Fact]
    public async Task Videos_added_by_hand_are_queued_unclassified_at_their_priority_without_a_source()
    {   // 0.13.140 (owner 2026-12-03: "add videos from a source without adding a source"): POST /v1/videos and enqueue --listing
        var r = await Rig.Make("ch-UCeeeeeeeeeeeeeeeeeeeeee");
        var listed = new List<RefreshStage.Entry> { new("aaaaaaaaaa1", "UCx", "Chan", 3600, "Drama one"), new("aaaaaaaaaa2", null, null, null, "Drama two"), new("aaaaaaaaaa1", null, null), new("bad id", null, null) };
        var a = await r.Svc.AddVideosAsync(listed, 300, "phone-1", "https://www.youtube.com/playlist?list=PLactor", default);
        Assert.Equal((2, 2, 0), (a.Videos, a.Added, a.Existed));                                          // the repeat and the bad id are dropped
        var e = r.Full.Read(f => f.Entry("aaaaaaaaaa1", "download"))!;
        Assert.Equal((300, 300, "Drama one", 3600.0), (e.Priority, e.Job!.OwnPriority, e.Job.Title, e.Job.Duration));
        Assert.Equal(Tags.Unclassified, e.State);                                                         // the classifier decides it first
        Assert.NotNull(r.Full.Read(f => f.Entry(ClassifyJobs.Subject, "classify")));                      // and the classify singleton is there
        Assert.Null(r.Full.Read(f => f.Entry("pl-PLactor", "refresh")));                                  // no source was made
        var again = await r.Svc.AddVideosAsync(listed, 300, "phone-1", null, default);
        Assert.Equal((2, 0, 2), (again.Videos, again.Added, again.Existed));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => r.Svc.AddVideosAsync(listed, 5000, "x", null, default));
    }

    [Fact]
    public async Task A_miss_is_forgotten_when_the_video_is_listed_again_before_the_second()
    {
        var r = await Rig.Make("pl-PLaaaaaaaaaaaaaaaaaaaaaa", "playlist");
        await r.Fold(Full(Enumerable.Range(0, 10)));
        await r.Fold(Full(Enumerable.Range(0, 9)));
        Assert.Equal(1, r.Row(9)["misses"]!.GetValue<int>());
        await r.Fold(Full(Enumerable.Range(0, 10)));
        Assert.Equal(0, r.Row(9)["misses"]!.GetValue<int>());
        await r.Fold(Full(Enumerable.Range(0, 9)));
        Assert.Equal(1, r.Row(9)["misses"]!.GetValue<int>()); Assert.Null(r.Row(9)["goneAt"]);   // not two in a row
    }

    [Fact]
    public async Task Imported_history_with_long_gone_videos_does_not_make_every_listing_short()
    {
        // members.json kept every video a channel ever listed: 10 imported, 4 of them long gone from YouTube. Judged against "present" (10), every
        // listing of the 6 still there would be short forever and nothing would ever be missing. Judged against the last full listing, the first one
        // (nothing to compare) records first misses, the second marks them gone.
        var r = await Rig.Make("ch-UCcccccccccccccccccccccc");
        foreach (var i in Enumerable.Range(0, 10)) await r.T.InsertOrMergeAsync("member-" + r.Source, Vid(i), new JsonObject { ["firstSeen"] = "2026-11-01T00:00:00.0000000Z" }, default);
        await r.Fold(Full(Enumerable.Range(0, 6)));
        Assert.False(r.T.Props("source", r.Source)!["shortListing"]!.GetValue<bool>());
        for (int i = 6; i < 10; i++) Assert.Equal(1, r.Row(i)["misses"]!.GetValue<int>());
        await r.Fold(Full(Enumerable.Range(0, 6)));
        for (int i = 6; i < 10; i++) Assert.False(string.IsNullOrEmpty(r.Row(i)["goneAt"]?.GetValue<string>()));
        Assert.Equal(6, r.T.Props("source", r.Source)!["listed"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_short_listing_marks_nothing_missing()
    {
        var r = await Rig.Make("ch-UCaaaaaaaaaaaaaaaaaaaaaa");
        await r.Fold(Full(Enumerable.Range(0, 10)));
        await r.Fold(Full(Enumerable.Range(0, 7)));    // 70% of the present members: suspect
        for (int i = 7; i < 10; i++) { Assert.Equal(0, r.Row(i)["misses"]!.GetValue<int>()); Assert.Null(r.Row(i)["goneAt"]); }
        var s = r.T.Props("source", r.Source)!; Assert.True(s["shortListing"]!.GetValue<bool>()); Assert.Equal(0, s["missed"]!.GetValue<int>()); Assert.Equal(10, s["present"]!.GetValue<int>());
        await r.Fold(Full(Enumerable.Range(0, 8)));    // exactly 80%: fine, two are missing for the first time
        Assert.Equal(1, r.Row(8)["misses"]!.GetValue<int>()); Assert.False(r.T.Props("source", r.Source)!["shortListing"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_playlist_removal_does_not_touch_the_upload_row_and_a_channel_removal_does()
    {
        foreach (var (src, kind) in new[] { ("pl-PLaaaaaaaaaaaaaaaaaaaaaa", "playlist"), ("ch-UCaaaaaaaaaaaaaaaaaaaaaa", "channel") })
        {
            var r = await Rig.Make(src, kind);
            await r.T.MergeAsync("upload", Vid(9), new JsonObject { ["title"] = "t9" }, default);   // v9 has an upload row; v8 has none
            await r.Fold(Full(Enumerable.Range(0, 10)));
            await r.Fold(Full(Enumerable.Range(0, 8)));
            await r.Fold(Full(Enumerable.Range(0, 8)));
            Assert.NotNull(r.Row(9)["goneAt"]); Assert.NotNull(r.Row(8)["goneAt"]);
            var up = r.T.Props("upload", Vid(9))!;
            if (kind == "playlist") { Assert.Null(up["goneAt"]); Assert.Null(up["goneFrom"]); }
            else { Assert.Equal(r.Now, up["goneAt"]!.GetValue<string>()); Assert.Equal(src, up["goneFrom"]!.GetValue<string>()); }
            Assert.Null(r.T.Props("upload", Vid(8))?["goneAt"]);   // no takedown mark on a missing row (0.13.156: the unavailable marks may create it)
            if (kind == "channel") { await r.Fold(Full(Enumerable.Range(0, 10))); Assert.Equal("", r.T.Props("upload", Vid(9))!["goneAt"]!.GetValue<string>()); }
        }
    }

    [Fact]
    public async Task A_result_from_an_older_node_adds_its_videos_and_never_marks_anything_missing()
    {
        var r = await Rig.Make("ch-UCaaaaaaaaaaaaaaaaaaaaaa");
        await r.Fold(Full(Enumerable.Range(0, 10)));
        var old = new RunResult { Videos = [Dl(20), Dl(21)] };
        await r.Fold(old); await r.Fold(old); await r.Fold(old);
        Assert.Equal(0, r.Samples); Assert.Equal(12, r.MemberRows);
        for (int i = 0; i < 10; i++) Assert.Equal(0, r.Row(i)["misses"]!.GetValue<int>());
        Assert.NotNull(r.T.Props("member-" + r.Source, Vid(20))); Assert.NotNull(r.Row(21)["firstSeen"]);
        Assert.Null(r.T.Props("source", r.Source)!["shortListing"] is JsonValue v && v.GetValue<bool>() ? "x" : null);
        Assert.Equal(10, r.T.Props("source", r.Source)!["listed"]!.GetValue<int>());   // the full listing's counts are not overwritten by an older node's result
        JobDescriptor Dl(int i) { var d = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=" + Vid(i), 480, null); d.Source = r.Source; d.Sources = [r.Source]; d.AddedAt = r.Now; d.Title = "t" + i; return d; }
    }

    [Fact]
    public async Task The_first_look_keeps_the_sources_limit_but_every_listed_video_is_a_member()
    {
        var ch = await Rig.Make("ch-UCaaaaaaaaaaaaaaaaaaaaaa");
        await ch.Fold(Full(Enumerable.Range(0, 150)));
        Assert.Equal(0, ch.Samples); Assert.Equal(150, ch.MemberRows);   // every listed upload is a member; none is queued (2026-12-16)
         Assert.Equal(150, ch.T.Keys().Count(k => k.P == "member-" + ch.Source));
        await ch.Fold(Full(Enumerable.Range(0, 160)));   // a later refresh: every new upload is a subject
        Assert.Equal(0, ch.Samples); Assert.Equal(160, ch.MemberRows);
        var pl = await Rig.Make("pl-PLaaaaaaaaaaaaaaaaaaaaaa", "playlist", backfill: 3, lastRun: "lookup");
        await pl.Fold(Full(Enumerable.Range(0, 20)));
        Assert.Equal(0, pl.Samples); Assert.Equal(20, pl.MemberRows); Assert.Equal(20, pl.T.Keys().Count(k => k.P == "member-" + pl.Source));
    }

    [Fact]
    public async Task The_service_reads_the_partition_once_and_writes_only_changes_in_batches_of_100_then_one_merge()
    {
        var r = await Rig.Make("ch-UCaaaaaaaaaaaaaaaaaaaaaa");
        const int N = 2500, C = 250;
        var part = "member-" + r.Source;
        for (int i = 0; i < N; i += 100) await r.T.BatchInsertOrMergeAsync(part, Enumerable.Range(i, 100).Select(k => (Vid(k), new JsonObject { ["firstSeen"] = "2026-11-01T00:00:00Z", ["title"] = "t" + k, ["duration"] = 60.0, ["channelId"] = "UCx", ["pub"] = L(k).Pub, ["pubSource"] = "listing" })).ToList(), default);
        await r.Svc.TopUpAsync(default);   // 0.13.134: the service's one read of the source rows, and the source's own row with its settings, are not this listing's requests
        int req = r.T.Requests, q = r.T.Pages, b = r.T.Batches, m = r.T.Merges, g = r.T.Gets;
        await r.Fold(Full(Enumerable.Range(0, N + C)));   // N known, C new
        Assert.Equal(3, r.T.Pages - q);                                    // ceil(2500/1000) pages of the one query
        Assert.Equal(3, r.T.Batches - b);                                  // ceil(250/100)
        Assert.Equal(1, r.T.Merges - m);                                   // the source row
        Assert.Equal(1, r.T.Gets - g);                                     // the source row's previous `listed` (the short-listing guard)
        Assert.Equal(3 + 3 + 1 + 1, r.T.Requests - req);
        // an unchanged listing: the query and the source merge only
        req = r.T.Requests; b = r.T.Batches;
        await r.Fold(Full(Enumerable.Range(0, N + C)));
        Assert.Equal(0, r.T.Batches - b); Assert.Equal(3 + 1 + 1, r.T.Requests - req);   // ceil(2750/1000) pages + the source row read + its merge
    }

    [Fact]
    public async Task The_downloaders_refresh_reads_nothing_from_the_store()
    {
        var s = new FakeStore { Clock = () => DateTimeOffset.Parse("2026-11-22T12:00:00Z") }; var T0 = DateTimeOffset.Parse("2026-11-22T12:00:00Z");
        var work = new JobQueue(s, P.DownloadWork, "dl1", () => T0); await work.LoadAsync(default);
        var f = new Dictionary<string, string> { ["https://www.youtube.com/playlist?list=PLx"] = string.Concat(Enumerable.Range(0, 5).Select(i => "v" + i.ToString("D10") + "\tUCc\tchan\t60\tNA\t20261101\tNA\tTitle " + i + "\n")) };
        var tools = new Tools(new HttpClient()) { YtDlpOverride = (args, _, _) => Task.FromResult(new ProcResult(0, f.GetValueOrDefault(args[^1], ""), "")) };
        var job = JobDescriptor.NewSource("playlist", "PLx", "pl", "6h", ["videos"], true, -1, 360); job.AddedAt = Protocol.Utc(T0);
        var ctx = new JobContext { Job = job, Stage = "refresh", BlobName = "x", LeaseId = "l", Worker = 1, Store = s, Paths = P, NodeId = "dl1", Token = default, ThreadShare = () => 1, Report = (_, _) => { }, Queue = work };
        var ops = new Dictionary<string, int>(s.Ops); int gets = s.Gets.Count, calls = s.Calls.Count;
        await new RefreshStage(tools, s, () => T0).RunAsync(ctx);
        foreach (var k in new[] { "get", "list", "head" }) Assert.Equal(ops.GetValueOrDefault(k), s.Ops.GetValueOrDefault(k));
        Assert.Equal(gets, s.Gets.Count); Assert.Equal(calls, s.Calls.Count);
        var res = job.Result!; Assert.True(res.Full); Assert.Equal(5, res.Listed!.Count);
        var e = res.Listed[2]; Assert.Equal(("v0000000002", "Title 2", 60.0, "UCc", "chan"), (e.Id, e.Title, e.Duration, e.ChannelId, e.ChannelName)); Assert.NotNull(e.Pub); Assert.Equal("listing", e.PubSource);
        Assert.Equal(["UCc"], res.Follow!.Select(x => x.Id).ToList());
    }

    static async Task<FakeStore> StoreWithMembers(int sources, int per)
    {
        var s = new FakeStore();
        for (int k = 0; k < sources; k++)
        {
            var members = Enumerable.Range(0, per + k).Select(i => new { id = Vid(i), title = "t" + i, duration = 60.0, channelId = "UCx", firstSeen = "2026-11-0" + (1 + i % 9) + "T00:00:00Z", pub = "2026-10-01T00:00:00Z", pubSource = "listing" }).ToList();
            await s.PutAsync(P.SourceMembers("ch-S" + k), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { v = 2, sourceId = "ch-S" + k, kind = "channel", name = "S" + k, members }), null, null, false, default);
        }
        return s;
    }

    [Fact]
    public async Task The_import_writes_member_and_source_rows_in_batches_and_is_idempotent()
    {
        var s = await StoreWithMembers(3, 230); var t = new FakeMediaTable();
        var dry = await SourceTable.ImportAsync(s, P, t, true, default);
        Assert.Equal(0, t.Count); Assert.Equal((3, 230 + 231 + 232), (dry.Sources, dry.Members));
        int gets0 = s.Gets.Count;
        var rep = await SourceTable.ImportAsync(s, P, t, false, default);
        Assert.Equal(dry, rep);
        Assert.Equal(3 * 3 + 1 /*source batch*/ + 1 /*query*/, rep.Operations); Assert.Equal(rep.Operations, t.Requests - 1 /*dry run's query*/);
        Assert.Equal(3 + 693, t.Count);
        Assert.Equal(3, s.Gets.Count - gets0); Assert.All(Enumerable.Range(0, 3), k => Assert.Equal(1, s.Gets.Skip(gets0).Count(g => g == P.SourceMembers("ch-S" + k))));   // each file once per run
        var row = t.Props("member-ch-S1", Vid(5))!; Assert.Equal("t5", row["title"]!.GetValue<string>()); Assert.Null(row["misses"]); Assert.Null(row["goneAt"]);
        var src = t.Props("source", "ch-S2")!; Assert.Equal(232, src["present"]!.GetValue<int>()); Assert.Equal("channel", src["kind"]!.GetValue<string>());
        var before = t.Dump(); await SourceTable.ImportAsync(s, P, t, false, default); Assert.Equal(before, t.Dump());
        // a row a fold has since written keeps what it owns: lastSeen/misses are not in the import's fields, and a full listing's counts stay
        await t.MergeAsync("member-ch-S0", Vid(0), new JsonObject { ["misses"] = 1, ["lastSeen"] = "2026-11-25T00:00:00Z" }, default);
        await t.MergeAsync("source", "ch-S0", new JsonObject { ["lastFullAt"] = "2026-11-25T00:00:00Z", ["present"] = 5 }, default);
        await SourceTable.ImportAsync(s, P, t, false, default);
        Assert.Equal(1, t.Props("member-ch-S0", Vid(0))!["misses"]!.GetValue<int>()); Assert.Equal(5, t.Props("source", "ch-S0")!["present"]!.GetValue<int>());
    }

    [Fact]
    public async Task Sample_first_takes_pub_times_from_the_member_rows()
    {
        var T0 = DateTimeOffset.Parse("2026-11-22T12:00:00Z");
        var s = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(s, t);
        await s.AddJob(P, "download", "dl1", Protocol.Utc(T0.AddDays(-1)));
        var q = new JobQueue(s, P, "t", () => T0); await q.LoadAsync(default);
        await q.AppendLinesAsync([new QLine { T = "add", S = "dl1", Stage = "download", At = Protocol.Utc(T0), Pri = 0, Job = new JobDescriptor { Stage = "download", JobId = "dl1", Source = "src1", AddedAt = Protocol.Utc(T0), Url = "https://www.youtube.com/watch?v=dl1xxxxxxxx" }, Force = true }], default);
        await t.MergeAsync("member-src1", "dl1", new JsonObject { ["pub"] = "2026-11-15T00:00:00Z", ["pubSource"] = "estimate", ["firstSeen"] = "2026-11-16T00:00:00Z" }, default);
        var pubs = await SampleFirst.FindPubsAsync(q, s, P, default);
        Assert.Equal("2026-11-15T00:00:00Z", pubs["dl1"].Pub);
        Assert.DoesNotContain(P.SourceMembers("src1"), s.Gets);   // members.json is not read when the table is there
    }
}
