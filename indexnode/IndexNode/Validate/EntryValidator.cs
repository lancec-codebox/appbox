using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

public sealed record CheckResult(string DramaId, string Check, string Status, string Reason);
public sealed record ExampleFile(string Check, string Name, byte[] Bytes);
public sealed record ProbeFace(float X, float Y, float W, float H, float Score, float[] Vec);

/// <summary>Face detection + the actor index's R50 embedding of a picture (what the unit centres were made with). Vectors come back unit length.</summary>
public interface IFaceProbe
{
    Rgb Decode(byte[] image);
    List<ProbeFace> Faces(Rgb im);
}

/// <summary>Everything the validator reads. All read-only.</summary>
public interface IValidateEnv
{
    IBlobSource R2 { get; }
    /// <summary>The dramaIds listed in entries/v1/index.json (what the site shows); null: not loaded.</summary>
    IReadOnlySet<string>? IndexIds => null;
    IFaceProbe? Probe { get; }
    Centres? Centres { get; }
    /// <summary>people/links/&lt;dramaId&gt;.json: { "&lt;face k&gt;": "P…" | { id, name, verified } }; null when there is none.</summary>
    Task<JsonObject?> LinksAsync(string dramaId, CancellationToken ct);
    /// <summary>Appearances (face track samples) per face number of an upload's cast, from the store; null when the table is not there.</summary>
    Task<Dictionary<int, int>?> AppearancesAsync(string upload, CancellationToken ct);
    /// <summary>A picture of the face k of an upload's cast from the store (for the examples).</summary>
    Task<byte[]?> FaceCropAsync(string upload, int k, CancellationToken ct);
    /// <summary>The entry is done with this upload's store reads: delete what they downloaded (zips, .part files) and check the cache cap.</summary>
    void ReleaseUpload(string upload) { }
}

/// <summary>Unit centres of the actor index (actors-centres/&lt;version&gt;/centres.i8 + centres.json): per identity up to four unit-length vectors.</summary>
public sealed class Centres
{
    public const int Dim = 512;
    readonly Dictionary<string, List<float[]>> byId = new(StringComparer.Ordinal);
    public static Centres Parse(byte[] i8, byte[] metaJson, int dim = Dim)
    {
        var meta = JsonNode.Parse(metaJson) as JsonArray ?? throw new InvalidDataException("centres.json is not an array");
        if (i8.Length != meta.Count * dim) throw new InvalidDataException($"centres.i8 is {i8.Length} bytes, centres.json has {meta.Count} rows of {dim}");
        var c = new Centres();
        for (int r = 0; r < meta.Count; r++)
        {
            var id = (string?)meta[r]?["identity"] ?? throw new InvalidDataException($"centres.json row {r}: no identity");
            var v = new float[dim]; double n = 0;
            for (int d = 0; d < dim; d++) { v[d] = (sbyte)i8[r * dim + d]; n += v[d] * v[d]; }
            n = Math.Sqrt(n); if (n > 0) for (int d = 0; d < dim; d++) v[d] = (float)(v[d] / n);
            (c.byId.TryGetValue(id, out var l) ? l : c.byId[id] = []).Add(v);
        }
        return c;
    }
    public static Centres Of(IEnumerable<(string Id, float[] Vec)> rows) { var c = new Centres(); foreach (var (id, v) in rows) (c.byId.TryGetValue(id, out var l) ? l : c.byId[id] = []).Add(Norm(v)); return c; }
    public int Identities => byId.Count;
    public bool Has(string id) => byId.ContainsKey(id);
    /// <summary>Best cosine of the unit vector v to any centre of the identity (-2 when the identity has none).</summary>
    public double Best(string id, float[] v) { double b = -2; if (byId.TryGetValue(id, out var l)) foreach (var c in l) b = Math.Max(b, Dot(c, v)); return b; }
    public static double Dot(float[] a, float[] b) { double s = 0; int n = Math.Min(a.Length, b.Length); for (int i = 0; i < n; i++) s += (double)a[i] * b[i]; return s; }
    public static float[] Norm(float[] v) { double n = 0; foreach (var x in v) n += (double)x * x; n = Math.Sqrt(n); return n > 0 ? v.Select(x => (float)(x / n)).ToArray() : v; }
}

