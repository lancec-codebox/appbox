using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.145 (owner, 2026-12-04): the people index: stable identities with anchors, a merge that deletes nothing, built from the actor index's own files, numbers that do not move.</summary>
public class PeopleIndexTests
{
    static readonly Paths P = new("index/");
    const int Dim = 16;

    /// <summary>A length-1 vector: person <paramref name="axis"/>, leaning <paramref name="lean"/> towards axis <paramref name="to"/>.</summary>
    internal static float[] V(int axis, int to = -1, double lean = 0) { var v = new float[Dim]; v[axis] = 1; if (to >= 0) v[to] = (float)lean; return PeoplePass.Unit(v); }
    static PeoplePass.Person Pn(string key, int n, float[] v) => new(key, n, v);

    [Fact]
    public void A_person_joins_the_identity_of_the_anchor_it_matches_and_a_stranger_starts_a_new_one()
    {
        var reg = new PeoplePass.Registry(); var s = new PeoplePass.Settings();
        // a (most seen) becomes identity 1; a2 is 0.95 alike: joins; b is someone else: identity 2; c is 0.72 like a: a new identity and a possible match
        var o = PeoplePass.Attach(reg, [Pn("u1#0", 90, V(0)), Pn("u2#0", 50, V(0, 5, 0.33)), Pn("u3#0", 40, V(1)), Pn("u4#0", 30, V(0, 6, 0.96))], s, 2);
        Assert.Equal(1, o.Who["u1#0"].Who); Assert.Equal(1, o.Who["u2#0"].Who); Assert.Equal(2, o.Who["u3#0"].Who); Assert.Equal(3, o.Who["u4#0"].Who);
        Assert.Equal((3, 1), (o.Possible.Single().A, o.Possible.Single().B)); Assert.InRange(o.Possible.Single().Cos, 0.70f, 0.75f);
        Assert.Equal(3, o.Created); Assert.Equal(1, o.Attached);
        // the same people in any order and on one thread: the same identities
        var o2 = PeoplePass.Attach(new PeoplePass.Registry(), [Pn("u4#0", 30, V(0, 6, 0.96)), Pn("u3#0", 40, V(1)), Pn("u2#0", 50, V(0, 5, 0.33)), Pn("u1#0", 90, V(0))], s, 1);
        Assert.Equal(o.Who.OrderBy(k => k.Key).Select(k => (k.Key, k.Value.Who)), o2.Who.OrderBy(k => k.Key).Select(k => (k.Key, k.Value.Who)));
    }

    [Fact]
    public void A_different_look_becomes_a_second_anchor_and_a_person_who_only_matches_a_member_does_not_join()
    {
        var reg = new PeoplePass.Registry(); var s = new PeoplePass.Settings();
        // look: 0.78 like the first anchor, seen in 20 faces: joins and becomes an anchor. far: 0.96 like "look" but 0.59 like the first anchor: joins by the second anchor.
        var look = V(0, 5, 0.80); var far = PeoplePass.Unit(look.Zip(V(5), (a, b) => a + 0.45f * b).ToArray());
        var o = PeoplePass.Attach(reg, [Pn("u1#0", 90, V(0)), Pn("u2#0", 20, look), Pn("u3#0", 15, far)], s, 1);
        Assert.Equal(1, o.Who["u2#0"].Who); Assert.Equal(["u1#0", "u2#0"], reg.ById[1].AnchorKeys); Assert.Equal(1, o.AnchorsAdded);
        Assert.True(PeoplePass.Dot(far, V(0)) < 0.75f && PeoplePass.Dot(far, look) >= 0.75f); Assert.Equal(1, o.Who["u3#0"].Who);
        // seen in too few faces: joins, but is no anchor, so the one who matches only that member starts a new identity
        var reg2 = new PeoplePass.Registry();
        var o2 = PeoplePass.Attach(reg2, [Pn("u1#0", 90, V(0)), Pn("u2#0", 9, look), Pn("u3#0", 8, far)], s, 1);
        Assert.Equal(1, o2.Who["u2#0"].Who); Assert.Single(reg2.ById[1].AnchorKeys); Assert.Equal(2, o2.Who["u3#0"].Who);
    }

