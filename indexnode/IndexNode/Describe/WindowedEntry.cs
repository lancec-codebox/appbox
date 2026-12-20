using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.170: the adapter from a `describe run` folder (the windowed flow) to the folder layout <see cref="Entry.FromStepsV3"/> reads. Used by both the describe stage and `describe ingest --v3`.
/// FromStepsV3 reads a folder only, so the v3 layout is written to the subfolder <see cref="Sub"/> of the run folder; the run's own files are never touched.
/// The flow has no review step: review/corrections.json is empty. A run whose fix-up did not run is refused unless <c>allowUnfixed</c>; the entry source says "windowed" and the fix-up state.
/// </summary>
public static class WindowedEntry
{
    public const string Sub = "v3";
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>True when the folder is a describe run output (roster.windowed.json), not an old step-by-step export.</summary>
    public static bool IsRun(string dir) => File.Exists(Path.Combine(dir, "roster.windowed.json"));

    static JsonObject? Load(string f) { try { return File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f)) as JsonObject : null; } catch (JsonException) { return null; } }

    /// <summary>The fix-up state of a run: (fixed up, why not). From result.json; a run without one counts as fixed up only when claims.fixed.json exists.</summary>
    /// <summary>The tail of entrySource a windowed entry carries: the ONE function both the plan (Plan) and the live pre-model check (Entry.ExpectedDramaSource) use.</summary>
    public static string SourceSuffix(string? promptSet, bool fixedUp, string? why) =>
        $"; windowed{(promptSet is { Length: > 0 } ? " " + promptSet : "")}, fixup {(fixedUp ? "applied" : "NOT RUN (" + why + ")")}";

    public static (bool FixedUp, string? Why) FixupState(string dir)
    {
        var res = Load(Path.Combine(dir, "result.json"));
        // 0.13.174: a faces re-pick (describe run --to faces) rewrites result.json with state "faces": it says nothing of the fix-up, so the fixed files decide
        if ((string?)res?["state"] != "faces" && res?["fixedUp"] is JsonValue fv && fv.TryGetValue<bool>(out var b)) return b ? (true, null) : (false, (string?)res["fixup"] ?? "not fixed up");
        return File.Exists(Path.Combine(dir, "claims.fixed.json")) ? (true, null) : (false, "no claims.fixed.json");
    }

    /// <summary>Writes the v3 layout under dir/v3 and returns it, or the reasons it cannot (missing run files; the fix-up did not run and allowUnfixed is off).</summary>
    public static (string? V3Dir, List<string> Bad, (bool FixedUp, string? Why) Fixup) Build(string dir, bool allowUnfixed, JsonArray? repairs = null)
    {
        var bad = new List<string>();
        var fix = FixupState(dir);
        if (!fix.FixedUp && !allowUnfixed) bad.Add($"not fixed up ({fix.Why}): no entry is written without the fix-up (describe allowUnfixed to allow it)");
        JsonObject? Need(params string[] names)
        {
            foreach (var n in names) if (Load(Path.Combine(dir, n)) is { } o) return o;
            bad.Add($"{names[0]} is missing from the describe run"); return null;
        }
        var gate = Need("gate.json");
        if (gate != null && (bool?)gate["pass"] != true) return (null, ["gated: " + string.Join("; ", ((JsonArray?)gate["reasons"] ?? []).Select(x => (string?)x))], fix);   // a gated drama has no other step output
        var roster = Need(fix.FixedUp ? "roster.fixed.json" : "roster.windowed.json", "roster.windowed.json");
        var claims = Need(fix.FixedUp ? "claims.fixed.json" : "claims.windowed.json", "claims.windowed.json");
        var desc = Need("description.json"); var plot = Need("plot.json"); var cast = Need("cast.json"); var tags = Need("tags.json");
        var critic = Load(Path.Combine(dir, "critic.json")) ?? new JsonObject { ["decision"] = "off" };   // 0.13.171: the critic is a setting, off by default
        repairs ??= Load(Path.Combine(dir, DescribeProblems.RepairsFile))?["repairs"] as JsonArray ?? [];
        var faces = Load(Path.Combine(dir, "faces.json")) ?? new JsonObject { ["faces"] = new JsonArray() };
        if (bad.Count > 0) return (null, bad, fix);
        // 0.13.171: the applied repairs over copies of the step outputs (the run's own files are never changed)
        desc = (JsonObject)desc!.DeepClone(); plot = (JsonObject)plot!.DeepClone(); cast = (JsonObject)cast!.DeepClone(); faces = (JsonObject)faces.DeepClone();
        roster = (JsonObject)roster!.DeepClone(); tags = (JsonObject)tags!.DeepClone();
        // the cast answer wrote names where roster ids belong (543 entries of the Dec 12-15 run): map them by name first, so the repairs, the merges and the entry see roster ids
        var mapped = Cast.MapNames(cast["cast"] as JsonArray ?? [], roster);
        DescribeProblems.Overlay(desc, plot, cast, faces, repairs, roster, tags);
        // 0.13.172: one cast row per character after the window and fix-up merges too (same.json's gone map: dropped id -> kept id)
        var gone = (Load(Path.Combine(dir, "same.json"))?["gone"] as JsonObject ?? []).Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => (string)kv.Value!);
        Cast.Collapse(cast["cast"] as JsonArray ?? [], gone, faces["faces"] as JsonArray);
        var v3 = Path.Combine(dir, Sub);
        if (Directory.Exists(v3)) Directory.Delete(v3, true);
        void Put(string rel, JsonNode n) { var f = Path.Combine(v3, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)!); TextFile.WriteAllText(f, n.ToJsonString(Pretty)); }
        Put("gate.json", gate!.DeepClone());
        if (mapped.Count > 0) Put(Path.Combine(Cast.Folder, "mapped.json"), new JsonObject { ["mapped"] = new JsonArray(mapped.Select(m => (JsonNode?)m).ToArray()) });
        Put(Roster.CheckedFile, roster!.DeepClone());
        Put(Path.Combine("faces", "checked.json"), faces.DeepClone());
        Put(Path.Combine(Story.Folder, "checked.json"), new JsonObject { ["v"] = 1, ["claims"] = claims!["claims"]?.DeepClone() ?? new JsonArray() });
        var sum = new JsonObject { ["title"] = desc!["title"]?.DeepClone(), ["officialName"] = desc["officialName"]?.DeepClone(), ["description"] = desc["description"]?.DeepClone(), ["plotOutline"] = plot!["plotOutline"]?.DeepClone() };
        Put(Path.Combine(Summary.Folder, "checked.json"), sum);
        // the cast step names no faces: each member gets the faces the faces step paired with it, sure ones first (the first is its cluster)
        static int Rank(string? s) => s switch { "high" => 0, "medium" => 1, _ => 2 };
        var fl = ((JsonArray?)faces["faces"] ?? []).OfType<JsonObject>().Where(f => (string?)f["c"] is { Length: > 0 } c && c != "?" && f["face"] is JsonValue).ToList();
        var castOut = new JsonArray();
        foreach (var c in ((JsonArray?)cast!["cast"] ?? []).OfType<JsonObject>())
        {
            var cc = (JsonObject)c.DeepClone(); var id = (string?)c["c"];
            cc["faces"] = new JsonArray(fl.Where(f => (string?)f["c"] == id).OrderBy(f => Rank((string?)f["sure"])).Select(f => (JsonNode?)(int)f["face"]!).ToArray());
            castOut.Add(cc);
        }
        // THE RESULT: v3/cast/checked.json is the cast as written into the entry (after the repair and the merges). run/cast.json is the cast step's raw answer, before both: never read it as the result.
        Put(Path.Combine(Cast.Folder, "checked.json"), new JsonObject { ["v"] = 1, ["cast"] = castOut });
        Put(Path.Combine("critic", "decision.json"), critic!.DeepClone());
        Put(Path.Combine("review", "corrections.json"), new JsonObject { ["v"] = 1, ["after"] = new JsonObject(), ["corrections"] = new JsonArray(), ["note"] = "windowed flow: no review step" });
        Put(Path.Combine("tags", "reply.txt"), tags!.DeepClone());
        if (Load(Path.Combine(dir, "faces.reply.json")) is { } fr) Put(Path.Combine("faces", "reply.txt"), fr);   // 0.13.171 P1: the faces call's raw answer
        return (v3, bad, fix);
    }

    /// <summary>The v3 plan from a describe run folder: the adapter, then FromStepsV3 unchanged; the source names the windowed flow and its fix-up.</summary>
    /// <remarks>0.13.171 problems mode (<paramref name="problems"/> not null): content checks and the critic add rows instead of refusing; the entry carries entryProblems, the settled
    /// record of problems.json when the run has one, else these rows (open). Only a missing input, a gated drama or the fix-up rule still refuses.</remarks>
    public static (Entry.PlanV3? Plan, List<string> Bad) Plan(string dir, string upload, string nowUtc, string work, bool allowUnfixed, string? dramaKey = null, List<JsonObject>? problems = null, JsonArray? repairs = null)
    {
        var (v3, bad, fix) = Build(dir, allowUnfixed, repairs);
        if (v3 == null) return (null, bad);
        var (p, bad3) = Entry.FromStepsV3(v3, upload, nowUtc, work, dramaKey, problems);
        if (p == null) return (null, bad3);
        if (problems != null)
        {
            var rec = Load(Path.Combine(dir, DescribeProblems.File));
            var rows = rec?["problems"] is JsonArray ra && repairs == null ? ra.OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList() : DescribeProblems.Number(problems.Select(x => (JsonObject)x.DeepClone()).ToList());
            var n = rec != null && repairs == null ? new DescribeProblems.Counts((int?)rec["found"] ?? rows.Count, (int?)rec["repaired"] ?? 0, (int?)rec["standing"] ?? 0, (int?)rec["open"] ?? 0) : DescribeProblems.Count(rows, rows.Count);
            p.Upload.Row["entryProblems"] = DescribeProblems.ForEntry(rows, n);
            p.Upload.Notes.Add($"problems: {n.Found} found, {n.Repaired} repaired, {n.Standing} standing, {n.Open} open");
        }
        var ps = Load(Path.Combine(dir, "result.json"))?["promptSet"]?.ToString();
        p.Upload.Row["entrySource"] = (string?)p.Upload.Row["entrySource"] + SourceSuffix(ps, fix.FixedUp, fix.Why);
        if (!fix.FixedUp) p.Upload.Notes.Add($"NOT FIXED UP: {fix.Why} ({(fix.Why?.StartsWith("refused:", StringComparison.Ordinal) == true ? "written anyway: every reviewer endpoint filtered the fix-up prompt; problem record fixup-refused" : "written only because allowUnfixed is on")})");
        return (p, []);
    }
}
