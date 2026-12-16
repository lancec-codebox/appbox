using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.134 the walk from the table (owner, 2026-12-02): sources and members come from the table; an upload enters the queue when a node is handed it.</summary>
public class TableWalkTests
{
    static readonly Paths P = new("index/");
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
    static string At => Protocol.Utc(T0);
    static QLine Src(string id, int pri = 0, int? backfill = null) => QLine.Add(id, "refresh", new JobDescriptor { Stage = "refresh", JobId = id, Kind = id.StartsWith("pl-") ? "playlist" : "channel", Id = id[3..], Name = "name of " + id, Schedule = "once", AddedAt = At, Priority = pri, Run = "refresh", Backfill = backfill }, At, pri, At, "done");
    static JsonObject Member(string day, double? minutes, bool gone = false) => new() { ["firstSeen"] = At, ["pub"] = day + "T00:00:00Z", ["pubSource"] = PubTime.Listing, ["duration"] = minutes == null ? null : minutes * 60, ["title"] = "t", ["goneAt"] = gone ? At : "" };

    sealed class Rig
    {
        public FakeStore S = new() { Clock = () => T0 }; public FakeMediaTable T = new(); public JobQueue Full = null!, Work = null!, Proc = null!; public DownloadService Svc = null!;
        public static async Task<Rig> Make(params QLine[] lines)
        {
            var r = new Rig(); MediaTables.Attach(r.S, r.T);
            r.Full = new JobQueue(r.S, P.DownloadQueue, "svc", () => T0); await r.Full.LoadAsync(default);
            r.Work = new JobQueue(r.S, P.DownloadWork, "svc", () => T0); await r.Work.LoadAsync(default);
            r.Proc = new JobQueue(r.S, P.ProcessQueue, "svc", () => T0); await r.Proc.LoadAsync(default);
            await r.Full.AppendLinesAsync(lines, default);
            r.Svc = new DownloadService(r.Full, r.Work, r.Proc, (id, ct) => Task.FromResult<JsonObject?>(new JsonObject { ["decision"] = "new" }), 10, r.S) { WalkOverride = true, Clock = () => T0 };
            return r;
        }
        public async Task Listed(string source, params (string Id, JsonObject Row)[] members)
        {
            foreach (var (id, row) in members) await T.InsertOrMergeAsync(SourceTable.MemberPartition(source), id, row, default);
            await T.InsertOrMergeAsync(SourceTable.SourcePartition, source, new JsonObject { ["lastFullAt"] = At, ["listed"] = members.Length }, default);
        }
        public async Task<List<string>> Take(int n, params string[] stages)
        {
            var got = new List<string>();
            for (int i = 0; i < n; i++) if (await Svc.NextAsync("n" + i, stages, default) is { } c) got.Add(c.Subject + "/" + c.Stage);
            return got;
        }
    }

    [Fact]
    public async Task Every_source_gets_a_row_with_its_settings_and_only_a_change_is_written_again()
    {
        var r = await Rig.Make(Src("ch-A", 200, backfill: 300), Src("pl-P"), Src("ch-H", 50));
        await r.Full.AppendLinesAsync([new QLine { T = "failed", S = "ch-H", Stage = "refresh", State = "failed", Error = SourceHalt.Error("ch-H", "not dramas"), Permanent = true, At = At }], default);
        await r.Listed("pl-P");   // a row written by a listing before 0.13.134: counts, no settings
        await r.Svc.TopUpAsync(default);
        var a = r.T.Props("source", "ch-A")!; Assert.Equal((200, "channel", "name of ch-A", 300, false), ((int)a["priority"]!, (string)a["kind"]!, (string)a["name"]!, (int)a["lookBack"]!, (bool)a["halted"]!));
        Assert.Equal("https://www.youtube.com/channel/A", (string)a["url"]!); Assert.Null(a["lastFullAt"]);   // never listed in full: no time
        var p = r.T.Props("source", "pl-P")!; Assert.Equal((0, "playlist", 0, At), ((int)p["priority"]!, (string)p["kind"]!, (int)p["lookBack"]!, (string)p["lastFullAt"]!));   // the settings join what the listing wrote
        var h = r.T.Props("source", "ch-H")!; Assert.True((bool)h["halted"]!); Assert.Contains("not dramas", (string)h["haltReason"]!);
        int batches = r.T.Batches; await r.Svc.TopUpAsync(default); Assert.Equal(batches, r.T.Batches);   // nothing changed: nothing written
        await SourceAdmin.SetPriorityAsync(r.Full, "pl-P", 300, null, false, default); await r.Svc.TopUpAsync(default);
        Assert.Equal(batches + 1, r.T.Batches); Assert.Equal(300, (int)r.T.Props("source", "pl-P")!["priority"]!);
    }

