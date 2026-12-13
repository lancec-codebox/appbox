using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// A minimal OpenAI-compatible client over chat completions or the Responses API (ai.api: chat, responses, auto). Nothing calls it from the
/// pipeline yet; `indexnode ai test` is its only user. In auto mode a model that answers "unsupported_api_for_model" on chat is retried once on
/// Responses, and the choice is remembered per model for the life of the client.
/// </summary>
/// <summary>0.13.170: the endpoint answered 429 (a usage limit); <see cref="RetryAfter"/> is its Retry-After as a wait from the answer, null when it sent none.</summary>
/// <summary>0.13.177: an HTTP error from the AI endpoint with its status (the reviewer list falls back on auth, not-found, 429 and 5xx).</summary>
/// <summary>0.13.201: a reply the endpoint ended early (Responses status "incomplete": incomplete_details.reason max_output_tokens or content_filter; chat finish_reason length or content_filter). Partial is the text it had.</summary>
public sealed class AiIncompleteException(string reason, string partial) : InvalidOperationException($"the AI reply was cut off by the endpoint ({reason}) after {partial.Length} characters")
{
    public string Reason { get; } = reason;
    public string Partial { get; } = partial;
}

public class AiHttpException(string message, int status) : InvalidOperationException(message)
{
    public int Status { get; } = status;
}

public sealed class AiRateLimitException(string message, TimeSpan? retryAfter) : AiHttpException(message, 429)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed class AiClient(HttpClient http, AiConfig cfg) : IChat
{
    /// <summary>A 64x64 PNG: a red disc on white, which `ai test` asks the vision model to name the colour of.</summary>
    public static readonly byte[] TestPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAq0lEQVR42u3ZwQ2AQAgFUYrwbP9F2YtaAq4b+MAQC5iXeFCwu/gYAAAAAAAAAACAMOA6zkqAN9fzKAKc6dsZlpK+kWGJ6VsYplD/x2Ai9csG06lfM5hU/YJhGCCg/qthEiCs/pNhDCC43m8AAADABEBKvdPAKwQAAIAaAD6nBQD8UgoAWKsIAMpv5jrsRjtspzvcBzpcaJrcyJpcKZvcieMHAAAAAAAAAJA5DzBSU7R9DBxDAAAAAElFTkSuQmCC");

    public Traffic Counters { get; set; } = Traffic.Current;

    private readonly ConcurrentDictionary<string, string> chosen = new();

    /// <summary>The API in use for a model in this run ("chat" or "responses"); null in auto mode before the first call.</summary>
    public string? ApiFor(string model) => cfg.EffectiveApi == AiConfig.ApiAuto ? chosen.GetValueOrDefault(model) : cfg.EffectiveApi;

    private Uri Endpoint(string path) => new(cfg.BaseUrl!.TrimEnd('/') + path);

    private sealed record Reply(bool Ok, int Status, string Body, TimeSpan? RetryAfter = null);

    /// <summary>0.13.170: the Retry-After of a reply (seconds or an HTTP date), as a wait from now; null when absent.</summary>
    public static TimeSpan? RetryAfterOf(RetryConditionHeaderValue? h, DateTimeOffset now)
    {
        if (h?.Delta is { } d) return d < TimeSpan.Zero ? TimeSpan.Zero : d;
        if (h?.Date is { } at) { var w = at - now; return w < TimeSpan.Zero ? TimeSpan.Zero : w; }
        return null;
    }

