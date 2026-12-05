using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.120 the AI review (owner, 2026-12-01: "the probe nominates, the AI review decides"; drama-index designs/ai-review-stage.md).
/// Every AI hold without a verdict gets one contact sheet (8 frames of its stored sample, or of its stored frames, at their stored size; no title is sent) and two models judge it
/// independently, ten uploads per call. The same ai/real verdict from both is accepted; anything else goes to the arbiter. ai: the verdict is recorded and the hold stays.
/// real: the verdict is recorded and the hold is released (<see cref="AiHold.SetVerdictAsync"/>, the owner's own path). unsure, or no answer: no verdict; the record says
/// ai.review = "unsure" (or "no-pictures") and the upload stays held for the owner. The owner's verdict always replaces the review's.
/// Measured 2026-12-01 on 40 owner-judged uploads through hexad's gateway: DeepSeek + Haiku 5.5 agree on 26, all right; Sonnet on the other 14: 38 right, 0 wrong, 2 unsure in all.
/// </summary>
public sealed class AiReview(IStore store, Paths paths, Tools tools, IChat chat)
{
    public string[] Pair { get; init; } = ["DeepSeek-V4.1-Flash", "claude-haiku-5.5"];
    public string Arbiter { get; init; } = "claude-sonnet-5.5";
    /// <summary>0.13.144 (owner, 2026-12-04: the models "are essentially useless for determining AI versus real"): off by default, no model is asked. A hold whose record carries the
    /// two-probe rule (<see cref="AiRule"/>) is settled from it: rule ai = the verdict ai, by <see cref="ProbesBy"/>; rule held = left for the owner (ai.review "unsure").
    /// A hold without the rule (checked before 0.13.144) is left for the owner untouched. On: those go to the models as before.</summary>
    public bool UseModels { get; init; }
    public const string ProbesBy = "probes:" + AiFaceProbe.ModelId + "+" + PreCheckSettings.AiModel;
    public int PerCall { get; init; } = 10;
    /// <summary>Tests: the sheet of an upload without ffmpeg or a stored sample.</summary>
    public Func<string, CancellationToken, Task<byte[]?>>? SheetFor { get; init; }
    /// <summary>0.13.121: the holds this instance has already seen settled (a verdict, or left for the owner): a later pass of a long-running node reads only the records of holds it has not seen.</summary>
    readonly HashSet<string> settled = new(StringComparer.Ordinal);
    public const int Frames = 8, Columns = 4, MaxFrameWidth = 720, MinFrames = 4, JpegQuality = 82;

    public sealed record Case(string Upload, byte[] Sheet);
    /// <summary>Value: ai, real or unsure. By: "ai-review:deepseek+haiku" (the pair agreed) or "ai-review:sonnet" (the arbiter decided); Models: what each model said.</summary>
    public sealed record Verdict(string Upload, string Value, string By, string? Why, IReadOnlyDictionary<string, string?> Models);
    public sealed record Report(int Listed, int Taken, int NoPictures, int Ai, int Real, int Unsure, int Released, List<Verdict> Verdicts);

    /// <summary>The prompt of the 2026-11-30 / 2026-12-01 runs, the form without titles, word for word (scripts/ai_review_gateway.py).</summary>
    public static string Prompt(int n) => """
        You are reviewing __N__ short-drama uploads to decide, for each, whether the video is AI-GENERATED or REAL (filmed with human actors). This is a blind test of your judgement; work only from what is given here.

        Below is the manifest of the cases (case id, image file name) and one image per case. Each image is a contact sheet of 8 frames taken from across one video.

        For each case: read the manifest entry, look at the sheet, and decide:
        - `ai`: the footage is AI-generated video (synthetic people and scenes: generated faces that are too smooth or waxy, plastic skin, inconsistent faces or clothes between shots, malformed hands, melting or garbled background detail and text, painterly or game-render look where it claims to be live action).
        - `real`: live action filmed with human actors on real sets or locations (beauty filters, heavy make-up, colour grading and ordinary visual effects are still real).
        - `unsure`: you cannot tell from these frames. Use it honestly rather than guessing; say what would settle it.

        Give your results as a JSON array of __N__ objects, one per case, in case order: `{"case": "case-01", "verdict": "ai" | "real" | "unsure", "confidence": 0.0-1.0, "why": "<one short sentence naming what you saw>"}`.
        """.Replace("__N__", n.ToString());

    /// <summary>A model's short name in "by": deepseek, haiku, sonnet, ...; any other id as it is, lower case, without its provider prefix.</summary>
    public static string Short(string model)
    {
        var m = model.ToLowerInvariant(); m = m[(m.LastIndexOf('/') + 1)..];
        foreach (var k in new[] { "deepseek", "haiku", "sonnet", "opus", "qwen", "kimi" }) if (m.Contains(k)) return k;
        return new string(m.Where(c => char.IsLetterOrDigit(c) || c is '-' or '.').ToArray());
    }

