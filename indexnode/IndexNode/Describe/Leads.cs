using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 2026-12-12 the leads step (owner: "comment sections often name the male and female leads in formats our pattern filter misses. Always pass the comments to the model and let it extract the
/// leads' actor names"): ONE call per drama over ALL its comments and replies. <see cref="Pack"/> builds the call's comment block (deduplicated, replies under their parent, capped by characters);
/// <see cref="Check"/> keeps only the names that stand in a comment the answer cites (the others are dropped and recorded); <see cref="Hint"/> is the line the cast step reads; <see cref="ProblemRows"/>
/// are the rows for the problem record (record, never refuse). The prompt is Prompts/leads.yaml.
/// </summary>
public static class Leads
{
    public const string File = "leads.json", AllComments = "comments.all.json";
    /// <summary>The cap on the comment block, in characters (about 20k tokens of Chinese, 15k of English): generous, the sample reports how many dramas reach it.</summary>
    public const int DefaultCap = 60000;
    /// <summary>One comment is cut to this many characters (a longer one is a story or a spam paste; the name is in its first lines).</summary>
    public const int PerComment = 600;

    /// <summary>What the pack kept: the text, the ids shown, the counts (stored, after dedupe, shown), characters, and whether the cap cut something.</summary>
    public sealed record Packed(string Text, IReadOnlyList<string> Shown, int Stored, int Unique, int Characters, bool Truncated);

    /// <summary>Folded for comparing: width/dash fold, traditional to simplified Chinese (OpenCC t2s, so 張紫琳 equals 张紫琳), lower case, one space.</summary>
    static string Norm(string s) => System.Text.RegularExpressions.Regex.Replace(OpenCc.T2S.Convert(Entry.Fold(s)).ToLowerInvariant(), @"\s+", " ").Trim();
    static string One(string t) { t = System.Text.RegularExpressions.Regex.Replace(t.Replace('\r', ' ').Replace('\n', ' '), @"\s+", " ").Trim(); return t.Length > PerComment ? t.Head(PerComment) + "..." : t; }

    /// <summary>
    /// All comments and replies as one block: duplicates (the same text, folded and lower-cased) dropped once, a reply under its parent (a reply whose parent is missing stands alone), each as
    /// "[id] text". Over <paramref name="cap"/> characters the threads that hold a role word or a colon-and-name pattern come first, then the rest in stored order, whole threads only; the
    /// block says so when it cut.
    /// </summary>
    public static Packed Pack(IReadOnlyList<Entry.Comment> comments, int cap = DefaultCap)
    {
        var seen = new HashSet<string>(); var kept = new List<Entry.Comment>();
        foreach (var c in comments) { if (string.IsNullOrWhiteSpace(c.Text)) continue; if (seen.Add(Norm(c.Text))) kept.Add(c); }
        var ids = kept.Select(c => c.Id).ToHashSet();
        var kids = kept.Where(c => c.Parent != "root" && ids.Contains(c.Parent) && c.Parent != c.Id).GroupBy(c => c.Parent).ToDictionary(g => g.Key, g => g.ToList());
        var roots = kept.Where(c => c.Parent == "root" || !ids.Contains(c.Parent) || c.Parent == c.Id).ToList();
        IEnumerable<(Entry.Comment C, int Depth)> Walk(Entry.Comment c, int d, HashSet<string> path)
        {
            yield return (c, d);
            if (d < 6 && kids.TryGetValue(c.Id, out var rs)) foreach (var r in rs) if (path.Add(r.Id)) foreach (var x in Walk(r, d + 1, path)) yield return x;
        }
        var threads = roots.Select(r => Walk(r, 0, [r.Id]).ToList()).ToList();
        string Line((Entry.Comment C, int Depth) x) => new string(' ', 2 * x.Depth) + "[" + x.C.Id + "] " + One(x.C.Text);
        bool Names(List<(Entry.Comment C, int Depth)> t) => t.Any(x => Entry.NamesRole(x.C.Text));
        var order = threads.Select((t, i) => (t, i)).OrderBy(p => Names(p.t) ? 0 : 1).ThenBy(p => p.i).ToList();
        var picked = new List<(int I, List<string> Lines, List<string> Ids)>(); int chars = 0, shown = 0; bool cut = false;
        foreach (var (t, i) in order)
        {
            var lines = t.Select(Line).ToList(); int len = lines.Sum(l => l.Length + 1);
            if (chars + len > cap) { cut = true; continue; }
            chars += len; shown += t.Count; picked.Add((i, lines, t.Select(x => x.C.Id).ToList()));
        }
        var sb = new StringBuilder(); var shownIds = new List<string>();
        foreach (var p in picked.OrderBy(p => p.I)) { foreach (var l in p.Lines) sb.Append(l).Append('\n'); shownIds.AddRange(p.Ids); }
        return new Packed(sb.ToString().TrimEnd('\n'), shownIds, comments.Count, kept.Count, chars, cut);
    }

    /// <summary>The leads prompt: the title and the packed comments (leads.yaml), the rules.</summary>
    public static string BuildPrompt(string title, Packed p)
    {
        var pf = PromptFile.Load("leads");
        var note = p.Truncated ? $"The block is cut to {p.Shown.Count} of {p.Unique} (comments that name roles come first)." : p.Unique < p.Stored ? $"{p.Stored - p.Unique} repeated comment(s) were left out." : "";
        return pf.Text("intro").Replace("{title}", string.IsNullOrWhiteSpace(title) ? "(unknown)" : title.Trim()).TrimEnd() + "\n\n"
            + pf.Fill("comments", ("count", p.Shown.Count.ToString()), ("note", note), ("comments", p.Text)).TrimEnd() + "\n\n" + pf.Text("rules").TrimEnd() + "\n\n" + pf.Text("answer").TrimEnd() + "\n";
    }

    static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    /// <summary>Norm with spaces, hyphens and apostrophes removed, so a romanised "Song Yifan" equals "Song Yi Fan".</summary>
    static string Compact(string s) => System.Text.RegularExpressions.Regex.Replace(Norm(s), @"[\s\-\u2010-\u2015'\u2018\u2019\u02bc]+", "");
    static bool HasCjk(string s) => s.Any(c => c >= 0x2E80);
    static List<string> Tokens(string s) => System.Text.RegularExpressions.Regex.Split(Norm(s), @"[\s\-'\u2018\u2019\u02bc]+").Where(x => x.Length > 0).ToList();

    /// <summary>
    /// 2026-12-12 (owner: never take a name from the roster or the drama and make it an actor name): the character name an actor name is, or null. An actor is a character when it equals a
    /// character name (folded, t2s, case, spaces/hyphens/apostrophes ignored), when a FULL Chinese character name (3+ characters) stands inside it, when a full Latin character name (3+ words) stands in it
    /// as whole words (0.13.199: a one- or two-part name only by equality, as actors and characters share given names) ("Gu Chen" is in "Gu Chen Yi" but not in "Gu Chenxi"), or when the actor stands in the drama's title (a name the title gives is the drama's, not an actor's).
    /// </summary>
    public static string? CharacterOf(string actor, IEnumerable<string> characters, string? title = null)
    {
        var a = Compact(actor); if (a.Length == 0) return null;
        List<string>? at = null;
        foreach (var ch in characters)
        {
            var c = Compact(ch); if (c.Length == 0) continue;
            if (a == c) return ch;
            if (HasCjk(c)) { if (c.Length >= 3 && a.Contains(c, StringComparison.Ordinal)) return ch; }   // 0.13.199: only a full name (3+ characters) is contained; 文静 in 梁文静 is a shared given name
            else
            {
                var ct = Tokens(ch); if (ct.Count < 3) continue;   // 0.13.199: only a full name (3+ words) is contained; "Wen Jing" in "Liang Wen Jing" is a shared given name
                at ??= Tokens(actor);
                for (int i = 0; i + ct.Count <= at.Count; i++) if (at.Skip(i).Take(ct.Count).SequenceEqual(ct)) return ch;
            }
        }
        // the title's own words only: its #hashtags are where uploaders put the ACTORS ("#黄天崎 #刘蓝鸽"), so they never count
        var words = System.Text.RegularExpressions.Regex.Replace(title ?? "", @"[#＃]\S+", " ");
        if (!string.IsNullOrWhiteSpace(words) && (HasCjk(a) ? a.Length >= 2 : a.Length >= 4) && Compact(words).Contains(a, StringComparison.Ordinal)) return "the title: " + words.Trim();
        return null;
    }

    /// <summary>The character names known for the drama in the export folder: roster.checked.json (zh, en, alt, aliases) and cast.json (zh, en); none for a file that is missing. (roster.prompt.md is a prompt, not a list.)</summary>
    public static List<string> CharacterNames(string dir)
    {
        var names = new List<string>();
        void Add(JsonNode? n) { if (S(n)?.Trim() is { Length: > 0 } s) names.Add(s); }
        JsonNode? Read(string f) { try { var p = Path.Combine(dir, f); return System.IO.File.Exists(p) ? JsonNode.Parse(System.IO.File.ReadAllText(p)) : null; } catch (System.Text.Json.JsonException) { return null; } }
        foreach (var c in (Read(Roster.CheckedFile)?["characters"] as JsonArray ?? []).OfType<JsonObject>())
        {
            Add(c["zh"]); Add(c["en"]);
            foreach (var x in c["alt"] as JsonArray ?? []) Add(x);
            foreach (var x in c["aliases"] as JsonArray ?? []) Add(x is JsonObject o ? o["zh"] : x);
        }
        foreach (var c in (Read("cast.json")?["cast"] as JsonArray ?? []).OfType<JsonObject>()) { Add(c["zh"]); Add(c["en"]); }
        return names.Distinct().ToList();
    }

    static bool In(string name, string text) { var n = Compact(name); return n.Length > 0 && Compact(text).Contains(n, StringComparison.Ordinal); }

    /// <summary>
    /// Checks a record_leads answer against the comments it cites: a name is kept only when it stands (folded, case-insensitive) in the text of at least one cited comment that was shown; its
    /// <c>other</c> name likewise or it is cleared. A dropped name (or a name with no cited comment) goes to <c>dropped</c> with the reason. Result: {male, female, others, dropped, prompt}; never throws on a bad answer.
    /// </summary>
    public static JsonObject Check(JsonObject? answer, IReadOnlyList<Entry.Comment> comments, IReadOnlyCollection<string>? shown = null, IEnumerable<string>? characters = null, string? title = null)
    {
        // the character names the answer itself gives (the `character` fields) count as known too
        var chars = (characters ?? []).Concat(new[] { answer?["male"], answer?["female"] }.Concat(answer?["others"] as JsonArray ?? []).OfType<JsonObject>().Select(o => S(o["character"])).OfType<string>()).Where(x => x.Trim().Length > 0).ToList();
        var byId = comments.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Text);
        var visible = shown == null ? null : shown.ToHashSet();
        var dropped = new JsonArray(); var recited = new JsonArray();
        JsonObject? One(JsonNode? n, string role)
        {
            if (n is not JsonObject o) return null;
            var name = S(o["name"])?.Trim() ?? ""; if (name.Length == 0) return null;
            var cited = (o["comments"] as JsonArray ?? []).Select(S).OfType<string>().Select(x => x.Trim().Trim('[', ']')).Where(x => x.Length > 0).Distinct().ToList();
            var real = cited.Where(x => byId.ContainsKey(x) && (visible == null || visible.Contains(x))).ToList();
            void Drop(string why, string kind = "uncited") => dropped.Add(new JsonObject { ["kind"] = kind, ["role"] = role, ["name"] = name, ["comments"] = new JsonArray(cited.Select(x => (JsonNode?)x).ToArray()), ["why"] = why });
            if (real.Count == 0 && cited.Count > 0)
            {
                // The model mangled or invented the cited id: look for the name in every shown comment before dropping it.
                var found = comments.Where(c => (visible == null || visible.Contains(c.Id)) && In(name, c.Text)).Select(c => c.Id).Distinct().ToList();
                if (found.Count > 0)
                {
                    recited.Add(new JsonObject { ["role"] = role, ["name"] = name, ["cited"] = new JsonArray(cited.Select(x => (JsonNode?)x).ToArray()), ["comments"] = new JsonArray(found.Select(x => (JsonNode?)x).ToArray()) });
                    real = found;
                }
            }
            if (real.Count == 0) { Drop(cited.Count == 0 ? "cites no comment" : "cites no comment that was shown"); return null; }
            var holders = real.Where(x => In(name, byId[x])).ToList();
            if (holders.Count == 0) { Drop("the name is in none of the cited comments"); return null; }
            if (CharacterOf(name, chars, title) is { } hit) { Drop($"the name is a character (or the title) of the drama: {hit}", "is-character"); return null; }
            var other = S(o["other"])?.Trim(); if (other is { Length: 0 }) other = null;
            if (other != null && CharacterOf(other, chars, title) is { } hit2) { dropped.Add(new JsonObject { ["kind"] = "is-character", ["role"] = role, ["name"] = other, ["comments"] = new JsonArray(cited.Select(x => (JsonNode?)x).ToArray()), ["why"] = $"the other spelling of {name} is a character (or the title) of the drama: {hit2}" }); other = null; }
            var character = S(o["character"])?.Trim(); if (character is { Length: 0 }) character = null;
            if (other != null && !real.Any(x => In(other, byId[x]))) { dropped.Add(new JsonObject { ["role"] = role, ["name"] = other, ["comments"] = new JsonArray(cited.Select(x => (JsonNode?)x).ToArray()), ["why"] = $"the other spelling of {name} is in none of the cited comments" }); other = null; }
            return new JsonObject { ["name"] = name, ["other"] = other, ["character"] = character, ["comments"] = new JsonArray(holders.Select(x => (JsonNode?)x).ToArray()), ["agree"] = o["agree"] is JsonValue av && av.TryGetValue<int>(out var ag) ? ag : holders.Count };
        }
        var others = new JsonArray();
        foreach (var x in (answer?["others"] as JsonArray ?? []).OfType<JsonObject>()) if (One(x, S(x["role"]) ?? "other") is { } kept) { kept["role"] = S(x["role"]) ?? "other"; others.Add(kept); }
        return new JsonObject { ["male"] = One(answer?["male"], "male lead"), ["female"] = One(answer?["female"], "female lead"), ["others"] = others, ["dropped"] = dropped, ["recited"] = recited };
    }

    /// <summary>The problem rows for the dropped names: recorded, never a refusal; no repair applies (the comments cannot be repaired).</summary>
    public static IEnumerable<JsonObject> ProblemRows(JsonObject? leads)
    {
        foreach (var d in (leads?["dropped"] as JsonArray ?? []).OfType<JsonObject>())
            yield return DescribeProblems.Row(S(d["kind"]) == "is-character" ? "check:lead-is-character" : "check:lead-uncited", "leads", "leads." + (S(d["role"]) ?? "lead"), $"the leads step named \"{S(d["name"])}\" as the {S(d["role"])} but {S(d["why"])} (comments {string.Join(", ", (d["comments"] as JsonArray ?? []).Select(S))}): dropped", null, [], null, "low");
    }

    /// <summary>Problem rows for names kept after the model cited a comment id that was not shown: the name stands in other shown comments, so it is kept and re-cited (minor).</summary>
    public static IEnumerable<JsonObject> RecitedRows(JsonObject? leads)
    {
        foreach (var d in (leads?["recited"] as JsonArray ?? []).OfType<JsonObject>())
            yield return DescribeProblems.Row("check:lead-recited", "leads", "leads." + (S(d["role"]) ?? "lead"), $"the leads step cited comment(s) {string.Join(", ", (d["cited"] as JsonArray ?? []).Select(S))} for \"{S(d["name"])}\" that were not shown; the name stands in comment(s) {string.Join(", ", (d["comments"] as JsonArray ?? []).Select(S))}: kept and re-cited", null, [], null, "low");
    }

    /// <summary>The cast step's hint: the checked leads as one block, or "" when the step found none.</summary>
    public static string Hint(JsonObject? leads)
    {
        string Who(JsonNode? n) => n is JsonObject o ? S(o["name"]) + (S(o["other"]) is { Length: > 0 } x ? " / " + x : "") : "not stated";
        if (leads == null || (leads["male"] == null && leads["female"] == null && (leads["others"] as JsonArray ?? []).Count == 0)) return "";
        var sb = new StringBuilder("\n# Leads named in the viewer comments (a name here stands in a comment that states it; a hint for the actor fields)\n");
        sb.Append("- male lead's actor: ").Append(Who(leads["male"])).Append('\n').Append("- female lead's actor: ").Append(Who(leads["female"])).Append('\n');
        foreach (var o in (leads["others"] as JsonArray ?? []).OfType<JsonObject>()) sb.Append("- ").Append(S(o["role"])).Append("'s actor: ").Append(Who(o)).Append('\n');
        sb.Append("Give these as the `actor` (and `actorEn`) of the characters the story makes the male lead and the female lead; the actor of any other character stays null unless the uploader's words name it.\n");
        return sb.ToString();
    }

    /// <summary>The comments of the run folder (comments.all.json written by the export), or none.</summary>
    public static List<Entry.Comment> Load(string dir)
    {
        var f = Path.Combine(dir, AllComments);
        if (!System.IO.File.Exists(f)) return [];
        try { return (JsonNode.Parse(System.IO.File.ReadAllText(f)) as JsonArray ?? []).OfType<JsonObject>().Select(o => new Entry.Comment(S(o["id"]) ?? "", S(o["parent"]) ?? "root", S(o["text"]) ?? "")).Where(c => c.Id.Length > 0 && c.Text.Length > 0).ToList(); }
        catch (System.Text.Json.JsonException) { return []; }
    }

    /// <summary>comments.all.json: every stored comment, as the export keeps it.</summary>
    public static string ToJson(IEnumerable<Entry.Comment> comments) => new JsonArray(comments.Select(c => (JsonNode)new JsonObject { ["id"] = c.Id, ["parent"] = c.Parent, ["text"] = c.Text }).ToArray())
        .ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
