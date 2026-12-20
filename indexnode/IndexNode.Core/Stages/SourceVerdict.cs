using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.220 (owner, 2026-12-19): classification moves from the upload to the source: "Classify is mainly about determining whether a particular channel is a drama source. Channels generally
/// contain a single type of content; playlists can be mixed." One AI call judges a source (or a few sources in one call) from its name, its description when the listing has one and a sample of its
/// member titles: <c>drama</c> (its uploads are decided by the rules alone, the trusted path), <c>not-drama</c> (the source is halted, its members never queued) or <c>mixed</c> (the per-upload classify as before).
/// Precedence: the owner's hand wins. <c>Trusted</c> (rules only) over <c>Halted</c> (stays halted) over the verdict.
/// </summary>
public static class SourceVerdict
{
    public const string Drama = "drama", NotDrama = "not-drama", Mixed = "mixed", AiGenerated = "ai";
    public const int SampleMax = 40, PromptBudget = 24_000, MinPlaylistReason = 12;
    /// <summary>What a node needs to ask: the prompt in, the model's JSON object and its name out. Set by the node that has an AI endpoint (null: no verdicts are asked).</summary>
    public static Func<string, CancellationToken, Task<(JsonObject Answer, string Model)>>? Ai { get; set; }

    public sealed class Result
    {
        public string Verdict { get; set; } = Mixed;
        public string Reason { get; set; } = "";
        public string? Model { get; set; }
        public int Sample { get; set; }
        public string? At { get; set; }
        /// <summary>The post-rule that capped the model's verdict, if any.</summary>
        public string? Cap { get; set; }
    }

    /// <summary>What the upload rows say about a source: uploads the per-upload classify accepted, uploads held as AI and uploads probed.</summary>
    public sealed record Facts(int Accepted, int AiHeld, int Probed);

