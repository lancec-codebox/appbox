using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>Apply side of the repair commands (owner, 2026-12-20): the entry's problems record gets one repaired row (source repair:faces / repair:pictures, what changed, why), and the row merge carries the bumped entryVersion.</summary>
public static class RepairRecord
{
    static readonly JsonSerializerOptions Flat = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>entryProblems with one more row (status repaired); the stored rows and the counts stay, found and repaired grow by one.</summary>
    public static string AddProblem(string? existing, string source, string step, string field, string what, string status = "repaired")
    {
        var o = !string.IsNullOrWhiteSpace(existing) && JsonNode.Parse(existing) is JsonObject eo ? eo : new JsonObject();
        var rows = o["problems"] as JsonArray ?? (JsonArray)(o["problems"] = new JsonArray());
        var r = DescribeProblems.Row(source, step, field, what, null, null, null, "info"); r.Remove("allow"); r["status"] = status;
        rows.Add(r);
        foreach (var k in status == "repaired" ? new[] { "found", "repaired" } : new[] { "found", "open" }) o[k] = (o[k] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0) + 1;
        foreach (var k in new[] { "standing", "open" }) o[k] ??= 0;
        return o.ToJsonString(Flat);
    }

    /// <summary>The merge props of one repair: the changed fields, entryVersion + 1 and the problems record.</summary>
    public static JsonObject Props(TableRow row, JsonObject fields, string source, string step, string field, string what)
    {
        var p = (JsonObject)fields.DeepClone();
        p["entryVersion"] = (row.Num("entryVersion") ?? 0) + 1;
        p["entryProblems"] = AddProblem(row.Str("entryProblems"), source, step, field, what);
        return p;
    }
}
