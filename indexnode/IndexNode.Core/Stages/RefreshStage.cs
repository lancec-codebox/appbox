using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// A followed source (playlist or channel). Its job runs a <b>lookup</b> (full listing: on add, or by hand) or a <b>refresh</b> (incremental: scheduled, or by hand); after a run
/// the engine rewrites the job as pending, due at the next scheduled time, or as done when there is none (schedule once/off). Listings are yt-dlp's flat listing, newest first, without cookies.
/// </summary>
public sealed partial class RefreshStage(ITools tools, IStore store, Func<DateTimeOffset>? clock = null, Func<int, int, int>? random = null) : IStageHandler
{
    public const int ListSize = 30;
    public const int SeenCap = 500;
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    /// <summary>0.13.220: the AI call for a source's verdict (default <see cref="SourceVerdict.Ai"/>); null: none is asked.</summary>
    public Func<string, CancellationToken, Task<(JsonObject Answer, string Model)>>? VerdictAi { get; init; }

    public sealed record Entry(string Id, string? ChannelId, string? ChannelName, double? Duration = null, string? Title = null, string? Availability = null, string? UploadDate = null, long? Timestamp = null);

    /// <summary>The yt-dlp --print template of a listing line (see <see cref="ParseLine"/>).</summary>
    public const string ListPrint = "%(id)s\t%(channel_id)s\t%(channel)s\t%(duration)s\t%(availability)s\t%(upload_date)s\t%(timestamp)s\t%(title)s";
    /// <summary>A channel's first poll looks this far back: its back catalogue goes to classification too.</summary>
    public const int ChannelFirstList = 100;

    [GeneratedRegex(@"^(\d+)\s*([smhd])$", RegexOptions.IgnoreCase)]
    private static partial Regex EveryRegex();

