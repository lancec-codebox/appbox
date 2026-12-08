using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace IndexNode.Claude;

/// <summary>A refused request: answered 400 with this message, which names the field.</summary>
public sealed class BadRequestException(string m) : Exception(m);

/// <summary>The one tool of a request, as the MCP server hands it to the CLI.</summary>
public sealed record ToolSpec(string Name, string Description, JsonObject Parameters);

/// <summary>
/// A POST /v1/chat/completions body read for the Claude CLI: what AiClient sends (model, messages, tools + tool_choice, max_tokens or
/// max_completion_tokens, reasoning_effort), and the extension headers. A field that would change the answer and that the CLI cannot honour is refused.
/// </summary>
public sealed class ChatRequest
{
    /// <summary>The system prompt when the request has none: the one line of drama-index/scripts/claude_call.py.</summary>
    public const string DefaultSystem = "Reply with exactly what the message asks for and nothing else.";
    public const string DefaultEffort = "high";   // measured 2026-12-07: Opus and Sonnet did not think without effort high

    public required string Model { get; init; }
    public required string System { get; init; }
    /// <summary>The one user message for the CLI (stream-json input): Anthropic content blocks, text and base64 images.</summary>
    public required JsonArray Blocks { get; init; }
    public ToolSpec? Tool { get; init; }
    public required string Effort { get; init; }
    public int? MaxOutput { get; init; }
    public int Retries { get; init; } = 1;
    public string? CacheKey { get; init; }
    public string? SessionId { get; init; }

    public static string ToolLine(string tool) => $"Answer with exactly one call to {tool}.";

    static readonly HashSet<string> Known = ["model", "messages", "tools", "tool_choice", "reasoning_effort", "max_tokens", "max_completion_tokens", "stream", "n", "user", "metadata", "store", "parallel_tool_calls", "stream_options", "response_format"];
    static readonly string[] Refused = ["temperature", "top_p", "stop", "logprobs", "top_logprobs", "seed", "presence_penalty", "frequency_penalty", "logit_bias", "functions", "function_call", "audio", "modalities", "prediction", "web_search_options", "service_tier"];
    static readonly Regex ToolName = new("^[A-Za-z0-9_-]{1,64}$");

    static BadRequestException Bad(string m) => new(m);

