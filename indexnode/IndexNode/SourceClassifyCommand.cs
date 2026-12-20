using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.220 <c>indexnode sources classify [--dry-run] [--limit N] [--ids &lt;file&gt;] [--redo] [--out-local &lt;dir&gt;]</c>: the source verdict (see <see cref="SourceVerdict"/>) for the sources that have none
/// (or every one with --redo). Several sources go in one AI call. A dry run (or --out-local) writes the verdicts to the output directory only and prints, per source, the verdict, the reason and how many of its
/// uploads the per-upload classify already accepted or rejected (the agreement check); nothing reaches the store or the table.
/// </summary>
public static class SourceClassifyCommand
{
    public sealed record Line(string Id, int Priority, string Kind, string Name, string Verdict, string Reason, int Sample, int Members, int Accepted, int Rejected, string Agreement);

    /// <summary>Per-upload classify's decisions on a source's members, from the download queue: rejected = failed with "classify: " (the length rule's "short" and the listing's "unavailable" left out), accepted = any other live entry.</summary>
    public static (int Accepted, int Rejected) Decisions(JobQueue queue, IEnumerable<string> memberIds) => queue.Read(st =>
    {
        int acc = 0, rej = 0;
        foreach (var id in memberIds)
        {
            if (st.Get(id)?.Entries.GetValueOrDefault("download") is not { } e) continue;
            if (e.State == Tags.Unclassified) continue;
            if (e.State == "failed") { var err = e.LastError ?? ""; if (err.StartsWith("classify: ", StringComparison.Ordinal) && !err.StartsWith("classify: short", StringComparison.Ordinal) && !err.StartsWith("classify: unavailable", StringComparison.Ordinal)) rej++; }
            else acc++;
        }
        return (acc, rej);
    });

    /// <summary>The evidence for the prompt: per-upload accepted / rejected, the top rejected kinds with up to 3 example titles each, and the AI holds (the face + frame probes) on the source's uploads.</summary>
    public static (string Text, SourceVerdict.Facts Facts) Evidence(JobQueue queue, IEnumerable<string> memberIds)
    {
        var rej = new Dictionary<string, List<string>>(StringComparer.Ordinal); int acc = 0, rejN = 0, aiHeld = 0, probed = 0;
        queue.Read(st =>
        {
            foreach (var id in memberIds)
            {
                var sub = st.Get(id); if (sub == null) continue;
                if (sub.Entries.Values.Any(e => e.Hold == "ai")) aiHeld++;
                if (sub.Entries.ContainsKey("process") || sub.Entries.ContainsKey("actors") || sub.Entries.ContainsKey("check")) probed++;
                if (sub.Entries.GetValueOrDefault("download") is not { } e || e.State == Tags.Unclassified) continue;
                if (e.State == "failed")
                {
                    var err = e.LastError ?? e.Job?.Reason ?? "";
                    if (err.StartsWith("classify: ", StringComparison.Ordinal) && !err.StartsWith("classify: short", StringComparison.Ordinal) && !err.StartsWith("classify: unavailable", StringComparison.Ordinal))
                    {
                        rejN++; var kind = err["classify: ".Length..].Split(' ', 2)[0].Trim(',', ':', ';');
                        if (!rej.TryGetValue(kind, out var l)) rej[kind] = l = [];
                        if (l.Count < 3 && e.Job?.Title is { Length: > 0 } t) l.Add(t.Length > 80 ? t[..80] : t);
                    }
                }
                else acc++;
            }
            return 0;
        });
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(acc + rejN == 0 ? "per-upload classify so far: no decisions yet" : $"per-upload classify so far: {acc} accepted, {rejN} rejected");
        foreach (var kv in rej.OrderByDescending(k => k.Value.Count).Take(4)) sb.AppendLine($"  rejected as \"{kv.Key}\": e.g. " + string.Join(" / ", kv.Value.Select(x => "\"" + x + "\"")));
        return (sb.ToString(), new SourceVerdict.Facts(acc, aiHeld, probed));
    }

    /// <summary>drama should mostly agree with accepted uploads, not-drama with rejected ones; mixed is not tested.</summary>
    public static string Agreement(string verdict, int acc, int rej) => acc + rej == 0 ? "no decisions yet" : verdict switch
    {
        SourceVerdict.Drama => rej * 4 <= acc + rej ? "agrees" : "DISAGREES (" + rej + " rejected)",
        SourceVerdict.NotDrama => acc * 4 <= acc + rej ? "agrees" : "DISAGREES (" + acc + " accepted)",
        _ => "mixed: per-upload decides",
    };

