using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.171 (briefs/describe-stage-problems-repair.md, owner 2026-12-08): no check and no critic result refuses an entry. Every finding is a row of one problem record per upload
/// (<see cref="File"/> in the run folder, and the entry's <c>entryProblems</c>); when the record is not empty ONE repair call answers each row with a corrected field or why it stands
/// (the record may itself be wrong), code applies the answer with guards (<see cref="Apply"/>: only a field the row names, cast and face ids that exist), the checks run once more and
/// each row ends <c>repaired</c>, <c>stands</c> or <c>open</c> (<see cref="Settle"/>). The run's own files are never changed: the applied repairs are <see cref="RepairsFile"/>, laid over
/// the step outputs when the v3 layout is built (<see cref="Overlay"/>).
/// </summary>
public static class DescribeProblems
{
    public const string File = "problems.json", RepairsFile = "repairs.json";
    /// <summary>The fields a repair may set: title.en, title.zh, description, plotOutline; per cast member (c) role, who, villain and face (a face id the faces step knows).</summary>
    public static readonly string[] Fields = ["title.en", "title.zh", "description", "plotOutline", "cast.role", "cast.who", "cast.villain", "cast.face", "cast.same", "cast.name", "tags"];
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonSerializerOptions Flat = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static int? I(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<string>(out var s) && int.TryParse(s.Trim().TrimStart('f'), out var j) ? j : null) : null;

    /// <summary>One problem row: source (check:&lt;name&gt; or critic), step, field, c (the character when the problem names one), what, times, severity, the fields a repair may set, status open.</summary>
    public static JsonObject Row(string source, string step, string field, string what, string? c, string[]? allow, JsonArray? times = null, string? severity = null) => new()
    {
        ["source"] = source, ["step"] = step, ["field"] = field, ["c"] = c, ["what"] = what, ["times"] = times ?? new JsonArray(), ["severity"] = severity,
        ["allow"] = new JsonArray((allow ?? []).Select(x => (JsonNode?)x).ToArray()), ["status"] = "open",
    };

