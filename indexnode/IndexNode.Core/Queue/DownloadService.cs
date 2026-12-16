using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.26: the download side's service (run by `indexnode serve`, which alone reads and writes the FULL download queue, jobs/download/, under a singleton lease). Downloaders work from the small WORK queue (jobs/download/work/, at most
/// <see cref="WorkMax"/> items, same format and claim/lease protocol as every queue). One <see cref="RunOnceAsync"/> pass: fold the work queue's finished items back into the full queue; run the check for every finished sample (a full download
/// is added, a duplicate or an AI upload is settled: "enter" with data precheck, or held); hand every finished download to processing ("enter", data full, AFTER its "done download" is in the full log; a crash in between is repaired by
/// <see cref="Handoff.RepairAsync"/>); top the work queue up (newest first, priorities kept) when it is under half full; clear finished items out of it. Downloaders never touch the processing queue.
/// </summary>
/// <summary>0.13.84: the stored sample cannot be checked because a segment file holds no video (header only): the upload is sampled again.</summary>
public sealed class BrokenSampleException(string id, string why) : Exception($"the sample of {id} is unusable: {why}")
{
    public string Id { get; } = id;
    /// <summary>A segment file smaller than this holds no video (a real 300 s sample is megabytes; the broken ones seen were 261 bytes).</summary>
    public const long MinSegmentBytes = 32 * 1024;
}

public sealed class DownloadService(JobQueue full, JobQueue work, JobQueue processing, Func<string, CancellationToken, Task<JsonObject?>> check, int workMax = QueueSplit.DefaultWorkMax, IStore? store = null)
{
    public int WorkMax { get; } = Math.Max(2, workMax);
    /// <summary>2026-12-16: the two queues in memory, for read-only views (the Recent list names an upload's source from them).</summary>
    public JobQueue FullQueue => full; public JobQueue ProcessingQueue => processing; public JobQueue WorkQueue => work;
    public const int ClassifyBatch = 400;
    public static readonly TimeSpan ClassifyIdle = TimeSpan.FromMinutes(10);
    static bool IsRun(string stage) => stage is "refresh" or "classify" or "availability";
    public sealed record Pass(int FoldedBack, int Checked, int Entered, int ToppedUp, int Cleared);

    static bool Ready(QEntry e, string now) => e.State == "pending" && e.Hold == null && string.CompareOrdinal(e.Due, now) <= 0;

    /// <summary>0.13.50: the checks in flight, by upload. The pass and a node's "I sampled this" call may both want the check of one sample: the second waits for the first's result, and it is written once.
    /// (0.13.49 made the two take turns on one lock: a node's call waited behind the pass's whole batch of checks, 90 s and more.)</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<bool>>> checking = new(StringComparer.Ordinal);

