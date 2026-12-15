using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.138 step 1 of the entry pipeline (design: drama-index designs/entry-pipeline.md): the drama in pieces of about 10 minutes, each with about 90 s of context on both sides.
/// <see cref="Build"/> writes one whole prompt per piece from the export folder (every source's cues with ids: o = burned-in OCR, a = speech recognition, u/v/w = the uploader's tracks) and the
/// checked roster and the faces on screen. chunk-4 (owner, 2026-12-02: "we should just have a bunch of pairings of faces to characters and plot claims or something. There would be no more
/// lines"): per piece the model says which character each face is (with the cues that show it) and writes claims; <see cref="Check"/> checks a piece, <see cref="Join"/> turns all pieces into
/// one vote per face and one list of claims. Earlier: chunk-1 bilingual lines (the on-demand translation, commit c6faf78), chunk-2/3 a speaker per line (commit acb6542). Only local files.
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

    /// <summary>The Chinese lines to show when there is no English track: the burned-in subtitles read by OCR, unless OCR found only a few captions (titles, name cards) and speech
    /// recognition has three times as many lines (2026-12-03, A7JJrtF9JRw: 13 OCR captions against 2170 ASR lines left every face with no dialogue).</summary>
    public static char BaseOf(List<Cue> cues) { int o = cues.Count(c => c.Id[0] == 'o'), a = cues.Count(c => c.Id[0] == 'a'); return o > 0 && o * 3 >= a ? 'o' : 'a'; }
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
        foreach (var t in tracks) sources.Add(t.Lang == "en-ocr" ? $"  - {t.Letter}: English subtitles burned into the picture, read by OCR (words can run together; a line can repeat as it fades)"
            : $"  - {t.Letter}: the uploader's {(t.Lang.StartsWith("en") ? "English" : t.Lang.StartsWith("zh") ? "Chinese" : t.Lang)} subtitles (written by people; a cue may sit a line early or late; English ones may use other names for the characters)");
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
            sb.AppendLine(pf.Fill("rules", ("coreStart", Sec(p.CoreStart)), ("coreEnd", Sec(p.CoreEnd))).TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("answer", ("piece", p.N.ToString())).TrimEnd());
            var file = Path.Combine(dir, Folder, $"{p.N:D2}.prompt.md");
            TextFile.WriteAllText(file, sb.ToString());
            index.Add(new JsonObject { ["piece"] = p.N, ["start"] = p.Start, ["end"] = p.End, ["coreStart"] = p.CoreStart, ["coreEnd"] = p.CoreEnd, ["cues"] = mine.Count, ["promptChars"] = sb.Length });
        }
        TextFile.WriteAllText(Path.Combine(dir, Folder, "pieces.json"), new JsonObject { ["v"] = 1, ["promptVersion"] = pf.Version, ["minutes"] = minutes, ["overlap"] = overlap, ["pieces"] = index }.ToJsonString(Roster.Pretty));
        return pieces;
    }

    public sealed record Result(JsonObject Checked, List<string> Errors, List<string> Notes, string Readable);

    static readonly Dictionary<string, int> Weight = new() { ["high"] = 2, ["low"] = 1 };

    /// <summary>
    /// Checks a model's reply for piece <paramref name="n"/>: each pairing (a face, a roster id or "?", the cues that show it, how sure) must name a face seen in the piece's core, a roster id and cues
    /// of this piece. Reported for review: the pairings with their cues' text, the core's faces nobody paired (with how often they were seen), the claims with their times.
    /// </summary>
    public static Result Check(string dir, int n, string reply)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var idx = Json(Path.Combine(dir, Folder, "pieces.json"));
        var pj = ((JsonArray)idx["pieces"]!).OfType<JsonObject>().FirstOrDefault(x => (int)x["piece"]! == n) ?? throw new ArgumentException($"no piece {n}");
        var p = new Piece(n, (double)pj["start"]!, (double)pj["end"]!, (double)pj["coreStart"]!, (double)pj["coreEnd"]!);
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        var cues = AllCues(dir).Where(c => c.End > p.Start && c.Start < p.End).ToDictionary(c => c.Id);
        var seen = FacesAt(dir).Where(f => f.T >= p.CoreStart && f.T < p.CoreEnd).SelectMany(f => f.Clusters).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        var a = Roster.ParseReply(reply);
        if (a == null) { errors.Add("no JSON object in the reply"); return new Result(new JsonObject(), errors, notes, ""); }
        if ((int?)a["piece"] != n) notes.Add($"piece is {a["piece"]}, expected {n}");
        List<string> Ids(JsonNode? x, string what)
        {
            var ids = (x as JsonArray)?.Select(i => (string?)i ?? "").Where(i => i.Length > 0).ToList() ?? []; var ok = ids.Where(cues.ContainsKey).ToList();
            if (ok.Count < ids.Count) notes.Add($"{what}: cue(s) not in this piece: {string.Join(", ", ids.Except(ok))}");
            return ok;
        }
        var pairs = new JsonArray(); var paired = new HashSet<int>();
        foreach (var f in (a["faces"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (f["face"] is not JsonValue fv || !fv.TryGetValue<int>(out var face)) { notes.Add("a pairing without a face number: dropped"); continue; }
            var c = (string?)f["c"] ?? "?"; var sure = (string?)f["sure"] ?? "low";
            if (!seen.ContainsKey(face)) { notes.Add($"face {face}: not seen in this piece's core: dropped"); continue; }
            if (c != "?" && !names.ContainsKey(c)) { notes.Add($"face {face}: \"{c}\" is not in the roster: \"?\""); c = "?"; }
            if (!Weight.ContainsKey(sure)) { notes.Add($"face {face}: sure \"{sure}\" (high or low): low"); sure = "low"; }
            if (!paired.Add(face)) { notes.Add($"face {face}: paired twice: the first kept"); continue; }
            var ids = Ids(f["cues"], $"face {face}");
            pairs.Add(new JsonObject { ["face"] = face, ["c"] = c, ["sure"] = sure, ["seen"] = seen[face], ["cues"] = new JsonArray(ids.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["times"] = new JsonArray(ids.Select(x => (JsonNode?)JsonValue.Create(Clock(cues[x].Start))).ToArray()) });
        }
        if (pairs.Count == 0) notes.Add("no face paired");
        var claims = new JsonArray();
        foreach (var c in (a["claims"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var ids = Ids(c["cues"], $"claim \"{Trunc((string?)c["claim"] ?? "", 50)}\"");
            claims.Add(new JsonObject { ["claim"] = (string?)c["claim"] ?? "", ["cues"] = new JsonArray(ids.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["times"] = new JsonArray(ids.Select(x => (JsonNode?)JsonValue.Create(Clock(cues[x].Start))).ToArray()), ["at"] = ids.Count > 0 ? Math.Round(ids.Min(x => cues[x].Start), 1) : p.CoreStart });
        }
        if (claims.Count == 0) notes.Add("no claims");
        var unpaired = seen.Where(kv => !paired.Contains(kv.Key)).OrderByDescending(kv => kv.Value).ToList();
        var res = new JsonObject
        {
            ["v"] = 1, ["piece"] = n, ["core"] = new JsonArray(p.CoreStart, p.CoreEnd), ["faces"] = pairs, ["claims"] = claims,
            ["stats"] = new JsonObject { ["facesSeen"] = seen.Count, ["paired"] = pairs.Count, ["unknown"] = pairs.Count(x => (string?)x!["c"] == "?"), ["claims"] = claims.Count, ["unpaired"] = new JsonArray(unpaired.Select(kv => (JsonNode?)JsonValue.Create($"{kv.Key}:{kv.Value}")).ToArray()) },
        };
        // for review: each pairing with the text of its cues (and the uploader's English beside them), then the faces nobody paired, then the claims
        var english = cues.Values.Where(c => c.Id[0] is 'u' or 'v' or 'w').ToList();
        string Show(string id) { var c = cues[id]; var en = string.Join(" ", english.Where(u => (u.Start + u.End) / 2 >= c.Start - 0.3 && (u.Start + u.End) / 2 <= c.End + 0.3).Select(u => u.Text)); return $"{id} [{Clock(c.Start)}] {c.Text}" + (en.Length > 0 && c.Id[0] is 'o' or 'a' ? $" ({en})" : ""); }
        var sb = new StringBuilder();
        sb.AppendLine($"Faces seen in {Clock(p.CoreStart)}-{Clock(p.CoreEnd)}: {string.Join(", ", seen.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} ({kv.Value})"))}");
        foreach (var x in pairs.OfType<JsonObject>())
        {
            var c = (string)x["c"]!;
            sb.AppendLine($"face {x["face"],-3} -> {c,-3} {(names.TryGetValue(c, out var nm) ? nm : "not in the roster"),-14} ({x["sure"]}, seen {x["seen"]}x)");
            foreach (var id in ((JsonArray)x["cues"]!).Select(i => (string)i!)) sb.AppendLine("      " + Show(id));
        }
        if (unpaired.Count > 0) sb.AppendLine($"not paired: {string.Join(", ", unpaired.Select(kv => $"face {kv.Key} ({kv.Value}x)"))}");
        sb.AppendLine().AppendLine("Claims:");
        foreach (var c in claims.OfType<JsonObject>()) sb.AppendLine($"- {c["claim"]} [{string.Join(", ", ((JsonArray)c["times"]!).Select(x => (string)x!))}]");
        return new Result(res, errors, notes, sb.ToString());
    }

    /// <summary>
    /// All checked pieces into one answer: per face the votes for each character over the pieces (high counts 2, low 1), the winner and its share of the votes; and every claim in time order.
    /// Writes faces.characters.json, claims.json and a readable join.txt in the export folder; returns the readable text.
    /// </summary>
    public static string Join(string dir)
    {
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        var screen = FacesAt(dir).SelectMany(f => f.Clusters).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        var pieces = Directory.GetFiles(Path.Combine(dir, Folder), "??.checked.json").Select(f => Json(f)).Where(x => x["faces"] != null).OrderBy(x => (int)x["piece"]!).ToList();
        var votes = new Dictionary<int, Dictionary<string, (int W, List<int> Pieces)>>();
        foreach (var pc in pieces)
            foreach (var f in ((JsonArray)pc["faces"]!).OfType<JsonObject>())
            {
                var face = (int)f["face"]!; var c = (string)f["c"]!; var w = Weight.GetValueOrDefault((string?)f["sure"] ?? "low", 1);
                var v = votes.TryGetValue(face, out var d) ? d : votes[face] = [];
                (int W, List<int> Pieces) cur = v.TryGetValue(c, out var e) ? e : (0, new List<int>()); cur.Pieces.Add((int)pc["piece"]!); v[c] = (cur.W + w, cur.Pieces);
            }
        var faces = new JsonArray(); var sb = new StringBuilder();
        JsonObject? TieBreak(int face) { var f = Path.Combine(dir, Folder, $"face_{face:D2}.checked.json"); return File.Exists(f) ? Json(f) : null; }
        sb.AppendLine($"{pieces.Count} piece(s). Faces (screen samples in the whole drama), the character each was paired with in the pieces (votes: high 2, low 1):");
        foreach (var face in screen.Keys.OrderByDescending(k => screen[k]))
        {
            var v = votes.GetValueOrDefault(face) ?? [];
            var ranked = v.OrderByDescending(kv => kv.Value.W).ToList(); int total = ranked.Sum(kv => kv.Value.W);
            var win = ranked.FirstOrDefault(); var share = total == 0 ? 0 : (double)win.Value.W / total;
            var tb = TieBreak(face);
            faces.Add(new JsonObject
            {
                ["face"] = face, ["screen"] = screen[face], ["character"] = tb != null ? (string?)tb["c"] : total == 0 ? null : win.Key, ["share"] = Math.Round(share, 2), ["votes"] = total,
                ["resolved"] = tb != null || (total >= 2 && share >= MinShare), ["tieBreak"] = tb?.DeepClone(),
                ["all"] = new JsonObject(ranked.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)new JsonObject { ["votes"] = kv.Value.W, ["pieces"] = new JsonArray(kv.Value.Pieces.Select(x => (JsonNode?)x).ToArray()) }))),
            });
            sb.AppendLine($"  face {face,-3} ({screen[face],4} samples): " + (total == 0 ? "never paired" : string.Join("; ", ranked.Select(kv => $"{kv.Key} {(names.TryGetValue(kv.Key, out var nm) ? nm : "?")} {kv.Value.W} (pieces {string.Join(",", kv.Value.Pieces)})"))) + (tb != null ? $"  => {tb["c"]} {(names.TryGetValue((string)tb["c"]!, out var tn) ? tn : "?")} (tie-break, {tb["sure"]})" : total > 0 ? $"  => {win.Key} {Math.Round(share * 100):0}%" + (total >= 2 && share >= MinShare ? "" : "  UNRESOLVED") : ""));
        }
        var claims = new JsonArray(pieces.SelectMany(pc => ((JsonArray)pc["claims"]!).OfType<JsonObject>().Select(c => (Piece: (int)pc["piece"]!, C: c))).OrderBy(x => (double?)x.C["at"] ?? 0)
            .Select(x => (JsonNode?)new JsonObject { ["piece"] = x.Piece, ["claim"] = (string)x.C["claim"]!, ["times"] = x.C["times"]!.DeepClone() }).ToArray());
        TextFile.WriteAllText(Path.Combine(dir, "faces.characters.json"), new JsonObject { ["v"] = 1, ["pieces"] = pieces.Count, ["faces"] = faces }.ToJsonString(Roster.Pretty));
        TextFile.WriteAllText(Path.Combine(dir, "claims.json"), new JsonObject { ["v"] = 1, ["claims"] = claims }.ToJsonString(Roster.Pretty));
        sb.AppendLine().AppendLine($"Claims ({claims.Count}):");
        foreach (var c in claims.OfType<JsonObject>()) sb.AppendLine($"- [{string.Join(", ", ((JsonArray)c["times"]!).Select(x => (string)x!))}] {c["claim"]}");
        TextFile.WriteAllText(Path.Combine(dir, "join.txt"), sb.ToString());
        return sb.ToString();
    }

    /// <summary>A face is settled by the vote when it has at least 2 votes and the winner has at least this share; otherwise the tie-breaker asks about it alone.</summary>
    public const double MinShare = 0.75;

    /// <summary>The roster as prompt lines: id | Chinese | English | names | titles | the uploader's English names | who.</summary>
    public static string RosterLines(JsonObject roster)
    {
        var chars = new StringBuilder();
        foreach (var c in ((JsonArray)roster["characters"]!).OfType<JsonObject>())
        {
            string Al(string kind) => string.Join(", ", ((JsonArray?)c["aliases"] ?? []).Where(x => (string?)x?["kind"] == kind).Select(x => (string)x!["zh"]!));
            var alt = string.Join(", ", ((JsonArray?)c["alt"] ?? []).Select(x => (string)x!));
            chars.AppendLine($"- {c["id"]} | {((string?)c["zh"] is { Length: > 0 } z ? z : "-")} | {c["en"]} | names: {(Al("name") is { Length: > 0 } n ? n : "-")} | titles: {(Al("title") is { Length: > 0 } t ? t : "-")} | uploader's English: {(alt.Length > 0 ? alt : "-")} | {c["who"]}");
        }
        return chars.ToString().TrimEnd();
    }

    /// <summary>
    /// The tie-breaker (owner, 2026-12-02: "We can try adding the tie breakers, if its cheap to run"): for each face the join left unresolved (fewer than 2 votes, or the winner under
    /// <see cref="MinShare"/>) that was seen at least <paramref name="minSamples"/> times, one small prompt (chunks/face_NN.prompt.md): the scenes around the moments it was seen (8 s either side,
    /// overlapping windows joined, at most 12 scenes spread over the drama), the faces the vote already settled, and the question who it is. Needs faces.characters.json (describe chunks-join).
    /// </summary>
    public static List<int> FaceAsk(string dir, int minSamples = 10)
    {
        var joined = Json(Path.Combine(dir, "faces.characters.json"));
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        var rows = ((JsonArray)joined["faces"]!).OfType<JsonObject>().ToList();
        bool Settled(JsonObject f) => (int)f["votes"]! >= 2 && (double)f["share"]! >= MinShare;
        var known = rows.Where(f => Settled(f) && (string?)f["character"] is { } c && c != "?").Select(f => $"face {f["face"]} = {f["character"]} {names.GetValueOrDefault((string)f["character"]!, "?")}").ToList();
        var ask = rows.Where(f => !Settled(f) && (int)f["screen"]! >= minSamples).Select(f => (int)f["face"]!).ToList();
        var cues = AllCues(dir); var faces = FacesAt(dir); var tracks = Tracks(dir); var pf = PromptFile.Load("face");
        var sources = new List<string>();
        if (cues.Any(c => c.Id[0] == 'o')) sources.Add("  - o: burned-in subtitles read by OCR");
        if (cues.Any(c => c.Id[0] == 'a')) sources.Add("  - a: speech recognition (can mishear names)");
        foreach (var t in tracks) sources.Add(t.Lang == "en-ocr" ? $"  - {t.Letter}: English subtitles on screen, read by OCR" : $"  - {t.Letter}: the uploader's {(t.Lang.StartsWith("en") ? "English" : t.Lang)} subtitles");
        foreach (var face in ask)
        {
            var at = faces.Where(f => f.Clusters.Contains(face)).Select(f => f.T).ToList();
            var wins = new List<(double A, double B)>();
            foreach (var t in at) { if (wins.Count > 0 && t - 8 <= wins[^1].B) wins[^1] = (wins[^1].A, t + 8); else wins.Add((t - 8, t + 8)); }
            if (wins.Count > 12) wins = Enumerable.Range(0, 12).Select(i => wins[(int)Math.Round(i * (wins.Count - 1) / 11.0)]).Distinct().ToList();
            var sb = new StringBuilder();
            sb.AppendLine(pf.Text("intro").TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("roster", ("premise", (string?)roster["premise"]?["en"] ?? ""), ("characters", RosterLines(roster))).TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("scenes", ("face", face.ToString()), ("samples", at.Count.ToString()), ("known", known.Count == 0 ? "none" : string.Join("; ", known)), ("sources", string.Join("\n", sources))).TrimEnd()).AppendLine();
            foreach (var (a, b) in wins)
            {
                sb.AppendLine($"### Scene at {Clock(a + 8)}");
                var entries = cues.Where(c => c.End > a && c.Start < b).Select(c => (T: c.Start, O: 1, Text: $"{c.Id} {Sec(c.Start)}-{Sec(c.End)} {c.Text}"))
                    .Concat(faces.Where(f => f.T >= a && f.T <= b).Select(f => (T: f.T, O: 0, Text: $"f {Sec(f.T)} faces {string.Join(", ", f.Clusters)}")));
                foreach (var e in entries.OrderBy(e => e.T).ThenBy(e => e.O)) sb.AppendLine(e.Text);
                sb.AppendLine();
            }
            sb.AppendLine(pf.Fill("rules", ("face", face.ToString())).TrimEnd()).AppendLine();
            sb.AppendLine(pf.Fill("answer", ("face", face.ToString())).TrimEnd());
            TextFile.WriteAllText(Path.Combine(dir, Folder, $"face_{face:D2}.prompt.md"), sb.ToString());
        }
        return ask;
    }

    /// <summary>Checks a tie-breaker reply for <paramref name="face"/>: the face, a roster id or "?", cues that exist, how sure. The join uses the checked answer in place of the vote.</summary>
    public static Result FaceCheck(string dir, int face, string reply)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        var cues = AllCues(dir).ToDictionary(c => c.Id);
        var a = Roster.ParseReply(reply);
        if (a == null) { errors.Add("no JSON object in the reply"); return new Result(new JsonObject(), errors, notes, ""); }
        if ((int?)a["face"] != face) errors.Add($"face is {a["face"]}, expected {face}");
        var c = (string?)a["c"] ?? "?"; if (c != "?" && !names.ContainsKey(c)) { notes.Add($"\"{c}\" is not in the roster: \"?\""); c = "?"; }
        var sure = (string?)a["sure"] ?? "low"; if (!Weight.ContainsKey(sure)) sure = "low";
        var ids = (a["cues"] as JsonArray)?.Select(x => (string?)x ?? "").Where(cues.ContainsKey).ToList() ?? [];
        var res = new JsonObject { ["face"] = face, ["c"] = c, ["sure"] = sure, ["cues"] = new JsonArray(ids.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["times"] = new JsonArray(ids.Select(x => (JsonNode?)JsonValue.Create(Clock(cues[x].Start))).ToArray()) };
        var text = $"face {face} -> {c} {(names.TryGetValue(c, out var nm) ? nm : "not in the roster")} ({sure})\n" + string.Join("\n", ids.Select(x => $"      {x} [{Clock(cues[x].Start)}] {cues[x].Text}")) + "\n";
        return new Result(res, errors, notes, text);
    }

    /// <summary>
    /// The faces call (faces-2 since 2026-12-03: every face a different person; faces-1 owner, 2026-12-02: "do the face pairing as a single piece with inline images perhaps"; "strip the text down ... We certainly don't need the English and Chinese"):
    /// one prompt for the whole drama, written as message blocks to faces/prompt.json (text, and images by path) with a readable faces/prompt.md. Per main face, most seen first: its crops
    /// sheet (the export's images/sheet_N.jpg, shrunk with ffmpeg to <paramref name="imageWidth"/> px wide into faces/), then up to <paramref name="scenes"/> scenes spread over the drama around
    /// moments it was seen (<paramref name="window"/> s either side), the lines in ONE language: the uploader's English when there is an English track, else our burned-in Chinese, else speech
    /// recognition. Returns the faces in the prompt.
    /// </summary>
    public static List<int> FacesPrompt(string dir, int scenes = 4, double window = 6, int imageWidth = 330, string ffmpeg = "ffmpeg")
    {
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var faces = FacesAt(dir); var cues = AllCues(dir); var tracks = Tracks(dir);
        var en = tracks.FirstOrDefault(t => t.Lang.StartsWith("en"));
        char letter = en.File != null ? en.Letter : BaseOf(cues);
        var lines = cues.Where(c => c.Id[0] == letter).OrderBy(c => c.Start).ToList();
        var language = en.File != null ? (en.Lang == "en-ocr" ? "the English subtitles on screen (read by OCR: words can run together)" : "the uploader's English subtitles") : letter == 'o' ? "the Chinese subtitles on screen" : "Chinese speech recognition, which can mishear names";
        var seen = faces.SelectMany(f => f.Clusters).GroupBy(c => c).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => (Face: g.Key, N: g.Count())).ToList();
        var pf = PromptFile.Load("faces");
        var outDir = Path.Combine(dir, "faces"); Directory.CreateDirectory(outDir);
        // full scenes (owner: "show the full scene ... with the face bounding box"): frames/index.json from describe faces-frames; then a frame per scene instead of the crops sheet
        var frameIndex = File.Exists(Path.Combine(dir, "frames", "index.json")) ? ((JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "frames", "index.json"))) as JsonArray) ?? []).OfType<JsonObject>().ToDictionary(x => ((int)x["face"]!, Math.Round((double)x["t"]!, 1)), x => (string)x["file"]!) : null;
        var blocks = new JsonArray(); var text = new StringBuilder(); var md = new StringBuilder();
        void Flush() { if (text.Length > 0) { blocks.Add(new JsonObject { ["type"] = "text", ["text"] = text.ToString() }); md.Append(text); text.Clear(); } }
        text.AppendLine(pf.Text("intro").TrimEnd()).AppendLine();
        text.AppendLine(pf.Fill("roster", ("premise", (string?)roster["premise"]?["en"] ?? ""), ("characters", RosterLines(roster))).TrimEnd()).AppendLine();
        text.AppendLine(pf.Fill("faces", ("language", language)).TrimEnd()).AppendLine();
        foreach (var (face, n) in seen)
        {
            text.AppendLine(pf.Fill("face", ("face", face.ToString()), ("samples", n.ToString())).TrimEnd());
            var sheet = Path.Combine(dir, "images", $"sheet_{face}.jpg");
            if (frameIndex == null && File.Exists(sheet))
            {
                var small = Path.Combine(outDir, $"sheet_{face}.jpg");
                using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", "-i", sheet, "-vf", $"scale={imageWidth}:-2", "-q:v", "5", small]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!)
                { var err = p.StandardError.ReadToEnd(); p.WaitForExit(); if (p.ExitCode != 0) throw new InvalidOperationException("ffmpeg: " + err.Trim()); }
                Flush(); blocks.Add(new JsonObject { ["type"] = "image", ["path"] = $"sheet_{face}.jpg" });   // relative to prompt.json md.AppendLine($"[image faces/sheet_{face}.jpg]");
            }
            var at = faces.Where(f => f.Clusters.Contains(face)).Select(f => f.T).ToList();
            var pick = ScenePicks(at, scenes);
            var wins = new List<(double A, double B, double? Frame)>();
            if (frameIndex != null) wins = pick.Select(t => (t - window, t + window, (double?)t)).ToList();   // a picture per scene: no joining
            else foreach (var t in pick) { if (wins.Count > 0 && t - window <= wins[^1].B) wins[^1] = (wins[^1].A, t + window, null); else wins.Add((t - window, t + window, null)); }
            foreach (var (a, b, fr) in wins)
            {
                if (fr is { } ft && frameIndex!.TryGetValue((face, Math.Round(ft, 1)), out var file)) { Flush(); blocks.Add(new JsonObject { ["type"] = "image", ["path"] = $"../frames/{file}" }); md.AppendLine($"[image frames/{file}: face {face} boxed in red at {Clock(ft)}]"); }
                var rows = lines.Where(c => c.Start >= a && c.Start < b).Select(c => (T: c.Start, O: 1, Line: $"[{Clock(c.Start)}] {c.Text}"))
                    .Concat(faces.Where(f => f.T >= a && f.T < b).Select(f => (T: f.T, O: 0, Line: $"[{Clock(f.T)}] (faces {string.Join(", ", f.Clusters)})")));
                foreach (var r in rows.OrderBy(r => r.T).ThenBy(r => r.O)) text.AppendLine(r.Line);
                text.AppendLine("...");
            }
            text.AppendLine();
        }
        text.AppendLine(pf.Text("rules").TrimEnd()).AppendLine();
        text.AppendLine(pf.Text("answer").TrimEnd());
        Flush();
        TextFile.WriteAllText(Path.Combine(outDir, "prompt.json"), blocks.ToJsonString(Roster.Pretty));
        TextFile.WriteAllText(Path.Combine(outDir, "prompt.md"), md.ToString());
        return seen.Select(s => s.Face).ToList();
    }

    /// <summary>Up to <paramref name="scenes"/> moments spread evenly over a face's sample times (all of them when there are few).</summary>
    public static List<double> ScenePicks(List<double> at, int scenes) => at.Count <= scenes ? at : Enumerable.Range(0, scenes).Select(i => at[(int)Math.Round(i * (at.Count - 1) / (double)(scenes - 1))]).Distinct().ToList();

    /// <summary>Checks the faces call's reply: each pairing a face seen in the drama, a roster id or "?"; one per face. Returns the pairings (faces/checked.json is written by the command) and a table.</summary>
    public static Result FacesCheck(string dir, string reply)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        var seen = FacesAt(dir).SelectMany(f => f.Clusters).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        var a = Roster.ParseReply(reply);
        if (a == null) { errors.Add("no JSON object in the reply"); return new Result(new JsonObject(), errors, notes, ""); }
        var pairs = new JsonArray(); var done = new HashSet<int>(); var sb = new StringBuilder();
        foreach (var f in (a["faces"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (f["face"] is not JsonValue fv || !fv.TryGetValue<int>(out var face)) { notes.Add("a pairing without a face number: dropped"); continue; }
            if (!seen.ContainsKey(face)) { notes.Add($"face {face}: never seen: dropped"); continue; }
            if (!done.Add(face)) { notes.Add($"face {face}: paired twice: the first kept"); continue; }
            var c = (string?)f["c"] ?? "?"; if (c != "?" && !names.ContainsKey(c)) { notes.Add($"face {face}: \"{c}\" is not in the roster: \"?\""); c = "?"; }
            var sure = (string?)f["sure"] is "high" ? "high" : "low";
            var times = (f["times"] as JsonArray)?.Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList() ?? [];
            var pair = new JsonObject { ["face"] = face, ["c"] = c, ["sure"] = sure, ["seen"] = seen[face], ["times"] = new JsonArray(times.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) };
            // faces-3 (owner 2026-12-03: "every once in a while they have the same person or even twins play in a drama ... the one exceptional case where we would assign two people to
            // the same face"): `also` is a second character this face plays, when the story shows it
            if ((string?)f["also"] is { Length: > 0 } also && also != "?")
            {
                if (c == "?" || also == c) notes.Add($"face {face}: also \"{also}\" without a first character of its own: dropped");
                else if (!names.ContainsKey(also)) notes.Add($"face {face}: also \"{also}\" is not in the roster: dropped");
                else pair["also"] = also;
            }
            pairs.Add(pair);
            sb.AppendLine($"face {face,-3} -> {c,-3} {(names.TryGetValue(c, out var nm) ? nm : "not in the roster"),-28} ({sure}, seen {seen[face]}x) {string.Join(", ", times)}");
        }
        foreach (var kv in seen.Where(kv => !done.Contains(kv.Key)).OrderByDescending(kv => kv.Value)) { notes.Add($"face {kv.Key} ({kv.Value}x): not paired"); }
        // a second character that another face already is: that face is them, so the `also` goes
        foreach (var p in pairs.OfType<JsonObject>().Where(p => p["also"] != null).ToList())
            if (pairs.OfType<JsonObject>().Any(o => o != p && (string)o["c"]! == (string)p["also"]!)) { notes.Add($"face {p["face"]}: also {p["also"]}, who is another face: dropped"); p.Remove("also"); }
            else sb.AppendLine($"face {p["face"]} also plays {p["also"]} {names[(string)p["also"]!]}");
        // 0.13.142 (owner 2026-12-03: "The describe step should assume that different groups are in fact different people"): one face group per character. When the model gives
        // a character two or more groups, the group seen most keeps the name and the others become "?" (2026-12-03, NQ6Wav17WsI: faces 19 and 18 were other people, r50 0.35 and 0.05).
        foreach (var dup in pairs.OfType<JsonObject>().Where(p => (string)p["c"]! != "?").GroupBy(p => (string)p["c"]!).Where(g => g.Count() > 1))
            foreach (var p in dup.OrderByDescending(p => (int)p["seen"]!).Skip(1))
            {
                notes.Add($"face {p["face"]} ({p["seen"]}x): also named {dup.Key} {(names.TryGetValue(dup.Key, out var dn) ? dn : "")}, whose group is face {dup.OrderByDescending(x => (int)x["seen"]!).First()["face"]}: different groups are different people, so \"?\"");
                p["c"] = "?"; p["sure"] = "low"; p["was"] = dup.Key;
            }
        if (pairs.OfType<JsonObject>().Any(p => p["was"] != null))
        {
            sb.Clear();
            foreach (var p in pairs.OfType<JsonObject>()) { var c = (string)p["c"]!; sb.AppendLine($"face {p["face"],-3} -> {c,-3} {(names.TryGetValue(c, out var nm) ? nm : "not in the roster"),-28} ({p["sure"]}, seen {p["seen"]}x) {string.Join(", ", (p["times"] as JsonArray)!.Select(x => (string?)x))}{(p["was"] is { } w ? $"  (named {w} by the model; another group has that name)" : "")}"); }
        }
        return new Result(new JsonObject { ["v"] = 1, ["faces"] = pairs }, errors, notes, sb.ToString());
    }

    static string Trunc(string s, int n) => s.Length <= n ? s : s.Head(n) + "...";
}