    /// <summary>Leaves an upload for the owner: ai.review (and when). A sampled upload's record has no ai section yet (its score is only on the hold): the section is made with that score and the flag the hold stands for. False: it has a verdict.</summary>
    public static bool Mark(JsonObject root, string mark, string at, double? holdScore)
    {
        if (AiHold.Verdict(root) != null) return false;
        if (root["ai"] is not JsonObject ai) { VideoJson.SetAi(root, holdScore, true, "precheck"); ai = (JsonObject)root["ai"]!; }
        ai["review"] = mark; ai["reviewAt"] = at; return true;
    }

    /// <summary>The upload's contact sheet: 8 frames across its sample segments (or its stored frames), each at its stored size (at most 720 wide), 4 to a row, no text. Null: fewer than 4 frames could be read.</summary>
    public async Task<byte[]?> SheetAsync(string upload, CancellationToken ct)
    {
        SheetCommand.ISource? src = await SheetCommand.SampleSource.OpenAsync(store, paths, upload, tools, ct) is { } ss ? ss : await SheetCommand.FramesSource.OpenAsync(store, paths, upload, tools, ct);
        if (src == null) return null;
        await using var _ = src;
        var times = src is SheetCommand.SampleSource sm ? sm.Segments.SelectMany(s => SheetCommand.Spread(s.Start, s.End, Math.Max(1, Frames / sm.Segments.Count))).ToList()
            : SheetCommand.Spread(((SheetCommand.FramesSource)src).Duration * 0.03, ((SheetCommand.FramesSource)src).Duration * 0.97, Frames);
        var ims = new List<Rgb>(); var seen = new HashSet<double>();
        foreach (var t in times)
            if (await src.AtAsync(t, ct) is { } s && seen.Add(s.T)) ims.Add(s.Im.W > MaxFrameWidth ? Imaging.Resize(s.Im, MaxFrameWidth, Math.Max(1, (int)Math.Round((double)s.Im.H * MaxFrameWidth / s.Im.W))) : s.Im);
        return ims.Count < MinFrames ? null : Imaging.EncodeJpeg(Grid(ims), JpegQuality);
    }

    /// <summary>A plain grid (the first frame's size for every cell, 4 columns, dark background): what the models were measured on.</summary>
    public static Rgb Grid(IReadOnlyList<Rgb> ims)
    {
        int w = ims[0].W, h = ims[0].H, rows = (ims.Count + Columns - 1) / Columns; var o = Rgb.Blank(Columns * w, rows * h, 20);
        for (int k = 0; k < ims.Count; k++)
        {
            var im = ims[k].W == w && ims[k].H == h ? ims[k] : Imaging.Resize(ims[k], w, h); int x0 = (k % Columns) * w, y0 = (k / Columns) * h;
            for (int y = 0; y < h; y++) Buffer.BlockCopy(im.Data, y * w * 3, o.Data, ((y0 + y) * o.W + x0) * 3, w * 3);
        }
        return o;
    }

    /// <summary>One model over the cases, <see cref="PerCall"/> per call. A call that fails (a content filter, a timeout) or leaves cases out is asked again one case at a time; what is still missing has no entry.</summary>
    public async Task<Dictionary<string, (string Verdict, string? Why)>> AskAsync(string model, IReadOnlyList<Case> cases, CancellationToken ct, Action<string>? say = null)
    {
        var res = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        for (int i = 0; i < cases.Count; i += PerCall)
        {
            var part = cases.Skip(i).Take(PerCall).ToList();
            var got = await CallAsync(model, part, ct, say);
            foreach (var kv in got) res[kv.Key] = kv.Value;
            var missing = part.Where(c => !got.ContainsKey(c.Upload)).ToList();
            if (missing.Count > 0 && part.Count > 1)
                foreach (var c in missing)
                    foreach (var kv in await CallAsync(model, [c], ct, say)) res[kv.Key] = kv.Value;
        }
        return res;
    }

