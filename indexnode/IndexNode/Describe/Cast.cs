using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.138 the cast step (owner, 2026-12-02: "there is also roles assignment (i.e. M/L lead, villain (sometimes called second FL/ML), main cast)"): one prompt with the roster, the story claims and
/// numbers code worked out per character (face samples on screen from the faces step, lines that name them, claims that mention them), plus the uploader's description, credits and the comments
/// naming actors. The answer: per character a role, villain or not, an actor only from the uploader's words, one line on who they are. Writes cast/prompt.md; <see cref="Check"/> checks an answer.
/// </summary>
public static class Cast
{
    public const string Folder = "cast";
    /// <summary>X1: a repair-only role: the character stays in the roster and the claims but is left out of the entry's cast list (entryCast).</summary>
    public const string Extra = "extra";
    public static readonly string[] Roles = [RoleLabels.Lead, RoleLabels.SecondLead, "main", "supporting", "minor"];   // 2026-12-21: ungendered (owner); the gender is a private hint per row

    /// <summary>
    /// 0.13.172: after a same-person merge (window, fix-up or repair) the cast has exactly one row per character. Each id is redirected through gone
    /// (dropped id -> kept id); rows that share an id become one: the first row's text, the higher role (lower index in <see cref="Roles"/>), villain if either was,
    /// faces joined. Face rows (faces[].c) are redirected the same way. Returns the number of rows folded away.
    /// </summary>
    public static int Collapse(JsonArray cast, IReadOnlyDictionary<string, string>? gone, JsonArray? faces = null)
    {
        static string? Id(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static int Rank(string? r) { var i = Array.IndexOf(Roles, RoleLabels.Normalize(r) ?? ""); return i < 0 ? Roles.Length : i; }
        string? To(string? id) => id == null || gone == null ? id : Windowed.Redirect(gone, id) ?? id;
        if (faces != null) foreach (var f in faces.OfType<JsonObject>()) if (Id(f["c"]) is { } fc && To(fc) is { } t && t != fc) f["c"] = t;
        var keep = new Dictionary<string, JsonObject>(); var extra = new List<JsonObject>();
        foreach (var m in cast.OfType<JsonObject>())
        {
            var id = To(Id(m["c"])); if (id == null) continue;
            if (id != Id(m["c"])) m["c"] = id;
            if (!keep.TryGetValue(id, out var k)) { keep[id] = m; continue; }
            if (Rank(Id(m["role"])) < Rank(Id(k["role"]))) k["role"] = RoleLabels.Normalize(Id(m["role"]));
            if ((bool?)m["villain"] == true) k["villain"] = true;
            if (m["faces"] is JsonArray mf)
            {
                var kf = k["faces"] as JsonArray ?? (JsonArray)(k["faces"] = new JsonArray());
                foreach (var f in mf) if (!kf.Any(x => JsonNode.DeepEquals(x, f))) kf.Add(f?.DeepClone());
            }
            extra.Add(m);
        }
        foreach (var m in extra) cast.Remove(m);
        return extra.Count;
    }

    static JsonObject Json(string f) => JsonNode.Parse(File.ReadAllText(f)) as JsonObject ?? throw new ArgumentException(f + " is not a JSON object");

    /// <summary>Per roster id: face samples on screen, the faces, named lines, claims that mention the character.</summary>
    public static Dictionary<string, (int Screen, List<int> Faces, int Lines, int Claims)> Presence(string dir)
    {
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var chars = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToList();
        var samples = Chunks.FacesAt(dir).SelectMany(f => f.Clusters).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        var map = Path.Combine(dir, "faces", "checked.json");
        var faceOf = File.Exists(map) ? ((JsonArray?)Json(map)["faces"] ?? []).OfType<JsonObject>().Select(f => ((int)f["face"]!, (string)f["c"]!))
            .Concat(((JsonArray?)Json(map)["faces"] ?? []).OfType<JsonObject>().Where(f => f["also"] != null).Select(f => ((int)f["face"]!, (string)f["also"]!))).ToList() : [];   // faces-3: a face that plays two characters
        var claims = File.Exists(Path.Combine(dir, Story.Folder, "checked.json")) ? Summary.Claims(dir).Select(c => c.Text).ToList() : [];
        var res = new Dictionary<string, (int, List<int>, int, int)>();
        foreach (var c in chars)
        {
            var id = (string)c["id"]!; var en = (string?)c["en"] ?? ""; var zh = (string?)c["zh"] ?? "";
            var faces = faceOf.Where(x => x.Item2 == id).Select(x => x.Item1).ToList();
            int lines = (int?)c["named"]?["textLines"] ?? 0;
            int inClaims = en.Length == 0 ? 0 : claims.Count(t => t.Contains(en, StringComparison.OrdinalIgnoreCase) || (zh.Length > 0 && t.Contains(zh)));
            res[id] = (faces.Sum(f => samples.GetValueOrDefault(f)), faces, lines, inClaims);
        }
        return res;
    }

    static (string Description, string Credits, string Comments) Words(string dir)
    {
        var m = Json(Path.Combine(dir, "manifest.json"));
        var desc = ((string?)m["youtube"]?["description"] ?? "").Trim();
        var credits = string.Join(" | ", ((JsonArray?)m["credits"] ?? []).Select(x => (string?)x ?? ""));
        var cf = Path.Combine(dir, "comments.txt");
        return (desc, credits, File.Exists(cf) ? File.ReadAllText(cf).Trim() : "");
    }

    /// <summary>
    /// 2026-12-12: what an actor's name may be found in: the uploader's description, the credits, the filtered comments (comments.txt) AND every stored comment (comments.all.json, written by the
    /// export), folded and lower-cased. Before, only the filtered comments counted, so a lead named in an unusual comment was thrown away.
    /// </summary>
    public static string Haystack(string dir)
    {
        var (desc, credits, filtered) = Words(dir);
        var all = string.Join("\n", Leads.Load(dir).Select(c => c.Text));
        return Entry.Fold(desc + "\n" + credits + "\n" + filtered + "\n" + all).ToLowerInvariant();
    }

    /// <summary>2026-12-20 (7CBOAWY_G5E wrote 21 check:actor-unsupported rows for the model's literal "null"): the actor name, or null when the answer is no name (empty, "null", "none", "n/a", "unknown", a dash). The cast step's answer, the checks and the entry writer all read an actor through this.</summary>
    public static string? RealActor(string? actor)
    {
        var a = actor?.Trim().Trim('"', '\'', '`', ' ');
        if (string.IsNullOrEmpty(a)) return null;
        return a.ToLowerInvariant() is "null" or "none" or "n/a" or "na" or "nil" or "unknown" or "undefined" or "-" or "--" or "—" or "无" or "无名" ? null : a;
    }

    static readonly HashSet<string> SmallWords = new(StringComparer.OrdinalIgnoreCase) { "of", "the", "and", "a", "an", "to", "in", "on", "for" };

    /// <summary>2026-12-20 (owner: "Crown Prince", "Emperor", not "the crown prince" / "is the Emperor"): an English role or title written plain and title-cased: a leading "the ", "a ", "an ", "is ", "as " (and "is the", "as a") dropped, each word capitalised except of/the/and/a/an/to/in/on/for after the first, "'s" kept lower, words that already hold a capital past the first letter (McDonald, Mr.) and anything not a Latin word (Chinese) left as they are. A name with no article ("Lin Xia", "Secretary Wang") is only title-cased.</summary>
    public static string? TitleCase(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return s;
        var t = s.Trim();
        while (Regex.Match(t, @"^(?:is|as|the|an|a)\s+(?=\S)", RegexOptions.IgnoreCase) is { Success: true } m) t = t[m.Length..];
        var words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w.Length == 0 || !(w[0] is >= 'a' and <= 'z')) continue;   // already capital, a digit, a Chinese character or a bracket: kept
            if (i > 0 && SmallWords.Contains(w)) continue;
            words[i] = char.ToUpperInvariant(w[0]) + w[1..];
        }
        return string.Join(' ', words);
    }

    /// <summary>Whether the actor's name (folded, case-insensitive) stands in <paramref name="haystack"/> (<see cref="Haystack"/>).</summary>
    public static bool ActorSupported(string actor, string haystack) => haystack.Contains(Entry.Fold(actor.Trim()).ToLowerInvariant(), StringComparison.Ordinal);

    /// <summary>Problem rows (record, never refuse) for the cast step's actors that no description, credit or comment supports; no repair applies. The windowed flow's raw answer is run/cast.json.</summary>
    public static IEnumerable<JsonObject> ActorRows(string dir)
    {
        var f = Path.Combine(dir, "cast.json"); if (!File.Exists(f) || !File.Exists(Path.Combine(dir, "manifest.json"))) yield break;
        var hay = Haystack(dir); var names = Leads.CharacterNames(dir);
        foreach (var c in ((JsonNode.Parse(File.ReadAllText(f)) as JsonObject)?["cast"] as JsonArray ?? []).OfType<JsonObject>())
            if (RealActor((string?)c["actor"]) is { } ac && Leads.CharacterOf(ac, names) is { } hit)
                yield return DescribeProblems.Row("check:actor-is-character", "cast", "cast.actor", $"cast: actor \"{ac}\" of {(string?)c["c"]} is the character name {hit}", (string?)c["c"], [], null, "low");
            else if (RealActor((string?)c["actor"]) is { } a && !ActorSupported(a, hay))
                yield return DescribeProblems.Row("check:actor-unsupported", "cast", "cast.actor", $"cast: actor \"{a}\" of {(string?)c["c"]} is in no description, credit or comment", (string?)c["c"], [], null, "low");
    }

    public static string BuildPrompt(string dir)
    {
        var roster = Json(Path.Combine(dir, Roster.CheckedFile)); var pres = Presence(dir);
        var claims = File.Exists(Path.Combine(dir, Story.Folder, "checked.json")) ? Summary.Claims(dir) : [];
        var (desc, credits, comments) = Words(dir);
        var pf = PromptFile.Load("cast"); var sb = new StringBuilder();
        var lines = ((JsonArray)roster["characters"]!).OfType<JsonObject>().Select(c =>
        {
            var p = pres[(string)c["id"]!];
            return $"- {c["id"]} | {((string?)c["zh"] is { Length: > 0 } z ? z : "-")} | {c["en"]} | {c["who"]} | face on screen in {(p.Faces.Count == 0 ? "-" : p.Screen.ToString())} frames, named in {p.Lines} lines, in {p.Claims} facts";
        });
        sb.AppendLine(pf.Text("intro").TrimEnd()).AppendLine();
        sb.AppendLine(pf.Fill("characters", ("premise", (string?)roster["premise"]?["en"] ?? ""), ("characters", string.Join("\n", lines))).TrimEnd()).AppendLine();
        sb.AppendLine(pf.Fill("claims", ("count", claims.Count.ToString()), ("claims", string.Join("\n", claims.Select(c => $"- {c.Text}")))).TrimEnd()).AppendLine();
        sb.AppendLine(pf.Fill("credits", ("description", desc.Length == 0 ? "(none)" : desc), ("credits", credits.Length == 0 ? "none" : credits), ("comments", comments.Length == 0 ? "none" : "\n" + comments)).TrimEnd()).AppendLine();
        sb.AppendLine(pf.Text("rules").TrimEnd()).AppendLine();
        sb.AppendLine(pf.Text("answer").TrimEnd());
        Directory.CreateDirectory(Path.Combine(dir, Folder));
        var file = Path.Combine(dir, Folder, "prompt.md"); File.WriteAllText(file, sb.ToString());
        return file;
    }

    static string NameKey(string? s) => Regex.Replace(Entry.Fold(s ?? "").ToLowerInvariant(), @"[\s\-'\u2018\u2019\u02bc.]+", "");

    /// <summary>The roster id of the one character whose en, zh or alt name equals name (folded, case and spacing ignored); null when none or several do. For answers that wrote a name where a c-number belongs.</summary>
    public static string? ResolveByName(IReadOnlyDictionary<string, JsonObject> chars, string name)
    {
        var key = NameKey(name); if (key.Length == 0) return null;
        var hits = chars.Where(kv => new[] { (string?)kv.Value["en"], (string?)kv.Value["zh"] }.Concat(((kv.Value["alt"] as JsonArray) ?? []).Select(a => (string?)a)).Any(n => n != null && NameKey(n) == key)).Select(kv => kv.Key).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>The windowed flow's raw cast rows (run/cast.json) written with names where c-numbers belong: each such "c" becomes the roster id of the character of that name (en, zh or alt, folded; one match only). Returns one line per row changed; rows that match no one stay as they are (the entry still drops and records them).</summary>
    public static List<string> MapNames(JsonArray cast, JsonObject roster)
    {
        var chars = ((roster["characters"] as JsonArray) ?? []).OfType<JsonObject>().Where(c => (string?)c["id"] != null).GroupBy(c => (string)c["id"]!).ToDictionary(g => g.Key, g => g.First());
        var done = new List<string>();
        foreach (var x in cast.OfType<JsonObject>())
            if (x["c"] is JsonValue v && v.TryGetValue<string>(out var id) && !chars.ContainsKey(id) && ResolveByName(chars, id) is { } to) { x["c"] = to; done.Add($"cast: \"{id}\" is a character name, not a roster id: mapped to {to}"); }
        return done;
    }

    /// <summary>Checks an answer: roster ids, roles, an actor only when the uploader's words have the name (folded: fullwidth and plain alike), one entry per character; a readable table.</summary>
    public static Chunks.Result Check(string dir, string reply)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var roster = Json(Path.Combine(dir, Roster.CheckedFile));
        var chars = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => c);
        var pres = Presence(dir); var words = Haystack(dir); var charNames = Leads.CharacterNames(dir);
        var a = Roster.ParseReply(reply);
        if (a == null) { errors.Add("no JSON object in the reply"); return new Chunks.Result(new JsonObject(), errors, notes, ""); }
        var cast = new JsonArray(); var seen = new HashSet<string>(); var sb = new StringBuilder();
        foreach (var x in (a["cast"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var id = (string?)x["c"] ?? "";
            if (!chars.ContainsKey(id))
            {
                if (ResolveByName(chars, id) is { } mapped) { notes.Add($"\"{id}\" is a character name, not a roster id: mapped to {mapped} (repaired)"); id = mapped; }
                else { notes.Add($"\"{id}\" is not in the roster: dropped"); continue; }
            }
            if (!seen.Add(id)) { notes.Add($"{id}: twice: the first kept"); continue; }
            var rawRole = (string?)x["role"] ?? ""; var role = RoleLabels.Normalize(rawRole) ?? ""; var gender = RoleLabels.Hint(x["gender"]) ?? RoleLabels.LegacyGender(rawRole);   // an old gendered answer still reads: lead + the hint
              if (!Roles.Contains(role)) { notes.Add($"{id}: role \"{role}\" is not one of {string.Join(", ", Roles)}: minor"); role = "minor"; }
            var villain = x["villain"] is JsonValue vv && vv.TryGetValue<bool>(out var vb) && vb;
            var actor = RealActor((string?)x["actor"]);   // a literal "null" is no actor
            if (actor is { Length: > 0 } && CreditNames.Persons(actor).Count > 1) { notes.Add($"{id}: actor \"{actor}\" names {CreditNames.Persons(actor).Count} persons, not one: dropped (the credit stays unassigned)"); actor = null; }
              if (actor is { Length: > 0 } && Leads.CharacterOf(actor, charNames) is { } isChar) { notes.Add($"{id}: actor \"{actor}\" is the character name {isChar}: dropped"); actor = null; }
            if (actor is { Length: > 0 } && !ActorSupported(actor, words)) { notes.Add($"{id}: actor \"{actor}\" is not in the uploader's description, credits or any comment: dropped"); actor = null; }
            if (actor is { Length: 0 }) actor = null;
            // cast-4: the name in Latin letters beside it; only with an actor, and only Latin letters (a Chinese name here is no romanization)
            var actorEn = actor == null ? null : RealActor((string?)x["actorEn"]) is { Length: > 0 } ae && ae.All(ch => ch < 0x2E80) ? ae : null;
            if (actor != null && actorEn == null) notes.Add($"{id}: actor \"{actor}\" has no name in Latin letters");
            var p = pres[id];
            if (Regex.IsMatch((string?)x["who"] ?? "", @"\b(later|eventually|turns out|revealed?|reveals|ends up|finally)\b", RegexOptions.IgnoreCase)) notes.Add($"{id}: who \"{x["who"]}\" tells what comes later (who is as first shown)");
            cast.Add(new JsonObject { ["c"] = id, ["zh"] = (string?)chars[id]["zh"], ["en"] = (string?)chars[id]["en"], ["role"] = role, ["gender"] = gender, ["villain"] = villain, ["actor"] = actor, ["actorEn"] = actorEn, ["who"] = ((string?)x["who"] ?? "").Trim(),
                ["faces"] = new JsonArray(p.Faces.Select(f => (JsonNode?)f).ToArray()), ["screen"] = p.Screen });
        }
        foreach (var id in chars.Keys.Where(k => !seen.Contains(k))) notes.Add($"{id} {chars[id]["en"]}: no role given");
        { var n = cast.Count(c => RoleLabels.IsLead((string?)c!["role"])); if (n == 0) notes.Add("no lead"); else if (n > 2) notes.Add($"{n} characters are lead"); }
        var order = Roles.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i);
        foreach (var c in cast.OfType<JsonObject>().OrderBy(c => order[(string)c["role"]!]).ThenByDescending(c => (int)c["screen"]!))
            sb.AppendLine($"{c["role"],-18} {((bool)c["villain"]! ? "villain" : ""),-7} {c["zh"]} {c["en"],-26} {((string?)c["actor"] is { } ac ? "actor " + ac : ""),-28} faces {(((JsonArray)c["faces"]!).Count == 0 ? "-" : string.Join(",", ((JsonArray)c["faces"]!).Select(f => (int)f!)))} | {c["who"]}");
        return new Chunks.Result(new JsonObject { ["v"] = 1, ["cast"] = cast }, errors, notes, sb.ToString());
    }
}