    public static TimeSpan ParseEvery(string? every)
    {
        if (string.IsNullOrWhiteSpace(every)) return TimeSpan.FromHours(1);
        var m = EveryRegex().Match(every.Trim());
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var n) || n <= 0) throw new ArgumentException($"bad interval '{every}' (use e.g. 30m, 1h, 1d)");
        return char.ToLowerInvariant(m.Groups[2].Value[0]) switch { 's' => TimeSpan.FromSeconds(n), 'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), _ => TimeSpan.FromDays(n) };
    }

    public static string[] ListingUrls(JobDescriptor j)
    {
        if (j.Kind == "playlist") return [$"https://www.youtube.com/playlist?list={j.Id}"];
        var tabs = j.Tabs is { Length: > 0 } t ? t : ["videos"];   // 0.13.2: videos only (a channel's Shorts are never dramas; classify's length rule dropped them all anyway)
        return tabs.Select(tab => $"https://www.youtube.com/channel/{j.Id}/{tab}").ToArray();
    }

    /// <summary>One yt-dlp line "id TAB channel_id TAB channel TAB duration TAB availability TAB title"; "NA" and empty fields mean missing.</summary>
    public static Entry? ParseLine(string line)
    {
        var p = line.TrimEnd('\r').Split('\t');
        var id = p[0].Trim();
        if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]{11}$")) return null;
        string? Field(int i) => p.Length > i && p[i].Trim() is { Length: > 0 } v && v != "NA" ? v : null;
        double? dur = Field(3) is { } d && double.TryParse(d, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv) ? dv : null;
        return new Entry(id, Field(1), Field(2), dur, p.Length > 7 && string.Join(' ', p[7..]).Trim() is { Length: > 0 } title && title != "NA" ? title : null, Field(4), Field(5), Field(6) is { } ts && long.TryParse(ts, out var tv) ? tv : null);
    }

    /// <summary>0.13.128: one more line, printed once per listed tab after its videos: the channel's subscriber count (yt-dlp's channel_follower_count of the listing itself).</summary>
    public const string SubsMark = "##subs", SubsPrint = "playlist:" + SubsMark + "\t%(channel_follower_count)s\t%(uploader_id)s\t%(channel)s";   // 0.13.151: and the channel's @handle and title
    /// <summary>The subscriber count the last <see cref="ListAsync"/> saw; null when the listing gave none (a playlist, an older yt-dlp).</summary>
    public long? LastSubscribers { get; private set; }
    public static long? ParseSubs(string line) { var p = line.TrimEnd('\r').Split('\t'); return p.Length > 1 && p[0] == SubsMark && long.TryParse(p[1].Trim(), out var n) && n >= 0 ? n : null; }

    /// <summary>0.13.151: what the listing's channel line said: the subscriber count, the @handle, YouTube's title for the channel. Each null when the line did not give it.</summary>
    public sealed record About(long? Subscribers, string? Handle, string? Title);
    public static About? ParseAbout(string line)
    {
        var p = line.TrimEnd('\r').Split('\t'); if (p[0] != SubsMark) return null;
        string? F(int i) => p.Length > i && p[i].Trim() is { Length: > 0 } v && v != "NA" ? v : null;
        return new About(F(1) is { } s && long.TryParse(s, out var n) && n >= 0 ? n : null, F(2) is { Length: > 1 } h && h[0] == '@' ? h : null, F(3));
    }
    public About LastAbout { get; private set; } = new(null, null, null);

    public async Task<List<Entry>> ListAsync(JobDescriptor j, int end, CancellationToken ct) { var (all, about) = await ListAboutAsync(tools, j, end, ct); LastSubscribers = about.Subscribers; LastAbout = about; return all; }

    /// <summary>0.13.133: the listing itself, with nothing but the tools (the phone's direct listing uses it): every video of the source's tabs, and the subscriber count when the listing gave one.</summary>
    public static async Task<(List<Entry> Listed, long? Subscribers)> ListWithAsync(ITools tools, JobDescriptor j, int end, CancellationToken ct) { var (all, about) = await ListAboutAsync(tools, j, end, ct); return (all, about.Subscribers); }

    /// <summary>0.13.151: the listing with everything its channel line said (<see cref="About"/>).</summary>
    public static async Task<(List<Entry> Listed, About About)> ListAboutAsync(ITools tools, JobDescriptor j, int end, CancellationToken ct)
    {
        var all = new List<Entry>(); var about = new About(null, null, null);
        string? lastError = null; int failed = 0;
        var urls = ListingUrls(j);
        foreach (var url in urls)
        {
            var r = await tools.RunYtDlpAsync(end > 0 ? ["--flat-playlist", "--no-warnings", "--playlist-end", end.ToString(), "--print", ListPrint, "--print", SubsPrint, url] : ["--flat-playlist", "--no-warnings", "--print", ListPrint, "--print", SubsPrint, url], ct);
            if (r.ExitCode != 0 && (r.Stderr ?? "").Contains("does not have a", StringComparison.OrdinalIgnoreCase) && r.Stderr!.Contains(" tab", StringComparison.OrdinalIgnoreCase)) continue;   // 0.13.2: a missing tab (a channel with no Shorts tab) is an empty listing, not a failure
            if (r.ExitCode != 0) { failed++; lastError = string.IsNullOrWhiteSpace(r.Stderr) ? $"yt-dlp exited {r.ExitCode} with no error output (listing {url})" : r.Stderr; continue; }
            foreach (var line in r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (ParseAbout(line) is { } ab) about = new About(ab.Subscribers is { } subs ? Math.Max(about.Subscribers ?? 0, subs) : about.Subscribers, about.Handle ?? ab.Handle, about.Title ?? ab.Title);
                else if (ParseLine(line) is { } e && all.All(x => x.Id != e.Id)) all.Add(e);
        }
        if (failed > 0 && failed == urls.Length) YtDlp.Throw(lastError ?? "");
        return (all, about);
    }

    /// <summary>A full listing as the result the download service folds (what a refresh run reports).</summary>
    public static RunResult FullResult(JobDescriptor job, IReadOnlyList<Entry> listed, long? subscribers, DateTimeOffset now, About? about = null)
    {
        var pubs = PubsOf(listed, now);
        return new RunResult { Full = true, Subscribers = job.Kind == "channel" ? subscribers : null, Handle = job.Kind == "channel" ? about?.Handle : null, ChannelTitle = job.Kind == "channel" ? about?.Title : null, Listed = listed.Select(e => new ListedEntry { Id = e.Id, Title = e.Title, Duration = e.Duration, ChannelId = e.ChannelId, ChannelName = e.ChannelName, Availability = e.Availability, Pub = pubs[e.Id].Pub, PubSource = pubs[e.Id].Source }).ToList() };
    }

    public static string RequestsDir(Paths p) => $"{p.Prefix}requests/sources/";

    /// <summary>
    /// Add requests from the admin page (requests/sources/&lt;id&gt;.json, written without yt-dlp or the storage key in the browser): resolved here on the
    /// yt-dlp node into watch jobs. A playlist is curated (its videos so far are downloaded, up to 200, and its channels followed); a channel is ingested
    /// (its new uploads, after its first look-back, go to classification). The request is marked done (with the job id) or failed (with the error).
    /// </summary>
    public async Task ResolveRequestsAsync(Paths paths, JobQueue queue, CancellationToken ct)
    {
        foreach (var b in await store.ListAsync(RequestsDir(paths), false, false, ct))
        {
            if (await store.GetAsync(b.Name, ct) is not { } body || JsonNode.Parse(body.Data) is not JsonObject req || req["state"]?.ToString() != "pending") continue;
            var url = req["url"]?.ToString() ?? "";
            try
            {
                bool playlist = Sources.Classify(url)?.Kind == "playlist";
                var job = await Sources.ResolveAsync(tools, url, req["schedule"]?.ToString() ?? "once", ["videos"], req["followChannels"]?.GetValue<bool>() ?? playlist, playlist ? -1 : 0, 480, ct);
                bool made = await Sources.AddAsync(queue, job, ct);
                req["state"] = "done"; req["jobId"] = job.JobId; req["name"] = job.Name; req["note"] = made ? "watch job created" : "already watched";
                Log.Info($"watch: source request {url} -> {job.JobId} ({job.Name}){(made ? "" : " (already followed)")}");
            }
            catch (Exception e) when (e is not OperationCanceledException) { req["state"] = "failed"; req["error"] = Redact.Sas(e.Message.Length > 300 ? e.Message[..300] : e.Message); Log.Info($"watch: source request {url} failed: {req["error"]}"); }
            req["resolvedAt"] = Protocol.Utc(now());
            await store.PutAsync(b.Name, JsonSerializer.SerializeToUtf8Bytes(req), null, null, false, ct);
        }
    }

    /// <summary>0.13.16: every listed upload's publish time: its own (listing timestamp or upload_date), else an estimate that keeps the listing order (newest first).</summary>
    public static Dictionary<string, (string Pub, string Source)> PubsOf(IReadOnlyList<Entry> listed, DateTimeOffset anchor)
    {
        var filled = PubTime.Fill(listed.Select(e => PubTime.FromListing(e.Timestamp, e.UploadDate) is { } p ? ((string?)p, (string?)PubTime.Listing) : (null, null)).ToList(), anchor);
        var res = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        for (int i = 0; i < listed.Count; i++) res[listed[i].Id] = filled[i];
        return res;
    }

    /// <summary>Answers the admin page's add requests; run by the refresh node about once a minute, whether or not any source is due.</summary>
    public Task HousekeepingAsync(Paths paths, JobQueue queue, CancellationToken ct) => ResolveRequestsAsync(paths, queue, ct);

    /// <summary>What the next claim does: the job's own record ("lookup" | "refresh"), else a job written before 0.10.3 that has never run is a lookup and any other is a refresh.</summary>
    public static string KindOf(JobDescriptor j) => j.Run is "lookup" or "refresh" ? j.Run : j.Seen == null ? "lookup" : "refresh";

    public async Task RunAsync(JobContext ctx)
    {
        var job = ctx.Job; var ct = ctx.Token; var paths = ctx.Paths;
        var queue = ctx.Queue ?? throw new InvalidOperationException("refresh runs on the queue");
        bool onWork = queue.Paths.IsWorkQueue;   // 0.13.26: a downloader works from the work queue: it writes nothing into any queue but hands the result back on its done line; the download service folds it into the full queue
        if (!onWork) await HousekeepingAsync(paths, queue, ct);
        if (string.IsNullOrEmpty(job.Id) || job.Kind is not ("playlist" or "channel")) throw new PermanentFailure("refresh job needs kind (playlist|channel) and id");
        var schedule = Schedule.Of(job);
        var run = KindOf(job); bool lookup = run == "lookup";
        ctx.Report(run, job.Name);

        // 0.13.117: every run lists the WHOLE source (flat, every page, newest first) and reports what it saw; it reads nothing from the store (no members.json, no seen list).
        // The download service compares the listing with the media table (member-<source> rows) and decides what is new, missing or back.
        bool firstPoll = job.LastPolled == null;
        var listed = await ListAsync(job, 0, ct);
        var addedAt = Protocol.Utc(now());
        var pubs = PubsOf(listed, now());
        var result = new RunResult
        {
            Full = true, Subscribers = job.Kind == "channel" ? LastSubscribers : null, Handle = job.Kind == "channel" ? LastAbout.Handle : null, ChannelTitle = job.Kind == "channel" ? LastAbout.Title : null,
            Listed = listed.Select(e => new ListedEntry { Id = e.Id, Title = e.Title, Duration = e.Duration, ChannelId = e.ChannelId, ChannelName = e.ChannelName, Availability = e.Availability, Pub = pubs[e.Id].Pub, PubSource = pubs[e.Id].Source }).ToList(),
        };

        // 0.13.220: a source with no verdict gets one from its listing (one AI call); a failed call leaves the listing as it is, and the next one asks again
        if (job.Verdict == null && result.Full == true && listed.Count > 0 && (VerdictAi ?? SourceVerdict.Ai) is { } vai)
        {
            try
            {
                var item = SourceVerdict.ItemOf(job, listed.Select(e => (e.Title, e.Duration)));
                var (got, problems) = await SourceVerdict.AskAsync(vai, [item], addedAt, ct);
                if (got.TryGetValue(job.JobId, out var vr)) result.Verdict = vr;
                else Log.Info($"{run} {job.JobId}: no source verdict ({string.Join("; ", problems)})");
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"{run} {job.JobId}: the source verdict failed ({Redact.Sas(e.Message)})"); }
        }

        if (job.FollowChannels == true)
        {
            var done = new HashSet<string>(); var follow = new List<JobDescriptor>();
            foreach (var e in listed)
            {
                var cid = e.ChannelId;
                string? cname = e.ChannelName;
                if (cid == null && lookup)   // a lookup asks YouTube for a channel the listing did not name; a refresh does not (its listing is the whole source every time)
                {
                    var r = await tools.RunYtDlpAsync(["--no-warnings", "--skip-download", "--print", "%(channel_id)s\t%(channel)s", $"https://www.youtube.com/watch?v={e.Id}"], ct);
                    var line = r.ExitCode == 0 ? r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split('\t') : null;
                    if (line != null && line[0].Trim() is { Length: > 0 } c && c != "NA") { cid = c; cname ??= line.Length > 1 && line[1].Trim() != "NA" ? line[1].Trim() : null; }
                }
                if (cid == null || !done.Add(cid)) continue;
                var ch = JobDescriptor.NewSource("channel", cid, cname ?? cid, "once", ["videos"], false, 0, job.MaxHeight ?? 480); // Shorts are never dramas
                ch.Source = job.JobId; ch.AddedAt = addedAt; ch.Priority = job.Priority;
                follow.Add(ch);
            }
            if (onWork) { foreach (var ch in follow) ch.Run = "lookup"; result.Follow = follow; }
            else foreach (var ch in await Sources.AddBatchAsync(queue, follow, ct)) Log.Info($"{run} {job.JobId}: now following channel {ch.Name} ({ch.Id})");
        }
        job.Members = listed.Count;

        job.Seen = [];   // an empty list marks a source that has been looked at (KindOf); the members live in the media table
        job.LastPolled = addedAt; job.LastRun = run;
        if (lookup) job.LastLookup = addedAt; else job.LastRefresh = addedAt;
        job.Run = "refresh";
        job.Attempts = 0; job.LastError = null; job.Permanent = null;
        DateTimeOffset? next;
        string tierText = "";
        if (schedule.IsDynamic)
        {
            // 0.13.0 (owner): the tier follows the time since the source was last MODIFIED, recorded here: the last refresh that saw its set change. Only a channel's first poll
            // uses the newest upload's approximate date from the listing (a dead channel must not look freshly changed); a playlist's first poll counts as changed now.
            var nowT = now();
            if (firstPoll)
            {
                var newest = listed.Select(e => DynamicSchedule.ParseUploadDate(e.UploadDate)).Where(d => d != null).Select(d => d!.Value).DefaultIfEmpty().Max();
                DateTimeOffset? first = job.Kind == "playlist" ? nowT : newest == default ? null : newest;
                job.LastModified = first == null ? null : Protocol.Utc(first.Value);
            }
            // a later change of the set (a new upload) is seen by the download service, which compares the listing with the table and moves the modified time
            DateTimeOffset? modified = DateTimeOffset.TryParse(job.LastModified, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var lm) ? lm : null;
            if (DynamicSchedule.IsInactive(nowT, modified)) { next = null; job.Inactive = true; tierText = ", inactive (last modified over a year ago)"; }
            else
            {
                job.Inactive = null;
                int tier = DynamicSchedule.Tier(nowT, modified);
                next = nowT + DynamicSchedule.Delay(tier, random);
                tierText = $", tier {DynamicSchedule.TierText(tier)}";
            }
        }
        else next = schedule.Next(now());
        job.NextRefresh = next == null ? null : Protocol.Utc(next.Value);
        result.Modified = job.LastModified;
        job.Result = await RunResults.SpillAsync(store, paths, job.JobId, result, ct);
        ctx.NextDue = job.NextRefresh; // once / off: the job is done until triggered by hand
        Log.Info($"{run} {job.JobId}: {listed.Count} listed (full); schedule {schedule.Describe()}{tierText}{(next != null ? ", next " + job.NextRefresh : "")}");
    }
}
