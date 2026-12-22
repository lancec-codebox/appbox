using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// The describe flow's full tool list (describe-fixes item 3): one strict function per step. Every describe call sends the SAME list, so the tools are part of the cached prefix
/// (designs/describe-cache-layout.md), and tool_choice picks the step's tool. Strict: every property required, no others; an absent value is null. Kept in step with drama-index
/// scripts/describe_tools.py.
/// </summary>
public static class DescribeTools
{
    static JsonObject O(params (string K, JsonNode V)[] props)
    {
        var p = new JsonObject(); foreach (var (k, v) in props) p[k] = v;
        return new JsonObject { ["type"] = "object", ["properties"] = p, ["required"] = new JsonArray(props.Select(x => (JsonNode?)x.K).ToArray()), ["additionalProperties"] = false };
    }
    static JsonObject A(JsonNode items) => new() { ["type"] = "array", ["items"] = items };
    static JsonObject T(string t) => new() { ["type"] = t };
    static JsonObject Null(string t) => new() { ["type"] = new JsonArray(t, "null") };
    static JsonObject Enum(params string[] xs) => new() { ["type"] = "string", ["enum"] = new JsonArray(xs.Select(x => (JsonNode?)x).ToArray()) };
    static JsonObject OrNull(JsonNode n) => new() { ["anyOf"] = new JsonArray(n, T("null")) };
    static JsonObject AnyOf(params JsonNode[] ns) => new() { ["anyOf"] = new JsonArray(ns) };
    static JsonObject S => T("string");
    static JsonObject Times => A(S);
    static JsonObject EnZh => O(("en", S), ("zh", S));
    static JsonObject Character => O(("id", S), ("zh", S), ("en", S), ("alt", A(S)), ("aliases", A(O(("zh", S), ("kind", Enum("name", "title"))))), ("who", S), ("times", Times));
    static JsonObject Face => O(("face", T("integer")), ("c", S), ("times", Times), ("sure", Enum("high", "low")));
    /// <summary>0.13.172 B: the faces answer also carries the face's look (no extra call): gender, age band, one short phrase; mixed when the stills show different people.</summary>
    static JsonObject Looks => O(("gender", Enum("woman", "man", "unclear")), ("age", Enum("child", "teen", "20s", "30s", "40s", "50s", "60+")), ("phrase", S));
    static JsonObject FaceLooks => O(("face", T("integer")), ("c", S), ("times", Times), ("sure", Enum("high", "low")), ("looks", Looks), ("mixed", T("boolean")),
        ("portrait", Null("integer")), ("portraitWhy", S), ("unfit", A(T("integer"))));   // 0.13.174 portrait pick: the head shot that shows this person best (null: none qualifies); the numbers that are partly hidden or someone else
    static JsonObject LeadActor => O(("name", S), ("other", Null("string")), ("character", Null("string")), ("comments", A(S)), ("agree", T("integer")));
    static JsonObject Claim => O(("claim", S), ("times", Times));
    static JsonObject Premise => O(("en", S), ("times", Times), ("facts", A(S)));

