using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode.Claude;

/// <summary>
/// One chat-completions call: one CLI run with this process as its only MCP server. A valid tool call ends the run at once (process tree killed,
/// no second model turn); an invalid one is answered with the fault while retries are left. The outcome is set exactly once.
/// </summary>
public sealed partial class ClaudeCall
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..16];
    public ChatRequest Request { get; }
    public StreamUsage Usage { get; } = new();
    public const string McpName = "call";
    public string AllowedTool => $"mcp__{McpName}__{Request.Tool!.Name}";
    public int Rejections { get; private set; }

    static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    readonly TaskCompletionSource<CallOutcome> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly StringBuilder prose = new();
    readonly object gate = new();
    int retriesLeft, mcpCalls, toolUses;
    string? lastArgs, lastFault;
    Process? proc;

    public ClaudeCall(ChatRequest r) { Request = r; retriesLeft = r.Retries; }

    public Task<CallOutcome> Outcome => done.Task;
    public bool Finished => done.Task.IsCompleted;

    void Finish(CallOutcome o) { if (done.TrySetResult(o) && proc != null) ClaudeCli.KillTree(proc); }

    /// <summary>The CLI's arguments (no secrets in them).</summary>
    public List<string> Args(string mcpConfigPath)
    {
        var a = new List<string> { "-p", "--model", Request.Model, "--system-prompt", Request.System, "--tools", "", "--setting-sources", "",
            "--disable-slash-commands", "--no-session-persistence", "--exclude-dynamic-system-prompt-sections",
            "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--effort", Request.Effort, "--strict-mcp-config" };
        if (Request.Tool != null) a.AddRange(["--mcp-config", mcpConfigPath, "--allowedTools", AllowedTool]);
        return a;
    }

    public static string McpConfig(string url) => new JsonObject { ["mcpServers"] = new JsonObject { [McpName] = new JsonObject { ["type"] = "http", ["url"] = url } } }.ToJsonString();

    public string StdinLine() => new JsonObject { ["type"] = "user", ["message"] = new JsonObject { ["role"] = "user", ["content"] = Request.Blocks.DeepClone() } }.ToJsonString(Relaxed) + "\n";

    /// <summary>One JSON-RPC message from the CLI; null for a notification (answered 202 with no body).</summary>
    public JsonObject? Mcp(JsonObject msg)
    {
        var id = msg["id"]?.DeepClone(); var method = msg["method"]?.ToString();
        if (id is null) return null;
        JsonObject Ok(JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        JsonObject ToolText(string t, bool err) => Ok(new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = t }), ["isError"] = err });
        switch (method)
        {
            case "initialize":
                return Ok(new JsonObject { ["protocolVersion"] = msg["params"]?["protocolVersion"]?.ToString() ?? "2025-06-18", ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["serverInfo"] = new JsonObject { ["name"] = "indexnode-claude-serve", ["version"] = "1" } });
            case "ping": return Ok(new JsonObject());
            case "tools/list":
                var tools = new JsonArray();
                if (Request.Tool is { } t)
                {
                    var schema = (JsonObject)t.Parameters.DeepClone(); schema["type"] ??= "object";
                    tools.Add(new JsonObject { ["name"] = t.Name, ["description"] = t.Description.Length > 0 ? t.Description : "Submit your answer as this function's arguments.", ["inputSchema"] = schema });
                }
                return Ok(new JsonObject { ["tools"] = tools });
            case "tools/call":
                var tool = Request.Tool;
                var name = msg["params"]?["name"]?.ToString();
                if (tool == null || name != tool.Name) return ToolText($"unknown tool {name}; call {tool?.Name}", true);
                var args = msg["params"]?["arguments"] as JsonObject ?? new JsonObject();
                var text = args.ToJsonString(Relaxed);
                string? fault;
                try { fault = JsonSchemaCheck.Check(args, tool.Parameters); } catch (Exception e) { fault = "could not check: " + e.Message; }
                lock (gate)
                {
                    mcpCalls++;
                    if (Finished) return ToolText("the call is over", true);
                    if (fault == null) { Finish(new CallOutcome(200, "tool", Arguments: text)); return ToolText("recorded", false); }
                    lastArgs = text; lastFault = fault; Rejections++;
                    if (retriesLeft > 0) { retriesLeft--; return ToolText($"rejected: {fault}. Call {tool.Name} again with the whole corrected answer.", true); }
                    Finish(new CallOutcome(200, "invalid", Arguments: text, Invalid: fault));
                    return ToolText("rejected: " + fault, true);
                }
            default:
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found: " + method } };
        }
    }
}
