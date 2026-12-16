using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.156: unavailable as a place of its own; every never-queued member gets queued (fold and walk); back available reopens.</summary>
public class UnavailableQueueTests
{
    static readonly Paths P = new("index/");
    static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-06T12:00:00Z");
    static string At => Protocol.Utc(T0);
    static QLine Src(string id, int pri) => QLine.Add(id, "refresh", new JobDescriptor { Stage = "refresh", JobId = id, Kind = "channel", Id = id[3..], Name = "name of " + id, Schedule = "once", AddedAt = At, Priority = pri, Run = "refresh" }, At, pri, At, "done");
    static JsonObject Member(string day, bool gone = false, string? unavailable = null)
    {
        var o = new JsonObject { ["firstSeen"] = At, ["pub"] = day + "T00:00:00Z", ["pubSource"] = PubTime.Listing, ["duration"] = 3600, ["title"] = "t", ["goneAt"] = gone ? At : "" };
        if (unavailable != null) foreach (var kv in Unavailable.Props(unavailable, Unavailable.FromListing, At)) o[kv.Key] = kv.Value?.DeepClone();
        return o;
    }
    static QLine Add(string id, string stage, string src) => QLine.Add(id, stage, new JobDescriptor { Stage = stage, JobId = id, AddedAt = At, Source = src, Sources = [src], Duration = 4000 }, At, 0, At);