    /// <summary>step -> (tool name, description, parameters).</summary>
    public static IReadOnlyList<(string Step, string Name, string Description, Func<JsonObject> Parameters)> Steps { get; } =
    [
        ("roster", "record_roster", "The roster: premise, characters and face pairings.", () => O(("v", T("integer")), ("upload", S), ("source", S), ("premise", Premise), ("characters", A(Character)), ("faces", A(Face)))),
        ("faces", "record_faces", "Which roster character each face is, and what the face looks like.", () => O(("faces", A(FaceLooks)))),
        ("story", "record_claims", "The story as claims with times; the first claims state the premise.", () => O(("claims", A(Claim)))),
        ("plot", "record_plot", "The plot outline.", () => O(("plotOutline", O(("en", S))))),
        ("description", "record_description", "The description, title and official name.", () => O(("description", O(("en", S))), ("title", EnZh), ("officialName", OrNull(O(("zh", Null("string")), ("en", Null("string"))))))),
        ("cast", "record_cast", "The cast: role, villain, actor and who each is as first shown.", () => O(("cast", A(O(("c", S), ("role", S), ("gender", Null("string")), ("villain", T("boolean")), ("actor", Null("string")), ("actorEn", Null("string")), ("who", S)))))),
        // T4 (owner 2026-12-09): the checklist form: every list tag answered yes or no in list order (T2/T3: 97 tags stable in 3 runs against 76, unstable central 10 against 20); Windowed.FromChecklist makes tropes of it
        ("tags", "record_tags", "The period, every list tag answered: the yes tags with weight, times and why, the ids of the no tags; other tags, wakesAs.", () => O(
            ("period", OrNull(O(("period", S), ("era", Null("string")), ("why", S)))),
            ("yes", A(O(("id", S), ("weight", Enum("central", "present")), ("times", Times), ("why", S)))),   // T5 (owner 2026-12-09): reasons for yes only
            ("no", A(S)),
            ("other", A(O(("en", S), ("zh", S), ("times", Times)))),
            ("wakesAs", OrNull(O(("roles", A(S)), ("why", S), ("times", Times)))))),   // tags-5 (owner 2026-12-08): the role the lead wakes up as; labels are data (drama-index wakes.yaml)
        ("review", "record_review", "Corrections to the entry, each citing claims.", () => O(
            ("corrections", A(O(("what", Enum("title", "description", "cast", "face", "tag", "period", "wakes")), ("c", Null("string")), ("face", Null("integer")), ("field", Null("string")), ("op", Null("string")),
                ("id", Null("string")), ("weight", Null("string")), ("to", AnyOf(S, EnZh, O(("period", S), ("era", Null("string"))), T("null"))), ("why", S), ("claims", A(T("integer")))))),
            ("checked", S))),
        ("window", "record_window", "This window's new or changed characters and its claims.", () => O(("premise", OrNull(Premise)), ("characters", A(Character)), ("claims", A(Claim)))),
        ("window_faces", "record_window_faces", "This window's new or changed characters (with the face ids that are them) and its claims.", () => O(("premise", OrNull(Premise)),
            ("characters", A(O(("id", S), ("zh", S), ("en", S), ("alt", A(S)), ("aliases", A(O(("zh", S), ("kind", Enum("name", "title"))))), ("who", S), ("times", Times), ("faces", A(S)), ("candidates", A(O(("face", S), ("why", S))))))), ("claims", A(Claim)),
            ("same", A(O(("keep", S), ("drop", S), ("why", S), ("times", Times)))))),   // D3 (owner 2026-12-08): two roster entries are one person
        ("appearance", "record_appearance", "What each face looks like, one short line per face.", () => O(("faces", A(O(("face", S), ("looks", S)))))),
        ("critic", "record_critique", "Problems found in the whole entry.", () => O(
            ("verdict", Enum("ok", "fix", "rerun", "escalate")),
            ("problems", A(O(("step", Enum("gate", "roster", "faces", "story", "plot", "description", "cast", "tags", "review")), ("field", S), ("what", S), ("times", Times), ("severity", Enum("high", "medium", "low"))))),
            ("rerun", A(S)), ("why", S))),
    ];

