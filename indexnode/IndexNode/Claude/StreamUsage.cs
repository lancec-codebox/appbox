using System.Text.Json.Nodes;

namespace IndexNode.Claude;

/// <summary>
/// Token figures from the CLI's stream-json events, as far as the run got. Found on CLI 2.1.296 (the trial's event logs):
/// each `assistant` event carries message.usage with the request's input_tokens, cache_read_input_tokens and cache_creation_input_tokens
/// (exact from the first event of a request on) and an output_tokens that is only the count at that event (5 at the first block);
/// `system`/`thinking_tokens` events carry a running estimated_tokens of the thinking; only the final `result` event has the exact
/// output_tokens and output_tokens_details.thinking_tokens. A run cut at the tool call has no result event: input and cache figures are exact,
/// output and thinking are the best known (the estimate), and the answer says x-claude-usage: partial.
/// </summary>
public sealed class StreamUsage
{
    readonly Dictionary<string, (long In, long CacheRead, long CacheWrite, long Out)> requests = new();
    long thinkingEstimate; bool final; long fIn, fCacheRead, fCacheWrite, fOut, fThinking;

    public void Read(JsonObject ev)
    {
        switch (ev["type"]?.ToString())
        {
            case "assistant" when (ev["message"]?["usage"] is JsonObject u):
                var id = ev["message"]?["id"]?.ToString() ?? $"#{requests.Count}";
                var prev = requests.GetValueOrDefault(id);
                requests[id] = (L(u, "input_tokens"), L(u, "cache_read_input_tokens"), L(u, "cache_creation_input_tokens"), Math.Max(prev.Out, L(u, "output_tokens")));
                break;
            case "system" when (ev["subtype"]?.ToString() == "thinking_tokens"):
                thinkingEstimate = Math.Max(thinkingEstimate, L(ev, "estimated_tokens")); break;
            case "result" when (ev["usage"] is JsonObject r):
                final = true; fIn = L(r, "input_tokens"); fCacheRead = L(r, "cache_read_input_tokens"); fCacheWrite = L(r, "cache_creation_input_tokens");
                fOut = L(r, "output_tokens"); fThinking = r["output_tokens_details"] is JsonObject d ? L(d, "thinking_tokens") : 0; break;
        }
    }

    static long L(JsonObject o, string k) { try { return o[k]?.GetValue<long>() ?? 0; } catch (Exception) { return 0; } }

    public bool Partial => !final;
    public int Requests => requests.Count;
    /// <summary>All input the model read: fresh, cache read and cache write.</summary>
    public long Prompt => final ? fIn + fCacheRead + fCacheWrite : requests.Values.Sum(r => r.In + r.CacheRead + r.CacheWrite);
    public long CacheRead => final ? fCacheRead : requests.Values.Sum(r => r.CacheRead);
    public long Thinking => final ? fThinking : thinkingEstimate;
    public long Completion => final ? fOut : Math.Max(requests.Values.Sum(r => r.Out), thinkingEstimate);

    public JsonObject ToJson() => new()
    {
        ["prompt_tokens"] = Prompt, ["completion_tokens"] = Completion, ["total_tokens"] = Prompt + Completion,
        ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = CacheRead },
        ["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = Thinking },
    };
}

/// <summary>How one call ended; the HTTP answer is built from it. Kind: tool, invalid, prose, limit, error, crash, timeout.</summary>
public sealed record CallOutcome(int Status, string Kind, string? Content = null, string? Arguments = null, string? Invalid = null, string? Error = null, string? RetryAfter = null);
