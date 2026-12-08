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
    static JsonObject Claim => O(("claim", S), ("times", Times));
    static JsonObject Premise => O(("en", S), ("times", Times), ("facts", A(S)));

    /// <summary>step -> (tool name, description, parameters).</summary>
    public static IReadOnlyList<(string Step, string Name, string Description, Func<JsonObject> Parameters)> Steps { get; } =
    [
        ("roster", "record_roster", "The roster: premise, characters and face pairings.", () => O(("v", T("integer")), ("upload", S), ("source", S), ("premise", Premise), ("characters", A(Character)), ("faces", A(Face)))),
        ("faces", "record_faces", "Which roster character each face is.", () => O(("faces", A(Face)))),
        ("story", "record_claims", "The story as claims with times; the first claims state the premise.", () => O(("claims", A(Claim)))),
        ("plot", "record_plot", "The plot outline.", () => O(("plotOutline", O(("en", S))))),
        ("description", "record_description", "The description, title and official name.", () => O(("description", O(("en", S))), ("title", EnZh), ("officialName", OrNull(O(("zh", Null("string")), ("en", Null("string"))))))),
        ("cast", "record_cast", "The cast: role, villain, actor and who each is as first shown.", () => O(("cast", A(O(("c", S), ("role", S), ("villain", T("boolean")), ("actor", Null("string")), ("actorEn", Null("string")), ("who", S)))))),
        ("tags", "record_tags", "The period and tropes, each with why (full names).", () => O(
            ("period", OrNull(O(("period", S), ("era", Null("string")), ("why", S)))),
            ("tropes", A(O(("id", S), ("weight", Enum("central", "present")), ("times", Times), ("why", S)))),
            ("other", A(O(("en", S), ("zh", S), ("times", Times)))))),
        ("review", "record_review", "Corrections to the entry, each citing claims.", () => O(
            ("corrections", A(O(("what", Enum("title", "description", "cast", "face", "tag", "period")), ("c", Null("string")), ("face", Null("integer")), ("field", Null("string")), ("op", Null("string")),
                ("id", Null("string")), ("weight", Null("string")), ("to", AnyOf(S, EnZh, O(("period", S), ("era", Null("string"))), T("null"))), ("why", S), ("claims", A(T("integer")))))),
            ("checked", S))),
        ("window", "record_window", "This window's new or changed characters and its claims.", () => O(("premise", OrNull(Premise)), ("characters", A(Character)), ("claims", A(Claim)))),
        ("critic", "record_critique", "Problems found in the whole entry.", () => O(
            ("verdict", Enum("ok", "fix", "rerun", "escalate")),
            ("problems", A(O(("step", Enum("gate", "roster", "faces", "story", "plot", "description", "cast", "tags", "review")), ("field", S), ("what", S), ("times", Times), ("severity", Enum("high", "medium", "low"))))),
            ("rerun", A(S)), ("why", S))),
    ];

    /// <summary>Whether <paramref name="tool"/> is one of the describe tools (by step or by tool name).</summary>
    public static string? NameOf(string tool) => Steps.FirstOrDefault(s => s.Step == tool || s.Name == tool).Name;

    /// <summary>The full list in the Responses API shape (type function, name, parameters, strict).</summary>
    public static JsonArray Responses() => new(Steps.Select(s => (JsonNode?)new JsonObject { ["type"] = "function", ["name"] = s.Name, ["description"] = s.Description, ["parameters"] = s.Parameters(), ["strict"] = true }).ToArray());

    /// <summary>The full list in the Chat Completions shape.</summary>
    public static JsonArray Chat() => new(Steps.Select(s => (JsonNode?)new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = s.Name, ["description"] = s.Description, ["parameters"] = s.Parameters(), ["strict"] = true } }).ToArray());
}
