using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// P2 (owner 2026-12-08): code decides WHO, the model decides WHICH SHOT. A face's 12 portrait candidates are ranked by the cosine of each candidate's own face vector
/// (cast/faces.f16, buffalo_s w600k_mbf, one per detected face) to that face cluster's centroid (cast/clusters.json); candidates under <see cref="DefaultFloor"/> are dropped and at
/// most <see cref="MaxShown"/> are sent. The cast step's own pick (portrait_&lt;face&gt;.jpg) is always among them when it passes the floor. Blind pick (owner 2026-12-09):
/// the sheet shows them in drama-time order with plain numbers; no mark, rank or score reaches the model (pickCode and pickCands are kept in faces.json for us).
/// The vectors are mbf, not the actor index's r50: its 0.75 does not carry over (on stored dramas mbf candidates of one person spread 0.55..0.90), so the floor is a setting.
/// </summary>
public static class PortraitRank
{
    public const double DefaultFloor = 0.65; public const int MaxShown = 8;
    /// <summary>The code pick's k when it is not one of the 12 candidates (its tile is portrait_&lt;face&gt;.jpg).</summary>
    public const int CodeOnly = -1;

    public sealed record Cand(int K, double Cos, bool Code);

    /// <summary>The candidates kept, closest first: those at or over the floor, at most max; the code pick (codeK, with its cosine) replaces the farthest kept one when it passes and was cut by the cap.</summary>
    public static List<Cand> Rank(IReadOnlyList<(int K, double Cos)> cands, (int K, double Cos)? code, double floor = DefaultFloor, int max = MaxShown)
    {
        var all = cands.Select(c => new Cand(c.K, c.Cos, code is { } p && p.K == c.K)).ToList();
        if (code is { } cp && !all.Any(c => c.K == cp.K)) all.Add(new Cand(cp.K, cp.Cos, true));
        var pass = all.Where(c => c.Cos >= floor).OrderByDescending(c => c.Cos).ThenBy(c => c.K).ToList();
        var kept = pass.Take(max).ToList();
        if (pass.FirstOrDefault(c => c.Code) is { } cc && !kept.Contains(cc)) { kept[^1] = cc; kept = kept.OrderByDescending(c => c.Cos).ThenBy(c => c.K).ToList(); }
        return kept;
    }

    /// <summary>Blind pick (owner 2026-12-09): the sheet's tile labels are plain numbers 0..n-1; nothing marks the code pick or the rank.</summary>
    public static List<string> Labels(IReadOnlyList<Cand> kept) => kept.Select((c, i) => i.ToString()).ToList();

    /// <summary>Blind pick (owner 2026-12-09): the kept tiles in drama-time order (earliest first; unknown time last, then by k), so the sheet order says nothing of the cosine rank.</summary>
    /// <summary>The sheet numbers of a time-ordered sheet, best cosine first: the guard's fallback order (never shown to the model).</summary>
    public static List<int> Preference(IReadOnlyList<Cand> sheet) => sheet.Select((c, i) => (c, i)).OrderByDescending(x => x.c.Cos).ThenBy(x => x.c.K).Select(x => x.i).ToList();

    public static List<Cand> ByTime(IReadOnlyList<Cand> kept, Func<int, double?> timeOf) =>
        kept.OrderBy(c => timeOf(c.K) ?? double.MaxValue).ThenBy(c => c.K).ToList();

    /// <summary>0.13.171 P2: the sheet's columns for n tiles, so a tile stays about 130 px or wider at the default 400 px: 1 for one, 2 for up to 4, else 3.</summary>
    public static int Cols(int n) => n <= 1 ? 1 : n <= 4 ? 2 : 3;

    /// <summary>The reduced numbered sheet: the kept head shots (any size, resized to 160x200) in rank order, <see cref="Cols"/> columns unless cols is given, each tile's label in its corner; shrunk to width px.</summary>
    public static byte[] Sheet(IReadOnlyList<byte[]> tiles, IReadOnlyList<string> labels, int width, int cols = 0, int tileW = 160, int tileH = 200, int gap = 4)
    {
        var ims = tiles.Select(t => { var im = Imaging.DecodeJpeg(t); return im.W == tileW && im.H == tileH ? im : Imaging.Resize(im, tileW, tileH); }).ToList();
        cols = Math.Min(cols > 0 ? cols : Cols(ims.Count), Math.Max(1, ims.Count));
        var g = Imaging.Grid(ims, cols, gap);
        for (int k = 0; k < ims.Count; k++) SheetCommand.DrawText(g, gap + k % cols * (tileW + gap), gap + k / cols * (tileH + gap), labels[k], 4);
        var w = Math.Min(width, g.W); var h = (int)Math.Round(g.H * (double)w / g.W);
        return Imaging.EncodeJpeg(w == g.W ? g : Imaging.Resize(g, w, h), 80);
    }

