using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode.Claude;

public sealed partial class ClaudeCall
{
    static readonly Regex LimitText = new(@"usage limit|rate limit|limit reached|hit your limit|too many requests|overloaded", RegexOptions.IgnoreCase);

    /// <summary>One stdout line of the CLI.</summary>
    public void Event(string line)
    {
        if (!line.StartsWith('{')) return;
        JsonObject? ev; try { ev = JsonNode.Parse(line) as JsonObject; } catch (JsonException) { return; }
        if (ev == null) return;
        lock (gate)
        {
            Usage.Read(ev);
            switch (ev["type"]?.ToString())
            {
                case "assistant":
                    foreach (var c in (ev["message"]?["content"] as JsonArray) ?? [])
                    {
                        if (c?["type"]?.ToString() == "text") prose.Append(c["text"]?.ToString());
                        if (c?["type"]?.ToString() == "tool_use") { toolUses++; lastArgs = c["input"]?.ToJsonString(Relaxed) ?? lastArgs; }
                    }
                    break;
                case "user":   // a tool_result the CLI made itself (input it rejected before calling us) counts as one in-run retry
                    foreach (var c in (ev["message"]?["content"] as JsonArray) ?? [])
                        if (c?["type"]?.ToString() == "tool_result" && c["is_error"]?.GetValueKind() == JsonValueKind.True && mcpCalls < toolUses && !Finished)
                        {
                            mcpCalls++; Rejections++;
                            lastFault = "the CLI rejected the tool input: " + Short(c["content"] is JsonArray ca ? string.Concat(ca.Select(x => x?["text"]?.ToString())) : c["content"]?.ToString());
                            if (retriesLeft > 0) retriesLeft--;
                            else Finish(new CallOutcome(200, "invalid", Arguments: lastArgs ?? "{}", Invalid: lastFault));
                        }
                    break;
                case "rate_limit_event" when (ev["rate_limit_info"]?["status"]?.ToString() == "rejected"):
                    var info = ev["rate_limit_info"]!;
                    Finish(new CallOutcome(429, "limit", Error: $"Claude {info["rateLimitType"]} limit reached", RetryAfter: RetryAfter(info["resetsAt"])));
                    break;
                case "result":
                    var msg = ev["result"]?.ToString() ?? "";
                    var isErr = ev["is_error"]?.GetValueKind() == JsonValueKind.True;
                    if (isErr && (LimitText.IsMatch(msg) || ev["api_error_status"]?.ToString() == "429"))
                        Finish(new CallOutcome(429, "limit", Error: Short(Redact.Sas(msg), 300), RetryAfter: RetryAfterFromText(msg)));
                    else if (Request.Tool != null && lastFault != null && (isErr || retriesLeft == 0))
                        Finish(new CallOutcome(200, "invalid", Arguments: lastArgs ?? "{}", Invalid: lastFault));
                    else if (isErr && prose.Length == 0)
                        Finish(new CallOutcome(502, "error", Error: "claude: " + Short(Redact.Sas(msg.Length > 0 ? msg : ev["subtype"]?.ToString()), 300)));
                    else Finish(new CallOutcome(200, "prose", Content: prose.Length > 0 ? prose.ToString() : msg));
                    break;
            }
        }
    }

    static string? RetryAfter(JsonNode? resetsAt)
    {
        try { if (resetsAt?.GetValue<long>() is long t and > 0) return Math.Max(1, t - DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString(); } catch (Exception) { }
        return null;
    }

    static string? RetryAfterFromText(string msg)
    {
        var m = Regex.Match(msg, @"\|(\d{9,11})\b");   // the CLI's "limit reached|<unix time>" form
        return m.Success && long.TryParse(m.Groups[1].Value, out var t) ? Math.Max(1, t - DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString() : null;
    }

    static string Short(string? s, int n = 200) => s is null ? "" : s.Length > n ? s.Head(n) + "..." : s;

    /// <summary>Starts the CLI, reads its stream until the outcome is known or the process ends, and leaves no process behind.</summary>
    public async Task<CallOutcome> RunAsync(string exe, string mcpUrl, TimeSpan timeout, CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("claude-serve-");   // an empty folder: no CLAUDE.md, no project settings
        try
        {
            var cfg = Path.Combine(dir.FullName, "mcp.json");
            await File.WriteAllTextAsync(cfg, McpConfig(mcpUrl), new UTF8Encoding(false), ct);
            var work = Directory.CreateDirectory(Path.Combine(dir.FullName, "cwd")).FullName;
            var psi = ClaudeCli.StartInfo(exe, Args(cfg), work);
            psi.Environment["DISABLE_PROMPT_CACHING"] = "1";   // a one-off call gains nothing from writing the prompt to a cache (claude_call.py)
            if (Request.MaxOutput is int mo) psi.Environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = mo.ToString();
            try { lock (gate) proc = Process.Start(psi) ?? throw new InvalidOperationException("no process"); }
            catch (Exception e) { return new CallOutcome(502, "error", Error: "the Claude CLI did not start: " + e.GetType().Name); }
            var p = proc;
            var err = new StringBuilder();
            var errTask = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync()) != null) lock (err) if (err.Length < 4000) err.AppendLine(l); });
            var outTask = Task.Run(async () => { string? l; while ((l = await p.StandardOutput.ReadLineAsync()) != null) Event(l); });
            try { await p.StandardInput.WriteAsync(StdinLine()); p.StandardInput.Close(); } catch (IOException) { }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout);
            var exited = p.WaitForExitAsync(cts.Token);
            try { await Task.WhenAny(done.Task, exited); } catch (OperationCanceledException) { }
            if (!done.Task.IsCompleted && exited.IsCompletedSuccessfully)
                try { await outTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }   // the stream may still hold the result event
            if (!done.Task.IsCompleted)
            {
                if (cts.IsCancellationRequested) Finish(new CallOutcome(502, "timeout", Error: ct.IsCancellationRequested ? "the call was cancelled" : $"the Claude CLI did not answer in {timeout.TotalMinutes:0} minutes"));
                else
                {
                    string tail; lock (err) tail = err.ToString().Trim();
                    Finish(new CallOutcome(502, "crash", Error: $"the Claude CLI exited (code {p.ExitCode}) without an answer" + (tail.Length > 0 ? ": " + Short(Redact.Sas(tail.Split('\n')[^1]), 200) : "")));
                }
            }
            ClaudeCli.KillTree(p);
            try { await outTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }   // the events written before the kill (usage)
            return await done.Task;
        }
        finally
        {
            if (proc != null) { ClaudeCli.KillTree(proc); proc.Dispose(); }
            try { dir.Delete(true); } catch (Exception) { }
        }
    }
}
