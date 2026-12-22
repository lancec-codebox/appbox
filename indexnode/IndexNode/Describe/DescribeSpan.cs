using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.172 C: the appearance-span check (code, no model call). For each face paired with a character, near = the share of the face's screen samples
/// (the export's faces.json) within <see cref="Settings.Window"/> seconds of a time the story mentions that character (a claim naming the character covers its first to its
/// last time; plus the roster's times). Findings are problem rows, never a change: a weak pairing (near under MinNear, face on screen MinScreen seconds or more) and a lead or
/// main character with no face while an unpaired face fits their span (near FitNear or more).
/// </summary>
public static class DescribeSpan
{
    public sealed record Settings(int Window = 120, double MinNear = 0.25, int MinScreen = 60, double FitNear = 0.6);

    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static int Secs(string t) { var p = t.Split(':').Select(x => int.TryParse(x, out var i) ? i : 0).ToArray(); return p.Length == 3 ? p[0] * 3600 + p[1] * 60 + p[2] : p.Length == 2 ? p[0] * 60 + p[1] : p.Length == 1 ? p[0] : 0; }
    static string Clock(double s) { var i = (int)s; return $"{i / 3600}:{i / 60 % 60:D2}:{i % 60:D2}"; }

    /// <summary>The times the story mentions a character: roster times plus each naming claim's first-to-last span (every 30 s).</summary>
    public static List<int> TimesOf(JsonObject? c, JsonArray claims)
    {
        if (c == null) return [];
        var names = new List<string> { S(c["en"]) };
        foreach (var a in c["aliases"] as JsonArray ?? []) if (a is JsonObject ao) names.Add(S(ao["en"])); else names.Add(S(a));
        foreach (var a in c["alt"] as JsonArray ?? []) names.Add(S(a));
        names = names.Where(n => n.Length >= 3).Distinct().ToList();
        var ts = (c["times"] as JsonArray ?? []).Select(x => Secs(S(x))).ToList();
        foreach (var cl in claims.OfType<JsonObject>())
        {
            var text = S(cl["claim"]);
            if (!names.Any(n => text.Contains(n, StringComparison.Ordinal))) continue;
            var tt = (cl["times"] as JsonArray ?? []).Select(x => Secs(S(x))).OrderBy(x => x).ToList();
            if (tt.Count == 0) continue;
            for (int t = tt[0]; t <= tt[^1]; t += 30) ts.Add(t);
            ts.Add(tt[^1]);
        }
        return ts.Distinct().OrderBy(x => x).ToList();
    }

    public static double Near(IReadOnlyList<double> face, IReadOnlyList<int> chr, int window) =>
        face.Count == 0 ? 0 : face.Count(t => chr.Any(x => Math.Abs(t - x) <= window)) / (double)face.Count;

    /// <summary>
    /// The rows: samples = face -> sample times (seconds); cast = the entry's cast (c, role, faces); roster characters (id, en, aliases, alt, times); claims; looks = face -> look (for the row text).
    /// </summary>
    public static List<JsonObject> Check(Dictionary<int, List<double>> samples, JsonArray cast, JsonArray roster, JsonArray claims, Settings st, Dictionary<int, JsonObject>? looks = null)
    {
        var rows = new List<JsonObject>();
        var chars = roster.OfType<JsonObject>().GroupBy(c => S(c["id"])).ToDictionary(g => g.Key, g => g.First());
        var ct = new Dictionary<string, List<int>>();
        List<int> T(string id) => ct.TryGetValue(id, out var l) ? l : ct[id] = TimesOf(chars.GetValueOrDefault(id), claims);
        string Span(List<int> t) => t.Count == 0 ? "never" : $"{Clock(t[0])}-{Clock(t[^1])}";
        string FSpan(List<double> t) => t.Count == 0 ? "never" : $"{Clock(t.Min())}-{Clock(t.Max())} ({t.Count} samples)";
        string Look(int f) => looks != null && looks.TryGetValue(f, out var l) ? $" looks {S(l["gender"])} {S(l["age"])} {S(l["phrase"])}".TrimEnd() : "";
        var castL = cast.OfType<JsonObject>().ToList();
        var paired = new HashSet<int>();
        foreach (var c in castL) foreach (var f in c["faces"] as JsonArray ?? []) if (f is JsonValue v && v.TryGetValue<int>(out var fi)) paired.Add(fi);
        foreach (var c in castL)
        {
            var id = S(c["c"]); var tc = T(id);
            foreach (var fn in c["faces"] as JsonArray ?? [])
            {
                if (fn is not JsonValue fv || !fv.TryGetValue<int>(out var f) || !samples.TryGetValue(f, out var ft) || ft.Count == 0) continue;
                var near = Near(ft, tc, st.Window); var screen = ft.Max() - ft.Min();
                if (near >= st.MinNear || screen < st.MinScreen) continue;
                var best = castL.Select(o => S(o["c"])).Distinct().Select(o => (o, n: Near(ft, T(o), st.Window))).OrderByDescending(x => x.n).Take(3)
                    .Select(x => $"{x.o} {S(chars.GetValueOrDefault(x.o)?["en"])} {x.n:0.00}");
                var row = DescribeProblems.Row("check:span", "faces", "cast.face",
                    $"face {f}{Look(f)} is on screen {FSpan(ft)}, but {id} {S(chars.GetValueOrDefault(id)?["en"])} is in the story {Span(tc)}: near {near:0.00}; best fits: {string.Join("; ", best)}",
                    id, ["cast.face", "cast.same"]);
                row["face"] = f; row["near"] = Math.Round(near, 2); rows.Add(row);
            }
        }
        foreach (var c in castL.Where(c => (RoleLabels.IsLead(S(c["role"])) || S(c["role"]) == "main") && (c["faces"] as JsonArray ?? []).Count == 0))
        {
            var id = S(c["c"]); var tc = T(id); if (tc.Count == 0) continue;
            var fit = samples.Where(kv => !paired.Contains(kv.Key) && kv.Value.Count > 0).Select(kv => (f: kv.Key, n: Near(kv.Value, tc, st.Window))).Where(x => x.n >= st.FitNear).OrderByDescending(x => x.n).FirstOrDefault();
            if (fit.n < st.FitNear) continue;
            var row = DescribeProblems.Row("check:span-unpaired", "faces", "cast.face",
                $"{S(c["role"])} {id} {S(chars.GetValueOrDefault(id)?["en"])} has no face; unpaired face {fit.f}{Look(fit.f)} fits their span {Span(tc)}: near {fit.n:0.00}", id, ["cast.face"]);
            row["face"] = fit.f; row["near"] = Math.Round(fit.n, 2); rows.Add(row);
        }
        return rows;
    }

    /// <summary>Face sample times from the export's faces.json (rows {t, cluster}).</summary>
    public static Dictionary<int, List<double>> Samples(string facesJson)
    {
        var d = new Dictionary<int, List<double>>();
        if (!File.Exists(facesJson)) return d;
        if (JsonNode.Parse(File.ReadAllText(facesJson)) is not JsonArray a) return d;
        foreach (var x in a.OfType<JsonObject>())
            if (x["cluster"] is JsonValue cv && cv.TryGetValue<int>(out var c) && x["t"] is JsonValue tv && tv.TryGetValue<double>(out var t))
                (d.TryGetValue(c, out var l) ? l : d[c] = []).Add(t);
        return d;
    }
}
