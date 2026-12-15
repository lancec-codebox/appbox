using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.138 the story step (owner, 2026-12-02: "Let's try a whole text call"): the claims of the whole drama in one call, the facts the plot summary is written from. <see cref="BuildPrompt"/> writes
/// story/prompt.md from the export folder and its roster.checked.json: the lines of the whole drama in ONE language (owner: "We certainly don't need the English and Chinese"): the uploader's English
/// when there is an English track, else our burned-in Chinese, else speech recognition. <see cref="Check"/> checks a reply's times against those lines. Only local files.
/// </summary>
public static class Story
{
    public const string Folder = "story";
    public const int MinClaims = 5;
    static readonly System.Text.RegularExpressions.Regex MetaClaim = new(@"\b(subtitle|subtitles|transcript|the (provided|supplied) (lines|text)|track is|corrupted|garbled|unreadable)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    static string Clock(double s) { int t = (int)Math.Max(0, s); return $"{t / 3600}:{t / 60 % 60:D2}:{t % 60:D2}"; }

    /// <summary>The lines the story prompt shows, in one language: (clock, text) and which language it is.</summary>
    public static (List<(string Clock, string Text)> Lines, string Language) Lines(string dir) { var (l, lang) = TimedLines(dir); return (l.Select(x => (Clock(x.T), x.Text)).ToList(), lang); }

    static (List<(double T, string Text)> Lines, string Language) TimedLines(string dir)
    {
        var cues = Chunks.AllCues(dir);
        var enFile = Directory.GetFiles(dir, "cues.subs.en*.json").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
        // the uploader's English track is u when it is the first track (Chunks orders English first)
        if (enFile != null && Gate.JunkTrack(enFile)) enFile = null;   // an English track that is mostly junk (watermark OCR) is passed over for the Chinese text (gate)
        char letter = enFile != null ? 'u' : cues.Any(c => c.Id[0] == 'o') ? 'o' : 'a';
        var lang = letter == 'u' ? "the uploader's English subtitles" : letter == 'o' ? "the Chinese subtitles on screen" : "Chinese speech recognition, which can mishear names";
        return (cues.Where(c => c.Id[0] == letter).OrderBy(c => c.Start).Select(c => (c.Start, c.Text)).ToList(), lang);
    }

    /// <summary>
    /// Who is on screen, by name (owner: "the downsized scene frames might be interesting there as well": first in words): the sampled faces (faces.json) named by the faces call's answer
    /// (faces/checked.json), a row each time the set changes; a face the answer does not name is "someone".
    /// </summary>
    public static List<(double T, string Text)> OnScreen(string dir)
    {
        var map = Path.Combine(dir, "faces", "checked.json"); if (!File.Exists(map)) return [];
        var roster = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, Roster.CheckedFile)))!;
        var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        var who = ((JsonNode.Parse(File.ReadAllText(map))?["faces"] as JsonArray) ?? []).OfType<JsonObject>().ToDictionary(f => (int)f["face"]!, f => names.GetValueOrDefault((string)f["c"]!, "someone"));
        var rows = new List<(double T, string Text)>(); string last = "";
        foreach (var (t, clusters) in Chunks.FacesAt(dir))
        {
            var set = string.Join(", ", clusters.Select(c => who.GetValueOrDefault(c, "someone")).Distinct());
            if (set != last) rows.Add((t, $"(on screen: {set})")); last = set;
        }
        return rows;
    }

    /// <param name="withFrames">Also the face-scene frames of describe faces-frames (frames/index.json) inline at their moments, each captioned with who is boxed (owner: "a sporadic set"; "try with the face scenes first"): writes story/prompt.json (message blocks) beside prompt.md.</param>
    public static string BuildPrompt(string dir, bool withFrames = false)
    {
        var roster = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, Roster.CheckedFile))) as JsonObject ?? throw new ArgumentException($"{dir}: no {Roster.CheckedFile}");
        var (lines, lang) = TimedLines(dir); var screen = OnScreen(dir);
        var pf = PromptFile.Load("story");
        var sb = new StringBuilder();
        sb.AppendLine(pf.Text("intro").TrimEnd()).AppendLine();
        sb.AppendLine(pf.Fill("roster", ("premise", (string?)roster["premise"]?["en"] ?? ""), ("characters", Chunks.RosterLines(roster))).TrimEnd()).AppendLine();
        sb.AppendLine(pf.Fill("lines", ("count", lines.Count.ToString()), ("language", lang), ("screen", screen.Count == 0 ? "" : " Rows like `(on screen: Chu Ruoxue, Fu Lingsheng)` say who is seen on screen from then on (face recognition on frames sampled about every 4 s, named by an earlier step); the person speaking is often, not always, on screen.")).TrimEnd()).AppendLine();
        // the frames: (t, file, who is boxed), from frames/index.json and the faces call's answer
        var frames = new List<(double T, string File, string Who)>();
        var fi = Path.Combine(dir, "frames", "index.json"); var map = Path.Combine(dir, "faces", "checked.json");
        if (withFrames && File.Exists(fi))
        {
            var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
            var who = File.Exists(map) ? ((JsonNode.Parse(File.ReadAllText(map))?["faces"] as JsonArray) ?? []).OfType<JsonObject>().ToDictionary(f => (int)f["face"]!, f => names.GetValueOrDefault((string)f["c"]!, "someone")) : [];
            foreach (var x in ((JsonNode.Parse(File.ReadAllText(fi)) as JsonArray) ?? []).OfType<JsonObject>()) frames.Add(((double)x["t"]!, (string)x["file"]!, who.GetValueOrDefault((int)x["face"]!, $"face {x["face"]}")));
        }
        var blocks = new JsonArray();
        var rows = lines.Select(l => (l.T, O: 1, l.Text, File: (string?)null)).Concat(screen.Select(r => (r.T, O: 0, r.Text, File: (string?)null)))
            .Concat(frames.Select(f => (f.T, O: -1, Text: $"(picture: {f.Who} boxed in red)", File: (string?)f.File))).OrderBy(x => x.T).ThenBy(x => x.O);
        foreach (var r in rows)
        {
            sb.AppendLine($"[{Clock(r.T)}] {r.Text}");
            if (r.File != null) { blocks.Add(new JsonObject { ["type"] = "text", ["text"] = sb.ToString() }); sb.Clear(); blocks.Add(new JsonObject { ["type"] = "image", ["path"] = $"../frames/{r.File}" }); }
        }
        sb.AppendLine();
        sb.AppendLine(pf.Text("rules").TrimEnd()).AppendLine();
        sb.AppendLine(pf.Text("answer").TrimEnd());
        Directory.CreateDirectory(Path.Combine(dir, Folder));
        if (blocks.Count > 0)
        {
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = sb.ToString() });
            TextFile.WriteAllText(Path.Combine(dir, Folder, "prompt.json"), blocks.ToJsonString(Roster.Pretty));
            var all = string.Concat(blocks.Select(b => (string?)b!["type"] == "text" ? (string)b["text"]! : $"[image {b["path"]}]" + Environment.NewLine));
            var mf = Path.Combine(dir, Folder, "prompt.frames.md"); TextFile.WriteAllText(mf, all); return Path.Combine(dir, Folder, "prompt.json");
        }
        var file = Path.Combine(dir, Folder, "prompt.md"); TextFile.WriteAllText(file, sb.ToString());
        return file;
    }

    /// <summary>Checks a reply: claims with times at the shown lines (a time between lines counts when a line starts within 2 s of it); returns the claims and a readable list.</summary>
    public static Chunks.Result Check(string dir, string reply)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var (lines, _) = Lines(dir);
        var secs = lines.Select(l => l.Clock.Split(':').Aggregate(0, (acc, x) => acc * 60 + int.Parse(x))).ToHashSet();
        bool Near(string clock) { try { var s = clock.Split(':').Aggregate(0, (acc, x) => acc * 60 + int.Parse(x)); return Enumerable.Range(-2, 5).Any(d => secs.Contains(s + d)); } catch (FormatException) { return false; } }
        var a = Roster.ParseReply(reply);
        if (a == null) { errors.Add("no JSON object in the reply"); return new Chunks.Result(new JsonObject(), errors, notes, ""); }
        var claims = new JsonArray(); var sb = new StringBuilder(); int bad = 0;
        foreach (var c in (a["claims"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var text = (string?)c["claim"] ?? ""; if (text.Length == 0) continue;
            var times = (c["times"] as JsonArray)?.Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList() ?? [];
            var off = times.Where(t => !Near(t)).ToList(); bad += off.Count;
            if (off.Count > 0) notes.Add($"\"{(text.Length > 50 ? text.Head(50) + "..." : text)}\": time(s) at no line: {string.Join(", ", off)}");
            if (text.Any(ch => ch >= '㐀' && ch <= '鿿')) notes.Add($"\"{(text.Length > 50 ? text.Head(50) + "..." : text)}\": Chinese in the claim");
            claims.Add(new JsonObject { ["claim"] = text, ["times"] = new JsonArray(times.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) });
            sb.AppendLine($"- [{string.Join(", ", times)}] {text}");
        }
        // REPORT-1: {"claims": []} after 4-6 s (oL3rq4X0f6o) and 1-claim answers on junk text (6tOonZfTyGU) are no answer: the driver tries again or stops
        var meta = claims.Select(c => (string)c!["claim"]!).Where(t => MetaClaim.IsMatch(t)).ToList();
        if (claims.Count == 0) errors.Add("no claims");
        else if (claims.Count < MinClaims) errors.Add($"only {claims.Count} claim(s) (at least {MinClaims}): no answer");
        else if (claims.Count < 20) notes.Add($"only {claims.Count} claims");
        foreach (var m in meta) errors.Add($"a claim about the text, not the story: \"{(m.Length > 80 ? m.Head(80) + "..." : m)}\"");
        return new Chunks.Result(new JsonObject { ["v"] = 1, ["claims"] = claims, ["stats"] = new JsonObject { ["claims"] = claims.Count, ["timesAtNoLine"] = bad } }, errors, notes, sb.ToString());
    }
}