/// <summary>
/// Validator for the entry manifests (designs/entry-manifest.md, step 1). One entry in, a result per check out: ok / warn / fail (or skip when the data a check needs is not there), each with a reason.
/// Checks: 1-schema 2-files 3-vectors 4-identity 5-cast 5b-cover 6-credits 7-twostory 7b-prominent 8-ready. Read-only.
/// </summary>
public static class EntryValidator
{
    public const string Ok = "ok", Warn = "warn", Fail = "fail", Skip = "skip";
    public const double VectorCos = 0.98, ProminentTop = 6, ProminentShare = 0.25;
    /// <summary>Photo-matches-identity: at or above IdentityCos the match is strong (ok); below IdentityHard it is another person (fail); in between it is weak (warn).
    /// Measured on 20 entries with w600k_mbf (what the actor centres are made from): a correct portrait scores 0.6 to 0.75 against its identity's centre (median 0.68, max 0.749), a wrong one 0.0 to 0.2, so a flat 0.75 fails nearly every face.</summary>
    public static double IdentityCos = 0.75, IdentityHard = 0.40;
    public static readonly string[] AllChecks = ["1-schema", "2-files", "3-vectors", "4-identity", "5-cast", "5b-cover", "6-credits", "7-twostory", "7b-prominent", "8-ready"];
    static readonly HashSet<string> Roles = new(StringComparer.Ordinal) { "lead", "second lead", "main", "supporting", "minor", "villain", "antagonist", "cameo", "guest", "extra" };
    static readonly Regex GenderWord = new(@"\b(female|male|woman|man)\b\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Splitter = new(@"\s*(?:/|、|,|，|;|；|&|\+|\||\band\b)\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"1-schema" or "schema" (and "5b-cover" / "cover") -> the full check id.</summary>
    public static string? Resolve(string s) => AllChecks.FirstOrDefault(c => c.Equals(s, StringComparison.OrdinalIgnoreCase) || c[(c.IndexOf('-') + 1)..].Equals(s, StringComparison.OrdinalIgnoreCase));

    public static string BaseRole(string? role) => Regex.Replace(GenderWord.Replace((role ?? "").Trim().ToLowerInvariant(), ""), @"\s+", " ").Trim();
    public static bool IsGendered(string? role) => GenderWord.IsMatch(role ?? "");

    sealed class Ctx
    {
        public required string Id; public required JsonObject E; public required IValidateEnv Env; public required HashSet<string> On; public required CancellationToken Ct;
        public List<CheckResult> Results = []; public List<ExampleFile> Examples = [];
        public Dictionary<string, byte[]?> Img = [];
        public Dictionary<int, Task<float[]?>> FaceVec = [];
        public JsonObject? Links; public bool LinksLoaded;
        public bool NeedBytes => On.Contains("4-identity") || On.Contains("5b-cover") || On.Contains("3-vectors");
        public void Add(string check, string status, string reason) { if (On.Contains(check)) Results.Add(new CheckResult(Id, check, status, reason)); }
        public void Example(string check, string name, byte[]? b) { if (b is { Length: > 0 } && On.Contains(check)) Examples.Add(new ExampleFile(check, name, b)); }
    }

    static string Join(IReadOnlyList<string> items, int max = 6) => items.Count <= max ? string.Join("; ", items) : string.Join("; ", items.Take(max)) + $"; (+{items.Count - max} more)";
    static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static int? FaceK(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : n is JsonObject o && o["k"] is JsonValue kv && kv.TryGetValue<int>(out var k) ? k : null;
    static List<JsonObject> CastRows(JsonObject e) => (e["cast"] as JsonArray ?? []).OfType<JsonObject>().ToList();
    static string? RowId(JsonObject r) => S(r["c"]) is { Length: > 0 } c ? c : S(r["id"]) is { Length: > 0 } i ? i : null;
    static string Label(JsonObject r, List<JsonObject> rows) => RowId(r) ?? "#" + (rows.IndexOf(r) + 1);
    /// <summary>The cast rows on the cover. By id; when the rows carry no id at all (the v1 export drops it) the two leads with a face in cast order, then second leads, as the cover builder picks them.</summary>
    static (List<JsonObject> Rows, bool ByPosition) CoverRows(List<JsonObject> rows, List<string> cc)
    {
        if (rows.Any(r => RowId(r) != null) || cc.Count == 0) return (cc.Select(id => rows.FirstOrDefault(r => RowId(r) == id)).OfType<JsonObject>().ToList(), false);
        var picks = rows.Where(r => IsLead(r) && FacesOf(r).Count > 0).Take(2).ToList();
        if (picks.Count < 2) picks.AddRange(rows.Where(r => IsSecond(r) && FacesOf(r).Count > 0).Take(2 - picks.Count));
        return (picks, true);
    }
    static List<int> FacesOf(JsonObject row) => (row["faces"] as JsonArray ?? []).Select(FaceK).OfType<int>().ToList();
    static string? CharName(JsonObject row) => S(row["character"]?["en"]) is { Length: > 0 } en ? en : S(row["character"]?["zh"]) is { Length: > 0 } zh ? zh : S(row["character"]);
    static string FaceImageKey(string id, JsonObject row, int k) => (row["faces"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(f => FaceK(f) == k) is { } fo && S(fo["image"]) is { Length: > 0 } im ? im : $"img/{id}/p{k}.jpg";
    static string CoverKey(string id, JsonObject e) => e["cover"] is JsonObject co && S(co["key"]) is { Length: > 0 } ck ? ck : S(e["cover"]) is { Length: > 0 } cs ? cs : $"img/{id}/cover.jpg";
    static bool HasCover(JsonObject e) => e["cover"] is JsonObject co ? S(co["key"]) is { Length: > 0 } : S(e["cover"]) is { Length: > 0 };
    static int ManifestVersion(JsonObject e) => (int?)e["manifestVersion"] ?? 1;
    static List<string> CoverCastIds(JsonObject e)
    {
        var a = e["coverCast"] as JsonArray ?? (e["cover"] as JsonObject)?["cast"] as JsonArray ?? [];
        return a.Select(x => S(x) ?? (x is JsonObject o ? S(o["c"]) ?? S(o["cast"]) ?? S(o["id"]) : null)).OfType<string>().ToList();
    }

    public static async Task<(List<CheckResult> Results, List<ExampleFile> Examples)> ValidateAsync(string dramaId, JsonObject entry, IValidateEnv env, IReadOnlyCollection<string>? checks, CancellationToken ct)
    {
        var on = (checks == null || checks.Count == 0 ? AllChecks : checks).ToHashSet(StringComparer.Ordinal);
        var cx = new Ctx { Id = dramaId, E = entry, Env = env, On = on, Ct = ct };
        Schema(cx);
        await FilesAsync(cx);
        await VectorsAsync(cx);
        await IdentityAsync(cx);
        Cast(cx);
        await CoverAsync(cx);
        Credits(cx);
        TwoStory(cx);
        await ProminentAsync(cx);
        await ReadyAsync(cx);
        var order = AllChecks.ToList();
        return (cx.Results.OrderBy(r => order.IndexOf(r.Check)).ToList(), cx.Examples);
    }

    // ---- 1 schema
    static void Schema(Ctx cx)
    {
        if (!cx.On.Contains("1-schema")) return;
        var e = cx.E; var bad = new List<string>(); var warn = new List<string>();
        int mv = ManifestVersion(e);
        if (mv is not (1 or 2)) bad.Add($"manifestVersion {mv}");
        if (S(e["dramaId"]) != cx.Id) bad.Add($"dramaId '{S(e["dramaId"])}' is not the file's id");
        if (string.IsNullOrWhiteSpace(S(e["title"]?["en"])) && string.IsNullOrWhiteSpace(S(e["title"]?["zh"])) && string.IsNullOrWhiteSpace(S(e["title"]))) bad.Add("no title");
        if (e["cast"] is not JsonArray) bad.Add("cast missing");
        if (e["uploads"] is not JsonArray ua || ua.Count == 0) bad.Add("uploads missing or empty");
        if (e["entryVersion"] is not JsonValue ev || !ev.TryGetValue<int>(out var evi) || evi < 1) bad.Add("entryVersion missing");
        if (string.IsNullOrEmpty(S(e["entryAt"]))) bad.Add("entryAt missing");
        if (string.IsNullOrEmpty(S(e["describedUpload"])) && mv == 1) bad.Add("describedUpload missing");
        var rows = CastRows(e);
        var ids = rows.Select(RowId).ToList();
        if (e["fake"] is JsonValue fk && fk.TryGetValue<bool>(out var isFake) && isFake) bad.Add("entry is marked fake");
        if (cx.Env.IndexIds is { } ix && !ix.Contains(cx.Id)) warn.Add("not listed in entries/v1/index.json (the site does not show it)");
        if (rows.Count > 0 && ids.All(string.IsNullOrEmpty)) warn.Add("cast rows carry no id (the v1 export drops it)");
        else if (ids.Any(string.IsNullOrEmpty)) bad.Add($"{ids.Count(string.IsNullOrEmpty)} cast row(s) without an id");
        var dupIds = ids.Where(x => !string.IsNullOrEmpty(x)).GroupBy(x => x).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupIds.Count > 0) bad.Add("cast ids not unique: " + string.Join(",", dupIds));
        var unknown = new List<string>(); var gendered = new List<string>();
        foreach (var r in rows)
        {
            var role = S(r["role"]);
            if (string.IsNullOrWhiteSpace(role)) { bad.Add($"cast {S(r["c"])}: no role"); continue; }
            var b = BaseRole(role);
            if (!Roles.Contains(b)) unknown.Add(role!);
            else if (IsGendered(role)) gendered.Add(role!);
        }
        if (unknown.Count > 0) bad.Add("role not in the vocabulary: " + string.Join(",", unknown.Distinct().Take(5)));
        if (gendered.Count > 0) (mv >= 2 ? bad : warn).Add($"gendered role label{(mv >= 2 ? "" : " (v1 vocabulary)")}: " + string.Join(",", gendered.Distinct().Take(4)));
        var unnamed = rows.Count(r => FacesOf(r).Count > 0 && string.IsNullOrWhiteSpace(CharName(r)));
        if (unnamed > 0) bad.Add($"{unnamed} cast row(s) with a face and no character name");
        if (bad.Count > 0) cx.Add("1-schema", Fail, Join(bad.Concat(warn).ToList())); else if (warn.Count > 0) cx.Add("1-schema", Warn, Join(warn)); else cx.Add("1-schema", Ok, "");
    }

    // ---- images
    static async Task<byte[]?> ImageAsync(Ctx cx, string key)
    {
        if (cx.Img.TryGetValue(key, out var b)) return b;
        return cx.Img[key] = await cx.Env.R2.GetAsync(R2Key(key), cx.Ct);
    }
    static async Task<bool> HasAsync(Ctx cx, string key) => cx.NeedBytes ? await ImageAsync(cx, key) != null : cx.Img.TryGetValue(key, out var b) ? b != null : await cx.Env.R2.ExistsAsync(R2Key(key), cx.Ct);
    /// <summary>The manifest's picture paths are relative to entries/v1/ on R2.</summary>
    public static string R2Key(string path) => path.StartsWith("entries/", StringComparison.Ordinal) ? path : "entries/v1/" + path;

    static ProbeFace? Largest(List<ProbeFace> f) => f.Where(x => x.Score >= 0.5f).OrderByDescending(x => x.W * x.H).FirstOrDefault();

    static Task<float[]?> FaceVecAsync(Ctx cx, JsonObject row, int k)
    {
        lock (cx.FaceVec) if (cx.FaceVec.TryGetValue(k, out var t)) return t;
        var task = Run();
        lock (cx.FaceVec) cx.FaceVec[k] = task;
        return task;
        async Task<float[]?> Run()
        {
            if (cx.Env.Probe == null) return null;
            var bytes = await ImageAsync(cx, FaceImageKey(cx.Id, row, k)); if (bytes == null) return null;
            return Largest(cx.Env.Probe.Faces(cx.Env.Probe.Decode(bytes)))?.Vec;
        }
    }

    // ---- 2 files
    static async Task FilesAsync(Ctx cx)
    {
        if (!cx.On.Contains("2-files")) return;
        var miss = new List<string>(); var warn = new List<string>(); var e = cx.E;
        if (HasCover(e)) { var ck = CoverKey(cx.Id, e); if (!await HasAsync(cx, ck)) miss.Add("cover " + ck); }
        foreach (var r in CastRows(e))
            foreach (var k in FacesOf(r))
                if (!await HasAsync(cx, FaceImageKey(cx.Id, r, k))) miss.Add($"p{k}.jpg (cast {S(r["c"])})");
        foreach (var r in CastRows(e))
            if (FacesOf(r).Count > 0 && string.IsNullOrEmpty(S(r["portrait"])) && e["manifestVersion"] == null) miss.Add($"cast {S(r["c"])} has faces but no portrait");
        if (((int?)e["entryVersion"] ?? 1) > 1 && !await cx.Env.R2.ExistsAsync($"entries/v1/prev/d/{cx.Id}.json", cx.Ct)) warn.Add("entryVersion > 1 but no prev copy");
        if (miss.Count > 0) cx.Add("2-files", Fail, "missing: " + Join(miss)); else if (warn.Count > 0) cx.Add("2-files", Warn, Join(warn)); else cx.Add("2-files", Ok, "");
    }

    // ---- 3 images <-> vectors
    static async Task VectorsAsync(Ctx cx)
    {
        if (!cx.On.Contains("3-vectors")) return;
        int have = 0; var bad = new List<string>();
        foreach (var r in CastRows(cx.E))
            foreach (var f in (r["faces"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (f["vector"] is not JsonArray va || va.Count == 0) continue;
                have++; var k = FaceK(f) ?? -1;
                if (cx.Env.Probe == null) continue;
                var stored = Centres.Norm(va.Select(x => (float)(double)x!).ToArray());
                var ours = await FaceVecAsync(cx, r, k);
                if (ours == null) { bad.Add($"face {k}: image has no readable face"); cx.Example("3-vectors", $"{cx.Id}_p{k}.jpg", await ImageAsync(cx, FaceImageKey(cx.Id, r, k))); continue; }
                var cos = Centres.Dot(stored, ours);
                if (cos < VectorCos) { bad.Add($"face {k}: stored vs recomputed cos {cos:0.000} < {VectorCos}"); cx.Example("3-vectors", $"{cx.Id}_p{k}.jpg", await ImageAsync(cx, FaceImageKey(cx.Id, r, k))); }
            }
        if (have == 0) cx.Add("3-vectors", Skip, "no stored vector in the manifest (v1: the vectors live in the store's cast/faces.f16 by detected face, not by cast face)");
        else if (cx.Env.Probe == null) cx.Add("3-vectors", Skip, "no face models");
        else cx.Add("3-vectors", bad.Count > 0 ? Fail : Ok, Join(bad));
    }

    static async Task<JsonObject?> LinksAsync(Ctx cx)
    {
        if (!cx.LinksLoaded) { cx.Links = await cx.Env.LinksAsync(cx.Id, cx.Ct); cx.LinksLoaded = true; }
        return cx.Links;
    }
    static string? LinkId(JsonObject? links, int k) => links?[k.ToString()] is { } n ? S(n) ?? S(n["id"]) : null;

    // ---- 4 identity
    static async Task IdentityAsync(Ctx cx)
    {
        if (!cx.On.Contains("4-identity")) return;
        if (cx.Env.Probe == null || cx.Env.Centres == null) { cx.Add("4-identity", Skip, cx.Env.Centres == null ? "no actor centres loaded" : "no face models"); return; }
        var links = await LinksAsync(cx); var rows = CastRows(cx.E);
        var linked = rows.SelectMany(r => FacesOf(r).Select(k => (Row: r, K: k, Id: LinkId(links, k)))).Where(x => x.Id != null).ToList();
        var inCast = rows.SelectMany(FacesOf).ToHashSet();
        var bad = new List<string>(); var warn = new List<string>();
        if (links != null) foreach (var p in links) if (int.TryParse(p.Key, out var lk) && !inCast.Contains(lk)) warn.Add($"link for face {lk} is not in the cast");
        if (linked.Count == 0) { cx.Add("4-identity", warn.Count > 0 ? Warn : Skip, warn.Count > 0 ? Join(warn) : (links == null ? "no people/links file" : "no linked face")); return; }
        var dramaIds = linked.Select(x => x.Id!).Distinct().ToList(); var cen = cx.Env.Centres;
        foreach (var (row, k, id) in linked)
        {
            var key = FaceImageKey(cx.Id, row, k);
            var vec = await FaceVecAsync(cx, row, k);
            if (vec == null) { bad.Add(await ImageAsync(cx, key) == null ? $"face {k}: no picture to check" : $"face {k}: picture has no detectable face"); cx.Example("4-identity", $"{cx.Id}_p{k}.jpg", await ImageAsync(cx, key)); continue; }
            if (!cen.Has(id!)) { warn.Add($"face {k}: {id} has no centre in the index"); continue; }
            var own = cen.Best(id!, vec);
            if (own < IdentityHard) { bad.Add($"face {k}: cos {own:0.000} to {id} < {IdentityHard} (not the same person)"); cx.Example("4-identity", $"{cx.Id}_p{k}.jpg", await ImageAsync(cx, key)); continue; }
            if (own < IdentityCos) warn.Add($"face {k}: cos {own:0.000} to {id} below {IdentityCos} (weak match)");
            var other = dramaIds.Where(o => o != id && cen.Has(o)).Select(o => (Id: o, Cos: cen.Best(o, vec))).OrderByDescending(x => x.Cos).FirstOrDefault();
            if (other.Id != null && other.Cos > own) { bad.Add($"face {k}: closer to {other.Id} ({other.Cos:0.000}) than to its own {id} ({own:0.000})"); cx.Example("4-identity", $"{cx.Id}_p{k}.jpg", await ImageAsync(cx, key)); }
        }
        cx.Add("4-identity", bad.Count > 0 ? Fail : warn.Count > 0 ? Warn : Ok, Join(bad.Concat(warn).ToList()));
    }

    // ---- 5 cast, 5b cover
    static bool IsLead(JsonObject r) => BaseRole(S(r["role"])) == "lead";
    static bool IsSecond(JsonObject r) => BaseRole(S(r["role"])) == "second lead";

    static void Cast(Ctx cx)
    {
        if (!cx.On.Contains("5-cast")) return;
        var rows = CastRows(cx.E); var bad = new List<string>(); var warn = new List<string>();
        foreach (var g in rows.SelectMany(r => FacesOf(r).Select(k => (K: k, C: Label(r, rows)))).GroupBy(x => x.K).Where(g => g.Select(x => x.C).Distinct().Count() > 1))
            bad.Add($"face {g.Key} belongs to cast rows {string.Join("+", g.Select(x => x.C).Distinct())}");
        var leads = rows.Where(IsLead).ToList();
        foreach (var r in leads.Where(r => FacesOf(r).Count == 0)) warn.Add($"lead {Label(r, rows)} ({CharName(r)}) has no face");
        if (rows.Count > 0 && leads.Count == 0) warn.Add("no lead row in the cast");
        var cc = CoverCastIds(cx.E);
        if (HasCover(cx.E))
        {
            if (cc.Count is < 1 or > 2) bad.Add($"cover shows {cc.Count} cast row(s), expected 1 or 2");
            var (cover, byPos) = CoverRows(rows, cc);
            if (byPos) warn.Add($"cast rows carry no id: cover cast {string.Join("+", cc)} matched by position (the leads in cast order)");
            else foreach (var id in cc)
            {
                var row = rows.FirstOrDefault(r => RowId(r) == id);
                if (row == null) bad.Add($"cover cast {id} is not a cast row");
                else if (!IsLead(row) && !IsSecond(row)) bad.Add($"cover cast {id} has role '{S(row["role"])}', not a lead");
                else if (FacesOf(row).Count == 0) bad.Add($"cover cast {id} has no face");
            }
            if (!byPos)
            {
                var wantLeads = leads.Where(r => FacesOf(r).Count > 0).Select(RowId).Take(2).ToList();
                if (wantLeads.Count == 2 && !wantLeads.ToHashSet().SetEquals(cc)) warn.Add($"cover cast {string.Join("+", cc)} is not the two leads {string.Join("+", wantLeads)}");
            }
            else if (cover.Count < 2 && cover.Count != cc.Count) bad.Add($"cover shows {cc.Count} cast row(s) but the cast has {cover.Count} lead(s) with a face");
        }
        foreach (var r in rows)   // gender hint vs looks (v2 faces carry looks)
        {
            var role = (S(r["role"]) ?? "").ToLowerInvariant(); var hint = Regex.IsMatch(role, @"\bfemale\b|\bwoman\b") ? "female" : Regex.IsMatch(role, @"\bmale\b|\bman\b") ? "male" : null;
            if (hint == null) continue;
            foreach (var f in (r["faces"] as JsonArray ?? []).OfType<JsonObject>()) if ((S(f["looks"]?["gender"]) ?? "").ToLowerInvariant() is { Length: > 0 } g && g != hint && g is "female" or "male") warn.Add($"cast {S(r["c"])}: role says {hint}, face {FaceK(f)} looks {g}");
        }
        cx.Add("5-cast", bad.Count > 0 ? Fail : warn.Count > 0 ? Warn : Ok, Join(bad.Concat(warn).ToList()));
    }

    static async Task CoverAsync(Ctx cx)
    {
        if (!cx.On.Contains("5b-cover")) return;
        if (!HasCover(cx.E)) { cx.Add("5b-cover", Skip, "no cover"); return; }
        if (cx.Env.Probe == null) { cx.Add("5b-cover", Skip, "no face models"); return; }
        var probe = cx.Env.Probe; var ckey = CoverKey(cx.Id, cx.E);
        var bytes = await ImageAsync(cx, ckey); if (bytes == null) { cx.Add("5b-cover", Fail, "cover image missing"); return; }
        var rows = CastRows(cx.E); var cc = CoverCastIds(cx.E); var links = await LinksAsync(cx); var (coverRows, _) = CoverRows(rows, cc);
        Rgb im; try { im = probe.Decode(bytes); } catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException) { cx.Add("5b-cover", Fail, "cover image does not decode"); return; }
        int panels = im.W > 400 ? 2 : 1; int pw = panels == 2 ? (im.W - 2) / 2 : im.W;
        var bad = new List<string>(); var weak = new List<string>();
        if (Math.Max(cc.Count, coverRows.Count) != panels) bad.Add($"cover has {panels} panel(s) for {cc.Count} cast row(s)");
        for (int i = 0; i < Math.Min(panels, Math.Max(cc.Count, coverRows.Count)); i++)
        {
            var half = Crop(im, i * (pw + 2), pw);
            var face = Largest(probe.Faces(half));
            if (face == null) { bad.Add($"panel {i + 1}: no face detected"); continue; }
            var row = i < coverRows.Count ? coverRows[i] : null;
            var k = row == null ? (int?)null : FacesOf(row).Cast<int?>().FirstOrDefault();
            var who = row == null ? (i < cc.Count ? cc[i] : "?") : Label(row, rows);
            if (row == null || k == null) { bad.Add($"panel {i + 1}: cast {who} has no face to compare"); continue; }
            var lead = await FaceVecAsync(cx, row, k.Value);
            if (lead == null) { bad.Add($"panel {i + 1}: lead face {k} has no readable picture"); continue; }
            var cos = Centres.Dot(face.Vec, lead);
            if (cos < IdentityCos) bad.Add($"panel {i + 1}: cos {cos:0.000} to lead {who} face {k} < {IdentityCos}");
            var id = LinkId(links, k.Value);
            if (id != null && cx.Env.Centres is { } cen && cen.Has(id)) { var ic = cen.Best(id, face.Vec); if (ic < IdentityHard) bad.Add($"panel {i + 1}: cos {ic:0.000} to {id} centre < {IdentityHard} (not the same person)"); else if (ic < IdentityCos) weak.Add($"panel {i + 1}: cos {ic:0.000} to {id} centre below {IdentityCos} (weak match)"); }
        }
        if (bad.Count > 0) cx.Example("5b-cover", $"{cx.Id}_cover.jpg", bytes);
        cx.Add("5b-cover", bad.Count > 0 ? Fail : weak.Count > 0 ? Warn : Ok, Join(bad.Concat(weak).ToList()));
    }

    static Rgb Crop(Rgb im, int x, int w)
    {
        w = Math.Max(1, Math.Min(w, im.W - x)); var d = new byte[w * im.H * 3];
        for (int y = 0; y < im.H; y++) Buffer.BlockCopy(im.Data, (y * im.W + x) * 3, d, y * w * 3, w * 3);
        return new Rgb(d, w, im.H);
    }

    // ---- 6 credits
    public static List<string> People(string raw) => Splitter.Split(raw).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    static void Credits(Ctx cx)
    {
        if (!cx.On.Contains("6-credits")) return;
        var bad = new List<string>(); var warn = new List<string>();
        foreach (var r in CastRows(cx.E))
        {
            var a = r["actor"];
            var raws = new List<string>();
            if (a is JsonValue) { if (S(a) is { Length: > 0 } s) raws.Add(s); }
            else if (a is JsonObject o)
            {
                if (o["persons"] is JsonArray pa) { foreach (var p in pa.OfType<JsonObject>()) if (string.IsNullOrWhiteSpace(S(p["zh"])) && string.IsNullOrWhiteSpace(S(p["latin"]))) bad.Add($"cast {S(r["c"])}: empty person in the parsed credit"); }
                else foreach (var key in new[] { "raw", "name", "zh", "en", "credit" }) if (S(o[key]) is { Length: > 0 } s) raws.Add(s);
            }
            foreach (var raw in raws) if (People(raw).Count >= 2 && People(raw).All(p => p.Length >= 2)) bad.Add($"cast {S(r["c"])}: several people in one credit '{(raw.Length > 40 ? raw[..40] + "…" : raw)}'");
            if (raws.Count == 0 && a is not JsonObject { Count: > 0 } && IsLead(r)) warn.Add($"lead {S(r["c"])} has no actor credit");
        }
        cx.Add("6-credits", bad.Count > 0 ? Fail : warn.Count > 0 ? Warn : Ok, Join(bad.Concat(warn).ToList()));
    }

    // ---- 7 two-story shape
    static bool Named(string tag, JsonObject row)
    {
        var t = tag.ToLowerInvariant();
        foreach (var n in new[] { S(row["character"]?["en"]), S(row["character"]?["zh"]) })
        {
            if (string.IsNullOrWhiteSpace(n)) continue; var nl = n.ToLowerInvariant().Trim();
            if (nl.Length >= 2 && t.Contains(nl)) return true;
            var words = Regex.Split(t, @"[^\p{L}\p{N}]+").ToHashSet();
            if (Regex.Split(nl, @"[^\p{L}\p{N}]+").Any(w => w.Length >= 3 && words.Contains(w))) return true;
        }
        return false;
    }
    static void TwoStory(Ctx cx)
    {
        if (!cx.On.Contains("7-twostory")) return;
        var central = (cx.E["tags"] as JsonArray ?? []).OfType<JsonObject>().Where(t => S(t["level"]) == "central").Select(t => S(t["tag"]) ?? "").Where(t => t.Length > 0).ToList();
        var rows = CastRows(cx.E);
        bool NamedIn(JsonObject r) => central.Any(t => Named(t, r));
        var leadsNamed = rows.Where(IsLead).Count(NamedIn);
        var mains = rows.Where(r => !IsLead(r) && (BaseRole(S(r["role"])) is "main" or "second lead")).Where(NamedIn).ToList();
        if (leadsNamed == 0 && mains.Count >= 2) cx.Add("7-twostory", Warn, $"no lead named in the central tags, {mains.Count} other main characters are ({string.Join(", ", mains.Select(CharName).Take(4))})");
        else cx.Add("7-twostory", Ok, "");
    }

    // ---- 7b prominent faces must be cast
    static async Task ProminentAsync(Ctx cx)
    {
        if (!cx.On.Contains("7b-prominent")) return;
        var rep = (cx.E["uploads"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(u => u["representative"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) && rb);
        var up = S(cx.E["describedUpload"]) ?? (rep == null ? null : S(rep["upload"]));
        if (string.IsNullOrEmpty(up)) { cx.Add("7b-prominent", Skip, "no described upload"); return; }
        try { await ProminentCoreAsync(cx, up); } finally { cx.Env.ReleaseUpload(up); }
    }

    static async Task ProminentCoreAsync(Ctx cx, string up)
    {
        var app = await cx.Env.AppearancesAsync(up, cx.Ct);
        if (app == null || app.Count == 0) { cx.Add("7b-prominent", Skip, $"no face table in the store for {up}"); return; }
        var cast = CastRows(cx.E).SelectMany(FacesOf).ToHashSet();
        var ranked = app.OrderByDescending(x => x.Value).ThenBy(x => x.Key).Select((x, i) => (K: x.Key, N: x.Value, Rank: i + 1)).ToList();
        var top = ranked[0].N; var bad = new List<string>();
        foreach (var f in ranked)
        {
            if (cast.Contains(f.K)) continue;
            if (f.Rank <= ProminentTop || f.N >= ProminentShare * top)
            {
                bad.Add($"face {f.K}: {f.N} appearances, rank {f.Rank} ({(top > 0 ? 100.0 * f.N / top : 0):0}% of the top face) is in no cast row");
                cx.Example("7b-prominent", $"{cx.Id}_k{f.K}_n{f.N}_r{f.Rank}.jpg", await cx.Env.FaceCropAsync(up, f.K, cx.Ct));
            }
        }
        cx.Add("7b-prominent", bad.Count > 0 ? Fail : Ok, Join(bad));
    }

    // ---- 8 search readiness
    static async Task ReadyAsync(Ctx cx)
    {
        if (!cx.On.Contains("8-ready")) return;
        var rows = CastRows(cx.E);
        var leadNames = rows.Where(r => S(r["role"])?.EndsWith("lead") == true && S(r["role"])?.StartsWith("second") != true).Select(CharName).Where(x => !string.IsNullOrEmpty(x)).ToList();
        bool site = HasCover(cx.E) && (leadNames.Count > 0 || rows.Count > 0);   // workers/site/src/complete.mjs: isComplete(row) = cover && (leads || cast)
        bool strict = false;
        if (HasCover(cx.E) && await HasAsync(cx, CoverKey(cx.Id, cx.E)))
            foreach (var r in rows) { var fs = FacesOf(r); if (fs.Count > 0 && await HasAsync(cx, FaceImageKey(cx.Id, r, fs[0]))) { strict = true; break; } }
        if (site && !strict) cx.Add("8-ready", Fail, "the site counts it complete (cover + cast) but the cover or every cast picture is missing");
        else if (!site && strict) cx.Add("8-ready", Warn, "cover and a cast face with a picture exist, but the site does not count it complete");
        else cx.Add("8-ready", Ok, site ? "" : "not complete (no cover or no cast), consistently");
    }
}
