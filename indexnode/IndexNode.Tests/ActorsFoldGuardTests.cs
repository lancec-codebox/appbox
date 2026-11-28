using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.100 (owner, 2026-11-28: actor 906 held two people, joined through one unit that mixed both): the fold keeps two people apart.</summary>
public class ActorsFoldGuardTests
{
    static readonly Paths P = new("index/");

    /// <summary>A length-1 vector near axis <paramref name="axis"/>, leaning <paramref name="lean"/> towards axis <paramref name="to"/>, with a little per-unit variation.</summary>
    static float[] V(int axis, int seed, int to = -1, double lean = 0)
    {
        var v = new float[16]; v[axis] = 1; if (to >= 0) v[to] = (float)lean; v[8 + seed % 8] = 0.15f;
        double s = Math.Sqrt(v.Sum(x => (double)x * x)); return v.Select(x => (float)(x / s)).ToArray();
    }

    static Dictionary<string, HashSet<string>> Adj(IEnumerable<(string, string)> edges)
    {
        var adj = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (a, b) in edges) { (adj.TryGetValue(a, out var sa) ? sa : adj[a] = new(StringComparer.Ordinal)).Add(b); (adj.TryGetValue(b, out var sb) ? sb : adj[b] = new(StringComparer.Ordinal)).Add(a); }
        return adj;
    }

    /// <summary>Person A in a1..a4, person B in b1..b4, and m: one unit holding both (its vector is the blend), linked to every unit of both.</summary>
    static (List<string> Keys, List<(string, string)> Edges, Dictionary<string, float[]> R50) TwoPeopleAndABridge()
    {
        var r = new Dictionary<string, float[]>(StringComparer.Ordinal); var e = new List<(string, string)>();
        for (int i = 1; i <= 4; i++) { r[$"a{i}"] = V(0, i); r[$"b{i}"] = V(1, i); if (i > 1) { e.Add(($"a{i}", "a1")); e.Add(($"b{i}", "b1")); } }
        r["m"] = V(0, 0, 1, 1.0); for (int i = 1; i <= 4; i++) { e.Add(("m", $"a{i}")); e.Add(("m", $"b{i}")); }
        return (r.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), e, r);
    }

    [Fact]
    public void Two_people_joined_through_a_unit_that_mixes_both_are_kept_apart_and_the_mixed_unit_stands_alone()
    {
        var (keys, edges, r50) = TwoPeopleAndABridge(); var mixed = new List<string>();
        var parts = ActorsIndex.SplitByR50(keys, k => r50.GetValueOrDefault(k), Adj(edges), 0.64, mixed);
        Assert.Equal(["m"], mixed);
        Assert.Equal(["a1 a2 a3 a4", "b1 b2 b3 b4", "m"], parts.Select(p => string.Join(' ', p)).ToArray());
    }

    [Fact]
    public void One_person_stays_one_actor_and_a_unit_without_r50_goes_with_the_units_it_links_to()
    {
        var r50 = Enumerable.Range(1, 6).ToDictionary(i => $"a{i}", i => V(0, i, 1, 0.1 * i)); var keys = r50.Keys.Append("x").OrderBy(k => k, StringComparer.Ordinal).ToList();
        var edges = Enumerable.Range(2, 5).Select(i => ($"a{i}", "a1")).Append(("x", "a3")).ToList(); var mixed = new List<string>();
        var parts = ActorsIndex.SplitByR50(keys, k => r50.GetValueOrDefault(k), Adj(edges), 0.64, mixed);
        Assert.Single(parts); Assert.Equal(7, parts[0].Count); Assert.Empty(mixed);
        // two people, and a unit with no r50 linked only into the second: it goes there
        var (k2, e2, r2) = TwoPeopleAndABridge(); r2.Remove("m"); e2 = e2.Where(e => e.Item1 != "m").Append(("a1", "b1")).Append(("y", "b2")).Append(("y", "b3")).ToList(); k2 = k2.Where(k => k != "m").Append("y").ToList();
        var p2 = ActorsIndex.SplitByR50(k2, k => r2.GetValueOrDefault(k), Adj(e2), 0.64, mixed);
        Assert.Equal(["a1 a2 a3 a4", "b1 b2 b3 b4 y"], p2.Select(p => string.Join(' ', p)).ToArray()); Assert.Empty(mixed);
    }

    [Fact]
    public async Task The_fold_gives_the_old_id_to_the_larger_side_and_new_ids_to_the_rest_and_stays_put_on_the_next_build()
    {
        var fs = new FakeStore(); var io = new ActorsIO(fs, P); var (keys, edges, r50) = TwoPeopleAndABridge();
        // before the bridge: A was A000001, B (one unit more here) A000002; the bad merge made everything A000001
        keys.Add("b5"); r50["b5"] = V(1, 5); edges.Add(("b5", "b1")); keys.Sort(StringComparer.Ordinal);
        var st = new ActorState { Next = 3 }; st.Merge("A000002", "A000001", "m", "2026-11-28T22:52:40Z"); await ActorsData.SaveStateAsync(io, st, null, default);
        var prev = keys.ToDictionary(k => k, _ => "A000001", StringComparer.Ordinal);
        // without the guard: one actor
        var plain = await ActorsIndex.FoldActorsAsync(io, keys, edges, prev, default);
        Assert.Single(plain.Values.Distinct());
        var note = new ActorsIndex.FoldNote();
        var got = await ActorsIndex.FoldActorsAsync(io, keys, edges, prev, default, k => r50.GetValueOrDefault(k), 0.64, note);
        Assert.Equal("A000001", got["b1"]); Assert.All(Enumerable.Range(1, 5), i => Assert.Equal("A000001", got[$"b{i}"]));   // the larger side keeps the id
        var a = got["a1"]; Assert.NotEqual("A000001", a); Assert.All(Enumerable.Range(1, 4), i => Assert.Equal(a, got[$"a{i}"]));
        Assert.NotEqual(a, got["m"]); Assert.NotEqual("A000001", got["m"]);
        Assert.Equal((1, 3, "m"), (note.Split, note.Parts, string.Join(',', note.Mixed))); Assert.Single(note.Lines);
        // the next build starts from these ids: nothing moves, nothing new is handed out
        var next = (await ActorsData.LoadStateAsync(io, default)).State.Next;
        var again = await ActorsIndex.FoldActorsAsync(io, keys, edges, got, default, k => r50.GetValueOrDefault(k), 0.64, new ActorsIndex.FoldNote());
        Assert.Equal(got, again); Assert.Equal(next, (await ActorsData.LoadStateAsync(io, default)).State.Next);
    }

    [Fact]
    public async Task A_real_merge_still_merges_and_records_the_redirect()
    {
        var fs = new FakeStore(); var io = new ActorsIO(fs, P);
        var r50 = Enumerable.Range(1, 4).ToDictionary(i => $"a{i}", i => V(0, i)); var keys = r50.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        await ActorsData.SaveStateAsync(io, new ActorState { Next = 3 }, null, default);
        var prev = new Dictionary<string, string> { ["a1"] = "A000001", ["a2"] = "A000001", ["a3"] = "A000002" };   // a4 is new and links both
        var got = await ActorsIndex.FoldActorsAsync(io, keys, [("a2", "a1"), ("a4", "a1"), ("a4", "a3")], prev, default, k => r50.GetValueOrDefault(k), 0.64, new ActorsIndex.FoldNote());
        Assert.All(keys, k => Assert.Equal("A000001", got[k]));
        var st = (await ActorsData.LoadStateAsync(io, default)).State; Assert.Equal("A000001", st.Resolve("A000002")); Assert.Equal("a4", st.Redirects["A000002"].By);
    }
}