    /// <summary>Steps outside the shared list (adding them would change every cached prefix): the fix-up step (Opus fixes the writer's numbered claims), sent alone.</summary>
    public static IReadOnlyList<(string Step, string Name, string Description, Func<JsonObject> Parameters)> Extra { get; } =
    [
        ("fixup", "record_fixes", "Changes to the numbered claims: replace or delete, each with why citing times.", () => O(("fixes", A(O(("n", T("integer")), ("action", Enum("replace", "delete")), ("claim", Null("string")), ("times", A(S)), ("why", S)))),
            ("roster", A(O(("c", S), ("field", Enum("name", "alias", "who", "same")), ("to", S), ("why", S), ("times", A(S))))))),   // roster corrections (owner 2026-12-08); empty when none
        // 2026-12-12 the leads call (Leads.cs, Prompts/leads.yaml): one call per drama over ALL its comments; the male and female lead's actor (each null when not stated, a name with the comment ids it is copied from)
        ("leads", "record_leads", "The actors of the male and female lead named in the comments, each with the ids of the comments it is copied from; null when not stated.", () => O(
            ("male", OrNull(LeadActor)), ("female", OrNull(LeadActor)),
            ("others", A(O(("role", Enum("second lead", "villain")), ("name", S), ("other", Null("string")), ("character", Null("string")), ("comments", A(S))))))),
        // face pairing v1 (2026-12-19): the one short call when two characters' best face is the same cluster: same person under two names?
        ("alias", "record_alias", "Whether two roster names are one person: same (true/false) and why.", () => O(("same", T("boolean")), ("shared", T("boolean")), ("why", S))),
        // 0.13.171 the repair call (briefs/describe-stage-problems-repair.md): one answer per numbered problem, repaired field or why it stands
        ("repair", "record_repairs", "One answer per numbered problem: repair (field, c, to) or stands (why).", () => O(("repairs", A(O(("n", T("integer")), ("action", Enum("repair", "stands")), ("field", Null("string")), ("c", Null("string")), ("to", Null("string")), ("why", S)))))),
        // prominent-face gate (2026-12-21): who an uncast prominent face is: an existing cast row (by English name) or a new row; the credit is one of the unassigned persons
        ("prominent-face", "record_face", "Who the face is: an existing cast row (existing: its English name) or a new character, with role and the credited person when the picture and cast make it theirs.", () => O(
            ("existing", Null("string")), ("character", OrNull(O(("en", S), ("zh", Null("string"))))), ("role", Null("string")), ("villain", T("boolean")), ("actor", Null("string")), ("who", Null("string")))),

          // lead-face reviewer (2026-12-22): a lead row has no face while another row owns a prominent one: move the face, swap the roles, or leave
          ("lead-face", "record_lead_face", "Whose the face is: move it to the faceless lead row, swap the two rows' roles, or leave the cast as it is.", () => O(("decision", Enum("move", "swap", "leave")), ("why", S))),
    ];

    /// <summary>Whether <paramref name="tool"/> is one of the describe tools (by step or by tool name).</summary>
    public static string? NameOf(string tool) => Steps.FirstOrDefault(s => s.Step == tool || s.Name == tool).Name;

    /// <summary>The full list in the Responses API shape (type function, name, parameters, strict).</summary>
    public static JsonArray Responses() => new(Steps.Select(s => (JsonNode?)new JsonObject { ["type"] = "function", ["name"] = s.Name, ["description"] = s.Description, ["parameters"] = s.Parameters(), ["strict"] = true }).ToArray());

    /// <summary>An extra step's tool name (by step or name), else null.</summary>
    public static string? ExtraName(string tool) => Extra.FirstOrDefault(s => s.Step == tool || s.Name == tool).Name;

    /// <summary>An extra step's tool alone, strict, in the Chat Completions shape; null when it is not one.</summary>
    public static JsonArray? ExtraChat(string tool) => Extra.Where(s => s.Step == tool || s.Name == tool).Select(s => new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = s.Name, ["description"] = s.Description, ["parameters"] = s.Parameters(), ["strict"] = true } })).FirstOrDefault();

    /// <summary>0.13.177: an extra step's tool alone, strict, in the Responses shape (the fix-up and repair on Foundry); null when it is not one.</summary>
    public static JsonArray? ExtraResponses(string tool) => Extra.Where(s => s.Step == tool || s.Name == tool).Select(s => new JsonArray(new JsonObject { ["type"] = "function", ["name"] = s.Name, ["description"] = s.Description, ["parameters"] = s.Parameters(), ["strict"] = true })).FirstOrDefault();

    /// <summary>The full list in the Chat Completions shape.</summary>
    public static JsonArray Chat() => new(Steps.Select(s => (JsonNode?)new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = s.Name, ["description"] = s.Description, ["parameters"] = s.Parameters(), ["strict"] = true } }).ToArray());
}
