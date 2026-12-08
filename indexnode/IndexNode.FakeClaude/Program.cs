// A fake Claude CLI for the claude-serve tests: plays the CLI's part over the same flags. It reads the stream-json user message from stdin and
// takes its script from a line "FAKE {json}" in it: {"calls":[{args},...], "prose":"text", "limit":true, "sleep":ms, "log":"file", "marker":"file", "cliReject":n}.
// With an MCP config it calls initialize, tools/list and then tools/call once per entry of "calls" (stopping at the first "recorded"), printing
// stream-json events as the CLI does; after the last call it waits 3 s and writes "marker" (its "second turn": the server must have killed it by then).
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

Console.OutputEncoding = new UTF8Encoding(false);
if (args.Contains("--version")) { Console.WriteLine("9.9.9 (Fake Claude)"); return 0; }
string? Arg(string k) { var i = Array.IndexOf(args, k); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)).ReadToEnd();
var user = JsonNode.Parse(stdin.Split('\n')[0])!;
var text = string.Concat((user["message"]!["content"] as JsonArray)!.Select(b => b?["text"]?.ToString() + "\n"));
var line = text.Split('\n').LastOrDefault(l => l.StartsWith("FAKE ")) ?? "FAKE {}";
var s = JsonNode.Parse(line[5..])!.AsObject();
void Emit(JsonObject o) { Console.WriteLine(o.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })); Console.Out.Flush(); }
void Log(string what) { if (s["log"]?.ToString() is { } f) File.AppendAllText(f, $"{what} {DateTime.UtcNow:O}\n", Encoding.UTF8); }
JsonObject Usage(int i, int o) => new() { ["input_tokens"] = i, ["cache_creation_input_tokens"] = 0, ["cache_read_input_tokens"] = 0, ["output_tokens"] = o };
Log("start");
Emit(new() { ["type"] = "system", ["subtype"] = "init", ["model"] = Arg("--model"), ["effort"] = Arg("--effort"), ["system"] = Arg("--system-prompt") });
if (s["sleep"] is JsonValue sl) Thread.Sleep(sl.GetValue<int>());
if (s["limit"] is not null)
{
    var reset = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
    Emit(new() { ["type"] = "rate_limit_event", ["rate_limit_info"] = new JsonObject { ["status"] = "rejected", ["resetsAt"] = reset, ["rateLimitType"] = "five_hour" } });
    Emit(new() { ["type"] = "result", ["subtype"] = "success", ["is_error"] = true, ["result"] = $"Claude AI usage limit reached|{reset}", ["usage"] = Usage(0, 0) });
    Log("end"); return 1;
}
Emit(new() { ["type"] = "system", ["subtype"] = "thinking_tokens", ["estimated_tokens"] = 40, ["estimated_tokens_delta"] = 40 });
var cfgPath = Arg("--mcp-config");
if (cfgPath != null && s["calls"] is JsonArray calls)
{
    var url = JsonNode.Parse(File.ReadAllText(cfgPath, Encoding.UTF8))!["mcpServers"]!.AsObject().First().Value!["url"]!.ToString();
    using var http = new HttpClient();
    int rid = 0;
    JsonNode? Rpc(string method, JsonObject? p, bool note = false)
    {
        var m = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p ?? new JsonObject() };
        if (!note) m["id"] = ++rid;
        var r = http.PostAsync(url, new StringContent(m.ToJsonString(), Encoding.UTF8, "application/json")).Result;
        var body = r.Content.ReadAsStringAsync().Result;
        return body.Length > 0 ? JsonNode.Parse(body) : null;
    }
    Rpc("initialize", new() { ["protocolVersion"] = "2025-06-18" });
    Rpc("notifications/initialized", null, true);
    var tool = Rpc("tools/list", null)!["result"]!["tools"]![0]!["name"]!.ToString();
    int cliReject = s["cliReject"]?.GetValue<int>() ?? 0;
    for (int k = 0; k < calls.Count; k++)
    {
        var a = calls[k]!.DeepClone().AsObject();
        var tid = $"toolu_{k}";
        Emit(new() { ["type"] = "assistant", ["message"] = new JsonObject { ["id"] = $"msg_{k}", ["usage"] = Usage(1000, 5), ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = tid, ["name"] = "mcp__call__" + tool, ["input"] = a.DeepClone() }) } });
        if (k < cliReject)   // the CLI's own input check refuses the call: no MCP request, an error tool_result
        {
            Emit(new() { ["type"] = "user", ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = tid, ["is_error"] = true, ["content"] = "InputValidationError: malformed input" }) } });
            continue;
        }
        var res = Rpc("tools/call", new() { ["name"] = tool, ["arguments"] = a })!["result"]!;
        var rtext = res["content"]![0]!["text"]!.ToString();
        Emit(new() { ["type"] = "user", ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = tid, ["is_error"] = res["isError"]?.GetValue<bool>() == true, ["content"] = rtext }) } });
        if (rtext == "recorded") break;
    }
    Thread.Sleep(3000);   // the "second turn": a server that does not stop the run lets this through
    if (s["marker"]?.ToString() is { } mk) File.WriteAllText(mk, "second turn", Encoding.UTF8);
    Emit(new() { ["type"] = "assistant", ["message"] = new JsonObject { ["id"] = "msg_second", ["usage"] = Usage(2000, 10), ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "done" }) } });
    Emit(new() { ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = "done", ["usage"] = Usage(3000, 15) });
    Log("end"); return 0;
}
var prose = s["prose"]?.ToString() ?? ("echo: " + text.Split('\n')[0]);
Emit(new() { ["type"] = "assistant", ["message"] = new JsonObject { ["id"] = "msg_p", ["usage"] = Usage(1200, 5), ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prose }) } });
var fin = Usage(1200, 77); fin["output_tokens_details"] = new JsonObject { ["thinking_tokens"] = 30 };
Emit(new() { ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = prose, ["usage"] = fin });
Log("end");
return 0;
