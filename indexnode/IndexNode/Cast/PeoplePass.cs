using System.Numerics;
using System.Runtime.InteropServices;

namespace IndexNode;

/// <summary>
/// 0.13.145 the identity pass of the people index (owner, 2026-12-04: "some form of stable actor identity that wasn't just based on the scan ... represented by one or more vectors ...
/// once that's created it doesn't really get deleted. It can maybe be potentially merged in with another thing"). Pure: no store.
/// A person is one face group of one upload; its vector is the w600k_r50 centre of its faces, length 1. An identity is a number that never changes and one or more ANCHOR vectors.
///   attach: people are taken most-seen first. A person whose best anchor is <see cref="Settings.Same"/> or more alike takes that anchor's identity (by an anchor, never by another member:
///           an identity cannot drift along a chain of look-alikes). Otherwise the person starts a new identity and is its first anchor; a best anchor at
///           <see cref="Settings.Possible"/> or more is recorded as a possible match and nothing else.
///           An identity gains another anchor (up to <see cref="Settings.MaxAnchors"/>) for a clearly different look of the same person: attached under <see cref="Settings.AddBelow"/>,
///           still Same or more alike to the identity's first anchor, and seen in <see cref="Settings.AnchorFaces"/> faces or more.
///   merge:  two identities whose CENTRES (the mean of their people's vectors) are <see cref="Settings.MergeCentres"/> or more alike are one actor: the newer number becomes a redirect to
///           the older; its anchors stay and lead there. Nothing is ever deleted.
/// Measured 2026-12-05 on actor index v742 (94,248 people of 8,362 uploads, drama-index scripts/aidx_identity_*.py): the attach pass alone leaves 3.5% of the pairs at 0.75 or more in
/// two identities; with the merge at 0.80 the identities keep 98.0% of the old index's cross-production links, 98.7% of their links are also in the old index, and 52 of 9,473
/// identities with 3+ people hold a pair under 0.55 (the old index: 87 of 9,444). Merging at 0.75 keeps 99.6% and is as loose as the old index (100 such identities).
/// </summary>
public static class PeoplePass
{
    public sealed record Settings(double Same = 0.75, double Possible = 0.70, double AddBelow = 0.80, int MaxAnchors = 3, int AnchorFaces = 10, double MergeCentres = 0.80);

    public sealed class Identity
    {
        public int Id, Into;   // Into 0: live; otherwise the identity this one was merged into
        public List<string> AnchorKeys = []; public List<float[]> Anchors = []; public string Name = "";
    }

    /// <summary>Every identity ever made, by number. Numbers only grow.</summary>
    public sealed class Registry
    {
        public int Next = 1; public readonly Dictionary<int, Identity> ById = new();
        public Identity Add() { var i = new Identity { Id = Next++ }; ById[i.Id] = i; return i; }
        /// <summary>The live identity a number stands for today (itself, or what it was merged into).</summary>
        public int Resolve(int id) { for (int n = 0; n < 10000 && ById.TryGetValue(id, out var i) && i.Into != 0; n++) id = i.Into; return id; }
        public IEnumerable<Identity> InOrder => ById.Values.OrderBy(i => i.Id);
    }

    public sealed record Person(string Key, int N, float[] Vec);

