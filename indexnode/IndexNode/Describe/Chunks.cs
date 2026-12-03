using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.138 step 1 of the entry pipeline (design: drama-index designs/entry-pipeline.md; owner, 2026-12-02: "During the chunks step, we should be generating the reconciled dual language subtitles with
/// attempted speaker attribution"; "the reconciliation should be able to create lines"; "use the existing line from the subs if its accurate to save on output tokens"): the drama in pieces of about
/// 10 minutes, each with about 90 s of context on both sides. <see cref="Build"/> writes one whole prompt per piece from the export folder (every source's cues with ids: o = burned-in OCR,
/// a = speech recognition, u/v/w = the uploader's tracks) and the checked roster; a model answers each with compact rows and claims; <see cref="Check"/> expands the rows into lines (time, Chinese,
/// English, speaker) and checks them. Only local files: no store read.
/// </summary>
public static class Chunks
{
    public const string Folder = "chunks";
    public sealed record Cue(string Id, double Start, double End, string Text);
    public sealed record Piece(int N, double Start, double End, double CoreStart, double CoreEnd);

    static string One(string t) => Regex.Replace(t, @"\s+", " ").Trim();
    static string Sec(double s) => s.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
    static string Clock(double s) { int t = (int)Math.Max(0, s); return $"{t / 3600}:{t / 60 % 60:D2}:{t % 60:D2}"; }
    static bool HasHan(string? s) => s != null && s.Any(c => c >= '㐀' && c <= '鿿');

    static List<ShapeCue> Load(string file) => !File.Exists(file) ? [] :
        ((JsonNode.Parse(File.ReadAllText(file)) as JsonArray) ?? []).OfType<JsonObject>().Select(o => new ShapeCue((double)o["start"]!, (double)o["end"]!, (string?)o["text"] ?? (string?)o["zh"] ?? "")).ToList();

    /// <summary>The uploader's tracks in the export folder (cues.subs.&lt;lang&gt;.json), English first: (letter, language, file).</summary>
    static List<(char Letter, string Lang, string File)> Tracks(string dir) =>
        Directory.GetFiles(dir, "cues.subs.*.json").Select(f => (Lang: Path.GetFileNameWithoutExtension(f)["cues.subs.".Length..], File: f))
            .OrderBy(t => t.Lang.StartsWith("en") ? 0 : 1).ThenBy(t => t.Lang, StringComparer.Ordinal).Take(3).Select((t, i) => ("uvw"[i], t.Lang, t.File)).ToList();

    /// <summary>Every cue of the drama with its id: o1.. burned-in OCR, a1.. speech recognition, u1.. v1.. w1.. the uploader's tracks; each source numbered in time order.</summary>
    public static List<Cue> AllCues(string dir)
    {
        var res = new List<Cue>();
        void Add(char src, IEnumerable<ShapeCue> cs) { int i = 0; foreach (var c in cs.OrderBy(c => c.Start)) if (One(c.Text).Length > 0) res.Add(new Cue($"{src}{++i}", c.Start, c.End, One(c.Text))); }
        Add('o', Load(Path.Combine(dir, "cues.ocr.json")));
        Add('a', Load(Path.Combine(dir, "cues.asr.json")));
        foreach (var t in Tracks(dir)) Add(t.Letter, Load(t.File));
        return res;
    }

    /// <summary>The pieces: cores of <paramref name="minutes"/> back to back (a last core under 2 minutes joins the one before), each widened by <paramref name="overlap"/> seconds of context on both sides.</summary>
    public static List<Piece> Pieces(double duration, double minutes = 10, double overlap = 90)
    {
        var len = minutes * 60; var res = new List<Piece>();
        for (double s = 0; s < duration; s += len)
        {
            var e = Math.Min(duration, s + len);
            if (duration - e > 0 && duration - e < 120) e = duration;   // a short tail joins this piece
            res.Add(new Piece(res.Count, Math.Max(0, s - overlap), Math.Min(duration, e + overlap), s, e));
            if (e >= duration) break;
        }
        return res;
    }

    static JsonObject Json(string file) => JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new ArgumentException(file + " is not a JSON object");

    /// <summary>Writes chunks/NN.prompt.md for every piece and chunks/pieces.json; needs the export folder's cue files and roster.checked.json.</summary>
    public static List<Piece> Build(string dir, double minutes = 10, double overlap = 90)
    {
        var manifest = Json(Path.Combine(dir, "manifest.json"));
        var rosterFile = Path.Combine(dir, Roster.CheckedFile);
        if (!File.Exists(rosterFile)) throw new ArgumentException($"{dir}: no {Roster.CheckedFile} (the roster step comes first)");
        var roster = Json(rosterFile);
        var duration = (double?)manifest["durationSeconds"] ?? throw new ArgumentException("manifest.json has no durationSeconds");
        var cues = AllCues(dir); var tracks = Tracks(dir);
        var pf = PromptFile.Load("chunk");
        var chars = new StringBuilder();
        foreach (var c in ((JsonArray)roster["characters"]!).OfType<JsonObject>())
        {
            string Al(string kind) => string.Join(", ", ((JsonArray?)c["aliases"] ?? []).Where(x => (string?)x?["kind"] == kind).Select(x => (string)x!["zh"]!));
            var alt = string.Join(", ", ((JsonArray?)c["alt"] ?? []).Select(x => (string)x!));
            chars.AppendLine($"- {c["id"]} | {((string?)c["zh"] is { Length: > 0 } z ? z : "-")} | {c["en"]} | names: {(Al("name") is { Length: > 0 } n ? n : "-")} | titles: {(Al("title") is { Length: > 0 } t ? t : "-")} | uploader's English: {(alt.Length > 0 ? alt : "-")} | {c["who"]}");
        }
        var sources = new List<string>();
        if (cues.Any(c => c.Id[0] == 'o')) sources.Add("  - o: burned-in subtitles read by OCR (the words on screen: the right characters, but OCR can misread one, and on-screen titles or signs show up too)");
        if (cues.Any(c => c.Id[0] == 'a')) sources.Add("  - a: speech recognition (what was heard: it covers speech nobody wrote on screen, but it mishears names and can pick up music or noise)");
        foreach (var t in tracks) sources.Add($"  - {t.Letter}: the uploader's {(t.Lang.StartsWith("en") ? "English" : t.Lang.StartsWith("zh") ? "Chinese" : t.Lang)} subtitles (written by people; a cue may sit a line early or late; English ones may use other names for the characters)");
        var pieces = Pieces(duration, minutes, overlap);
        Directory.CreateDirectory(Path.Combine(dir, Folder));
        var index = new JsonArray();
        foreach (var p in pieces)
        {
            var mine = cues.Where(c => c.End > p.Start && c.Start < p.End).OrderBy(c => c.Start).ThenBy(c => c.Id[0]).ToList();
            var sb = new StringBuilder();
            sb.AppendLine(pf.Text("intro").TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("roster", ("premise", (string?)roster["premise"]?["en"] ?? ""), ("characters", chars.ToString().TrimEnd())).TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("cues", ("pieceStart", Sec(p.Start)), ("pieceEnd", Sec(p.End)), ("coreStart", Sec(p.CoreStart)), ("coreEnd", Sec(p.CoreEnd)), ("sources", string.Join("\n", sources))).TrimEnd()).AppendLine();
            foreach (var c in mine) sb.AppendLine($"{c.Id} {Sec(c.Start)}-{Sec(c.End)} {c.Text}");
            sb.AppendLine();
            sb.AppendLine(pf.Fill("rules", ("coreStart", Sec(p.CoreStart)), ("coreEnd", Sec(p.CoreEnd))).TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("answer", ("piece", p.N.ToString())).TrimEnd());
            var file = Path.Combine(dir, Folder, $"{p.N:D2}.prompt.md");
            File.WriteAllText(file, sb.ToString());
            index.Add(new JsonObject { ["piece"] = p.N, ["start"] = p.Start, ["end"] = p.End, ["coreStart"] = p.CoreStart, ["coreEnd"] = p.CoreEnd, ["cues"] = mine.Count, ["promptChars"] = sb.Length });
        }
        File.WriteAllText(Path.Combine(dir, Folder, "pieces.json"), new JsonObject { ["v"] = 1, ["promptVersion"] = pf.Version, ["minutes"] = minutes, ["overlap"] = overlap, ["pieces"] = index }.ToJsonString(Roster.Pretty));
        return pieces;
    }

    public sealed record Result(JsonObject Checked, List<string> Errors, List<string> Notes, string Readable);

    /// <summary>Expands and checks a model's reply for piece <paramref name="n"/>: the rows become lines (time, Chinese, English, speaker, the cues they came from), the claims get their times.</summary>
    public static Result Check(string dir, int n, string reply)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var idx = Json(Path.Combine(dir, Folder, "pieces.json"));
        var pj = ((JsonArray)idx["pieces"]!).OfType<JsonObject>().FirstOrDefault(x => (int)x["piece"]! == n) ?? throw new ArgumentException($"no piece {n}");
        var p = new Piece(n, (double)pj["start"]!, (double)pj["end"]!, (double)pj["coreStart"]!, (double)pj["coreEnd"]!);
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var rchars = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToList();
        var ids = rchars.Select(c => (string)c["id"]!).ToHashSet();
        var names = rchars.ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        // the uploader's other names for a character, swapped for ours in kept uploader lines (owner: our English uses the romanized Chinese names)
        var swaps = rchars.SelectMany(c => ((JsonArray?)c["alt"] ?? []).Select(x => ((string)x!, (string)c["en"]!))).Where(x => !x.Item1.Equals(x.Item2, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.Item1.Length).ToList();
        string Swap(string en) { foreach (var (a, b) in swaps) en = Regex.Replace(en, @"\b" + Regex.Escape(a) + @"\b", b, RegexOptions.IgnoreCase); return en; }
        var all = AllCues(dir);
        var cues = all.Where(c => c.End > p.Start && c.Start < p.End).ToDictionary(c => c.Id);
        var a = Roster.ParseReply(reply);
        if (a == null) { errors.Add("no JSON object in the reply"); return new Result(new JsonObject(), errors, notes, ""); }
        if ((int?)a["piece"] != n) notes.Add($"piece is {a["piece"]}, expected {n}");
        List<string> Ids(JsonNode? x) => x is JsonArray arr ? arr.Select(i => (string?)i ?? "").Where(i => i.Length > 0).ToList() : x is JsonValue v && v.TryGetValue<string>(out var one) ? [one] : [];
        var lines = new List<JsonObject>(); int kOnly = 0, kWithE = 0, full = 0, outside = 0, unknownIds = 0;
        var rows = (a["lines"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (rows.Count == 0) errors.Add("no lines");
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i]; var label = $"line {i + 1}";
            var s = (string?)r["s"] ?? "?"; if (s != "?" && !ids.Contains(s)) { notes.Add($"{label}: speaker \"{s}\" is not in the roster: \"?\""); s = "?"; }
            double start, end; string zh; List<string> from; string? en = (string?)r["en"]; List<string>? enFrom = null; string form;
            if (r["k"] != null)
            {
                from = Ids(r["k"]); var bad = from.Where(x => !cues.ContainsKey(x)).ToList();
                if (bad.Count > 0) { unknownIds += bad.Count; notes.Add($"{label}: cue(s) not in this piece: {string.Join(", ", bad)}"); from = from.Except(bad).ToList(); }
                if (from.Count == 0) { notes.Add($"{label}: no usable cue: dropped"); continue; }
                var ks = from.Select(x => cues[x]).ToList();
                start = ks.Min(c => c.Start); end = ks.Max(c => c.End); zh = string.Join("", ks.Where(c => c.Id[0] is 'o' or 'a' || HasHan(c.Text)).Select(c => c.Text));
                form = "k";
            }
            else if (r["t"] is JsonArray t && t.Count == 2)
            {
                start = (double)t[0]!; end = (double)t[1]!; zh = (string?)r["zh"] ?? ""; from = Ids(r["from"]); form = "t";
                var bad = from.Where(x => !cues.ContainsKey(x)).ToList(); if (bad.Count > 0) { unknownIds += bad.Count; notes.Add($"{label}: from cue(s) not in this piece: {string.Join(", ", bad)}"); }
                if (end < start) { notes.Add($"{label}: ends before it starts: swapped"); (start, end) = (end, start); }
            }
            else { notes.Add($"{label}: neither \"k\" nor \"t\": dropped"); continue; }
            if (r["e"] != null)
            {
                enFrom = Ids(r["e"]); var bad = enFrom.Where(x => !cues.ContainsKey(x) || x[0] is 'o' or 'a').ToList();
                if (bad.Count > 0) { unknownIds += bad.Count; notes.Add($"{label}: \"e\" cue(s) not an uploader cue of this piece: {string.Join(", ", bad)}"); enFrom = enFrom.Except(bad).ToList(); }
                if (enFrom.Count > 0) en = Swap(string.Join(" ", enFrom.Select(x => cues[x].Text)));
            }
            if (form == "k") { if (enFrom is { Count: > 0 }) kWithE++; else kOnly++; } else full++;
            if (start < p.CoreStart - 1 || start > p.CoreEnd + 1) { outside++; continue; }   // context: another piece writes it
            if (string.IsNullOrWhiteSpace(en)) notes.Add($"{label} ({Sec(start)}): no English");
            else if (HasHan(en)) notes.Add($"{label} ({Sec(start)}): Chinese in the English");
            if (string.IsNullOrWhiteSpace(zh)) notes.Add($"{label} ({Sec(start)}): no Chinese");
            lines.Add(new JsonObject
            {
                ["start"] = Math.Round(start, 2), ["end"] = Math.Round(end, 2), ["zh"] = zh, ["en"] = en ?? "", ["speaker"] = s, ["from"] = new JsonArray(from.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                ["enFrom"] = enFrom is { Count: > 0 } ? new JsonArray(enFrom.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null, ["form"] = form,
            });
        }
        if (outside > 0) notes.Add($"{outside} line(s) start outside {Sec(p.CoreStart)}-{Sec(p.CoreEnd)} s: left to the next or previous piece");
        lines = lines.OrderBy(l => (double)l["start"]!).ToList();
        int overlaps = 0; for (int i = 1; i < lines.Count; i++) if ((double)lines[i]["start"]! < (double)lines[i - 1]["end"]! - 0.2) overlaps++;
        if (overlaps > 0) notes.Add($"{overlaps} line(s) overlap the one before by more than 0.2 s");
        // how much of what speech recognition heard in the core the lines cover (by time); recognition cues no line covers are listed (music, noise, or speech left out)
        var coreAsr = cues.Values.Where(c => c.Id[0] == 'a' && (c.Start + c.End) / 2 >= p.CoreStart && (c.Start + c.End) / 2 < p.CoreEnd).ToList();
        bool Covered(Cue c) => lines.Any(l => Math.Min((double)l["end"]!, c.End) - Math.Max((double)l["start"]!, c.Start) >= 0.5 * (c.End - c.Start));
        var uncovered = coreAsr.Where(c => !Covered(c)).ToList();
        double total = coreAsr.Sum(c => c.End - c.Start), cov = total <= 0 ? 1 : 1 - uncovered.Sum(c => c.End - c.Start) / total;
        var coreOcr = cues.Values.Where(c => c.Id[0] == 'o' && c.Start >= p.CoreStart && c.Start < p.CoreEnd).ToList();
        var unusedOcr = coreOcr.Where(c => !lines.Any(l => ((JsonArray)l["from"]!).Any(x => (string?)x == c.Id)) && !Covered(c)).ToList();
        var claims = new JsonArray();
        foreach (var c in (a["claims"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var cid = Ids(c["cues"]); var ok = cid.Where(cues.ContainsKey).ToList();
            if (ok.Count < cid.Count) notes.Add($"claim \"{Trunc((string?)c["claim"] ?? "", 50)}\": cue(s) not in this piece: {string.Join(", ", cid.Except(ok))}");
            claims.Add(new JsonObject { ["claim"] = (string?)c["claim"] ?? "", ["cues"] = new JsonArray(ok.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["times"] = new JsonArray(ok.Select(x => (JsonNode?)JsonValue.Create(Clock(cues[x].Start))).ToArray()) });
        }
        if (claims.Count == 0) notes.Add("no claims");
        var spoken = lines.GroupBy(l => (string)l["speaker"]!).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}");
        var stats = new JsonObject
        {
            ["lines"] = lines.Count, ["kept"] = kOnly, ["keptWithUploaderEnglish"] = kWithE, ["written"] = full, ["unknownSpeaker"] = lines.Count(l => (string)l["speaker"]! == "?"),
            ["speechCoverage"] = Math.Round(cov, 3), ["uncoveredSpeech"] = new JsonArray(uncovered.Select(c => (JsonNode?)JsonValue.Create(c.Id)).ToArray()),
            ["unusedOcr"] = new JsonArray(unusedOcr.Select(c => (JsonNode?)JsonValue.Create(c.Id)).ToArray()), ["unknownIds"] = unknownIds, ["speakers"] = string.Join(", ", spoken),
        };
        var res = new JsonObject { ["v"] = 1, ["piece"] = n, ["core"] = new JsonArray(p.CoreStart, p.CoreEnd), ["lines"] = new JsonArray(lines.Select(l => (JsonNode?)l).ToArray()), ["claims"] = claims, ["stats"] = stats };
        var sb = new StringBuilder();
        foreach (var l in lines) { var sp = (string)l["speaker"]!; sb.AppendLine($"[{Clock((double)l["start"]!)}] {sp,-3} {(names.TryGetValue(sp, out var nm) ? nm : "?"),-14} | {l["zh"]} | {l["en"]}"); }
        sb.AppendLine().AppendLine("Claims:");
        foreach (var c in claims.OfType<JsonObject>()) sb.AppendLine($"- {c["claim"]} [{string.Join(", ", ((JsonArray)c["times"]!).Select(x => (string)x!))}]");
        if (uncovered.Count > 0) { sb.AppendLine().AppendLine("Speech recognition no line covers:"); foreach (var c in uncovered) sb.AppendLine($"  {c.Id} [{Clock(c.Start)}] {c.Text}"); }
        if (unusedOcr.Count > 0) { sb.AppendLine().AppendLine("Burned-in text no line uses:"); foreach (var c in unusedOcr) sb.AppendLine($"  {c.Id} [{Clock(c.Start)}] {c.Text}"); }
        return new Result(res, errors, notes, sb.ToString());
    }

    static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "...";
}
