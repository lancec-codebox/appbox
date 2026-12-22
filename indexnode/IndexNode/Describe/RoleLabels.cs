using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// Owner decision 2026-12-21: cast roles are UNGENDERED everywhere in describe: "lead", "second lead", "main", "supporting", "minor" (plus extra). The gendered forms
/// ("female lead", "male lead", "second female lead", "second male lead") exist only in entries written before that day, until `describe relabel-roles` has rewritten them: the readers here accept both.
/// A character's gender is a PRIVATE hint (the cast row's "gender": "f" or "m"), used only by FacePairer as a soft signal against the faces' looks; it is rendered nowhere.
/// </summary>
public static class RoleLabels
{
    public const string Lead = "lead", SecondLead = "second lead";

    public static bool IsLead(string? role) => role is "lead" or "female lead" or "male lead";
    public static bool IsSecond(string? role) => role is "second lead" or "second female lead" or "second male lead";

    /// <summary>The ungendered label of a role (a gendered legacy label becomes lead / second lead; anything else is unchanged).</summary>
    public static string? Normalize(string? role) => role switch { "female lead" or "male lead" => Lead, "second female lead" or "second male lead" => SecondLead, _ => role };

    /// <summary>The gender a legacy gendered label said ("f" or "m"), else null.</summary>
    public static string? LegacyGender(string? role) => role switch { "female lead" or "second female lead" => "f", "male lead" or "second male lead" => "m", _ => null };

    /// <summary>"f" or "m" from a stored hint ("f", "m", "female", "male", "woman", "man"), else null.</summary>
    public static string? Hint(JsonNode? n)
    {
        var s = (n is JsonValue v && v.TryGetValue<string>(out var t) ? t : "").Trim().ToLowerInvariant();
        if (s.Length == 0) return null;
        if (s is "f" or "female" or "woman" or "girl") return "f";
        if (s is "m" or "male" or "man" or "boy") return "m";
        return null;
    }
}
