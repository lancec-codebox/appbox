using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// The input gate before describe (owner's OCR sanity pass, REPORT-1 finding 3): a drama is skipped, with a recorded reason, when it is a clip under 10 minutes,
/// one episode of a TV series, a partial upload, a drama whose text is mostly junk, or one whose stated duration is wrong. An English track that is mostly junk
/// (watermark OCR such as 6tOonZfTyGU's "DRAHASHOP") is passed over for the readable Chinese text.
/// </summary>
public static class Gate
{
    public const string File = "gate.json";
    public const double MinSeconds = 600;
    public const double JunkShare = 0.5;

    public sealed record Result(bool Pass, List<string> Reasons, List<string> Notes, double Duration, double LastLine, JsonObject Tracks);

    static readonly Regex Episode = new(@"(?<![A-Za-z])(EP|Ep|ep|Episode)\s*\.?\s*\d{1,3}(?!\d)|第\s*[0-9一二三四五六七八九十百]+\s*[集话話]", RegexOptions.Compiled);
    static readonly Regex Whole = new(@"全集|全\d+集|大结局全|Full\s*(Episode|Movie|Version|Drama)|完整版|合集|1-\d+集", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex Partial = new(@"抢先看|搶先看|预告|預告|(?<![A-Za-z])Part\s*[1-9]\b|（上）|\(上\)|上集|上篇|trailer|preview|teaser", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","a","an","to","you","i","is","it","me","my","your","we","he","she","his","her","they","this","that","and","of","in","on","for","be","are","was","what",
        "do","don't","not","no","yes","so","will","have","can","with","at","all","just","why","how","who","him","them","our","if","but","am","i'm","it's","you're","there","here","get","go","know","want",
    };

    static string[] Words(string s) => Regex.Matches(s, @"[A-Za-z']+").Select(m => m.Value).ToArray();

    /// <summary>Share of lines of an English track that are junk: no common English word and either at most two words or a line repeated 3+ times (a watermark).</summary>
    public static double EnglishJunk(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return 1;
        var counts = lines.GroupBy(l => l.Trim()).ToDictionary(g => g.Key, g => g.Count());
        int junk = 0;
        foreach (var l in lines)
        {
            var w = Words(l);
            bool common = w.Any(Common.Contains);
            if (!common && (w.Length <= 2 || counts[l.Trim()] >= 3)) junk++;
        }
        return (double)junk / lines.Count;
    }

    /// <summary>Share of lines of a Chinese text that are junk: no Han character or a line repeated 5+ times.</summary>
    public static double ChineseJunk(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return 1;
        var counts = lines.GroupBy(l => l.Trim()).ToDictionary(g => g.Key, g => g.Count());
        return (double)lines.Count(l => !l.Any(c => c >= '㐀' && c <= '鿿') || counts[l.Trim()] >= 5) / lines.Count;
    }

    /// <summary>Whether an English cue file (cues.subs.en*.json) is junk: the story step then reads the Chinese text.</summary>
    public static bool JunkTrack(string cueFile)
    {
        if (!System.IO.File.Exists(cueFile)) return true;
        var texts = ((JsonNode.Parse(System.IO.File.ReadAllText(cueFile)) as JsonArray) ?? []).OfType<JsonObject>().Select(o => (string?)o["text"] ?? "").Where(t => t.Trim().Length > 0).ToList();
        return EnglishJunk(texts) >= JunkShare;
    }

    static double Secs(string clock) => clock.Split(':').Aggregate(0.0, (acc, x) => acc * 60 + int.Parse(x));

    /// <summary>Gates an export folder (manifest.json, text.zh.txt, subs.*.txt, cues.subs.*.json).</summary>
    public static Result Check(string dir)
    {
        var reasons = new List<string>(); var notes = new List<string>();
        var m = JsonNode.Parse(System.IO.File.ReadAllText(Path.Combine(dir, "manifest.json"))) as JsonObject ?? throw new ArgumentException(dir + ": no manifest.json");
        var title = (string?)m["youtube"]?["title"] ?? "";
        double duration = (double?)m["durationSeconds"] ?? 0;
        var zh = Roster.ReadLines(Path.Combine(dir, "text.zh.txt"));
        var tracks = new JsonObject();
        double last = 0; bool readableEn = false;
        foreach (var f in Directory.GetFiles(dir, "subs.*.txt").OrderBy(f => f, StringComparer.Ordinal))
        {
            var lines = Roster.ReadLines(f); if (lines.Count == 0) continue;
            var name = Path.GetFileName(f); bool en = name.StartsWith("subs.en", StringComparison.Ordinal);
            double junk = en ? EnglishJunk(lines.Select(l => l.Text).ToList()) : ChineseJunk(lines.Select(l => l.Text).ToList());
            tracks[name] = new JsonObject { ["lines"] = lines.Count, ["junk"] = Math.Round(junk, 2) };
            if (en) { if (junk >= JunkShare) notes.Add($"{name}: {junk:P0} junk lines: the Chinese text is read instead"); else readableEn = true; }
            last = Math.Max(last, Secs(lines[^1].Clock));
        }
        double zhJunk = ChineseJunk(zh.Select(l => l.Text).ToList());
        tracks["text.zh.txt"] = new JsonObject { ["lines"] = zh.Count, ["junk"] = Math.Round(zhJunk, 2) };
        if (zh.Count > 0) last = Math.Max(last, Secs(zh[^1].Clock));
        if (!readableEn && (zh.Count < 20 || zhJunk >= JunkShare)) reasons.Add($"junk text: no readable English track and the Chinese text has {zh.Count} lines, {zhJunk:P0} junk");
        if (duration <= 0) reasons.Add("no duration");
        else if (last > duration + 60) reasons.Add($"wrong duration: {duration:0} s stated, lines run to {last:0} s");
        double length = Math.Max(duration, last);
        if (length < MinSeconds) reasons.Add($"clip: {length:0} s, under {MinSeconds / 60:0} minutes");
        if (Episode.IsMatch(title) && !Whole.IsMatch(title)) reasons.Add($"TV-series episode: \"{Episode.Match(title).Value}\" in the title");
        if (Partial.IsMatch(title)) reasons.Add($"partial upload: \"{Partial.Match(title).Value}\" in the title");
        else if (duration >= MinSeconds && last > 0 && last < duration * 0.6) reasons.Add($"partial upload: the text stops at {last:0} s of {duration:0} s");
        return new Result(reasons.Count == 0, reasons, notes, duration, last, tracks);
    }

    public static JsonObject ToJson(Result r) => new()
    {
        ["v"] = 1, ["pass"] = r.Pass, ["reasons"] = new JsonArray(r.Reasons.Select(x => (JsonNode?)x).ToArray()), ["notes"] = new JsonArray(r.Notes.Select(x => (JsonNode?)x).ToArray()),
        ["durationSeconds"] = r.Duration, ["lastLineSeconds"] = r.LastLine, ["tracks"] = r.Tracks,
    };
}