    private async Task<Reply> PostAsync(string path, JsonObject body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(path)) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(cfg.Key) && !string.IsNullOrEmpty(cfg.KeyHeader)) req.Headers.TryAddWithoutValidation(cfg.KeyHeader, cfg.Key);
        else if (!string.IsNullOrEmpty(cfg.Key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Key);
        else if (cfg.KeyProvider is { } kp) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await kp(ct));
        if (!string.IsNullOrEmpty(cfg.SessionId)) req.Headers.TryAddWithoutValidation("x-session-id", cfg.SessionId);
        Counters.Add(Traffic.AiOut, req.Content!.Headers.ContentLength ?? 0);
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        Counters.Add(Traffic.AiIn, Encoding.UTF8.GetByteCount(text));
        if (res.IsSuccessStatusCode) CountTokens(text);
        LastUsage = res.IsSuccessStatusCode ? UsageOf(text) : null;   // 0.13.166: per-call usage for describe run's calls.jsonl
        return new Reply(res.IsSuccessStatusCode, (int)res.StatusCode, text, RetryAfterOf(res.Headers.RetryAfter, DateTimeOffset.UtcNow));
    }

    /// <summary>0.13.166 describe run: one POST of a body the caller built (cache breakpoints, effort, one forced tool) to <paramref name="path"/> under the base URL; status and body, never throws on HTTP status.</summary>
    public async Task<(int Status, string Body)> PostRawAsync(string path, JsonObject body, CancellationToken ct) { var r = await PostAsync(path, body, ct); return (r.Status, r.Body); }

    /// <summary>Output budget per call: describe replies are whole JSON documents (64 cut them off before the closing brace).</summary>
    public const int MaxOutputTokens = 32768, MaxOutputCeiling = 131072;

    /// <summary>Tokens the endpoint reported over this client's life (0 when it reports none).</summary>
    public long InputTokens => Interlocked.Read(ref inTokens);
    /// <summary>0.13.166: the usage object of this client's last reply (null when it failed or had none); describe run's fix-up logs it to calls.jsonl.</summary>
    public JsonObject? LastUsage { get; private set; }
    static JsonObject? UsageOf(string body) { try { return (JsonNode.Parse(body) as JsonObject)?["usage"]?.DeepClone() as JsonObject; } catch (Exception e) when (e is JsonException or ArgumentException) { return null; } }
    public long OutputTokens => Interlocked.Read(ref outTokens);
    private long inTokens, outTokens;

    private void CountTokens(string body)
    {
        try
        {
            if (JsonNode.Parse(body)?["usage"] is not JsonObject u) return;
            long i = (u["input_tokens"] ?? u["prompt_tokens"])?.GetValue<long>() ?? 0, o = (u["output_tokens"] ?? u["completion_tokens"])?.GetValue<long>() ?? 0;
            Interlocked.Add(ref inTokens, i); Interlocked.Add(ref outTokens, o);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
    }

    /// <summary>A body that is really an error ({"error":{...}} or {"error":"..."}): its message, else null.</summary>
    public static string? ErrorMessage(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject o || o["error"] is not { } e) return null;
            return (e is JsonObject eo ? (eo["code"]?.ToString() + ": " + eo["message"]?.ToString()) : e.ToString()).Trim(' ', ':');
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; } // ArgumentException: a repeated key in the body ("An item with the same key has already been added")
    }

    private static AiHttpException Fail(Reply r) => r.Status == 429
        ? new AiRateLimitException($"429 from the AI endpoint: {Redact.Sas(r.Body.Length > 300 ? r.Body[..300] : r.Body)}", r.RetryAfter)
        : new AiHttpException($"{r.Status} from the AI endpoint: {Redact.Sas(r.Body.Length > 300 ? r.Body[..300] : r.Body)}", r.Status);

    /// <summary>True for the gateway's "model X is not accessible via the /chat/completions endpoint" (code unsupported_api_for_model).</summary>
    public static bool IsUnsupportedApi(string body)
    {
        if (body.Contains("unsupported_api_for_model", StringComparison.Ordinal)) return true;
        try { return JsonNode.Parse(body)?["error"]?["code"]?.GetValue<string>() == "unsupported_api_for_model"; } catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }

    /// <summary>Chat content as Responses input content: text -> input_text, image_url -> input_image.</summary>
    private static JsonArray ToResponsesContent(JsonNode content)
    {
        var arr = new JsonArray();
        if (content is not JsonArray parts) { arr.Add(new JsonObject { ["type"] = "input_text", ["text"] = content.GetValue<string>() }); return arr; }
        foreach (var p in parts)
        {
            if (p?["type"]?.GetValue<string>() == "image_url")
                arr.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = p["image_url"]?["url"]?.GetValue<string>() });
            else
                arr.Add(new JsonObject { ["type"] = "input_text", ["text"] = p?["text"]?.GetValue<string>() ?? "" });
        }
        return arr;
    }

    /// <summary>True for a gpt-* model once routing prefixes ("wupeter/gpt-6-luna") are stripped.</summary>
    public static bool IsGpt(string model)
    {
        var name = model.Substring(model.LastIndexOf('/') + 1);
        return name.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase);
    }

    private const string MaxTokens = "max_tokens", MaxCompletion = "max_completion_tokens";
    /// <summary>Experiment: reasoning_effort for chat models (env INDEXNODE_AI_REASONING, e.g. high); unset = the model's default (no thinking for DeepSeek V4.1 Flash).</summary>
    public static string? Reasoning = Environment.GetEnvironmentVariable("INDEXNODE_AI_REASONING");
    private readonly ConcurrentDictionary<string, string> tokenParam = new();

    /// <summary>Chat POST with the output budget under the spelling the model needs (gpt-* models: max_completion_tokens); one 400 naming the parameter retries with the other spelling, remembered per model.</summary>
    private async Task<Reply> PostChatAsync(string model, JsonObject body, CancellationToken ct)
    {
        var first = tokenParam.GetValueOrDefault(model) ?? (IsGpt(model) ? MaxCompletion : MaxTokens);
        body[first] = MaxOutputTokens;
        if (cfg.Effort is { Length: > 0 } ef) body["reasoning_effort"] = ef;   // 0.13.166: describe fix-up effort
        else if (Reasoning is { Length: > 0 } re && !IsGpt(model)) body["reasoning_effort"] = re;   // experiment (owner 2026-11-29: "I don't know if we're using thinking at all"): DeepSeek V4.1 on wupeter takes none | high | max; nothing is sent unless set
        var r = await PostAsync("/chat/completions", body, ct);
        if (r.Status == 400 && r.Body.Contains(first, StringComparison.Ordinal))
        {
            var other = first == MaxTokens ? MaxCompletion : MaxTokens;
            body.Remove(first); body[other] = MaxOutputTokens;
            r = await PostAsync("/chat/completions", body, ct);
            if (r.Ok) tokenParam[model] = other;
        }
        return r;
    }

    private sealed class UnsupportedApiException : Exception;

    private async Task<string> ViaChatAsync(string model, JsonNode content, CancellationToken ct, bool detectUnsupported)
    {
        var body = new JsonObject { ["model"] = model, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content.DeepClone() }) };
        var r = await PostChatAsync(model, body, ct);
        if (!r.Ok || ErrorMessage(r.Body) != null) { if (detectUnsupported && IsUnsupportedApi(r.Body)) throw new UnsupportedApiException(); throw Fail(r); }
        return (JsonNode.Parse(r.Body)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "").Trim();
    }

    private async Task<string> ViaResponsesAsync(string model, JsonNode content, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model, ["max_output_tokens"] = MaxOutputTokens,
            ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = ToResponsesContent(content) }),
        };
        var r = await PostAsync("/responses", body, ct);
        if (!r.Ok || ErrorMessage(r.Body) != null) throw Fail(r);
        var root = JsonNode.Parse(r.Body);
        var sb = new StringBuilder();
        if (root?["output"] is JsonArray output)
            foreach (var item in output)
                if (item?["content"] is JsonArray cs)
                    foreach (var c in cs) if (c?["text"]?.GetValue<string>() is { } t) sb.Append(t);
        return sb.ToString().Trim();
    }

    public async Task<string> ChatAsync(string model, JsonNode content, CancellationToken ct)
    {
        var mode = cfg.EffectiveApi;
        if (mode == AiConfig.ApiAuto && !chosen.ContainsKey(model) && IsGpt(model)) chosen[model] = AiConfig.ApiResponses; // gateway: gpt-* models answer only on /responses
        if (mode == AiConfig.ApiResponses || (mode == AiConfig.ApiAuto && chosen.GetValueOrDefault(model) == AiConfig.ApiResponses)) return await ViaResponsesAsync(model, content, ct);
        if (mode == AiConfig.ApiChat) return await ViaChatAsync(model, content, ct, false);
        try
        {
            var reply = await ViaChatAsync(model, content, ct, true);
            chosen[model] = AiConfig.ApiChat;
            return reply;
        }
        catch (UnsupportedApiException)
        {
            var reply = await ViaResponsesAsync(model, content, ct); // one retry; a failure here is the real error
            chosen[model] = AiConfig.ApiResponses;
            return reply;
        }
    }

    // ---- JSON answers as a forced tool call: the model hands its JSON over as the tool's arguments (no prose, no fences, one object) ----
    private readonly ConcurrentDictionary<string, bool> noTools = new();
    private sealed class ToolsUnsupportedException(string m) : Exception(m);
    const string ToolNote = "Submit your answer: the complete JSON object the instructions ask for, as this function's arguments.";
    static JsonObject Params() => new() { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = true };

    static bool ToolsRefused(string body) => body.Contains("tool", StringComparison.OrdinalIgnoreCase) && !body.Contains("content_filter", StringComparison.OrdinalIgnoreCase);
    static string Head(string s) => Redact.Sas(s.Length > 200 ? s[..200] : s);

    /// <summary>One forced tool call: the arguments as JSON text, or (when the model answered in text anyway) that text.</summary>
    private async Task<string> ToolCallAsync(string model, JsonNode content, string tool, CancellationToken ct, int maxOut = MaxOutputTokens)
    {
        bool responses = cfg.EffectiveApi == AiConfig.ApiResponses || (cfg.EffectiveApi == AiConfig.ApiAuto && (chosen.GetValueOrDefault(model) == AiConfig.ApiResponses || IsGpt(model)));
        if (responses)
        {
            var body = new JsonObject
            {
                ["model"] = model, ["max_output_tokens"] = maxOut,
                  ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = ToResponsesContent(content) }),
                  // a describe step (DescribeTools): the same full strict list on every call, tool_choice picks the step's tool; any other tool keeps the one open-schema function
                ["tools"] = DescribeTools.NameOf(tool) is { } dn ? DescribeTools.Responses() : DescribeTools.ExtraResponses(tool) ?? new JsonArray(new JsonObject { ["type"] = "function", ["name"] = tool, ["description"] = ToolNote, ["parameters"] = Params() }),
                ["tool_choice"] = new JsonObject { ["type"] = "function", ["name"] = DescribeTools.NameOf(tool) ?? DescribeTools.ExtraName(tool) ?? tool },
            };
            if (cfg.Effort is { Length: > 0 } ef) body["reasoning"] = new JsonObject { ["effort"] = ef };   // 0.13.177: the describe fix-up on Foundry gpt-6.1-sol (chat refuses tools with effort)
            var r = await PostAsync("/responses", body, ct);
            if (!r.Ok || ErrorMessage(r.Body) != null) { if (ToolsRefused(r.Body)) throw new ToolsUnsupportedException(Head(r.Body)); throw Fail(r); }
            var root = JsonNode.Parse(r.Body); var text = new StringBuilder(); string? partial = null;
              var incomplete = root?["status"]?.GetValue<string>() == "incomplete";   // 0.13.201: the endpoint ended the reply early; its arguments are cut mid-string, never a whole answer
              foreach (var item in (root?["output"] as JsonArray) ?? [])
              {
                  if (item?["type"]?.GetValue<string>() == "function_call" && item["arguments"]?.GetValue<string>() is { } a) { if (!incomplete) return a; partial = a; }   // the forced tool's arguments
                  if (item?["content"] is JsonArray cs) foreach (var c in cs) if (c?["text"]?.GetValue<string>() is { } t) text.Append(t);
              }
              if (incomplete) throw new AiIncompleteException(root?["incomplete_details"]?["reason"]?.GetValue<string>() ?? "unknown", partial ?? text.ToString());
              return text.ToString();
        }
        else
        {
            var body = new JsonObject
            {
                ["model"] = model, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content.DeepClone() }),
                ["tools"] = DescribeTools.NameOf(tool) != null ? DescribeTools.Chat() : DescribeTools.ExtraChat(tool) ?? new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = tool, ["description"] = ToolNote, ["parameters"] = Params() } }),
                ["tool_choice"] = new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = DescribeTools.NameOf(tool) ?? DescribeTools.ExtraName(tool) ?? tool } },
            };
            var r = await PostChatAsync(model, body, ct);
            if (!r.Ok && r.Status is not (429 or >= 500) && r.Body.Contains("tool_choice", StringComparison.Ordinal) && r.Body.Contains("not supported", StringComparison.Ordinal) && body["tools"] is JsonArray { Count: 1 })
            {   // a thinking model (Opus with effort) refuses a forced tool: the one strict tool offered with tool_choice auto
                body["tool_choice"] = "auto"; r = await PostChatAsync(model, body, ct);
            }
            if (!r.Ok || ErrorMessage(r.Body) != null) { if (r.Status is not (429 or >= 500) && (ToolsRefused(r.Body) || IsUnsupportedApi(r.Body))) throw new ToolsUnsupportedException(Head(r.Body)); throw Fail(r); }
            var choice = JsonNode.Parse(r.Body)?["choices"]?[0]; var msg = choice?["message"];
              var fin = choice?["finish_reason"]?.GetValue<string>(); var cut = fin is "length" ? "max_output_tokens" : fin is "content_filter" ? fin : null;
              if (msg?["tool_calls"]?[0]?["function"]?["arguments"]?.GetValue<string>() is { } a) { if (cut != null) throw new AiIncompleteException(cut, a); return a; }
              if (cut != null) throw new AiIncompleteException(cut, msg?["content"]?.GetValue<string>() ?? "");
              return msg?["content"]?.GetValue<string>() ?? "";
        }
    }

    /// <summary>A JSON-object answer as a forced tool call, retried with the parse error passed back; a model or endpoint that refuses tools falls back to text replies (also retried).</summary>
    public Task<JsonObject> JsonAsync(string model, JsonNode content, string tool, CancellationToken ct) => JsonAsync(model, content, tool, ct, false);

      /// <summary>filterFailsOver (0.13.202): a content-filter cut is thrown at once (the reviewer list moves on to the next endpoint) instead of asked again here.</summary>
      public async Task<JsonObject> JsonAsync(string model, JsonNode content, string tool, CancellationToken ct, bool filterFailsOver)
    {
        if (!noTools.ContainsKey(model))
        {
            string? last = null; Exception? err = null; int cap = MaxOutputTokens;
            for (int k = 0; k <= AiJson.Retries; k++)
            {
                try { last = await ToolCallAsync(model, k == 0 ? content : AiJson.WithError(content, last!, err!.Message), tool, ct, cap); }
                catch (ToolsUnsupportedException e) { noTools[model] = true; Log.Info($"ai {model}: tool calls refused ({e.Message}); using text replies"); break; }
                catch (AiIncompleteException e) when (filterFailsOver && e.Reason == "content_filter") { throw; }   // 0.13.202: a reviewer list takes a filter cut to the next endpoint, not another try here
                catch (AiIncompleteException e)
                {   // 0.13.201: a reply the endpoint cut off is named (not "Expected end of string"); a token cut asks again with twice the budget, a content-filter cut asks again as before
                    err = new FormatException(e.Message); last = e.Partial; if (e.Reason == "max_output_tokens") cap = Math.Min(cap * 2, MaxOutputCeiling);
                    Log.Info($"ai {model}: {tool} answer {k + 1} was cut off ({e.Reason}, {e.Partial.Length} characters, next budget {cap}); {(k < AiJson.Retries ? "asking again" : "giving up")}");
                    continue;
                }
                try { return Describe.ParseObject(last); }
                catch (Exception e) when (e is JsonException or FormatException) { err = e; Log.Info($"ai {model}: {tool} answer {k + 1} did not parse ({AiJson.Short(e.Message)}); {(k < AiJson.Retries ? "asking again with the error" : "giving up")}"); }
            }
            if (!noTools.ContainsKey(model)) throw new FormatException($"the AI answer did not parse after {AiJson.Retries + 1} tries: {err!.Message}");
        }
        return await AiJson.ViaTextAsync(this, model, content, ct);
    }

    public Task<string> TextAsync(CancellationToken ct) => ChatAsync(cfg.TextModel!, JsonValue.Create(PromptFile.Load("probe").Text("text")), ct);

    public Task<string> VisionAsync(CancellationToken ct) => ChatAsync(cfg.VisionModel!, new JsonArray(
        new JsonObject { ["type"] = "text", ["text"] = PromptFile.Load("probe").Text("vision") },
        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + Convert.ToBase64String(TestPng) } }), ct);
}