    public static async Task<int> RunAsync(Args a, NodeConfig cfg, IStore store, Paths paths, HttpClient http, JobQueue queue)
    {
        bool dry = a.Has("dry-run"), redo = a.Has("redo"); var outDir = a.Get("out-local");
        if (!dry && outDir == null && !a.Has("write")) throw new ArgumentException("sources classify [--dry-run] [--limit N] [--ids <file>] [--redo] [--out-local <dir>]: without --dry-run it writes the verdicts to the sources; add --write to mean it");
        var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable); Redact.Register(ai.Key);
        if (!ai.Configured) throw new InvalidOperationException("no AI endpoint (ai.* in the config or INDEXNODE_AI_* )");
        var model = ai.TextModel ?? throw new InvalidOperationException("no ai.text-model");
        var tab = (MediaTables.For(store) is { } t && t is not IWriteOnlyMediaTable ? t : null) ?? (string.IsNullOrWhiteSpace(cfg.MediaTableSas) ? null : new RestMediaTable(http, cfg.MediaTableSas)) ?? throw new InvalidOperationException("no media table (the members' titles are in it)");
        var chat = new AiClient(http, ai);
        Func<string, CancellationToken, Task<(JsonObject, string)>> ask = async (p, ct) => (await chat.JsonAsync(model, JsonValue.Create(p)!, "submit_source_verdicts", ct), model);

        await queue.PollAsync(default);
        var jobs = queue.Read(st => st.Subjects.Values.Where(s => s.Entries.ContainsKey("refresh") && s.Entries["refresh"].Job is not null).Select(s => (s.Id, Job: s.Entries["refresh"].Job!, Halted: SourceHalt.IsHalted(s.Entries["refresh"]))).ToList());
        var only = a.Get("ids") is { } idf ? File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToHashSet(StringComparer.Ordinal) : null;
        var todo = jobs.Where(j => (only == null || only.Contains(j.Id)) && (redo || j.Job.Verdict == null)).OrderByDescending(j => j.Job.Priority).ToList();
        if (a.Get("limit") is { } lim) todo = todo.Take(int.Parse(lim)).ToList();
        Console.Error.WriteLine($"sources classify: {todo.Count} source(s) of {jobs.Count} to judge with {model}{(dry ? " (dry run)" : "")}");

