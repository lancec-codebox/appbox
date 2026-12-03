using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.138 step 0 of the entry pipeline (owner, 2026-12-02: "Let's just build the pipeline step by step"; design: drama-index designs/entry-pipeline.md): the roster, every character of one drama
/// with every name the text uses for them, and the premise in one line. The export folder is the entry export with the roster prompt (<c>describe export --step roster</c>); a model writes
/// roster.json; <see cref="Check"/> checks it against the folder's own text (no store read) and counts how often each character is named, so a person can review it.
/// </summary>
public static class Roster
{
    public const string AnswerFile = "roster.json", ExampleFile = "roster.example.json", PromptFileName = "roster.prompt.md", CheckedFile = "roster.checked.json";
    public static readonly string[] Roles = ["female lead", "male lead", "second female lead", "second male lead", "villain", "family", "support", "minor"];

    public static JsonObject Example(string upload) => new()
    {
        ["v"] = Entry.V, ["upload"] = upload, ["source"] = "",
        ["premise"] = new JsonObject { ["en"] = "", ["times"] = new JsonArray("0:00:00") },
        ["characters"] = new JsonArray(new JsonObject { ["id"] = "c1", ["role"] = "female lead", ["zh"] = "", ["en"] = "", ["alt"] = new JsonArray(), ["aliases"] = new JsonArray(), ["variants"] = new JsonArray(), ["who"] = "", ["times"] = new JsonArray("0:00:00") }),
    };

    /// <summary>The result of a check: the roster as it will be used (with counts), what makes it unusable, and what a reviewer should look at.</summary>
    public sealed record Result(JsonObject Roster, List<string> Errors, List<string> Notes);

