using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.138 the plot outline, the description and the titles from the story step's claims (owner, 2026-12-02: "What about the description and plot summary"): two prompts.
/// The plot outline reads every claim; the description and titles read only the claims of the opening (those whose first time is in the first <c>openingShare</c> of the drama), so they cannot
/// give a twist or the ending away. Needs story/checked.json and roster.checked.json in the export folder; writes summary/plot.prompt.md and summary/description.prompt.md. Only local files.
/// </summary>
public static class Summary
{
    public const string Folder = "summary";

    static double Secs(string clock) { try { return clock.Split(':').Aggregate(0.0, (acc, x) => acc * 60 + int.Parse(x)); } catch (FormatException) { return double.MaxValue; } }
    static JsonObject Json(string f) => JsonNode.Parse(File.ReadAllText(f)) as JsonObject ?? throw new ArgumentException(f + " is not a JSON object");

    /// <summary>The claims (text, first time) in story order.</summary>
    public static List<(string Text, double At, string Times)> Claims(string dir) =>
        ((JsonArray?)Json(Path.Combine(dir, Story.Folder, "checked.json"))["claims"] ?? []).OfType<JsonObject>()
            .Select(c => { var ts = ((JsonArray?)c["times"] ?? []).Select(x => (string)x!).ToList(); return ((string)c["claim"]!, ts.Count == 0 ? double.MaxValue : ts.Min(Secs), string.Join(", ", ts)); }).ToList();

    public static (string Plot, string Description) BuildPrompts(string dir, double openingShare = 1.0 / 3)
    {
        var roster = Json(Path.Combine(dir, Roster.CheckedFile)); var manifest = Json(Path.Combine(dir, "manifest.json"));
        var duration = (double?)manifest["durationSeconds"] ?? 0;
        var claims = Claims(dir); var cut = duration * openingShare;
        var opening = claims.Where(c => c.At < cut).ToList();
        var pf = PromptFile.Load("summary");
        string Head() => pf.Text("intro").TrimEnd() + "\n\n" + pf.Fill("characters", ("premise", (string?)roster["premise"]?["en"] ?? ""), ("characters", Chunks.RosterLines(roster))).TrimEnd() + "\n\n";
        string List(List<(string Text, double At, string Times)> cs) => string.Join("\n", cs.Select(c => $"- [{c.Times}] {c.Text}"));
        var plot = Head() + pf.Fill("claims", ("which", "What happens"), ("count", claims.Count.ToString()), ("claims", List(claims))).TrimEnd() + "\n\n" + pf.Text("plotRules").TrimEnd() + "\n\n" + pf.Text("plotAnswer").TrimEnd() + "\n";
        var yt = manifest["youtube"];
        var youtube = $"\n  title: {(string?)yt?["title"]}\n  description: {((string?)yt?["description"] ?? "(none)").Replace("\n", "\n  ")}";
        var desc = Head() + pf.Fill("claims", ("which", $"What happens in the opening (the first {Math.Round(openingShare * 100)}% of the drama, up to {TimeSpan.FromSeconds(cut):h\\:mm\\:ss})"), ("count", opening.Count.ToString()), ("claims", List(opening))).TrimEnd()
            + "\n\n" + pf.Fill("descRules", ("youtube", youtube)).TrimEnd() + "\n\n" + pf.Text("descAnswer").TrimEnd() + "\n";
        Directory.CreateDirectory(Path.Combine(dir, Folder));
        var pFile = Path.Combine(dir, Folder, "plot.prompt.md"); File.WriteAllText(pFile, plot);
        var dFile = Path.Combine(dir, Folder, "description.prompt.md"); File.WriteAllText(dFile, desc);
        return (pFile, dFile);
    }

