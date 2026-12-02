using System.Globalization;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.138 a character's face from when the character speaks (owner, 2026-12-02: "It should find the time when the actor is speaking and match that with shots where they are on screen";
/// "It should only look at images to pick an image for the actors thumbnail on the site").
/// <para>Whoever writes the entry reads only the text track and lists, for each lead, the times of lines that character speaks. Here, for each such line, the main face clusters on screen
/// during it (cast/faces.json: a face per keyframe with its cluster) are counted. A character's face is the cluster most often on screen while the character speaks, measured against how often
/// that cluster is on screen during any line (a lead who is on screen all the time is not everybody's face). Each cluster goes to one character at most, the strongest pairs first.</para>
/// </summary>
public static class SpeakerFaces
{
    public sealed record Face(double T, int Cluster);
    public sealed record Line(double Start, double End);
    /// <summary>One character's result: <paramref name="Lines"/> its lines with a face on screen, the best cluster's share of them, that cluster's share of all lines, and the runner-up's lift (its share less its share of all lines).</summary>
    public sealed record Match(int? Cluster, string Confidence, int Lines, double Share, double Base, double Second);

    /// <summary>"1:02:03", "62:03", "[0:01:02]" or a number of seconds; null when it is none of these.</summary>
    public static double? Seconds(JsonNode? n)
    {
        if (n is JsonValue v && v.TryGetValue<double>(out var d)) return d;
        var s = (n as JsonValue)?.ToString().Trim().Trim('[', ']'); if (string.IsNullOrEmpty(s)) return null;
        var p = s.Split(':'); double t = 0;
        foreach (var x in p) { if (!double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var k)) return null; t = t * 60 + k; }
        return p.Length is >= 1 and <= 3 ? t : null;
    }

    /// <summary>The line of the text track that starts at <paramref name="t"/> (within 1.5 s; the closest), or null.</summary>
    public static Line? LineAt(IReadOnlyList<Line> track, double t)
    {
        Line? best = null; double bd = 1.5;
        foreach (var l in track) { var d = Math.Abs(l.Start - t); if (d <= bd) { bd = d; best = l; } }
        return best;
    }

    /// <summary>The main clusters with a face on screen during a line (keyframes within the line, half a second either side); null when no face was seen then at all.</summary>
    static HashSet<int>? OnScreen(IReadOnlyList<Face> faces, Line l)
    {
        double a = l.Start - 0.5, b = l.End + 0.5; HashSet<int>? set = null;
        foreach (var f in faces) if (f.T >= a && f.T <= b) (set ??= []).Add(f.Cluster);
        return set;
    }

    /// <summary>
    /// The face of each character: <paramref name="speaks"/> lists, per character key, the start times of lines it speaks. Faces are only those of the main clusters.
    /// "strong": at least 4 lines with a face seen, the cluster on screen in at least half of them, 0.2 more often than during any line (its lift), and a lift 0.15 above the next cluster's; "weak": the best there is short of that; "none": too few lines or no cluster ahead of its usual rate.
    /// </summary>
    public static Dictionary<string, Match> Assign(IReadOnlyDictionary<string, IReadOnlyList<double>> speaks, IReadOnlyList<Line> track, IReadOnlyList<Face> faces)
    {
        faces = faces.OrderBy(f => f.T).ToList();
        // how often each cluster is on screen during any line of the drama (the base rate)
        int seen = 0; var baseCount = new Dictionary<int, int>();
        foreach (var l in track) { var s = OnScreen(faces, l); if (s == null) continue; seen++; foreach (var c in s) baseCount[c] = baseCount.GetValueOrDefault(c) + 1; }
        double Base(int c) => seen == 0 ? 0 : baseCount.GetValueOrDefault(c) / (double)seen;
        var stats = new Dictionary<string, (int N, Dictionary<int, int> Count)>();
        foreach (var (who, times) in speaks)
        {
            int n = 0; var count = new Dictionary<int, int>(); var used = new HashSet<Line>();
            foreach (var t in times)
            {
                if (LineAt(track, t) is not { } l || !used.Add(l)) continue;
                if (OnScreen(faces, l) is not { } s) continue;
                n++; foreach (var c in s) count[c] = count.GetValueOrDefault(c) + 1;
            }
            stats[who] = (n, count);
        }
        // the strongest pairs first: each cluster to one character
        var pairs = stats.SelectMany(kv => kv.Value.Count.Select(c => (Who: kv.Key, Cluster: c.Key, Share: kv.Value.N == 0 ? 0 : c.Value / (double)kv.Value.N)))
            .Where(p => p.Share - Base(p.Cluster) > 0).OrderByDescending(p => p.Share - Base(p.Cluster)).ThenByDescending(p => p.Share).ToList();
        var res = new Dictionary<string, Match>(); var taken = new HashSet<int>();
        foreach (var p in pairs)
        {
            if (res.ContainsKey(p.Who) || taken.Contains(p.Cluster)) continue;
            var (n, count) = stats[p.Who];
            // the runner-up by the same measure (how much more often than usual it is on screen while this character speaks): a face that is on screen all the time is no runner-up
            double second = count.Where(c => c.Key != p.Cluster).Select(c => c.Value / (double)n - Base(c.Key)).DefaultIfEmpty(0).Max();
            double lift = p.Share - Base(p.Cluster);
            bool strong = n >= 4 && p.Share >= 0.5 && lift >= 0.2 && lift - second >= 0.15;
            res[p.Who] = new Match(p.Cluster, strong ? "strong" : "weak", n, Math.Round(p.Share, 2), Math.Round(Base(p.Cluster), 2), Math.Round(second, 2));
            taken.Add(p.Cluster);
        }
        foreach (var (who, (n, _)) in stats) if (!res.ContainsKey(who)) res[who] = new Match(null, "none", n, 0, 0, 0);
        return res;
    }
}
