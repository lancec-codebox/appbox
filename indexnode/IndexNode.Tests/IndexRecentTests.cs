using System.Text;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-16: what is entering the index (IndexRecent / RecentCache): the newest processed uploads of the catalog, newest first, new drama or copy, grouped by source.</summary>
public class IndexRecentTests
{
    static readonly Paths P = new("index/");
    static CatalogUpload U(string id, string group, bool canonical, string title = "t", double dur = 4000, double? ai = 0.3, string state = "processed", string? held = null) =>
        new(id, dur, title, "chan " + id, "zh", false, ai == null ? null : new CatalogAi(ai, false), group, canonical, false, 0, state, Held: held);
    static GroupSet Groups(params (string Group, (string Up, string? At)[] Members)[] gs) => new()
    {
        Groups = gs.Select(g => new DramaGroup { Id = g.Group, Canonical = g.Members[0].Up, Members = g.Members.Select(m => new GroupMember { Upload = m.Up, ProcessedAt = m.At }).ToList() }).ToList(),
    };
    static (string?, string?) NoSrc(string id) => (id.StartsWith('a') ? "ch-A" : id.StartsWith('b') ? "ch-B" : null, "2026-12-01T00:00:00Z");
    static IndexRecent.Src? Info(string id) => id == "ch-A" ? new("ch-A", "Alpha", 200, "channel", false) : id == "ch-B" ? new("ch-B", "Beta", 0, "channel", true) : null;

    static (Catalog, GroupSet) Sample()
    {
        var cat = new Catalog { Version = 7, Uploads = [U("a1", "g1", true), U("a2", "g1", false), U("a3", "g2", true), U("b1", "g3", true, held: "ai", ai: 0.9), U("b2", "g4", true), U("skip", "g5", true, state: "metadata-only"), U("n1", "g6", true)] };
        var g = Groups(("g1", [("a1", "2026-12-10T10:00:00Z"), ("a2", "2026-12-12T10:00:00Z")]), ("g2", [("a3", "2026-12-11T10:00:00Z")]), ("g3", [("b1", "2026-12-14T10:00:00Z")]), ("g4", [("b2", "2026-12-13T10:00:00Z")]), ("g6", [("n1", null)]));
        return (cat, g);
    }

    [Fact]
    public void The_newest_processed_uploads_come_first_and_a_metadata_only_upload_is_left_out()
    {
        var (cat, g) = Sample();
        var rows = IndexRecent.Build(cat, g, NoSrc, Info);
        Assert.Equal(["b1", "b2", "a2", "a3", "a1", "n1"], rows.Select(r => r.Id));       // by processedAt, newest first; no time last; "skip" is metadata-only
        Assert.Equal(["a2", "a3"], IndexRecent.Build(cat, g, NoSrc, Info, top: 4).Skip(2).Select(r => r.Id));
        Assert.Equal(["b1", "b2", "a2"], IndexRecent.Build(cat, g, NoSrc, Info, since: IndexRecent.ParseSince("2026-12-12")).Select(r => r.Id));   // since: a day; an upload with no time is left out
        Assert.Throws<ArgumentException>(() => IndexRecent.ParseSince("last week"));
    }

    [Fact]
    public void A_new_drama_is_the_first_of_its_group_and_a_later_one_is_a_further_copy()
    {
        var (cat, g) = Sample(); var rows = IndexRecent.Build(cat, g, NoSrc, Info).ToDictionary(r => r.Id);
        Assert.True(rows["a1"].NewDrama); Assert.False(rows["a2"].NewDrama); Assert.Equal("g1", rows["a2"].GroupId);
        Assert.True(rows["a3"].NewDrama); Assert.True(rows["n1"].NewDrama);
        Assert.Equal(("Alpha", 200, "channel"), (rows["a1"].SourceName, rows["a1"].SourcePriority, rows["a1"].SourceKind));
        Assert.True(rows["b1"].AiHeld); Assert.Equal(0.9, rows["b1"].AiScore); Assert.Null(rows["a1"].Orientation);   // the orientation slot stays empty
        Assert.Equal("2026-12-01T00:00:00Z", rows["a1"].Published); Assert.Null(rows["n1"].SourceId);
        Assert.False(rows["a1"].VersionExact); Assert.Equal(7, rows["a1"].IndexVersion);
        Assert.Equal(9, IndexRecent.Build(cat, g, NoSrc, Info, seenIn: id => id == "b1" ? 9 : null).First(r => r.Id == "b1").IndexVersion);
    }

    [Fact]
    public void By_source_groups_the_same_rows_largest_first_and_names_halted_sources()
    {
        var (cat, g) = Sample(); var rows = IndexRecent.Build(cat, g, NoSrc, Info);
        var by = IndexRecent.BySource(rows, Info);
        Assert.Equal(["ch-A", "ch-B", "channel:chan n1"], by.Select(s => s.SourceId ?? ("channel:" + s.Name)));
        Assert.Equal((3, 2, 1, 200), (by[0].Count, by[0].NewDramas, by[0].Copies, by[0].Priority)); Assert.Equal(("Beta", true, 2), (by[1].Name, by[1].Halted, by[1].Count));
        Assert.Null(by[2].SourceId); Assert.Equal(1, by[2].Count);   // no source recorded: grouped by its channel name, not haltable
        Assert.Contains("Alpha", IndexRecent.Line(by[0])); Assert.Contains("HALTED", IndexRecent.Line(by[1]));
        Assert.Contains("copy of g1", IndexRecent.Line(rows.First(r => r.Id == "a2"))); Assert.Contains("new drama", IndexRecent.Line(rows.First(r => r.Id == "a1")));
    }