    [Fact]
    public void Identities_whose_centres_are_alike_merge_into_the_older_number_and_nothing_is_deleted()
    {
        var reg = new PeoplePass.Registry(); var s = new PeoplePass.Settings();
        // 1 and 3 are one person seen from two sides (anchors 0.72 alike, each with members between them); 2 is someone else
        var a = V(0, 5, 0.3); var b = V(0, 5, 1.8); Assert.True(PeoplePass.Dot(a, b) < 0.75f);
        var people = new List<PeoplePass.Person> { Pn("a#0", 99, a), Pn("x#0", 98, V(1)), Pn("b#0", 97, b), Pn("a#1", 9, V(0, 5, 0.75)), Pn("b#1", 9, V(0, 5, 0.85)) };
        var o = PeoplePass.Attach(reg, people, s, 1);
        Assert.Equal(1, o.Who["a#0"].Who); Assert.Equal(2, o.Who["x#0"].Who); Assert.Equal(3, o.Who["b#0"].Who); Assert.Equal(1, o.Who["a#1"].Who); Assert.Equal(3, o.Who["b#1"].Who);
        var centres = PeoplePass.Centres(reg, people.Select(p => (o.Who[p.Key].Who, p.Vec)));
        var m = PeoplePass.Merge(reg, centres, null, s, 1);
        Assert.Equal((3, 1), (m.Single().From, m.Single().To)); Assert.Equal(1, reg.Resolve(3)); Assert.Equal(2, reg.Resolve(2)); Assert.Equal(3, reg.ById.Count); Assert.Single(reg.ById[3].AnchorKeys);
        // a later person who matches the merged identity's anchor gets the live number
        var later = PeoplePass.Attach(reg, [Pn("c#0", 5, b)], s, 1); Assert.Equal(1, later.Who["c#0"].Who);
    }

    internal static async Task PutActorIndex(FakeStore fs, int ver, params (string Id, string ETag, (string Key, int N, float[] Vec)[] Units)[] ups)
    {
        var rows = ups.SelectMany(u => u.Units).ToList(); var f16 = new byte[rows.Count * Dim * 2]; int r = 0; var uj = new JsonArray();
        foreach (var u in ups)
        {
            var units = new JsonArray();
            foreach (var x in u.Units) { for (int d = 0; d < Dim; d++) BitConverter.TryWriteBytes(f16.AsSpan((r * Dim + d) * 2, 2), (Half)x.Vec[d]); units.Add(new JsonObject { ["key"] = x.Key, ["actor"] = "A000001", ["prod"] = u.Id, ["n"] = x.N, ["row"] = r, ["rows"] = 1, ["r50"] = r }); r++; }
            uj.Add(new JsonObject { ["id"] = u.Id, ["etag"] = u.ETag, ["units"] = units, ["r50etag"] = u.ETag + "r", ["r50dim"] = Dim });
        }
        var dir = ActorsData.VersionDir(P, ver);
        await fs.PutAsync(dir + "uploads.json", Encoding.UTF8.GetBytes(uj.ToJsonString()), null, null, false, default); await fs.PutAsync(dir + "r50.f16", f16, null, null, false, default);
        await fs.PutAsync(ActorsData.HeadFile(P), Encoding.UTF8.GetBytes(new JsonObject { ["version"] = ver, ["dim"] = Dim }.ToJsonString()), null, null, false, default);
    }

    [Fact]
    public async Task The_build_reads_the_actor_index_keeps_the_numbers_on_the_next_build_and_leaves_AI_uploads_out()
    {
        var fs = new FakeStore(); var io = new ActorsIO(fs, P);
        var u1 = ("u1", "e1", new[] { ("u1#0", 80, V(0)), ("u1#1", 60, V(1)) }); var u2 = ("u2", "e2", new[] { ("u2#0", 70, V(0, 5, 0.3)), ("u2#1", 10, V(2)) });
        await PutActorIndex(fs, 1, u1, u2);
        var r1 = await PeopleIndex.BuildAsync(io, default, null, null, 1);
        Assert.False(r1.UpToDate); Assert.Equal((1, 2, 4, 3, 1), (r1.Version, r1.Uploads, r1.People, r1.Identities, r1.IdentitiesMulti));
        var (x1, _) = await PeopleIndex.LoadAsync(io, default);
        var who1 = x1!.Uploads.SelectMany(u => u.People).ToDictionary(p => p.Key, p => p.Who);
        Assert.Equal(who1["u1#0"], who1["u2#0"]); Assert.Equal(3, who1.Values.Distinct().Count()); Assert.Equal(1, x1.Source);
        // a scan finds both uploads of the shared person, labelled with one identity
        var hits = x1.Scan(V(0), 0.75, 10, 1); Assert.Equal(2, hits.Count); Assert.Single(hits.Select(h => x1.WhoOf(h.Upload, h.Person)).Distinct());
        // the actor index has not moved: nothing is written
        int blobs = fs.Blobs.Count; Assert.True((await PeopleIndex.BuildAsync(io, default, null, null, 1)).UpToDate); Assert.Equal(blobs, fs.Blobs.Count);
        // a third upload (the person of u1#1, and a new face): the old numbers stay, u2 is flagged AI and its people leave, its identity stays in the registry
        var u3 = ("u3", "e3", new[] { ("u3#0", 99, V(1, 6, 0.2)), ("u3#1", 5, V(3)) });
        await PutActorIndex(fs, 2, u1, u2, u3);
        var r2 = await PeopleIndex.BuildAsync(io, default, id => Task.FromResult(id == "u2"), null, 1);
        Assert.Equal((2, 2, 4, 1, 1), (r2.Version, r2.Uploads, r2.People, r2.CarriedUploads, r2.AiSkipped));
        var (x2, _) = await PeopleIndex.LoadAsync(io, default); var who2 = x2!.Uploads.SelectMany(u => u.People).ToDictionary(p => p.Key, p => p.Who);
        Assert.Equal(who1["u1#0"], who2["u1#0"]); Assert.Equal(who1["u1#1"], who2["u1#1"]); Assert.Equal(who1["u1#1"], who2["u3#0"]); Assert.Equal(4, who2["u3#1"]);
        Assert.Equal(4, x2.Reg.ById.Count); Assert.True(x2.Reg.ById.ContainsKey(who1["u2#1"]));
        // the actor index's own files were only read
        Assert.Equal(5, fs.Names("index/actors/").Count);
    }