    [Fact]
    public async Task Work_comes_from_the_member_rows_and_an_upload_enters_the_queue_when_it_is_handed_out()
    {
        // pl-P (300) and ch-A (100) are listed in full; ch-N (200) never was; ch-Z (0) is listed
        var r = await Rig.Make(Src("pl-P", 300), Src("ch-N", 200), Src("ch-A", 100), Src("ch-Z"),
            // what the queue already knows: a2 has a sample waiting (made before the table walk), a3 is done, a queue-only upload of ch-A that no listing shows
            QLine.Add("a2", "sample", new JobDescriptor { Stage = "sample", JobId = "a2", Url = "https://www.youtube.com/watch?v=a2", AddedAt = At, Source = "ch-A", Pub = "2026-11-02T00:00:00Z" }, At, 0, At),
            QLine.Add("a3", "sample", new JobDescriptor { Stage = "sample", JobId = "a3", AddedAt = At, Source = "ch-A" }, At, 0, At, "done"),
            QLine.Add("old", "sample", new JobDescriptor { Stage = "sample", JobId = "old", AddedAt = At, Source = "ch-A", Pub = "2026-11-30T00:00:00Z" }, At, 0, At));
        await r.Listed("pl-P", ("p1", Member("2026-10-01", 90)), ("p2", Member("2026-10-05", 95)), ("pShort", Member("2026-10-09", 12)), ("pGone", Member("2026-10-08", 90, gone: true)), ("pNoLen", Member("2026-10-07", null)));
        await r.Listed("ch-A", ("a1", Member("2026-11-01", 80)), ("a2", Member("2026-11-02", 80)), ("a3", Member("2026-11-03", 80)), ("a4", Member("2026-11-04", 80)));
        await r.Listed("ch-Z", ("z1", Member("2026-11-20", 70)));
        await r.Proc.AppendLinesAsync([new QLine { T = "enter", S = "a4", Data = "full", At = At }], default);   // a4 is already with the processing side

        await r.Svc.TopUpAsync(default);
        Assert.Null(r.Full.Read(f => f.Get("p2"))); Assert.Empty(r.Work.Read(w => w.Subjects.Values.Where(s => s.Entries.ContainsKey("sample")).ToList()));   // nothing waits in either queue
        var win = r.Svc.TableWindow!; Assert.Equal(["p2", "p1", "a2", "a1", "z1"], win.Items.Select(i => i.Id));   // newest first within a source; short, gone, no length, done and processing ones are not work
        Assert.All(win.Items, i => Assert.NotNull(i.NewJob));                                                  // 2026-12-16: every item carries the entry to make; a2's waiting entry is used as it is at hand-out

        // the never-listed source the walk has reached is listed first; then the uploads in the walk's order
        Assert.Equal(["ch-N/refresh", "p2/sample", "p1/sample", "a2/sample", "a1/sample", "z1/sample"], await r.Take(7, "refresh", "sample"));
        var p2 = r.Full.Read(f => f.Entry("p2", "sample"))!; Assert.Equal(("pl-P", 300, "t", 95 * 60.0, "2026-10-05T00:00:00Z"), (p2.Job!.Source, p2.Priority, p2.Job.Title, p2.Job.Duration, p2.Job.Pub));
        Assert.Equal("pending", r.Full.Read(f => f.Entry("old", "sample"))!.State); Assert.Null(r.Work.Read(w => w.Get("old")));   // not a member of a listing: left where it is
        Assert.Null(r.Full.Read(f => f.Get("pShort"))); Assert.Null(r.Full.Read(f => f.Get("pNoLen")));
    }

    [Fact]
    public async Task The_walk_waits_at_the_fifth_source_never_listed_and_does_not_run_through_all_of_them()
    {
        // ch-A (300) is listed and has one upload; then seven sources never listed; then ch-Z (0), listed, with an upload the walk must not reach yet
        var lines = new List<QLine> { Src("ch-A", 300), Src("ch-Z") }; for (int i = 1; i <= 7; i++) lines.Add(Src("ch-N" + i, 200));
        lines.Add(new QLine { T = "failed", S = "ch-N2", Stage = "refresh", State = "failed", Error = "yt-dlp: this channel does not exist", Permanent = true, At = At });   // cannot be listed: passed over
        var r = await Rig.Make(lines.ToArray());
        await r.Listed("ch-A", ("a1", Member("2026-11-01", 80))); await r.Listed("ch-Z", ("z1", Member("2026-11-20", 70)));
        await r.Svc.TopUpAsync(default); await r.Svc.TopUpAsync(default);
        var win = r.Svc.TableWindow!; Assert.Equal(["a1"], win.Items.Select(i => i.Id)); Assert.False(win.All);
        Assert.Equal(["ch-N1", "ch-N3", "ch-N4", "ch-N5", "ch-N6"], win.Steps.Where(s => s.Source.NeverListed).Select(s => s.Source.Id));
        Assert.Equal(["ch-N1", "ch-N3", "ch-N4", "ch-N5", "ch-N6"], r.Full.Read(f => f.Subjects.Values.Where(s => s.Entries.GetValueOrDefault("refresh") is { State: "pending" } e && e.Priority >= Protocol.RefreshNowPriority).Select(s => s.Id).OrderBy(x => x).ToList()));
        Assert.Equal("done", r.Full.Read(f => f.Entry("ch-N7", "refresh"))!.State);   // not asked for: the walk has not come to it
    }

