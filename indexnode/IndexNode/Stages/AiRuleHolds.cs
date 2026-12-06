using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.157 `indexnode ai rule-holds` (owner, 2026-12-06: "Yes, dry run first"): the two-probe rule (<see cref="AiRule"/>, live since 0.13.144) applied to the AI holds checked before it.
/// Taken: every AI hold (processing or full download queue, not final) whose upload has no verdict and no ai.rule, oldest hold first. For each, the check's own face probe runs on the upload's STORED
/// pre-check sample (<see cref="SampleFaces.ProbeAsync"/>: the same 60 frames, no YouTube, no download) and the rule decides with the record's frame score (ai.score of model ai-frames-v5; a score of
/// another model is not on the rule's scale and counts as no score, so its band is unsure). No stored sample: the upload stays held and is listed as "no sample".
/// Dry: reads only (the store is wrapped read-only by the command), counts and a local file per upload. Real: the record gets the rule fields as a live check writes them (rule, frameBand, faceBand, face,
/// flag), then release = verdict real by <see cref="AiReview.ProbesBy"/> (the holds released, <see cref="AiHold.SetVerdictAsync"/>, as the review pass does), ai = verdict ai by the same, held = left for the owner.
/// A verdict is never changed: an upload that has one (read again just before the write) is skipped.
/// </summary>
public sealed class AiRuleHolds(IStore store, Paths paths, PreCheckSettings settings, Func<string, CancellationToken, Task<AiFaceResult?>> faceOf)
{
    public const string NoSample = "no sample", Failed = "failed", By = "ai rule-holds";

    public sealed record Row(string Id, string Added, string? Title, string? Channel, string Kind, double? Face, int People, int Faces, string FaceBand, double? Frame, string? FrameModel, string FrameBand, string Result, double Seconds, string? Error);
    public sealed record Contradiction(string Id, string Result, string Over, string Key, string Other, string OtherVerdict);
    public sealed record Report(int Holds, int WithVerdict, int WithRule, int Candidates, int Release, int Ai, int Held, int NoSample, int Failed, int OtherFrameModel, int Released, int VerdictsSet, int RecordsWritten,
        List<Row> Rows, List<Contradiction> Contradictions, List<string> SkippedAtWrite);

    /// <summary>Is this verdict the owner's own (not one of the review pass or the probes)?</summary>
    public static bool OwnerVerdict(JsonObject? root)
    {
        if (AiHold.Verdict(root) == null) return false;
        var by = (string?)(root?["ai"] as JsonObject)?["verdictBy"];
        return by == null || (!by.StartsWith("probes:", StringComparison.Ordinal) && !by.StartsWith("ai-review:", StringComparison.Ordinal));
    }

    /// <summary>The model of the record's frame score: ai.model (a rescore writes it), else the check record's (precheck.ai.model); null: unknown.</summary>
    public static string? FrameModel(JsonObject? root) => (string?)(root?["ai"] as JsonObject)?["model"] ?? (string?)((root?["precheck"] as JsonObject)?["ai"] as JsonObject)?["model"];

    /// <summary>The rule's outcome for a face result and a frame score, exactly <see cref="AiRule.Decide(double?, double?, PreCheckSettings)"/>.</summary>
    public static string Decide(AiFaceResult face, double? frame, PreCheckSettings s) => AiRule.Decide(face.Score, frame, s);

    /// <summary>The face section a live check writes (PreCheck's ai.face).</summary>
    public static JsonObject FaceJson(AiFaceResult f, PreCheckSettings s) => new()
    {
        ["score"] = f.Score is { } fs ? Math.Round(fs, 4) : null, ["people"] = f.People, ["faces"] = f.Faces, ["model"] = f.Model,
        ["personScores"] = new JsonArray(f.PersonScores.Select(x => (JsonNode?)Math.Round(x, 3)).ToArray()), ["realBelow"] = s.AiFaceReal, ["aiFrom"] = s.AiFaceAi,
    };

