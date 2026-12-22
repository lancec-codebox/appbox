using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.166 describe run settings (briefs/describe-windowed-csharp.md): flag > environment (INDEXNODE_DESCRIBE_*) > config file (describeRun), field by field, like the AI settings.
/// Nothing here assumes the writer is Luna: model, base URL, effort and API shape are settings.
/// </summary>
public sealed class DescribeRunConfig
{
    public string? WriterBaseUrl { get; set; }
    /// <summary>0.13.172: "copilot" sends every writer (Luna) call straight to GitHub Copilot (CopilotAi: GitHub token from INDEXNODE_COPILOT_GITHUB_TOKEN or githubToken in &lt;config dir&gt;/copilot.json), ignoring the writer base URL, key and fallback; anything else (default) keeps the writer base URL. Flag --ai-provider, env INDEXNODE_AI_PROVIDER. Fix-up and repair are not affected.</summary>
    public string? AiProvider { get; set; }
    public bool CopilotWriter => string.Equals(AiProvider, IndexNode.Copilot.CopilotAi.BaseUrlSetting, StringComparison.OrdinalIgnoreCase);
    public string? WriterKey { get; set; }
    public string? WriterModel { get; set; }
    public string? WriterEffort { get; set; }
    /// <summary>"responses" (default: cache breakpoints, prompt_cache_key) or "chat" (chat completions, one forced strict tool, no breakpoints).</summary>
    public string? WriterApi { get; set; }
    /// <summary>A second writer endpoint, tried when the first still fails after its retries (429, 5xx, network).</summary>
    public string? WriterFallbackBaseUrl { get; set; }
    public string? WriterFallbackKey { get; set; }
    public bool? Fixup { get; set; }
    public string? FixupBaseUrl { get; set; }
    public string? FixupKey { get; set; }
    public string? FixupModel { get; set; }
    public string? FixupEffort { get; set; }
    /// <summary>0.13.177: the ordered reviewer endpoints (config file "fixupEndpoints"; see <see cref="ReviewerEndpoints"/>). Unset: an explicit fix-up base URL is a one-entry list, else the default list.</summary>
    public List<ReviewerEndpoint>? FixupEndpoints { get; set; }
    /// <summary>0.13.177: the list the fix-up call walks.</summary>
    public IReadOnlyList<ReviewerEndpoint> FixupList() => FixupEndpoints is { Count: > 0 } l ? l
        : !string.IsNullOrWhiteSpace(FixupBaseUrl) ? [ReviewerEndpoints.Single(FixupBaseUrl!, FixupModel ?? DefaultFixupModel, !string.IsNullOrEmpty(FixupKey))] : ReviewerEndpoints.Default();
    /// <summary>0.13.177: the list the repair call walks (an explicit repair URL or model: one entry; else the fix-up's).</summary>
    public IReadOnlyList<ReviewerEndpoint> RepairList() => !string.IsNullOrWhiteSpace(RepairBaseUrl) && (RepairBaseUrl != FixupBaseUrl || RepairModel != FixupModel || RepairKey != FixupKey)
        ? [ReviewerEndpoints.Single(RepairBaseUrl!, RepairModel ?? DefaultFixupModel, !string.IsNullOrEmpty(RepairKey))] : FixupList();
    /// <summary>0.13.170: a local rules file (describe_rules.py build); when unset the stage reads index/data/describe/rules.json once at start.</summary>
    public string? RulesFile { get; set; }
    /// <summary>0.13.170: uploads that may wait for a fix-up (writer done, fix-up held by a usage limit) before the stage stops claiming; default 20.</summary>
    public int? FixupBacklog { get; set; }
    /// <summary>0.13.170: write the entry even when the fix-up did not run (default false: not written, counted "not fixed up").</summary>
    public bool? AllowUnfixed { get; set; }
    /// <summary>0.13.171: the critic call (default off); when on its findings only add rows to the problem record.</summary>
    public bool? Critic { get; set; }
    /// <summary>D6: describe.roster = windowed (default: the windows build the roster) or whole (one roster call over the whole transcript; windows write claims against it).</summary>
    public string? Roster { get; set; }
    /// <summary>0.13.174: width in px of the numbered candidate sheet sent with each face in the faces call (owner: small, "we don't really need super detail"); default 400.</summary>
    public int? PickWidth { get; set; }
    /// <summary>P2: the cosine floor (mbf candidate vector to the face's centroid) a portrait candidate needs to be shown; default PortraitRank.DefaultFloor.</summary>
    public double? PickFloor { get; set; }
    /// <summary>0.13.172 C: appearance-span check thresholds (seconds near a mention, weak near, minimum seconds on screen, fit near for an unpaired face).</summary>
    public int? SpanWindow { get; set; }
    public double? SpanWeak { get; set; }
    public int? SpanMinScreen { get; set; }
    public double? SpanFit { get; set; }
    public DescribeSpan.Settings SpanSettings() => new(SpanWindow ?? 120, SpanWeak ?? 0.25, SpanMinScreen ?? 60, SpanFit ?? 0.6);
    /// <summary>0.13.171: the repair call's endpoint, key, model and effort; each defaults to the fix-up's (so the claude-serve limit covers both).</summary>
    public string? RepairBaseUrl { get; set; }
    public string? RepairKey { get; set; }
    public string? RepairModel { get; set; }
    public string? RepairEffort { get; set; }

    public const int DefaultFixupBacklog = 20;
    /// <summary>0.13.177 (owner 2026-12-09): the fix-up reviewer is gpt-6.2-sol-1 on Azure OpenAI wupeter3, called directly with an Entra token (<see cref="FoundryAuth"/>). Choices kept:
    /// Foundry 6.1 (--fixup-base-url https://dakhalif-test.services.ai.azure.com/openai/v1 --fixup-model gpt-6.1-sol) and Opus via claude-serve (--fixup-model opus --fixup-base-url http://127.0.0.1:8795/v1).</summary>
    public const string DefaultWriterModel = "gpt-6-luna", DefaultFixupModel = "gpt-6.2-sol-1", DefaultEffort = "high";

