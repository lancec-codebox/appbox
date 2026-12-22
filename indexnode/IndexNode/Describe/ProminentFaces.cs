using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 2026-12-21 (owner gate, after g-EwGZwSrAjTo: two credited male leads and only one got a face): PROMINENT FACES MUST BE CAST. The entry's faces are ranked by appearances (face samples on screen);
/// a face in the top <see cref="Top"/>, or with at least <see cref="Share"/> of the top face's appearances, that no cast row owns blocks the write (<see cref="Source"/>). One reviewer step per such face
/// (its still, first/last time, the cast list, the credited persons no row has) answers who it is; <see cref="Apply"/> adds a cast row for it (or gives it to an existing row) and hands it the credit it names.
/// A role the reviewer does not give is "main". Pure apart from <see cref="ReviewAsync"/>.
/// </summary>
public static class ProminentFaces
{
    public const string Source = "gate:prominent-face";
    public const int Top = 6;
    public const double Share = 0.25;

    public sealed record Face(int Id, int Count, int Rank, double First, double Last);

    /// <summary>Whether the gate runs in the windowed write (FromStepsV3) when it is not asked for: setting INDEXNODE_PROMINENT_FACES=1 (off until the owner has seen the dry run).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("INDEXNODE_PROMINENT_FACES") == "1";

