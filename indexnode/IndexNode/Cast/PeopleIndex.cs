using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.145 the people index, index/people/vN/ (head.json moves with If-Match): the new actor index (owner, 2026-12-04), built BESIDE the actor index (index/actors/), which stays as
/// it is and stays online until the service and the nodes are switched over.
///   people.json      [{id, src, prod, people:[{key, n, row, who, sim}]}]   every person (face group) of every upload: its row in r50.f16, its identity, how alike it was to the anchor it attached by
///   r50.f16          one float16 row per person: the w600k_r50 centre of its faces, length 1. A lookup scans these rows; the identity is a label on each hit.
///   identities.json  {next, identities:[{id, into, name, anchors:[person key...], row}]}   every identity ever made (into: the identity it was merged into; 0 = live); row: its first row in anchors.f16
///   anchors.f16      the anchor vectors (kept apart from r50.f16: an identity outlives the upload its anchor came from)
///   possible.json    [[a, b, cos]]   identities that were 0.70 to under 0.75 alike when the newer one was made: possible matches, not linked
/// The people and their vectors come from the actor index's own files (uploads.json and r50.f16 of its head): no face is embedded here. An upload whose unit file and r50 file are
/// unchanged since the last build keeps its people's identities; only new or changed uploads go through <see cref="PeoplePass.Attach"/>, so an identity number never moves.
/// </summary>
public sealed class PeopleIndex
{
    public sealed record Person(string Key, int N, int Row, int Who, float Sim);
    public int Version, Dim, Source; public string Dir = ""; public List<(string Id, string Src, string Prod, List<Person> People)> Uploads = [];
    public byte[]? Vec; public PeoplePass.Registry Reg = new(); public List<(int A, int B, float Cos)> Possible = [];
    public int Count => Uploads.Sum(u => u.People.Count);

    /// <summary>An identity as the service and the table name it: P and six digits (P004612).</summary>
    public static string Label(int id) => $"P{id:D6}";
    public static bool TryLabel(string s, out int id) { id = 0; return s.Length > 1 && s[0] == 'P' && int.TryParse(s.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id) && id > 0; }
    public static string HeadFile(Paths p) => $"{p.Prefix}people/head.json";
    public static string VersionDir(Paths p, int v) => $"{p.Prefix}people/v{v}/";

    /// <summary>One float16 row as floats of length 1.</summary>
    public static float[] Row(byte[] f16, int row, int dim) { var v = new float[dim]; for (int d = 0; d < dim; d++) v[d] = (float)BitConverter.ToHalf(f16, (row * dim + d) * 2); return PeoplePass.Unit(v); }
    static void Put(byte[] f16, int row, float[] v) { for (int d = 0; d < v.Length; d++) BitConverter.TryWriteBytes(f16.AsSpan((row * v.Length + d) * 2, 2), (Half)v[d]); }
    static JsonNode J(byte[] b, string what) => JsonNode.Parse(Encoding.UTF8.GetString(b)) ?? throw new InvalidDataException(what + ": empty");
    static byte[] B(JsonNode n) => Encoding.UTF8.GetBytes(n.ToJsonString());