    /// <summary>Back from sheet numbers to candidate k (after GuardPicks, whose numbers are the sheet's): portrait -> k (the code-only tile: null with pickCode = true, the cast step's portrait stands),
    /// unfit -> k (the code-only tile left out); adds pickCands [{k, cos, code}] in sheet order.</summary>
    public static void Remap(JsonObject f, IReadOnlyList<Cand> kept)
    {
        f["pickCands"] = new JsonArray(kept.Select(c => (JsonNode?)new JsonObject { ["k"] = c.K, ["cos"] = Math.Round(c.Cos, 3), ["code"] = c.Code }).ToArray());
        if (f["portrait"] is JsonValue pv && pv.TryGetValue<int>(out var p) && p >= 0 && p < kept.Count)
        {
            f["pickSheet"] = p;
            if (kept[p].K == CodeOnly) { f["portrait"] = null; f["pickCode"] = true; } else { f["portrait"] = kept[p].K; if (kept[p].Code) f["pickCode"] = true; }
        }
        var unfit = (f["unfit"] as JsonArray ?? []).OfType<JsonValue>().Select(x => x.TryGetValue<int>(out var u) ? (int?)u : null).OfType<int>().Where(u => u >= 0 && u < kept.Count).Select(u => kept[u].K).Where(k => k != CodeOnly).ToList();
        f["unfit"] = new JsonArray(unfit.Select(u => (JsonNode?)u).ToArray());
    }

    /// <summary>The ranking input of every main face from the cast files (the gather writes it as picks/&lt;face&gt;.json): per candidate its k and cosine to the centroid,
    /// and the code pick (the best-quality unmasked face, as CastLogic.PortraitFace) with its k (CodeOnly when it is not a candidate) and cosine.</summary>
    public static Dictionary<int, JsonObject> Inputs(JsonObject clusters, JsonObject faces, byte[] f16, Func<int, JsonArray?> cand)
    {
        int dim = (int?)faces["dim"] ?? 512; var fl = (faces["faces"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (f16.Length < (long)fl.Count * dim * 2) throw new InvalidOperationException($"cast/faces.f16 is too short: {f16.Length} bytes for {fl.Count} faces of {dim}");
        float[] Vec(int i) { var v = new float[dim]; for (int d = 0; d < dim; d++) v[d] = (float)BitConverter.ToHalf(f16, (i * dim + d) * 2); FaceMath.L2(v); return v; }
        var res = new Dictionary<int, JsonObject>();
        foreach (var c in (clusters["clusters"] as JsonArray ?? []).OfType<JsonObject>().Where(c => (bool?)c["main"] == true))
        {
            int id = (int)c["id"]!; if (c["centroid"] is not JsonArray ca || cand(id) is not { } cj) continue;
            var cen = ca.Select(x => (float)(double)x!).ToArray(); FaceMath.L2(cen);
            var mem = fl.Select((f, i) => (f, i)).Where(x => (int?)x.f["cluster"] == id).ToList(); if (mem.Count == 0) continue;
            double[] Box(JsonNode? b) => (b as JsonArray ?? []).Select(x => (double)x!).ToArray();
            int Match(double t, double[] box) => mem.OrderBy(x => Math.Abs((double)x.f["t"]! - t) * 1000 + Box(x.f["box"]).Zip(box, (a, b) => Math.Abs(a - b)).Sum()).First().i;
            var list = new JsonArray(); var times = new List<(int K, double T)>();
            foreach (var e in cj.OfType<JsonObject>())
            {
                int k = (int)e["k"]!; double t = (double)e["t"]!; var i = Match(t, Box(e["box"]));
                list.Add(new JsonObject { ["k"] = k, ["face"] = i, ["t"] = t, ["cos"] = Math.Round(CastLogic.Cosine(Vec(i), cen), 4) }); times.Add((k, t));
            }
            var unm = mem.Where(x => (bool?)x.f["masked"] == false).ToList(); var pf = (unm.Count > 0 ? unm : mem).OrderByDescending(x => (double)x.f["quality"]!).First();
            var ck = times.Where(x => Math.Abs(x.T - (double)pf.f["t"]!) < 1e-3).Select(x => (int?)x.K).FirstOrDefault();
            res[id] = new JsonObject { ["face"] = id, ["cands"] = list, ["code"] = new JsonObject { ["k"] = ck ?? CodeOnly, ["face"] = pf.i, ["t"] = (double)pf.f["t"]!, ["cos"] = Math.Round(CastLogic.Cosine(Vec(pf.i), cen), 4) } };
        }
        return res;
    }

    /// <summary>P3 (owner 2026-12-09): the site's own late limit. A candidate after <see cref="Publish.CoverLateFraction"/> of the duration (its time as cast/cand_&lt;face&gt;.json stores it)
    /// is an end-of-story look, a spoiler: it is dropped before ranking. Returns the k of the late ones (the code pick's own k included when it is late: it is not offered either).</summary>
    public static HashSet<int> Late(JsonObject input, double duration)
    {
        var late = new HashSet<int>(); if (duration <= 0) return late;
        double limit = duration * Publish.CoverLateFraction;
        foreach (var c in (input["cands"] as JsonArray ?? []).OfType<JsonObject>()) if ((double?)c["t"] > limit) late.Add((int)c["k"]!);
        if (input["code"] is JsonObject cd && (double?)cd["t"] > limit) late.Add((int)cd["k"]!);
        return late;
    }

    /// <summary>The time of candidate k (the code pick for <see cref="CodeOnly"/>), null when not stored.</summary>
    public static double? TimeOf(JsonObject input, int k) => k == CodeOnly ? (double?)input["code"]?["t"] : (input["cands"] as JsonArray ?? []).OfType<JsonObject>().Where(c => (int)c["k"]! == k).Select(c => (double?)c["t"]).FirstOrDefault();

    public static (List<(int K, double Cos)> Cands, (int K, double Cos)? Code) Parse(JsonObject input) =>
        ((input["cands"] as JsonArray ?? []).OfType<JsonObject>().Select(c => ((int)c["k"]!, (double)c["cos"]!)).ToList(),
         input["code"] is JsonObject cd ? ((int)cd["k"]!, (double)cd["cos"]!) : null);
}