    /// <summary>The prominent faces no cast row owns, most appearances first. counts: face -> appearances (negative faces are no face); first/last: face -> times, when known.</summary>
    public static List<Face> Uncast(IReadOnlyDictionary<int, int> counts, IEnumerable<int> castFaces, IReadOnlyDictionary<int, (double First, double Last)>? span = null, int top = Top, double share = Share)
    {
        var owned = castFaces.ToHashSet();
        var ranked = counts.Where(kv => kv.Key >= 0 && kv.Value > 0).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).ToList();
        if (ranked.Count == 0) return [];
        int max = ranked[0].Value; var res = new List<Face>();
        for (int i = 0; i < ranked.Count; i++)
        {
            var (f, n) = (ranked[i].Key, ranked[i].Value);
            if (owned.Contains(f) || !(i < top || n >= share * max)) continue;
            var (a, b) = span != null && span.TryGetValue(f, out var s) ? s : (double.NaN, double.NaN);
            res.Add(new Face(f, n, i + 1, a, b));
        }
        return res;
    }

    /// <summary>From face samples (face -> times, as cast/faces.json holds them).</summary>
    public static List<Face> Uncast(IReadOnlyDictionary<int, List<double>> samples, IEnumerable<int> castFaces, int top = Top, double share = Share) =>
        Uncast(samples.ToDictionary(kv => kv.Key, kv => kv.Value.Count), castFaces, samples.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => (kv.Value.Min(), kv.Value.Max())), top, share);

    public const string LeadFaceSource = "check:lead-face";

    /// <summary>
    /// Owner 2026-12-21 (g-MdxT1FgxP3E: the roster gave the male lead a credit and no face, and made the man with the face "second lead"): the lead rows with no face while a second-lead row owns a
    /// prominent face. Itself a gate trigger (<see cref="LeadFaceSource"/>), whether or not a prominent face is uncast. Returns the lead rows' English names.
    /// </summary>
    public static List<string> LeadFaceSmells(JsonArray cast, IReadOnlyDictionary<int, int> counts, int top = Top, double share = Share)
    {
        var ranked = counts.Where(kv => kv.Key >= 0 && kv.Value > 0).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).ToList();
        if (ranked.Count == 0) return [];
        int max = ranked[0].Value; var prominent = ranked.Where((kv, i) => i < top || kv.Value >= share * max).Select(kv => kv.Key).ToHashSet();
        bool Has(JsonObject c) => ((c["faces"] as JsonArray) ?? []).Any(x => x is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0);
        var rows = cast.OfType<JsonObject>().ToList();
        if (!rows.Any(c => RoleLabels.IsSecond((string?)c["role"]) && ((c["faces"] as JsonArray) ?? []).Any(x => x is JsonValue v && v.TryGetValue<int>(out var i) && prominent.Contains(i)))) return [];
        return rows.Where(c => RoleLabels.IsLead((string?)c["role"]) && !Has(c)).Select(c => (string?)c["character"]?["en"] ?? "?").ToList();
    }

    /// <summary>The faces every row of an entryCast owns.</summary>
    public static List<int> CastFaces(JsonArray cast) =>
        cast.OfType<JsonObject>().SelectMany(c => ((c["faces"] as JsonArray) ?? []).Select(x => x is JsonValue v && v.TryGetValue<int>(out var i) ? i : -1)).Where(i => i >= 0).Distinct().ToList();

    /// <summary>The windowed flow's folder: faces/checked.json (seen per face) against cast/checked.json (faces per row, "also" included).</summary>
    public static List<Face> UncastFromSteps(string dir, int top = Top, double share = Share)
    {
        JsonObject? Read(string rel) { var f = Path.Combine(dir, rel); return File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f)) as JsonObject : null; }
        var faces = ((Read(Path.Combine("faces", "checked.json"))?["faces"] as JsonArray) ?? []).OfType<JsonObject>().Where(f => f["face"] != null).ToList();
        var counts = new Dictionary<int, int>(); foreach (var f in faces) counts[(int)f["face"]!] = (int?)f["seen"] ?? 0;
        var owned = CastFaces((Read(Path.Combine(Cast.Folder, "checked.json"))?["cast"] as JsonArray) ?? []);
        return Uncast(counts, owned, null, top, share);
    }

    public static string Summarize(IEnumerable<Face> faces) => string.Join("; ", faces.Select(f => $"face {f.Id} (rank {f.Rank}, {f.Count} appearances)"));

    /// <summary>The problems row for a blocked or settled entry.</summary>
    public static JsonObject Row(string what, string? c = null) => DescribeProblems.Row(Source, "cast", "cast.face", what, c, ["cast.face"], null, "high");

    static readonly Regex Unassigned = new(@"unassigned \((?<p>[^)]*)\)", RegexOptions.Compiled);

    /// <summary>The credited persons no cast row has: the "unassigned (A; B)" parts of the credits:persons repair rows in entryProblems, minus any person who is the actor of a row now (by any of their names, folded).</summary>
    public static List<string> UnassignedCredits(string? problemsJson, JsonArray cast)
    {
        var res = new List<string>();
        if (string.IsNullOrWhiteSpace(problemsJson) || JsonNode.Parse(problemsJson) is not JsonObject o) return res;
        var actors = cast.OfType<JsonObject>().SelectMany(c => new[] { (string?)c["actor"], (string?)c["actorEn"] }).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => Key(s!)).ToHashSet();
        foreach (var row in (o["problems"] as JsonArray ?? []).OfType<JsonObject>().Where(r => (string?)r["source"] == RepairCreditsCommand.Source))
            foreach (Match m in Unassigned.Matches((string?)row["what"] ?? ""))
                foreach (var p in m.Groups["p"].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var person = CreditNames.Persons(p).FirstOrDefault(); if (person == null || person.Names.Any(n => actors.Contains(Key(n)))) continue;
                    if (!res.Contains(person.ToString())) res.Add(person.ToString());
                }
        return res;
    }

    static string Key(string s) => Regex.Replace(Entry.Fold(s).ToLowerInvariant(), @"[\s\-'.]+", "");

    static string Fmt(double t) => double.IsNaN(t) ? "?" : TimeSpan.FromSeconds(t).ToString(t >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    /// <summary>The reviewer's prompt: one prominent face, the cast as it stands, the credited persons without a row.</summary>
    public static string Prompt(Face f, JsonArray cast, IReadOnlyList<string> unassigned)
    {
        var pf = PromptFile.Load("prominent-face"); var rows = new StringBuilder();
        foreach (var c in cast.OfType<JsonObject>())
            rows.AppendLine($"- {(string?)c["character"]?["en"]} | {(string?)c["character"]?["zh"] ?? "-"} | {(string?)c["role"]} | actor {((string?)c["actor"] is { Length: > 0 } a ? a : "-")} | faces {c["faces"]?.ToJsonString() ?? "[]"} | {(string?)c["who"]}");
        return pf.Fill("task", ("face", f.Id.ToString()), ("count", f.Count.ToString()), ("rank", f.Rank.ToString()), ("first", Fmt(f.First)), ("last", Fmt(f.Last)),
            ("cast", rows.ToString().TrimEnd()), ("credits", unassigned.Count == 0 ? "(none)" : string.Join("\n", unassigned.Select(u => "- " + u)))).TrimEnd() + "\n\n" + pf.Text("answer").TrimEnd();
    }

    /// <summary>
    /// Adds the face to the cast: to the existing row the answer names (character.en, folded), else as a new row (role from the answer when it is one of <see cref="Cast.Roles"/>, else main). A credit the answer
    /// names that is one of <paramref name="unassigned"/> and that the row has none for becomes the row's actor/actorEn. Returns what was done (for the problems row), null when the answer is unusable.
    /// </summary>
    public static string? Apply(JsonArray cast, Face face, JsonObject? answer, IReadOnlyList<string> unassigned)
    {
        if (answer == null) return null;
        var en = (Describe.Txt(answer["character"]?["en"]) ?? Describe.Txt(answer["existing"]) ?? "").Trim();
        if (en.Length == 0) return null;
        var row = cast.OfType<JsonObject>().FirstOrDefault(c => Key(en) == Key((string?)c["character"]?["en"] ?? ""));
        string how;
        if (row != null)
        {
            var fs = row["faces"] as JsonArray ?? (JsonArray)(row["faces"] = new JsonArray());
            if (!fs.Any(x => x is JsonValue v && v.TryGetValue<int>(out var i) && i == face.Id)) fs.Add(face.Id);
            row["cluster"] ??= face.Id; how = $"face {face.Id} given to {en}";
        }
        else
        {
            var role = RoleLabels.Normalize(Describe.Txt(answer["role"])) is { } r && Cast.Roles.Contains(r) ? r : "main";
            row = new JsonObject
            {
                ["role"] = role, ["villain"] = answer["villain"] is JsonValue vv && vv.TryGetValue<bool>(out var vb) && vb, ["actor"] = null, ["actorEn"] = null, ["who"] = (Describe.Txt(answer["who"]) ?? "").Trim(),
                ["character"] = new JsonObject { ["en"] = Cast.TitleCase(en), ["zh"] = Describe.Txt(answer["character"]?["zh"]) ?? "", ["alt"] = new JsonArray() },
                ["cluster"] = face.Id, ["faces"] = new JsonArray(face.Id),
            };
            cast.Add(row); how = $"face {face.Id} added as {role} {en}";
        }
        if (Describe.Txt(answer["actor"]) is { Length: > 0 } actor && string.IsNullOrEmpty((string?)row["actor"]))
        {
            var p = CreditNames.Persons(actor).FirstOrDefault();
            var hit = p == null ? null : unassigned.FirstOrDefault(u => CreditNames.Persons(u).FirstOrDefault() is { } up && up.Names.Any(n => p.Names.Any(m => Key(m) == Key(n))));
            if (hit != null && CreditNames.Persons(hit).First() is { } person) { row["actor"] = person.Primary; row["actorEn"] = person.Latin; how += $", credit {person}"; }
        }
        return how;
    }

    public const string LeadDecisionSource = "gate:lead-face";

    /// <summary>Keeps one row per (source, status, what) of the check:lead-face / gate:lead-face rows (repeated passes stacked identical ones); found/open/repaired follow.</summary>
    public static string? DedupeLead(string? problems)
    {
        if (string.IsNullOrWhiteSpace(problems) || JsonNode.Parse(problems) is not JsonObject o || o["problems"] is not JsonArray rows) return problems;
        var seen = new HashSet<string>(); int dropOpen = 0, dropRep = 0;
        foreach (var r in rows.OfType<JsonObject>().ToList())
        {
            var src = (string?)r["source"]; if (src != LeadFaceSource && src != LeadDecisionSource) continue;
            if (seen.Add($"{src}|{(string?)r["status"]}|{(string?)r["what"]}")) continue;
            rows.Remove(r); if ((string?)r["status"] == "repaired") dropRep++; else dropOpen++;
        }
        if (dropOpen + dropRep == 0) return problems;
        void Sub(string k, int n) { if (n > 0 && o[k] is JsonValue v && v.TryGetValue<int>(out var x)) o[k] = Math.Max(0, x - n); }
        Sub("found", dropOpen + dropRep); Sub("open", dropOpen); Sub("repaired", dropRep);
        return o.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Marks the open gate:lead-face entryCover row repaired (the cover was rebuilt); counts follow. Returns the problems unchanged when there is none.</summary>
    public static string? CoverRepaired(string? problems)
    {
        if (string.IsNullOrWhiteSpace(problems) || JsonNode.Parse(problems) is not JsonObject o || o["problems"] is not JsonArray rows) return problems;
        int n = 0;
        foreach (var r in rows.OfType<JsonObject>().Where(r => (string?)r["source"] == LeadDecisionSource && (string?)r["field"] == "entryCover" && (string?)r["status"] == "open")) { r["status"] = "repaired"; n++; }
        if (n == 0) return problems;
        if (o["open"] is JsonValue ov && ov.TryGetValue<int>(out var x)) o["open"] = Math.Max(0, x - n);
        o["repaired"] = (o["repaired"] is JsonValue rv && rv.TryGetValue<int>(out var y) ? y : 0) + n;
        return o.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    static string RowLine(JsonObject c) => $"{(string?)c["character"]?["en"]} | {(string?)c["character"]?["zh"] ?? "-"} | {(string?)c["role"]} | actor {((string?)c["actor"] is { Length: > 0 } a ? a : "-")} | faces {c["faces"]?.ToJsonString() ?? "[]"} | {(string?)c["who"]}";
    static bool HasFace(JsonObject c) => ((c["faces"] as JsonArray) ?? []).Any(x => x is JsonValue v && v.TryGetValue<int>(out var i) && i >= 0);

    /// <summary>The lead-face case: the first lead row with no face, and the second-lead row that owns the most prominent face (its face first). Null when there is no such pair.</summary>
    public static (JsonObject Lead, JsonObject Holder, Face Face)? LeadCase(JsonArray cast, IReadOnlyDictionary<int, List<double>> samples)
    {
        var counts = samples.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
        if (LeadFaceSmells(cast, counts).Count == 0) return null;
        var ranked = counts.Where(kv => kv.Key >= 0 && kv.Value > 0).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Select((kv, i) => (Face: kv.Key, N: kv.Value, Rank: i + 1)).ToList();
        var rows = cast.OfType<JsonObject>().ToList();
        var lead = rows.FirstOrDefault(c => RoleLabels.IsLead((string?)c["role"]) && !HasFace(c)); if (lead == null) return null;
        foreach (var r in ranked)
            if (rows.FirstOrDefault(c => RoleLabels.IsSecond((string?)c["role"]) && ((c["faces"] as JsonArray) ?? []).Any(x => x is JsonValue v && v.TryGetValue<int>(out var i) && i == r.Face)) is { } holder)
                return (lead, holder, new Face(r.Face, r.N, r.Rank, samples[r.Face].Min(), samples[r.Face].Max()));
        return null;
    }

    public static string LeadPrompt(JsonObject lead, JsonObject holder, Face f, JsonArray cast, IReadOnlyList<string> credits)
    {
        var pf = PromptFile.Load("lead-face"); var rows = string.Join("\n", cast.OfType<JsonObject>().Select(c => "- " + RowLine(c)));
        string ln = (string?)lead["character"]?["en"] ?? "?", hn = (string?)holder["character"]?["en"] ?? "?";
        return pf.Fill("task", ("lead", ln), ("holder", hn), ("face", f.Id.ToString()), ("count", f.Count.ToString()), ("rank", f.Rank.ToString()), ("first", Fmt(f.First)), ("last", Fmt(f.Last)),
            ("leadRow", RowLine(lead)), ("holderRow", RowLine(holder)), ("cast", rows), ("credits", credits.Count == 0 ? "(none)" : string.Join("\n", credits.Select(u => "- " + u)))).TrimEnd()
            + "\n\n" + pf.Text("answer").TrimEnd().Replace("{lead}", ln).Replace("{holder}", hn).Replace("{face}", f.Id.ToString());
    }

    /// <summary>
    /// Applies the reviewer's decision to the cast. move: the face leaves the holder for the lead row (the holder's credit goes with it when the lead has none); swap: the two rows exchange roles;
    /// leave / unusable: nothing. Returns what was done (for the gate:lead-face row), null when nothing changed.
    /// </summary>
    public static string? ApplyLead(JsonObject lead, JsonObject holder, Face f, JsonObject? answer)
    {
        string ln = (string?)lead["character"]?["en"] ?? "?", hn = (string?)holder["character"]?["en"] ?? "?"; var why = Describe.Txt(answer?["why"]);
        switch (Describe.Txt(answer?["decision"])?.Trim().ToLowerInvariant())
        {
            case "move":
            {
                var hf = holder["faces"] as JsonArray ?? []; foreach (var x in hf.ToList()) if (x is JsonValue v && v.TryGetValue<int>(out var i) && i == f.Id) hf.Remove(x);
                if ((int?)holder["cluster"] == f.Id) holder["cluster"] = hf.Select(x => (int?)x).FirstOrDefault();
                var lf = lead["faces"] as JsonArray ?? (JsonArray)(lead["faces"] = new JsonArray()); lf.Add(f.Id); lead["cluster"] ??= f.Id;
                string credit = "";
                if (string.IsNullOrEmpty((string?)lead["actor"]) && !string.IsNullOrEmpty((string?)holder["actor"])) { lead["actor"] = holder["actor"]?.DeepClone(); lead["actorEn"] = holder["actorEn"]?.DeepClone(); holder["actor"] = null; holder["actorEn"] = null; credit = $", credit {(string?)lead["actor"]} followed the face"; }
                return $"face {f.Id} moved from {hn} to the lead {ln}{credit}" + (why == null ? "" : $" ({why})");
            }
            case "swap":
            {
                (lead["role"], holder["role"]) = (holder["role"]?.DeepClone(), lead["role"]?.DeepClone());
                return $"{hn} (face {f.Id}) is the lead and {ln} the {(string?)lead["role"]}: roles swapped" + (why == null ? "" : $" ({why})");
            }
            default: return null;
        }
    }
    /// <summary>What the gate did to a plan's upload row: the faces it found, what the reviewer settled, the ones left, the lead-face rows.</summary>
    public sealed record Outcome(List<Face> Found, List<string> Done, List<Face> Left, List<string> LeadFace, bool Changed);

    /// <summary>
    /// THE GATE, after the cast and before the write (owner 2026-12-21): the plan row's entryCast against the face samples of the run (cast.zip's cast/faces.json, read by the caller: face -> times).
    /// Prominent uncast faces and lead rows without a face (while a second lead has a prominent face) each go to the reviewer (<paramref name="ask"/>: prompt and stills -> answer); its answers are applied
    /// to the entryCast, and a <see cref="Source"/> / <see cref="LeadFaceSource"/> row is added to entryProblems for each (settled when the reviewer gave the face a row, open when not). Returns null when nothing triggers.
    /// </summary>
public static async Task<Outcome?> GateAsync(JsonObject uploadRow, IReadOnlyDictionary<int, List<double>> samples, Func<string, IReadOnlyList<byte[]>, Task<JsonObject?>> ask, Func<Face, IReadOnlyList<byte[]>>? stills = null, Func<string, IReadOnlyList<byte[]>, Task<JsonObject?>>? askLead = null)
    {
        var cast = JsonNode.Parse((string?)uploadRow["entryCast"] ?? "[]") as JsonArray ?? [];
        var counts = samples.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
        var found = Uncast(samples, CastFaces(cast)); var smell = LeadFaceSmells(cast, counts);
        if (found.Count == 0 && smell.Count == 0) return null;
        var un = UnassignedCredits(uploadRow["entryProblems"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : null, cast);
        var (done, left) = await ReviewAsync(ask, cast, found, un, stills);
        string? problems = uploadRow["entryProblems"] is JsonValue v && v.TryGetValue<string>(out var s0) ? s0 : null;
        foreach (var d in done) problems = RepairRecord.AddProblem(problems, Source, "cast", "cast.face", d);
        foreach (var f in left) problems = RepairRecord.AddProblem(problems, Source, "cast", "cast.face", $"{Summarize([f])} has no cast row (the reviewer gave none)", "open");
        int leadDone = 0;
        if (askLead != null && LeadCase(cast, samples) is { } lc)
        {
            var how = ApplyLead(lc.Lead, lc.Holder, lc.Face, await askLead(LeadPrompt(lc.Lead, lc.Holder, lc.Face, cast, un), stills?.Invoke(lc.Face) ?? []));
            if (how != null)
            {
                leadDone++; problems = RepairRecord.AddProblem(problems, LeadDecisionSource, "cast", "cast.face", how);
                if (how.Contains("roles swapped")) problems = RepairRecord.AddProblem(problems, LeadDecisionSource, "pictures", "entryCover", "the lead rows changed: entry/cover.jpg and entryCoverCast are not rebuilt by this pass", "open");
            }
            else problems = RepairRecord.AddProblem(problems, LeadDecisionSource, "cast", "cast.face", $"the lead {(string?)lc.Lead["character"]?["en"]} has no face and {(string?)lc.Holder["character"]?["en"]} holds face {lc.Face.Id}: the reviewer left it (or gave no answer)", "open");
        }
        var stillLead = LeadFaceSmells(cast, counts);
        foreach (var l in smell) problems = RepairRecord.AddProblem(problems, LeadFaceSource, "cast", "cast.face", $"the lead {l} has no face while a second lead has a prominent face{(stillLead.Contains(l) ? "" : " (settled by the reviewer)")}", stillLead.Contains(l) ? "open" : "repaired");
        bool changed = done.Count > 0 || leadDone > 0;
        if (changed) uploadRow["entryCast"] = cast.ToJsonString();
        uploadRow["entryProblems"] = DedupeLead(problems);
        return new Outcome(found, done, left, smell, changed);
    }

    /// <summary>The face's stills from cast.zip: its portrait and up to two candidate head shots (cast/portrait_&lt;face&gt;.jpg, cast/cand_hs_&lt;face&gt;_&lt;k&gt;.jpg); nothing when the zip holds none.</summary>
    public static async Task<IReadOnlyList<byte[]>> StillsAsync(IJobSource src, int face, CancellationToken ct)
    {
        var res = new List<byte[]>();
        if (await src.ReadAsync($"cast/portrait_{face}.jpg", ct) is { Length: > 0 } p) res.Add(p);
        for (int k = 0; k < 4 && res.Count < 3; k++) if (await src.ReadAsync($"cast/cand_hs_{face}_{k}.jpg", ct) is { Length: > 0 } b) res.Add(b);
        return res;
    }

    /// <summary>One reviewer call per uncast face (stills: the face's picture bytes when known). Faces with no usable answer stay in <paramref name="left"/>.</summary>
    public static async Task<(List<string> Done, List<Face> Left)> ReviewAsync(Func<string, IReadOnlyList<byte[]>, Task<JsonObject?>> ask, JsonArray cast, IReadOnlyList<Face> faces, IReadOnlyList<string> unassigned,
        Func<Face, IReadOnlyList<byte[]>>? stills = null)
    {
        var done = new List<string>(); var left = new List<Face>(); var open = unassigned.ToList();
        foreach (var f in faces)
        {
            var how = Apply(cast, f, await ask(Prompt(f, cast, open), stills?.Invoke(f) ?? []), open);
            if (how == null) { left.Add(f); continue; }
            done.Add(how); open = open.Where(u => !how.Contains("credit " + u, StringComparison.Ordinal)).ToList();
        }
        return (done, left);
    }
}