    public static async Task<(PeopleIndex? Idx, string? HeadETag)> LoadAsync(ActorsIO io, CancellationToken ct, bool vec = true, bool anchors = true)
    {
        var paths = io.Paths; var hc = await io.GetAsync(HeadFile(paths), ct); if (hc == null) return (null, null);
        var h = J(hc.Data, "people/head.json") as JsonObject ?? throw new InvalidDataException("people/head.json: not an object");
        int v = (int?)h["version"] ?? 0; var dir = VersionDir(paths, v); var x = new PeopleIndex { Version = v, Dim = (int?)h["dim"] ?? 512, Source = (int?)h["source"] ?? 0, Dir = dir };
        async Task<byte[]> Need(string name) => (await io.GetAsync(dir + name, ct) ?? throw new FileNotFoundException(dir + name)).Data;
        foreach (var o in (J(await Need("people.json"), "people.json") as JsonArray ?? []).OfType<JsonObject>())
            x.Uploads.Add(((string)o["id"]!, (string?)o["src"] ?? "", (string?)o["prod"] ?? "", (o["people"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new Person((string)p["key"]!, (int?)p["n"] ?? 0, (int?)p["row"] ?? 0, (int?)p["who"] ?? 0, (float?)p["sim"] ?? 0)).ToList()));
        var ij = J(await Need("identities.json"), "identities.json") as JsonObject ?? throw new InvalidDataException("people identities.json: not an object");
        var ab = anchors ? await Need("anchors.f16") : null; x.Reg.Next = (int?)ij["next"] ?? 1;
        foreach (var o in (ij["identities"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var i = new PeoplePass.Identity { Id = (int)o["id"]!, Into = (int?)o["into"] ?? 0, Name = (string?)o["name"] ?? "", AnchorKeys = (o["anchors"] as JsonArray ?? []).Select(k => (string)k!).ToList() };
            int row = (int?)o["row"] ?? 0; if (ab != null) { if ((long)(row + i.AnchorKeys.Count) * x.Dim * 2 > ab.Length) throw new InvalidDataException("people index: anchors.f16 does not match identities.json"); for (int k = 0; k < i.AnchorKeys.Count; k++) i.Anchors.Add(Row(ab, row + k, x.Dim)); }
            x.Reg.ById[i.Id] = i;
        }
        if (await io.GetAsync(dir + "possible.json", ct) is { } pj) x.Possible = (J(pj.Data, "possible.json") as JsonArray ?? []).OfType<JsonArray>().Select(p => ((int)p[0]!, (int)p[1]!, (float)p[2]!)).ToList();
        if (vec) { x.Vec = await Need("r50.f16"); if (x.Vec.Length != (long)x.Count * x.Dim * 2) throw new InvalidDataException("people index: r50.f16 does not match people.json"); }
        return (x, hc.ETag);
    }

    // ---- lookup: a scan over every person's vector
    float[]? flat; (int Upload, int Person)[]? rowOf;
    /// <summary>Every person at <paramref name="min"/> or more alike to <paramref name="v"/> (length 1), best first, at most <paramref name="keep"/>. Needs the vectors (<see cref="Vec"/>).</summary>
    public List<(int Upload, int Person, float Cos)> Scan(float[] v, double min, int keep, int threads = 0)
    {
        if (Vec == null) throw new InvalidOperationException("the people index was loaded without its vectors");
        if (flat == null || rowOf == null)
        {
            int n = Count; var f = new float[(long)n * Dim]; var of = new (int, int)[n];
            for (int u = 0; u < Uploads.Count; u++) for (int k = 0; k < Uploads[u].People.Count; k++) { int r = Uploads[u].People[k].Row; of[r] = (u, k); for (int d = 0; d < Dim; d++) f[r * Dim + d] = (float)BitConverter.ToHalf(Vec, (r * Dim + d) * 2); }
            flat = f; rowOf = of;
        }
        var cos = new float[rowOf.Length]; var fl = flat; int dim = Dim;
        Parallel.For(0, cos.Length, new ParallelOptions { MaxDegreeOfParallelism = threads > 0 ? threads : Environment.ProcessorCount }, r => cos[r] = PeoplePass.Dot(v, fl.AsSpan(r * dim, dim)));
        return Enumerable.Range(0, cos.Length).Where(r => cos[r] >= min).OrderByDescending(r => cos[r]).Take(keep).Select(r => (rowOf[r].Upload, rowOf[r].Person, cos[r])).ToList();
    }
    /// <summary>The live identity of a person as the index has it.</summary>
    public int WhoOf(int upload, int person) => Reg.Resolve(Uploads[upload].People[person].Who);

    public sealed record BuildReport(bool UpToDate, int Version, string Note)
    {
        public int Uploads { get; init; } public int People { get; init; } public int Identities { get; init; } public int IdentitiesMulti { get; init; } public int Anchors { get; init; } public int Created { get; init; } public int Attached { get; init; }
        public int CarriedUploads { get; init; } public int Merged { get; init; } public int Possible { get; init; } public int AiSkipped { get; init; } public int NoVector { get; init; } public double PassSeconds { get; init; }
    }

    /// <summary>Builds the next version from the actor index's head. <paramref name="again"/>: build even when that head has not moved since the last build (a changed AI verdict drops an
    /// upload's people). <paramref name="scratch"/>: the last build's identities are not used: every person is attached anew and the numbers start again at 1 (a new generation of the index).
    /// Dry run: nothing written.</summary>
    public static async Task<BuildReport> BuildAsync(ActorsIO io, CancellationToken ct, Func<string, Task<bool>>? isAi = null, PeoplePass.Settings? set = null, int threads = 0, int keep = 2, bool again = false, bool scratch = false)
    {
        var paths = io.Paths; var s = set ?? new();
        var (src, _) = await ActorsIndex.LoadAsync(io, ct, withVec: false, links: false, codes: false);
        if (src == null) return new BuildReport(true, 0, "there is no actor index to build from");
        var (prev, headEtag) = await LoadAsync(io, ct, vec: false);
        if (!again && !scratch && prev != null && prev.Source == src.Version) return new BuildReport(true, prev.Version, $"up to date (v{prev.Version}, from actor index v{src.Version})") { Uploads = prev.Uploads.Count, People = prev.Count };
        int dim = src.R50Dim; if (dim <= 0) return new BuildReport(true, prev?.Version ?? 0, $"actor index v{src.Version} has no r50 rows: nothing to build from");
        var r50 = (await io.GetAsync(src.Dir + "r50.f16", ct) ?? throw new FileNotFoundException(src.Dir + "r50.f16")).Data;
        var rowsBefore = scratch || prev == null ? null : PeopleRows.State(prev.Reg);   // before this build changes the registry
        var reg = scratch || prev == null ? new PeoplePass.Registry() : prev.Reg; var old = scratch || prev == null ? [] : prev.Uploads.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var ups = new List<(string Id, string Src, string Prod, List<Person> People)>(); var fresh = new List<PeoplePass.Person>(); var vecs = new List<float[]>(); int carried = 0, ai = 0, noVec = 0;
        foreach (var u in src.Uploads.OrderBy(u => u.Id, StringComparer.Ordinal))
        {
            var units = u.Units.Where(x => x.R50 >= 0 && (long)(x.R50 + 1) * dim * 2 <= r50.Length).ToList(); noVec += u.Units.Count - units.Count; if (units.Count == 0) continue;
            if (isAi != null && await isAi(u.Id)) { ai++; continue; }
            string tag = u.ETag + "|" + (src.R50ETags.GetValueOrDefault(u.Id) ?? ""); string prod = units[0].Prod is { Length: > 0 } pr ? pr : u.Id; var people = new List<Person>();
            bool carry = u.ETag.Length > 0 && old.TryGetValue(u.Id, out var o) && o.Src == tag && o.People.Count == units.Count && o.People.Zip(units).All(z => z.First.Key == z.Second.Key && reg.ById.ContainsKey(z.First.Who));
            for (int k = 0; k < units.Count; k++)
            {
                var x = units[k]; var v = Row(r50, x.R50, dim); int row = vecs.Count; vecs.Add(v);
                if (carry) { var op = old[u.Id].People[k]; people.Add(new Person(x.Key, x.N, row, op.Who, op.Sim)); }
                else { people.Add(new Person(x.Key, x.N, row, 0, 0)); fresh.Add(new PeoplePass.Person(x.Key, x.N, v)); }
            }
            ups.Add((u.Id, tag, prod, people)); if (carry) carried++;
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outc = PeoplePass.Attach(reg, fresh, s, threads);
        ups = ups.Select(u => (u.Id, u.Src, u.Prod, u.People.Select(p => p.Who != 0 ? p : p with { Who = outc.Who[p.Key].Who, Sim = outc.Who[p.Key].Sim }).ToList())).ToList();
        var centres = PeoplePass.Centres(reg, ups.SelectMany(u => u.People.Select(p => (p.Who, vecs[p.Row]))));
        var merges = PeoplePass.Merge(reg, centres, prev == null || scratch ? null : outc.Touched, s, threads);
        ups = ups.Select(u => (u.Id, u.Src, u.Prod, u.People.Select(p => p with { Who = reg.Resolve(p.Who) }).ToList())).ToList();
        double passSec = sw.Elapsed.TotalSeconds;
        var possible = (scratch || prev == null ? [] : prev.Possible).Concat(outc.Possible).Select(p => (A: reg.Resolve(p.A), B: reg.Resolve(p.B), p.Cos)).Where(p => p.A != p.B)
            .GroupBy(p => (Math.Min(p.A, p.B), Math.Max(p.A, p.B))).Select(g => (g.Key.Item1, g.Key.Item2, g.Max(p => p.Cos))).OrderBy(p => p.Item1).ThenBy(p => p.Item2).ToList();
        int ver = (prev?.Version ?? 0) + 1, nPeople = vecs.Count, nAnch = reg.ById.Values.Sum(i => i.AnchorKeys.Count);
        var prodsOf = new Dictionary<int, HashSet<string>>(); foreach (var u in ups) foreach (var p in u.People) (prodsOf.TryGetValue(p.Who, out var hs) ? hs : prodsOf[p.Who] = new(StringComparer.Ordinal)).Add(u.Prod);
        int live = prodsOf.Count, multi = prodsOf.Values.Count(h => h.Count > 1);
        var rep = new BuildReport(false, ver, $"v{ver} (from actor index v{src.Version}): {ups.Count} uploads, {nPeople} people, {live} identities ({multi} in 2+ productions), {nAnch} anchors; " +
            $"{carried} uploads carried forward, {fresh.Count} people attached anew ({outc.Created} new identities, {outc.Attached} joined one, {outc.AnchorsAdded} anchors added), {merges.Count} identities merged, {possible.Count} possible matches; " +
            $"{ai} AI uploads left out, {noVec} units without an r50 vector left out; pass {passSec:0.0}s")
        { Uploads = ups.Count, People = nPeople, Identities = live, IdentitiesMulti = multi, Anchors = nAnch, Created = outc.Created, Attached = outc.Attached, CarriedUploads = carried, Merged = merges.Count, Possible = possible.Count, AiSkipped = ai, NoVector = noVec, PassSeconds = passSec };
        if (io.Dry) return rep with { Note = "would write " + rep.Note };
        var dir = VersionDir(paths, ver);
        var vb = new byte[(long)nPeople * dim * 2]; for (int r = 0; r < nPeople; r++) Put(vb, r, vecs[r]);
        var ab = new byte[(long)nAnch * dim * 2]; int arow = 0; var idj = new JsonArray();
        foreach (var i in reg.InOrder)
        {
            idj.Add(new JsonObject { ["id"] = i.Id, ["into"] = i.Into, ["name"] = i.Name, ["anchors"] = new JsonArray(i.AnchorKeys.Select(k => (JsonNode)JsonValue.Create(k)).ToArray()), ["row"] = arow });
            foreach (var v in i.Anchors) Put(ab, arow++, v);
        }
        var pj = new JsonArray(ups.Select(u => (JsonNode)new JsonObject { ["id"] = u.Id, ["src"] = u.Src, ["prod"] = u.Prod, ["people"] = new JsonArray(u.People.Select(p => (JsonNode)new JsonObject { ["key"] = p.Key, ["n"] = p.N, ["row"] = p.Row, ["who"] = p.Who, ["sim"] = Math.Round(p.Sim, 4) }).ToArray()) }).ToArray());
        await io.PutAsync(dir + "people.json", B(pj), null, false, false, ct); await io.PutAsync(dir + "r50.f16", vb, null, false, false, ct);
        await io.PutAsync(dir + "identities.json", B(new JsonObject { ["next"] = reg.Next, ["identities"] = idj }), null, false, false, ct); await io.PutAsync(dir + "anchors.f16", ab, null, false, false, ct);
        await io.PutAsync(dir + "possible.json", B(new JsonArray(possible.Select(p => (JsonNode)new JsonArray(p.Item1, p.Item2, Math.Round(p.Item3, 4))).ToArray())), null, false, false, ct);
        var hb = B(new JsonObject { ["version"] = ver, ["dim"] = dim, ["source"] = src.Version, ["uploads"] = ups.Count, ["people"] = nPeople, ["identities"] = live, ["identitiesMulti"] = multi, ["anchors"] = nAnch, ["same"] = s.Same, ["mergeCentres"] = s.MergeCentres, ["builtAt"] = Protocol.NowUtc() });
        if (!await io.PutAsync(HeadFile(paths), hb, headEtag, headEtag == null, false, ct)) throw new IOException("people/head.json moved while this build ran (another build won); nothing is lost, run again");
        for (int o2 = ver - keep; o2 >= 1; o2--) { var names = (await io.ListAsync(VersionDir(paths, o2), ct)).Select(e => e.Name).ToList(); if (names.Count == 0) break; foreach (var n in names) await io.DeleteAsync(n, ct); }
        // 0.13.146: every identity has a row in the media table (after head.json moved: the index is the source). Only the identities made, merged or given an anchor in this build; a table fault is logged and never fails the build (`actors people --rows` rewrites them all).
        if (io.Writes && MediaTables.For(io.Store) is { } table)
            try { var rows = PeopleRows.Rows(rowsBefore, reg); int reqs = await PeopleRows.WriteAsync(table, rows, ct); rep = rep with { Note = rep.Note + $"; {rows.Count} identity rows written ({reqs} table requests)" }; }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log.Info($"people-index: the identity rows were not written ({e.Message}); 'indexnode actors people --rows' rewrites them"); }
        return rep;
    }
}

/// <summary>
/// 0.13.146 (owner, 2026-12-05: "creating table entries for all the actor identities"): one row per identity of the people index in the media table (PartitionKey "actor", RowKey P and six
/// digits, e.g. P004612). The row is where an identity's display name and name votes live (written by other steps; nothing here touches them: every write is an Insert Or Merge).
/// 0.13.147 (owner, 2026-12-05): this step writes one property, `mergedInto`: the live identity this one was merged into (empty when live). No counts: they change with every build, the
/// index has them, and nothing uses them from the table ("leave it out for now until we find a use for it"). So a row is written when its identity is made and when it merges, never otherwise.
/// 0.13.148 (owner, 2026-12-05: without the face the entry "doesn't really map to anything"): the row also carries the identity itself, its anchor faces. `anchors`: the anchor vectors
/// (w600k_r50, length 1), each as float16 little-endian, one after the other, in base64 (one anchor of 512 numbers is 1,024 bytes; at most three). `anchorKeys`: the person each anchor
/// came from (`<upload id>#<unit>`, comma-separated, same order). `anchorFormat` says how to read `anchors`. A row is written again when an anchor is added.
/// The partition is the old actors' own ("actor": a row there is an actor under the id the service answers with); the two kinds are told apart by the key (A... the old index's actors, P... identities). The old rows are not touched.
/// </summary>
public static class PeopleRows
{
    public const string Partition = ActorRows.Partition;

    /// <summary>What a row says of its identity: the live identity it was merged into (0 when it is live itself) and its anchors' keys.</summary>
    public sealed record Stat(int Into, string AnchorKeys);
    public static Dictionary<int, Stat> State(PeoplePass.Registry reg) => reg.ById.Values.ToDictionary(i => i.Id, i => new Stat(i.Into == 0 ? 0 : reg.Resolve(i.Id), string.Join(",", i.AnchorKeys)));
    public static string AnchorFormat(int dim) => $"w600k_r50, length 1; {dim} x float16 little-endian per anchor, anchors one after the other; base64";
    /// <summary>The anchors as the row holds them: float16 little-endian, one anchor after the other, base64. The same numbers as anchors.f16.</summary>
    public static string AnchorsBase64(IReadOnlyList<float[]> anchors)
    {
        int dim = anchors.Count == 0 ? 0 : anchors[0].Length; var b = new byte[anchors.Count * dim * 2];
        for (int k = 0; k < anchors.Count; k++) for (int d = 0; d < dim; d++) BitConverter.TryWriteBytes(b.AsSpan((k * dim + d) * 2, 2), (Half)anchors[k][d]);
        return Convert.ToBase64String(b);
    }

    /// <summary>The rows to write: every identity that is new, or whose merge or anchors differ from <paramref name="before"/> (all of them when it is null). The registry must hold the anchor vectors.</summary>
    public static List<(string RowKey, JsonObject Props)> Rows(Dictionary<int, Stat>? before, PeoplePass.Registry reg)
    {
        var rows = new List<(string RowKey, JsonObject Props)>();
        foreach (var kv in State(reg).OrderBy(kv => kv.Key))
        {
            if (before != null && before.TryGetValue(kv.Key, out var b) && b == kv.Value) continue;
            var i = reg.ById[kv.Key]; if (i.Anchors.Count != i.AnchorKeys.Count) throw new InvalidOperationException($"identity {kv.Key}: {i.AnchorKeys.Count} anchor keys but {i.Anchors.Count} anchor vectors (the index was loaded without its anchors)");
            rows.Add((PeopleIndex.Label(kv.Key), new JsonObject { ["mergedInto"] = kv.Value.Into == 0 ? "" : PeopleIndex.Label(kv.Value.Into), ["anchorKeys"] = kv.Value.AnchorKeys, ["anchors"] = AnchorsBase64(i.Anchors), ["anchorFormat"] = AnchorFormat(i.Anchors.Count == 0 ? 0 : i.Anchors[0].Length) }));
        }
        return rows;
    }

    /// <summary>Writes the rows in batches of 100 (one request each). Returns the requests made.</summary>
    public static async Task<int> WriteAsync(IMediaTable table, List<(string RowKey, JsonObject Props)> rows, CancellationToken ct)
    {
        int n = 0;
        for (int i = 0; i < rows.Count; i += 100) { await table.BatchInsertOrMergeAsync(Partition, rows.Skip(i).Take(100).ToList(), ct); n++; }
        return n;
    }
}