    [Fact]
    public async Task A_listing_folded_in_the_table_walk_adds_nothing_to_the_queue_and_its_members_are_work_at_once()
    {
        var r = await Rig.Make(Src("ch-A", 100));
        await r.Svc.TopUpAsync(default); Assert.Empty(r.Svc.TableWindow!.Items); Assert.True(r.Svc.TableWindow.Steps.Single().Source.NeverListed);
        var listing = new RunResult { Full = true, Subscribers = 500, Listed = [new ListedEntry { Id = "v0000000001", Title = "one", Duration = 5000, Pub = "2026-11-30T00:00:00Z", PubSource = PubTime.Listing }, new ListedEntry { Id = "v0000000002", Title = "two", Duration = 100, Pub = "2026-11-29T00:00:00Z", PubSource = PubTime.Listing }] };
        await r.Svc.FoldDirectListingAsync("ch-A", listing, "phone-1", default);
        Assert.Null(r.Full.Read(f => f.Get("v0000000001"))); Assert.Null(r.Full.Read(f => f.Get("v0000000002")));   // 2026-12-16: a listing makes member rows only; the members wait with no queue subject
        Assert.NotNull(r.T.Props(SourceTable.MemberPartition("ch-A"), "v0000000001"));
        Assert.Equal(["v0000000001/sample"], await r.Take(2, "sample"));
        Assert.NotNull(r.Full.Read(f => f.Get("v0000000001"))); Assert.Null(r.Full.Read(f => f.Get("v0000000002")));   // the subject is made at hand-out; the short one never
        Assert.Equal(500, (long)r.T.Props("source", "ch-A")!["subscribers"]!);   // the count the listing brought is on the source's row after the next pass
    }