    sealed class Rig
    {
        public FakeStore S = new() { Clock = () => T0 }; public FakeMediaTable T = new(); public JobQueue Full = null!, Work = null!, Proc = null!; public DownloadService Svc = null!;
        public static async Task<Rig> Make(params QLine[] lines)
        {
            var r = new Rig(); MediaTables.Attach(r.S, r.T);
            r.Full = new JobQueue(r.S, P.DownloadQueue, "svc", () => T0); await r.Full.LoadAsync(default);
            r.Work = new JobQueue(r.S, P.DownloadWork, "svc", () => T0); await r.Work.LoadAsync(default);
            r.Proc = new JobQueue(r.S, P.ProcessQueue, "svc", () => T0); await r.Proc.LoadAsync(default);
            if (lines.Length > 0) await r.Full.AppendLinesAsync(lines, default);
            r.Svc = new DownloadService(r.Full, r.Work, r.Proc, (id, ct) => Task.FromResult<JsonObject?>(new JsonObject { ["decision"] = "new" }), 10, r.S) { WalkOverride = true, Clock = () => T0 };
            return r;
        }
        public async Task Listed(string source, params (string Id, JsonObject Row)[] members)
        {
            foreach (var (id, row) in members) await T.InsertOrMergeAsync(SourceTable.MemberPartition(source), id, row, default);
            await T.InsertOrMergeAsync(SourceTable.SourcePartition, source, new JsonObject { ["lastFullAt"] = At, ["listed"] = members.Length }, default);
        }
        public List<string> Queued() => Full.Read(f => f.Subjects.Values.Where(s => s.Entries.ContainsKey("sample")).Select(s => s.Id).OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task Places_with_unavailable_and_processedNowUnavailable_still_add_up_to_listed()
    {
        var r = await Rig.Make(Src("ch-A", 200),
            Add("w1000000000", "sample", "ch-A"), Add("f1000000000", "sample", "ch-A"), Add("u1000000000", "sample", "ch-A"), Add("p1000000000", "sample", "ch-A"), Add("m1000000000", "sample", "ch-A"));
        await r.Full.AppendLinesAsync([
            new QLine { T = "failed", S = "f1000000000", Stage = "sample", State = "failed", Error = "yt-dlp: HTTP 500", Permanent = true, At = At },
            new QLine { T = "failed", S = "u1000000000", Stage = "sample", State = "failed", Error = Unavailable.Error("Private video"), Permanent = true, At = At },
            new QLine { T = "done", S = "p1000000000", Stage = "sample", State = "done", At = At, Fin = true },
        ], default);
        await r.Proc.AppendLinesAsync([QLine.Add("p1000000000", "process", new JobDescriptor { Stage = "process", JobId = "p1000000000", AddedAt = At }, At, 0, At)], default);
        await r.Proc.AppendLinesAsync([new QLine { T = "done", S = "p1000000000", Stage = "process", State = "done", At = At, Fin = true }], default);
        await r.Listed("ch-A", ("w1000000000", Member("2026-11-01")), ("f1000000000", Member("2026-11-02")), ("u1000000000", Member("2026-11-03")), ("p1000000000", Member("2026-11-04", unavailable: "listed as private")),
            ("m1000000000", Member("2026-11-05", unavailable: "listed as deleted")), ("n1000000000", Member("2026-11-06")), ("n2000000000", Member("2026-11-07", gone: true, unavailable: "missing from two full listings in a row")));
        var acc = (await SourceAccount.OfMembersAsync(r.Full, r.Proc, r.T, "ch-A", default))!;
        Assert.Equal(7, acc.Listed);
        Assert.Equal(acc.Listed, SourceAccount.Total(acc.Account));
        Assert.Equal(3, acc.Account["unavailable"]);       // u1 (queue), m1 (member row), n2 (gone)
        Assert.Equal(1, acc.Account["processed"]); Assert.Equal(1, acc.Account[SourceAccount.ProcessedNowUnavailable]);   // p1 keeps its place
        Assert.Equal(1, acc.Account["failed"]); Assert.Equal(1, acc.Account["waiting"]); Assert.Equal(1, acc.Account["notQueued"]);
    }

    [Fact]
    public async Task A_fold_queues_old_never_queued_members_and_skips_unavailable_ones()
    {
        var r = await Rig.Make(Src("ch-A", 200));
        await r.Listed("ch-A", ("old10000000", Member("2025-01-01")), ("old20000000", Member("2025-01-02")), ("dead0000000", Member("2025-01-03", unavailable: "listed as private")), ("gone0000000", Member("2025-01-04", gone: true)));
        var listing = new RunResult { Full = true, Listed = [
            new ListedEntry { Id = "new10000000", Title = "n", Duration = 3600, Pub = "2026-12-01T00:00:00Z", PubSource = PubTime.Listing },
            new ListedEntry { Id = "priv0000000", Title = "[Private video]", Availability = "private" },
            new ListedEntry { Id = "old10000000", Title = "t", Duration = 3600, Pub = "2025-01-01T00:00:00Z", PubSource = PubTime.Listing },
        ] };
        await r.Svc.FoldDirectListingAsync("ch-A", listing, "phone-1", default);
        var q = r.Queued();
        Assert.Contains("new10000000", q); Assert.Contains("old10000000", q); Assert.Contains("old20000000", q);   // old2 was not in this listing: a member never queued
        Assert.DoesNotContain("dead0000000", q); Assert.DoesNotContain("gone0000000", q);
        Assert.True(r.Full.Read(f => f.Get("priv0000000")) is null || Unavailable.QueueReason(r.Full.Read(f => f.Get("priv0000000"))) != null);   // never a waiting sample
        Assert.NotEqual("", r.T.Props(SourceTable.MemberPartition("ch-A"), "priv0000000")!["unavailableAt"]!.GetValue<string>());
    }

    [Fact]
    public async Task Back_available_and_never_processed_reopens_its_entries_and_clears_the_marks()
    {
        var r = await Rig.Make(Src("ch-A", 200), Add("v1000000000", "sample", "ch-A"));
        await r.Listed("ch-A", ("v1000000000", Member("2026-11-01")));
        await r.Svc.MarkUnavailableAsync([("v1000000000", "Video unavailable", Unavailable.FromSample)], null, At, default);
        var e = r.Full.Read(f => f.Entry("v1000000000", "sample"))!; Assert.True(e.Final); Assert.StartsWith(Unavailable.Prefix, e.LastError);
        Assert.Equal("Video unavailable", r.T.Props("upload", "v1000000000")!["unavailableReason"]!.GetValue<string>());
        Assert.Equal(Unavailable.FromSample, r.T.Props(SourceTable.MemberPartition("ch-A"), "v1000000000")!["unavailableFrom"]!.GetValue<string>());
        await r.Svc.ReopenAsync(["v1000000000"], null, At, default);
        e = r.Full.Read(f => f.Entry("v1000000000", "sample"))!; Assert.False(e.Final);
        Assert.Equal("", r.T.Props("upload", "v1000000000")!["unavailableAt"]!.GetValue<string>()); Assert.Equal(At, r.T.Props("upload", "v1000000000")!["availableAgainAt"]!.GetValue<string>());
        Assert.Equal("", r.T.Props(SourceTable.MemberPartition("ch-A"), "v1000000000")!["unavailableAt"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_walk_queues_never_queued_members_in_priority_order_and_a_second_pass_queues_nothing()
    {
        var r = await Rig.Make(Src("ch-L", 100), Src("ch-H", 300), Src("ch-M", 200), Src("ch-X", 50), Add("h2000000000", "sample", "ch-H"));
        await r.Listed("ch-L", ("l1000000000", Member("2026-11-01")));
        await r.Listed("ch-H", ("h1000000000", Member("2026-11-01")), ("h2000000000", Member("2026-11-02")), ("hd000000000", Member("2026-11-03", unavailable: "listed as private")));
        await r.Listed("ch-M", ("m1000000000", Member("2026-11-01")));
        await r.Listed("ch-X", ("x1000000000", Member("2026-11-01")));
        await r.Svc.TopUpAsync(default);
        var q = r.Queued();
        Assert.Equal(["h1000000000", "h2000000000", "l1000000000", "m1000000000"], q);   // the three highest sources this pass (MemberQueueSourcesPerPass); ch-X (50) waits for the next; h2 was already queued, hd is unavailable
        Assert.Equal(300, r.Full.Read(f => f.Entry("h1000000000", "sample"))!.Priority);
        await r.Svc.TopUpAsync(default);
        Assert.Contains("x1000000000", r.Queued());
        var lines = r.Full.Read(f => f.Subjects.Count);
        await r.Svc.TopUpAsync(default); await r.Svc.TopUpAsync(default);
        Assert.Equal(lines, r.Full.Read(f => f.Subjects.Count));   // idempotent: nothing queued twice
        Assert.Equal(1, r.Full.Read(f => f.Get("h1000000000")!.Entries.Count));
    }

    [Fact]
    public async Task The_walk_dry_run_counts_what_the_walk_would_queue_and_writes_nothing()
    {
        var r = await Rig.Make(Src("ch-H", 300), Src("ch-L", 100), Add("h2000000000", "sample", "ch-H"));
        await r.Full.AppendLinesAsync([new QLine { T = "failed", S = "h2000000000", Stage = "sample", State = "failed", Error = Unavailable.Error("Private video"), Permanent = true, At = At }], default);
        await r.Listed("ch-H", ("h1000000000", Member("2026-11-01")), ("h2000000000", Member("2026-11-02")), ("hd000000000", Member("2026-11-03", unavailable: "listed as private")), ("hg000000000", Member("2026-11-04", gone: true)));
        await r.Listed("ch-L", ("l1000000000", Member("2026-11-01")));
        foreach (var src in new[] { "ch-H", "ch-L" }) await r.T.InsertOrMergeAsync(SourceTable.SourcePartition, src, TableWalk.ConfigOf(src, r.Full.Read(f => f.Entry(src, "refresh"))!), default);
        var before = r.T.Merges + r.T.InsertOrMerges + r.T.Batches; var subjects = r.Full.Read(f => f.Subjects.Count);
        var rep = await WalkInspect.RunAsync(r.Full, r.Proc, r.T, 200, default);
        Assert.Equal(before, r.T.Merges + r.T.InsertOrMerges + r.T.Batches); Assert.Equal(subjects, r.Full.Read(f => f.Subjects.Count));
        var h = Assert.Single(rep.Rows); Assert.Equal("ch-H", h.Id);
        Assert.Equal((4, 3, 1, 1, 2), (h.Members, h.NeverQueued, h.WouldQueue, h.Unavailable, h.WouldMarkUnavailable));   // h1 queued; h2 (queue says private) and hg (gone) would be marked
        Assert.Equal(1, h.WouldMarkByReason["private"]); Assert.Equal(1, h.WouldMarkByReason["gone from listing"]);
        Assert.Equal(2, rep.Reads);
    }
    [Fact]
    public async Task An_upload_whose_subject_records_no_source_gets_the_member_rows_of_the_sources_that_list_it_marked()
    {
        static QLine Bare(string id) => QLine.Add(id, "sample", new JobDescriptor { Stage = "sample", JobId = id, AddedAt = At }, At, 0, At);   // an older add: no Source, no Sources
        var r = await Rig.Make(Src("ch-S", 200), Bare("nosrc000001"), Bare("nosrc000002"));
        await r.Listed("ch-S", ("nosrc000001", Member("2026-11-01")), ("nosrc000002", Member("2026-11-02")));
        await r.Listed("ch-T", ("nosrc000002", Member("2026-11-02")));
        Assert.Empty(r.Full.Read(f => SourceWalk.SourcesOf(f.Get("nosrc000001")!).ToList()));
        // the live path (a sample failure)
        await r.Svc.MarkUnavailableAsync([("nosrc000001", "Private video", Unavailable.FromSample)], null, At, default);
        Assert.Equal("Private video", r.T.Props(SourceTable.MemberPartition("ch-S"), "nosrc000001")!["unavailableReason"]!.GetValue<string>());
        var acc = (await SourceAccount.OfMembersAsync(r.Full, r.Proc, r.T, "ch-S", default))!;
        Assert.Equal(1, acc.Account["unavailable"]); Assert.Equal(acc.Listed, SourceAccount.Total(acc.Account));
        // the repair (dry run reports the sources; the real run marks both sources' rows)
        await r.Full.AppendLinesAsync([new QLine { T = "failed", S = "nosrc000002", Stage = "sample", State = "failed", Error = "ERROR: [youtube] nosrc000002: Video unavailable. This video has been removed by the uploader", Permanent = true, At = At }], default);
        var dry = await UnavailableRepair.RunAsync(r.Full, r.S, P, r.T, true, 0, At, default);
        Assert.Equal(dry.Items.Count, dry.WithSource); Assert.Equal(1, dry.MemberLookups);
        Assert.Equal((1, 2), (dry.UploadBatches, dry.MemberBatches));   // ch-S (both), ch-T (one)
        Assert.Equal("", r.T.Props(SourceTable.MemberPartition("ch-T"), "nosrc000002")!["goneAt"]!.GetValue<string>());
        Assert.Null(r.T.Props(SourceTable.MemberPartition("ch-T"), "nosrc000002")!["unavailableAt"]);   // a dry run writes nothing
        await UnavailableRepair.RunAsync(r.Full, r.S, P, r.T, false, 0, At, default);
        Assert.Equal(Unavailable.FromSample, r.T.Props(SourceTable.MemberPartition("ch-T"), "nosrc000002")!["unavailableFrom"]!.GetValue<string>());
        Assert.NotNull(r.T.Props(SourceTable.MemberPartition("ch-S"), "nosrc000002")!["unavailableAt"]);
    }
}
