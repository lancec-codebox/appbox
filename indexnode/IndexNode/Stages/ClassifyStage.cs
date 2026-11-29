using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// Which channel uploads are dramas worth downloading (owner, 2026-11-14). The downloader's watch job lists a channel and hands its new uploads
/// here; any node with an AI endpoint decides: a stored decision first, then the length rule (shorter than MinMinutes is never a drama, no AI),
/// then one AI call per batch. Each decision is stored as classify/&lt;id&gt;.json and never asked again; candidates get download jobs.
/// A node without an AI endpoint passes the job on without spending an attempt.
/// <para>0.9.1: every new download job starts <c>unclassified</c> and the singleton job <c>classify/all</c> decides them in batches
/// (<see cref="RunAllAsync"/>); the per-channel jobs above are the old form and still run once.</para>
/// </summary>
public sealed class ClassifyStage(IStore store, Func<DateTimeOffset>? clock = null) : IStageHandler
{
    /// <summary>0.13.108 (owner, 2026-11-29: "less than an hour is excluded"): was 20.</summary>
    public const int MinMinutes = 60, AiBatch = 40, MaxPerRun = 400;
    /// <summary>0.13.108: uploads in one AI call (env INDEXNODE_CLASSIFY_BATCH, default 40) and AI calls at once (INDEXNODE_CLASSIFY_PARALLEL, default 4).</summary>
    public static int Batch = int.TryParse(Environment.GetEnvironmentVariable("INDEXNODE_CLASSIFY_BATCH"), out var cb0) && cb0 > 0 ? cb0 : AiBatch;
    public static int Parallel = int.TryParse(Environment.GetEnvironmentVariable("INDEXNODE_CLASSIFY_PARALLEL"), out var cp0) && cp0 > 0 ? cp0 : 4;
    /// <summary>The singleton is due again this long after a run that left nothing unclassified.</summary>
    public static readonly TimeSpan IdleEvery = TimeSpan.FromMinutes(10), FailedEvery = TimeSpan.FromMinutes(5);
    /// <summary>0.13.112: the longest one AI call may take (env INDEXNODE_CLASSIFY_CALL_TIMEOUT, seconds; default 180). A timed-out call is a failed call: its batch stays for a later run.</summary>
    public static TimeSpan CallTimeout = TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("INDEXNODE_CLASSIFY_CALL_TIMEOUT"), out var ctt) && ctt > 0 ? ctt : 180);
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    /// <summary>The AI for classification (chat + model), or null when this node has none.</summary>
    public Func<(IChat Chat, string Model)?> Ai { get; init; } = () => null;

    public const int MaxMisses = 3, RetryBatch = 10;

    /// <summary>0.10.1: the AI sometimes leaves an upload out of its answer. Takes every decision it did return, asks again for only the missing ones in a smaller batch (<see cref="RetryBatch"/>), then one at a time. What is still missing comes back in <c>missing</c>; nothing here fails the job for an omission (a failed call of the first ask still throws: the AI is down, the job retries).</summary>
    public static async Task<(Dictionary<string, JsonObject> Got, List<ClassifyEntry> Missing)> AskAsync(IChat chat, string model, string? channel, List<ClassifyEntry> batch, CancellationToken ct)
    {
        var got = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var remaining = batch.ToList(); int last = int.MaxValue; bool first = true;
        foreach (var size in new[] { batch.Count, RetryBatch, 1 })
        {
            if (remaining.Count == 0) break;
            if (!first && size >= last) continue;
            for (int i = 0; i < remaining.Count; i += size)
            {
                var part = remaining.Skip(i).Take(size).ToList();
                try
                {
                    // 0.13.112: one AI call gets CallTimeout (2026-11-29: a call to the gateway hung 20 min under the HTTP client's 30-min timeout while the lease kept the job alive)
                    using var call = CancellationTokenSource.CreateLinkedTokenSource(ct); call.CancelAfter(CallTimeout);
                    JsonObject res;
                    try { res = await chat.JsonAsync(model, JsonValue.Create(Prompt(channel, part))!, "submit_classification", call.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"the AI call for {part.Count} upload(s) took longer than {CallTimeout.TotalSeconds:F0} s"); }
                    foreach (var o in ((res["videos"] as JsonArray) ?? []).OfType<JsonObject>().Where(o => o["id"] != null))
                        if (part.Any(p => p.Id == o["id"]!.ToString())) got.TryAdd(o["id"]!.ToString(), o);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (first && IsFiltered(e)) { Log.Info($"classify: the AI endpoint's content filter blocked the answer for {part.Count} upload(s); asking in smaller batches"); }   // 0.13.110
                catch (Exception e) when (!first) { Log.Info($"classify: asking again for {part.Count} left-out upload(s) failed ({Short(e.Message)})"); }
            }
            remaining = batch.Where(e => !got.ContainsKey(e.Id)).ToList(); last = size; first = false;
            if (remaining.Count > 0) Log.Info($"classify: the AI left out {remaining.Count} of {batch.Count} upload(s) (e.g. {remaining[0].Id}); asking again{(size > 1 ? " in smaller batches" : "")}");
        }
        return (got, remaining);
    }

    /// <summary>0.13.110 (2026-11-29, wupeter DeepSeek-V4.1-Flash-1017): the endpoint's content filter blocks a whole answer when one title trips it (400, finish_reason content_filter);
    /// the batch is then split like one the AI left uploads out of, down to single uploads, and a single upload still blocked counts as a miss.</summary>
    public static bool IsFiltered(Exception e) => e.Message.Contains("content_filter", StringComparison.Ordinal);
    static string Short(string m) => m.Length > 200 ? m[..200] + "..." : m;

    public static string Blob(Paths paths, string id) => $"{paths.Prefix}classify/{id}.json";

    public static string Prompt(string? channel, IEnumerable<ClassifyEntry> batch)
    {
        var f = PromptFile.Load("classify");
        string Row(ClassifyEntry e) => f.Fill("row", ("id", e.Id), ("channelPart", channel == null ? f.Fill("row-channel-part", ("channel", e.ChannelName ?? f.Text("unknown-channel"))) : ""),
            ("length", e.Duration is { } d ? f.Fill("length-min", ("minutes", $"{d / 60:F0}")) : f.Text("length-unknown")), ("title", e.Title ?? f.Text("no-title")));
        return string.Join("\n", new[]
        {
            f.Text("intro"), channel == null ? f.Text("channel-unknown") : f.Fill("channel-known", ("channel", channel)), f.Text("criteria"),
            f.Fill("list-header", ("channelColumn", channel == null ? f.Text("channel-column") : "")), string.Join("\n", batch.Select(Row)), f.Text("answer"),
        }) + "\n";
    }

    public static async Task SaveDecisionAsync(IStore store, Paths paths, string id, string? channelId, string? channelName, string? title, double? duration, bool candidate, string kind, string reason, string by, string? model, string at, CancellationToken ct) =>
        await store.PutAsync(Blob(paths, id), JsonSerializer.SerializeToUtf8Bytes(new { v = 1, id, channel = channelId, channelName, title, duration, candidate, kind, reason, by, model, at }), null, null, false, ct);

    public async Task RunAsync(JobContext ctx)
    {
        // 0.13.109: the engine names the job after its queue subject ("classify"), not the singleton's own id ("all"): both mean the singleton. Before, a claimed singleton
        // fell through to the per-channel path below (2026-11-29: a store read and write per upload, and the 404s of the reads opened the storage breaker after 58 uploads)
        if (ctx.Job.JobId is ClassifyJobs.SingletonId or ClassifyJobs.Subject) { await RunAllAsync(ctx); return; }
        var job = ctx.Job; var ct = ctx.Token; var paths = ctx.Paths;
        var entries = job.Entries ?? [];
        ctx.Report("classify", $"{entries.Count} uploads of {job.Name}");
        var at = Protocol.Utc(now());
        async Task Save(ClassifyEntry e, bool candidate, string kind, string reason, string by, string? model) =>
            await store.PutAsync(Blob(paths, e.Id), JsonSerializer.SerializeToUtf8Bytes(new { v = 1, id = e.Id, channel = job.Id, channelName = job.Name, title = e.Title, duration = e.Duration, candidate, kind, reason, by, model, at }), null, null, false, ct);
        var yes = new List<string>(); var ask = new List<ClassifyEntry>(); int stored = 0, rule = 0;
        foreach (var e in entries)
        {
            if (await store.GetAsync(Blob(paths, e.Id), ct) is { } b) { stored++; if (JsonNode.Parse(b.Data)?["candidate"]?.GetValue<bool>() == true) yes.Add(e.Id); continue; }
            if (e.Duration is { } d && d < MinMinutes * 60) { await Save(e, false, "short", $"{d / 60:F0} min: shorter than {MinMinutes} min", "rule", null); rule++; continue; }
            ask.Add(e);
        }
        if (ask.Count > 0 && Ai() is not { } ai) throw new JobSkipped("no AI endpoint on this node: classify needs one");
        int aiYes = 0;
        for (int i = 0; i < ask.Count; i += AiBatch)
        {
            var (chat, model) = Ai()!.Value;
            var batch = ask.Skip(i).Take(AiBatch).ToList();
            var (byId, missing) = await AskAsync(chat, model, job.Name ?? job.Id ?? "", batch, ct); // a failed call retries the job; an omission does not
            if (missing.Count > 0) Log.Info($"classify {job.JobId}: no AI answer for {missing.Count} upload(s) (e.g. {missing[0].Id}); they stay undecided");
            foreach (var e in batch.Where(e => byId.ContainsKey(e.Id)))
            {
                var o = byId[e.Id];
                bool c = o["candidate"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
                await Save(e, c, o["kind"]?.ToString() ?? "", (o["reason"]?.ToString() ?? "") + (o["language"] is { } l ? $" [{l}]" : ""), "ai", model);
                if (c) { yes.Add(e.Id); aiYes++; }
            }
        }
        var adds = new List<JobDescriptor>();
        foreach (var id in yes)
        {
            if (ctx.Queue!.Read(s => s.Entry(id, "download") != null) || (await store.ListAsync(paths.VideoDir(id), false, false, ct)).Count > 0) continue;
            var d = JobDescriptor.NewDownload($"https://www.youtube.com/watch?v={id}", job.MaxHeight ?? 480, null);
            d.Source = job.Source; d.Sources = job.Source == null ? null : [job.Source]; d.AddedAt = at; d.Priority = job.Priority;
            adds.Add(d);
        }
        int made = 0;   // one append per chunk of the candidates, decided against the state
        foreach (var chunk in JobQueue.Chunks(adds, d => d.ToBytes().Length))
        {
            if (await ctx.Queue!.AppendLinesAsync(st => { var l = chunk.Where(d => st.Entry(d.JobId, "download") == null).Select(d => QLine.Add(d.JobId, "download", d, at, d.Priority)).ToList(); return l.Count == 0 ? null : l; }, ct))
                made += chunk.Count(d => ctx.Queue.Read(s => s.Entry(d.JobId, "download")?.Job?.AddedAt == at));
        }
        Log.Info($"classify {job.JobId}: {entries.Count} uploads: {stored} already decided, {rule} too short, {ask.Count} by AI ({aiYes} candidates); {made} download job(s) created");
    }

    /// <summary>
    /// One run of the singleton: the oldest unclassified download jobs (up to <see cref="MaxPerRun"/>), each decided by a stored decision, the length rule,
    /// the unavailable rule, then the AI in batches of <see cref="AiBatch"/>; candidates become pending, the rest failed + permanent with reason "classify: kind reason".
    /// The job is due again at once when more remain, else after <see cref="IdleEvery"/>.
    /// </summary>
    public async Task RunAllAsync(JobContext ctx)
    {
        var job = ctx.Job; var ct = ctx.Token; var paths = ctx.Paths;
        var at = Protocol.Utc(now());
        var queue = ctx.Queue ?? throw new InvalidOperationException("classify runs on the queue");
        // 0.13.26: on a downloader's work queue the service hands the batch over on the job (Entries) and takes the decisions back on the done line (Result); nothing is written to a queue here
        bool onWork = queue.Paths.IsWorkQueue; var result = onWork ? new RunResult { Decisions = [] } : null;
        if (onWork && (job.Entries == null || job.Entries.Count == 0) && job.InputBlob != null && await store.GetAsync(job.InputBlob, ct) is { } ib)   // 0.13.108: the batch handed over in a blob
            job.Entries = JsonSerializer.Deserialize<List<ClassifyEntry>>(ib.Data, Protocol.Json) ?? [];
        var all = onWork ? (job.Entries ?? []).Select(e => (Id: e.Id, Entry: new QEntry { Stage = "download", Job = new JobDescriptor { Stage = "download", JobId = e.Id, Title = e.Title, Duration = e.Duration, ChannelName = e.ChannelName, Availability = e.Availability, ClassifyMisses = e.Misses } })).ToList() : ClassifyJobs.ListUnclassified(queue);   // 0.13.114: with its misses   // from the queue's memory: no listing, no reads
        var todo = onWork ? all : all.Take(MaxPerRun).ToList();   // 0.13.108: on the work queue the service already sized the batch
        ctx.Report("classify", $"{todo.Count} of {all.Count} unclassified");
        if (job.CountDay != at[..10]) { job.CountDay = at[..10]; job.Classified = 0; job.Rejected = 0; }
        int stored = 0, rule = 0, dead = 0, aiCount = 0, yes = 0, no = 0, noAnswer = 0;
        var ask = new List<(string Id, JobDescriptor Job)>(); var cls = new List<QLine>();
        async Task Flush() { if (cls.Count == 0) return; var batch = cls.ToList(); cls.Clear(); if (!onWork) await queue.AppendLinesAsync(batch, ct); }

        async Task Decide(string id, JobDescriptor d, bool candidate, string kind, string reason, string by, string? model, bool save)
        {
            if (onWork) result!.Decisions!.Add(new RunDecision { Id = id, Candidate = candidate, Kind = kind, Reason = reason });
            else cls.Add(ClassifyJobs.Decision(id, d, candidate, kind, reason, at));
            if (cls.Count >= 500) await Flush();
            if (candidate) yes++; else no++;
            job.Classified = (job.Classified ?? 0) + 1; if (!candidate) job.Rejected = (job.Rejected ?? 0) + 1;
        }

        foreach (var (id, entry) in todo)
        {
            var d = entry.Job ?? new JobDescriptor { JobId = id, Stage = "download" };
            var b = id;
            // (no stored-decision read: the queue is the record, an unclassified entry was never decided; old stored decisions are applied once by the split)
            if (d.Duration is null or <= 0)                                                              // 2a. 0.13.108: no length in the listing (owner: these go, no AI)
            { await Decide(id, d, false, "no length", "no length in the listing", "rule", null, true); rule++; continue; }
            if (d.Duration is { } dur && dur < MinMinutes * 60)                                          // 2. the length rule
            { await Decide(id, d, false, "short", $"{dur / 60:F0} min: shorter than {MinMinutes} min", "rule", null, true); rule++; continue; }
            if (ClassifyJobs.IsUnavailable(d))                                                          // 3. dead videos, before any AI call
            { await Decide(id, d, false, "unavailable", ClassifyJobs.UnavailableReason(d), "rule", null, true); dead++; continue; }
            ask.Add((b, d));                                                                            // 4. the AI
        }
        if (ask.Count > 0 && Ai() is not { } ai) throw new JobSkipped("no AI endpoint on this node: classify needs one");
        // 0.13.108: the AI calls run Parallel at a time; their answers are applied one batch after another (the decisions and counters are not shared across threads)
        var batches = new List<List<(string Id, JobDescriptor Job)>>(); for (int i = 0; i < ask.Count; i += Batch) batches.Add(ask.Skip(i).Take(Batch).ToList());
        var (chat0, model0) = ask.Count > 0 ? Ai()!.Value : default;
        using var gate = new SemaphoreSlim(Parallel);
        var answers = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            var es = batch.Select(x => new ClassifyEntry { Id = x.Id, Title = x.Job.Title, Duration = x.Job.Duration, ChannelName = x.Job.ChannelName }).ToList();
            try { return (es, await AskAsync(chat0, model0, null, es, ct), (Exception?)null); }
            catch (Exception e) when (e is not OperationCanceledException) { return (es, (new Dictionary<string, JsonObject>(), es), e); }   // 0.13.110: one failed call loses only its own batch
            finally { gate.Release(); }
        }).ToList();
        int failedBatches = 0; Exception? firstError = null;
        for (int bi = 0; bi < batches.Count; bi++)
        {
            var batch = batches[bi]; var model = model0;
            var (entries, (byId, missing), err) = await answers[bi];
            if (err != null)
            {   // 0.13.110: the call failed (not an answer that left uploads out): its uploads stay unclassified, with no miss counted, and come back in a later run
                failedBatches++; firstError ??= err;
                Log.Info($"classify: an AI call for {batch.Count} upload(s) failed ({Short(err.Message)}); they stay unclassified for a later run");
                continue;
            }
            foreach (var (x, e) in batch.Zip(entries).Where(p => !byId.ContainsKey(p.Second.Id)))
            {
                // no answer even one at a time: it stays unclassified with a counter; the third miss gives up on it
                x.Job.ClassifyMisses = (x.Job.ClassifyMisses ?? 0) + 1; noAnswer++;
                if (x.Job.ClassifyMisses >= MaxMisses) await Decide(x.Id, x.Job, false, "no AI answer", "", "ai", model, false);
                else if (onWork) result!.Decisions!.Add(new RunDecision { Id = x.Id, Misses = x.Job.ClassifyMisses });
                else cls.Add(new QLine { T = "upd", S = x.Id, Stage = "download", Job = x.Job });   // the miss counter is kept on the entry
                Log.Info($"classify: no AI answer for {e.Id} (miss {x.Job.ClassifyMisses} of {MaxMisses}){(x.Job.ClassifyMisses >= MaxMisses ? ": given up (failed, classify: no AI answer)" : "")}");
            }
            foreach (var (x, e) in batch.Zip(entries).Where(p => byId.ContainsKey(p.Second.Id)))
            {
                var o = byId[e.Id];
                bool c = o["candidate"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
                await Decide(x.Id, x.Job, c, o["kind"]?.ToString() ?? "", (o["reason"]?.ToString() ?? "") + (o["language"] is { } l ? $" [{l}]" : ""), "ai", model, true); aiCount++;
            }
        }
        bool allFailed = batches.Count > 0 && failedBatches == batches.Count;   // 0.13.110: every AI call failed (the endpoint down?): the run ends and is due again after FailedEvery, not at once
        if (allFailed) Log.Info($"classify: all {batches.Count} AI call(s) failed (e.g. {Short(firstError!.Message)}); the next run in {FailedEvery.TotalMinutes:F0} min");
        await Flush();
        job.Attempts = 0; job.LastError = null; job.LastPolled = at;
        if (onWork) { job.Entries = null; job.Result = await RunResults.SpillAsync(store, paths, ClassifyJobs.Subject, result!, ct); }
        bool more = all.Count > todo.Count;   // (a drama left unclassified after a miss is picked up again in the next round)
        ctx.NextDue = Protocol.Utc(allFailed ? now() + FailedEvery : more || failedBatches > 0 ? now() : now() + IdleEvery);
        if (allFailed) job.LastError = "classify: every AI call failed: " + Short(firstError!.Message);
        Log.Info($"classify all: {todo.Count} of {all.Count} unclassified: {stored} already decided, {rule} too short, {dead} unavailable, {aiCount} by AI{(noAnswer > 0 ? $", {noAnswer} without an AI answer" : "")}; {yes} candidate(s), {no} rejected{(more ? "; more remain" : "")}");
    }
}