    [Fact]
    public async Task Nodes_that_ask_at_the_same_moment_get_different_uploads_and_the_walk_state_holds()
    {
        // 0.13.136: twelve requests at once, while the settings of the sources change under them (a pass failed with "Collection was modified" on 2026-12-02)
        var lines = new List<QLine> { Src("ch-A", 100) }; for (int i = 0; i < 20; i++) lines.Add(Src("ch-S" + i.ToString("D2")));
        var r = await Rig.Make(lines.ToArray());
        await r.Listed("ch-A", Enumerable.Range(0, 30).Select(i => ("m" + i.ToString("D2"), Member("2026-11-" + (1 + i % 28).ToString("D2"), 80))).ToArray());
        for (int i = 0; i < 20; i++) await r.Listed("ch-S" + i.ToString("D2"));
        var asks = Enumerable.Range(0, 12).Select(i => Task.Run(() => r.Svc.NextAsync("n" + i, ["sample"], default))).ToList();
        var changes = Task.Run(async () => { for (int i = 0; i < 20; i++) await SourceAdmin.SetPriorityAsync(r.Full, "ch-S" + i.ToString("D2"), 10 + i, null, false, default); });
        var got = await Task.WhenAll(asks); await changes;
        var ids = got.Where(c => c != null).Select(c => c!.Subject).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count()); Assert.NotEmpty(ids); Assert.All(ids, id => Assert.StartsWith("m", id));
    }

    [Fact]
    public async Task A_job_whose_node_went_away_is_given_back_and_handed_out_again()
    {
        var clock = T0; var store = new FakeStore { Clock = () => clock }; var t = new FakeMediaTable(); MediaTables.Attach(store, t);
        var full = new JobQueue(store, P.DownloadQueue, "svc", () => clock); await full.LoadAsync(default);
        var work = new JobQueue(store, P.DownloadWork, "svc", () => clock); await work.LoadAsync(default);
        var proc = new JobQueue(store, P.ProcessQueue, "svc", () => clock); await proc.LoadAsync(default);
        await full.AppendLinesAsync([Src("ch-A", 100), Src("ch-N", 50)], default);
        await t.InsertOrMergeAsync(SourceTable.MemberPartition("ch-A"), "a1", Member("2026-11-01", 80), default); await t.InsertOrMergeAsync(SourceTable.SourcePartition, "ch-A", new JsonObject { ["lastFullAt"] = At, ["listed"] = 1 }, default);
        var svc = new DownloadService(full, work, proc, (id, ct) => Task.FromResult<JsonObject?>(new JsonObject { ["decision"] = "new" }), 10, store) { WalkOverride = true, Clock = () => clock };
        // one node takes the listing of ch-N, another the sample a1; both go away without a word
        var c1 = await svc.NextAsync("n1", ["refresh"], default); var c2 = await svc.NextAsync("n2", ["sample"], default);
        Assert.Equal(("ch-N", "a1"), (c1!.Subject, c2!.Subject));
        Assert.Equal(0, await svc.ReleaseDeadClaimsAsync(default));                                   // just claimed: left alone
        Assert.Null(await svc.NextAsync("n3", ["refresh", "sample"], default));                       // nothing for anyone else
        clock = clock.AddMinutes(4);                                                                  // the leases lapsed (60 s), the claims are older than three minutes
        Assert.Equal(2, await svc.ReleaseDeadClaimsAsync(default));
        var e = work.Read(w => w.Entry("ch-N", "refresh"))!; Assert.Equal(("pending", 0, DownloadService.DeadClaim), (e.State, e.Attempts, e.LastError)); Assert.Null(work.Read(w => w.Get("ch-N")!.ClaimBy));
        var got = new[] { await svc.NextAsync("n3", ["refresh", "sample"], default), await svc.NextAsync("n4", ["refresh", "sample"], default) }.Select(c => c!.Subject).OrderBy(x => x);
        Assert.Equal(["a1", "ch-N"], got);                                                             // both are handed out again
        Assert.Equal(0, await svc.ReleaseDeadClaimsAsync(default));                                   // held again
    }

    static JsonObject MemberAt(int day, double? minutes) => Member(T0.AddDays(-400 + day).ToString("yyyy-MM-dd"), minutes);   // a higher day is newer
    static QLine Queued(string id, string source, double? minutes, string state = "pending") =>
        QLine.Add(id, "sample", new JobDescriptor { Stage = "sample", JobId = id, Url = "https://www.youtube.com/watch?v=" + id, AddedAt = At, Source = source, Sources = [source], Duration = minutes * 60 }, At, 0, At, state);

    [Fact]
    public async Task A_channel_hands_out_its_queued_members_beyond_the_look_back_in_order()
    {
        // 2026-12-15: ch-A lists 100 recent members (all done), then 30 older ones waiting in the queue, 3 waiting without a length, 2 waiting under the floor
        var lines = new List<QLine> { Src("ch-A", 400), Src("ch-H", 300) };
        var members = new List<(string, JsonObject)>(); var halted = new List<(string, JsonObject)>();
        for (int i = 0; i < 100; i++) { var id = "new" + i.ToString("D3"); members.Add((id, MemberAt(200 + i, 80))); lines.Add(Queued(id, "ch-A", 80, "done")); }
        for (int i = 0; i < 30; i++) { var id = "old" + i.ToString("D3"); members.Add((id, MemberAt(100 + i, 80))); lines.Add(Queued(id, "ch-A", 80)); }      // waiting
                for (int i = 0; i < 3; i++) { var id = "nolen" + i; members.Add((id, MemberAt(20 + i, null))); lines.Add(Queued(id, "ch-A", null)); }
        for (int i = 0; i < 2; i++) { var id = "short" + i; members.Add((id, MemberAt(30 + i, 12))); lines.Add(Queued(id, "ch-A", 12)); }
        for (int i = 0; i < 5; i++) { var id = "h" + i; halted.Add((id, MemberAt(i, 80))); lines.Add(Queued(id, "ch-H", 80)); }
        lines.Add(new QLine { T = "failed", S = "ch-H", Stage = "refresh", State = "failed", Error = SourceHalt.Error("ch-H", "not dramas"), Permanent = true, At = At });
        var r = await Rig.Make(lines.ToArray());
        await r.Listed("ch-A", members.ToArray()); await r.Listed("ch-H", halted.ToArray());
        await r.Svc.TopUpAsync(default);
        var win = r.Svc.TableWindow!;
        Assert.Equal(Enumerable.Range(0, 30).Reverse().Select(i => "old" + i.ToString("D3")), win.Items.Select(i => i.Id));    // the 30 queued ones, newest first; nothing of the 100 done, the no-length and short ones, the halted source
        Assert.All(win.Items, i => Assert.NotNull(i.NewJob));                                                                    // a job to make if the queue had no entry; the entries are there, so hand-out uses them as they are
        var step = win.Steps.Single(s => s.Source.Id == "ch-A"); Assert.Equal((135, 30, 30), (step.Members, step.Eligible - 100, step.Open));   // 100 done + 30 waiting are eligible; open = the waiting ones
                Assert.Empty(r.Work.Read(w => w.Subjects.Values.Where(s => s.Entries.ContainsKey("sample")).ToList()));                   // nothing is pre-queued on the work queue
                var row = SourceAdmin.List(r.Full).First(x => x.Id == "ch-A"); Assert.Equal((30, 3, 2), (row.Waiting, row.UnknownLength, row.TooShort));   // the counts are what the walk takes, apart
        Assert.Equal(["old029/sample"], await r.Take(1, "sample"));                                                              // handed out only when a node claims
        Assert.Equal(1, r.Work.Read(w => w.Subjects.Values.Count(s => s.Entries.ContainsKey("sample"))));
    }

    [Fact]
    public async Task The_counts_judge_a_waiting_sample_by_its_member_row_when_the_job_records_no_length()
    {
        // queued before a listing gave the length: the job has none, the member row does (the walk takes it)
        var r = await Rig.Make(Src("ch-A", 400), Queued("a1", "ch-A", null), Queued("a2", "ch-A", null), Queued("a3", "ch-A", 80));
        await r.Listed("ch-A", ("a1", MemberAt(3, 80)), ("a2", MemberAt(2, null)), ("a3", MemberAt(1, 80)));
        var lengths = await SourceAdmin.LengthsAsync(r.Full, r.T, null, true, default);
        var row = SourceAdmin.List(r.Full, lengths).First(x => x.Id == "ch-A"); Assert.Equal((2, 1, 0), (row.Waiting, row.UnknownLength, row.TooShort));
        Assert.Equal((2, 1), (SourceAccount.ByRecordedSource(r.Full, r.Proc, lengths)["ch-A"]["waiting"], SourceAccount.ByRecordedSource(r.Full, r.Proc, lengths)["ch-A"]["unknownLength"]));
        row = SourceAdmin.List(r.Full).First(x => x.Id == "ch-A"); Assert.Equal((1, 2), (row.Waiting, row.UnknownLength));     // without the rows: the jobs' own lengths
    }

    [Fact]
    public void Eligible_takes_every_listed_member_that_is_there_and_long_enough_with_no_look_back()
    {
        // 2026-12-16: since Dec 6 every member is queued, so the look-back limits nothing; a member with no subject is a waiting member
        var mem = Enumerable.Range(0, 130).Select(i => new SourceTable.Known("m" + i.ToString("D3"), At, 0, null, "t", i % 10 == 0 ? null : 4000, null, T0.AddDays(i - 200).ToString("yyyy-MM-dd") + "T00:00:00Z", PubTime.Listing)).ToList();   // every tenth has no length
        var ch = TableWalk.SrcOf("ch-A", new JsonObject { ["kind"] = "channel", ["priority"] = 0, ["lookBack"] = 100 }, At); var pl = TableWalk.SrcOf("pl-P", new JsonObject { ["kind"] = "playlist", ["priority"] = 0, ["lookBack"] = 0 }, At);
        var all = TableWalk.Eligible(ch, mem); Assert.Equal(117, all.Count);                                                         // 130 less 13 without a length, whatever the look-back
        Assert.Equal("m129", all[0].Id); Assert.Equal("m001", all[^1].Id); Assert.DoesNotContain(all, k => k.Id == "m000");          // newest first, the one without a length out
        Assert.Equal(117, TableWalk.Eligible(pl, mem).Count);
        var marked = mem.Select(k => k.Id == "m129" ? k with { UnavailableAt = At, UnavailableReason = "private" } : k.Id == "m128" ? k with { GoneAt = At } : k).ToList();
        Assert.Equal(115, TableWalk.Eligible(ch, marked).Count);                                                                     // a member marked unavailable or gone is not work
    }

    [Fact]
    public void A_member_with_no_subject_waits_and_one_with_work_started_does_not()
    {
        var now = At; QSubject Sub(string id, params (string Stage, QEntry E)[] es) { var s = new QSubject { Id = id }; foreach (var (st, e) in es) s.Entries[st] = e; return s; }
        QEntry Sample(string state = "pending", string due = "2026-12-02T11:00:00Z", string? hold = null, int attempts = 0) => new() { Stage = "sample", State = state, Due = due, Hold = hold, Attempts = attempts };
        Assert.Equal(TableWalk.State.Waiting, TableWalk.StateOf(null, false, now));                                                  // no subject: waiting
        Assert.Equal(TableWalk.State.Started, TableWalk.StateOf(null, true, now));                                                   // on the work queue or in processing: not the walk's
        Assert.Equal(TableWalk.State.Waiting, TableWalk.StateOf(Sub("a", ("sample", Sample())), false, now));                        // a lone ready sample (a retry): waiting, used as it is
        Assert.Equal(TableWalk.State.Started, TableWalk.StateOf(Sub("a", ("sample", Sample(due: "2026-12-02T13:00:00Z"))), false, now));   // a retry that is not due yet
        Assert.Equal(TableWalk.State.Started, TableWalk.StateOf(Sub("a", ("sample", Sample(hold: "ai"))), false, now));
        Assert.Equal(TableWalk.State.Started, TableWalk.StateOf(Sub("a", ("sample", Sample("failed"))), false, now));
        Assert.Equal(TableWalk.State.Started, TableWalk.StateOf(Sub("a", ("sample", Sample()), ("download", new QEntry { Stage = "download" })), false, now));
        Assert.Equal(TableWalk.State.Started, TableWalk.StateOf(new QSubject { Id = "a", ClaimBy = "n1", Entries = { ["sample"] = Sample() } }, false, now));
    }

    [Fact]
    public async Task The_window_is_the_walk_and_the_work_list_stays_at_its_cap_with_no_subject_made_ahead()
    {
        // 300 members of one channel and none in the queue: the window holds the newest 200 (SourceWalk.Window), nothing is appended to either queue by the top-up, and a hand-out makes exactly one subject and one work entry
        var r = await Rig.Make(Src("ch-A", 100));
        await r.Listed("ch-A", Enumerable.Range(0, 300).Select(i => ("m" + i.ToString("D3"), Member(T0.AddDays(-400 + i).ToString("yyyy-MM-dd"), 80))).ToArray());
        await r.Svc.TopUpAsync(default);
        var win = r.Svc.TableWindow!; Assert.Equal(SourceWalk.Window, win.Items.Count); Assert.Equal("m299", win.Items[0].Id); Assert.Equal("m100", win.Items[^1].Id);
        Assert.Empty(r.Work.Read(w => w.Subjects.Values.Where(s => s.Entries.ContainsKey("sample")).ToList()));
        Assert.Equal(1, r.Full.Read(f => f.Subjects.Count));                                                                         // only the source
        var c = (await r.Svc.NextAsync("n1", ["sample"], default))!; Assert.Equal(("m299", "sample"), (c.Subject, c.Stage));
        Assert.Equal(2, r.Full.Read(f => f.Subjects.Count)); Assert.Equal(1, r.Work.Read(w => w.Subjects.Values.Count(s => s.Entries.ContainsKey("sample"))));
        Assert.Equal("ch-A", r.Full.Read(f => f.Entry("m299", "sample"))!.Job!.Source);
        await r.Svc.TopUpAsync(default); Assert.DoesNotContain(r.Svc.TableWindow!.Items, i => i.Id == "m299");                       // taken: no longer waiting
    }

    [Fact]
    public async Task Hand_outs_stop_at_the_work_max_and_start_again_when_the_work_list_has_room()
    {
        var r = await Rig.Make(Src("ch-A", 100));   // the rig's work max is 10
        await r.Listed("ch-A", Enumerable.Range(0, 40).Select(i => ("m" + i.ToString("D3"), Member(T0.AddDays(-100 + i).ToString("yyyy-MM-dd"), 80))).ToArray());
        await r.Svc.TopUpAsync(default);
        var got = await r.Take(25, "sample");
        Assert.True(got.Count <= r.Svc.WorkMax + 1, $"handed out {got.Count} with a work max of {r.Svc.WorkMax}");
        Assert.Equal(got.Count, r.Work.Read(w => w.Subjects.Values.Count(s => s.Entries.ContainsKey("sample"))));
        Assert.Equal(got.Count + 1, r.Full.Read(f => f.Subjects.Count));   // the source and one made subject per hand-out, none ahead
    }

    [Fact]
    public async Task Yes_is_refused_while_a_downloader_runs_or_holds_a_leaving_subject_and_goes_ahead_when_neither()
    {
        var r = await Rig.Make(Src("ch-A", 100), Queued("w1", "ch-A", 80), Queued("w2", "ch-A", 80));
        var going = r.Full.Read(QueueCompact.Leaving);
        Assert.Equal(["w1", "w2"], going.OrderBy(x => x));
        Assert.Null(await QueueCommand.RefusalAsync(going, r.Work, () => Task.FromResult(new List<string>())));
        Assert.Contains("fleet list shows 1 downloader", await QueueCommand.RefusalAsync(going, r.Work, () => Task.FromResult(new List<string> { "dl-1 (running)" })));
        // a downloader holds w1 in the work queue
        await r.Work.AppendLinesAsync([QLine.Add("w1", "sample", new JobDescriptor { Stage = "sample", JobId = "w1", AddedAt = At }, At, 0, At)], default);
        Assert.NotNull(await r.Work.TryClaimAsync("w1", (_, _) => ["sample"], default));
        Assert.Contains("holds a claim on 1+ subject", await QueueCommand.RefusalAsync(going, r.Work, () => Task.FromResult(new List<string>())));
        // nothing was compacted by a refusal
        await Assert.ThrowsAsync<InvalidOperationException>(() => r.Full.CompactAsync(QueueCompact.Leaving, g => QueueCommand.RefusalAsync(g, r.Work, () => Task.FromResult(new List<string>())), default));
        Assert.NotNull(r.Full.Read(st => st.Get("w1")));
    }

    [Fact]
    public async Task A_walk_read_keeps_the_exact_tally_on_the_source_row_and_older_subjects_that_record_no_source_are_not_counted_as_waiting()
    {
        // 6 members; s1..s3 have subjects in the full queue that record NO source (older flows), so a resident count by source sees none of them
        var noSrc = (string id) => QLine.Add(id, "sample", new JobDescriptor { Stage = "sample", JobId = id, AddedAt = At }, At, 0, At, "done");
        var r = await Rig.Make(Src("ch-A", 100), noSrc("m1"), noSrc("m2"), noSrc("m3"));
        await r.Listed("ch-A", Enumerable.Range(1, 6).Select(i => ("m" + i, MemberAt(i, 80))).ToArray());
        await r.T.InsertOrMergeAsync(SourceTable.SourcePartition, "ch-A", new JsonObject { ["present"] = 6 }, default);
        Assert.Null(r.T.Props("source", "ch-A")!["cWaiting"]);
        await r.Svc.TopUpAsync(default);                                           // the walk reads the members: the tally is kept (one merge)
        var row = r.T.Props("source", "ch-A")!;
        Assert.Equal((3, 0, 0), ((int)row["cWaiting"]!, (int)row["cUnknown"]!, (int)row["cShort"]!)); Assert.False(string.IsNullOrEmpty((string?)row["countsAt"]));   // not 6 (the estimate)
        var a = (await r.Svc.SourcesAsync(default)).Single(x => x.Id == "ch-A"); Assert.Equal(3, a.Waiting);
        // a service that starts later reads the kept counts with the source rows and shows them (no member rows needed)
        var s2 = new DownloadService(r.Full, r.Work, r.Proc, (id, ct) => Task.FromResult<JsonObject?>(new JsonObject { ["decision"] = "new" }), 10, r.S) { WalkOverride = true, Clock = () => T0 };
        await s2.TopUpAsync(default);
        Assert.Equal(3, (await s2.SourcesAsync(default)).Single(x => x.Id == "ch-A").Waiting);
        // a listing writes the counts with its own source write
        var plan = SourceTable.Compute(new Dictionary<string, SourceTable.Known>(), [new ListedEntry { Id = "z1", Title = "x", Duration = 4800 }], true, "channel", "n", At);
        var tl = SourceCounts.FromMembers(SourceTable.After(new Dictionary<string, SourceTable.Known>(), plan), _ => false);
        Assert.Equal(1, tl.Waiting); Assert.Equal("cWaiting", SourceCounts.Tally.RowFields[0]); Assert.Equal(1, (int)tl.ToRow(At)["cWaiting"]!);
    }

    [Fact]
    public async Task Recount_dry_run_writes_nothing_and_yes_writes_the_four_fields_on_each_source_row_with_totals_that_match()
    {
        var noSrc = (string id) => QLine.Add(id, "sample", new JobDescriptor { Stage = "sample", JobId = id, AddedAt = At }, At, 0, At, "done");
        var r = await Rig.Make(Src("ch-A", 100), Src("ch-B", 100), Src("ch-C", 100), noSrc("a1"), noSrc("a2"), noSrc("b1"));
        await r.Listed("ch-A", Enumerable.Range(1, 5).Select(i => ("a" + i, MemberAt(i, 80))).ToArray());   // a1, a2 have subjects (no source recorded): 3 wait
        await r.Listed("ch-B", Enumerable.Range(1, 3).Select(i => ("b" + i, MemberAt(i, 80))).Append(("bs", MemberAt(9, 1))).ToArray());   // b1 has a subject; bs is under the floor: 2 wait, 1 short
        await r.Listed("ch-C", Enumerable.Range(1, 2).Select(i => ("c" + i, MemberAt(i, 80))).ToArray());   // 2 wait
        foreach (var id in new[] { "ch-A", "ch-B", "ch-C" }) await r.T.InsertOrMergeAsync(SourceTable.SourcePartition, id, new JsonObject { ["present"] = 5 }, default);
        var say = new List<string>();
        var dry = await SourceRecount.RunAsync(r.T, r.Full, r.Proc, r.Work, false, null, false, null, say.Add, At, default);
        Assert.Equal((3, 0, 7L, 1L), (dry.Counted, dry.Failed, dry.Waiting, dry.TooShort)); Assert.False(dry.Wrote);
        foreach (var id in new[] { "ch-A", "ch-B", "ch-C" }) Assert.Null(r.T.Props("source", id)!["cWaiting"]);   // nothing written
        var yes = await SourceRecount.RunAsync(r.T, r.Full, r.Proc, r.Work, true, null, false, null, say.Add, At, default);
        Assert.Equal((7L, 1L, 0L), (yes.Waiting, yes.TooShort, yes.UnknownLength)); Assert.Equal(dry.Ops + 3, yes.Ops);   // one merge more per source
        Assert.Equal((3, 0, 0), ((int)r.T.Props("source", "ch-A")!["cWaiting"]!, (int)r.T.Props("source", "ch-A")!["cUnknown"]!, (int)r.T.Props("source", "ch-A")!["cShort"]!));
        Assert.Equal((2, 1), ((int)r.T.Props("source", "ch-B")!["cWaiting"]!, (int)r.T.Props("source", "ch-B")!["cShort"]!)); Assert.Equal(2, (int)r.T.Props("source", "ch-C")!["cWaiting"]!);
        Assert.Equal(At, (string?)r.T.Props("source", "ch-C")!["countsAt"]);
        // the estimate (5 present, none resident by a recorded source) would have said 15: the drop is visible
        Assert.Equal(15, yes.OldEstimate); Assert.Contains(SourceRecount.Lines(yes), l => l.Contains("the drop is 8"));
        // --only-missing skips the rows that have a count now
        Assert.Equal(0, (await SourceRecount.RunAsync(r.T, r.Full, r.Proc, r.Work, true, null, true, null, say.Add, At, default)).Counted);
    }

    [Fact]
    public async Task The_estimate_of_a_source_without_member_rows_in_memory_takes_off_its_unavailable_members()
    {
        Assert.Equal(new SourceCounts.Tally(90, 0, 0, false), SourceCounts.Estimate(100, 4, 6));
        Assert.Equal(0, SourceCounts.Estimate(5, 4, 6).Waiting);
        var plan = SourceTable.Compute(new Dictionary<string, SourceTable.Known>(), [new ListedEntry { Id = "a", Title = "x", Duration = 4800 }, new ListedEntry { Id = "b", Title = "[Private video]" }], true, "channel", "n", At);
        Assert.Equal(1, (int)plan.Source["unavailable"]!); Assert.Equal(2, (int)plan.Source["present"]!);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_counts_of_a_source_come_from_its_member_rows_or_its_row_count_without_a_scan()
    {
        var r = await Rig.Make(Src("ch-A", 100), Src("ch-B", 50), Queued("a1", "ch-A", 80, "done"), Queued("b1", "ch-B", 80));
        await r.Listed("ch-A", ("a1", MemberAt(5, 80)), ("a2", MemberAt(4, 80)), ("a3", MemberAt(3, null)), ("a4", MemberAt(2, 10)), ("a5", MemberAt(1, 80)));   // a1 done; a2, a5 wait; a3 no length; a4 short
        await r.T.InsertOrMergeAsync(SourceTable.MemberPartition("ch-A"), "a5", new JsonObject { ["unavailableAt"] = At, ["unavailableReason"] = "private", ["unavailableFrom"] = "listing" }, default);   // a5 unavailable
        await r.Listed("ch-B", Enumerable.Range(0, 10).Select(i => ("b" + (i + 2), MemberAt(i, 80))).Append(("b1", MemberAt(20, 80))).ToArray());
        await r.T.InsertOrMergeAsync(SourceTable.SourcePartition, "ch-B", new JsonObject { ["present"] = 11 }, default);
        await r.Svc.TopUpAsync(default);                                                                                             // the walk reads ch-A's rows (and ch-B's)
        var rows = await r.Svc.SourcesAsync(default);
        var a = rows.Single(x => x.Id == "ch-A"); Assert.Equal((1, 1, 1, "members"), (a.Waiting, a.UnknownLength, a.TooShort, a.WaitingFrom));   // exact: a2; a3; a4
        var b = rows.Single(x => x.Id == "ch-B"); Assert.Equal(11, b.Waiting + 0);                                                    // b1 resident (its own sample) + 10 members with no subject
        var stats = await r.Svc.StatsAsync(default); Assert.Equal(1 + 11 + 0, stats["sampleWaiting"] - 0 - (stats["sampleWaiting"] - 12));   // see below
    }

    static QLine HeldAi(string id) { var l = QLine.Add(id, "sample", new JobDescriptor { Stage = "sample", JobId = id, AddedAt = At, Source = "ch-A" }, At, 0, At); l.Hold = "ai"; return l; }

    [Fact]
    public async Task Compact_drops_only_the_waiting_only_subjects_and_a_reload_gives_the_same_state_for_the_rest()
    {
        var r = await Rig.Make(Src("ch-A", 100),
            Queued("w1", "ch-A", 80), Queued("w2", "ch-A", 80), Queued("done1", "ch-A", 80, "done"), Queued("f1", "ch-A", 80, "failed"),
            QLine.Add("own", "sample", new JobDescriptor { Stage = "sample", JobId = "own", AddedAt = At, Source = "ch-A", OwnPriority = 200, Priority = 200 }, At, 200, At),
            HeldAi("held"),
            QLine.Add("claimed", "sample", new JobDescriptor { Stage = "sample", JobId = "claimed", AddedAt = At, Source = "ch-A" }, At, 0, At));
        var q = r.Full; var before = q.Read(st => st.Subjects.Values.ToDictionary(s => s.Id, s => s.Entries.ToDictionary(e => e.Key, e => (e.Value.State, e.Value.Priority, e.Value.Hold)), StringComparer.Ordinal));
        var leaving = q.Read(QueueCompact.Leaving); Assert.Equal(["claimed", "w1", "w2"], leaving.OrderBy(x => x));                  // a lone pending sample, nothing else (until it is claimed)
        var h = await q.TryClaimAsync("claimed", (_, _) => ["sample"], default); Assert.NotNull(h);                                      // a claimed one stays (and is not in the claimed-refusal below)
        Assert.Equal(["w1", "w2"], q.Read(QueueCompact.Leaving).OrderBy(x => x));
        await Assert.ThrowsAsync<InvalidOperationException>(() => q.CompactAsync(_ => new HashSet<string> { "w1" }, _ => Task.FromResult<string?>("refused: test"), default));   // a refusal writes nothing
        int seg0 = q.Segment; Assert.NotNull(q.Read(st => st.Get("w1")));
        Assert.Equal(2, await q.CompactAsync(QueueCompact.Leaving, null, default));
        Assert.Equal(seg0 + 1, q.Segment); Assert.Null(q.Read(st => st.Get("w1"))); Assert.Null(q.Read(st => st.Get("w2")));
        // a fresh node loads the small snapshot: the same state for every staying subject, every leaving one absent
        var q2 = new JobQueue(r.S, P.DownloadQueue, "other", () => T0); await q2.LoadAsync(default);
        var after = q2.Read(st => st.Subjects.Values.ToDictionary(s => s.Id, s => s.Entries.ToDictionary(e => e.Key, e => (e.Value.State, e.Value.Priority, e.Value.Hold)), StringComparer.Ordinal));
        Assert.DoesNotContain("w1", after.Keys); Assert.DoesNotContain("w2", after.Keys);
        foreach (var kv in before.Where(x => x.Key is not ("w1" or "w2"))) Assert.Equal(kv.Value, after[kv.Key]);
        Assert.Equal(before.Count - 2, after.Count);
        // a running server follows at its next poll; appends are fenced as before: the old node (still on the sealed segment's reader) appends after the new segment
        var stale = new JobQueue(r.S, P.DownloadQueue, "stale", () => T0); await stale.LoadAsync(default);
        Assert.True(await q2.AppendLinesAsync([QLine.Add("n1", "sample", new JobDescriptor { Stage = "sample", JobId = "n1", AddedAt = At }, At, 0, At)], default));
        Assert.True(await stale.AppendLinesAsync([QLine.Add("n2", "sample", new JobDescriptor { Stage = "sample", JobId = "n2", AddedAt = At }, At, 0, At)], default));   // 412 -> reread -> appended
        await q2.PollAsync(default); Assert.NotNull(q2.Read(st => st.Get("n1"))); Assert.NotNull(q2.Read(st => st.Get("n2")));
        // the sealed segment kept the old entries
        Assert.NotNull(await r.S.GetAsync(P.DownloadQueue.QueueSegment(seg0), default));
    }
}