    async Task<Dictionary<string, (string, string?)>> CallAsync(string model, IReadOnlyList<Case> part, CancellationToken ct, Action<string>? say)
    {
        var res = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        string Name(int k) => $"case-{k + 1:D2}";
        var manifest = new JsonArray(part.Select((c, k) => (JsonNode?)new JsonObject { ["case"] = Name(k), ["image"] = Name(k) + ".jpg" }).ToArray());
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = Prompt(part.Count) + "\n\nManifest:\n" + manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) } };
        for (int k = 0; k < part.Count; k++)
        {
            content.Add(new JsonObject { ["type"] = "text", ["text"] = Name(k) + ":" });
            content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(part[k].Sheet) } });
        }
        string answer;
        try { answer = await chat.ChatAsync(model, content, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { say?.Invoke($"ai-review: {model}: a call of {part.Count} failed: {Redact.Sas(e.Message).Split('\n')[0]}"); return res; }
        foreach (var (name, verdict, why) in Parse(answer))
        {
            int k = int.TryParse(name.AsSpan(name.LastIndexOf('-') + 1), out var n) ? n - 1 : -1;
            if (k >= 0 && k < part.Count && verdict is "ai" or "real" or "unsure") res[part[k].Upload] = (verdict, why);
        }
        return res;
    }

    /// <summary>The verdict objects of an answer: its JSON array, or, when there is none, every {"case": ...} object in the text.</summary>
    public static List<(string Case, string Verdict, string? Why)> Parse(string answer)
    {
        var res = new List<(string, string, string?)>();
        void Take(JsonNode? o) { if (o is JsonObject j && (string?)j["case"] is { } c && (j["verdict"] as JsonValue)?.TryGetValue<string>(out var v) == true) res.Add((c, v.Trim().ToLowerInvariant(), (j["why"] as JsonValue)?.TryGetValue<string>(out var w) == true ? w : null)); }
        var m = Regex.Match(answer, @"\[.*\]", RegexOptions.Singleline);
        if (m.Success) try { foreach (var o in JsonNode.Parse(m.Value) as JsonArray ?? []) Take(o); } catch (JsonException) { res.Clear(); }
        if (res.Count == 0)
            foreach (Match o in Regex.Matches(answer, "\\{[^{}]*\"case\"[^{}]*\\}", RegexOptions.Singleline))
                try { Take(JsonNode.Parse(o.Value)); } catch (JsonException) { }
        return res;
    }

    /// <summary>The scheme: the pair independently; the same ai/real verdict from both is accepted; everything else to the arbiter; what the arbiter does not settle is unsure.</summary>
    public async Task<List<Verdict>> JudgeAsync(IReadOnlyList<Case> cases, CancellationToken ct, Action<string>? say = null)
    {
        var asked = await Task.WhenAll(Pair.Select(m => AskAsync(m, cases, ct, say)));
        string pairBy = "ai-review:" + string.Join("+", Pair.Select(Short)), arbBy = "ai-review:" + Short(Arbiter);
        var open = cases.Where(c => !(asked.All(a => a.TryGetValue(c.Upload, out var v) && v.Verdict is "ai" or "real") && asked.Select(a => a[c.Upload].Verdict).Distinct().Count() == 1)).ToList();
        var arb = open.Count == 0 ? new() : await AskAsync(Arbiter, open, ct, say);
        var openIds = open.Select(c => c.Upload).ToHashSet(StringComparer.Ordinal); var res = new List<Verdict>();
        foreach (var c in cases)
        {
            var models = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (int k = 0; k < Pair.Length; k++) models[Short(Pair[k])] = asked[k].TryGetValue(c.Upload, out var pv) ? pv.Verdict : null;
            if (!openIds.Contains(c.Upload)) { var a = asked[^1][c.Upload]; res.Add(new Verdict(c.Upload, a.Verdict, pairBy, a.Why, models)); continue; }
            models[Short(Arbiter)] = arb.TryGetValue(c.Upload, out var av) ? av.Verdict : null;
            res.Add(av.Verdict is "ai" or "real" ? new Verdict(c.Upload, av.Verdict, arbBy, av.Why, models) : new Verdict(c.Upload, "unsure", arbBy, av.Why, models));
        }
        return res;
    }

    /// <summary>
    /// One pass: the AI holds without a verdict that were not left as unsure before (<paramref name="again"/>: those too), oldest hold first, at most <paramref name="limit"/>;
    /// their sheets (<paramref name="gap"/> between uploads: the sample reads are about 5 store operations each), the verdicts, and the writes. Dry: reads and model calls, no write.
    /// </summary>
    public async Task<Report> RunAsync(JobQueue processing, JobQueue? download, int limit, bool again, bool dry, TimeSpan gap, CancellationToken ct, Action<string>? say = null)
    {
        var held = new List<(string Id, string Added, double? Score)>();
        foreach (var q in new[] { processing, download })
        {
            if (q == null) continue;
            await q.PollAsync(ct);
            held.AddRange(q.Read(st => st.Subjects.Values.SelectMany(s => s.Entries.Values.Where(e => !e.Final && e.Hold == "ai").Select(e => (s.Id, e.Added, e.HoldAiScore))).ToList()));
        }
        var scoreOf = held.GroupBy(h => h.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(x => x.Score).FirstOrDefault(x => x != null), StringComparer.Ordinal);
        var order = held.GroupBy(h => h.Id, StringComparer.Ordinal).Select(g => (Id: g.Key, At: g.Select(x => x.Added).Where(x => x.Length > 0).DefaultIfEmpty("").Min()!)).OrderBy(x => x.At, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
        if (!again) lock (settled) order = order.Where(x => !settled.Contains(x.Id)).ToList();
        var docs = order.Count == 0 ? new Dictionary<string, VideoJson.Doc?>() : await VideoJson.ReadManyAsync(store, paths, order.Select(x => x.Id).ToList(), ct);
        lock (settled) foreach (var x in order) if (docs.GetValueOrDefault(x.Id)?.Root is { } r0 && (AiHold.Verdict(r0) != null || (string?)(r0["ai"] as JsonObject)?["review"] != null)) settled.Add(x.Id);
        var todo = order.Where(x => docs.GetValueOrDefault(x.Id)?.Root is { } r && AiHold.Verdict(r) == null && (again || (string?)(r["ai"] as JsonObject)?["review"] == null)).Select(x => x.Id).ToList();
        // 0.13.144: the holds whose record carries the two-probe rule are settled from it (no sheet, no model call)
        JsonObject? AiOf(string id) => docs.GetValueOrDefault(id)?.Root?["ai"] as JsonObject;
        var ruled = todo.Where(id => (string?)AiOf(id)?["rule"] is AiRule.Ai or AiRule.Held).Take(Math.Max(0, limit)).ToList();
        var noModels = new Dictionary<string, string?>();
        var byRule = ruled.Select(id =>
        {
            var ai = AiOf(id)!; double? face = (double?)(ai["face"] as JsonObject)?["score"], frame = (double?)ai["score"];
            string why = FormattableString.Invariant($"two probes: faces {(face is { } f ? f.ToString("0.00") : "none")} ({(string?)ai["faceBand"] ?? "unsure"}), frames {(frame is { } p ? p.ToString("0.00") : "none")} ({(string?)ai["frameBand"] ?? "unsure"})");
            return new Verdict(id, (string?)ai["rule"] == AiRule.Ai ? "ai" : "unsure", ProbesBy, why, noModels);
        }).ToList();
        var rest = todo.Where(id => (string?)AiOf(id)?["rule"] is not (AiRule.Ai or AiRule.Held)).ToList();
        if (!UseModels) lock (settled) foreach (var id in rest) settled.Add(id);   // no rule in the record and no model to ask: it waits for the owner; not read again by this node
        var take = UseModels ? rest.Take(Math.Max(0, limit - ruled.Count)).ToList() : new List<string>(); var cases = new List<Case>(); var noPics = new List<string>();
        foreach (var id in take)
        {
            byte[]? sheet = null;
            try { sheet = SheetFor != null ? await SheetFor(id, ct) : await SheetAsync(id, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { say?.Invoke($"ai-review: {id}: no sheet: {Redact.Sas(e.Message).Split('\n')[0]}"); }
            if (sheet == null) noPics.Add(id); else cases.Add(new Case(id, sheet));
            if (gap > TimeSpan.Zero) await Task.Delay(gap, ct);
        }
        var verdicts = byRule.Concat(cases.Count == 0 ? [] : await JudgeAsync(cases, ct, say)).ToList();
        int released = 0; var at = processing.NowUtc();
        if (!dry)
        {
            foreach (var v in verdicts.Where(v => v.Value is "ai" or "real"))
            {
                var why = string.IsNullOrWhiteSpace(v.Why) ? null : v.Why.Trim()[..Math.Min(200, v.Why.Trim().Length)];
                var r = await AiHold.SetVerdictAsync(processing, download, store, paths, v.Upload, v.Value, why, v.By, false, ct);
                if (r.Released.Count > 0) released++;
            }
            foreach (var (id, mark) in verdicts.Where(v => v.Value == "unsure").Select(v => (v.Upload, "unsure")).Concat(noPics.Select(id => (id, "no-pictures"))))
                await VideoJson.UpdateAsync(store, paths, id, root => Mark(root, mark, at, scoreOf.GetValueOrDefault(id)), ct);
        }
        if (!dry) lock (settled) { foreach (var v in verdicts) settled.Add(v.Upload); foreach (var id in noPics) settled.Add(id); }
        return new Report(todo.Count, take.Count + ruled.Count, noPics.Count, verdicts.Count(v => v.Value == "ai"), verdicts.Count(v => v.Value == "real"), verdicts.Count(v => v.Value == "unsure"), released, verdicts);
    }
}
