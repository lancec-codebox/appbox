using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// indexnode classify set | list | requeue: the owner's handles on the classify job (0.9.1).
/// A stored decision (classify/&lt;id&gt;.json) always wins over the rules, so set is final until set again.
/// </summary>
public static class ClassifyCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() == "whatif") return await WhatIfAsync(a);
        var (_, store, paths, http) = Commands.Open(a); using var _h = http;
        var queue = await JobQueue.OpenAsync(store, paths, "cli", true, default);   // 0.13.26: the full download queue
        var sub = a.Positional.FirstOrDefault();
        switch (sub)
        {
            case "set":
            {
                const string use = "classify set <videoId> drama|not [--reason R]   (an id starting with '-': --video=<id> drama, or: classify set drama -- <id>)";
                var rest = a.Positional.Skip(1).ToList(); string? id, verdict;
                if (a.Get("ids") is { } idf)
                {   // 0.13.74: one verdict for every id of a file (the owner's picks); --dry-run counts only
                    var list = File.ReadAllLines(idf).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')).Distinct().ToList(); verdict = rest.FirstOrDefault() ?? throw new ArgumentException("classify set --ids=<file> drama|not");
                    if (a.Has("dry-run")) { Console.WriteLine($"[dry run] {list.Count} id(s) would be set {verdict}; known to the download queue: {list.Count(x => queue.Read(st => st.Get(x)) != null)}"); return 0; }
                    int n = 0; foreach (var x in list) { Console.WriteLine(await SetAsync(store, queue, paths, x, verdict, a.Get("reason"), DateTimeOffset.UtcNow, default)); n++; }
                    Console.WriteLine($"{n} id(s) set {verdict}"); return 0;
                }
                if (a.Get("video") is { } vid) { id = vid; verdict = rest.FirstOrDefault(); }
                else if (rest.Count > 0 && rest[0].ToLowerInvariant() is "drama" or "not" && rest.Count > 1) { verdict = rest[0]; id = rest[1]; }   // after "--" the id comes last
                else { id = rest.ElementAtOrDefault(0); verdict = rest.ElementAtOrDefault(1); }
                if (id == null || verdict == null) throw new ArgumentException(use);
                Console.WriteLine(await SetAsync(store, queue, paths, id, verdict, a.Get("reason"), DateTimeOffset.UtcNow, default));
                return 0;
            }
            case "list":
            {
                if (!a.Has("rejected")) throw new ArgumentException("classify list --rejected [--since 1d]");
                var since = RefreshStage.ParseEvery(a.Get("since") ?? "1d");
                var rows = Rejected(queue, DateTimeOffset.UtcNow - since);
                foreach (var r in rows) Console.WriteLine(r);
                Console.WriteLine($"{rows.Count} rejected since {a.Get("since") ?? "1d"} ago (overrule one with: indexnode classify set <videoId> drama)");
                return 0;
            }
            case "requeue":
            {
                var source = a.Get("source") ?? throw new ArgumentException("classify requeue --source <id>");
                int n = await RequeueSourceAsync(queue, source, default);
                Console.WriteLine($"{n} pending download(s) of {source} set back to unclassified (stored decisions still apply)");
                return 0;
            }
            default: throw new ArgumentException("classify set <videoId> drama|not [--reason R] | list --rejected [--since 1d] | requeue --source <id>");
        }
    }

    /// <summary>The singleton's counters for the UTC day of <paramref name="now"/> (zero when it has not run today).</summary>
    public static (string Day, int Classified, int Rejected) Today(JobQueue queue, DateTimeOffset now)
    {
        var day = Protocol.Utc(now)[..10];
        var j = queue.Read(st => st.Entry(ClassifyJobs.Subject, "classify")?.Job);
        return j != null && j.CountDay == day ? (day, j.Classified ?? 0, j.Rejected ?? 0) : (day, 0, 0);
    }

    /// <summary>Writes the decision (by "owner") and sets the download entry: drama -> pending, not -> failed + permanent. An entry that is running or done is left alone and said so.</summary>
    /// <summary>`classify whatif --in entries.json --out decisions.json [--ai-text-model M]` (owner, 2026-11-29: "do a what-if and cross-check the results"): the AI part of classify on a list of
    /// uploads ([{id, title, duration, channelName}]), in the stage's own batches and prompt (<see cref="ClassifyStage.AskAsync"/>), with nothing written anywhere but the output file.</summary>
    public static async Task<int> WhatIfAsync(Args a)
    {
        var inFile = a.Get("in") ?? throw new ArgumentException("classify whatif --in <entries.json> --out <decisions.json>"); var outFile = a.Get("out") ?? throw new ArgumentException("--out");
        var cfg = NodeConfig.Load(); var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable); Redact.Register(ai.Key);
        if (!ai.Configured) throw new InvalidOperationException("no AI endpoint");
        var model = ai.TextModel ?? throw new InvalidOperationException("no ai.text-model");
        var entries = System.Text.Json.JsonSerializer.Deserialize<List<ClassifyEntry>>(File.ReadAllText(inFile), Protocol.Json) ?? [];
        if (a.Get("ai-reasoning") is { } re) AiClient.Reasoning = re;   // none | high | max
        int par = a.Get("parallel") is { } pp ? Math.Max(1, int.Parse(pp)) : 1, size = a.Get("batch") is { } bb ? Math.Max(1, int.Parse(bb)) : ClassifyStage.AiBatch;
        using var http = Commands.NewHttp(); var client = new AiClient(http, ai);
        var res = new System.Text.Json.Nodes.JsonObject(); int missing = 0; var sw = System.Diagnostics.Stopwatch.StartNew();
        var gate = new SemaphoreSlim(par); var tasks = new List<Task>(); var lk = new object();
        for (int i0 = 0; i0 < entries.Count; i0 += size)
        {
            int i = i0; var batch = entries.Skip(i).Take(size).ToList(); await gate.WaitAsync();
            tasks.Add(Task.Run(async () => { try {
            try
            {
                var (got, miss) = await ClassifyStage.AskAsync(client, model, null, batch, default);
                lock (lk) { foreach (var kv in got) res[kv.Key] = kv.Value.DeepClone(); missing += miss.Count; }
            }
            catch (Exception e) when (e is not OperationCanceledException) { Console.Error.WriteLine($"batch {i / size}: {Redact.Sas(e.Message)}"); lock (lk) foreach (var x in batch) res[x.Id] = new System.Text.Json.Nodes.JsonObject { ["error"] = Redact.Sas(e.Message) }; }
            Console.Error.WriteLine($"{Math.Min(i + size, entries.Count)}/{entries.Count} ({sw.Elapsed.TotalSeconds:F0}s)");
            } finally { gate.Release(); } }));
        }
        await Task.WhenAll(tasks);
        File.WriteAllText(outFile, res.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Console.WriteLine($"classify whatif ({model}, reasoning {AiClient.Reasoning ?? "default"}, batch {size} x {par} in parallel): {entries.Count} uploads, {res.Count} answered, {missing} left out by the AI, {sw.Elapsed.TotalSeconds:F0}s -> {outFile}");
        return 0;
    }

    public static async Task<string> SetAsync(IStore store, JobQueue queue, Paths paths, string id, string verdict, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        bool drama = verdict.ToLowerInvariant() switch { "drama" => true, "not" => false, _ => throw new ArgumentException("verdict must be drama or not") };
        if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]{11}$")) throw new ArgumentException($"'{id}' is not a video id");
        var at = Protocol.Utc(now);
        await queue.PollAsync(ct);
        var e = queue.Read(st => st.Entry(id, "download"));
        var d = e?.Job;
        var why = string.IsNullOrWhiteSpace(reason) ? "set by the owner" : reason.Trim();
        if (e == null || d == null)
        {
            if (!drama)
            {
                var ng = JobDescriptor.NewDownload($"https://www.youtube.com/watch?v={id}", 480, null); ng.JobId = id; ng.AddedAt = at;
                await queue.AppendLinesAsync([QLine.Add(id, "download", ng, at, 0, null, Tags.Unclassified), ClassifyJobs.Decision(id, ng, false, "not-drama", why, at)], ct);
                return $"{id}: not a drama; recorded as a failed (permanent) download entry";
            }
            var nd = JobDescriptor.NewDownload($"https://www.youtube.com/watch?v={id}", 480, null); nd.JobId = id; nd.AddedAt = at;
            await queue.AppendLinesAsync([QLine.Add(id, "download", nd, at)], ct);
            return $"{id}: drama; download entry created (pending)";
        }
        var state = e.State;
        bool classifyFailed = state == "failed" && d.Reason?.StartsWith("classify:", StringComparison.Ordinal) == true;
        if (state is not (Tags.Unclassified or "pending") && !classifyFailed) return $"{id}: the download is {state}, left alone (no decision recorded)";
        if (drama)
        {
            d.Reason = null; d.LastError = null; d.Permanent = null; d.FinishedAt = null; d.Attempts = 0;
            await queue.AppendLinesAsync([new QLine { T = "retry", S = id, Stage = "download", Job = d, Due = at, At = at }], ct);
            return $"{id}: drama; download pending";
        }
        await queue.AppendLinesAsync([ClassifyJobs.Decision(id, d, false, "not-drama", why, at)], ct);
        return $"{id}: not a drama; download failed (permanent)";
    }

    /// <summary>The rejections since <paramref name="since"/>, newest first, one line each with the reason (from the queue's memory).</summary>
    public static List<string> Rejected(JobQueue queue, DateTimeOffset since)
    {
        var from = Protocol.Utc(since);
        return queue.Read(st => st.Subjects.Values.Where(s => s.Entries.TryGetValue("download", out var e) && e.State == "failed" && e.Job?.Reason?.StartsWith("classify:", StringComparison.Ordinal) == true && string.CompareOrdinal(e.FinishedAt ?? "", from) >= 0)
            .Select(s => (At: s.Entries["download"].FinishedAt ?? "", Line: $"{s.Id}  {s.Entries["download"].FinishedAt}  {s.Entries["download"].Job!.ChannelName ?? "?"}  \"{s.Entries["download"].Job!.Title ?? "?"}\"  {s.Entries["download"].Job!.Reason}")).ToList())
            .OrderByDescending(r => r.At, StringComparer.Ordinal).Select(r => r.Line).ToList();
    }

    /// <summary>Sets the pending (not running) downloads of a source back to unclassified and makes sure the singleton exists. Returns how many.</summary>
    public static async Task<int> RequeueSourceAsync(JobQueue queue, string source, CancellationToken ct)
    {
        await queue.PollAsync(ct);
        var ids = queue.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null && s.Entries.TryGetValue("download", out var e) && e.State == "pending" && (e.Job?.Source == source || e.Job?.Sources?.Contains(source) == true)).Select(s => s.Id).ToList());
        if (ids.Count == 0) return 0;
        await queue.AppendLinesAsync(ids.Select(id => new QLine { T = "cls", S = id, Stage = "download", State = Tags.Unclassified }).ToList(), ct);
        await ClassifyJobs.EnsureSingletonAsync(queue, ct);
        return ids.Count;
    }
}