        var items = new List<SourceVerdict.Item>(); var members = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, job, _) in todo)
        {
            var known = (await SourceTable.ReadMembersAsync(tab, id, default)).Values.Where(k => !k.Gone && !k.IsUnavailable).OrderByDescending(k => k.Pub ?? k.FirstSeen ?? "", StringComparer.Ordinal).ToList();
            members[id] = known.Select(k => k.Id).ToList();
            if (known.Count == 0) { Console.Error.WriteLine($"{id}: no member rows; skipped"); continue; }
            var j2 = Sources.Clone(job); j2.JobId = id;
            { var ev = Evidence(queue, members[id]); items.Add(SourceVerdict.ItemOf(j2, known.Select(k => (k.Title, k.Duration)), null, ev.Text, ev.Facts)); }
        }
        var at = Protocol.NowUtc();
        var (got, problems) = await SourceVerdict.AskAsync(ask, items, at, default);
        foreach (var p in problems) Console.Error.WriteLine("problem: " + Redact.Sas(p));

        var lines = new List<Line>(); var res = new JsonObject();
        foreach (var (id, job, halted) in todo)
        {
            if (!got.TryGetValue(id, out var r)) continue;
            var (acc, rej) = Decisions(queue, members[id]); var ag = Agreement(r.Verdict, acc, rej);
            lines.Add(new Line(id, job.Priority, job.Kind ?? "", job.Name ?? job.ChannelTitle ?? id, r.Verdict, r.Reason, r.Sample, members[id].Count, acc, rej, ag));
            res[id] = JsonSerializer.SerializeToNode(new { r.Verdict, r.Reason, r.Model, r.Sample, r.At, r.Cap, aiHeld = r.AiHeld, aiProbed = r.AiProbed, job.Priority, job.Kind, name = job.Name, trusted = job.Trusted == true, halted, members = members[id].Count, accepted = acc, rejected = rej, agreement = ag });
            Console.WriteLine($"{id}  pri {job.Priority,4}  {job.Kind,-8}  {r.Verdict,-9}  {job.Name}  | {r.Reason}{(r.Cap != null ? " [cap " + r.Cap + "]" : "")}  | uploads {members[id].Count}, per-upload accepted {acc} rejected {rej}: {ag}");
        }
        if (outDir != null)
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "source-verdicts.json"), res.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Console.WriteLine("written to " + Path.GetFullPath(outDir));
        }
        Console.WriteLine($"{lines.Count} verdict(s): {lines.Count(l => l.Verdict == SourceVerdict.Drama)} drama, {lines.Count(l => l.Verdict == SourceVerdict.NotDrama)} not-drama, {lines.Count(l => l.Verdict == SourceVerdict.Mixed)} mixed; {problems.Count} problem(s); tokens in {chat.InputTokens}, out {chat.OutputTokens}");
        if (dry || outDir != null && !a.Has("write")) { Console.WriteLine("dry run: nothing written to the store or the table"); return 0; }

        // the real thing (--write): the verdict goes on each source's job; a not-drama one (not trusted, not already halted) is halted with the verdict as its reason
        var upd = new List<QLine>(); var halts = new List<(string Id, string Reason)>();
        foreach (var (id, job, halted) in todo)
        {
            if (!got.TryGetValue(id, out var r)) continue;
            var j = Sources.Clone(job); if (!SourceVerdict.Apply(j, r, redo)) continue;
            upd.Add(new QLine { T = "upd", S = id, Stage = "refresh", Job = j });
            if (r.Verdict == SourceVerdict.NotDrama && job.Trusted != true && !halted) halts.Add((id, SourceVerdict.HaltReason(r.Reason)));
        }
        foreach (var chunk in JobQueue.Chunks(upd, _ => 60)) await queue.AppendLinesAsync(chunk, default);
        var processing = await JobQueue.OpenAsync(store, paths, "cli", false, default);
        foreach (var (id, why) in halts)
        {
            var work = new JobQueue(store, paths.DownloadWork, "cli"); await work.LoadAsync(default);
            var rep = await SourceHalt.HaltAsync(queue, work, processing, id, members[id], why, false, default);
            Console.WriteLine($"{id}: halted ({rep.Download} download entr(ies) stopped)");
        }
        Console.WriteLine($"wrote {upd.Count} verdict(s), halted {halts.Count}");
        return 0;
    }

    /// <summary><c>indexnode sources verdict set &lt;id&gt; drama|mixed|not-drama --reason R [--dry-run]</c> (owner, 2026-12-19): the operator's verdict on a source, recorded as <c>verdictBy=operator</c>; the model never overwrites it (even with --redo). not-drama halts the source (its pending members are not claimed); drama or mixed from a verdict halt resumes it.</summary>
    public static async Task<int> SetAsync(Args a, IStore store, Paths paths, JobQueue queue)
    {
        var id = a.Positional.ElementAtOrDefault(2) ?? throw new ArgumentException("sources verdict set <id> drama|mixed|not-drama --reason R [--dry-run]");
        var v = a.Positional.ElementAtOrDefault(3); if (!SourceVerdict.IsValid(v)) throw new ArgumentException("the verdict is drama, mixed or not-drama");
        var reason = a.Get("reason"); if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("--reason is required");
        bool dry = a.Has("dry-run");
        await queue.PollAsync(default);
        var e = queue.Read(st => st.Entry(id, "refresh")); if (e?.Job is null) throw new ArgumentException($"{id} is not a source");
        var j = Sources.Clone(e.Job); var at = queue.NowUtc();
        j.Verdict = v; j.VerdictAt = at; j.VerdictReason = reason.Trim(); j.VerdictModel = null; j.VerdictSample = null; j.VerdictCap = null; j.VerdictBy = SourceVerdict.ByOperator;
        var mem = (await SourceMembers.ReadAsync(store, paths, id, default)).Members.Select(m => m.Id).ToList();
        bool halted = SourceHalt.IsHalted(e), ours = halted && (e.LastError?.Contains("verdict: not-drama") ?? false);
        Console.WriteLine($"{id} {j.Name}: {e.Job.Verdict ?? "(none)"} -> {v} by operator: {j.VerdictReason}");
        if (dry) { Console.WriteLine("dry run: nothing written"); return 0; }
        await queue.AppendLinesAsync([new QLine { T = "upd", S = id, Stage = "refresh", Job = j }], default);
        var processing = await JobQueue.OpenAsync(store, paths, "cli", false, default);
        if (v == SourceVerdict.NotDrama && j.Trusted != true && !halted)
        {
            var work = new JobQueue(store, paths.DownloadWork, "cli"); await work.LoadAsync(default);
            var rep = await SourceHalt.HaltAsync(queue, work, processing, id, mem, SourceVerdict.HaltReason(reason), false, default);
            Console.WriteLine($"halted ({rep.Download} download entr(ies) stopped)");
        }
        else if (v != SourceVerdict.NotDrama && ours)
        {
            var rep = await SourceHalt.ResumeAsync(queue, processing, id, mem, false, default);
            Console.WriteLine($"resumed ({rep.Download} download entr(ies) re-opened)");
        }
        return 0;
    }
}