    [Fact]
    public async Task Every_identity_has_a_row_written_when_it_is_made_or_merged_and_a_name_on_the_row_stays()
    {
        var fs = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(fs, t); var io = new ActorsIO(fs, P);
        var u1 = ("u1", "e1", new[] { ("u1#0", 80, V(0)), ("u1#1", 60, V(1)) }); var u2 = ("u2", "e2", new[] { ("u2#0", 70, V(0, 5, 0.3)), ("u2#1", 10, V(2)) });
        await PutActorIndex(fs, 1, u1, u2);
        await PeopleIndex.BuildAsync(io, default, null, null, 1);
        // three identities: three rows in one request, each with its merge and its anchor face (the vector, where it came from, how to read it); no counts
        Assert.Equal((3, 1), (t.Count, t.Batches)); Assert.Equal(["P000001", "P000002", "P000003"], t.Keys().Select(k => k.R)); Assert.All(t.Keys(), k => Assert.Equal("actor", k.P));
        var r1 = t.Props("actor", "P000001")!; Assert.Equal(["anchorFormat", "anchorKeys", "anchors", "mergedInto"], r1.Select(kv => kv.Key).Order()); Assert.Equal(("", "u1#0"), ((string)r1["mergedInto"]!, (string)r1["anchorKeys"]!));
        var ab = Convert.FromBase64String((string)r1["anchors"]!); Assert.Equal(Dim * 2, ab.Length); Assert.Equal(V(0), Enumerable.Range(0, Dim).Select(d => (float)BitConverter.ToHalf(ab, d * 2))); Assert.StartsWith("w600k_r50", (string)r1["anchorFormat"]!);
        // someone names identity 1 on its row (another step's write)
        await t.MergeAsync("actor", "P000001", new JsonObject { ["name"] = "Zhao Lusi" }, default);
        // the actor index has not moved: no table request
        int reqs = t.Requests; await PeopleIndex.BuildAsync(io, default, null, null, 1); Assert.Equal(reqs, t.Requests);
        // a third upload: one more person for the identity of u1#1 (its row is not written again) and a new identity (one row). The name stays
        var u3 = ("u3", "e3", new[] { ("u3#0", 99, V(1, 6, 0.2)), ("u3#1", 5, V(3)) });
        await PutActorIndex(fs, 2, u1, u2, u3); t.Log.Clear();
        await PeopleIndex.BuildAsync(io, default, null, null, 1);
        Assert.Equal(["P000004"], t.Log.Select(l => l.R)); Assert.Equal(4, t.Count);
        Assert.Equal(["anchorFormat", "anchorKeys", "anchors", "mergedInto", "name"], t.Props("actor", "P000001")!.Select(kv => kv.Key).Order()); Assert.Equal("Zhao Lusi", (string)t.Props("actor", "P000001")!["name"]!);
        // a merge rewrites the merged identity's row with the live identity it ends in (3 -> 2 -> 1), and only that row
        var reg = new PeoplePass.Registry(); reg.Add(); reg.Add(); reg.Add(); var before = PeopleRows.State(reg); reg.ById[3].Into = 2; reg.ById[2].Into = 1;
        Assert.Equal([("P000002", "P000001"), ("P000003", "P000001")], PeopleRows.Rows(before, reg).Select(r => (r.RowKey, (string)r.Props["mergedInto"]!)));
        // a second anchor rewrites its identity's row with both vectors
        before = PeopleRows.State(reg); reg.ById[1].AnchorKeys.AddRange(["a#0", "b#2"]); reg.ById[1].Anchors.AddRange([V(0), V(1)]); var ar = PeopleRows.Rows(before, reg).Single();
        Assert.Equal(("P000001", "a#0,b#2", 2 * Dim * 2), (ar.RowKey, (string)ar.Props["anchorKeys"]!, Convert.FromBase64String((string)ar.Props["anchors"]!).Length));
        // a label reads back; other spellings of an id do not
        Assert.True(PeopleIndex.TryLabel("P000004", out int n4) && n4 == 4); Assert.True(PeopleIndex.TryLabel("P4", out n4) && n4 == 4); Assert.False(PeopleIndex.TryLabel("A000004", out _)); Assert.False(PeopleIndex.TryLabel("P-4", out _));
    }
}