    /// <summary>The critic's problems as rows (the critic only adds rows; it never decides whether the entry is written).</summary>
    public static IEnumerable<JsonObject> FromCritic(JsonObject critic)
    {
        foreach (var p in (critic["problems"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var step = S(p["step"]) ?? "";
            string[] allow = step switch
            {
                "description" => ["description", "title.en", "title.zh"], "plot" or "story" => ["plotOutline"], "cast" or "roster" => ["cast.role", "cast.who", "cast.villain"], "faces" => ["cast.face"], _ => [],
            };
            yield return Row("critic", step, S(p["field"]) ?? "", S(p["what"]) ?? "", null, allow, p["times"]?.DeepClone() as JsonArray, S(p["severity"]));
        }
    }

    /// <summary>Numbers the rows 1..n (the repair answers by number).</summary>
    public static List<JsonObject> Number(List<JsonObject> rows) { for (int i = 0; i < rows.Count; i++) rows[i]["n"] = i + 1; return rows; }

    /// <summary>A check row's identity across the two check passes: source, field and character.</summary>
    public static string Key(JsonObject r) => $"{S(r["source"])}|{S(r["field"])}|{S(r["c"])}";

    static JsonObject? Load(string f) { try { return System.IO.File.Exists(f) ? JsonNode.Parse(System.IO.File.ReadAllText(f)) as JsonObject : null; } catch (JsonException) { return null; } }
    static JsonObject? First(string dir, params string[] names) { foreach (var n in names) if (Load(Path.Combine(dir, n)) is { } o) return o; return null; }

    /// <summary>The repair prompt: the problem record, the entry as it stands (title, description, plot, cast with faces, tags), the roster and the fixed claims; no transcript.</summary>
    // run/cast.json is the cast step's answer BEFORE the repair: the repair reads it as its input. The result (after the repair and the merges) is v3/cast/checked.json, written by WindowedEntry.Build.
    public static string Prompt(string dir, List<JsonObject> rows)
    {
        var desc = Load(Path.Combine(dir, "description.json")) ?? new JsonObject(); var plot = Load(Path.Combine(dir, "plot.json")) ?? new JsonObject();
        var cast = Load(Path.Combine(dir, "cast.json")) ?? new JsonObject(); var tags = Load(Path.Combine(dir, "tags.json")) ?? new JsonObject();
        var faces = (Load(Path.Combine(dir, "faces.json"))?["faces"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var roster = First(dir, "roster.fixed.json", "roster.windowed.json")?["characters"] as JsonArray ?? [];
        var claims = First(dir, "claims.fixed.json", "claims.windowed.json")?["claims"] as JsonArray ?? [];
        var sb = new StringBuilder();
        sb.Append("# Problem record\nThese findings came from automatic checks and, when marked critic, from a critic model. Any of them may itself be wrong.\n");
        foreach (var r in rows)
            sb.Append($"{r["n"]}. [{S(r["source"])}] {S(r["step"])}/{S(r["field"])}{(S(r["c"]) is { } c ? " (" + c + ")" : "")}: {S(r["what"])}"
                + ((r["times"] as JsonArray)?.Count > 0 ? $" (times {string.Join(", ", ((JsonArray)r["times"]!).Select(x => S(x)))})" : "")
                + $"; fields a repair may set: {(((JsonArray?)r["allow"])?.Count > 0 ? string.Join(", ", ((JsonArray)r["allow"]!).Select(x => S(x))) : "none (answer stands)")}\n");
        sb.Append("\n# The entry as it stands\n");
        sb.Append($"title.en: {S(desc["title"]?["en"])}\ntitle.zh: {S(desc["title"]?["zh"])}\ndescription: {S(desc["description"]?["en"])}\nplotOutline: {S(plot["plotOutline"]?["en"])}\n");
        sb.Append("cast (c, role, villain, who, faces paired):\n");
        foreach (var c in (cast["cast"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = S(c["c"]); var fs = faces.Where(f => S(f["c"]) == id).Select(f => $"{I(f["face"])}({S(f["sure"])})");
            var fj = string.Join(" ", fs); sb.Append($"- {id}, {S(c["role"])}, villain={((bool?)c["villain"] ?? false)}, {S(c["who"])}; faces: {(fj.Length > 0 ? fj : "none")}\n");
        }
        sb.Append("faces the faces step knows (face id: character or ?, and what the face looks like): " + string.Join(", ", faces.Select(f => $"{I(f["face"])}: {S(f["c"]) ?? "?"}" + (f["looks"] is JsonObject lk ? $" [{S(lk["gender"])} {S(lk["age"])} {S(lk["phrase"])}]".Replace("  ", " ") : "") + (f["mixed"] is JsonValue mv && mv.TryGetValue<bool>(out var mb) && mb ? " [mixed]" : ""))) + "\n");
        sb.Append("tags: " + string.Join("; ", (tags["tropes"] as JsonArray ?? []).OfType<JsonObject>().Select(t => $"{S(t["id"])} ({S(t["weight"])})")) + "\n");
        sb.Append("\n# Roster (id, name, Chinese name, who)\n");
        foreach (var c in roster.OfType<JsonObject>()) sb.Append($"{S(c["id"])} {S(c["en"])} ({S(c["zh"])}): {S(c["who"])}\n");
        sb.Append($"\n# Claims ({claims.Count})\n");
        int k = 0; foreach (var c in claims) sb.Append($"{++k}. [{string.Join(", ", (c?["times"] as JsonArray ?? []).Select(x => S(x)))}] {S(c?["claim"])}\n");
        sb.Append("\n# Instructions\nAnswer EVERY numbered problem once. action \"repair\" when the roster and claims show the problem is real and you can fix it: field = one of the fields listed for that problem, "
            + "c = the character id when the field is a cast field, to = the corrected value in full (the whole new description or plot outline; a role; \"true\"/\"false\" for villain; a face id from the list above for cast.face; for cast.same the id of the cast member c is the same person as: c is then merged into it, its names kept as aliases, why citing times; for cast.name the character's English name, the old one kept as an alt; for tags the list tags to add, by id from the tag list, comma separated, :central after a central one, e.g. \"revenge:central, hidden-identity\", why citing times). "
            + "action \"stands\" with why when the problem is wrong (the record can be mistaken) or cannot be fixed from this text (for example a lead with no face you can name). "
            + "Change nothing outside the listed problems; keep every other sentence of a field you rewrite. Answer with one call to record_repairs.\n");
        return sb.ToString();
    }

    /// <summary>
    /// Applies a record_repairs answer with guards: a repair names a row that exists, a field that row lists, a character in the cast (cast fields), a face the faces step knows (cast.face),
    /// a non-empty value; one repair per row. Returns the answer as listed (each with applied, or dropped and why). Writes nothing.
    /// </summary>
    public static JsonArray Apply(string dir, List<JsonObject> rows, JsonArray? answer)
    {
        var listed = new JsonArray(); var seen = new HashSet<int>();
        var castIds = (Load(Path.Combine(dir, "cast.json"))?["cast"] as JsonArray ?? []).OfType<JsonObject>().Select(c => S(c["c"])).OfType<string>().ToHashSet();
        var faces = (Load(Path.Combine(dir, "faces.json"))?["faces"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var faceIds = faces.Select(f => I(f["face"])).OfType<int>().ToHashSet();
        foreach (var a in (answer ?? []).OfType<JsonObject>())
        {
            var rec = (JsonObject)a.DeepClone(); listed.Add(rec);
            int n = I(a["n"]) ?? -1; var action = S(a["action"]); var row = rows.FirstOrDefault(r => (int?)r["n"] == n);
            string? not = null;
            if (row == null) not = $"no problem {n}";
            else if (!seen.Add(n)) not = $"a second answer for problem {n}";
            else if (action == "stands") { rec["applied"] = false; continue; }
            else if (action != "repair") not = $"unknown action '{action}'";
            else
            {
                var field = S(a["field"]); var allow = ((JsonArray?)row["allow"] ?? []).Select(x => S(x)).ToList();
                var c = S(a["c"]) ?? S(row["c"]); var to = S(a["to"])?.Trim();
                if (field == null || !allow.Contains(field)) not = $"field '{field}' is not one problem {n} names ({string.Join(", ", allow)})";
                else if (string.IsNullOrEmpty(to)) not = "no value";
                else if (field.StartsWith("cast.") && (c == null || !castIds.Contains(c))) not = $"character '{c}' is not in the cast";
                else if (S(row["c"]) is { } rc && c != rc) not = $"problem {n} is about {rc}, not {c}";
                else if (field == "cast.face" && (I(JsonValue.Create(to)) is not { } fid || !faceIds.Contains(fid))) not = $"face '{to}' is not one the faces step knows";
                else if (field == "cast.face" && faces.Any(f => I(f["face"]) == I(JsonValue.Create(to)) && S(f["c"]) is { Length: > 0 } oc && oc != "?" && oc != c && castIds.Contains(oc))) not = $"face {to} is paired with another character (one character per face; answer cast.same when they are one person)";
                else if (field == "cast.role" && string.Equals(to, Cast.Extra, StringComparison.OrdinalIgnoreCase) && ExtraRefused(dir, c!) is { } xwhy) not = xwhy;
                else if (field == "cast.role" && !string.Equals(to, Cast.Extra, StringComparison.OrdinalIgnoreCase) && !Cast.Roles.Contains(to)) not = $"role '{to}' is not one of {string.Join(", ", Cast.Roles)}, {Cast.Extra}";
                else if (field == "cast.villain" && to is not ("true" or "false")) not = "villain must be true or false";
                else if (field == "cast.same" && (!castIds.Contains(to!) || to == c)) not = $"'{to}' is not another cast member (cast.same names the id {c} is the same person as)";
                else if (field == "cast.same" && string.IsNullOrWhiteSpace(S(a["why"]))) not = "no why";
                else if (field == "cast.name" && NameTaken(dir, c!, to!) is { } other) not = $"'{to}' is {other}'s name";
                else if (field == "tags" && TagList(to!) is not { Count: > 0 }) not = "tags must be list ids, comma separated, each optionally :central (e.g. \"revenge, hidden-identity:central\")";
                else if (field == "tags" && string.IsNullOrWhiteSpace(S(a["why"]))) not = "no why";
                else { if (field == "cast.role" && string.Equals(to, Cast.Extra, StringComparison.OrdinalIgnoreCase)) to = Cast.Extra; rec["c"] = c; rec["to"] = to; rec["from"] = Before(dir, field, c); }
            }
            if (not != null) { rec["applied"] = false; rec["dropped"] = not; } else rec["applied"] = true;
        }
        return listed;
    }

    /// <summary>0.13.175: a tags repair's value: "id, id:central, ..." as (id, weight); ids are lower-case words with - or _.</summary>
    public static List<(string Id, string Weight)> TagList(string to) => to.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(x => x.Split(':', 2, StringSplitOptions.TrimEntries)).Where(p => System.Text.RegularExpressions.Regex.IsMatch(p[0], "^[a-z0-9][a-z0-9_-]*$"))
        .Select(p => (Id: p[0], Weight: p.Length > 1 && p[1] == "central" ? "central" : "present")).DistinctBy(p => p.Id).ToList();

    static List<JsonObject> RosterChars(string dir) =>
        ((Load(Path.Combine(dir, "roster.fixed.json")) ?? Load(Path.Combine(dir, "roster.windowed.json")))?["characters"] as JsonArray ?? []).OfType<JsonObject>().ToList();

    /// <summary>The id of another, still existing character whose main name is name (a rename to it would merge two people), else null.</summary>
    static string? NameTaken(string dir, string c, string name) =>
        RosterChars(dir).Where(x => S(x["id"]) != c).Select(x => S(x["id"])).FirstOrDefault(id => string.Equals(S(RosterChars(dir).First(x => S(x["id"]) == id)["en"]), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>0.13.173: every fix-up correction the guards refused (roster or claim) as a row: what it wanted, its why and times, the guard's reason; allowed = the field it tried to set.</summary>
    public static List<JsonObject> RefusedFixRows(JsonArray? roster, JsonArray? claims)
    {
        var rows = new List<JsonObject>();
        foreach (var f in (roster ?? []).OfType<JsonObject>().Where(f => (bool?)f["applied"] != true && f["dropped"] != null))
        {
            var field = S(f["field"]) ?? "";
            var allow = field switch { "name" => "cast.name", "who" => "cast.who", "same" => "cast.same", _ => "cast.name" };   // an alias has no repair field; its name is the nearest
            var row = Row("check:fixup-refused", "roster", allow, $"the fix-up wanted {S(f["c"])} {field} = '{S(f["to"])}' (why: {S(f["why"])}); our guard refused it: {S(f["dropped"])}",
                S(f["c"]), [allow], f["times"]?.DeepClone() as JsonArray);
            if (field == "same") row["other"] = S(f["to"]);
            rows.Add(row);
        }
        foreach (var f in (claims ?? []).OfType<JsonObject>().Where(f => (bool?)f["applied"] != true && f["dropped"] != null))
            rows.Add(Row("check:fixup-refused", "story", "plotOutline", $"the fix-up wanted claim fix {f.ToJsonString()[..Math.Min(300, f.ToJsonString().Length)]}; our guard refused it: {S(f["dropped"])}",
                null, ["plotOutline", "description"], f["times"]?.DeepClone() as JsonArray));
        return rows;
    }

    /// <summary>0.13.174 portrait pick rows (faces.json after the guards): asked and none qualifies -> "no clear picture of &lt;name&gt; (face N)"; mixed with a pick -> a row (the pick stays). Only paired faces.</summary>
    public static List<JsonObject> PickRows(JsonArray? faces, JsonArray? roster)
    {
        var rows = new List<JsonObject>();
        var names = (roster ?? []).OfType<JsonObject>().GroupBy(c => S(c["id"]) ?? "").ToDictionary(g => g.Key, g => S(g.First()["en"]) ?? g.Key);
        foreach (var f in (faces ?? []).OfType<JsonObject>())
        {
            var c = S(f["c"]); if (string.IsNullOrEmpty(c) || c == "?" || (bool?)f["pickAsked"] != true) continue;
            var face = f["face"]?.ToJsonString(); var name = names.GetValueOrDefault(c, c);
            if (f["portrait"] is not JsonValue && f["pickDropped"] == null)
                rows.Add(Row("check:no-clear-picture", "faces", "cast.face", $"no clear picture of {name} (face {face}): none of its candidate head shots qualifies; the cast step's own portrait stands", c, ["cast.face"]));
            else if (f["portrait"] is not JsonValue)
                rows.Add(Row("check:no-clear-picture", "faces", "cast.face", $"no clear picture of {name} (face {face}): the pick was dropped ({S(f["pickDropped"])}); the cast step's own portrait stands", c, ["cast.face"]));
            if ((bool?)f["mixed"] == true && f["portrait"] is JsonValue)
                rows.Add(Row("check:mixed-face", "faces", "cast.face", $"face {face} ({name}) shows different people; its picked portrait (head shot {f["portrait"]!.ToJsonString()}) may be someone else", c, ["cast.face"]));
        }
        return rows;
    }

    static readonly string[] Relations = ["father", "mother", "uncle", "aunt", "brother", "sister", "son", "daughter", "husband", "wife", "grandfather", "grandmother", "cousin"];
    static readonly System.Text.RegularExpressions.Regex RelRx = new(@"^(?:the\s+|a\s+|an\s+)?(.+?)['’]s\s+(?:elder\s+|younger\s+|older\s+|late\s+|biological\s+|real\s+)?(" + string.Join("|", Relations) + @")\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>0.13.173, the narrow form only: name "X's &lt;relation&gt;" while who starts "X's &lt;another relation&gt;" (fixed list). Allowed field: the name.</summary>
    public static List<JsonObject> RelationRows(JsonArray? roster)
    {
        var rows = new List<JsonObject>();
        foreach (var c in (roster ?? []).OfType<JsonObject>())
        {
            var n = RelRx.Match(S(c["en"]) ?? ""); var w = RelRx.Match(S(c["who"]) ?? "");
            if (!n.Success || !w.Success) continue;
            if (!string.Equals(n.Groups[1].Value.Trim(), w.Groups[1].Value.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(n.Groups[2].Value, w.Groups[2].Value, StringComparison.OrdinalIgnoreCase)) continue;
            rows.Add(Row("check:relation", "roster", "cast.name", $"{S(c["id"])} is named '{S(c["en"])}' but its who begins '{w.Value}': {n.Groups[2].Value.ToLowerInvariant()} or {w.Groups[2].Value.ToLowerInvariant()}?",
                S(c["id"]), ["cast.name"]));
        }
        return rows;
    }

    /// <summary>X1: the code guard on a repair of c's role to "extra": refused (the reason) when c is a lead or main, or a claim names c (any of its roster names); null when allowed.</summary>
    public static string? ExtraRefused(string dir, string c)
    {
        var m = (Load(Path.Combine(dir, "cast.json"))?["cast"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(x => S(x["c"]) == c);
        var role = S(m?["role"]) ?? "";
        if (role is "female lead" or "male lead" or "second female lead" or "second male lead" or "main") return $"{c} is {role}: a lead or main is never made an extra";
        var ch = RosterChars(dir).FirstOrDefault(x => S(x["id"]) == c);
        var names = (ch?["alt"] as JsonArray ?? []).Select(x => S(x) ?? "").Append(S(ch?["en"]) ?? "").Append(S(ch?["zh"]) ?? "").Where(x => x.Length > 1).ToList();
        var text = string.Join("\n", (First(dir, "claims.fixed.json", "claims.windowed.json")?["claims"] as JsonArray ?? []).Select(x => S(x?["claim"])));
        if (names.FirstOrDefault(n => text.Contains(n, StringComparison.OrdinalIgnoreCase)) is { } named) return $"a claim names {c} ('{named}'): a character the story names is never made an extra";
        return null;
    }
    /// <summary>A field's value before the repair (the report's before/after text).</summary>
    public static string? Before(string dir, string field, string? c)
    {
        var desc = Load(Path.Combine(dir, "description.json")); var plot = Load(Path.Combine(dir, "plot.json"));
        var m = (Load(Path.Combine(dir, "cast.json"))?["cast"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(x => S(x["c"]) == c);
        return field switch
        {
            "title.en" => S(desc?["title"]?["en"]), "title.zh" => S(desc?["title"]?["zh"]), "description" => S(desc?["description"]?["en"]), "plotOutline" => S(plot?["plotOutline"]?["en"]),
            "cast.role" => S(m?["role"]), "cast.who" => S(m?["who"]), "cast.villain" => m?["villain"]?.ToJsonString(), "cast.same" => c, "tags" => string.Join(", ", (Load(Path.Combine(dir, "tags.json"))?["tropes"] as JsonArray ?? []).OfType<JsonObject>().Select(t => S(t["id"]))), "cast.name" => S(RosterChars(dir).FirstOrDefault(x => S(x["id"]) == c)?["en"]),
            "cast.face" => string.Join(" ", (Load(Path.Combine(dir, "faces.json"))?["faces"] as JsonArray ?? []).OfType<JsonObject>().Where(x => S(x["c"]) == c).Select(x => I(x["face"])?.ToString())),
            _ => null,
        };
    }

    /// <summary>The applied repairs laid over copies of the step outputs (description, plot, cast, faces); unapplied ones are skipped.</summary>
    public static void Overlay(JsonObject desc, JsonObject plot, JsonObject cast, JsonObject faces, JsonArray repairs, JsonObject? roster = null, JsonObject? tags = null)
    {
        // D5: cast.same (c is the same person as to) goes last, through the windows' merge code: c leaves the cast, its faces go to to, its names become to's aliases
        foreach (var r in repairs.OfType<JsonObject>().Where(r => (bool?)r["applied"] == true).OrderBy(r => S(r["field"]) == "cast.same" ? 1 : 0))
        {
            var to = S(r["to"])!; var c = S(r["c"]);
            JsonObject Member() => (cast["cast"] as JsonArray ?? []).OfType<JsonObject>().First(m => S(m["c"]) == c);
            switch (S(r["field"]))
            {
                case "title.en": (desc["title"] as JsonObject ?? (JsonObject)(desc["title"] = new JsonObject()))["en"] = to; break;
                case "title.zh": (desc["title"] as JsonObject ?? (JsonObject)(desc["title"] = new JsonObject()))["zh"] = to; break;
                case "description": desc["description"] = new JsonObject { ["en"] = to }; break;
                case "plotOutline": plot["plotOutline"] = new JsonObject { ["en"] = to }; break;
                case "cast.role": Member()["role"] = to; break;
                case "cast.who": Member()["who"] = to; break;
                case "cast.name":
                    if (roster?["characters"] is JsonArray rn) foreach (var x in rn.OfType<JsonObject>().Where(x => S(x["id"]) == c))
                    {
                        var was = S(x["en"]); x["en"] = to;
                        var alt = x["alt"] as JsonArray ?? (JsonArray)(x["alt"] = new JsonArray());
                        foreach (var y in alt.Where(y => string.Equals(S(y), to, StringComparison.OrdinalIgnoreCase)).ToList()) alt.Remove(y);
                        if (!string.IsNullOrEmpty(was) && !alt.Any(y => string.Equals(S(y), was, StringComparison.OrdinalIgnoreCase))) alt.Add(was);
                    }
                    break;
                case "cast.villain": Member()["villain"] = to == "true"; break;
                case "tags":
                    if (tags == null) break;
                    var tro = tags["tropes"] as JsonArray ?? (JsonArray)(tags["tropes"] = new JsonArray());
                    foreach (var (tid, w) in TagList(to).Where(p => !tro.OfType<JsonObject>().Any(t => S(t["id"]) == p.Id)))
                        tro.Add(new JsonObject { ["id"] = tid, ["weight"] = w, ["times"] = r["times"]?.DeepClone() ?? new JsonArray(), ["why"] = S(r["why"]) ?? "", ["repaired"] = true });
                    break;
                case "cast.face":
                    var fid = I(JsonValue.Create(to))!.Value;
                    foreach (var f in (faces["faces"] as JsonArray ?? []).OfType<JsonObject>().Where(f => I(f["face"]) == fid)) { f["c"] = c; f["sure"] = "high"; f["repaired"] = true; }
                    break;
                case "cast.same":
                    var arr = cast["cast"] as JsonArray ?? []; var drop = arr.OfType<JsonObject>().FirstOrDefault(m => S(m["c"]) == c);
                    if (drop == null || !arr.OfType<JsonObject>().Any(m => S(m["c"]) == to)) break;
                    Cast.Collapse(arr, new Dictionary<string, string> { [c!] = to }, faces["faces"] as JsonArray);   // one row for to: higher role, villain if either, faces joined
                    if (roster?["characters"] is JsonArray rc && rc.OfType<JsonObject>().Any(x => S(x["id"]) == to) && rc.OfType<JsonObject>().Any(x => S(x["id"]) == c)) Windowed.MergeSame(rc, new(), to, c!, S(r["why"]) ?? "repair", []);
                    break;
            }
        }
    }

    /// <summary>
    /// The record after the repair: a check row the second pass no longer finds is repaired; one it still finds stands (with the model's reason) when the model said so, else open;
    /// a critic row is repaired when its repair was applied, stands when the model said so, else open. A row only the second pass finds (a repair caused it) is added, open.
    /// </summary>
    public static List<JsonObject> Settle(List<JsonObject> before, List<JsonObject> after, JsonArray listed)
    {
        var res = new List<JsonObject>(); var afterKeys = after.Select(Key).ToHashSet(); var beforeKeys = before.Select(Key).ToHashSet();
        foreach (var b0 in before)
        {
            var b = (JsonObject)b0.DeepClone(); int n = (int?)b["n"] ?? 0;
            var ans = listed.OfType<JsonObject>().FirstOrDefault(x => I(x["n"]) == n && x["dropped"] == null) ?? listed.OfType<JsonObject>().FirstOrDefault(x => I(x["n"]) == n);
            bool applied = (bool?)ans?["applied"] == true; bool stands = S(ans?["action"]) == "stands";
            bool still = S(b["source"]) == "critic" ? !applied : afterKeys.Contains(Key(b));
            b["status"] = !still ? "repaired" : stands ? "stands" : "open";
            if (ans != null) b["repair"] = new JsonObject { ["action"] = S(ans["action"]), ["field"] = S(ans["field"]), ["from"] = ans["from"]?.DeepClone(), ["to"] = ans["to"]?.DeepClone(), ["why"] = S(ans["why"]), ["applied"] = applied, ["dropped"] = S(ans["dropped"]) };
            res.Add(b);
        }
        foreach (var a in after.Where(a => !beforeKeys.Contains(Key(a)))) { var x = (JsonObject)a.DeepClone(); x["status"] = "open"; x["afterRepair"] = true; res.Add(x); }
        return Number(res);
    }

    public sealed record Counts(int Found, int Repaired, int Standing, int Open);
    public static Counts Count(List<JsonObject> rows, int found) =>
        new(found, rows.Count(r => S(r["status"]) == "repaired"), rows.Count(r => S(r["status"]) == "stands"), rows.Count(r => S(r["status"]) == "open"));

    /// <summary>problems.json in the run folder: the counts, the rows, the repair call's model, seconds and tokens when one ran.</summary>
    public static void Save(string dir, List<JsonObject> rows, Counts n, JsonObject? repair)
        => System.IO.File.WriteAllText(Path.Combine(dir, File), new JsonObject
        {
            ["v"] = 1, ["found"] = n.Found, ["repaired"] = n.Repaired, ["standing"] = n.Standing, ["open"] = n.Open, ["repair"] = repair,
            ["problems"] = new JsonArray(rows.Select(r => (JsonNode?)r.DeepClone()).ToArray()),
        }.ToJsonString(Pretty));

    /// <summary>The entry's copy of the record (entryProblems): each row without the allow list.</summary>
    public static string ForEntry(List<JsonObject> rows, Counts n) => new JsonObject
    {
        ["found"] = n.Found, ["repaired"] = n.Repaired, ["standing"] = n.Standing, ["open"] = n.Open,
        ["problems"] = new JsonArray(rows.Select(r => { var x = (JsonObject)r.DeepClone(); x.Remove("allow"); return (JsonNode?)x; }).ToArray()),
    }.ToJsonString(Flat);
}
