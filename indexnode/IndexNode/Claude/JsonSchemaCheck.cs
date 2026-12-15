using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode.Claude;

/// <summary>
/// The JSON-schema subset our describe tools use, for checking a tool call's arguments in claude-serve: type (one or a list), enum, const, required,
/// properties, additionalProperties (false or a schema), items, minItems / maxItems, anyOf and oneOf (both read as "at least one form matches").
/// Not covered (accepted unchecked): $ref / $defs, allOf, not, if/then/else, pattern, format, minLength / maxLength, minimum / maximum / multipleOf,
/// uniqueItems, patternProperties, propertyNames, dependentRequired, prefixItems, and oneOf's "exactly one".
/// </summary>
public static class JsonSchemaCheck
{
    /// <summary>The first fault as one line naming the path ("$.fixes[2].n: expected integer, got string"), or null when the value fits.</summary>
    public static string? Check(JsonNode? v, JsonNode? schema, string p = "$")
    {
        if (schema is not JsonObject s) return null;
        foreach (var key in new[] { "anyOf", "oneOf" })
            if (s[key] is JsonArray forms && forms.Count > 0)
            {
                var errs = forms.Select(f => Check(v, f, p)).ToList();
                if (errs.All(e => e != null)) return $"{p}: matches none of the allowed forms ({string.Join("; ", errs)})";
            }
        if (s["type"] is { } t)
        {
            var types = t is JsonArray ta ? ta.Select(x => x?.ToString() ?? "").ToList() : [t.ToString()];
            if (!types.Any(x => Is(v, x))) return $"{p}: expected {string.Join("/", types)}, got {Kind(v)}";
        }
        if (s["enum"] is JsonArray en && !en.Any(e => JsonNode.DeepEquals(e, v))) return $"{p}: {Short(v)} is not one of {Short(en)}";
        if (s.ContainsKey("const") && !JsonNode.DeepEquals(s["const"], v)) return $"{p}: must be {Short(s["const"])}";
        if (v is JsonObject o)
        {
            if (s["required"] is JsonArray req)
                foreach (var r in req) if (r?.ToString() is { } k && !o.ContainsKey(k)) return $"{p}: missing required property '{k}'";
            var props = s["properties"] as JsonObject;
            var extra = o.Select(kv => kv.Key).Where(k => props == null || !props.ContainsKey(k)).ToList();
            if (s["additionalProperties"] is JsonValue ap && ap.GetValueKind() == JsonValueKind.False && extra.Count > 0)
                return $"{p}: unknown properties [{string.Join(", ", extra)}]";
            if (s["additionalProperties"] is JsonObject aps)
                foreach (var k in extra) if (Check(o[k], aps, $"{p}.{k}") is { } e) return e;
            if (props != null)
                foreach (var (k, ps) in props) if (o.TryGetPropertyValue(k, out var val) && Check(val, ps, $"{p}.{k}") is { } e) return e;
        }
        if (v is JsonArray a)
        {
            if (s["minItems"] is JsonValue mi && mi.TryGetValue<int>(out var min) && a.Count < min) return $"{p}: has {a.Count} items, needs at least {min}";
            if (s["maxItems"] is JsonValue ma && ma.TryGetValue<int>(out var max) && a.Count > max) return $"{p}: has {a.Count} items, at most {max} allowed";
            if (s["items"] is JsonObject items)
                for (int i = 0; i < a.Count; i++) if (Check(a[i], items, $"{p}[{i}]") is { } e) return e;
        }
        return null;
    }

    static string Kind(JsonNode? v) => v switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        _ => v.GetValueKind() switch { JsonValueKind.String => "string", JsonValueKind.Number => "number", JsonValueKind.True or JsonValueKind.False => "boolean", _ => "null" },
    };

    static bool Is(JsonNode? v, string type) => type switch
    {
        "object" => v is JsonObject,
        "array" => v is JsonArray,
        "null" => v is null || v.GetValueKind() == JsonValueKind.Null,
        "string" => v is JsonValue && v.GetValueKind() == JsonValueKind.String,
        "boolean" => v is JsonValue && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => v is JsonValue && v.GetValueKind() == JsonValueKind.Number,
        "integer" => v is JsonValue && v.GetValueKind() == JsonValueKind.Number && double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d == Math.Floor(d),
        _ => true,   // an unknown type name is not ours to refuse
    };

    static string Short(JsonNode? v) { var s = v?.ToJsonString() ?? "null"; return s.Length > 80 ? s.Head(80) + "..." : s; }
}