    async Task<bool> CheckSharedAsync(string id, QEntry sm, string? pub, CancellationToken ct)
    {
        var mine = new Lazy<Task<bool>>(() => CheckOneAsync(id, sm, pub, CancellationToken.None));   // not the caller's token: the other waiter still wants the answer
        var lazy = checking.GetOrAdd(id, mine);
        try { return await lazy.Value.WaitAsync(ct); }
        finally { if (lazy.Value.IsCompleted) checking.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(id, lazy)); }
    }

    public async Task<Pass> RunOnceAsync(CancellationToken ct)
    {
        await full.PollAsync(ct); await work.PollAsync(ct); await processing.PollAsync(ct);
        await ResolveRequestsAsync(ct);
        int folded = await FoldRunsAsync(ct) + await FoldBackAsync(ct), checks = await CheckSamplesAsync(ct);
        await ReleaseDeadClaimsAsync(ct);   // 0.13.137: before the idle downloads are dropped, so a download whose node went away is handed out again in this pass
        await DropIdleDownloadsAsync(ct);
        int entered = await EnterDownloadsAsync(ct);
        int top = await TopUpAsync(ct), cleared = await ClearOutAsync(ct);
        return new Pass(folded, checks, entered, top, cleared);
    }

    /// <summary>A claim on the work queue is given back when its node has not held the subject's lease for this long.</summary>
    public static readonly TimeSpan DeadClaimAfter = TimeSpan.FromMinutes(3);
    public const string DeadClaim = "its node went away (the claim was given back)";

    /// <summary>
    /// 0.13.137: a node that exits while it holds a job (stopped for an exit change, a runner that ended, a crash) leaves its claim in the work queue. The service hands a job out only when nobody
    /// holds it, so such a job was never handed out again: on 2026-12-02 a listing claimed at 22:19Z by a node that exited two seconds later was still "claimed" forty minutes on, and the
    /// samples and downloads of round 15's stopped nodes stayed "being sampled" all day. Here every claim older than <see cref="DeadClaimAfter"/> whose active file is not held any more
    /// (one listing of jobs/active/, only when such a claim exists) is given back: its open entries are pending again, with no attempt counted. Returns how many subjects.
    /// </summary>
    public async Task<int> ReleaseDeadClaimsAsync(CancellationToken ct)
    {
        var now = work.NowUtc(); var cutoff = Protocol.Utc(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal) - DeadClaimAfter);
        var old = work.Read(w => w.Subjects.Values.Where(s => s.ClaimBy != null && string.CompareOrdinal(s.ClaimAt ?? "", cutoff) < 0).Select(s => (s.Id, s.Epoch, By: s.ClaimBy!)).ToList());
        if (old.Count == 0) return 0;
        var live = await work.LiveClaimsAsync(ct);
        var dead = old.Where(x => !live.Contains(x.Id) && !handing.ContainsKey(x.Id)).ToList();
        if (dead.Count == 0) return 0;
        int n = 0;
        await work.AppendLinesAsync(w =>
        {
            var l = new List<QLine>(); var at = work.NowUtc(); n = 0;
            foreach (var d in dead)
            {
                if (w.Get(d.Id) is not { } s || s.ClaimBy != d.By || s.Epoch != d.Epoch) continue;   // it moved on meanwhile
                var open = s.Entries.Values.Where(e => !e.Final && (s.ClaimStages == null || Array.IndexOf(s.ClaimStages, e.Stage) >= 0)).ToList();
                if (open.Count == 0) { var any = s.Entries.Values.First(); l.Add(new QLine { T = "done", S = d.Id, Stage = any.Stage, State = any.State, By = d.By, At = at, Fin = true, Epoch = d.Epoch }); }   // nothing left to run: the claim alone ends
                for (int i = 0; i < open.Count; i++) l.Add(new QLine { T = "failed", S = d.Id, Stage = open[i].Stage, State = "pending", Error = DeadClaim, Attempt = open[i].Attempts, By = d.By, At = at, Due = at, Fin = i == open.Count - 1 ? true : null, Epoch = d.Epoch });
                n++;
            }
            return l.Count == 0 ? null : l;
        }, ct);
        if (n > 0) Log.Info($"download service: {n} claim(s) given back, their nodes went away: {string.Join(" ", dead.Take(12).Select(d => d.Id + " (" + d.By + ")"))}");
        return n;
    }

    /// <summary>What <see cref="SampledAsync"/> answers: the download of the same upload, claimed for the node, or why there is none (duplicate of ..., held: ai, ...).</summary>
    public sealed record Sampled(Claimed? Claim, string Outcome);

    /// <summary>
    /// 0.13.49 (owner, 2026-11-24: "Sampling a sample should immediately proceed with its download ... batched onto a node, like processing"): POST /v1/download/sampled.
    /// A node that has just finished a sample asks what is next for THAT upload. The service folds the finished sample back, runs its check now (the same check and the same lines as the pass),
    /// and when the answer is a download that may run (new, not held), puts it on the work queue and claims it for the asking node. So a video is sampled, checked and downloaded by one node, back to back,
    /// and nothing waits behind a wall of other samples. A duplicate or an AI hold is settled as in the pass; the node is told why it got nothing.
    /// </summary>
    public async Task<Sampled> SampledAsync(string node, string id, CancellationToken ct)
    {
        {
            await work.PollAsync(ct); await full.PollAsync(ct); await processing.PollAsync(ct);
            await FoldBackAsync(ct);
            var (sm, pub) = full.Read(st => (st.Entry(id, "sample"), st.Get(id)?.Pub));
            if (sm is not { State: "done" }) return new Sampled(null, "its sample is not recorded as done");
            if (full.Read(st => st.Entry(id, "check") == null && st.Entry(id, "download") == null) && !await CheckSharedAsync(id, sm, pub, ct)) return new Sampled(null, "the check could not run; the service asks again on its next pass");
            var (chk, dl) = full.Read(st => (st.Entry(id, "check"), st.Entry(id, "download")));
            if (chk?.State == "duplicate") return new Sampled(null, "duplicate of " + (chk.Job?.DuplicateOf ?? "an indexed upload") + ": nothing to download");
            if (dl == null) return new Sampled(null, "the check added no download");
            if (dl.Hold != null) return new Sampled(null, $"its download is held ({dl.Hold})");
            if (dl.State != "pending") return new Sampled(null, "its download is already " + dl.State);
            if (!DownloadsOn) return new Sampled(null, "downloads are off in control; it stays queued");   // 0.13.60: the check is kept, the download waits for the switch
            if (NodeOn != null && !NodeOn(node)) return new Sampled(null, "this node is draining or stopped (fleet control); its download stays queued");   // 0.13.158
            var claim = await HandOutDownloadAsync(node, id, work.NowUtc(), ct, verify: false);   // checked a moment ago, against the index as it is
            return claim == null ? new Sampled(null, "its download was taken by another node") : new Sampled(claim, "new");
        }
    }

    /// <summary>
    /// A refresh or classify a downloader finished (its done line carries a <see cref="RunResult"/>; large ones are a blob): refresh adds the new uploads as sample-ready subjects (the ones neither queue knows), starts following the channels it found and
    /// rewrites the source (its body, modified time, next due time); classify turns each decision into the download entry's state. Then the work entry is dropped (the top-up adds it again when it is next due). A run already folded (same last-polled time) is only dropped.
    /// </summary>
    public async Task<int> FoldRunsAsync(CancellationToken ct)
    {
        await work.PollAsync(ct); await full.PollAsync(ct); await processing.PollAsync(ct);
        var runs = work.Read(w => w.Subjects.Values.Where(s => s.ClaimBy == null).SelectMany(s => s.Entries.Values.Where(e => IsRun(e.Stage) && e.Job?.Result != null).Select(e => (s.Id, E: e))).ToList());
        int n = 0;
        foreach (var (id, e) in runs)
        {
            var job = e.Job!; var res = await RunResults.ResolveAsync(store, job.Result!, ct);
            if (res == null) { Log.Info($"download service: the result of {id}/{e.Stage} is missing ({job.Result!.Blob}); it runs again"); await work.AppendLinesAsync([new QLine { T = "retry", S = id, Stage = e.Stage, Due = work.NowUtc() }], ct); continue; }
            var at = work.NowUtc(); bool already = full.Read(f => f.Entry(id, e.Stage)?.Job?.LastPolled) is { } lp && lp == job.LastPolled && job.LastPolled != null && e.Stage is "refresh" or "availability";
            if (!already)
            {
                if (e.Stage == "refresh") await FoldRefreshAsync(id, e, job, res, at, ct); else if (e.Stage == "availability") await FoldAvailabilityAsync(id, e, job, at, ct); else await FoldClassifyAsync(id, e, job, res, at, ct);
                n++;
            }
            await work.AppendLinesAsync([new QLine { T = "drop", S = id, Stage = e.Stage }], ct);
            if (job.Result!.Blob != null && store != null) await store.DeleteAsync(job.Result.Blob, ct);
        }
        return n;
    }

    /// <summary>The admin page's add requests (requests/sources/&lt;id&gt;.json): a channel or playlist URL becomes a source in the full queue whose first look is due now (a downloader lists it); the service makes no YouTube call. A URL that needs YouTube to resolve (a @handle) is marked failed with the reason.</summary>
    public async Task<int> ResolveRequestsAsync(CancellationToken ct)
    {
        if (store == null) return 0;
        int n = 0;
        foreach (var b in await store.ListAsync(RefreshStage.RequestsDir(work.Paths), false, false, ct))
        {
            if (await store.GetAsync(b.Name, ct) is not { } body || System.Text.Json.Nodes.JsonNode.Parse(body.Data) is not System.Text.Json.Nodes.JsonObject req || req["state"]?.ToString() != "pending") continue;
            var url = req["url"]?.ToString() ?? "";
            try
            {
                var known = Sources.Classify(url) ?? throw new InvalidOperationException("the download service does not call YouTube: give the channel (/channel/UC...) or playlist (list=...) URL, or add it with `indexnode sources add`");
                bool playlist = known.Kind == "playlist";
                var job = JobDescriptor.NewSource(known.Kind, known.Id, known.Id, req["schedule"]?.ToString() ?? "once", ["videos"], req["followChannels"]?.GetValue<bool>() ?? playlist, playlist ? -1 : 0, 480);
                bool made = await Sources.AddAsync(full, job, ct);
                req["state"] = "done"; req["jobId"] = job.JobId; req["name"] = job.Name; req["note"] = made ? "source added, its first look is due now" : "already watched";
            }
            catch (Exception e) when (e is not OperationCanceledException) { req["state"] = "failed"; req["error"] = Redact.Sas(e.Message.Length > 300 ? e.Message[..300] : e.Message); }
            req["resolvedAt"] = Protocol.Utc(DateTimeOffset.UtcNow);
            await store.PutAsync(b.Name, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(req), null, null, false, ct); n++;
        }
        return n;
    }

    /// <summary>
    /// 0.13.117: a refresh's result. A full listing (<see cref="RunResult.Full"/>) is compared with the source's member rows in the media table (one query, then only the changes in batches of 100, then one merge of the source row);
    /// the new members become sample-ready subjects (the ones neither queue knows), a first look keeping the source's limit (backfill / <see cref="RefreshStage.ChannelFirstList"/>). A result from an older node
    /// (the new videos only) adds those videos as members and subjects and marks nothing missing. A video missing from two full listings in a row is gone; one gone from a CHANNEL also gets goneAt/goneFrom on its upload row.
    /// The queue is appended first and the table second: a crash in between leaves the videos "new" again, and the subjects are not added twice.
    /// </summary>
    async Task FoldRefreshAsync(string id, QEntry e, JobDescriptor job, RunResult res, string at, CancellationToken ct)
    {
        var table = store == null ? null : MediaTables.For(store);
        bool fullListing = res.Full == true && res.Listed != null;
        var fresh = new List<JobDescriptor>(); SourceTable.Plan? plan = null; Dictionary<string, SourceTable.Known>? known = null;
        if (fullListing && table != null)
        {
            known = await SourceTable.ReadMembersAsync(table, id, ct);
            var prevListed = (await table.GetAsync(SourceTable.SourcePartition, id, ["listed"], ct))?.Num("listed") is double pl ? (int?)(int)pl : null;
            plan = SourceTable.Compute(known, res.Listed!, true, job.Kind ?? "", job.Name ?? id, at, prevListed);
            bool lookup = job.LastRun == "lookup", firstLook = lookup || known.Count == 0, playlist = job.Kind == "playlist";
            var listed = res.Listed!.GroupBy(x => x.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
            // 0.13.156 (owner 2026-12-06): every listed upload that neither queue knows is queued, not only the new ones or the newest 100 (backfill is the depth of a channel lookup's listing and no longer limits this);
            // the unavailable ones (by the listing, or marked on their member row) are skipped and marked instead
            var markedUnavailable = known.Values.Where(k => k.IsUnavailable && !plan.BackAvailable.Contains(k.Id)).Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var x in listed)
            {
                if (markedUnavailable.Contains(x.Id) || SourceTable.Dead(x, out _)) continue;
                if (full.Read(st => st.Get(x.Id) != null) || processing.Read(pr => pr.Get(x.Id) != null)) continue;
                var d = JobDescriptor.NewDownload($"https://www.youtube.com/watch?v={x.Id}", job.MaxHeight ?? 480, null);
                d.Source = id; d.Sources = [id]; d.AddedAt = at; d.Priority = job.Priority;
                d.Title = x.Title; d.Duration = x.Duration; d.Availability = x.Availability;
                if (x.Pub != null) { d.Pub = x.Pub; d.PubSource = x.PubSource; }
                d.ChannelId = x.ChannelId ?? (job.Kind == "channel" ? job.Id : null); d.ChannelName = x.ChannelName ?? (job.Kind == "channel" ? job.Name : null);
                fresh.Add(d);
            }
            // the source's member rows that were never queued, even when this listing did not reach them (never gone, never unavailable)
            var inListing = listed.Select(x => x.Id).ToHashSet(StringComparer.Ordinal); var newlyGone = plan.Gone.ToHashSet(StringComparer.Ordinal);
            foreach (var k in known.Values.OrderByDescending(k => k.Pub ?? "", StringComparer.Ordinal).ThenBy(k => k.Id, StringComparer.Ordinal))
            {
                if (inListing.Contains(k.Id) || k.Gone || newlyGone.Contains(k.Id) || k.IsUnavailable || NeverQueuedKnown(k.Id) == false) continue;
                fresh.Add(MemberJob(k, id, job.Kind, job.Kind == "channel" ? job.Id : null, job.MaxHeight ?? 480, job.Priority, at));
            }
        }
        else
        {
            // an older node: its videos are the new ones; they are members and subjects, and nothing is marked missing
            fresh = (res.Videos ?? []).Where(d => d.JobId.Length > 0).GroupBy(d => d.JobId, StringComparer.Ordinal).Select(g => g.First()).ToList();
            if (table != null)
            {
                known = await SourceTable.ReadMembersAsync(table, id, ct);
                var asListed = fresh.Select(d => new ListedEntry { Id = d.JobId, Title = d.Title, Duration = d.Duration, ChannelId = d.ChannelId, Pub = d.Pub, PubSource = d.PubSource }).ToList();
                plan = SourceTable.Compute(known, asListed, false, job.Kind ?? "", job.Name ?? id, at);
            }
            else if (fullListing) Log.Info($"download service: the refresh of {id} is a full listing but there is no media table: its members are not recorded this time");
        }
        fresh = fresh.GroupBy(d => d.JobId, StringComparer.Ordinal).Select(g => g.First()).ToList();
        int added = 0;
        foreach (var chunk in JobQueue.Chunks(fresh, d => d.ToBytes().Length))
        {
            int inChunk = 0;
            await full.AppendLinesAsync(st =>
            {
                var lines = chunk.Where(d => st.Get(d.JobId) == null && processing.Read(p => p.Get(d.JobId)) == null).Select(d => { d.Stage = "sample"; d.AddedAt = d.AddedAt.Length > 0 ? d.AddedAt : at; return QLine.Add(d.JobId, "sample", d, d.AddedAt, d.Priority, d.AddedAt); }).ToList();
                inChunk = lines.Count;
                return lines.Count == 0 ? null : lines;
            }, ct);
            added += inChunk;
        }
        if (table != null && plan != null)
        {
            if (res.Subscribers is { } sc)
            {
                plan.Source["subscribers"] = sc;
                await tableGate.WaitAsync(ct);
                try { if (srcConfig != null && srcConfig.TryGetValue(id, out var cfgRow)) { cfgRow["subscribers"] = sc; srcOrdered = null; } } finally { tableGate.Release(); }
            }   // 0.13.134: the count goes to the source's row with the listing that brought it
            int ops = await SourceTable.ApplyAsync(table, id, plan, ct);
            memberCache.TryRemove(id, out _);
            if ((string?)plan.Source["lastFullAt"] is { Length: > 0 } lf) { srcLastFull[id] = lf; await tableGate.WaitAsync(ct); try { srcOrdered = null; } finally { tableGate.Release(); } }   // 0.13.134: what the service keeps of the table follows its own write
            if (job.Kind == "channel" && (plan.Gone.Count > 0 || plan.Returned.Count > 0)) await SourceTable.MarkUploadsAsync(table, id, plan.Gone, plan.Returned, at, ct);
            // 0.13.156: unavailable by the listing (and, for a channel, gone from it) closes the waiting entries and marks the upload row and the other sources' member rows; back available opens them again
            var dead = plan.Unavailable.Select(x => (x.Id, x.Reason, Unavailable.FromListing)).ToList();
            if (job.Kind == "channel") dead.AddRange(plan.Gone.Select(g => (g, "missing from two full listings in a row", Unavailable.FromGone)));
            if (dead.Count > 0) await MarkUnavailableAsync(dead, id, at, ct);
            if (plan.BackAvailable.Count > 0) await ReopenAsync(plan.BackAvailable, id, at, ct);
            membersDone.TryRemove(id, out _);
            Log.Info($"download service: {id} {plan.Source["lastResult"]}; {added} sample(s) added, {ops} table request(s) for the changes");
        }
        if (res.Follow is { Count: > 0 } follow) await Sources.AddBatchAsync(full, follow, ct);
        var body = Sources.Clone(job); body.Result = null; if (res.Modified != null) body.LastModified = res.Modified;
        if (res.Subscribers is { } subs) body.Subscribers = subs;   // 0.13.128: the walk takes channels with more subscribers first
        if (job.Kind == "channel") { if (res.Handle is { Length: > 0 } hd) body.Handle = hd; if (res.ChannelTitle is { Length: > 0 } tl) body.ChannelTitle = tl; }   // 0.13.151: what the list of sources is searched by
        if (fullListing) body.ListedFull = at;
        body.Found = (body.Found ?? 0) + added;
        if (plan != null && known is { Count: > 0 } && plan.New.Count > 0) body.LastModified = at;   // a later new upload moves the source's modified time (the first look keeps the downloader's)
        bool ended = e.State is "done";
        await full.AppendLinesAsync(st =>
        {
            var cur = st.Entry(id, "refresh");
            if (cur == null) return [QLine.Add(id, "refresh", body, at, body.Priority, ended ? null : e.Due, ended ? "done" : "pending")];
            var lines = new List<QLine> { new() { T = "upd", S = id, Stage = "refresh", Job = body } };
            if (ended) lines.Add(new QLine { T = "done", S = id, Stage = "refresh", State = "done", At = at });
            else { lines.Add(new QLine { T = "retry", S = id, Stage = "refresh", Due = e.Due, At = at }); lines.Add(new QLine { T = "pri", S = id, Pri = body.Priority }); }
            return lines;
        }, ct);
    }

    // ---------------------------------------------------------------- 0.13.156: unavailable uploads
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> membersDone = new(StringComparer.Ordinal);   // sources whose member rows were all queued by the walk's pass (dropped when a listing of the source is folded)
    /// <summary>The upload is in neither queue (never queued, as far as the queues know).</summary>
    bool NeverQueuedKnown(string id) => !full.Read(st => st.Get(id) != null) && !processing.Read(pr => pr.Get(id) != null);
    static JobDescriptor MemberJob(SourceTable.Known k, string sourceId, string? kind, string? channelYtId, int maxHeight, int priority, string at)
    {
        var d = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=" + k.Id, maxHeight, null);
        d.Source = sourceId; d.Sources = [sourceId]; d.AddedAt = at; d.Priority = priority; d.Title = k.Title; d.Duration = k.Duration;
        if (k.Pub != null) { d.Pub = k.Pub; d.PubSource = k.PubSource; }
        d.ChannelId = k.ChannelId ?? (kind == "channel" ? channelYtId : null);
        return d;
    }

    /// <summary>
    /// An upload found unavailable (<paramref name="from"/>: listing, sample, download, sweep, gone-from-listing): its waiting sample, check and download entries are closed with the final error "unavailable: reason" (not retried),
    /// and its upload row and the member rows of every source that records it are marked. <paramref name="skipSource"/>: the source whose member row the caller's own plan already marks. Returns the table requests made.
    /// </summary>
    public async Task<int> MarkUnavailableAsync(IReadOnlyList<(string Id, string Reason, string From)> items, string? skipSource, string at, CancellationToken ct, Func<Task>? pace = null)
    {
        if (items.Count == 0) return 0;
        var by = items.GroupBy(x => x.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
        foreach (var chunk in JobQueue.Chunks(by, _ => 300))
            await full.AppendLinesAsync(st =>
            {
                var lines = new List<QLine>();
                foreach (var x in chunk)
                    if (st.Get(x.Id) is { ClaimBy: null } sub)
                        foreach (var e in sub.Entries.Values.Where(e => !e.Final && e.Stage is "sample" or "check" or "download"))
                            lines.Add(new QLine { T = "failed", S = x.Id, Stage = e.Stage, State = "failed", Attempt = e.Attempts, Error = Unavailable.Error(x.Reason), Permanent = true, At = at });
                return lines.Count == 0 ? null : lines;
            }, ct);
        if (store == null || MediaTables.For(store) is not { } table) return 0;
        var (mem, _) = await SourceTable.MemberSourcesAsync(table, by.Select(x => x.Id), ct);   // older subjects record no Sources: the member rows say which sources list the upload
        var rows = by.Select(x => (x.Id, x.Reason, x.From, (IReadOnlyCollection<string>)SourcesOf(x.Id, mem).Where(o => o != skipSource).ToList())).ToList();
        int ops = await SourceTable.MarkUnavailableAsync(table, rows, at, ct, pace);
        foreach (var r in rows) foreach (var sid in r.Item4) memberCache.TryRemove(sid, out _);
        return ops;
    }

    /// <summary>The sources of an upload: the ones its queue subject records and the ones whose member rows list it.</summary>
    List<string> SourcesOf(string id, Dictionary<string, List<string>> members) =>
        full.Read(st => st.Get(id) is { } s ? SourceWalk.SourcesOf(s).ToList() : new List<string>()).Union(members.GetValueOrDefault(id) ?? [], StringComparer.Ordinal).ToList();

    /// <summary>Back available and never processed: the entries closed as unavailable are opened again, and the marks are cleared on the upload row and the member rows.</summary>
    public async Task<int> ReopenAsync(IReadOnlyList<string> ids, string? source, string at, CancellationToken ct)
    {
        foreach (var chunk in JobQueue.Chunks(ids.ToList(), _ => 300))
            await full.AppendLinesAsync(st =>
            {
                var lines = new List<QLine>();
                foreach (var id in chunk)
                    if (st.Get(id) is { ClaimBy: null } sub && processing.Read(pr => pr.Get(id) == null))
                        foreach (var e in sub.Entries.Values.Where(e => e.State == "failed" && Unavailable.ReasonOf(e.LastError) != null))
                            lines.Add(new QLine { T = "retry", S = id, Stage = e.Stage, Due = at, At = at });
                return lines.Count == 0 ? null : lines;
            }, ct);
        if (store == null || MediaTables.For(store) is not { } table) return 0;
        var (mem, _) = await SourceTable.MemberSourcesAsync(table, ids, ct);
        var rows = ids.Select(id => (id, (IReadOnlyCollection<string>)SourcesOf(id, mem).Where(o => o != source).ToList())).ToList();
        return await SourceTable.ClearUnavailableAsync(table, rows, at, ct);
    }

    /// <summary>The sweep's own blobs are written by the downloader; the full queue only learns when it ran and when it is next due.</summary>
    async Task FoldAvailabilityAsync(string id, QEntry e, JobDescriptor job, string at, CancellationToken ct)
    {
        var body = Sources.Clone(job); body.Result = null; body.InputBlob = null;
        await full.AppendLinesAsync(st => st.Entry(id, "availability") == null ? [QLine.Add(id, "availability", body, at, null, e.Due, "pending")] : [new QLine { T = "upd", S = id, Stage = "availability", Job = body }, new QLine { T = "retry", S = id, Stage = "availability", Due = e.Due, At = at }], ct);
        if (job.InputBlob != null && store != null) await store.DeleteAsync(job.InputBlob, ct);
        if (store != null) await FoldSweepSummaryAsync(at, ct);
    }

    /// <summary>0.13.156: what the sweep just wrote (its summary) becomes marks: the videos newly unavailable (since = this sweep) and the ones that are back.</summary>
    async Task FoldSweepSummaryAsync(string at, CancellationToken ct)
    {
        try
        {
            var sum = await store!.GetAsync(AvailabilityStage.SummaryBlob(new Paths(work.Paths.Prefix)), ct);
            if (sum == null || System.Text.Json.Nodes.JsonNode.Parse(sum.Data) is not System.Text.Json.Nodes.JsonObject doc) return;
            var sweepAt = doc["at"]?.ToString();
            var newly = (doc["unavailable"] as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>().Where(o => o["id"] != null && o["since"]?.ToString() == sweepAt)
                .Select(o => (o["id"]!.ToString(), o["reason"]?.ToString() ?? "unavailable", Unavailable.FromSweep)).ToList();
            var back = (doc["restored"] as System.Text.Json.Nodes.JsonArray ?? []).Select(x => x!.ToString()).ToList();
            if (newly.Count > 0) await MarkUnavailableAsync(newly, null, at, ct);
            if (back.Count > 0) await ReopenAsync(back, null, at, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info("download service: the sweep's summary could not be folded into unavailable marks: " + Redact.Sas(e.Message)); }
    }

    /// <summary>The sweep's input for a downloader: every finished download of the full queue and the channels that have a refresh source (so the downloader never reads a queue).</summary>
    async Task<string> WriteAvailabilityInputAsync(CancellationToken ct)
    {
        var (tracked, ingest) = full.Read(st => (st.Subjects.Values.Where(x => x.Entries.TryGetValue("download", out var d) && d.State == "done").Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal).ToList(),
            st.Subjects.Values.Where(x => x.Id.StartsWith("ch-") && x.Entries.ContainsKey("refresh")).Select(x => x.Id[3..]).ToList()));
        var blob = work.Paths.Prefix + "jobs/download/results/availability-input.json";
        // 0.13.107: the channel of each tracked video, mapped here (in region) and handed over in the input, so the node (a runner, out of region) never reads the aggregate:
        // the sweep's remembered map first (channels/members.json), then video.json through the aggregate for the rest. A failure leaves the map out; the node then maps what it can by itself.
        var channels = new Dictionary<string, string[]>(StringComparer.Ordinal);
        try
        {
            var paths = new Paths(work.Paths.Prefix);
            var mb = await store!.GetAsync(AvailabilityStage.MembersBlob(paths), ct);
            var known = mb == null ? null : System.Text.Json.Nodes.JsonNode.Parse(mb.Data) as System.Text.Json.Nodes.JsonObject;
            var need = new List<string>();
            foreach (var id in tracked)
                if (known?[id]?.ToString() is { Length: > 0 } c) channels[id] = [c, known[id + "|name"]?.ToString() ?? ""]; else need.Add(id);
            if (need.Count > 0)
            {
                var docs = await VideoJson.ReadManyAsync(store, paths, need, ct, all: true);
                foreach (var id in need)
                    if (docs.TryGetValue(id, out var d) && d?.Root["youtube"] is System.Text.Json.Nodes.JsonObject yt && yt["channelId"]?.ToString() is { Length: > 0 } c2) channels[id] = [c2, yt["channel"]?.ToString() ?? ""];
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"download service: the sweep's channel map was left out ({e.Message}); the node maps what it can"); channels.Clear(); }
        await store!.PutAsync(blob, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { tracked, ingest, channels }), null, null, false, ct);
        return blob;
    }

    async Task FoldClassifyAsync(string id, QEntry e, JobDescriptor job, RunResult res, string at, CancellationToken ct)
    {
        var decisions = (res.Decisions ?? []).GroupBy(d => d.Id, StringComparer.Ordinal).Select(g => g.Last()).ToList();
        foreach (var chunk in JobQueue.Chunks(decisions, _ => 300))
            await full.AppendLinesAsync(st =>
            {
                var lines = new List<QLine>();
                foreach (var d in chunk)
                {
                    var cur = st.Entry(d.Id, "download"); if (cur == null || cur.State != Tags.Unclassified) continue;   // decided meanwhile
                    var body = Sources.Clone(cur.Job ?? new JobDescriptor { JobId = d.Id, Stage = "download" });
                    if (d.Candidate is { } c) lines.Add(ClassifyJobs.Decision(d.Id, body, c, d.Kind ?? "", d.Reason ?? "", at));
                    else { body.ClassifyMisses = d.Misses; lines.Add(new QLine { T = "upd", S = d.Id, Stage = "download", Job = body }); }
                }
                return lines.Count == 0 ? null : lines;
            }, ct);
        var deadDecided = decisions.Where(d => d.Candidate == false && d.Kind == "unavailable").Select(d => (d.Id, string.IsNullOrWhiteSpace(d.Reason) ? "unavailable" : d.Reason!, Unavailable.FromListing)).ToList();
        if (deadDecided.Count > 0) await MarkUnavailableAsync(deadDecided, null, at, ct);   // 0.13.156: the turned-down by the listing's availability
        bool more = full.Read(st => st.Subjects.Values.Any(s => s.Entries.TryGetValue("download", out var d) && d.State == Tags.Unclassified));
        var due = Protocol.Utc(DateTimeOffset.Parse(at, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal) + (more ? TimeSpan.Zero : ClassifyIdle));
        var body2 = Sources.Clone(job); body2.Result = null; body2.Entries = null;
        await full.AppendLinesAsync(st => st.Entry(id, "classify") == null ? [QLine.Add(id, "classify", body2, at, null, due, "pending")] : [new QLine { T = "upd", S = id, Stage = "classify", Job = body2 }, new QLine { T = "retry", S = id, Stage = "classify", Due = due, At = at }], ct);
    }

    /// <summary>Carries each finished or retried item of the work queue back into the full queue, with its attempts and error.</summary>
    public async Task<int> FoldBackAsync(CancellationToken ct)
    {
        await work.PollAsync(ct); await full.PollAsync(ct);
        var items = work.Read(w => w.Subjects.Values.SelectMany(s => s.Entries.Values.Select(e => (s.Id, E: e))).ToList());
        int n = 0; var deadFound = new List<(string Id, string Reason, string From)>();
        foreach (var chunk in JobQueue.Chunks(items, _ => 400))
            await full.AppendLinesAsync(st =>
            {
                var at = full.NowUtc(); var lines = new List<QLine>();
                foreach (var (id, e) in chunk)
                {
                    if (!(e.Final || e.Attempts > 0) || e.Job?.Result != null) continue;   // a run with a result is FoldRunsAsync's
                    var cur = st.Entry(id, e.Stage); if (cur == null) { lines.Add(QLine.Add(id, e.Stage, e.Job ?? new JobDescriptor { Stage = e.Stage, JobId = id, AddedAt = at }, at, e.Priority, e.Due, "pending")); continue; }   // a subject the full queue lost: put it back first
                    if (cur.State == e.State && cur.Attempts == e.Attempts) continue;
                    if (e.State == "failed" && e.Stage is "sample" or "download" && Unavailable.IsDeadError(e.LastError) && !Unavailable.Closed(cur)) deadFound.Add((id, Unavailable.ReasonOf(e.LastError)!, e.Stage));   // 0.13.156: a sample or download that failed because the upload is gone
                    if (e.State == "pending" && cur.State == "pending" && e.Attempts < cur.Attempts) continue;   // 0.13.154: a node older than this release does not read the tries handed over and counts from 1: the full queue's count is never lowered
                    lines.Add(new QLine { T = e.State == "done" || e.State == "duplicate" ? "done" : "failed", S = id, Stage = e.Stage, State = e.State, Attempt = e.Attempts, Error = e.LastError, Permanent = e.Permanent, Job = e.Job, Due = e.State == "pending" ? e.Due : null, At = e.FinishedAt ?? at });
                }
                n += lines.Count; return lines;
            }, ct);
        if (deadFound.Count > 0) await MarkUnavailableAsync(deadFound, null, full.NowUtc(), ct);
        return n;
    }

    /// <summary>0.13.84: how many times a sample is taken again because its files were unusable, before it is failed for good.</summary>
    public const int MaxResamples = 2;

    /// <summary>0.13.84: an unusable sample (see <see cref="BrokenSampleException"/>) goes back to pending so a node samples it again; the count rides in the job's
    /// Reason ("resample N: ..."). Past <see cref="MaxResamples"/> it is failed for good instead: no download without a sample check.</summary>
    async Task ResampleAsync(string id, QEntry sm, string why, CancellationToken ct)
    {
        int n = sm.Job?.Reason is { } r && System.Text.RegularExpressions.Regex.Match(r, @"^resample (\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;
        var at = full.NowUtc();
        if (n >= MaxResamples)
        {
            Log.Info($"download service: {why}; sampled {n} times already: the sample is failed for good (no download without a check)");
            await full.AppendLinesAsync([new QLine { T = "failed", S = id, Stage = "sample", State = "failed", Permanent = true, Error = $"unusable sample after {n} re-samples: {why}", At = at }], ct);
            return;
        }
        var job = sm.Job == null ? new JobDescriptor { Stage = "sample", JobId = id } : System.Text.Json.JsonSerializer.Deserialize<JobDescriptor>(System.Text.Json.JsonSerializer.Serialize(sm.Job))!;
        job.Reason = $"resample {n + 1}: {why}";
        Log.Info($"download service: {why}: sampled again ({n + 1} of {MaxResamples})");
        await full.AppendLinesAsync([new QLine { T = "retry", S = id, Stage = "sample", At = at, Due = at, Job = job }], ct);
    }

    /// <summary>2026-12-13: how many sample checks one pass runs at the same time (0.13.204: 6, was 16: under load 16 checks held their buffers at once and the pass hit an OutOfMemoryException; they share the streamed codes scan's batch; the CPU-heavy part of each is bounded by the check server's own slots).</summary>
    public int CheckParallelism { get; set; } = 6;

    /// <summary>A finished sample is checked once (the full queue has no "check" entry for it yet): a duplicate settles it, AI holds its download, anything else adds the full download.</summary>
    public async Task<int> CheckSamplesAsync(CancellationToken ct)
    {
        await full.PollAsync(ct);
        var todo = full.Read(st => st.Subjects.Values.Where(s => s.Entries.GetValueOrDefault("sample") is { State: "done" } && !s.Entries.ContainsKey("check") && !s.Entries.ContainsKey("download")).Select(s => (s.Id, S: s.Entries["sample"], s.Pub)).OrderBy(x => x.Id, StringComparer.Ordinal).ToList());
        int n = 0;
        // 2026-12-13 (owner: "the download service feeds the scanner one check at a time"): the pass's checks start together (at most CheckParallelism at once), so the ones that wait on the streamed codes scan join
        // ONE scan's batch instead of one scan each (a scan was 20-40 s: the fourth waiting sample waited for three scans). Each check is independent and writes its own lines.
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, CheckParallelism), CancellationToken = ct }, async (x, t) => { if (await CheckSharedAsync(x.Id, x.S, x.Pub, t)) Interlocked.Increment(ref n); });
        return n;
    }

    /// <summary>The check of one finished sample and its lines (see <see cref="CheckSamplesAsync"/>). False: the check did not answer (said in the log); nothing was written.</summary>
    async Task<bool> CheckOneAsync(string id, QEntry sm, string? pub, CancellationToken ct)
    {
        {
            if (full.Read(st => st.Entry(id, "check") != null || st.Entry(id, "download") != null)) return true;   // 0.13.50: decided since the caller looked (a node's call and the pass can both list the same sample)
            JsonObject? rec; try { rec = await check(id, ct); }
            catch (BrokenSampleException b) { await ResampleAsync(id, sm, b.Message, ct); return true; }   // 0.13.84
            catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"download service: check of {id} failed ({e.Message}); it is asked again on the next pass"); return false; }
            if (rec == null) return false;
            var decision = (string?)rec["decision"] ?? "new"; var at = full.NowUtc(); bool skip = PreCheckDecision.IsSkip(decision); bool ai = AiHold.Flagged(rec);
            var url = sm.Job?.Url ?? "https://www.youtube.com/watch?v=" + id; var top = (rec["top"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
            var lines = new List<QLine> { QLine.Add(id, "check", new JobDescriptor { Stage = "check", JobId = id, Url = url, Priority = sm.Priority, AddedAt = at, Pub = pub, DuplicateOf = skip ? (string?)rec["matchUpload"] ?? (string?)top?["upload"] : null }, at, sm.Priority, at, skip ? "duplicate" : "done") };
            if (!skip) lines.Add(new QLine { T = "add", S = id, Stage = "download", Job = new JobDescriptor { Stage = "download", JobId = id, Url = url, MaxHeight = sm.Job?.MaxHeight, Format = sm.Job?.Format, Priority = sm.Priority, AddedAt = at, Pub = pub }, Pri = sm.Priority, Due = at, At = at, Hold = ai ? "ai" : null, AiScore = ai ? (double?)(rec["ai"] as JsonObject)?["score"] : null });
            await full.AppendLinesAsync(lines, ct);   // the check line goes first: a crash after it leaves a decided upload, and a settled one is entered below
            if (skip) await Handoff.EnterAsync(processing, new Handoff.Facts(id, "precheck", Title: (string?)rec["title"], Pub: pub, Priority: sm.Priority, Check: rec, State: "duplicate", Hold: null, AiScore: (double?)(rec["ai"] as JsonObject)?["score"], DuplicateOf: (string?)rec["matchUpload"] ?? (string?)top?["upload"], DuplicateShare: (double?)top?["share"], Url: url), ct);
            return true;
        }
    }

    /// <summary>"done download" is in the full log (fold-back ran first); now each such upload enters processing (create-only; the repair covers a crash between the two appends).</summary>
    public Task<int> EnterDownloadsAsync(CancellationToken ct) => Handoff.RepairAsync(full, processing, ct);

    /// <summary>0.13.39: how many prioritised items one pass may put into the work queue over its max.</summary>
    public const int JumpMax = 50;

    /// <summary>
    /// When ready items drop below half of the max, the next ready ones of the full queue (priority, then newest) join the work queue, up to the max.
    /// 0.13.39: a ready item whose priority is HIGHER than every live item of the work queue joins at once, whatever the fill (at most <see cref="JumpMax"/> a pass, even over the max): an upload somebody asked for by hand
    /// (enqueue --priority, priority set) is the next thing a downloader takes, not something that waits for half the work queue to drain.
    /// </summary>
    public async Task<int> TopUpAsync(CancellationToken ct)
    {
        await SampleFirstAsync(ct);   // 0.13.52: before anything can be handed out
        var now = work.NowUtc(); int addedRuns = await TopUpRunsAsync(now, ct);   // due refresh and classify go first (they are few and need no room)
        if (walk)
        {
            bool first = walkReach == null; int addedWalk = 0;
            if (WalkTable is { } tbl && srcConfig != null)
            {   // 0.13.134: nothing is put on the work queue ahead of time; the window is in memory and an upload is added when it is handed out (NextAsync)
                tableWindow = await TableWindowAsync(tbl, now, ct); walkReach = tableWindow.All || tableWindow.Reach == null ? (default, true) : (tableWindow.Reach.Value, false);
                addedWalk = await TopUpOwnAsync(now, ct);
                addedWalk += await QueueMembersAsync(tbl, now, ct);
            }
            else { tableWindow = null; addedWalk = await TopUpWalkAsync(now, ct); }
            if (first && walkReach != null) addedRuns += await TopUpRunsAsync(now, ct);   // the first look: how far the walk reaches is known only now, and the listings of the sources it has reached go out with it
            return addedRuns + addedWalk;
        }
        int live = work.Read(w => w.Subjects.Values.Count(s => s.Entries.Values.Any(e => !e.Final && !IsRun(e.Stage))));   // the few due runs do not count against the max
        if (live >= WorkMax / 2) return addedRuns + await JumpAsync(now, ct);
        int room = WorkMax - live;
        var pick = full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null && s.Id != null && !s.Id.StartsWith("ch-") && !s.Id.StartsWith("pl-"))
            .Select(s => (S: s, E: s.Entries.Values.Where(e => e.Stage is "sample" && Ready(e, now)).FirstOrDefault()))   // 0.13.55: samples only; a download is put on the work queue when it is handed out (HandOutDownloadAsync), never ahead of time
            .Where(x => x.E != null).OrderByDescending(x => x.E!.Priority).ThenByDescending(x => x.S.Pub ?? x.E!.Job?.Pub ?? "", StringComparer.Ordinal).ThenBy(x => x.S.Id, StringComparer.Ordinal)
            .Select(x => (x.S.Id, E: x.E!, x.S.Pub)).ToList());
        var have = work.Read(w => w.Subjects.Values.SelectMany(s => s.Entries.Keys.Select(k => s.Id + "/" + k)).ToHashSet(StringComparer.Ordinal)); int added = 0;
        var take = new List<(string Id, QEntry E, string? Pub)>();
        foreach (var x in pick) { if (take.Count >= room) break; if (have.Contains(x.Id + "/" + x.E.Stage)) continue; take.Add(x); }
        foreach (var chunk in JobQueue.Chunks(take, _ => 700))
            await work.AppendLinesAsync(st => { var at = work.NowUtc(); var l = chunk.Where(x => st.Entry(x.Id, x.E.Stage) == null).Select(x => { var j = x.E.Job ?? new JobDescriptor { Stage = x.E.Stage, JobId = x.Id }; j.Pub ??= x.Pub; return QLine.Add(x.Id, x.E.Stage, j, at, x.E.Priority, x.E.Due.Length > 0 ? x.E.Due : at); }).ToList(); added += l.Count; return l; }, ct);
        return added + addedRuns;
    }

    /// <summary>
    /// 0.13.52 (owner, 2026-11-24: "Everything should get a sample check"): no download is handed out for an upload that was never sampled. Every pending, unheld download of the full queue whose upload has
    /// no sample and no check entry becomes a sample entry (same body, priority, due and added time: <see cref="SampleFirst.Plan"/>); its check adds the download again when the upload is new.
    /// It runs at the start of every top-up, so it covers every way such a download comes to be (a classify decision, `classify set`, `enqueue`, an old entry) without each of them knowing the rule.
    /// A copy already in the work queue is dropped there first when nobody holds it; one a node is working on (or has finished, not folded back yet) is left to finish as it is.
    /// In 1,000 downloads on 2026-11-24 only 242 uploads had been sampled: the others were pending downloads from classify decisions, and their duplicates were found only after the download.
    /// </summary>
    public async Task<int> SampleFirstAsync(CancellationToken ct)
    {
        var at = full.NowUtc();
        var plan = full.Read(st => SampleFirst.Plan(st, at, out _, out _, out _, out _).Where(l => st.Entry(l.S, "download") is { State: "pending", Hold: null }).ToList());   // a held download stays a held download
        var ids = plan.Where(l => l.T == "add" && l.Stage == "sample").Select(l => l.S).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return 0;
        static bool Idle(QSubject? s) => s is { ClaimBy: null } && s.Entries.GetValueOrDefault("download") is { Final: false };
        if (work.Read(w => ids.Any(id => Idle(w.Get(id)))))
            foreach (var chunk in JobQueue.Chunks(ids.ToList(), _ => 120))
                await work.AppendLinesAsync(w => { var l = chunk.Where(id => Idle(w.Get(id))).Select(id => new QLine { T = "drop", S = id, Stage = "download" }).ToList(); return l.Count == 0 ? null : l; }, ct);
        ids.RemoveWhere(id => work.Read(w => w.Entry(id, "download") != null));   // claimed or finished there: it ends as the download it is
        var lines = plan.Where(l => ids.Contains(l.S)).ToList();
        for (int i = 0; i < lines.Count; )
        {   // an add and its drop stay in one append
            int n = Math.Min(JobQueue.BatchChunk, lines.Count - i); if (i + n < lines.Count && lines[i + n - 1].T == "add") n++;
            await full.AppendLinesAsync(lines.GetRange(i, n), ct); i += n;
        }
        if (ids.Count > 0) Log.Info($"download service: {ids.Count} pending download(s) of uploads never sampled became sample entries (sample first)");
        return ids.Count;
    }

    // ---------------------------------------------------------------- 0.13.128: the source walk (see SourceWalk)
    /// <summary>Tests: walk mode without a control file. Null: what control says (downloads.source).</summary>
    public bool? WalkOverride { get; set; }
    bool walk; DateTimeOffset walkLooked; (SourceWalk.Key Reach, bool All)? walkReach;
    /// <summary>The work queue's window is compared with the head of the walk at most this often while it is at least half full.</summary>
    public static readonly TimeSpan WalkLook = TimeSpan.FromSeconds(60);
    static readonly Comparer<(SourceWalk.Key Key, string? Pub, string Id)> WalkOrder = Comparer<(SourceWalk.Key Key, string? Pub, string Id)>.Create(SourceWalk.Compare);
    static bool IsUpload(QSubject s) => s.Id != null && !s.Id.StartsWith("ch-") && !s.Id.StartsWith("pl-");

    /// <summary>
    /// Walk mode's top-up: the first <see cref="SourceWalk.Window"/> ready samples in walk order are on the work queue, whatever else is there (a source moved up, an upload added by hand: no separate jump).
    /// Looked at when the window is under half full, and otherwise once a <see cref="WalkLook"/>. It also notes how far the walk reaches (the place of the window's last upload) for the listings.
    /// </summary>
    async Task<int> TopUpWalkAsync(string now, CancellationToken ct)
    {
        int live = work.Read(w => w.Subjects.Values.Count(s => s.Entries.Values.Any(e => !e.Final && !IsRun(e.Stage))));
        if (live >= SourceWalk.Window / 2 && Clock() - walkLooked < WalkLook) return 0;
        walkLooked = Clock();
        var head = full.Read(st =>
        {
            var src = SourceWalk.Sources(st, now);
            return st.Subjects.Values.Where(s => s.ClaimBy == null && IsUpload(s)).Select(s => (S: s, E: s.Entries.GetValueOrDefault("sample"))).Where(x => x.E != null && Ready(x.E, now))
                .Select(x => (x.S.Id, E: x.E!, Pub: x.S.Pub ?? x.E!.Job?.Pub, Key: SourceWalk.KeyOf(x.S, src))).OrderBy(x => (x.Key, x.Pub, x.Id), WalkOrder).Take(SourceWalk.Window).ToList();
        });
        walkReach = head.Count < SourceWalk.Window ? (default, true) : (head[^1].Key, false);   // fewer waiting than the window holds: the walk reaches every source
        var have = work.Read(w => w.Subjects.Values.SelectMany(s => s.Entries.Keys.Select(k => s.Id + "/" + k)).ToHashSet(StringComparer.Ordinal));
        var take = head.Where(x => !have.Contains(x.Id + "/sample")).Take(Math.Max(0, WorkMax + JumpMax - live)).ToList(); int added = 0;
        foreach (var chunk in JobQueue.Chunks(take, _ => 700))
            await work.AppendLinesAsync(st => { var at = work.NowUtc(); var l = chunk.Where(x => st.Entry(x.Id, "sample") == null).Select(x => { var j = x.E.Job ?? new JobDescriptor { Stage = "sample", JobId = x.Id }; j.Pub ??= x.Pub; return QLine.Add(x.Id, "sample", j, at, x.E.Priority, x.E.Due.Length > 0 ? x.E.Due : at); }).ToList(); added += l.Count; return l; }, ct);
        return added;
    }

    // ---------------------------------------------------------------- 0.13.134: the walk from the table (see TableWalk)
    /// <summary>The walk reads the table whenever one is attached.</summary>
    IMediaTable? WalkTable => walk && store != null ? MediaTables.For(store) : null;
    Dictionary<string, System.Text.Json.Nodes.JsonObject>? srcConfig;                         // source id -> its settings as its row holds them; null: the rows were not read yet
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> srcLastFull = new(StringComparer.Ordinal);           // source id -> its row's last full listing
    /// <summary>2026-12-16: the member rows read so far (an estimate of 260 B a row: the id, the title, the dates).</summary>
    public (long Bytes, long Items, long Sources) MemberCacheSize() { long n = 0; foreach (var m in memberCache.Values) n += m.Count; return (n * 260, n, memberCache.Count); }
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyCollection<SourceTable.Known>> memberCache = new(StringComparer.Ordinal);   // the member rows read so far; a source's are dropped when a listing of it is folded
    /// <summary>0.13.136: nodes ask for work at the same moment and the service's own pass runs beside them. The settings map and the ordered list are read and changed only under this gate
    /// (on 2026-12-02 a pass failed with "Collection was modified" while a request rebuilt the order from a map another one was writing).</summary>
    readonly SemaphoreSlim tableGate = new(1, 1);
    List<TableWalk.Src>? srcOrdered; TableWalk.Window? tableWindow; bool sourceRowsFailed;
    /// <summary>How many sources' member rows one hand-out may read from the table (one query each, a page per 1,000 rows): the rest of the window comes with the next asks.</summary>
    public const int MemberReadsPerPass = 4;
    /// <summary>Tests and `sources rows --walk`: the window the last top-up computed (null outside the table walk).</summary>
    public TableWalk.Window? TableWindow => tableWindow;

    /// <summary>
    /// Every source has a row in the table with its settings (TableWalk.ConfigOf): read once (one query of the <c>source</c> partition), then only the rows whose settings changed are written,
    /// in batches of 100. The settings are still changed through the queue's source entry (the commands, the phone); this carries them over within one pass.
    /// </summary>
    async Task SyncSourceRowsAsync(IMediaTable table, CancellationToken ct)
    {
        await tableGate.WaitAsync(ct);
        try { await SyncSourceRowsCoreAsync(table, ct); } finally { tableGate.Release(); }
    }
    async Task SyncSourceRowsCoreAsync(IMediaTable table, CancellationToken ct)
    {
        if (srcConfig == null)
        {
            var rows = await table.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", null, ct);
            foreach (var r in rows) srcLastFull[r.RowKey] = r.Str("lastFullAt");
            srcConfig = rows.ToDictionary(r => r.RowKey, r => TableWalk.ConfigOf(r), StringComparer.Ordinal); srcOrdered = null;
        }
        var want = full.Read(st => st.Subjects.Values.Where(s => s.Entries.ContainsKey("refresh")).Select(s => (s.Id, Config: TableWalk.ConfigOf(s.Id, s.Entries["refresh"]))).ToList());
        var diff = want.Where(x => !srcConfig.TryGetValue(x.Id, out var have) || TableWalk.Differs(x.Config, have)).ToList();
        for (int i = 0; i < diff.Count; i += SourceTable.BatchSize)
        {
            var chunk = diff.GetRange(i, Math.Min(SourceTable.BatchSize, diff.Count - i));
            await table.BatchInsertOrMergeAsync(SourceTable.SourcePartition, chunk.Select(x => (x.Id, x.Config.DeepClone().AsObject())).ToList(), ct);
            foreach (var x in chunk) { if (!srcConfig.TryGetValue(x.Id, out var have)) srcConfig[x.Id] = have = new(); foreach (var kv in x.Config) have[kv.Key] = kv.Value?.DeepClone(); }
            srcOrdered = null;
        }
        if (diff.Count > 0) Log.Info($"download service: {diff.Count} source row(s) written to the table (settings), {srcConfig.Count} source(s) there");
        sourceRowsFailed = false;
    }

    /// <summary>The next uploads of the walk from the table (TableWalk.NextAsync) against what the queues know.</summary>
    async Task<TableWalk.Window> TableWindowAsync(IMediaTable table, string now, CancellationToken ct)
    {
        List<TableWalk.Src> ordered;
        await tableGate.WaitAsync(ct);
        try { ordered = srcOrdered ??= TableWalk.Order(srcConfig!.Select(kv => TableWalk.SrcOf(kv.Key, kv.Value, srcLastFull.GetValueOrDefault(kv.Key)))); } finally { tableGate.Release(); }
        var onWork = work.Read(w => w.Subjects.Values.Where(s => s.Entries.ContainsKey("sample")).Select(s => s.Id).ToHashSet(StringComparer.Ordinal));
        // a never-listed source the walk can wait for: its listing has not failed for good and was not tried in the last day (one that was asked for already still counts: the walk waits for it)
        var notSince = Protocol.Utc(Clock() - SourceWalk.ListAgain);
        var listable = full.Read(st => st.Subjects.Values.Where(s => s.Entries.GetValueOrDefault("refresh") is { } e && e.State != "failed" && e.Hold == null && string.CompareOrdinal(e.Job?.LastPolled ?? "", notSince) < 0).Select(s => s.Id).ToHashSet(StringComparer.Ordinal));
        TableWalk.State StateOf(string id)
        {
            if (onWork.Contains(id) || handing.ContainsKey(id)) return TableWalk.State.Started;   // on the work queue: a node has it, or it is a candidate there already
            if (processing.Read(p => p.Get(id) != null)) return TableWalk.State.Started;
            return full.Read(st => st.Get(id) is not { } s ? TableWalk.State.New
                : s.ClaimBy == null && s.Entries.Count == 1 && s.Entries.GetValueOrDefault("sample") is { State: "pending", Hold: null } sm && Ready(sm, now) ? TableWalk.State.Waiting : TableWalk.State.Started);
        }
        return await TableWalk.NextAsync(ordered, async s => memberCache.TryGetValue(s.Id, out var m) ? (m, false) : (memberCache[s.Id] = (await SourceTable.ReadMembersAsync(table, s.Id, ct)).Values, true),
            StateOf, now, SourceWalk.Window, MemberReadsPerPass, SourceWalk.ListingsAhead, s => listable.Contains(s.Id));
    }

    /// <summary>The table walk hands a sample out: the upload gets its queue entry now if it has none ("things are added to the queue from an actual stage being initiated on them"), then the claim.</summary>
    async Task<Claimed?> HandOutSampleAsync(string node, TableWalk.Item it, string now, CancellationToken ct)
    {
        if (!handing.TryAdd(it.Id, 0)) return null;
        try
        {
            if (processing.Read(p => p.Get(it.Id) != null)) return null;
            if (it.NewJob != null) await full.AppendLinesAsync(st => st.Get(it.Id) != null ? null : [QLine.Add(it.Id, "sample", it.NewJob, now, it.Priority, now)], ct);
            var e = full.Read(st => st.Get(it.Id) is { ClaimBy: null } s ? s.Entries.GetValueOrDefault("sample") : null); if (e is not { State: "pending", Hold: null }) return null;
            await work.AppendLinesAsync(st => st.Entry(it.Id, "sample") != null ? null : [QLine.Add(it.Id, "sample", e.Job ?? new JobDescriptor { Stage = "sample", JobId = it.Id, Url = "https://www.youtube.com/watch?v=" + it.Id, AddedAt = now }, now, e.Priority, now)], ct);
            var h = await work.TryClaimForAsync(it.Id, node, (_, sub) => sub.ClaimBy == null && sub.Entries.GetValueOrDefault("sample") is { } x && x.Runnable(now) ? ["sample"] : null, ct);
            return h == null ? null : new Claimed(it.Id, "sample", h.Epoch, h.Lease, work.Paths.Active(it.Id));
        }
        finally { handing.TryRemove(it.Id, out _); }
    }

    /// <summary>How many sources one pass of the walk queues the never-queued members of (one member query each, then one append per chunk).</summary>
    public const int MemberQueueSourcesPerPass = 3;

    /// <summary>
    /// 0.13.156 (owner 2026-12-06: "it can be part of that process, that the things that currently haven't been queued end up getting queued"): the walk goes over the sources in priority order and queues each one's never-queued members from its
    /// member rows (no YouTube call) as sample entries at the source's priority. A few sources a pass; a source whose members are all in a queue (or unavailable, or gone) is done until its next listing; running again queues nothing twice.
    /// </summary>
    async Task<int> QueueMembersAsync(IMediaTable table, string now, CancellationToken ct)
    {
        List<TableWalk.Src> ordered;
        await tableGate.WaitAsync(ct);
        try { ordered = srcOrdered ??= TableWalk.Order(srcConfig!.Select(kv => TableWalk.SrcOf(kv.Key, kv.Value, srcLastFull.GetValueOrDefault(kv.Key)))); } finally { tableGate.Release(); }
        int added = 0, looked = 0;
        foreach (var s in ordered)
        {
            if (looked >= MemberQueueSourcesPerPass) break;
            if (s.NeverListed || membersDone.ContainsKey(s.Id)) continue;
            looked++;
            var members = memberCache.TryGetValue(s.Id, out var m) ? m : memberCache[s.Id] = (await SourceTable.ReadMembersAsync(table, s.Id, ct)).Values;
            var todo = WalkInspect.ToQueue(members, id => !NeverQueuedKnown(id)).Select(k => MemberJob(k, s.Id, s.Kind, s.YtId, s.MaxHeight, s.Priority, now)).ToList();
            foreach (var chunk in JobQueue.Chunks(todo, d => d.ToBytes().Length))
                await full.AppendLinesAsync(st =>
                {
                    var lines = chunk.Where(d => st.Get(d.JobId) == null && processing.Read(p => p.Get(d.JobId)) == null).Select(d => { d.Stage = "sample"; return QLine.Add(d.JobId, "sample", d, now, d.Priority, now); }).ToList();
                    added += lines.Count; return lines.Count == 0 ? null : lines;
                }, ct);
            membersDone[s.Id] = 0;
        }
        if (added > 0) Log.Info($"download service: the walk queued {added} never-queued member(s) of {looked} source(s)");
        return added;
    }

    /// <summary>The table walk leaves one kind of waiting sample to the queue: an upload added by hand (its own priority, or a priority set on it) belongs to no source's members. Those go on the work queue as before.</summary>
    async Task<int> TopUpOwnAsync(string now, CancellationToken ct)
    {
        var have = work.Read(w => w.Subjects.Values.SelectMany(s => s.Entries.Keys.Select(k => s.Id + "/" + k)).ToHashSet(StringComparer.Ordinal));
        var own = full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null && IsUpload(s) && s.Entries.GetValueOrDefault("sample") is { } e && Ready(e, now) && (e.Job?.OwnPriority != null || e.Job?.Explicit == true) && !have.Contains(s.Id + "/sample"))
            .Select(s => (s.Id, E: s.Entries["sample"], s.Pub)).Take(JumpMax).ToList());
        if (own.Count == 0) return 0;
        int added = 0;
        await work.AppendLinesAsync(st => { var at = work.NowUtc(); var l = own.Where(x => st.Entry(x.Id, "sample") == null).Select(x => { var j = x.E.Job!; j.Pub ??= x.Pub; return QLine.Add(x.Id, "sample", j, at, x.E.Priority, x.E.Due.Length > 0 ? x.E.Due : at); }).ToList(); added = l.Count; return l; }, ct);
        return added;
    }

    /// <summary>Walk mode: the due listings of the sources the walk has reached, in walk order, that the usual rule would not seed (a dynamic schedule while dynamic refresh is off); at most <paramref name="room"/>.</summary>
    List<(string Id, QEntry E)> WalkListings(string now, HashSet<string> have, int room)
    {
        if (room <= 0 || walkReach is not { } reach) return [];
        return full.Read(st =>
        {
            var src = SourceWalk.Sources(st, now);
            return src.Values.Where(x => x.ListingDue && (reach.All || x.Key.CompareTo(reach.Reach) <= 0) && !have.Contains(x.Id + "/refresh")).OrderBy(x => x.Key).Take(room).Select(x => (x.Id, st.Entry(x.Id, "refresh")!)).ToList();
        });
    }

    /// <summary>Walk mode's hand-out order: classify, the availability sweep and a listing asked for by hand first; then by the place of the source: its listing, its ready downloads, its samples, newest first.</summary>
    List<(bool Download, int I)> WalkSequence(List<(QSubject Subject, List<QEntry> Runnable)> cands, List<(string Id, int Priority)> downloads, string now, IReadOnlyList<TableWalk.Item>? fromTable = null) => full.Read(st =>
    {
        var src = SourceWalk.Sources(st, now); var items = new List<(int Tier, (SourceWalk.Key Key, string? Pub, string Id) At, int Sub, bool Download, int I)>();
        for (int i = 0; i < cands.Count; i++)
        {
            var (s, run) = cands[i]; var e = run[0];
            if (e.Stage == "refresh") items.Add((e.Priority >= Protocol.RefreshNowPriority ? 0 : 1, (src.TryGetValue(s.Id, out var x) ? x.Key : SourceWalk.Key.Last, null, s.Id), 0, false, i));
            else if (e.Stage == "sample") items.Add((1, (SourceWalk.KeyOf(st.Get(s.Id) ?? s, src), s.Pub ?? e.Job?.Pub, s.Id), 2, false, i));
            else items.Add((0, (default, null, s.Id), 0, false, i));
        }
        for (int i = 0; i < downloads.Count; i++)
            if (st.Get(downloads[i].Id) is { } s) items.Add((1, (SourceWalk.KeyOf(s, src), s.Pub ?? s.Entries.GetValueOrDefault("download")?.Job?.Pub, s.Id), 1, true, i));
        for (int i = 0; fromTable != null && i < fromTable.Count; i++) items.Add((1, (fromTable[i].Key, fromTable[i].Pub, fromTable[i].Id), 2, false, -1 - i));   // the table's window: samples, at their source's place
        return items.OrderBy(x => x.Tier).ThenBy(x => x.Tier == 0 ? default : x.At.Key).ThenBy(x => x.Sub).ThenBy(x => x.At, WalkOrder).Select(x => (x.Download, x.I)).ToList();
    });

    /// <summary>0.13.39: the ready items of the full queue with a priority above the work queue's highest live priority join the work queue (see <see cref="TopUpAsync"/>).</summary>
    async Task<int> JumpAsync(string now, CancellationToken ct)
    {
        // 0.13.77: the bar is the highest priority among the work queue's IDLE items (unclaimed, pending): an item a node holds is no longer waiting. Before, a claimed download at 200 kept every
        // other sample at 200 out of a work queue full of priority-0 samples (2026-11-26: the owner's picks stalled while the runners sampled leftovers)
        int top = work.Read(w => w.Subjects.Values.Where(s => s.ClaimBy == null).SelectMany(s => s.Entries.Values.Where(e => !e.Final && !IsRun(e.Stage) && e.State == "pending")).Select(e => e.Priority).DefaultIfEmpty(int.MinValue).Max());
        var have = work.Read(w => w.Subjects.Values.SelectMany(s => s.Entries.Keys.Select(k => s.Id + "/" + k)).ToHashSet(StringComparer.Ordinal));
        var jump = full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null && s.Id != null && !s.Id.StartsWith("ch-") && !s.Id.StartsWith("pl-"))
            .Select(s => (S: s, E: s.Entries.Values.Where(e => e.Stage is "sample" && Ready(e, now) && e.Priority > top).FirstOrDefault()))
            .Where(x => x.E != null && !have.Contains(x.S.Id + "/" + x.E!.Stage)).OrderByDescending(x => x.E!.Priority).ThenByDescending(x => x.S.Pub ?? x.E!.Job?.Pub ?? "", StringComparer.Ordinal).ThenBy(x => x.S.Id, StringComparer.Ordinal)
            .Take(JumpMax).Select(x => (x.S.Id, E: x.E!, x.S.Pub)).ToList());
        if (jump.Count == 0) return 0;
        int added = 0;
        await work.AppendLinesAsync(st => { var at = work.NowUtc(); var l = jump.Where(x => st.Entry(x.Id, x.E.Stage) == null).Select(x => { var j = x.E.Job ?? new JobDescriptor { Stage = x.E.Stage, JobId = x.Id }; j.Pub ??= x.Pub; return QLine.Add(x.Id, x.E.Stage, j, at, x.E.Priority, x.E.Due.Length > 0 ? x.E.Due : at); }).ToList(); added = l.Count; return l; }, ct);
        return added;
    }

    // ---------------------------------------------------------------- 0.13.126: the pipeline's counts for the phone (see QueueStats)
    string? statsKey;
    /// <summary>The counts now. Both queues are polled first (ranged reads of their logs' tails).</summary>
    public async Task<SortedDictionary<string, int>> StatsAsync(CancellationToken ct) { await full.PollAsync(ct); await processing.PollAsync(ct); await work.PollAsync(ct); return QueueStats.ForWalk(QueueStats.Count(full, processing, full.NowUtc(), work), tableWindow?.Steps.Sum(x => x.Open)); }
    /// <summary>Once per quarter hour (and at the first pass after a start): the counts go into the media table for the graph. A failure is logged and tried again at the next pass.</summary>
    public async Task RecordStatsAsync(CancellationToken ct)
    {
        if (store == null || MediaTables.For(store) is not { } table) return;
        var now = DateTimeOffset.Parse(full.NowUtc(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal); var key = QueueStats.RowKey(now);
        if (key == statsKey) return;
        try { await QueueStats.RecordAsync(table, await StatsAsync(ct), now, ct); statsKey = key; }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info("stats: the counts were not recorded: " + Redact.Sas(e.Message).Split('\n')[0]); }
    }
    public async Task<List<System.Text.Json.Nodes.JsonObject>> StatsHistoryAsync(int hours, CancellationToken ct) =>
        store == null ? [] : await QueueStats.HistoryAsync(MediaTables.For(store), DateTimeOffset.Parse(full.NowUtc(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal), hours, ct);

    // ---------------------------------------------------------------- 0.13.124: the owner's hand on a source (the phone's Sources tab)
    async Task<List<string>?> MembersAsync(string id, CancellationToken ct)
    {
        if (store == null) return null;
        try { return (await SourceMembers.ReadAsync(store, new Paths(full.Paths.Prefix), id, ct)).Members.Select(m => m.Id).ToList(); }
        catch (Exception e) { Log.Info($"sources: {id}: members.json could not be read ({Redact.Sas(e.Message).Split('\n')[0]}); only the uploads whose job records the source are touched"); return null; }
    }

    /// <summary>0.13.129: is work handed out in the order of the source walk (control download-source)?</summary>
    public bool WalkOn => walk;
    public async Task<List<SourceAdmin.Row>> SourcesAsync(CancellationToken ct)
    {
        await full.PollAsync(ct); await processing.PollAsync(ct);
        var table = store == null ? null : MediaTables.For(store);
        var lengths = await SourceAdmin.LengthsAsync(full, table, id => memberCache.TryGetValue(id, out var m) ? m : null, false, ct);   // 2026-12-15: the counts judge a member by its row, as the walk does
        var rows = await SourceAdmin.WithListingsAsync(SourceAdmin.List(full, lengths), table, ct);
        var acc = SourceAccount.ByRecordedSource(full, processing, lengths);   // 0.13.132: where every upload that records the source stands
        return rows.Select(r => r with { Account = acc.GetValueOrDefault(r.Id) ?? new(StringComparer.Ordinal) }).ToList();
    }
    // ---------------------------------------------------------------- 0.13.135: a source added from the phone (owner, 2026-12-02)
    public sealed record AddedSource(string Id, string Kind, string Name, bool Added, int Priority);

    /// <summary>
    /// Adds a followed source. <paramref name="kind"/>, <paramref name="ytId"/> and <paramref name="name"/> come from whoever resolved the URL (the phone, through Medusa); without them the URL itself
    /// must say what it is (a playlist's <c>list=</c>, a <c>/channel/UC...</c> address): the service never asks YouTube, so a @handle is refused with the reason.
    /// A new source is followed (schedule dynamic), a channel with its newest 100, a playlist whole; its first listing is due now. An existing source is left as it is (its priority too).
    /// </summary>
    public async Task<AddedSource> AddSourceAsync(string url, string? kind, string? ytId, string? name, int priority, string by, CancellationToken ct)
    {
        Tags.CheckPriority(priority);
        if (kind is not ("playlist" or "channel") || string.IsNullOrWhiteSpace(ytId))
        {
            var known = Sources.Classify(url ?? "") ?? throw new ArgumentException("this address does not say which channel or playlist it is (a @handle needs YouTube to resolve): add it from the app (0.1.11 or newer asks Medusa), or give the /channel/UC... or playlist?list=... address");
            kind = known.Kind; ytId = known.Id;
        }
        var job = JobDescriptor.NewSource(kind, ytId!.Trim(), string.IsNullOrWhiteSpace(name) ? ytId.Trim() : name.Trim(), "dynamic", ["videos"], false, kind == "playlist" ? -1 : 0, 480);
        job.Priority = priority;
        string? handle = kind == "channel" ? Sources.HandleOf(url) : null;   // 0.13.151: whoever resolved a @handle address has shown which channel the handle is: kept, so the list finds the source by it
        job.Handle = handle;
        await full.PollAsync(ct);
        bool made = await Sources.AddAsync(full, job, ct);
        var e = full.Read(st => st.Entry(job.JobId, "refresh"))!;
        if (!made && handle != null && e.Job is { Handle: null } had)
        {
            var upd = Sources.Clone(had); upd.Handle = handle; await full.AppendLinesAsync([new QLine { T = "upd", S = job.JobId, Stage = "refresh", Job = upd }], ct);
            e = full.Read(st => st.Entry(job.JobId, "refresh"))!;
        }
        Log.Info($"download service: source {job.JobId} ({job.Name}) {(made ? "added" : "exists already")} by {by}");
        return new AddedSource(job.JobId, e.Job?.Kind ?? kind, e.Job?.Name ?? job.Name!, made, SourceWalk.PriorityOf(e));
    }

    public sealed record AddedVideos(int Videos, int Added, int Existed);
    public const int MaxVideosPerAdd = 20_000;
    /// <summary>0.13.140 (owner 2026-12-03: "add videos from a source without adding a source", from the phone): the videos a lister found (a playlist, a channel, one video) become
    /// unclassified download entries at <paramref name="priority"/> (create-only, batched; the classifier and the sample come next). No source is made.</summary>
    public async Task<AddedVideos> AddVideosAsync(IReadOnlyList<RefreshStage.Entry> listed, int priority, string by, string? from, CancellationToken ct)
    {
        if (listed.Count > MaxVideosPerAdd) throw new ArgumentException($"{listed.Count} videos in one request; at most {MaxVideosPerAdd}");
        var jobs = ClassifyJobs.HandAdded(listed, priority);
        await full.PollAsync(ct);
        var made = jobs.Count == 0 ? [] : await ClassifyJobs.CreateUnclassifiedBatchAsync(full, jobs, ct);
        Log.Info($"download service: {jobs.Count} video(s) added by hand by {by}{(from is { Length: > 0 } f ? " from " + Redact.Sas(f) : "")}: {made.Count} new, {jobs.Count - made.Count} on the queue already; priority {priority}");
        return new AddedVideos(jobs.Count, made.Count, jobs.Count - made.Count);
    }

    // ---------------------------------------------------------------- 0.13.133: a listing handed straight to the service (owner, 2026-12-02)
    /// <summary>What a lister needs to list the source itself: its kind, YouTube id and tabs. Null: no such source. A halted source is refused.</summary>
    public async Task<JobDescriptor?> ListingSpecAsync(string id, CancellationToken ct)
    {
        await full.PollAsync(ct); var e = full.Read(st => st.Entry(id, "refresh")); if (e?.Job == null) return null;
        if (SourceWalk.IsHalted(e)) throw new ArgumentException("the source is halted: resume it first");
        return new JobDescriptor { Stage = "refresh", JobId = id, Kind = e.Job.Kind, Id = e.Job.Id, Name = e.Job.Name, Tabs = e.Job.Tabs, Url = e.Job.Url };
    }

    /// <summary>
    /// "The phone will call Medusa to list the source, get all of its members back, then just send that information to the service. The service will update the table and whatever else" (owner, 2026-12-02):
    /// a full listing made by whoever asked, folded exactly as a refresh run's is (member rows, what is new, missing or back, the source's row, the subscriber count). No queue item is made or waited for.
    /// A listing that was waiting for this source (asked for by hand, or due) is satisfied by it: the source is due again at its schedule's next time, or done. Returns the listing's one-line result.
    /// </summary>
    public async Task<string> FoldDirectListingAsync(string id, RunResult res, string by, CancellationToken ct)
    {
        if (res.Full != true || res.Listed == null) throw new ArgumentException("a full listing is needed (full: true and listed)");
        await full.PollAsync(ct); await processing.PollAsync(ct); await work.PollAsync(ct);
        var e = full.Read(st => st.Entry(id, "refresh")) ?? throw new ArgumentException($"no source {id}");
        if (SourceWalk.IsHalted(e)) throw new ArgumentException("the source is halted: resume it first");
        if (full.Read(st => st.Get(id)?.ClaimBy) != null || work.Read(w => w.Get(id)?.ClaimBy) != null) throw new InvalidOperationException("a node is listing this source right now");
        var at = full.NowUtc(); var job = Sources.Clone(e.Job ?? new JobDescriptor { Stage = "refresh", JobId = id });
        job.LastPolled = at; job.LastRun = "refresh"; job.LastRefresh = at; job.Run = "refresh"; job.Members = res.Listed.Count; job.Seen = []; job.Attempts = 0; job.LastError = null; job.Permanent = null; job.Result = null;
        var sched = Schedule.Of(job); var now = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        DateTimeOffset? next = sched.Periodic ? sched.Next(now) ?? now.AddDays(1) : null;
        if (next != null) job.NextRefresh = Protocol.Utc(next.Value);
        await work.AppendLinesAsync(w => w.Get(id) is { ClaimBy: null } ws && ws.Entries.ContainsKey("refresh") ? [new QLine { T = "drop", S = id, Stage = "refresh" }] : null, ct);   // a copy waiting for a node: no longer needed
        await FoldRefreshAsync(id, new QEntry { Stage = "refresh", State = next == null ? "done" : "pending", Due = next == null ? "" : Protocol.Utc(next.Value) }, job, res, at, ct);
        var table = store == null ? null : MediaTables.For(store);
        var said = table == null ? null : (await table.GetAsync(SourceTable.SourcePartition, id, ["lastResult"], ct))?.Str("lastResult");
        said ??= $"{res.Listed.Count} listed";
        Log.Info($"download service: {id} listed directly by {by}: {said}");
        return said;
    }

    /// <summary>0.13.132: one source by its member rows (see SourceAccount.OfMembersAsync). Null: it has none.</summary>
    public async Task<SourceAccount.Members?> SourceAccountAsync(string id, CancellationToken ct) { await full.PollAsync(ct); await processing.PollAsync(ct); return await SourceAccount.OfMembersAsync(full, processing, store == null ? null : MediaTables.For(store), id, ct); }

    /// <summary>One change request: any of priority, trusted, halted (true with an optional reason, false = resume). Returns one line per change made, for the page to show.</summary>
    public async Task<List<string>> SetSourceAsync(string id, int? priority, bool? trusted, bool? halted, string? reason, string by, CancellationToken ct, bool listNow = false)
    {
        await full.PollAsync(ct);
        if (full.Read(st => st.Entry(id, "refresh")) == null) throw new ArgumentException($"no source {id}");
        var said = new List<string>(); var mem = await MembersAsync(id, ct);
        if (halted == true)
        {
            var r = await SourceHalt.HaltAsync(full, work, processing, id, mem ?? [], string.IsNullOrWhiteSpace(reason) ? by : $"{by}: {reason.Trim()}", false, ct);
            said.Add($"halted: {r.Download} waiting entr{(r.Download == 1 ? "y" : "ies")} stopped in the download queue, {r.Process} in processing, {r.Work} taken off the work list{(r.Claimed > 0 ? $"; {r.Claimed} in a node's hands left alone" : "")}");
        }
        else if (halted == false)
        {
            var r = await SourceHalt.ResumeAsync(full, processing, id, mem ?? [], false, ct);
            said.Add($"resumed: {r.Download} entr{(r.Download == 1 ? "y" : "ies")} re-opened in the download queue, {r.Process} in processing");
        }
        if (trusted is { } t)
        {
            var r = await SourceAdmin.SetTrustedAsync(full, id, t, mem, false, ct);
            said.Add(t ? $"trusted: {r.Decided} unclassified upload(s) decided by the rules ({r.Candidates} go on), {r.Reopened} the AI had turned down opened again, {r.StillRejected} stay turned down by a rule" : "no longer trusted: new uploads go through the AI classify again");
        }
        if (priority is { } p)
        {
            int n = await SourceAdmin.SetPriorityAsync(full, id, p, mem, false, ct);
            said.Add($"priority {p}: {n} waiting upload(s) re-tagged");
        }
        if (listNow) said.Add(await SourceAdmin.ListNowAsync(full, id, ct) ? "listing due now: the next node that lists takes it, and its members are updated from what it sees" : "a node is listing it right now");
        Log.Info($"sources: {id} by {by}: {string.Join("; ", said)}");
        return said;
    }

    /// <summary>The refresh entries (channel / playlist subjects) and the classify singleton that are due and not in the work queue yet; classify carries its batch of unclassified uploads on the job.</summary>
    async Task<int> TopUpRunsAsync(string now, CancellationToken ct)
    {
        await SourceAdmin.DecideTrustedAsync(full, ct);   // 0.13.124: a trusted source's new uploads are decided by the rules here, before a classify batch is made
        if (store != null && MediaTables.For(store) is { } stb)
            try { await SyncSourceRowsAsync(stb, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { if (!sourceRowsFailed) Log.Info("download service: the source rows could not be brought up to date: " + Redact.Sas(e.Message)); sourceRowsFailed = true; }
        var have = work.Read(w => w.Subjects.Values.SelectMany(s => s.Entries.Keys.Select(k => s.Id + "/" + k)).ToHashSet(StringComparer.Ordinal));
        var ctl = store != null ? ControlFile.Parse((await store.GetAsync(work.Paths.Control, ct))?.Data) : new ControlFile(); bool dyn = ctl.DynamicRefreshOn, cls = ctl.ClassifyOn;
        bool was = walk; walk = WalkOverride ?? ctl.WalkOn; if (!walk) tableWindow = null; if (walk != was) { walkLooked = default; walkReach = null; Log.Info($"download service: work is handed out {(walk ? "in the order of the source walk" : "by the priority on each upload (the queue)")}"); }
        var due = full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null).SelectMany(s => s.Entries.Values.Where(e => IsRun(e.Stage) && Ready(e, now) && QueueSplit.RefreshSeedable(e, dyn, cls)).Select(e => (s.Id, E: e))).ToList())
            .Where(x => !have.Contains(x.Id + "/" + x.E.Stage)).OrderByDescending(x => x.E.Priority).ThenBy(x => x.E.Due, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
        if (walk)
        {
            // 0.13.128 (owner: "if a source hasn't been listed, the first task that a downloader should get is doing the listing"): a source never listed in full is listed before its uploads:
            // it is made due now the way a listing asked for by hand is. 0.13.131 (owner: "the walk should just go source by source"): only the sources the walk has reached, not every source up front.
            int asked = full.Read(st => st.Subjects.Values.Count(s => s.Entries.GetValueOrDefault("refresh") is { State: "pending" } r && r.Priority >= Protocol.RefreshNowPriority));
            if (asked < SourceWalk.ListingsAhead && walkReach is { } wr)
            {
                var first = full.Read(st => SourceWalk.FirstListings(st, now, Protocol.Utc(Clock() - SourceWalk.ListAgain), wr.All ? null : wr.Reach, WalkTable != null && srcConfig != null ? id => string.IsNullOrEmpty(srcLastFull.GetValueOrDefault(id)) : null).Take(SourceWalk.ListingsAhead - asked).ToList()); bool any = false;
                var passAt = DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
                foreach (var id in first) any |= await Sources.TriggerAsync(full, id, "refresh", ct, () => passAt);   // due at this pass's own time, so this pass seeds them
                if (any) due = full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null).SelectMany(s => s.Entries.Values.Where(e => IsRun(e.Stage) && Ready(e, now) && QueueSplit.RefreshSeedable(e, dyn, cls)).Select(e => (s.Id, E: e))).ToList())
                    .Where(x => !have.Contains(x.Id + "/" + x.E.Stage)).OrderByDescending(x => x.E.Priority).ThenBy(x => x.E.Due, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
            }
            // a source the walk has reached is listed when its listing is due, whatever its schedule's kind; a few at a time
            int waiting = work.Read(w => w.Subjects.Values.Count(s => s.Entries.GetValueOrDefault("refresh") is { Final: false })) + due.Count(x => x.E.Stage == "refresh");
            var seeded = due.Select(x => x.Id + "/" + x.E.Stage).ToHashSet(StringComparer.Ordinal); seeded.UnionWith(have);
            due.AddRange(WalkListings(now, seeded, SourceWalk.ListingsAhead - waiting));
        }
        if (due.Count == 0) return 0;
        var unclassified = due.Any(x => x.E.Stage == "classify") ? ClassifyJobs.ListUnclassified(full).Take(ClassifyBatch).Select(x => new ClassifyEntry { Id = x.Id, Title = x.Entry.Job?.Title, Duration = x.Entry.Job?.Duration, ChannelName = x.Entry.Job?.ChannelName, Availability = x.Entry.Job?.Availability, Misses = x.Entry.Job?.ClassifyMisses }).ToList() : [];
        string? classifyBlob = null;   // 0.13.108: the batch goes over in a blob (a queue line held only about 60 uploads); the line carries the blob's name
        if (unclassified.Count > 0 && store != null) { classifyBlob = work.Paths.Prefix + "jobs/download/results/classify-input.json"; await store.PutAsync(classifyBlob, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(unclassified), null, null, false, ct); }
        else if (unclassified.Count > 0) unclassified = ClassifyJobs.HandOver(unclassified.Select(e => (e.Id, new QEntry { Job = new JobDescriptor { Title = e.Title, Duration = e.Duration, ChannelName = e.ChannelName, Availability = e.Availability, ClassifyMisses = e.Misses } })), ClassifyBatch);   // no store (tests): 0.13.105's size cap
        string? availBlob = null;
        if (due.Any(x => x.E.Stage == "availability")) { if (store == null) due = due.Where(x => x.E.Stage != "availability").ToList(); else availBlob = await WriteAvailabilityInputAsync(ct); }
        if (due.Count == 0) return 0;
        int added = 0;
        foreach (var chunk in JobQueue.Chunks(due, _ => 200))
            await work.AppendLinesAsync(st =>
            {
                var at = work.NowUtc(); var l = new List<QLine>();
                foreach (var (id, e) in chunk)
                {
                    if (st.Entry(id, e.Stage) != null) continue;
                    var j = Sources.Clone(e.Job ?? new JobDescriptor { Stage = e.Stage, JobId = id }); j.Result = null;
                    if (e.Stage == "classify") { if (unclassified.Count == 0) continue; if (classifyBlob != null) { j.Entries = null; j.InputBlob = classifyBlob; } else j.Entries = unclassified; }
                    if (e.Stage == "availability") j.InputBlob = availBlob;   // nothing to decide: it stays in the full queue until there is
                    l.Add(QLine.Add(id, e.Stage, j, at, e.Priority, e.Due.Length > 0 ? e.Due : at));
                }
                added += l.Count; return l.Count == 0 ? null : l;
            }, ct);
        return added;
    }

    /// <summary>Drops the finished items (their outcome is folded back) so the work queue's next snapshot holds only live ones; then a rollover writes that snapshot.</summary>
    public async Task<int> ClearOutAsync(CancellationToken ct)
    {
        await work.PollAsync(ct); await full.PollAsync(ct);
        var gone = work.Read(w => w.Subjects.Values.Where(s => s.ClaimBy == null && s.Entries.Count > 0 && s.Entries.Values.All(e => e.Final)).Select(s => (s.Id, Entries: s.Entries.Values.ToList())).ToList())
            .Where(x => full.Read(f => x.Entries.All(e => f.Entry(x.Id, e.Stage) is { } fe && fe.State == e.State))).Select(x => x.Id).ToList();   // dropped only once the full queue has the same outcome
        foreach (var chunk in JobQueue.Chunks(gone, _ => 120))
            await work.AppendLinesAsync(chunk.Select(id => new QLine { T = "drop", S = id }), ct);
        return gone.Count;
    }

    public Task RollOverWorkAsync(CancellationToken ct) => work.RollOverAsync(ct);

    public sealed record Claimed(string Subject, string Stage, int Epoch, string Lease, string Active);

    /// <summary>POST /v1/download/next: tops the work queue up at once, then claims ONE ready item for <paramref name="node"/> with the claim line and the lease a node would make. Two concurrent callers never get the same item (the active file's lease decides). Null: nothing ready.</summary>
    /// <summary>0.13.60: is this stage switched on in control ("download" covers samples too)? Not set: on. The service hands nothing out while downloads are off, whatever the node that asks believes:
    /// the switch must hold against a node that has not seen it (an old version, a missed line).</summary>
    public Func<string, bool>? StageOn { get; set; }
    bool DownloadsOn => StageOn == null || StageOn("download");
    /// <summary>0.13.158 (fleet control): is this node (its id) switched on? A node set to drain or stop is handed nothing, whatever it believes (an old version, a missed control line). Not set: every node.</summary>
    public Func<string, bool>? NodeOn { get; set; }

    public async Task<Claimed?> NextAsync(string node, string[] stages, CancellationToken ct)
    {
        if (!DownloadsOn) return null;
        if (NodeOn != null && !NodeOn(node)) { Log.Info($"download service: {node} is draining or stopped (fleet control): nothing handed over"); return null; }
        await work.PollAsync(ct); await full.PollAsync(ct); await TopUpAsync(ct);
        var now = work.NowUtc(); var ok = stages.Length == 0 ? (Func<string, bool>)(_ => true) : st => Array.IndexOf(stages, st) >= 0;
        var look = await work.LookAsync(st => st is "sample" or "refresh" or "classify" && ok(st), null, ct);
        var cands = look.Candidates; var downloads = ok("download") ? ReadyDownloads(now) : []; int checkedNow = 0; var started = Clock(); bool noMoreDownloads = false;
        List<(bool Download, int I)> seq; var fromTable = walk && ok("sample") ? tableWindow?.Items : null;
        if (walk) seq = WalkSequence(cands, downloads, now, fromTable);
        else
        {   // the higher priority goes first; on a tie the download (its upload is one step further)
            seq = []; int ci = 0, di = 0;
            while (ci < cands.Count || di < downloads.Count) seq.Add(di < downloads.Count && (ci >= cands.Count || downloads[di].Priority >= cands[ci].Runnable.Max(e => e.Priority)) ? (true, di++) : (false, ci++));
        }
        foreach (var (download, i) in seq)
        {
            if (i < 0)
            {   // 0.13.134: an upload of the table's window (index -1 - i): its queue entry is made now, as its sample is handed out
                if (await HandOutSampleAsync(node, fromTable![-1 - i], now, ct) is { } tc) return tc;
                continue;
            }
            if (download)
            {
                if (noMoreDownloads) continue;
                var (id, _) = downloads[i];
                if (!handing.TryAdd(id, 0)) continue;   // another caller is on it right now (its check, its hand-out): this caller takes the next one, so nodes that ask at the same moment do not queue behind one check
                try
                {
                    bool stale = await IsStaleAsync(id, ct);
                    // enough checks for one call (each takes about 12 s and the node waits): the rest of this call is samples
                    if (stale && (checkedNow >= MaxChecksPerCall || Clock() - started > CheckTime)) { noMoreDownloads = true; continue; }
                    if (stale) checkedNow++;
                    if (await HandOutDownloadAsync(node, id, now, ct, verify: true) is { } c) return c;
                    if (stale && verifyFailed.ContainsKey(id)) noMoreDownloads = true;   // the check cannot run right now (a store limit, the index): no more of them in this call, or each would wait out its 30 min
                }
                finally { handing.TryRemove(id, out _); }
                continue;
            }
            var (s, runnable) = cands[i];
            var h = await work.TryClaimForAsync(s.Id, node, (_, sub) => sub.ClaimBy == null ? sub.Entries.Values.Where(e => e.Runnable(now) && ok(e.Stage) && e.Stage != "download").Select(e => e.Stage).Take(1).ToArray() : null, ct);
            if (h != null) return new Claimed(s.Id, runnable[0].Stage, h.Epoch, h.Lease, work.Paths.Active(s.Id));
        }
        // 0.13.132 (owner, 2026-12-02: "a downloader node that only runs the listing stage and then its next job would always be a listing job"): a node that asks for listings alone is never sent away
        // while a source still needs one. It is given the next source never listed in full, in walk order, then the next whose listing is due (whatever the kind of its schedule), walk mode or not.
        if (stages.Length == 1 && stages[0] == "refresh" && await NextListingAsync(now, ct) is { } lid)
        {
            var h = await work.TryClaimForAsync(lid, node, (_, sub) => sub.ClaimBy == null && sub.Entries.GetValueOrDefault("refresh") is { } e && e.Runnable(now) ? ["refresh"] : null, ct);
            if (h != null) return new Claimed(lid, "refresh", h.Epoch, h.Lease, work.Paths.Active(lid));
        }
        return null;
    }

    /// <summary>For a listing-only node: makes the next source that needs a listing due now and puts it on the work queue. Null: no source needs one.</summary>
    async Task<string?> NextListingAsync(string now, CancellationToken ct)
    {
        var onWork = work.Read(w => w.Subjects.Values.Where(s => s.Entries.ContainsKey("refresh")).Select(s => s.Id).ToHashSet(StringComparer.Ordinal));
        var id = full.Read(st => SourceWalk.FirstListings(st, now, Protocol.Utc(Clock() - SourceWalk.ListAgain)).FirstOrDefault(x => !onWork.Contains(x))
            ?? SourceWalk.Sources(st, now).Values.Where(x => x.ListingDue && !onWork.Contains(x.Id)).OrderBy(x => x.Key).Select(x => x.Id).FirstOrDefault());
        if (id == null) return null;
        var at = DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        if (!await Sources.TriggerAsync(full, id, "refresh", ct, () => at)) return null;   // due at this call's own time, so the top-up below takes it
        await TopUpRunsAsync(now, ct);
        return work.Read(w => w.Entry(id, "refresh")) != null ? id : null;
    }

    /// <summary>How many downloads one <see cref="NextAsync"/> call may check again before it falls back to samples (a check takes several seconds, the caller waits).</summary>
    public const int MaxChecksPerCall = 4;
    /// <summary>No further check starts once a call has spent this long checking: with one more check (about 12 s on the 2026-11-25 dry run) the answer still comes well inside the node's 90 s.</summary>
    public static readonly TimeSpan CheckTime = TimeSpan.FromSeconds(25);
    public const string Go = "go";

    /// <summary>0.13.55: the time the published search index was built (the serve's own cache answers). Null, or not set: nothing is known to be newer than a check, so no check is run again.</summary>
    public Func<CancellationToken, Task<DateTimeOffset?>>? IndexBuiltAt { get; set; }

    /// <summary>The uploads being handed out right now (their download is on the work queue for the moment between its add and its claim): <see cref="DropIdleDownloadsAsync"/> leaves them alone.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> handing = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string>>> verifying = new(StringComparer.Ordinal);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> verifyFailed = new(StringComparer.Ordinal);
    /// <summary>The clock for "a check that could not run is not tried again for a while" (tests set it).</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    public static readonly TimeSpan VerifyRetry = TimeSpan.FromMinutes(30);

    /// <summary>The downloads that may be handed out: pending, not held, due, of an upload that was sampled or checked, and not on the work queue already (there = handed out and running, or finished and not folded back yet). Priority first, then newest.</summary>
    List<(string Id, int Priority)> ReadyDownloads(string now)
    {
        var busy = work.Read(w => w.Subjects.Values.Where(s => s.Entries.ContainsKey("download")).Select(s => s.Id).ToHashSet(StringComparer.Ordinal));
        if (walk) return full.Read(st =>
        {
            var src = SourceWalk.Sources(st, now);
            return st.Subjects.Values.Where(s => s.ClaimBy == null && s.Entries.GetValueOrDefault("download") is { } e && Ready(e, now) && (s.Entries.ContainsKey("sample") || s.Entries.ContainsKey("check")) && !busy.Contains(s.Id))
                .Select(s => (S: s, E: s.Entries["download"])).OrderBy(x => (SourceWalk.KeyOf(x.S, src), x.S.Pub ?? x.E.Job?.Pub, x.S.Id), WalkOrder).Take(64).Select(x => (x.S.Id, x.E.Priority)).ToList();
        });
        return full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null && s.Entries.GetValueOrDefault("download") is { } e && Ready(e, now) && (s.Entries.ContainsKey("sample") || s.Entries.ContainsKey("check")) && !busy.Contains(s.Id))
            .Select(s => (S: s, E: s.Entries["download"])).OrderByDescending(x => x.E.Priority).ThenByDescending(x => x.S.Pub ?? x.E.Job?.Pub ?? "", StringComparer.Ordinal).ThenBy(x => x.S.Id, StringComparer.Ordinal)
            .Take(64).Select(x => (x.S.Id, x.E.Priority)).ToList());
    }

    /// <summary>Was the upload's check made before the published index was built? Then its verdict says nothing about the dramas indexed since.</summary>
    async Task<bool> IsStaleAsync(string id, CancellationToken ct)
    {
        var (sm, chk) = full.Read(st => (st.Entry(id, "sample"), st.Entry(id, "check")));
        if (sm is not { State: "done" } || chk == null || IndexBuiltAt == null) return false;   // no stored clips, or never checked the new way: nothing to run again
        if (verifyFailed.TryGetValue(id, out var until) && Clock() < until) return false;       // VerifyAsync answers "could not run" without trying
        return await IndexBuiltAt(ct) is { } built && string.CompareOrdinal(chk.FinishedAt ?? chk.Added, Protocol.Utc(built)) < 0;
    }

    /// <summary>
    /// 0.13.55 (owner, 2026-11-25: "roll the whole sampling into the download stage"; "As a part of the download we'll have it always do sampling"): no download starts on a verdict older than the index.
    /// When an upload was sampled earlier and the published index has been built since its check, the check runs again on the STORED clips (no YouTube request), against the index as it is now.
    /// "go": the download may be handed out (the check's time moves up). A duplicate now: the check and the download end as duplicate, the upload enters the catalog as one, nothing is downloaded.
    /// Only duplicates are decided here: the AI hold is left as the first check, the owner or the threshold set it (the same clips give the same score).
    /// Of 1,000 downloads on 2026-11-25, 824 had been sampled three days before; 65 of the first 558 processed were copies of dramas indexed in between.
    /// </summary>
    public async Task<string> VerifyAsync(string id, CancellationToken ct)
    {
        var mine = new Lazy<Task<string>>(() => VerifyOneAsync(id, CancellationToken.None));   // not the caller's token: another waiter still wants the answer
        var lazy = verifying.GetOrAdd(id, mine);
        try { return await lazy.Value.WaitAsync(ct); }
        finally { if (lazy.Value.IsCompleted) verifying.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(id, lazy)); }
    }

    async Task<string> VerifyOneAsync(string id, CancellationToken ct)
    {
        var (chk, dl, pub) = full.Read(st => (st.Entry(id, "check"), st.Entry(id, "download"), st.Get(id)?.Pub));
        if (dl is not { State: "pending" }) return "its download is " + (dl?.State ?? "gone");
        if (dl.Hold != null) return $"its download is held ({dl.Hold})";
        if (verifyFailed.TryGetValue(id, out var until) && Clock() < until) return "its check could not run; it is tried again later";
        if (!await IsStaleAsync(id, ct)) return Go;
        JsonObject? rec; try { rec = await check(id, ct); } catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"download service: the check of {id} before its download failed ({e.Message}); not handed out, tried again in {VerifyRetry.TotalMinutes:0} min"); rec = null; }
        if (rec == null) { verifyFailed[id] = Clock() + VerifyRetry; return "its check could not run; it is tried again later"; }
        verifyFailed.TryRemove(id, out _);
        var decision = (string?)rec["decision"] ?? "new"; var at = full.NowUtc(); bool skip = PreCheckDecision.IsSkip(decision);
        var url = dl.Job?.Url ?? chk!.Job?.Url ?? "https://www.youtube.com/watch?v=" + id; var top = (rec["top"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
        var dupOf = skip ? (string?)rec["matchUpload"] ?? (string?)top?["upload"] : null;
        var lines = new List<QLine> { new QLine { T = "done", S = id, Stage = "check", State = skip ? "duplicate" : "done", At = at, Job = new JobDescriptor { Stage = "check", JobId = id, Url = url, Priority = dl.Priority, AddedAt = chk!.Added, Pub = pub, DuplicateOf = dupOf } } };
        if (skip) lines.Add(new QLine { T = "done", S = id, Stage = "download", State = "duplicate", At = at });
        if (skip) await work.AppendLinesAsync(w => w.Get(id) is { ClaimBy: null } s && s.Entries.GetValueOrDefault("download") is { Final: false } ? [new QLine { T = "drop", S = id, Stage = "download" }] : null, ct);
        await full.AppendLinesAsync(lines, ct);   // the check line first, as in the first check
        if (!skip) return Go;
        await Handoff.EnterAsync(processing, new Handoff.Facts(id, "precheck", Title: (string?)rec["title"], Pub: pub, Priority: dl.Priority, Check: rec, State: "duplicate", Hold: null, AiScore: (double?)(rec["ai"] as JsonObject)?["score"], DuplicateOf: dupOf, DuplicateShare: (double?)top?["share"], Url: url), ct);
        Log.Info($"download service: {id} is a duplicate of {dupOf ?? "an indexed upload"} by the check before its download (first checked {chk.FinishedAt ?? chk.Added}): nothing is downloaded");
        return "duplicate of " + (dupOf ?? "an indexed upload") + ": nothing to download";
    }

    /// <summary>Puts one download on the work queue and claims it for <paramref name="node"/>, after <see cref="VerifyAsync"/> when asked. Null: not handed out (said in the log when the check stopped it), or another node has it.</summary>
    async Task<Claimed?> HandOutDownloadAsync(string node, string id, string now, CancellationToken ct, bool verify)
    {
        handing[id] = 0;
        try
        {
            if (verify && await VerifyAsync(id, ct) is var v && v != Go) return null;
            var dl = full.Read(st => st.Entry(id, "download")); if (dl is not { State: "pending", Hold: null }) return null;
            // 0.13.154: the tries so far go with it. Before, the work entry started at 0 every time, the node wrote "attempt 1" again, the fold back saw nothing new (pending, 1), and the full queue's due time
            // never moved: a download that kept failing was handed out again at once, for ever (round 18, 2026-12-05: one video 88 times). Now the node counts on from here, so the waits grow and the limit is reached.
            await work.AppendLinesAsync(st => { if (st.Entry(id, "download") != null) return null; var add = QLine.Add(id, "download", dl.Job ?? new JobDescriptor { Stage = "download", JobId = id, Url = "https://www.youtube.com/watch?v=" + id, AddedAt = now }, now, dl.Priority, now); if (dl.Attempts > 0) add.Attempt = dl.Attempts; return [add]; }, ct);
            var h = await work.TryClaimForAsync(id, node, (_, sub) => sub.ClaimBy == null && sub.Entries.GetValueOrDefault("download") is { } e && e.Runnable(now) ? ["download"] : null, ct);
            return h == null ? null : new Claimed(id, "download", h.Epoch, h.Lease, work.Paths.Active(id));
        }
        finally { handing.TryRemove(id, out _); }
    }

    /// <summary>
    /// A download nobody holds does not stay on the work queue: one that was handed out and failed (its attempt is folded back first), one an older service topped up ahead of time.
    /// It is handed out again from the full queue, checked again if the index has moved. So a node never finds a download to claim by itself, whatever its version.
    /// </summary>
    public async Task<int> DropIdleDownloadsAsync(CancellationToken ct)
    {
        bool IdleNow(QSubject? s) => s is { ClaimBy: null } && !handing.ContainsKey(s.Id) && s.Entries.GetValueOrDefault("download") is { Final: false };
        var idle = work.Read(w => w.Subjects.Values.Where(IdleNow).Select(s => s.Id).ToList());
        if (idle.Count == 0) return 0;
        int n = 0;
        foreach (var chunk in JobQueue.Chunks(idle, _ => 120))
            await work.AppendLinesAsync(w => { var l = chunk.Where(id => IdleNow(w.Get(id))).Select(id => new QLine { T = "drop", S = id, Stage = "download" }).ToList(); n += l.Count; return l.Count == 0 ? null : l; }, ct);
        if (n > 0) Log.Info($"download service: {n} download(s) nobody held left the work queue; they are handed out from the full queue");
        return n;
    }
}