    static readonly System.Text.RegularExpressions.Regex AiWording = new(@"(?<![A-Za-z])(AI|AIGC)(?![A-Za-z])|人工智能|AI生成", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The evidence cap (owner): a source with an upload the per-upload classify accepted is at most mixed (never not-drama); ai needs the probes to have held at least half of the probed uploads or explicit AI wording in the name, description or titles, else it is mixed. The model's reason is kept; <see cref="Result.Cap"/> names the rule.</summary>
    public static Result Cap(Result r, Item it)
    {
        var f = it.Facts; if (f == null) return r;
        if (r.Verdict == NotDrama && f.Accepted >= 1) { r.Verdict = Mixed; r.Cap = $"accepted: {f.Accepted} upload(s) accepted, not-drama capped to mixed"; }
        else if (r.Verdict == AiGenerated)
        {
            bool probes = f.Probed > 0 && f.AiHeld * 2 >= f.Probed;
            bool words = AiWording.IsMatch(it.Name) || (it.Description != null && AiWording.IsMatch(it.Description)) || it.Titles.Any(t => AiWording.IsMatch(t.Title));
            if (!probes && !words) { r.Verdict = Mixed; r.Cap = $"ai-evidence: held {f.AiHeld} of {f.Probed} probed and no AI wording, ai capped to mixed"; }
        }
        return r;
    }

    /// <summary>One source to judge.</summary>
    public sealed record Item(string Id, string Kind, string Name, string? Description, IReadOnlyList<(string Title, double? Duration)> Titles, string? Evidence = null, Facts? Facts = null);

    public static bool IsValid(string? v) => v is Drama or NotDrama or Mixed or AiGenerated;

    /// <summary>Up to <paramref name="max"/> titles: the newest half in listing order (newest first), then a spread across the rest of the list.</summary>
    public static List<(string Title, double? Duration)> Sample(IReadOnlyList<(string Title, double? Duration)> newestFirst, int max = SampleMax)
    {
        if (newestFirst.Count <= max) return newestFirst.ToList();
        int head = max / 2, rest = max - head; var res = newestFirst.Take(head).ToList(); int span = newestFirst.Count - head;
        for (int i = 0; i < rest; i++) res.Add(newestFirst[head + (int)((long)i * span / rest)]);
        return res;
    }

    static string Clean(string? s, int max) { var t = (s ?? "").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim(); return t.Length > max ? t[..max] : t; }

    /// <summary>The prompt for one call: every source with its sample. Sources are numbered by their id as given.</summary>
    public static string Prompt(IEnumerable<Item> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You judge whole YouTube sources (channels and playlists) for a catalogue of Chinese short dramas.");
        sb.AppendLine("OUR TARGET: complete Chinese short / vertical dramas (micro-dramas), usually uploaded as ONE full-length compilation of all episodes or as a few long parts (typically 1-3 hours); any language, dubbed ones count.");
        sb.AppendLine("NOT OUR TARGET: episodes of ordinary TV series from platform channels (YOUKU, Tencent/WeTV, Huanyu, MangoTV and the like), clips, recaps, trailers, highlights, variety shows, music.");
        sb.AppendLine("For each source below, decide from its name, its description (when given), the sample of its titles (newest first, then a spread; length in minutes) and the evidence lines (what the per-upload classify already decided for its uploads, and the AI-hold probe results) what kind of content it carries:");
        sb.AppendLine("- \"drama\": the source publishes our target (complete micro-dramas, whole or as long parts); the odd trailer or clip does not change that. Do NOT say drama for a source that mostly carries TV-series episodes, clips, recaps, trailers, highlights, variety or music, and do not say drama when the evidence shows most of its uploads were rejected as such.");
        sb.AppendLine("- \"ai\": the source publishes AI-generated short dramas. Look for AI signals: AI / AIGC / AI-generated / synthetic wording in titles or the description, and a high hold rate of the face + frame AI probes in the evidence. Judge by the signals, not by genre alone.");
        sb.AppendLine("- \"not-drama\": not a drama source at all (news, music, gaming, vlogs, commentary, reviews, kids, sports, slideshows, and so on).");
        sb.AppendLine("- \"mixed\": target dramas and other content (TV-series episodes, clips, recaps, ...) are both common, so each upload has to be judged on its own. Channels generally carry a single type of content; playlists can be mixed. When in doubt between drama and mixed, say mixed.");
        sb.AppendLine("Give a one-line reason of a few words that names the evidence.");
        sb.AppendLine();
        foreach (var it in items)
        {
            sb.AppendLine($"### source {it.Id} | {it.Kind} | {Clean(it.Name, 120)}");
            if (!string.IsNullOrWhiteSpace(it.Description)) sb.AppendLine("description: " + Clean(it.Description, 400));
            if (!string.IsNullOrWhiteSpace(it.Evidence)) sb.AppendLine(it.Evidence.TrimEnd());
            sb.AppendLine($"titles ({it.Titles.Count}; length | title):");
            foreach (var (t, dur) in it.Titles) sb.AppendLine($"{(dur is { } x ? $"{x / 60:F0} min" : "length unknown")} | {Clean(t, 140)}");
            sb.AppendLine();
        }
        sb.AppendLine("Answer with ONE JSON object: {\"sources\":[{\"id\":\"\",\"verdict\":\"drama|ai|not-drama|mixed\",\"reason\":\"one short line\"}]}, one entry per source, ids exactly as given.");
        return sb.ToString();
    }

    /// <summary>The answer, strictly: an entry per asked id with a valid verdict and a non-empty reason. Entries that do not fit are left out (and named in <paramref name="problems"/>); ids not asked for are ignored.</summary>
    public static Dictionary<string, Result> Parse(JsonObject answer, IReadOnlyCollection<string> asked, string? model, IReadOnlyDictionary<string, int> sampleSizes, IReadOnlyDictionary<string, string> kinds, string at, List<string>? problems = null)
    {
        var res = new Dictionary<string, Result>(StringComparer.Ordinal);
        if (answer["sources"] is not JsonArray arr) { problems?.Add("no \"sources\" array"); return res; }
        foreach (var o in arr.OfType<JsonObject>())
        {
            var id = o["id"]?.ToString();
            if (id == null || !asked.Contains(id)) continue;
            if (res.ContainsKey(id)) { problems?.Add($"{id}: answered twice"); continue; }
            var v = (o["verdict"] as JsonValue)?.TryGetValue<string>(out var vs) == true ? vs.Trim().ToLowerInvariant().Replace("not_drama", NotDrama).Replace("not drama", NotDrama) : null;
            var reason = Clean(o["reason"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : null, 200);
            if (!IsValid(v)) { problems?.Add($"{id}: verdict '{v}' is not drama, ai, not-drama or mixed"); continue; }
            if (reason.Length == 0) { problems?.Add($"{id}: no reason"); continue; }
            var r = new Result { Verdict = v!, Reason = reason, Model = model, Sample = sampleSizes.GetValueOrDefault(id), At = at };
            res[id] = Settle(r, kinds.GetValueOrDefault(id) ?? "channel");
        }
        foreach (var id in asked) if (!res.ContainsKey(id) && problems != null && !problems.Any(p => p.StartsWith(id + ":", StringComparison.Ordinal))) problems.Add($"{id}: not answered");
        return res;
    }

    /// <summary>The playlist default (owner): a playlist is mixed unless the verdict says drama with a clear reason (at least <see cref="MinPlaylistReason"/> characters).</summary>
    public static Result Settle(Result r, string kind)
    {
        if (kind == "playlist" && r.Verdict == Drama && r.Reason.Trim().Length < MinPlaylistReason) { r.Reason = "playlist without a clear reason for drama: " + r.Reason; r.Verdict = Mixed; }
        return r;
    }

    /// <summary>What happens to a source's uploads.</summary>
    public enum Effect { PerUpload, Rules, Halt }

    /// <summary>Precedence: the owner's Trusted (rules only), then the owner's Halted (stays halted), then the verdict: drama = rules only, not-drama = halt, mixed or none = the per-upload classify.</summary>
    public static Effect EffectOf(bool trusted, bool halted, string? verdict) =>
        trusted ? Effect.Rules : halted ? Effect.Halt : verdict switch { Drama => Effect.Rules, NotDrama => Effect.Halt, _ => Effect.PerUpload };

    /// <summary>Do this source's uploads skip the per-upload AI (the trusted path)? Trusted by the owner, or a drama verdict.</summary>
    public static bool SkipsAi(JobDescriptor j) => EffectOf(j.Trusted == true, false, j.Verdict) == Effect.Rules;

    /// <summary>The reason a not-drama source is halted with (the owner can resume it from the phone).</summary>
    public static string HaltReason(string reason) => "verdict: not-drama: " + reason.Trim();

    /// <summary>Puts a verdict on the source's job. False (nothing changed) when it already has one and <paramref name="redo"/> is false.</summary>
    public static bool Apply(JobDescriptor job, Result r, bool redo = false)
    {
        if (job.Verdict != null && !redo) return false;
        job.Verdict = r.Verdict; job.VerdictAt = r.At; job.VerdictReason = r.Reason; job.VerdictModel = r.Model; job.VerdictSample = r.Sample; job.VerdictCap = r.Cap; return true;
    }

    /// <summary>Asks for the verdicts of <paramref name="items"/>, several to a call (a call's prompt stays under <see cref="PromptBudget"/> characters); a call that fails or leaves a source out loses only those sources.</summary>
    public static async Task<(Dictionary<string, Result> Got, List<string> Problems)> AskAsync(Func<string, CancellationToken, Task<(JsonObject Answer, string Model)>> ai, IReadOnlyList<Item> items, string at, CancellationToken ct, int perCall = 6)
    {
        var got = new Dictionary<string, Result>(StringComparer.Ordinal); var problems = new List<string>();
        var batches = new List<List<Item>>(); var cur = new List<Item>(); int size = 0;
        foreach (var it in items)
        {
            int n = it.Titles.Sum(t => t.Title.Length + 14) + 600 + (it.Evidence?.Length ?? 0);
            if (cur.Count > 0 && (cur.Count >= perCall || size + n > PromptBudget)) { batches.Add(cur); cur = []; size = 0; }
            cur.Add(it); size += n;
        }
        if (cur.Count > 0) batches.Add(cur);
        foreach (var b in batches)
        {
            try
            {
                var (ans, model) = await ai(Prompt(b), ct);
                foreach (var kv in Parse(ans, b.Select(i => i.Id).ToList(), model, b.ToDictionary(i => i.Id, i => i.Titles.Count), b.ToDictionary(i => i.Id, i => i.Kind), at, problems)) got[kv.Key] = Cap(kv.Value, b.First(i => i.Id == kv.Key));
            }
            catch (Exception e) when (e is not OperationCanceledException) { problems.Add($"a call for {b.Count} source(s) ({b[0].Id}...) failed: {Redact.Sas(e.Message)}"); }
        }
        return (got, problems);
    }

    /// <summary>The listing's entries as the sample for one source.</summary>
    public static Item ItemOf(JobDescriptor job, IEnumerable<(string? Title, double? Duration)> newestFirst, string? description = null, string? evidence = null, Facts? facts = null) =>
        new(job.JobId, job.Kind ?? "channel", job.ChannelTitle ?? job.Name ?? job.JobId, description, Sample(newestFirst.Where(t => !string.IsNullOrWhiteSpace(t.Title)).Select(t => (t.Title!, t.Duration)).ToList()), evidence, facts);
}
