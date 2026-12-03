using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.138 step 1 of the entry pipeline (design: drama-index designs/entry-pipeline.md): the drama in pieces of about 10 minutes, each with about 90 s of context on both sides.
/// <see cref="Build"/> writes one whole prompt per piece from the export folder (every source's cues with ids: o = burned-in OCR, a = speech recognition, u/v/w = the uploader's tracks) and the
/// checked roster. chunk-2 (owner, 2026-12-02: "we should not conflate translation into this"; "what we want is figuring out ... which of the cast members corresponds to the people that we see
/// in the roles, and then ... the plot summary"): the model labels the existing cues with speakers as runs (the burned-in cues when there are any, else the recognition segments) and writes claims;
/// <see cref="Check"/> expands the runs into each character's speaking times. The bilingual lines of chunk-1 are the on-demand translation (commit c6faf78). Only local files: no store read.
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

    /// <summary>The sampled moments with faces (export's faces.json: [{t, cluster}]), clusters joined per moment.</summary>
    public static List<(double T, List<int> Clusters)> FacesAt(string dir)
    {
        var f = Path.Combine(dir, "faces.json"); if (!File.Exists(f)) return [];
        return ((JsonNode.Parse(File.ReadAllText(f)) as JsonArray) ?? []).OfType<JsonObject>().GroupBy(x => Math.Round((double)x["t"]!, 1))
            .Select(g => (g.Key, g.Select(x => (int)x["cluster"]!).Distinct().OrderBy(c => c).ToList())).OrderBy(x => x.Key).ToList();
    }

    static char BaseOf(List<Cue> cues) => cues.Any(c => c.Id[0] == 'o') ? 'o' : 'a';
    static int Num(string id) => int.TryParse(id[1..], out var n) ? n : -1;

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
        var baseLetter = BaseOf(cues);   // the cues to label: burned-in when there are any, else speech recognition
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
        // the main face clusters on screen at sampled frames (faces.json from the export): one `f` entry per sampled moment among the cues (owner: face hints)
        var faces = FacesAt(dir);
        var facesText = faces.Count == 0 ? "" : "Lines like `f 570.0 faces 3` say which faces were on screen at that moment: face recognition on frames sampled about every 4 s; a number is one person all through the drama, not yet tied to a name. The person speaking is often on screen but not always (the camera may show the listener). Use the faces to tell people apart and keep each person's lines together: a face that is on screen whenever someone is named or answered is probably that person, and a different face on screen at a change of speaker supports that change.\n";
        var pieces = Pieces(duration, minutes, overlap);
        Directory.CreateDirectory(Path.Combine(dir, Folder));
        var index = new JsonArray();
        foreach (var p in pieces)
        {
            var mine = cues.Where(c => c.End > p.Start && c.Start < p.End).OrderBy(c => c.Start).ThenBy(c => c.Id[0]).ToList();
            var sb = new StringBuilder();
            sb.AppendLine(pf.Text("intro").TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("roster", ("premise", (string?)roster["premise"]?["en"] ?? ""), ("characters", chars.ToString().TrimEnd())).TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("cues", ("pieceStart", Sec(p.Start)), ("pieceEnd", Sec(p.End)), ("coreStart", Sec(p.CoreStart)), ("coreEnd", Sec(p.CoreEnd)), ("sources", string.Join("\n", sources)), ("faces", facesText)).TrimEnd()).AppendLine();
            var entries = mine.Select(c => (T: c.Start, Order: 1, Text: $"{c.Id} {Sec(c.Start)}-{Sec(c.End)} {c.Text}"))
                .Concat(faces.Where(f => f.T >= p.Start && f.T < p.End).Select(f => (T: f.T, Order: 0, Text: $"f {Sec(f.T)} faces {string.Join(", ", f.Clusters)}")));
            foreach (var e in entries.OrderBy(e => e.T).ThenBy(e => e.Order)) sb.AppendLine(e.Text);
            sb.AppendLine();
            sb.AppendLine(pf.Fill("rules", ("coreStart", Sec(p.CoreStart)), ("coreEnd", Sec(p.CoreEnd)), ("base", baseLetter.ToString())).TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("answer", ("piece", p.N.ToString()), ("base", baseLetter.ToString())).TrimEnd());
            var file = Path.Combine(dir, Folder, $"{p.N:D2}.prompt.md");
            File.WriteAllText(file, sb.ToString());
            index.Add(new JsonObject { ["piece"] = p.N, ["start"] = p.Start, ["end"] = p.End, ["coreStart"] = p.CoreStart, ["coreEnd"] = p.CoreEnd, ["cues"] = mine.Count, ["promptChars"] = sb.Length });
        }
        File.WriteAllText(Path.Combine(dir, Folder, "pieces.json"), new JsonObject { ["v"] = 1, ["promptVersion"] = pf.Version, ["base"] = baseLetter.ToString(), ["minutes"] = minutes, ["overlap"] = overlap, ["pieces"] = index }.ToJsonString(Roster.Pretty));
        return pieces;
    }

    public sealed record Result(JsonObject Checked, List<string> Errors, List<string> Notes, string Readable);

    /// <summary>
    /// Expands and checks a model's reply for piece <paramref name="n"/>: the speaker runs become labelled cues (time, text, speaker) for the cues of the core; cues in no run are not speech.
    /// Reported: conflicts (a cue in two runs with different speakers), the core's base cues no run labels, how much of what speech recognition heard falls on labelled cues, each speaker's lines and seconds.
    /// </summary>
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
        var all = AllCues(dir); var baseLetter = ((string?)idx["base"] ?? BaseOf(all).ToString())[0];
        var cues = all.Where(c => c.End > p.Start && c.Start < p.End).ToDictionary(c => c.Id);
        var basis = cues.Values.Where(c => c.Id[0] == baseLetter).OrderBy(c => Num(c.Id)).ToList();
        var pos = basis.Select((c, i) => (c.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var a = Roster.ParseReply(reply);
        if (a == null) { errors.Add("no JSON object in the reply"); return new Result(new JsonObject(), errors, notes, ""); }
        if ((int?)a["piece"] != n) notes.Add($"piece is {a["piece"]}, expected {n}");
        var label = new string?[basis.Count]; int conflicts = 0, badRuns = 0;
        var runs = (a["runs"] as JsonArray) ?? [];
        if (runs.Count == 0) errors.Add("no runs");
        foreach (var r in runs)
        {
            string? sp, from, to;
            if (r is JsonArray ra && ra.Count >= 2) { sp = (string?)ra[0]; from = (string?)ra[1]; to = ra.Count > 2 ? (string?)ra[2] : from; }
            else if (r is JsonObject ro) { sp = (string?)ro["s"]; from = (string?)ro["from"]; to = (string?)ro["to"] ?? from; }
            else { badRuns++; continue; }
            sp ??= "?"; if (sp != "?" && !ids.Contains(sp)) { notes.Add($"run {from}-{to}: speaker \"{sp}\" is not in the roster: \"?\""); sp = "?"; }
            if (from == null || to == null || !pos.TryGetValue(from, out var i1) || !pos.TryGetValue(to, out var i2)) { badRuns++; notes.Add($"run {from}-{to}: not {baseLetter} cues of this piece"); continue; }
            if (i2 < i1) (i1, i2) = (i2, i1);
            for (int k = i1; k <= i2; k++) { if (label[k] != null && label[k] != sp) conflicts++; label[k] = sp; }
        }
        if (conflicts > 0) notes.Add($"{conflicts} cue(s) in two runs with different speakers (the later run kept)");
        bool InCore(Cue c) => c.Start >= p.CoreStart - 0.5 && c.Start < p.CoreEnd;
        var lines = new List<(Cue Cue, string Speaker)>(); var unlabelled = new List<Cue>();
        for (int k = 0; k < basis.Count; k++) if (InCore(basis[k])) { if (label[k] != null) lines.Add((basis[k], label[k]!)); else unlabelled.Add(basis[k]); }
        // how much of what speech recognition heard in the core falls on labelled cues (by time): the rest is speech left out, or noise
        var coreAsr = cues.Values.Where(c => c.Id[0] == 'a' && (c.Start + c.End) / 2 >= p.CoreStart && (c.Start + c.End) / 2 < p.CoreEnd).ToList();
        double Overlap(Cue c) => lines.Sum(l => Math.Max(0, Math.Min(l.Cue.End, c.End) - Math.Max(l.Cue.Start, c.Start)));
        var uncovered = baseLetter == 'a' ? coreAsr.Where(c => !lines.Any(l => l.Cue.Id == c.Id)).ToList() : coreAsr.Where(c => Overlap(c) < 0.3 * (c.End - c.Start)).ToList();
        double total = coreAsr.Sum(c => c.End - c.Start), cov = total <= 0 ? 1 : 1 - uncovered.Sum(c => c.End - c.Start) / total;
        var claims = new JsonArray();
        foreach (var c in (a["claims"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var cid = (c["cues"] as JsonArray)?.Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList() ?? []; var ok = cid.Where(cues.ContainsKey).ToList();
            if (ok.Count < cid.Count) notes.Add($"claim \"{Trunc((string?)c["claim"] ?? "", 50)}\": cue(s) not in this piece: {string.Join(", ", cid.Except(ok))}");
            claims.Add(new JsonObject { ["claim"] = (string?)c["claim"] ?? "", ["cues"] = new JsonArray(ok.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["times"] = new JsonArray(ok.Select(x => (JsonNode?)JsonValue.Create(Clock(cues[x].Start))).ToArray()) });
        }
        if (claims.Count == 0) notes.Add("no claims");
        var bySpeaker = lines.GroupBy(l => l.Speaker).OrderByDescending(g => g.Count()).ToList();
        var stats = new JsonObject
        {
            ["base"] = baseLetter.ToString(), ["baseCues"] = lines.Count + unlabelled.Count, ["labelled"] = lines.Count, ["unknownSpeaker"] = lines.Count(l => l.Speaker == "?"), ["notSpeech"] = unlabelled.Count,
            ["conflicts"] = conflicts, ["badRuns"] = badRuns, ["runs"] = runs.Count, ["speechCoverage"] = Math.Round(cov, 3),
            ["uncoveredSpeech"] = new JsonArray(uncovered.Select(c => (JsonNode?)JsonValue.Create(c.Id)).ToArray()),
            ["speakers"] = new JsonObject(bySpeaker.Select(g => KeyValuePair.Create(g.Key, (JsonNode?)new JsonObject { ["lines"] = g.Count(), ["seconds"] = Math.Round(g.Sum(l => l.Cue.End - l.Cue.Start), 1) }))),
        };
        var res = new JsonObject
        {
            ["v"] = 1, ["piece"] = n, ["core"] = new JsonArray(p.CoreStart, p.CoreEnd),
            ["lines"] = new JsonArray(lines.Select(l => (JsonNode?)new JsonObject { ["id"] = l.Cue.Id, ["start"] = Math.Round(l.Cue.Start, 2), ["end"] = Math.Round(l.Cue.End, 2), ["text"] = l.Cue.Text, ["speaker"] = l.Speaker }).ToArray()),
            ["notSpeech"] = new JsonArray(unlabelled.Select(c => (JsonNode?)JsonValue.Create(c.Id)).ToArray()), ["claims"] = claims, ["stats"] = stats,
        };
        // for a person's review: every base cue of the core in order with its speaker ("--": not speech) and, for reading, the uploader's English at that time
        var english = cues.Values.Where(c => c.Id[0] is 'u' or 'v' or 'w').ToList(); var faceAt = FacesAt(dir);
        var sb = new StringBuilder();
        foreach (var c in basis.Where(InCore))
        {
            var sp = lines.FirstOrDefault(l => l.Cue.Id == c.Id).Speaker; var mid = (c.Start + c.End) / 2;
            var en = string.Join(" ", english.Where(u => (u.Start + u.End) / 2 >= c.Start - 0.3 && (u.Start + u.End) / 2 <= c.End + 0.3).Select(u => u.Text));
            var fc = string.Join(",", faceAt.Where(f => f.T >= c.Start - 2 && f.T <= c.End + 2).SelectMany(f => f.Clusters).Distinct());
            sb.AppendLine($"[{Clock(c.Start)}] {c.Id,-5} {sp ?? "--",-3} {(sp != null && names.TryGetValue(sp, out var nm) ? nm : sp == "?" ? "?" : ""),-14} {(fc.Length > 0 ? "f" + fc : ""),-6} | {c.Text}" + (en.Length > 0 ? $" | {en}" : ""));
        }
        sb.AppendLine().AppendLine("Claims:");
        foreach (var c in claims.OfType<JsonObject>()) sb.AppendLine($"- {c["claim"]} [{string.Join(", ", ((JsonArray)c["times"]!).Select(x => (string)x!))}]");
        if (uncovered.Count > 0) { sb.AppendLine().AppendLine("Speech recognition heard, on no labelled cue:"); foreach (var c in uncovered) sb.AppendLine($"  {c.Id} [{Clock(c.Start)}] {c.Text}"); }
        return new Result(res, errors, notes, sb.ToString());
    }

    static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "...";
}