    /// <summary>
    /// Surnames used alone (owner, 2026-12-02: "mindful for first and last name"): for each roster name of two or more parts ("Han Yichen"), a use of its first part not followed by the rest and not
    /// after a title (Mr., Mrs., Miss, Madam, Old, Young Master), e.g. "safer than Han". Returns "Han (2)"-style items.
    /// </summary>
    public static List<string> BareSurnames(string text, IEnumerable<string> names)
    {
        var res = new List<string>();
        var full = names.Select(n => n.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length >= 2 && char.IsUpper(p[0][0]) && !p[0].EndsWith('.')).ToList();
        foreach (var sur in full.Select(p => p[0]).Distinct())
        {
            // fine after the surname: any roster given name with this surname, or a word that makes it the family's name ("the Chu family", "Fu Corporation")
            var after = string.Join("|", full.Where(p => p[0] == sur).Select(p => Regex.Escape(p[1])).Append("family|families|Group|Corporation|Company|house|home|household|fortune|estate|clan|Corp"));
            var k = Regex.Matches(text, $@"(?<!\b(?:Mr|Mrs|Ms|Miss|Madam|Old|Master)\.?\s)\b{Regex.Escape(sur)}\b(?!['’]?s?\s+(?:{after})\b)").Count;
            if (k > 0) res.Add($"{sur} ({k})");
        }
        return res;
    }

    static bool HasHan(string? s) => s != null && s.Any(c => c >= '㐀' && c <= '鿿');

    /// <summary>Checks the two answers: lengths, no Chinese in English fields, Chinese in title.zh; returns the entry's text fields and a readable page.</summary>
    public static Chunks.Result Check(string plotReply, string descReply, IEnumerable<string>? names = null)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var p = Roster.ParseReply(plotReply); var d = Roster.ParseReply(descReply);
        if (p == null) errors.Add("no JSON object in the plot answer");
        if (d == null) errors.Add("no JSON object in the description answer");
        if (errors.Count > 0) return new Chunks.Result(new JsonObject(), errors, notes, "");
        string plot = ((string?)p!["plotOutline"]?["en"] ?? "").Trim(), desc = ((string?)d!["description"]?["en"] ?? "").Trim();
        string ten = ((string?)d["title"]?["en"] ?? "").Trim(), tzh = ((string?)d["title"]?["zh"] ?? "").Trim();
        var off = d["officialName"] as JsonObject; string? ozh = ((string?)off?["zh"])?.Trim(), oen = ((string?)off?["en"])?.Trim();
        int words = Regex.Matches(plot, @"\b[\w'’-]+\b").Count, sentences = Regex.Matches(desc, @"[.!?](\s|$)").Count;
        if (plot.Length == 0) errors.Add("plotOutline.en is empty"); else if (words < 300 || words > 900) notes.Add($"plotOutline: {words} words (300 to 900)");
        if (desc.Length == 0) errors.Add("description.en is empty"); else if (sentences < 2 || sentences > 4) notes.Add($"description: {sentences} sentences (2 to 4)");
        if (ten.Length == 0) errors.Add("title.en is empty"); else if (ten.Length > 80) notes.Add($"title.en: {ten.Length} characters (about 70 at most)");
        if (tzh.Length > 0 && !HasHan(tzh)) notes.Add("title.zh has no Chinese");
        foreach (var (k, v) in new[] { ("plotOutline", plot), ("description", desc), ("title.en", ten), ("officialName.en", oen ?? "") }) if (HasHan(v)) notes.Add($"{k} has Chinese");
        if (Regex.IsMatch(ten, @"[#\[\]【】|]|full version|episode", RegexOptions.IgnoreCase)) notes.Add("title.en has a tag, bracket or episode word");
        if (names != null)
            foreach (var (k, v) in new[] { ("plotOutline", plot), ("description", desc), ("title.en", ten) })
                if (BareSurnames(v, names) is { Count: > 0 } bs) notes.Add($"{k}: surname alone: {string.Join(", ", bs)}");
        var res = new JsonObject
        {
            ["v"] = 1, ["title"] = new JsonObject { ["en"] = ten, ["zh"] = tzh }, ["officialName"] = ozh is { Length: > 0 } ? new JsonObject { ["zh"] = ozh, ["en"] = oen } : null,
            ["description"] = new JsonObject { ["en"] = desc }, ["plotOutline"] = new JsonObject { ["en"] = plot }, ["stats"] = new JsonObject { ["plotWords"] = words, ["descriptionSentences"] = sentences },
        };
        var page = $"{ten}\n{tzh}\n" + (ozh is { Length: > 0 } ? $"Official name: {ozh} ({oen})\n" : "") + $"\n{desc}\n\nPlot outline ({words} words):\n\n{plot}\n";
        return new Chunks.Result(res, errors, notes, page);
    }
}