    static bool HasHan(string? s) => s != null && s.Any(c => c >= '㐀' && c <= '鿿');
    static string S(JsonNode? n) => (n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
    static List<string> Strings(JsonNode? n) => ((n as JsonArray) ?? []).Select(S).Where(x => x.Length > 0).Distinct().ToList();
    static readonly Regex Line = new(@"^\[(\d+:\d\d:\d\d)\] (.*)$", RegexOptions.Compiled);

    /// <summary>Lines of an export text file: (clock, text).</summary>
    public static List<(string Clock, string Text)> ReadLines(string file) =>
        File.Exists(file) ? File.ReadLines(file).Select(l => Line.Match(l)).Where(m => m.Success).Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList() : [];

    /// <summary>Checks <paramref name="a"/> against the export folder <paramref name="dir"/> (manifest.json, text.zh.txt, subs.*.txt).</summary>
    public static Result Check(JsonObject a, string dir)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json"))) as JsonObject ?? throw new ArgumentException(dir + ": no manifest.json");
        var upload = (string)manifest["upload"]!;
        var text = ReadLines(Path.Combine(dir, "text.zh.txt"));
        var clocks = text.Select(l => l.Clock).ToHashSet();
        var subsZh = Directory.GetFiles(dir, "subs.zh*.txt").SelectMany(ReadLines).ToList();
        var subsEn = Directory.GetFiles(dir, "subs.en*.txt").SelectMany(ReadLines).ToList();
        if ((int?)a["v"] != Entry.V) errors.Add($"v must be {Entry.V}");
        if (S(a["upload"]) != upload) errors.Add($"upload is \"{S(a["upload"])}\", the folder is {upload}");
        List<string> Times(JsonNode? n, string what)
        {
            var ts = Strings(n); var bad = ts.Where(t => !clocks.Contains(t)).ToList();
            if (ts.Count == 0) notes.Add($"{what}: no times");
            if (bad.Count > 0) notes.Add($"{what}: time(s) not at a line of text.zh.txt: {string.Join(", ", bad)}");
            return ts;
        }
        var premise = S(a["premise"]?["en"]);
        if (premise.Length == 0) errors.Add("premise.en is empty"); else if (HasHan(premise)) errors.Add("premise.en has Chinese");
        var pTimes = Times(a["premise"]?["times"], "premise");
        var chars = (a["characters"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (chars.Count == 0) errors.Add("no characters");
        if (chars.Count > 60) errors.Add($"{chars.Count} characters (at most 60)");
        var outChars = new JsonArray(); var owner = new Dictionary<string, string>();   // a name or alias -> the id it belongs to
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i]; var id = S(c["id"]); var want = "c" + (i + 1); var label = $"{want} {S(c["en"])}";
            if (id != want) errors.Add($"character {i + 1}: id \"{id}\", expected \"{want}\"");
            var role = S(c["role"]); if (!Roles.Contains(role)) errors.Add($"{label}: role \"{role}\" is not one of {string.Join(", ", Roles)}");
            string zh = S(c["zh"]), en = S(c["en"]);
            if (zh.Length > 0 && !HasHan(zh)) errors.Add($"{label}: zh \"{zh}\" has no Chinese");
            if (en.Length == 0) errors.Add($"{label}: en is empty"); else if (HasHan(en)) errors.Add($"{label}: en \"{en}\" has Chinese");
            List<string> alt = Strings(c["alt"]), aliases = Strings(c["aliases"]), variants = Strings(c["variants"]);
            foreach (var x in alt.Where(HasHan)) errors.Add($"{label}: alt \"{x}\" has Chinese (alt is the uploader's other names, e.g. English)");
            foreach (var x in aliases.Concat(variants).Where(x => !HasHan(x))) notes.Add($"{label}: alias/variant \"{x}\" has no Chinese");
            foreach (var n in new[] { zh }.Where(x => x.Length > 0).Concat(aliases).Concat(variants))
                if (owner.TryGetValue(n, out var other) && other != want) errors.Add($"{label}: \"{n}\" also belongs to {other}"); else owner[n] = want;
            var who = S(c["who"]); if (who.Length == 0) notes.Add($"{label}: who is empty"); else if (HasHan(who)) errors.Add($"{label}: who has Chinese");
            var times = Times(c["times"], label);
            // how often the text names this character (its name, an alias or a variant) and how often the uploader's English uses an alt name: the reviewer's check that the names are real
            var names = new[] { zh }.Concat(aliases).Concat(variants).Where(x => x.Length > 0).ToList();
            int lines = names.Count == 0 ? 0 : text.Count(l => names.Any(n => l.Text.Contains(n, StringComparison.Ordinal)));
            int zhSubs = names.Count == 0 ? 0 : subsZh.Count(l => names.Any(n => l.Text.Contains(n, StringComparison.Ordinal)));
            int altLines = alt.Count == 0 ? 0 : subsEn.Count(l => alt.Any(n => Regex.IsMatch(l.Text, @"\b" + Regex.Escape(n) + @"\b", RegexOptions.IgnoreCase)));
            if (zh.Length > 0 && lines == 0 && zhSubs == 0) notes.Add($"{label}: \"{zh}\" and its aliases are in no line of the text");
            if (alt.Count > 0 && subsEn.Count > 0 && altLines == 0) notes.Add($"{label}: alt {string.Join("/", alt)} is in no line of the uploader's English");
            outChars.Add(new JsonObject
            {
                ["id"] = want, ["role"] = role, ["zh"] = zh, ["en"] = en, ["alt"] = Arr(alt), ["aliases"] = Arr(aliases), ["variants"] = Arr(variants), ["who"] = who, ["times"] = Arr(times),
                ["named"] = new JsonObject { ["textLines"] = lines, ["uploaderZhLines"] = zhSubs, ["uploaderEnLines"] = altLines },
            });
        }
        foreach (var r in new[] { "female lead", "male lead" }) if (!outChars.Any(c => (string?)c!["role"] == r)) notes.Add($"no {r}");
        var roster = new JsonObject
        {
            ["v"] = Entry.V, ["kind"] = "roster", ["upload"] = upload, ["source"] = S(a["source"]), ["promptVersion"] = (string?)manifest["promptVersion"],
            ["premise"] = new JsonObject { ["en"] = premise, ["times"] = Arr(pTimes) }, ["characters"] = outChars,
        };
        return new Result(roster, errors, notes);
    }

    static JsonArray Arr(IEnumerable<string> xs) => new(xs.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    /// <summary>A reviewer's view: one line per character.</summary>
    public static string Table(JsonObject roster)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"premise: {roster["premise"]?["en"]}");
        foreach (var c in ((JsonArray)roster["characters"]!).OfType<JsonObject>())
        {
            string L(string k) => string.Join("/", ((JsonArray)c[k]!).Select(x => (string)x!));
            var n = c["named"]!;
            sb.AppendLine($"{c["id"],-4} {c["role"],-18} {c["zh"]} {c["en"]}" + (L("alt") is { Length: > 0 } al ? $" (alt {al})" : "") + (L("aliases") is { Length: > 0 } ak ? $" aka {ak}" : "") + (L("variants") is { Length: > 0 } va ? $" variants {va}" : "")
                + $" | named in {n["textLines"]} lines" + ((int)n["uploaderEnLines"]! > 0 ? $", alt in {n["uploaderEnLines"]} English lines" : "") + $" | {c["who"]}");
        }
        return sb.ToString();
    }

    public static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