    public static ChatRequest Parse(JsonObject b, IHeaderDictionary? headers = null)
    {
        foreach (var f in Refused) if (b.ContainsKey(f)) throw Bad($"{f}: not supported by the Claude CLI endpoint (remove the field)");
        foreach (var (k, _) in b) if (!Known.Contains(k)) throw Bad($"{k}: unknown field; this endpoint refuses fields it cannot honour");
        if (b["stream"] is JsonValue sv && sv.GetValueKind() == JsonValueKind.True) throw Bad("stream: true is not supported; send stream false or leave it out");
        if (b["n"] is JsonValue nv && (!nv.TryGetValue<int>(out var n) || n != 1)) throw Bad("n: only 1 is supported");
        if (b["parallel_tool_calls"] is JsonValue pv && pv.GetValueKind() == JsonValueKind.True && b["tools"] is JsonArray { Count: > 1 }) throw Bad("parallel_tool_calls: only one tool");
        if (b["response_format"] is JsonObject rf && rf["type"]?.ToString() is { } rt && rt != "text") throw Bad($"response_format: {rt} is not supported; pass one function tool instead");
        var model = b["model"] is JsonValue mv && mv.GetValueKind() == JsonValueKind.String ? mv.GetValue<string>().Trim() : "";
        if (model.Length == 0) throw Bad("model: required");

        // tools + tool_choice
        ToolSpec? tool = null;
        if (b["tools"] is JsonArray tools && tools.Count > 0)
        {
            if (tools.Count > 1) throw Bad($"tools: {tools.Count} tools given; this endpoint takes exactly one function tool");
            var t = tools[0] as JsonObject ?? throw Bad("tools[0]: not an object");
            if (t["type"]?.ToString() != "function") throw Bad($"tools[0].type: '{t["type"]}' is not supported; only function tools");
            var fn = t["function"] as JsonObject ?? throw Bad("tools[0].function: required");
            var name = fn["name"]?.ToString() ?? "";
            if (!ToolName.IsMatch(name)) throw Bad("tools[0].function.name: required, letters, digits, '_' and '-' only, at most 64");
            var pars = fn["parameters"] switch { null => new JsonObject { ["type"] = "object" }, JsonObject po => (JsonObject)po.DeepClone(), _ => throw Bad("tools[0].function.parameters: must be an object") };
            tool = new ToolSpec(name, fn["description"]?.ToString() ?? "", pars);
        }
        else if (b["tools"] is not (null or JsonArray)) throw Bad("tools: must be an array");
        switch (b["tool_choice"])
        {
            case null: break;
            case JsonValue cv when cv.GetValueKind() == JsonValueKind.String:
                var c = cv.GetValue<string>();
                if (c == "none" && tool != null) throw Bad("tool_choice: 'none' with a tool is not supported (the run would still be offered the tool); leave the tool out");
                if (c == "required" && tool == null) throw Bad("tool_choice: 'required' with no tools");
                if (c is not ("auto" or "required" or "none")) throw Bad($"tool_choice: '{c}' is not supported");
                break;
            case JsonObject co:
                var named = co["function"]?["name"]?.ToString() ?? co["name"]?.ToString();
                if (tool == null) throw Bad("tool_choice: names a function but no tools were given");
                if (named != tool.Name) throw Bad($"tool_choice: names '{named}', but the one tool is '{tool.Name}'");
                break;
            default: throw Bad("tool_choice: must be a string or an object");
        }

        // messages: system prompt, then the turns as one user message
        if (b["messages"] is not JsonArray msgs || msgs.Count == 0) throw Bad("messages: required, a non-empty array");
        var sys = new List<string>(); var turns = new List<(string Role, JsonArray Blocks)>();
        for (int i = 0; i < msgs.Count; i++)
        {
            var m = msgs[i] as JsonObject ?? throw Bad($"messages[{i}]: not an object");
            var role = m["role"]?.ToString() ?? throw Bad($"messages[{i}].role: required");
            switch (role)
            {
                case "system" or "developer": sys.Add(Text(m["content"], $"messages[{i}].content")); break;
                case "user": turns.Add((role, ToBlocks(m["content"], $"messages[{i}].content", true))); break;
                case "assistant":
                    var ab = m["content"] is null ? [] : ToBlocks(m["content"], $"messages[{i}].content", false);
                    if (m["tool_calls"] is JsonArray tc)
                        foreach (var call in tc) ab.Add(TextBlock($"(called {call?["function"]?["name"]} with {call?["function"]?["arguments"]})"));
                    turns.Add((role, ab)); break;
                case "tool": turns.Add((role, ToBlocks(m["content"], $"messages[{i}].content", false))); break;
                default: throw Bad($"messages[{i}].role: '{role}' is not supported");
            }
        }
        if (turns.Count == 0) throw Bad("messages: no user message");
        JsonArray blocks;
        if (turns.Count == 1 && turns[0].Role == "user") blocks = turns[0].Blocks;
        else
        {
            blocks = [TextBlock("The conversation so far, oldest first; answer its last turn.")];
            foreach (var (role, tb) in turns) { blocks.Add(TextBlock($"[{role}]")); foreach (var x in tb) blocks.Add(x!.DeepClone()); }
        }
        if (tool != null) blocks.Add(TextBlock(ToolLine(tool.Name)));

        // output cap, effort
        int? max = null;
        foreach (var k in new[] { "max_completion_tokens", "max_tokens" })
            if (b[k] is JsonValue xv) { if (!xv.TryGetValue<int>(out var x) || x < 1) throw Bad($"{k}: must be a positive integer"); max ??= x; }
        var effort = b["reasoning_effort"] switch { null => DefaultEffort, JsonValue ev when ev.GetValueKind() == JsonValueKind.String => ev.GetValue<string>().Trim(), _ => throw Bad("reasoning_effort: must be a string") };
        if (effort is not ("low" or "medium" or "high" or "xhigh" or "max")) throw Bad($"reasoning_effort: '{effort}' is not one of low, medium, high, xhigh, max");

        int retries = 1;
        if (headers?["x-claude-retries"].ToString() is { Length: > 0 } rh && (!int.TryParse(rh, out retries) || retries < 0 || retries > 10)) throw Bad("x-claude-retries: an integer 0..10");
        string? H(string n) => headers?[n].ToString() is { Length: > 0 } v ? v : null;
        return new ChatRequest
        {
            Model = model, System = sys.Count > 0 ? string.Join("\n\n", sys) : DefaultSystem, Blocks = blocks, Tool = tool, Effort = effort, MaxOutput = max,
            Retries = retries, CacheKey = H("x-cache-key"), SessionId = H("x-session-id"),
        };
    }

    static JsonObject TextBlock(string t) => new() { ["type"] = "text", ["text"] = t };

    static string Text(JsonNode? c, string at) => c switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonArray parts => string.Join("\n", parts.Select((x, j) => x?["type"]?.ToString() == "text" ? x["text"]?.ToString() ?? "" : throw Bad($"{at}[{j}]: only text parts here"))),
        _ => throw Bad($"{at}: must be a string or an array of parts"),
    };

    static JsonArray ToBlocks(JsonNode? c, string at, bool images)
    {
        if (c is JsonValue v && v.GetValueKind() == JsonValueKind.String) return [TextBlock(v.GetValue<string>())];
        if (c is not JsonArray parts) throw Bad($"{at}: must be a string or an array of parts");
        var r = new JsonArray();
        for (int j = 0; j < parts.Count; j++)
        {
            var part = parts[j] as JsonObject ?? throw Bad($"{at}[{j}]: not an object");
            switch (part["type"]?.ToString())
            {
                case "text": r.Add(TextBlock(part["text"]?.ToString() ?? "")); break;
                case "image_url" when images:
                    var url = (part["image_url"] is JsonObject io ? io["url"] : part["image_url"])?.ToString() ?? "";
                    var mt = Regex.Match(url, @"^data:(image/[A-Za-z0-9.+-]+);base64,(.*)$", RegexOptions.Singleline);
                    if (!mt.Success) throw Bad($"{at}[{j}].image_url: only data URLs (data:image/...;base64,...)");
                    r.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mt.Groups[1].Value, ["data"] = mt.Groups[2].Value } });
                    break;
                default: throw Bad($"{at}[{j}].type: '{part["type"]}' is not supported here");
            }
        }
        return r;
    }
}