    /// <summary>
    /// One run. <paramref name="ids"/>: only these uploads (still only if they are such holds). <paramref name="gap"/>: the least time from one upload's start to the next (--per-minute).
    /// <paramref name="all"/>: every upload record (the aggregate) and the processing queue's group joins, for the contradictions by channel and drama group; null: only the upload itself is checked.
    /// <paramref name="onRow"/>: each upload's row as soon as it is decided (the local output).
    /// </summary>
    public async Task<Report> RunAsync(JobQueue processing, JobQueue? download, bool dry, int limit, IReadOnlySet<string>? ids, TimeSpan gap, IReadOnlyDictionary<string, VideoJson.Doc?>? all, CancellationToken ct,
        Action<string>? say = null, Action<Row>? onRow = null)
    {
        var held = new List<(string Id, string Added)>();
        foreach (var q in new[] { processing, download })
        {
            if (q == null) continue;
            await q.PollAsync(ct);
            held.AddRange(q.Read(st => st.Subjects.Values.SelectMany(s => s.Entries.Values.Where(e => !e.Final && e.Hold == "ai").Select(e => (s.Id, e.Added))).ToList()));
        }
        var order = held.GroupBy(h => h.Id, StringComparer.Ordinal).Select(g => (Id: g.Key, At: g.Select(x => x.Added).Where(x => x.Length > 0).DefaultIfEmpty("").Min()!))
            .Where(x => ids == null || ids.Contains(x.Id)).OrderBy(x => x.At, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
        var docs = order.Count == 0 ? new Dictionary<string, VideoJson.Doc?>() : await VideoJson.ReadManyAsync(store, paths, order.Select(x => x.Id).ToList(), ct);
        int withVerdict = 0, withRule = 0; var cand = new List<(string Id, string At)>();
        foreach (var x in order)
        {
            var root = docs.GetValueOrDefault(x.Id)?.Root;
            if (AiHold.Verdict(root) != null) { withVerdict++; continue; }
            if ((string?)(root?["ai"] as JsonObject)?["rule"] != null) { withRule++; continue; }
            cand.Add(x);
        }
        var take = cand.Take(Math.Max(0, limit)).ToList();
        say?.Invoke($"ai rule-holds: {order.Count} AI hold(s){(ids != null ? " among the ids given" : "")}: {withVerdict} with a verdict, {withRule} with the rule already, {cand.Count} to judge; taking {take.Count}{(dry ? " (dry run)" : "")}");

        var rows = new List<Row>(); var skippedAtWrite = new List<string>(); int released = 0, verdicts = 0, records = 0; var at = processing.NowUtc();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int k = 0; k < take.Count; k++)
        {
            var (id, added) = take[k]; var t0 = sw.Elapsed;
            var root = docs.GetValueOrDefault(id)?.Root; var ai = root?["ai"] as JsonObject; var y = root?["youtube"] as JsonObject;
            string? model = FrameModel(root); double? raw = (double?)ai?["score"];
            double? frame = model == PreCheckSettings.AiModel ? raw : null;   // a score of another (or an unknown) model is not on the rule's scale: no score, band unsure
            string frameBand = AiRule.FrameBand(frame, settings);
            AiFaceResult? face = null; string? err = null;
            try { face = await faceOf(id, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { err = Redact.Sas(e.Message).Split('\n')[0]; }
            string result = err != null ? Failed : face == null ? NoSample : Decide(face, frame, settings);
            var row = new Row(id, added, (string?)y?["title"], (string?)y?["channel"], root?["download"] != null ? "processed" : "sampled", face?.Score, face?.People ?? 0, face?.Faces ?? 0,
                face == null ? AiRule.Unsure : AiRule.FaceBand(face.Score, settings), raw, model, frameBand, result, 0, err);
            if (!dry && face != null && err == null)
            {
                bool write = false;
                await VideoJson.UpdateAsync(store, paths, id, r =>
                {   // read again under the write: a verdict or a rule that arrived meanwhile wins
                    if (AiHold.Verdict(r) != null || (string?)(r["ai"] as JsonObject)?["rule"] != null) return;
                    if (r["ai"] is not JsonObject a) { VideoJson.SetAi(r, raw, true, "precheck"); a = (JsonObject)r["ai"]!; }
                    a["rule"] = result; a["frameBand"] = frameBand; a["faceBand"] = AiRule.FaceBand(face.Score, settings); a["face"] = FaceJson(face, settings);
                    a["flag"] = result != AiRule.Release; a["ruleBy"] = By; a["ruleAt"] = at; write = true;
                }, ct);
                if (!write) { skippedAtWrite.Add(id); say?.Invoke($"  {id}: a verdict or the rule arrived meanwhile: left as it is"); }
                else
                {
                    records++;
                    if (result is AiRule.Release or AiRule.Ai)
                    {
                        string why = FormattableString.Invariant($"two probes (rule-holds): faces {(face.Score is { } f ? f.ToString("0.00") : "none")} ({row.FaceBand}), frames {(frame is { } p ? p.ToString("0.00") : "none")} ({frameBand})");
                        var v = await AiHold.SetVerdictAsync(processing, download, store, paths, id, result == AiRule.Release ? "real" : "ai", why, AiReview.ProbesBy, false, ct);
                        verdicts++; if (v.Released.Count > 0) released++;
                    }
                }
            }
            row = row with { Seconds = Math.Round((sw.Elapsed - t0).TotalSeconds, 2) };
            rows.Add(row); onRow?.Invoke(row);
            if ((k + 1) % 25 == 0 || k + 1 == take.Count)
                say?.Invoke($"  {k + 1}/{take.Count}: {rows.Count(r => r.Result == AiRule.Release)} release, {rows.Count(r => r.Result == AiRule.Ai)} ai, {rows.Count(r => r.Result == AiRule.Held)} held, {rows.Count(r => r.Result == NoSample)} no sample, {rows.Count(r => r.Result == Failed)} failed; {sw.Elapsed.TotalMinutes:F1} min");
            var wait = gap - (sw.Elapsed - t0);
            if (k + 1 < take.Count && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        }
        var contra = Contradictions(rows, docs, all, processing);
        return new Report(order.Count, withVerdict, withRule, cand.Count, rows.Count(r => r.Result == AiRule.Release), rows.Count(r => r.Result == AiRule.Ai), rows.Count(r => r.Result == AiRule.Held),
            rows.Count(r => r.Result == NoSample), rows.Count(r => r.Result == Failed), rows.Count(r => r.FrameModel is { } m && m != PreCheckSettings.AiModel), released, verdicts, records, rows, contra, skippedAtWrite);
    }

    /// <summary>
    /// Where a release or ai disagrees with an owner verdict: on the upload itself (none expected: those are not taken), and, with <paramref name="all"/>, on another upload of the same channel
    /// (youtube.channelId, else channel) or the same drama group (the processing queue's group join: the upload a drama joins, or the drama itself). Held decides nothing and contradicts nothing.
    /// </summary>
    public static List<Contradiction> Contradictions(IReadOnlyList<Row> rows, IReadOnlyDictionary<string, VideoJson.Doc?> docs, IReadOnlyDictionary<string, VideoJson.Doc?>? all, JobQueue processing)
    {
        static string? Opposite(string result) => result == AiRule.Release ? "ai" : result == AiRule.Ai ? "real" : null;
        var res = new List<Contradiction>();
        foreach (var r in rows) if (Opposite(r.Result) is { } o && docs.GetValueOrDefault(r.Id)?.Root is { } root0 && OwnerVerdict(root0) && AiHold.Verdict(root0) == o) res.Add(new(r.Id, r.Result, "upload", r.Id, r.Id, o));
        if (all == null) return res;
        static string? Chan(JsonObject? root) => (string?)(root?["youtube"] as JsonObject)?["channelId"] is { Length: > 0 } c ? c : (string?)(root?["youtube"] as JsonObject)?["channel"] is { Length: > 0 } n ? "name:" + n : null;
        var joins = processing.Read(st => st.Subjects.Values.Where(s => s.JoinOf != null).ToDictionary(s => s.Id, s => s.JoinOf!, StringComparer.Ordinal));
        string? Group(string id, JsonObject? root)
        {
            if ((string?)(root?["precheck"] as JsonObject)?["groupId"] is { Length: > 0 } pg) return "check:" + pg;
            if (!joins.ContainsKey(id) && !joins.ContainsValue(id)) return null;
            var g = id; for (int i = 0; i < 8 && joins.TryGetValue(g, out var j) && j != g; i++) g = j; return "join:" + g;
        }
        var byChan = new Dictionary<string, List<(string Id, string V)>>(StringComparer.Ordinal); var byGroup = new Dictionary<string, List<(string Id, string V)>>(StringComparer.Ordinal);
        foreach (var (id, d) in all)
        {
            if (d?.Root is not { } root || !OwnerVerdict(root)) continue;
            var v = AiHold.Verdict(root)!;
            if (Chan(root) is { } c) (byChan.TryGetValue(c, out var l) ? l : byChan[c] = []).Add((id, v));
            if (Group(id, root) is { } gk) (byGroup.TryGetValue(gk, out var gl) ? gl : byGroup[gk] = []).Add((id, v));
        }
        foreach (var r in rows)
        {
            if (Opposite(r.Result) is not { } o) continue;
            var root = docs.GetValueOrDefault(r.Id)?.Root ?? all.GetValueOrDefault(r.Id)?.Root;
            if (Chan(root) is { } c && byChan.TryGetValue(c, out var cl)) foreach (var x in cl.Where(x => x.V == o && x.Id != r.Id)) res.Add(new(r.Id, r.Result, "channel", c, x.Id, x.V));
            if (Group(r.Id, root) is { } g && byGroup.TryGetValue(g, out var gl)) foreach (var x in gl.Where(x => x.V == o && x.Id != r.Id)) res.Add(new(r.Id, r.Result, "group", g, x.Id, x.V));
        }
        return res;
    }

    /// <summary>The local file of one upload (&lt;out&gt;/uploads/&lt;id&gt;.json) and its line in results.tsv.</summary>
    public static void WriteRow(string outDir, Row r)
    {
        var dir = Path.Combine(outDir, "uploads"); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, r.Id + ".json"), JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true }));
        static string F(double? x) => x is { } v ? v.ToString("0.0000", CultureInfo.InvariantCulture) : "";
        var tsv = Path.Combine(outDir, "results.tsv");
        lock (typeof(AiRuleHolds))
        {
            if (!File.Exists(tsv)) File.WriteAllText(tsv, "id\tresult\tface\tfaceBand\tpeople\tfaces\tframe\tframeModel\tframeBand\tkind\tadded\tseconds\tchannel\ttitle\terror\n");
            File.AppendAllText(tsv, string.Join('\t', r.Id, r.Result, F(r.Face), r.FaceBand, r.People, r.Faces, F(r.Frame), r.FrameModel ?? "", r.FrameBand, r.Kind, r.Added, r.Seconds.ToString("0.00", CultureInfo.InvariantCulture),
                Clean(r.Channel), Clean(r.Title), Clean(r.Error)) + "\n");
        }
        static string Clean(string? s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }
}