    public static DescribeRunConfig Resolve(DescribeRunConfig? file, AiConfig ai, Func<string, string?> flag, Func<string, string?> env)
    {
        static string? Pick(params string?[] v) => v.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();
        string? F(string k, string e, string? f) => Pick(flag(k), env("INDEXNODE_DESCRIBE_" + e), f);
        var fx = F("fixup", "FIXUP", file?.Fixup is { } b ? (b ? "on" : "off") : null)?.ToLowerInvariant();
        return new DescribeRunConfig
        {
            AiProvider = Pick(flag("ai-provider"), env("INDEXNODE_AI_PROVIDER"), file?.AiProvider)?.ToLowerInvariant(),
            WriterBaseUrl = Pick(F("writer-base-url", "WRITER_BASE_URL", file?.WriterBaseUrl), ai.BaseUrl),
            WriterKey = Pick(F("writer-key", "WRITER_KEY", file?.WriterKey), ai.Key),
            WriterModel = Pick(F("writer-model", "WRITER_MODEL", file?.WriterModel), DefaultWriterModel),
            WriterEffort = Pick(F("writer-effort", "WRITER_EFFORT", file?.WriterEffort), DefaultEffort),
            WriterApi = (Pick(F("writer-api", "WRITER_API", file?.WriterApi), "responses"))!.ToLowerInvariant(),
            WriterFallbackBaseUrl = F("writer-fallback-base-url", "WRITER_FALLBACK_BASE_URL", file?.WriterFallbackBaseUrl),
            WriterFallbackKey = F("writer-fallback-key", "WRITER_FALLBACK_KEY", file?.WriterFallbackKey),
            Fixup = fx is "on" or "true" or "1" or "yes",
            FixupBaseUrl = F("fixup-base-url", "FIXUP_BASE_URL", file?.FixupBaseUrl),
            FixupEndpoints = file?.FixupEndpoints,
            FixupKey = F("fixup-key", "FIXUP_KEY", file?.FixupKey),
            FixupModel = Pick(F("fixup-model", "FIXUP_MODEL", file?.FixupModel), DefaultFixupModel),
            FixupEffort = Pick(F("fixup-effort", "FIXUP_EFFORT", file?.FixupEffort), DefaultEffort),
            RulesFile = Pick(flag("rules"), env("INDEXNODE_DESCRIBE_RULES"), file?.RulesFile),
            FixupBacklog = int.TryParse(F("fixup-backlog", "FIXUP_BACKLOG", file?.FixupBacklog?.ToString()), out var bl) && bl > 0 ? bl : DefaultFixupBacklog,
            Critic = F("critic", "CRITIC", file?.Critic is { } cr ? (cr ? "on" : "off") : null)?.ToLowerInvariant() is "on" or "true" or "1" or "yes",
            RepairBaseUrl = Pick(F("repair-base-url", "REPAIR_BASE_URL", file?.RepairBaseUrl), F("fixup-base-url", "FIXUP_BASE_URL", file?.FixupBaseUrl)),
            RepairKey = Pick(F("repair-key", "REPAIR_KEY", file?.RepairKey), F("fixup-key", "FIXUP_KEY", file?.FixupKey)),
            RepairModel = Pick(F("repair-model", "REPAIR_MODEL", file?.RepairModel), F("fixup-model", "FIXUP_MODEL", file?.FixupModel), DefaultFixupModel),
            RepairEffort = Pick(F("repair-effort", "REPAIR_EFFORT", file?.RepairEffort), F("fixup-effort", "FIXUP_EFFORT", file?.FixupEffort), DefaultEffort),
            Roster = F("roster", "ROSTER", file?.Roster)?.ToLowerInvariant() is "whole" ? "whole" : "windowed",
            PickWidth = int.TryParse(F("pick-width", "PICK_WIDTH", file?.PickWidth?.ToString()), out var pw) ? pw : null,
            PickFloor = double.TryParse(F("pick-floor", "PICK_FLOOR", file?.PickFloor?.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pfl) ? pfl : null,
            SpanWindow = int.TryParse(F("span-window", "SPAN_WINDOW", file?.SpanWindow?.ToString()), out var sw) ? sw : null,
            SpanWeak = double.TryParse(F("span-weak", "SPAN_WEAK", file?.SpanWeak?.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var swk) ? swk : null,
            SpanMinScreen = int.TryParse(F("span-min-screen", "SPAN_MIN_SCREEN", file?.SpanMinScreen?.ToString()), out var sms) ? sms : null,
            SpanFit = double.TryParse(F("span-fit", "SPAN_FIT", file?.SpanFit?.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sf) ? sf : null,
            AllowUnfixed = F("allow-unfixed", "ALLOW_UNFIXED", file?.AllowUnfixed is { } au ? (au ? "on" : "off") : null)?.ToLowerInvariant() is "on" or "true" or "1" or "yes" or "",
        };
    }

    /// <summary>One line without keys.</summary>
    public string Describe() => $"writer={WriterModel} effort={WriterEffort} api={WriterApi} {(CopilotWriter ? "provider=copilot endpoint=copilot-direct (api.githubcopilot.com; no base URL, no fallback)" : $"base-url={Endpoint(WriterBaseUrl)} fallback={Endpoint(WriterFallbackBaseUrl)}")}; fixup={(Fixup == true ? "on" : "off")} effort={FixupEffort} endpoints=[{string.Join(", ", FixupList())}]; rules={RulesFile ?? "(store)"} backlog={FixupBacklog} allow-unfixed={(AllowUnfixed == true ? "on" : "off")}; critic={(Critic == true ? "on" : "off")}; roster={Roster ?? "windowed"}; repair endpoints=[{string.Join(", ", RepairList())}]";
    static string Endpoint(string? u) => WindowedRun.Endpoint(u);
}

/// <summary>
/// 0.13.166 `indexnode describe run`: drama-index scripts/describe_windowed.py run() (faces-b: face rows on) as a local command, plus the Opus fix-up step after the last window.
/// Reads an export folder, writes only to the output folder. Steps: gate, windows, fixup, d (plot, description, cast, tags), faces, critic.
/// </summary>
public sealed class WindowedRun(HttpClient http, DescribeRunConfig cfg, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? error = null)
{
    /// <summary>describe run --to faces: stop right after the faces call (a faces-only re-pick from stored run folders; no critic, no problem repair).</summary>
    public bool StopAfterFaces { get; init; }

    public static readonly string[] StepOrder = ["gate", "windows", "fixup", "d", "faces", "critic"];
    /// <summary>The prompt and tool set this run sends (result.json "promptSet"); tags-5 (2026-12-08): record_tags gained wakesAs, so every cached prefix changed once.</summary>
    public const string PromptSet = "tags-7";
    readonly Func<TimeSpan, CancellationToken, Task> sleep = delay ?? Task.Delay;
    readonly Action<string> errorLine = error ?? (s => Console.Error.WriteLine(s));
    readonly object lk = new();
    string callsFile = "";
    string drama = "";
    /// <summary>0.13.172: the HttpClient for Copilot writer calls (tests); default the process's shared CopilotAi client.</summary>
    public HttpClient? CopilotHttp { get; init; }

    static void Save(string file, JsonNode? n) => TextFile.WriteAllText(file, n?.ToJsonString(Roster.Pretty) ?? "null");
    static JsonObject? Load(string file) => File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null;

    void Log(JsonObject rec) { if (callsFile.Length == 0) return; lock (lk) File.AppendAllText(callsFile, rec.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n"); }

    /// <summary>The fix-up endpoint for an error line: scheme, host and path only (no query, no user info), or "(none)".</summary>
    public static string Endpoint(string? url) => string.IsNullOrWhiteSpace(url) ? "(none)" : Uri.TryCreate(url, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.Authority}{u.AbsolutePath}".TrimEnd('/') : "(unparseable)";

    /// <summary>The ERROR line for a run whose fix-up was on but did not run, else null.</summary>
    public static string? FixupErrorLine(JsonObject res) => res["fixupError"] is JsonObject e
        ? $"ERROR: {res["id"]}: not fixed up: fix-up model '{e["model"]}' at {e["endpoint"]}: {e["why"]}" : null;

    static long? L(JsonNode? n)
 => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : null;

    /// <summary>The Responses body of one writer call, as the script builds it: shared data with a breakpoint, images (breakpoint on the last), instructions; the full tool list, tool_choice the step's tool.</summary>
    public JsonObject WriterBody(string step, string shared, string instr, string key, IReadOnlyList<string>? images = null, IReadOnlyList<string?>? labels = null, string? effort = null)
    {
        // 0.13.171 fold fix: a label (e.g. "Face f3: 4 stills") is sent as a text part before its image, so each face's stills are introduced by the face's own id
        string? Lab(int i) => labels != null && i < labels.Count ? labels[i] : null;
        var extra = DescribeTools.ExtraName(step); var tool = extra ?? DescribeTools.NameOf(step)!;   // an extra step (leads) sends its own tool alone: it shares no cached prefix with the others
        effort ??= cfg.WriterEffort;
        if (cfg.WriterApi == "chat")
        {
            var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = shared });
            for (int i = 0; i < (images?.Count ?? 0); i++) { if (Lab(i) is { } lb) content.Add(new JsonObject { ["type"] = "text", ["text"] = lb }); var im = images![i]; content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(File.ReadAllBytes(im)) } }); }
            content.Add(new JsonObject { ["type"] = "text", ["text"] = instr });
            return new JsonObject
            {
                ["model"] = cfg.WriterModel, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }), ["reasoning_effort"] = effort,
                ["max_completion_tokens"] = 100000, ["tools"] = extra != null ? DescribeTools.ExtraChat(extra) : DescribeTools.Chat(), ["tool_choice"] = new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = tool } },
            };
        }
        var parts = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = shared, ["prompt_cache_breakpoint"] = new JsonObject { ["mode"] = "explicit" } });
        for (int i = 0; i < (images?.Count ?? 0); i++)
        {
            if (Lab(i) is { } lb) parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = lb });
            parts.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = "data:image/jpeg;base64," + Convert.ToBase64String(File.ReadAllBytes(images![i])) });
        }
        if (images is { Count: > 0 }) parts[^1]!["prompt_cache_breakpoint"] = new JsonObject { ["mode"] = "explicit" };
        parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = instr });
        return new JsonObject
        {
            ["model"] = cfg.WriterModel, ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = parts }), ["prompt_cache_key"] = key,
            ["reasoning"] = new JsonObject { ["effort"] = effort }, ["max_output_tokens"] = 100000,
            ["tools"] = extra != null ? DescribeTools.ExtraResponses(extra) : DescribeTools.Responses(), ["tool_choice"] = new JsonObject { ["type"] = "function", ["name"] = tool },
        };
    }

    /// <summary>call(): one writer call with the script's retries (429 and 5xx: wait 20 s x attempt up to 120 s, at most 900 s in all), then the fallback endpoint; logged to calls.jsonl. The tool arguments, or null.</summary>
    public async Task<JsonObject?> CallAsync(string kind, string step, string shared, string instr, string key, IReadOnlyList<string>? images, CancellationToken ct, IReadOnlyList<string?>? labels = null, string? effort = null)
    {
        var body = WriterBody(step, shared, instr, key, images, labels, effort); var tool = DescribeTools.NameOf(step) ?? DescribeTools.ExtraName(step)!;
        var sw = Stopwatch.StartNew(); string? err = null, route = null; JsonObject? d = null;
        var routes = new List<(string Name, string? Url, string? Key)> { cfg.CopilotWriter ? ("copilot", IndexNode.Copilot.CopilotAi.PlaceholderBase, null) : ("writer", cfg.WriterBaseUrl, cfg.WriterKey) };
        if (!cfg.CopilotWriter && !string.IsNullOrWhiteSpace(cfg.WriterFallbackBaseUrl)) routes.Add(("fallback", cfg.WriterFallbackBaseUrl, cfg.WriterFallbackKey ?? cfg.WriterKey));
        foreach (var (name, url, k) in routes)
        {
            route = name; err = null; d = null;
            var client = new AiClient(name == "copilot" ? CopilotHttp ?? IndexNode.Copilot.CopilotAi.Http() : http, new AiConfig { BaseUrl = url, Key = k });
            double waited = 0;
            for (int attempt = 1; attempt < 40; attempt++)
            {
                try
                {
                    var (status, text) = await client.PostRawAsync(cfg.WriterApi == "chat" ? "/chat/completions" : "/responses", (JsonObject)body.DeepClone(), ct);
                    if (status is >= 200 and < 300) { d = JsonNode.Parse(text) as JsonObject; break; }
                    if ((status != 429 && status < 500) || waited > 900) { err = $"HTTP {status}: {Redact.Sas(text.Length > 300 ? text.Head(300) : text)}"; break; }
                    var w = Math.Min(20 * attempt, 120); await sleep(TimeSpan.FromSeconds(w), ct); waited += w;
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
                {
                    if (waited > 900) { err = e.Message.Length > 300 ? e.Message.Head(300) : e.Message; break; }
                    await sleep(TimeSpan.FromSeconds(20), ct); waited += 20;
                }
            }
            if (d != null) break;
        }
        JsonObject? args = null; string? statusS; JsonObject u = d?["usage"] as JsonObject ?? [];
        long? inT, cached, outT, reasoning;
        if (cfg.WriterApi == "chat")
        {
            var msg = d?["choices"]?[0]?["message"]; statusS = d?["choices"]?[0]?["finish_reason"]?.ToString();
            var a = msg?["tool_calls"]?[0]?["function"]?["arguments"]?.ToString();
            if (!string.IsNullOrEmpty(a)) try { args = JsonNode.Parse(a) as JsonObject; } catch (JsonException) { err = "arguments not JSON"; }
            inT = L(u["prompt_tokens"]); cached = L(u["prompt_tokens_details"]?["cached_tokens"]); outT = L(u["completion_tokens"]); reasoning = L(u["completion_tokens_details"]?["reasoning_tokens"]);
        }
        else
        {
            statusS = d?["status"]?.ToString();
            var a = string.Concat((d?["output"] as JsonArray ?? []).Where(o => o?["type"]?.ToString() == "function_call" && o["name"]?.ToString() == tool).Select(o => o!["arguments"]?.ToString() ?? ""));
            if (a.Length > 0 && statusS == "completed") try { args = JsonNode.Parse(a) as JsonObject; } catch (JsonException) { err = "arguments not JSON"; }
            inT = L(u["input_tokens"]); cached = L(u["input_tokens_details"]?["cached_tokens"]); outT = L(u["output_tokens"]); reasoning = L(u["output_tokens_details"]?["reasoning_tokens"]);
        }
        Log(new JsonObject
        {
            ["drama"] = drama, ["kind"] = kind, ["step"] = step, ["model"] = cfg.WriterModel, ["effort"] = effort ?? cfg.WriterEffort, ["route"] = route, ["status"] = statusS, ["error"] = err,
            ["in"] = inT, ["cached"] = cached, ["out"] = outT, ["reasoning"] = reasoning, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1), ["sharedChars"] = shared.Length,
            ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
        });
        return args;
    }

    /// <summary>The leads step alone (describe leads, the sample): no other step runs; leads.json, result.json and calls.jsonl land in <paramref name="dir"/> (which holds comments.all.json and manifest.json).</summary>
    internal async Task<JsonObject> LeadsOnlyAsync(string id, string dir, CancellationToken ct)
    {
        Directory.CreateDirectory(dir); drama = id; callsFile = Path.Combine(dir, "calls.jsonl");
        var res = new JsonObject { ["id"] = id, ["writer"] = cfg.WriterModel };
        await LeadsAsync(id, dir, res, false, ct);
        Save(Path.Combine(dir, "result.json"), res); return res;
    }

    /// <summary>The leads call's reasoning effort (owner brief 2026-12-12: low); the writer model and route are the other steps'.</summary>
    public const string LeadsEffort = "low";

    /// <summary>
    /// 2026-12-12 the leads step: ONE call over ALL the drama's comments (comments.all.json, written by the export; the title is context only). The answer is checked in code (<see cref="Leads.Check"/>:
    /// a name must stand in a comment it cites, else it is dropped and becomes a problem row), saved as leads.json (checked result, the raw answer and the call's numbers) and returned for the cast
    /// step's hint. No comments: no call. A call with no answer is an error line and no leads, never a refusal. <paramref name="reuse"/> reads a saved leads.json.
    /// </summary>
    internal async Task<JsonObject?> LeadsAsync(string id, string dir, JsonObject res, bool reuse, CancellationToken ct)
    {
        var file = Path.Combine(dir, Leads.File);
        if (reuse && Load(file) is { } saved) { res["leads"] = saved["result"]?.DeepClone(); return saved["result"] as JsonObject; }
        var comments = Leads.Load(dir);
        if (comments.Count == 0) { res["leads"] = "no comments"; File.Delete(file); return null; }
        var title = (string?)Load(Path.Combine(dir, "manifest.json"))?["youtube"]?["title"] ?? "";
        var packed = Leads.Pack(comments);
        var prompt = Leads.BuildPrompt(title, packed);
        var ans = await CallAsync("leads", "leads", prompt, "\nCall record_leads.\n", $"dh-{id}-L", null, ct, null, LeadsEffort);
        if (ans == null) { errorLine($"{id}: leads step has no answer ({comments.Count} comments); the cast step goes without leads"); res["leads"] = "no answer"; return null; }
        var result = Leads.Check(ans, comments, packed.Shown, Leads.CharacterNames(dir));   // the title is not passed: audit 2026-12-12 found 3 of 3 title hits were real actors ("张力壬×王槿", "金璐莹 |"), see Leads.CharacterOf
        result["stats"] = new JsonObject { ["promptSet"] = PromptFile.Load("leads").Version, ["stored"] = packed.Stored, ["unique"] = packed.Unique, ["shown"] = packed.Shown.Count, ["characters"] = packed.Characters, ["truncated"] = packed.Truncated };
        Save(file, new JsonObject { ["result"] = result.DeepClone(), ["answer"] = ans.DeepClone() });
        res["leads"] = result.DeepClone();
        return result;
    }

    /// <summary>0.13.170: how long fix-ups wait after a 429 that carries no Retry-After.</summary>
    public static readonly TimeSpan DefaultHold = TimeSpan.FromMinutes(15);
    /// <summary>0.13.170: set by the last fix-up call when the endpoint answered 429 (a usage limit): how long to hold fix-ups; else null.</summary>
    public TimeSpan? LimitHold { get; private set; }
    /// <summary>0.13.170: the source is a gather folder (<see cref="DescribeGather"/>): build faces/prompt.json from this run's roster before the faces call.</summary>
    public bool GatheredSource { get; init; }
    /// <summary>0.13.170: the rules file's hash, written to result.json ("rules").</summary>
    public string? RulesHash { get; init; }

    /// <summary>0.13.177: tests set the environment the endpoint list reads (credential variables); default the process's.</summary>
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>0.13.204: set by the last fix-up call when EVERY reviewer endpoint answered it with the content-filter 400: "endpoint: message" for each. Null otherwise.</summary>
    public List<string>? FilterRefusal { get; private set; }

    /// <summary>0.13.177: one pass of the reviewer list; the answer or the error (a 429 on the last tried entry sets <see cref="LimitHold"/>), the client that answered, its entry and the skipped entries.</summary>
    async Task<((JsonObject? Answer, string? Error) A, AiClient? Client, ReviewerEndpoint? By, List<string> Tried)> ReviewAsync(IReadOnlyList<ReviewerEndpoint> list, string? key, string? effort, string prompt, string tool, CancellationToken ct)
    {
        try
        {
            var r = await ReviewerEndpoints.CallAsync(list, http, effort, key, Env, prompt, tool, ct, CopilotHttp);
            if (r.Answer != null) { Console.Error.WriteLine($"describe {tool}: answered by {r.By!.Name} ({r.By.Model}){(r.Tried.Count > 0 ? "; skipped " + string.Join("; ", r.Tried) : "")}"); return ((r.Answer, null), r.Client, r.By, r.Tried); }
            if (r.Last is AiRateLimitException rl) LimitHold = rl.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra : DefaultHold;
            if (r.Filtered.Count > 0 && r.Filtered.Count == list.Count) FilterRefusal = r.Filtered;   // 0.13.204: every endpoint answered the content-filter 400
            var m = "no reviewer endpoint answered: " + string.Join("; ", r.Tried);
            return ((null, r.Last is AiRateLimitException ? "usage limit: " + m : (m.Length > 300 ? m.Head(300) : m)), null, null, r.Tried);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { return ((null, e.Message.Length > 300 ? e.Message.Head(300) : e.Message), null, null, []); }
    }

    /// <summary>The fix-up call: one call through AiClient, tool record_fixes forced, to the fix-up base URL (Foundry: Responses; claude-serve: chat). (fixes, null) or (null, why it was skipped).</summary>
    public async Task<(JsonArray? Fixes, string? Skipped, JsonArray? Roster)> FixupCallAsync(string prompt, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew(); string? err = null; JsonObject? ans = null; LimitHold = null; FilterRefusal = null;
        var (a, client, by, tried) = await ReviewAsync(cfg.FixupList(), cfg.FixupKey, cfg.FixupEffort, prompt, "fixup", ct);
        ans = a.Answer; err = a.Error;
        var u = client?.LastUsage ?? [];
        Log(new JsonObject
        {
            ["drama"] = drama, ["kind"] = "fixup", ["step"] = "fixup", ["model"] = by?.Model ?? cfg.FixupModel, ["endpoint"] = by?.Name, ["tried"] = tried.Count > 0 ? new JsonArray(tried.Select(t => (JsonNode?)t).ToArray()) : null, ["route"] = "fixup", ["status"] = err == null ? "completed" : "failed", ["error"] = err,
            ["in"] = L(u["prompt_tokens"] ?? u["input_tokens"]), ["cached"] = L(u["prompt_tokens_details"]?["cached_tokens"] ?? u["cache_read_input_tokens"]), ["out"] = L(u["completion_tokens"] ?? u["output_tokens"]),
            ["reasoning"] = L(u["completion_tokens_details"]?["reasoning_tokens"]), ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1), ["sharedChars"] = prompt.Length, ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
        });
        if (err != null) return (null, err, null);
        if (ans?["fixes"] is not JsonArray fx) return (null, "the answer has no fixes list", null);
        return (fx, null, ans["roster"] as JsonArray);
    }

    /// <summary>Prominent-face gate: one reviewer call (tool record_face) with the face's stills, to the repair endpoint list. The answer object, or null (a failed call is not a refusal: the face stays open).</summary>
    public async Task<JsonObject?> FaceCallAsync(string prompt, IReadOnlyList<byte[]> stills, CancellationToken ct, string tool = "record_face")
    {
        var sw = Stopwatch.StartNew(); LimitHold = null;
        try
        {
            var r = await ReviewerEndpoints.CallAsync(cfg.RepairList(), http, cfg.RepairEffort, cfg.RepairKey, Env, prompt, tool, ct, CopilotHttp, stills);
            Log(new JsonObject { ["drama"] = drama, ["kind"] = "prominent-face", ["step"] = "prominent-face", ["model"] = r.By?.Model, ["endpoint"] = r.By?.Name, ["status"] = r.Answer != null ? "completed" : "failed", ["error"] = r.Answer != null ? null : string.Join("; ", r.Tried), ["images"] = stills.Count, ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1), ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") });
            if (r.Answer == null) errorLine($"{tool} call failed: {string.Join("; ", r.Tried)} {r.Last?.Message}");
              if (r.Answer == null && r.Last is AiRateLimitException rl) LimitHold = rl.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra : DefaultHold;
            return r.Answer;
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { errorLine($"prominent-face call failed: {e.Message}"); return null; }
    }

    /// <summary>0.13.171 the repair call: one chat call, tool record_repairs forced, to the repair endpoint (default the fix-up's). (repairs, null, usage) or (null, why, null); a 429 sets <see cref="LimitHold"/>.</summary>
    public async Task<(JsonArray? Repairs, string? Skipped, JsonObject? Call)> RepairCallAsync(string prompt, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew(); string? err = null; JsonObject? ans = null; LimitHold = null;
        var (a, client, by, tried) = await ReviewAsync(cfg.RepairList(), cfg.RepairKey, cfg.RepairEffort, prompt, "repair", ct);
        ans = a.Answer; err = a.Error;
        var u = client?.LastUsage ?? [];
        var rec = new JsonObject
        {
            ["drama"] = drama, ["kind"] = "repair", ["step"] = "repair", ["model"] = by?.Model ?? cfg.RepairModel, ["endpoint"] = by?.Name, ["tried"] = tried.Count > 0 ? new JsonArray(tried.Select(t => (JsonNode?)t).ToArray()) : null, ["route"] = "repair", ["status"] = err == null ? "completed" : "failed", ["error"] = err,
            ["in"] = L(u["prompt_tokens"] ?? u["input_tokens"]), ["cached"] = L(u["prompt_tokens_details"]?["cached_tokens"] ?? u["cache_read_input_tokens"]), ["out"] = L(u["completion_tokens"] ?? u["output_tokens"]),
            ["seconds"] = Math.Round(sw.Elapsed.TotalSeconds, 1), ["sharedChars"] = prompt.Length, ["at"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
        };
        Log(rec);
        if (err != null) return (null, err, rec);
        if (ans?["repairs"] is not JsonArray rp) return (null, "the answer has no repairs list", rec);
        return (rp, null, rec);
    }

    /// <summary>
    /// 0.13.171: the problem record of a finished run: the checks (and the critic's rows) in problems mode; when there are rows, one repair call, the answer applied with guards
    /// (repairs.json), the checks once more, each row settled (problems.json); the counts to result.json. Returns a held result on a 429, else null. A failed repair call is not a refusal:
    /// every row stays open and the error is in problems.json.
    /// </summary>
    internal async Task<JsonObject?> ProblemsAsync(string id, string dir, JsonObject res, CancellationToken ct, string? src = null)
    {
        var work = Path.Combine(dir, "v3check");
        var rows0 = new List<JsonObject>();
        var (p0, bad0) = WindowedEntry.Plan(dir, id, "", work, allowUnfixed: true, problems: rows0, repairs: []);
        if (p0 == null) { res["problems"] = new JsonObject { ["skipped"] = string.Join("; ", bad0) }; return null; }   // a missing input: the stage reports it
        // D3: a same row whose guards refused it is a problem row (both ids) for the repair call, which may answer cast.same
        foreach (var s in (Load(Path.Combine(dir, "same.json"))?["same"] as JsonArray ?? []).OfType<JsonObject>().Where(s => (bool?)s["applied"] != true))
        {
            var row = DescribeProblems.Row("check:same-refused", "roster", "cast.same", $"{s["source"]}: same {Windowed.PyStr(s["drop"])} as {Windowed.PyStr(s["keep"])} refused ({s["dropped"]}); why given: {Windowed.PyStr(s["why"])}",
                Windowed.PyStr(s["drop"]), ["cast.same"], s["times"]?.DeepClone() as JsonArray);
            row["other"] = Windowed.PyStr(s["keep"]); rows0.Add(row);
        }
        // 0.13.173: a fix-up correction the guards refused is never silent: a row the repair call can settle
        rows0.AddRange(DescribeProblems.RefusedFixRows(Load(Path.Combine(dir, "roster.fixes.json"))?["roster"] as JsonArray, Load(Path.Combine(dir, "fixes.json"))?["fixes"] as JsonArray));
        // 0.13.174: portrait pick rows (no clear picture; a mixed face with a pick)
        rows0.AddRange(DescribeProblems.PickRows(Load(Path.Combine(dir, "faces.json"))?["faces"] as JsonArray, (Load(Path.Combine(dir, "roster.fixed.json")) ?? Load(Path.Combine(dir, "roster.windowed.json")))?["characters"] as JsonArray));
        // 0.13.173: a name "X's uncle" whose who starts "X's father"
        rows0.AddRange(DescribeProblems.RelationRows((Load(Path.Combine(dir, "roster.fixed.json")) ?? Load(Path.Combine(dir, "roster.windowed.json")))?["characters"] as JsonArray));
        // C: the appearance-span check (code only), rows for the repair call
        if (src != null) { var sp = SpanRows(dir, Path.Combine(src, "faces.json"), cfg.SpanSettings()); rows0.AddRange(sp); res["spanRows"] = sp.Count; }
        var rows = DescribeProblems.Number(rows0); int found = rows.Count;
        JsonObject? call = null; var listed = new JsonArray(); List<JsonObject> settled;
        if (found == 0) settled = rows;
        else
        {
            var (ans, why, rec) = await RepairCallAsync(DescribeProblems.Prompt(dir, rows), ct); call = rec;
            if (ans == null && LimitHold is { } hold)
            {
                res["repair"] = "held"; res["holdSeconds"] = (int)Math.Ceiling(hold.TotalSeconds); res["retryAt"] = DateTime.UtcNow.Add(hold).ToString("yyyy-MM-ddTHH:mm:ssZ");
                res["state"] = "held"; res["why"] = why; Save(Path.Combine(dir, "result.json"), res); return res;
            }
            if (ans != null) listed = DescribeProblems.Apply(dir, rows, ans);
            else { call ??= new JsonObject(); call["skipped"] = why; errorLine($"ERROR: {id}: repair call did not run: {why}"); }
            Save(Path.Combine(dir, DescribeProblems.RepairsFile), new JsonObject { ["repairs"] = listed });
            var rows1 = new List<JsonObject>();
            WindowedEntry.Plan(dir, id, "", work, allowUnfixed: true, problems: rows1, repairs: listed);
            settled = DescribeProblems.Settle(rows, rows1, listed);
        }
        // 2026-12-12: leads the step named but no cited comment holds (dropped), and cast actors no description, credit or comment supports: recorded open, never sent to the repair (nothing to repair)
        var leadsResult = Load(Path.Combine(dir, Leads.File))?["result"] as JsonObject;
        var noted = Leads.ProblemRows(leadsResult).Concat(Leads.RecitedRows(leadsResult)).Concat(Cast.ActorRows(dir)).ToList();
        if (res["fixupRefused"] is JsonObject frj)
        {   // 0.13.204: recorded open, never sent to the repair (the same endpoints refused the prompt)
            noted.Add(DescribeProblems.Row("fixup-refused", "fixup", "fixup", $"every reviewer endpoint answered the fix-up with the content-filter 400; the entry is written unfixed. endpoints: {string.Join(", ", (frj["endpoints"] as JsonArray ?? []).Select(x => x?.ToString()))}; message: {frj["message"]}", null, [], null, "high"));
        }
        if (noted.Count > 0) { settled = settled.Concat(noted).ToList(); DescribeProblems.Number(settled); found += noted.Count; }
        var n = DescribeProblems.Count(settled, found);
        DescribeProblems.Save(dir, settled, n, call);
        res["sameRepair"] = listed.OfType<JsonObject>().Count(x => Windowed.PyStr(x["field"]) == "cast.same" && (bool?)x["applied"] == true);
        res["problems"] = new JsonObject { ["found"] = n.Found, ["repaired"] = n.Repaired, ["standing"] = n.Standing, ["open"] = n.Open, ["repairSeconds"] = call?["seconds"]?.DeepClone(), ["repairIn"] = call?["in"]?.DeepClone(), ["repairOut"] = call?["out"]?.DeepClone() };
        if (Directory.Exists(work)) try { Directory.Delete(work, true); } catch (IOException) { }
        return null;
    }

    /// <summary>Face pairing v1: the alias question, one short call (record_alias) to the fix-up reviewer list. Null when no endpoint answered.</summary>
    public async Task<bool?> AliasCallAsync(FacePairer.AliasQuestion q, CancellationToken ct)
    {
        var prompt = FacePairer.AliasPrompt(q);
        var (a, _, _, _) = await ReviewAsync(cfg.FixupList(), cfg.FixupKey, cfg.FixupEffort, prompt, "alias", ct);
        return FacePairer.AliasVerdict(a.Answer, q);
    }

    /// <summary>
    /// Face pairing v1 (2026-12-19), in place of the model's final pick: the faces call's fold (rows {face, c, looks, mixed, ...}) is re-paired by <see cref="FacePairer"/> from the roster, the claims, the face samples, the model's candidates
    /// (each roster character's candidates, its window ties, the faces call's pick) and the POV tag. Each fold row's c becomes the face's new owner (null when none); a confirmed alias merges the two roster rows and cast rows. Writes pairing.json.
    /// DescribeSpan stays the check that runs after. Returns the number of fold rows whose character changed.
    /// </summary>
    internal async Task<int> PairFacesAsync(string dir, string? src, JsonObject fold, JsonArray roster, JsonArray claims, JsonObject? castAns, JsonObject? tagsAns, Dictionary<string, string> gone, CancellationToken ct)
    {
        var samples = src == null ? [] : DescribeSpan.Samples(Path.Combine(src, "faces.json"));
        var rows = (fold["faces"] as JsonArray ?? []).OfType<JsonObject>().Where(r => r["face"] is JsonValue).ToList();
        if (samples.Count == 0 || rows.Count == 0) return 0;
        var cast = castAns?["cast"] as JsonArray ?? new JsonArray();
        var cands = new Dictionary<string, List<FacePairer.Candidate>>(); var current = new Dictionary<string, List<int>>();
        void Add(string id, int f, string? why) { if (id.Length == 0) return; var l = cands.TryGetValue(id, out var x) ? x : cands[id] = []; if (!l.Any(c => c.Face == f)) l.Add(new FacePairer.Candidate(f, why)); }
        foreach (var c in roster.OfType<JsonObject>())
        {
            var id = Windowed.PyStr(c["id"]);
            foreach (var x in c["candidates"] as JsonArray ?? []) if (x is JsonObject o && int.TryParse(Windowed.PyStr(o["face"]).TrimStart('f'), out var f)) Add(id, f, Windowed.PyStr(o["why"]));
            foreach (var tn in c["faces"] as JsonArray ?? []) if (int.TryParse(Windowed.PyStr(tn).TrimStart('f'), out var f)) Add(id, f, "window tie");
        }
        foreach (var r in rows) { var id = Windowed.PyStr(r["c"]); if (id.Length > 0) { Add(id, (int)r["face"]!, "faces call"); (current.TryGetValue(id, out var l) ? l : current[id] = []).Add((int)r["face"]!); } }
        var looks = rows.Where(r => r["looks"] is JsonObject).ToDictionary(r => (int)r["face"]!, r => (JsonObject)r["looks"]!);
        var mixed = rows.Where(r => r["mixed"] is JsonValue v && v.TryGetValue<bool>(out var b) && b).Select(r => (int)r["face"]!).ToHashSet();
        var pov = (tagsAns?["yes"] as JsonArray ?? []).Select(y => Windowed.PyStr(y?["id"])).FirstOrDefault(t => t.EndsWith("-pov", StringComparison.OrdinalIgnoreCase) && (t.StartsWith("female", StringComparison.OrdinalIgnoreCase) || t.StartsWith("male", StringComparison.OrdinalIgnoreCase)));
        var input = new FacePairer.Input
        {
            Roster = roster, Claims = claims, Cast = cast, Samples = samples.Where(k => rows.Any(r => (int)r["face"]! == k.Key)).ToDictionary(k => k.Key, k => k.Value), Looks = looks, Mixed = mixed, Candidates = cands, Pov = pov, Current = current,
            Confirm = q => AliasCallAsync(q, ct).GetAwaiter().GetResult(), Settings = new(cfg.SpanWindow ?? 120),
        };
        var res = FacePairer.Pair(input);
        var owner = res.Owner; int changed = 0;
        foreach (var m in res.Merges)
            if (Windowed.MergeSame(roster, gone, m.Keep, m.Drop, $"face pairing: both fit face {m.Face}; the alias call confirmed the same person", []) is null)
                foreach (var f in fold["faces"] as JsonArray ?? []) if (f is JsonObject fo && Windowed.PyStr(fo["c"]) == m.Drop) fo["c"] = m.Keep;
        foreach (var r in rows)
        {
            var f = (int)r["face"]!; var was = Windowed.PyStr(r["c"]);
            var handled = res.Picks.ContainsKey(was) || owner.ContainsKey(f);
            if (!handled) continue;
            var now = res.Merges.FirstOrDefault(m => m.Face == f) is { } mg ? mg.Keep : owner.GetValueOrDefault(f);
            r["window"] = r["window"]; r["pairedBy"] = FacePairer.Version;
            if (Windowed.PyStr(r["c"]) != (now ?? "")) { r["was"] = was; changed++; }
            r["c"] = now;
        }
        if (res.Merges.Count > 0 && cast.Count > 0) Cast.Collapse(cast, gone, fold["faces"] as JsonArray);
        Save(Path.Combine(dir, "pairing.json"), res.ToJson(input));
        fold["pairing"] = new JsonObject { ["version"] = FacePairer.Version, ["changed"] = changed, ["merges"] = res.Merges.Count, ["problems"] = new JsonArray(res.Problems.Select(x => (JsonNode?)x.DeepClone()).ToArray()) };
        return changed;
    }

    /// <summary>0.13.172 C: span rows from the run's cast (with the faces the faces step paired), roster and claims; the export's samples; each face's look.</summary>
    internal static List<JsonObject> SpanRows(string dir, string samplesFile, DescribeSpan.Settings st)
    {
        var samples = DescribeSpan.Samples(samplesFile); if (samples.Count == 0) return [];
        var faces = (Load(Path.Combine(dir, "faces.json"))?["faces"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var cast = new JsonArray();
        foreach (var c in (Load(Path.Combine(dir, "cast.json"))?["cast"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var cc = (JsonObject)c.DeepClone(); var id = Windowed.PyStr(c["c"]);
            cc["faces"] = new JsonArray(faces.Where(f => Windowed.PyStr(f["c"]) == id && f["face"] is JsonValue).Select(f => (JsonNode?)(int)f["face"]!).ToArray());
            cast.Add(cc);
        }
        var roster = (Load(Path.Combine(dir, "roster.fixed.json")) ?? Load(Path.Combine(dir, "roster.windowed.json")))?["characters"] as JsonArray ?? [];
        var claims = (Load(Path.Combine(dir, "claims.fixed.json")) ?? Load(Path.Combine(dir, "claims.windowed.json")))?["claims"] as JsonArray ?? [];
        var looks = faces.Where(f => f["face"] is JsonValue && f["looks"] is JsonObject).GroupBy(f => (int)f["face"]!).ToDictionary(g => g.Key, g => (JsonObject)g.First()["looks"]!);
        return DescribeSpan.Check(samples, cast, roster, claims, st, looks);
    }

    /// <summary>The D prefix's R/C blocks: the window records' roster entries, with each window's claims taken from <paramref name="claims"/> (the fixed claims when fix-up ran; else the same as W).</summary>
    /// <summary>The highest character id in use, counting dropped ids (a dropped id is never reused).</summary>
    /// <summary>P3: the upload's duration in seconds from the export's manifest.json (durationSeconds); 0 when unknown (then no candidate counts as late).</summary>
    public static double PickDuration(string src)
    {
        try { return (double?)JsonNode.Parse(File.ReadAllText(Path.Combine(src, "manifest.json")))?["durationSeconds"] ?? 0; } catch { return 0; }
    }

    public static string LastId(JsonArray roster, IReadOnlyDictionary<string, string> gone)
    {
        var ids = roster.OfType<JsonObject>().Select(c => Windowed.PyStr(c["id"])).Concat(gone.Keys).ToList();
        if (ids.Count == 0) return "c0";
        return ids.OrderBy(x => int.TryParse(x.TrimStart('c'), out var k) ? k : -1).Last();
    }

    public static string Prev(IReadOnlyList<JsonObject> windows, JsonArray claims)
    {
        var sb = new StringBuilder();
        for (int n = 1; n <= windows.Count; n++)
        {
            var w = (JsonObject)windows[n - 1].DeepClone();
            w["claims"] = new JsonArray(claims.OfType<JsonObject>().Where(c => (int?)c["window"] == n).Select(c => (JsonNode?)new JsonObject { ["claim"] = c["claim"]?.DeepClone(), ["times"] = c["times"]?.DeepClone() }).ToArray());
            sb.Append(Windowed.W(n, w));
        }
        return sb.ToString();
    }

    /// <summary>Runs one drama: export folder <paramref name="src"/> (read only) into <paramref name="dir"/>; from <paramref name="from"/> on (earlier steps' files are read back). The result object (also result.json).</summary>
    public async Task<JsonObject> RunAsync(string id, string src, string dir, string from, CancellationToken ct)
    {
        int fromK = Array.IndexOf(StepOrder, from);
        if (fromK < 0) throw new ArgumentException($"--from: one of {string.Join(", ", StepOrder)}");
        Directory.CreateDirectory(dir); drama = id; callsFile = Path.Combine(dir, "calls.jsonl");
        var res = new JsonObject { ["id"] = id, ["writer"] = cfg.WriterModel, ["promptSet"] = PromptSet };
        if (RulesHash != null) res["rules"] = RulesHash;
        JsonObject Done(string state, string? why = null) { res["state"] = state; if (why != null) res["why"] = why; Save(Path.Combine(dir, "result.json"), res); return res; }
        // copy the export's text files, as the script does
        foreach (var f in Directory.GetFiles(src))
        {
            var n = Path.GetFileName(f);
            if (n.EndsWith(".txt") && !n.StartsWith("roster.") || n is "manifest.json" or "roster.prompt.md" || n.StartsWith("cues.") || n == Leads.AllComments) File.Copy(f, Path.Combine(dir, n), true);
        }
        if (fromK <= 0 || !File.Exists(Path.Combine(dir, Gate.File))) { var gr = Gate.Check(dir); Save(Path.Combine(dir, Gate.File), Gate.ToJson(gr)); }
        var gate = Load(Path.Combine(dir, Gate.File))!;
        if (gate["pass"]?.GetValue<bool>() != true) return Done("gated", string.Join("; ", (gate["reasons"] as JsonArray ?? []).Select(x => x?.ToString())));
        var (rows, en) = Windowed.LoadLines(dir, Path.Combine(src, "faces.json"));
        var h = Windowed.H(dir, en);
        var ws = Windowed.Windows(rows.Select(r => r.T).ToList()); int nw = ws.Count;
        var wins = new List<JsonObject>(); var roster = new JsonArray(); var claims = new JsonArray(); JsonNode? premise = null; var prev = "";
        var gone = new Dictionary<string, string>(); var sameRows = new JsonArray();
        bool whole = cfg.Roster == "whole"; res["roster"] = whole ? "whole" : "windowed";
        if (whole)
        {   // D6: the roster from ONE call over the whole transcript (roster.prompt.md, as the old flow); the windows then write claims against it
            var rf = Path.Combine(dir, "roster.whole.json"); JsonObject? wr;
            if (fromK > 1 && Load(rf) is { } savedR) wr = savedR;
            else
            {
                var rp = Path.Combine(dir, Roster.PromptFileName);
                if (!File.Exists(rp)) return Done("failed", "describe.roster=whole: roster.prompt.md is missing from the export");
                wr = await CallAsync("roster", "roster", File.ReadAllText(rp).Replace("\r", ""), "\nAnswer with one call to record_roster.\n", $"dh-{id}-R", null, ct);
                if (wr == null) return Done("failed", "the whole-transcript roster has no answer");
                Save(rf, wr);
            }
            foreach (var c in (wr["characters"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var cc = (JsonObject)c.DeepClone();
                cc["faces"] = new JsonArray((wr["faces"] as JsonArray ?? []).OfType<JsonObject>().Where(x => Windowed.PyStr(x["c"]) == Windowed.PyStr(c["id"])).Select(x => (JsonNode?)("f" + Windowed.PyStr(x["face"]))).ToArray());
                roster.Add(cc);
            }
            premise = wr["premise"]?.DeepClone();
        }
        for (int n = 1; n <= nw; n++)
        {
            var (a, b) = ws[n - 1]; JsonObject? r;
            var wf = Path.Combine(dir, $"w{n}.json");
            if (fromK > 1 && Load(wf) is { } saved) r = saved;
            else
            {
                var shared = h + prev + Windowed.RosterBlock(roster, $"ROSTER: the roster so far, merged, before section {n}") + Windowed.T(n, nw, rows.GetRange(a, b - a)); var key = $"dh-{id}-w{n}";
                await CallAsync("w.0", "window_faces", shared, "\n# I.data\nCall record_window_faces with empty lists and premise null.\n", key, null, ct);
                r = await CallAsync("w.1", "window_faces", shared, Windowed.IWindow(dir, n, nw, Windowed.NewFrom(rows, ws, n), LastId(roster, gone), whole: whole), key, null, ct);
            }
            if (r == null) return Done("failed", $"window {n} has no answer");
            if (n == 1)
            {
                if (!whole) premise = r["premise"]?.DeepClone();
                if (r["claims"] is not JsonArray c1 || c1.Count < 3) return Done("failed", "window 1: empty or near-empty claims");
            }
            Save(wf, r); wins.Add(r);
            Windowed.Merge(roster, r["characters"] as JsonArray, gone);
            foreach (var s in Windowed.ApplySame(roster, gone, r["same"] as JsonArray, $"window {n}", wins, rows[a].T, rows[b - 1].T)) { var sc = (JsonObject)s!.DeepClone(); sc["window"] = n; sameRows.Add(sc); }
            foreach (var c in r["claims"] as JsonArray ?? []) { var cc = (JsonObject)c!.DeepClone(); cc["window"] = n; claims.Add(cc); }
            prev += Windowed.W(n, r);
        }
        Save(Path.Combine(dir, "roster.windowed.json"), new JsonObject { ["v"] = 1, ["upload"] = id, ["premise"] = premise, ["characters"] = roster.DeepClone() });
        Save(Path.Combine(dir, "claims.windowed.json"), new JsonObject { ["claims"] = claims.DeepClone() });
        res["windows"] = nw; res["claims"] = claims.Count; res["characters"] = roster.Count;
        Save(Path.Combine(dir, "same.json"), new JsonObject { ["same"] = sameRows.DeepClone(), ["gone"] = new JsonObject(gone.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))) });
        res["sameWindows"] = sameRows.Count(x => (bool?)x!["applied"] == true);
        foreach (var s in sameRows.OfType<JsonObject>().Where(x => (bool?)x["applied"] != true)) errorLine($"{id}: same {Windowed.PyStr(s["keep"])} <- {Windowed.PyStr(s["drop"])} ({s["source"]}) refused: {s["dropped"]}");
        // fix-up: after the last window, before every step that reads the claims
        var used = claims;
        if (cfg.Fixup != true) { res["fixup"] = "off"; res["fixedUp"] = false; }
        else if (fromK > 2 && Load(Path.Combine(dir, "claims.fixed.json")) is { } cf && cf["claims"] is JsonArray fc)
        {
            used = fc; res["fixup"] = "reused"; res["fixedUp"] = true;
            if (Load(Path.Combine(dir, "roster.fixes.json"))?["roster"] is JsonArray rl) roster = Windowed.ApplyRosterFixes(roster, wins, rl, gone).Roster;   // the same corrections again, on the window records too
        }
        else
        {
            var (fixes, skipped, rfix) = await FixupCallAsync(Windowed.FixupPrompt(roster, rows, claims), ct);
            if (fixes == null && LimitHold is { } hold)
            {   // 0.13.170 usage limit (brief 4): not failed, not retried here; the writer's files stay on disk and the fix-up starts again from them (--from fixup)
                res["fixup"] = "held"; res["fixedUp"] = false; res["holdSeconds"] = (int)Math.Ceiling(hold.TotalSeconds); res["retryAt"] = DateTime.UtcNow.Add(hold).ToString("yyyy-MM-ddTHH:mm:ssZ");
                return Done("held", skipped);
            }
            if (fixes == null)
            {   // not silent (owner 2026-12-08): the entry is marked not fixed up, with the model, the endpoint and why, and the command prints an ERROR line
                res["fixup"] = "skipped: " + skipped; res["fixedUp"] = false;
                res["fixupError"] = new JsonObject { ["model"] = cfg.FixupModel, ["endpoint"] = string.Join(", ", cfg.FixupList().Select(e => e.Name + " " + Endpoint(e.BaseUrl))), ["why"] = skipped };
                if (FilterRefusal is { } fr)
                {   // 0.13.204 (owner, standing: never refuse an entry): every endpoint refused the prompt (content filter 400): the entry is still written, unfixed, with a fixup-refused problem record
                    var msg = string.Join(" | ", fr);
                    res["fixupRefused"] = new JsonObject { ["endpoints"] = new JsonArray(cfg.FixupList().Select(e => (JsonNode?)(e.Name + " " + Endpoint(e.BaseUrl))).ToArray()), ["message"] = msg.Length > 600 ? msg.Head(600) : msg };
                    res["fixup"] = "refused: every reviewer endpoint answered the content filter (HTTP 400)";
                }
                errorLine(FixupErrorLine(res)!);
            }
            else
            {
                var (fx, list, log) = Windowed.ApplyFixes(claims, fixes);
                Save(Path.Combine(dir, "fixes.json"), new JsonObject { ["fixes"] = list, ["log"] = new JsonArray(log.Select(x => (JsonNode?)x).ToArray()) });
                Save(Path.Combine(dir, "claims.fixed.json"), new JsonObject { ["claims"] = fx.DeepClone() });
                // roster corrections: to the roster and the window records, so plot, description, cast, tags, faces and critic read the corrected cast
                var (rf, rlist, rlog) = Windowed.ApplyRosterFixes(roster, wins, rfix, gone);
                res["sameFixup"] = rlist.Count(x => Windowed.PyStr(x?["field"]) == "same" && x?["applied"]?.GetValue<bool>() == true);
                // 0.13.172: the fix-up's merges join the gone map, so the entry folds their cast rows too
                Save(Path.Combine(dir, "same.json"), new JsonObject { ["same"] = sameRows.DeepClone(), ["gone"] = new JsonObject(gone.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))) });
                roster = rf; Save(Path.Combine(dir, "roster.fixed.json"), new JsonObject { ["v"] = 1, ["upload"] = id, ["premise"] = premise?.DeepClone(), ["characters"] = rf.DeepClone() });
                Save(Path.Combine(dir, "roster.fixes.json"), new JsonObject { ["roster"] = rlist, ["log"] = new JsonArray(rlog.Select(x => (JsonNode?)x).ToArray()) });
                res["rosterFixes"] = rlist.Count; res["rosterFixesApplied"] = rlist.Count(x => x?["applied"]?.GetValue<bool>() == true);
                used = fx; res["fixup"] = "applied"; res["fixedUp"] = true; res["fixes"] = list.Count; res["fixesApplied"] = list.Count(x => x?["applied"]?.GetValue<bool>() == true); res["claimsFixed"] = fx.Count;
            }
        }
        if (!ReferenceEquals(used, claims) || res["rosterFixesApplied"] is JsonValue rv && rv.GetValue<int>() > 0) prev = Prev(wins, used);   // the W blocks carry the corrected roster entries too
        // D group: [H, W[all], K], D.0 warms it, then plot, description, cast, tags together
        var DD = h + prev + Windowed.K(src); var dkey = $"dh-{id}-D";
        var leads = await LeadsAsync(id, dir, res, fromK > 3, ct);   // before the D group: the cast step reads it as a hint
        var castHint = Leads.Hint(leads);
            var tagIds = Windowed.TagIds(DD);
            async Task<JsonObject> Tags(JsonObject v, string call)
            {   // T4/T5: the checklist answer -> tropes; ids in neither yes nor no get ONE follow-up asking only them (same prefix), merged;
                // still missing count as no (one line names them); ids outside the list are dropped
                var (_, first, _) = Windowed.FromChecklist(v, tagIds);
                if (first.Count > 0)
                {
                    errorLine($"{id}: tags answer left {first.Count} of {tagIds.Count} ids out of yes and no; asking those once");
                    var more = await CallAsync(call + ".missing", "tags", DD, Windowed.ID(src, "tags", DD, DescribeTools.NameOf("tags")!) + Windowed.Followup(first), dkey, null, ct);
                    v = Windowed.MergeFollowup(v, more);
                }
                var (t, miss, unk) = Windowed.FromChecklist(v, tagIds);
                if (miss.Count > 0) errorLine($"{id}: tags checklist left {miss.Count} of {tagIds.Count} ids in neither yes nor no after the follow-up (counted as no): {string.Join(", ", miss)}");
                if (unk.Count > 0) errorLine($"{id}: tags checklist ids outside the list dropped: {string.Join(", ", unk)}");
                return t;
            }
        var outs = new JsonObject();
        string[] dsteps = ["plot", "description", "cast", "tags"];
        if (fromK > 3 && dsteps.All(k => File.Exists(Path.Combine(dir, k + ".json")))) foreach (var k in dsteps) outs[k] = Load(Path.Combine(dir, k + ".json"));
        else
        {
            await CallAsync("D.0", "plot", DD, Windowed.IData("record_plot"), dkey, null, ct);
            var got = await Task.WhenAll(dsteps.Select(async k => (k, v: await CallAsync("D." + k, k, DD, Windowed.ID(src, k, DD, DescribeTools.NameOf(k)!) + (k == "cast" ? castHint : ""), dkey, null, ct))));
            foreach (var (k, v) in got) { if (v == null) return Done("failed", $"{k} has no answer"); outs[k] = k == "tags" ? await Tags(v, "D.tags") : v; Save(Path.Combine(dir, k + ".json"), outs[k]); }
            // 0.13.175 T1 no-tags: a tags answer with no list tag is asked once more (as an invalid answer is); still none -> a problem row (Entry.FromStepsV3)
            if (!Windowed.HasListTags(outs["tags"]))
            {
                errorLine($"{id}: tags answer has no list tag; asking again");
                var t2 = await CallAsync("D.tags.retry", "tags", DD, Windowed.ID(src, "tags", DD, DescribeTools.NameOf("tags")!) + Windowed.NoTagsRetry, dkey, null, ct);
                if (t2 != null && await Tags(t2, "D.tags.retry") is var t2t && Windowed.HasListTags(t2t)) { outs["tags"] = t2t; Save(Path.Combine(dir, "tags.json"), t2t); }
            }
                // cast.json here is the cast step's raw answer, before the repair and the cast merges; the result is v3/cast/checked.json (WindowedEntry.Build)
        }
        // faces [H, W[all], F] when the export has face frames
        var fp = Path.Combine(src, "faces", "prompt.json");
        if (GatheredSource && (fromK <= 4 || !File.Exists(fp))) DescribeGather.FacesPrompt(src, new JsonObject { ["premise"] = premise?.DeepClone(), ["characters"] = roster.DeepClone() });
        if (File.Exists(fp) && fromK <= 4 || File.Exists(fp) && !File.Exists(Path.Combine(dir, "faces.json")))
        {
            var blocks = JsonNode.Parse(File.ReadAllText(fp)) as JsonArray ?? [];
            var ims = blocks.Where(x => Windowed.PyStr(x?["type"]) == "image").Select(x => Path.Combine(src, "faces", Windowed.PyStr(x?["path"]))).ToList();
            // 0.13.171 fold fix: stills introduced by face id, one row per face; an invalid answer (unknown or repeated id, too many rows) is asked again once with the error
            var labels = Windowed.FaceLabels(blocks); var ifc = Windowed.IFaces(blocks);
            // 0.13.174 portrait pick: after each face's stills, ONE small numbered sheet of its candidate head shots (the cast step's sheet_<face>.jpg, 4 x 3 tiles of 160 x 200)
            var pickN = new Dictionary<int, int>(); double durationSec = PickDuration(src); var pickKept = new Dictionary<int, List<PortraitRank.Cand>>(); var pickPref = new Dictionary<int, IReadOnlyList<int>>();
            {
                var fo = Windowed.FaceOfImages(blocks); var ims2 = new List<string>(); var lab2 = new List<string?>(); var pdir = Path.Combine(dir, "faces-pick"); int pwidth = cfg.PickWidth ?? 400;
                for (int i = 0; i < ims.Count; i++)
                {
                    ims2.Add(ims[i]); lab2.Add(i < labels.Count ? labels[i] : null);
                    if (i + 1 < fo.Count && fo[i + 1] == fo[i]) continue;
                    var pin = Path.Combine(src, "picks", $"{fo[i]}.json");
                    if (File.Exists(pin))
                    {   // P2: code decides who (closeness to the face's centroid, floor, at most 8, the code pick kept when it passes); the model picks the shot blind
                        var pj = (JsonObject)JsonNode.Parse(File.ReadAllText(pin))!; var (cs, code) = PortraitRank.Parse(pj);
                        var late = PortraitRank.Late(pj, durationSec);   // P3: no end-of-story look (after 0.75 of the duration) is offered
                        var kept = PortraitRank.Rank(cs.Where(c => !late.Contains(c.K)).ToList(), code is { } c0 && !late.Contains(c0.K) ? code : null, cfg.PickFloor ?? PortraitRank.DefaultFloor);
                        string Tile(PortraitRank.Cand c) => Path.Combine(src, "picks", c.K == PortraitRank.CodeOnly ? $"code_{fo[i]}.jpg" : $"hs_{fo[i]}_{c.K}.jpg");
                        kept = PortraitRank.ByTime(kept.Where(c => File.Exists(Tile(c))).ToList(), k => PortraitRank.TimeOf(pj, k)); pickKept[fo[i]] = kept; pickPref[fo[i]] = PortraitRank.Preference(kept);   // blind: time order, plain numbers
                        errorLine($"{id}: face {fo[i]} pick candidates: " + string.Join(" ", cs.OrderByDescending(c => c.Cos).Select(c => $"{c.K}={c.Cos:0.00}@{PortraitRank.TimeOf(pj, c.K):0}s{(late.Contains(c.K) ? "L" : "")}{(kept.Any(x => x.K == c.K) ? "" : "x")}")) + $"; code {(code is { } cc ? $"{cc.K}={cc.Cos:0.00}@{PortraitRank.TimeOf(pj, cc.K):0}s{(late.Contains(cc.K) ? " LATE (after " + Publish.CoverLateFraction + " of " + durationSec.ToString("0") + "s)" : "")}" : "none")}; kept {kept.Count}");
                        if (kept.Count == 0) continue;   // none passes the floor: no sheet, the cast step's portrait stands (problem row as before)
                        Directory.CreateDirectory(pdir); var op = Path.Combine(pdir, $"sheet_{fo[i]}.jpg");
                        File.WriteAllBytes(op, PortraitRank.Sheet(kept.Select(c => File.ReadAllBytes(Tile(c))).ToList(), PortraitRank.Labels(kept), pwidth));
                        ims2.Add(op); lab2.Add($"Face f{fo[i]}: candidate head shots 0..{kept.Count - 1}, left to right, top to bottom, in story order (the number is in each tile's corner)"); pickN[fo[i]] = kept.Count;
                        continue;
                    }
                    var sheet = Path.Combine(src, "images", $"sheet_{fo[i]}.jpg");
                    if (!File.Exists(sheet)) continue;
                    var sb = File.ReadAllBytes(sheet); var sh = Imaging.DecodeJpeg(sb).H;
                    int n = Math.Min(12, 4 * Math.Max(1, (sh - 4) / 204));
                    Directory.CreateDirectory(pdir); var outp = Path.Combine(pdir, $"sheet_{fo[i]}.jpg");
                    File.WriteAllBytes(outp, Windowed.NumberedSheet(sb, n, pwidth));
                    ims2.Add(outp); lab2.Add($"Face f{fo[i]}: candidate head shots 0..{n - 1}, left to right, top to bottom (the number is in each tile's corner)"); pickN[fo[i]] = n;
                }
                ims = ims2; labels = lab2;
            }
            var fv = await CallAsync("faces", "faces", DD, ifc, $"dh-{id}-F", ims, ct, labels);
            var bad = Windowed.FacesInvalid(fv, blocks);
            if (fv != null && bad != null)
            {
                errorLine($"{id}: faces answer invalid ({bad}); asking again");
                var fv2 = await CallAsync("faces.retry", "faces", DD, ifc + $"\nYour previous answer was invalid: {bad}. Answer again: one row per face listed, face = that face's number.\n", $"dh-{id}-F", ims, ct, labels);
                if (fv2 != null) { fv = fv2; bad = Windowed.FacesInvalid(fv, blocks); }
            }
            // 0.13.171 P1: the faces call's raw answer is kept (v3/faces/reply.txt, as tags), so a pick can be read back
            if (fv != null) Save(Path.Combine(dir, "faces.reply.json"), (JsonObject)fv.DeepClone());
            if (fv != null)
            {
                var fold = Windowed.FoldFaces(fv, blocks, roster); if (bad != null) fold["invalid"] = bad;
                // face pairing v1: code excludes, scores and picks; the model's ties and candidates are only candidates
                try { var pc = await PairFacesAsync(dir, src, fold, roster, used, outs["cast"] as JsonObject, outs["tags"] as JsonObject, gone, ct); if (pc > 0) errorLine($"{id}: face pairing changed {pc} face row(s)"); if (outs["cast"] is JsonObject co) Save(Path.Combine(dir, "cast.json"), co); }
                catch (Exception pe) when (!ct.IsCancellationRequested) { errorLine($"{id}: face pairing failed ({pe.Message}); the faces call's pick stands"); }
                foreach (var note in Windowed.GuardPicks(fold, pickN, pickPref)) errorLine($"{id}: portrait pick dropped: {note}");
                    foreach (var fr in (fold["faces"] as JsonArray ?? []).OfType<JsonObject>()) if (fr["face"] is JsonValue fx && fx.TryGetValue<int>(out var fn) && pickKept.TryGetValue(fn, out var kp)) PortraitRank.Remap(fr, kp);
                fold["pickWidth"] = cfg.PickWidth ?? 400;
                Save(Path.Combine(dir, "faces.json"), fold);
            }
        }
        if (StopAfterFaces) return Done("faces");   // describe run --to faces: a faces-only re-pick, nothing after it runs
        // critic: a setting, off by default (0.13.171); when on its problems only add rows to the problem record
        JsonObject dec;
        if (cfg.Critic == true) { var cr = await CallAsync("critic", "critic", DD, Windowed.ICritic(outs), dkey, null, ct); dec = Windowed.CriticDecision(cr); }
        else dec = new JsonObject { ["decision"] = "off" };
        Save(Path.Combine(dir, "critic.json"), dec);
        // problem record and repair (0.13.171): never a refusal; a 429 on the repair holds the upload like the fix-up's
        if (await ProblemsAsync(id, dir, res, ct, src) is { } held) return held;
        res["wakesAs"] = (outs["tags"]?["wakesAs"] as JsonObject) is { } wa ? (wa["roles"]?.DeepClone() ?? (wa["role"] is { } r1 ? new JsonArray(r1.DeepClone()) : null)) : null; res["cast"] = (outs["cast"]?["cast"] as JsonArray)?.Count ?? 0; res["critic"] = dec["decision"]?.DeepClone(); res["high"] = dec["high"]?.DeepClone();
        return Done("written");
    }
}