    public sealed class Outcome
    {
        public Dictionary<string, (int Who, float Sim)> Who = new(StringComparer.Ordinal); public List<(int A, int B, float Cos)> Possible = [];
        public int Created, Attached, AnchorsAdded; public HashSet<int> Touched = [];
    }

    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = Math.Min(a.Length, b.Length), w = Vector<float>.Count, i = 0; var acc = Vector<float>.Zero;
        var va = MemoryMarshal.Cast<float, Vector<float>>(a[..(n - n % w)]); var vb = MemoryMarshal.Cast<float, Vector<float>>(b[..(n - n % w)]);
        for (int k = 0; k < va.Length; k++) acc += va[k] * vb[k];
        float s = Vector.Sum(acc); for (i = n - n % w; i < n; i++) s += a[i] * b[i]; return s;
    }

    public static float[] Unit(ReadOnlySpan<float> v) { double s = 0; foreach (var x in v) s += (double)x * x; s = Math.Sqrt(s); var o = new float[v.Length]; if (s > 0) for (int i = 0; i < o.Length; i++) o[i] = (float)(v[i] / s); return o; }

    /// <summary>Gives each of <paramref name="people"/> an identity (see the class summary). The result depends only on the registry and the people, not on their order or the thread count.</summary>
    public static Outcome Attach(Registry reg, IReadOnlyList<Person> people, Settings s, int threads = 0)
    {
        var o = new Outcome(); if (people.Count == 0) return o;
        int dim = people[0].Vec.Length; var po = new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Environment.ProcessorCount };
        // every anchor in one block (slot -> the identity that owns it; an anchor of a merged identity leads to what it was merged into)
        int na = 0, cap = Math.Max(1024, reg.ById.Values.Sum(i => i.Anchors.Count) * 2); var an = new float[(long)cap * dim]; var owner = new int[cap];
        void Push(float[] v, int id) { if (na == cap) { cap *= 2; Array.Resize(ref an, checked(cap * dim)); Array.Resize(ref owner, cap); } v.AsSpan(0, dim).CopyTo(an.AsSpan(na * dim, dim)); owner[na++] = id; }
        foreach (var i in reg.InOrder) foreach (var v in i.Anchors) Push(v, i.Id);
        var order = Enumerable.Range(0, people.Count).OrderByDescending(i => people[i].N).ThenBy(i => people[i].Key, StringComparer.Ordinal).ToArray();
        const int B = 1024; var best = new float[B]; var slot = new int[B];
        for (int s0 = 0; s0 < order.Length; s0 += B)
        {
            int n = Math.Min(B, order.Length - s0), na0 = na, at = s0; var block = an;
            Parallel.For(0, n, po, k =>
            {
                var v = people[order[at + k]].Vec.AsSpan(0, dim); float b = -2; int bs = -1;
                for (int a = 0; a < na0; a++) { float c = Dot(v, block.AsSpan(a * dim, dim)); if (c > b) { b = c; bs = a; } }
                best[k] = b; slot[k] = bs;
            });
            for (int k = 0; k < n; k++)
            {
                var p = people[order[s0 + k]]; float b = best[k]; int bs = slot[k];
                for (int a = na0; a < na; a++) { float c = Dot(p.Vec, an.AsSpan(a * dim, dim)); if (c > b) { b = c; bs = a; } }   // the anchors this batch added
                if (b >= s.Same)
                {
                    var g = reg.ById[reg.Resolve(owner[bs])]; o.Who[p.Key] = (g.Id, b); o.Attached++; o.Touched.Add(g.Id);
                    if (g.Anchors.Count < s.MaxAnchors && b < s.AddBelow && p.N >= s.AnchorFaces && Dot(p.Vec, g.Anchors[0]) >= s.Same) { g.Anchors.Add(p.Vec); g.AnchorKeys.Add(p.Key); Push(p.Vec, g.Id); o.AnchorsAdded++; }
                    continue;
                }
                var ni = reg.Add(); ni.Anchors.Add(p.Vec); ni.AnchorKeys.Add(p.Key); Push(p.Vec, ni.Id); o.Who[p.Key] = (ni.Id, 1f); o.Created++; o.Touched.Add(ni.Id);
                if (b >= s.Possible && bs >= 0) o.Possible.Add((ni.Id, reg.Resolve(owner[bs]), b));
            }
        }
        return o;
    }

    /// <summary>The centre of each live identity: the mean of its people's vectors, length 1. <paramref name="people"/>: (identity, vector) of every person of the index.</summary>
    public static Dictionary<int, float[]> Centres(Registry reg, IEnumerable<(int Who, float[] Vec)> people)
    {
        var sum = new Dictionary<int, float[]>();
        foreach (var (who, v) in people) { int g = reg.Resolve(who); if (!sum.TryGetValue(g, out var c)) sum[g] = c = new float[v.Length]; for (int d = 0; d < c.Length; d++) c[d] += v[d]; }
        foreach (var g in sum.Keys.ToList()) sum[g] = Unit(sum[g]);
        return sum;
    }

    /// <summary>Merges the identities whose centres are <see cref="Settings.MergeCentres"/> or more alike (one round; the older number stays). <paramref name="touched"/>: only pairs with
    /// one of these identities are looked at (what a build changed); null: every pair. Returns (from, to, cosine) for each identity that became a redirect.</summary>
    public static List<(int From, int To, float Cos)> Merge(Registry reg, Dictionary<int, float[]> centres, IReadOnlyCollection<int>? touched, Settings s, int threads = 0)
    {
        var ids = centres.Keys.OrderBy(x => x).ToArray(); if (ids.Length < 2) return [];
        int dim = centres[ids[0]].Length; var flat = new float[(long)ids.Length * dim]; for (int i = 0; i < ids.Length; i++) centres[ids[i]].AsSpan(0, dim).CopyTo(flat.AsSpan(i * dim, dim));
        var at = new Dictionary<int, int>(); for (int i = 0; i < ids.Length; i++) at[ids[i]] = i;
        var from = touched == null ? Enumerable.Range(0, ids.Length).ToArray() : touched.Select(reg.Resolve).Distinct().Where(at.ContainsKey).Select(g => at[g]).OrderBy(x => x).ToArray();
        var isFrom = new bool[ids.Length]; foreach (var i in from) isFrom[i] = true;
        var found = new List<(int I, int J, float Cos)>[from.Length];
        Parallel.For(0, from.Length, new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Environment.ProcessorCount }, f =>
        {
            int i = from[f]; var v = flat.AsSpan(i * dim, dim); List<(int, int, float)>? l = null;
            for (int j = 0; j < ids.Length; j++)
            {
                if (j == i || (isFrom[j] && j < i)) continue;   // a pair of two touched identities is looked at once
                float c = Dot(v, flat.AsSpan(j * dim, dim)); if (c >= s.MergeCentres) (l ??= []).Add((Math.Min(i, j), Math.Max(i, j), c));
            }
            found[f] = l ?? [];
        });
        var parent = Enumerable.Range(0, ids.Length).ToArray(); int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        var res = new List<(int, int, float)>();
        foreach (var (i, j, c) in found.SelectMany(x => x).OrderBy(x => x.I).ThenBy(x => x.J))
        {
            int ri = Find(i), rj = Find(j); if (ri == rj) continue;
            int keep = Math.Min(ri, rj), go = Math.Max(ri, rj); parent[go] = keep; reg.ById[ids[go]].Into = ids[keep]; res.Add((ids[go], ids[keep], c));   // ids are in number order: the smaller index is the older identity
        }
        foreach (var i in reg.ById.Values) if (i.Into != 0) i.Into = reg.Resolve(i.Into);   // redirects point straight at the live identity
        return res;
    }
}