    [Fact]
    public async Task The_cache_reads_the_catalog_and_groups_once_per_index_version_and_remembers_what_first_appeared_in_a_new_one()
    {
        var st = new FakeStore(); var (cat, g) = Sample();
        async Task Publish(int v, Catalog c, GroupSet gs)
        {
            c.Version = v; gs.IndexVersion = v;
            await st.PutAsync(Catalog.Name(P, v), c.ToGzip(), null, null, false, default, "application/gzip");
            await GroupStore.WriteAsync(st, P, gs, v, default);
            await st.PutAsync(SearchData.HeadName(P), SearchData.HeadYaml(v, SearchData.Dir(P, v)), null, null, false, default, "text/yaml");
        }
        await Publish(7, cat, g);
        var now = DateTimeOffset.Parse("2026-12-15T12:00:00Z"); var cache = new RecentCache(TimeSpan.FromMinutes(5), () => now);
        var s1 = (await cache.GetAsync(st, P, default))!; int reads = cache.Reads;
        Assert.Equal((7, 3), (s1.Catalog.Version, reads)); Assert.Null(s1.SeenIn("a1"));                    // head + catalog + groups; at start-up every upload is "this version or earlier"
        Assert.Same(s1.Catalog, (await cache.GetAsync(st, P, default))!.Catalog); Assert.Equal(reads, cache.Reads);   // inside the recheck time: nothing is read
        now = now.AddMinutes(6); await cache.GetAsync(st, P, default); Assert.Equal(reads + 1, cache.Reads);       // head.yaml only: unchanged
        var (cat2, g2) = Sample(); cat2.Uploads.Add(U("a4", "g1", false)); g2.Groups[0].Members.Add(new GroupMember { Upload = "a4", ProcessedAt = "2026-12-15T11:00:00Z" });
        await Publish(8, cat2, g2); now = now.AddMinutes(6);
        var s2 = (await cache.GetAsync(st, P, default))!;
        Assert.Equal(8, s2.Catalog.Version); Assert.Equal(8, s2.SeenIn("a4")); Assert.Null(s2.SeenIn("a1"));                 // a4 first appeared in v8
        Assert.Equal("a4", IndexRecent.Build(s2.Catalog, s2.Groups, NoSrc, Info, seenIn: s2.SeenIn)[0].Id);
    }

    [Fact]
    public async Task The_rows_name_their_source_from_the_queues_then_the_member_rows_and_ask_the_table_once_per_forty_uploads()
    {
        var st = new FakeStore(); var (cat, g) = Sample(); var table = new FakeMediaTable();
        var full = new JobQueue(st, P.DownloadQueue, "t"); await full.LoadAsync(default); var proc = new JobQueue(st, P.ProcessQueue, "t"); await proc.LoadAsync(default);
        var at = "2026-12-14T00:00:00Z";
        await full.AppendLinesAsync([QLine.Add("ch-A", "refresh", new JobDescriptor { Stage = "refresh", JobId = "ch-A", Kind = "channel", Id = "A", Name = "Alpha", Schedule = "once", AddedAt = at, Priority = 200, Run = "refresh" }, at, 200, at, "done"),
            QLine.Add("ch-B", "refresh", new JobDescriptor { Stage = "refresh", JobId = "ch-B", Kind = "channel", Id = "B", Name = "Beta", Schedule = "once", AddedAt = at, Run = "refresh" }, at, 0, at, "done"),
            QLine.Add("a1", "sample", new JobDescriptor { Stage = "sample", JobId = "a1", AddedAt = at, Source = "ch-A", Sources = ["ch-A"], Pub = "2026-12-01T00:00:00Z" }, at, 0, at)], default);
        await table.InsertOrMergeAsync(SourceTable.MemberPartition("ch-B"), "b1", new System.Text.Json.Nodes.JsonObject { ["pub"] = "2026-12-02T00:00:00Z" }, default);
        await table.InsertOrMergeAsync(SourceTable.MemberPartition("ch-A"), "a2", new System.Text.Json.Nodes.JsonObject { ["pub"] = "2026-12-03T00:00:00Z" }, default);
        var snap = new RecentCache.Snapshot(cat, g, _ => null); var memo = new Dictionary<string, IndexRecent.Where>();
        var (rows, info) = await IndexRecent.OfAsync(snap, full, proc, table, memo, null, 100, default);
        var by = rows.ToDictionary(r => r.Id);
        Assert.Equal(("ch-A", "Alpha"), (by["a1"].SourceId, by["a1"].SourceName));     // from the queue's job
        Assert.Equal(("ch-B", "2026-12-02T00:00:00Z"), (by["b1"].SourceId, by["b1"].Published));   // from the member row
        Assert.Equal("ch-A", by["a2"].SourceId); Assert.Null(by["n1"].SourceId);
        Assert.Equal(6, memo.Count);   // every kept upload asked once; the rest are remembered, so a second call asks nothing
        Assert.Equal(6, (await IndexRecent.OfAsync(snap, full, proc, table, memo, null, 100, default)).Rows.Count);
    }
}
