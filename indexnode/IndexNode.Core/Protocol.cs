using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace IndexNode;

public static partial class Protocol
{
    /// <summary>Name of the speech model whose output the ASR step stores under asr/ (the cache key of the process zips).</summary>
    public const string AsrModelName = "sensevoice";
    /// <summary>The processing steps, each its own job stage (jobs/&lt;step&gt;/&lt;id&gt;.json).</summary>
    public static readonly string[] StepStages = ["frames", "sscd", "centers", "dino", "thumbs", "clip", "transcribe", "ocrsubs", "cast", "sync", "describe", "translate"];
    /// <summary>The step jobs an upload gets by default (download, enqueue, sources): every step stage except the opt-in one (dino: owner 2026-11-16, not part of ingest; clip is part of ingest again since 2026-12-11), which runs only when asked for (process --job --steps).</summary>
    public static readonly string[] IngestStepStages = StepStages.Where(s => s is not "dino").ToArray();
    /// <summary>"process" is the legacy all-in-one stage: its jobs fan out into step jobs.</summary>
    public static readonly string[] Stages = ["sample", "check", "download", "process", .. StepStages, "refresh", "classify", "availability", "actors", "search-index", "actors-index"];
    /// <summary>Stages that decode or run models and so share the thread budget.</summary>
    public static readonly string[] HeavyStages = ["process", "frames", "sscd", "centers", "dino", "thumbs", "clip", "transcribe", "ocrsubs", "cast"];
    public static bool IsStep(string stage) => StepStages.Contains(stage);
    /// <summary>Stage zips (relative to videos/&lt;id&gt;/) a step job waits for before a node claims it: a zip's existence is its stage's completion signal (0.10.0).</summary>
    public static string[] NeedsOf(string step) => step switch
    {
        "sscd" or "dino" or "clip" or "thumbs" => ["frames.zip"],
        // 0.11.0: the per-drama centers are built from the stored SSCD vectors
        "centers" => ["sscd.zip"],
        // 0.7: cast reads the stored frames (no keyframes), after the SSCD pass has rewritten their index; jobs created before keep their stored needs
        "cast" => ["frames.zip", "sscd.zip"],
        "sync" => ["transcribe.zip", "ocrsubs.zip"],
        "describe" => ["transcribe.zip", "ocrsubs.zip", "cast.zip"],
        "translate" => ["describe.zip"],
        _ => [],
    };
    /// <summary>A need as stored in a job written before 0.10.0 (a loose file) becomes the stage zip that holds it now: frames/manifest.json -> frames.zip, asr/... -> transcribe.zip, describe.json -> describe.zip. Zip names pass through; keyframes/ is part of frames.zip.</summary>
    public static string NormalizeNeed(string need)
    {
        if (need.EndsWith(".zip", StringComparison.Ordinal) && !need.Contains('/')) return need;
        return StageLayout.StageOf(need) is { } st && st != "download" || need is "info.json" or "downloaded.json" or "description.txt" or "thumb.jpg" ? (need is "downloaded.json" or "info.json" or "description.txt" or "thumb.jpg" ? "download.zip" : StageLayout.StageOf(need) + ".zip") : need;
    }
    public static string[] NormalizeNeeds(IEnumerable<string> needs) => needs.Select(NormalizeNeed).Distinct(StringComparer.Ordinal).ToArray();
    public static readonly TimeSpan NeedsRetry = TimeSpan.FromMinutes(2);
    /// <summary>What a desktop node runs by default: downloads go to the phone, so download is opt-in (--stages).</summary>
    // owner 2026-11-14: only the yt-dlp nodes (residential downloaders) touch YouTube: download, watch and comments are opt-in there
    // (--stages download,watch,comments); processing nodes run the steps and classify (which needs an AI endpoint)
    public static readonly string[] DefaultNodeStages = ["process", "classify"]; // "process" stands for every step stage too (see ExpandStages)

    /// <summary>"process" means the legacy stage and all step stages.</summary>
    public static string[] ExpandStages(IEnumerable<string> stages) =>
        stages.Select(CanonicalStage).SelectMany(s => s == "process" ? new[] { "process" }.Concat(StepStages) : [s]).Distinct().ToArray();

    /// <summary>0.10.3: the "watch" stage is now "refresh"; the old name is accepted everywhere (--stages, control.json, --stage).</summary>
    public static string CanonicalStage(string stage) => stage.Equals("watch", StringComparison.OrdinalIgnoreCase) ? "refresh" : stage;

    /// <summary>A source's lookup or refresh job is claimed at this priority when it is made due by hand or on add (the job body keeps the source's own priority, which its videos inherit).</summary>
    public const int RefreshNowPriority = 500;
    // 2026-12-11: clip (MetaClip frame vectors for the search segments) is back in the default pipeline, right after sscd (owner-approved); it replaces the 2026-11-14 SigLIP-era opt-out.
    public static readonly string[] DefaultSteps = ["frames", "sscd", "clip", "centers", "thumbs", "transcribe", "ocrsubs"];
    public const int LeaseSeconds = 60;
    public const int MaxAttempts = 3;
    /// <summary>0.13.154 (owner 2026-12-05: "growing waits ... an actual firm max retry count ... start with a max retry count of 10"): a download is tried this many times before it is failed for good. A video YouTube says is gone (unavailable, private, removed: YtDlp.Classify) never gets here: it fails for good on the first try.</summary>
    public const int MaxDownloadAttempts = 10;
    public static int MaxAttemptsFor(string? stage) => stage == "download" ? MaxDownloadAttempts : MaxAttempts;
    /// <summary>The wait before a step that failed (not for good) is tried again: 2, 4, 8 ... minutes, at most 6 hours.</summary>
    public static TimeSpan TransientWait(int attempts) => TimeSpan.FromMinutes(Math.Min(360, Math.Pow(2, Math.Clamp(attempts, 0, 30))));

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
    public static string NowUtc() => Utc(DateTimeOffset.UtcNow);

    [GeneratedRegex(@"(?:v=|youtu\.be/|/shorts/|/embed/|/live/)([A-Za-z0-9_-]{11})(?![A-Za-z0-9_-])")]
    private static partial Regex YoutubeIdRegex();

    /// <summary>YouTube video id (11 chars), or a hash of the URL otherwise.</summary>
    public static string JobIdFor(string url)
    {
        var m = YoutubeIdRegex().Match(url);
        if (m.Success && Regex.IsMatch(url, @"(?i)(youtube\.com|youtu\.be|youtube-nocookie\.com)")) return m.Groups[1].Value;
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(url.Trim()));
        return "u" + Convert.ToHexString(h)[..15].ToLowerInvariant();
    }
}

public sealed class Paths(string prefix, string? queueDir = null)
{
    public string Prefix { get; } = prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/";
    /// <summary>0.13.26: the folder one queue lives in. The pre-split layout keeps it in jobs/; after `queue split` the processing queue is jobs/process/, the download queue jobs/download/ and the downloaders' work queue jobs/download/work/. Each folder holds queue.log, queue.N.log, the snapshot and active/.</summary>
    public string QueueDir { get; } = queueDir ?? (prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/") + "jobs/";
    public bool IsLegacyLayout => QueueDir == Prefix + "jobs/";
    /// <summary>0.13.26: true for the downloaders' work queue (jobs/download/work/).</summary>
    public bool IsWorkQueue => QueueDir == Prefix + "jobs/download/work/";
    /// <summary>Where a downloader puts a large refresh result (read and deleted by the download service when it folds the run back).</summary>
    public string RunResult(string subject, string stamp) => $"{Prefix}jobs/download/results/{subject}-{stamp}.json";
    public const string MovedName = "moved.json";
    /// <summary>The marker `queue split` writes (create-only): the queue moved; a node reads it once at start and follows it.</summary>
    public string Moved => $"{Prefix}jobs/{MovedName}";
    public Paths ProcessQueue => new(Prefix, $"{Prefix}jobs/process/");
    public Paths DownloadQueue => new(Prefix, $"{Prefix}jobs/download/");
    public Paths DownloadWork => new(Prefix, $"{Prefix}jobs/download/work/");
    /// <summary>0.13.0 queue: the first log segment, the later numbered segments, the snapshot and the per-subject reservations (all under jobs/, never ghosted).</summary>
    public string QueueLog => $"{QueueDir}queue.log";
    public string QueueSegment(int n) => n <= 1 ? QueueLog : $"{QueueDir}queue.{n}.log";
    /// <summary>The snapshot as 0.13.0 first wrote it (plain JSON, 25 MB on the real store); still read when the .gz does not exist yet.</summary>
    public string QueueSnapshot => $"{QueueDir}queue.snapshot.json";
    public string QueueSnapshotGz => $"{QueueDir}queue.snapshot.json.gz";
    public string ActiveDir => $"{QueueDir}active/";
    public string Active(string subject) => $"{QueueDir}active/{subject}.json";
    /// <summary>The ids a source has already listed (kept out of the log lines: up to 500 ids).</summary>
    public string SourceSeen(string sourceId) => $"{Prefix}sources/{sourceId}/seen.json";
    public string Job(string stage, string id) => $"{Prefix}jobs/{stage}/{id}.json";
    public string JobsDir(string stage) => $"{Prefix}jobs/{stage}/";
    public string Video(string id, string file) => $"{Prefix}videos/{id}/{file}";
    public string VideoDir(string id) => $"{Prefix}videos/{id}/";
    /// <summary>0.13.9: a drama's frames file, the lookup readers' only source of its frames (never centers.zip).</summary>
    public string FramesFile(string id) => $"{Prefix}search/frames/{id}.bin";
    /// <summary>0.13.10: a drama's retained frames (the ones no earlier drama covers), the same format as the frames file; the index is built from it when it exists.</summary>
    public string RetainedFile(string id) => $"{Prefix}search/retained/{id}.bin";
    public string RetainedDir => $"{Prefix}search/retained/";
    public string FramesDir => $"{Prefix}search/frames/";
    /// <summary>0.13.0: the control file lives with the queue (jobs/control.json). The old index/control.json stays mode=stop for ever (so old binaries never resume on the old store) and is never read.</summary>
    public string Control => $"{Prefix}jobs/control.json";
    public string LegacyControl => $"{Prefix}control.json";
    /// <summary>index/sources/&lt;id&gt;/members.json: every video the last lookup or refresh listed in the source (for the catalog).</summary>
    public string SourceMembers(string sourceId) => $"{Prefix}sources/{sourceId}/members.json";
    /// <summary>The pre-0.10.3 name of the refresh jobs folder (migrated on first touch).</summary>
    public string LegacyWatchDir => $"{Prefix}jobs/watch/";
    public string Node(string nodeId) => $"{Prefix}nodes/{nodeId}.json";
    public string Seed(string file) => $"{Prefix}seeds/{file}";
    public string NodesDir => $"{Prefix}nodes/";
    public string Hold(string videoId) => $"{Prefix}index/holds/{videoId}.json";
    public string HoldsDir => $"{Prefix}index/holds/";
}

public static class Tags
{
    public const string Stage = "idx_stage", State = "idx_state", Added = "idx_added", Due = "idx_due", Kind = "idx_kind", Priority = "idx_priority";
    /// <summary>When the classify job decided a download job (UTC, set on pending candidates and on rejections): "classify list --rejected --since" finds rejections by it.</summary>
    public const string Classified = "idx_classified";

    public const int MinPriority = -1000, MaxPriority = 1000;

    /// <summary>Throws unless <paramref name="p"/> is within -1000..1000.</summary>
    public static int CheckPriority(int p) => p is >= MinPriority and <= MaxPriority ? p : throw new ArgumentOutOfRangeException(nameof(p), $"priority {p} is outside {MinPriority}..{MaxPriority}");

    /// <summary>idx_priority of a job blob: a plain integer string; missing, unparsable or out of range counts as 0.</summary>
    public static int PriorityOf(IReadOnlyDictionary<string, string> tags) =>
        tags.TryGetValue(Priority, out var s) && int.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is >= MinPriority and <= MaxPriority ? p : 0;

    /// <summary>Claim order: priority descending, then idx_added ascending, then blob name.</summary>
    public static IEnumerable<BlobEntry> ClaimOrder(IEnumerable<BlobEntry> blobs) =>
        blobs.OrderByDescending(b => PriorityOf(b.Tags)).ThenBy(b => b.Tags.GetValueOrDefault(Added) ?? "", StringComparer.Ordinal).ThenBy(b => b.Name, StringComparer.Ordinal);

    /// <summary>Find Blobs by Tags returns ONLY the tags the where expression names, so a result sorted by priority and date saw neither (every job looked like priority 0 with no date: claims came in blob-name order). This runs the query and its three variants and merges them by blob name: (a) + idx_added/idx_due >= '' (every job has both), (b) + idx_priority > '0', (c) + idx_priority < '0' (a priority of 0 has no tag; tag comparison is a string comparison, which is all (b) and (c) need: "100" > "0", "-10" < "0"). Order the result with <see cref="ClaimOrder"/>, which compares numbers.</summary>
    public static async Task<IReadOnlyList<BlobEntry>> FindFullAsync(IStore store, string where, CancellationToken ct)
    {
        var all = new[]
        {
            where + $" AND \"{Added}\" >= '' AND \"{Due}\" >= ''",
            where + $" AND \"{Priority}\" > '0'",
            where + $" AND \"{Priority}\" < '0'",
        };
        var merged = new Dictionary<string, BlobEntry>(StringComparer.Ordinal);
        foreach (var q in all)
            foreach (var b in await store.FindByTagsAsync(q, ct))
            {
                if (!merged.TryGetValue(b.Name, out var have)) { merged[b.Name] = b; continue; }
                var t = new Dictionary<string, string>(have.Tags); foreach (var (k, v) in b.Tags) t[k] = v;
                merged[b.Name] = have with { Tags = t };
            }
        return merged.Values.ToList();
    }

    /// <summary>The full idx_* set of a job blob; idx_due defaults to idx_added.</summary>
    public static Dictionary<string, string> Job(string stage, string state, string added, string? due = null, int priority = 0)
    {
        var t = new Dictionary<string, string> { [Stage] = stage, [State] = state, [Added] = added, [Due] = due ?? added };
        if (priority != 0) t[Priority] = CheckPriority(priority).ToString(System.Globalization.CultureInfo.InvariantCulture); // 0 is the default: no tag
        return t;
    }

    /// <summary>Pending jobs of a stage; with <paramref name="nowUtc"/> only those whose idx_due has arrived.</summary>
    public static string PendingWhere(string stage, string? nowUtc = null) =>
        $"\"{Stage}\"='{stage}' AND \"{State}\"='pending'" + (nowUtc == null ? "" : $" AND \"{Due}\" <= '{nowUtc}'");

    /// <summary>idx_due of a listed blob (idx_added when a legacy blob has none).</summary>
    public static string DueOf(IReadOnlyDictionary<string, string> tags) =>
        tags.GetValueOrDefault(Due) ?? tags.GetValueOrDefault(Added) ?? "";
    /// <summary>Download jobs waiting for the classify job; no node claims them (claims match idx_state='pending' only).</summary>
    public const string Unclassified = "unclassified";
    /// <summary>0.12.0: terminal state of a download job whose pre-check sample matched a video we already have. Not failed, never retried, never claimed (claims match pending only), no follow-up jobs.</summary>
    public const string Duplicate = "duplicate";
    public static string UnclassifiedWhere => StateWhere("download", Unclassified);
    public static string StateWhere(string stage, string state) => $"\"{Stage}\"='{stage}' AND \"{State}\"='{state}'";
}

/// <summary>A drama's temporary hold (index/holds/&lt;videoId&gt;.json): one blob per held drama, created with If-None-Match *, renewed and taken over with If-Match, deleted when the drama's last batch stage is done or on a clean stop. The same four fields go in the body, in metadata (idx_node, idx_batch, idx_until, idx_since: one List Blobs call shows every hold) and, as hints only, node and until in tags (idx_hold_node, idx_hold_until).</summary>
public sealed record HoldInfo(string Node, string Batch, string Until, string Since)
{
    public const string TagNode = "idx_hold_node", TagUntil = "idx_hold_until";
    public static HoldInfo New(string node, string batch, string since) => new(node, batch, Protocol.NowUtc(), since);
    public Dictionary<string, string> Metadata() => new() { ["idx_node"] = Node, ["idx_batch"] = Batch, ["idx_until"] = Until, ["idx_since"] = Since };
    public Dictionary<string, string> HoldTags() => new() { [TagNode] = Node, [TagUntil] = Until };
    public byte[] Body() => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { node = Node, batch = Batch, until = Until, since = Since });
    public static HoldInfo? FromMetadata(IReadOnlyDictionary<string, string> m)
    {
        string G(string k) => m.FirstOrDefault(e => string.Equals(e.Key, k, StringComparison.OrdinalIgnoreCase)).Value ?? "";
        return G("idx_until").Length == 0 ? null : new HoldInfo(G("idx_node"), G("idx_batch"), G("idx_until"), G("idx_since"));
    }
    public static HoldInfo? FromBody(byte[] data)
    {
        try
        {
            using var d = System.Text.Json.JsonDocument.Parse(data); var r = d.RootElement;
            string S(string k) => r.TryGetProperty(k, out var v) ? v.GetString() ?? "" : "";
            return S("until").Length == 0 ? null : new HoldInfo(S("node"), S("batch"), S("until"), S("since"));
        }
        catch { return null; }
    }
}

public sealed class JobDescriptor
{
    public int V { get; set; } = 1;
    public string Stage { get; set; } = "download";
    public string JobId { get; set; } = "";
    public string? Url { get; set; }
    public int? MaxHeight { get; set; }
    public string? Format { get; set; }
    public bool? Subs { get; set; }
    public string[]? Steps { get; set; }
    /// <summary>Step jobs: video files that must exist before a node claims the job.</summary>
    public string[]? Needs { get; set; }
    public CompressSettings? Compress { get; set; }
    public string AddedAt { get; set; } = "";
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    /// <summary>The network the last download attempt started on (0.8.8): written next to lastError on a failure or bot block, and on success.</summary>
    public JobNetwork? Network { get; set; }
    public bool? Permanent { get; set; }
    public int? MaxComments { get; set; }
    public string? Sort { get; set; }
    public int? Round { get; set; }
    /// <summary>Why a comments follow-up round exists ("lead-names").</summary>
    public string? Reason { get; set; }
    public string? FinishedAt { get; set; }
    /// <summary>0.12.0, download jobs in state duplicate: the upload the pre-check sample matched, and the share of sample frames that matched it.</summary>
    public string? DuplicateOf { get; set; }
    public double? DuplicateShare { get; set; }
    /// <summary>Duplicate jobs also record what the site needs to point a user at the right YouTube audio: the sample's spoken language (SenseVoice), dubbed flag, where it came from, the metadata hint, and the YouTube url.</summary>
    public string? DuplicateSpeechLanguage { get; set; }
    public bool? DuplicateDubbed { get; set; }
    public string? DuplicateLanguageSource { get; set; }
    public string? DuplicateMetadataLanguage { get; set; }
    public string? DuplicateUrl { get; set; }
    public string? NodeId { get; set; }
    public double? ElapsedSeconds { get; set; }
    /// <summary>0.13.16: the upload's publish time (UTC) and where it came from (info | listing | estimate). The sample, check, download and process stages are claimed newest first within a priority.</summary>
    public string? Pub { get; set; }
    public string? PubSource { get; set; }

    // ---- watch (a followed source) and the download jobs it creates
    /// <summary>"playlist" or "channel".</summary>
    public string? Kind { get; set; }
    /// <summary>Playlist id, or channel id (UC...).</summary>
    public string? Id { get; set; }
    public string? Name { get; set; }
    /// <summary>The interval of an "every" schedule (kept for jobs written before 0.10.3, whose only schedule is this); <see cref="Schedule"/> wins when set.</summary>
    public string? Every { get; set; }
    /// <summary>0.10.3: "once" (the default of a new source: a lookup on add, then never), "off", "6h"/"1d" or "daily@03:00" (UTC).</summary>
    public string? Schedule { get; set; }
    /// <summary>0.10.3: what the next claim of this source job does: "lookup" (full listing: every member recorded, every unknown video queued) or "refresh" (incremental: only videos new since the last run).</summary>
    public string? Run { get; set; }
    /// <summary>The kind of the last completed run ("lookup" or "refresh").</summary>
    public string? LastRun { get; set; }
    public string? LastLookup { get; set; }
    public string? LastRefresh { get; set; }
    /// <summary>When the schedule makes the job due next; null when nothing is scheduled.</summary>
    public string? NextRefresh { get; set; }
    /// <summary>How many videos members.json lists.</summary>
    public int? Members { get; set; }
    public string[]? Tabs { get; set; }
    public bool? FollowChannels { get; set; }
    public int? Backfill { get; set; }
    public string? LastPolled { get; set; }
    /// <summary>0.13.0 dynamic schedule: when the source was last modified (UTC): the last refresh that saw its set change. A channel's first poll uses the newest upload's approximate date, a playlist's first poll counts as now.</summary>
    public string? LastModified { get; set; }
    /// <summary>0.13.0: a dynamic source whose newest upload is over a year old; nothing is scheduled until a manual refresh or a new schedule.</summary>
    public bool? Inactive { get; set; }
    /// <summary>Video ids already seen in this source, newest first, capped at 500. Null until the first poll.</summary>
    public List<string>? Seen { get; set; }
    /// <summary>classify jobs: the channel uploads to decide on (listed by the downloader's watch job <see cref="Source"/>).</summary>
    public List<ClassifyEntry>? Entries { get; set; }
    /// <summary>How many new videos this source has produced so far.</summary>
    public int? Found { get; set; }
    /// <summary>0.13.124, on a source: the owner trusts it, so its uploads skip the AI classify (the rules still apply). See SourceAdmin.</summary>
    public bool? Trusted { get; set; }
    /// <summary>0.13.220, on a source: the verdict on the whole source (drama | not-drama | mixed), when it was given, why (one line), by which model and how many titles were judged. See SourceVerdict.</summary>
    public string? Verdict { get; set; }
    public string? VerdictAt { get; set; }
    public string? VerdictReason { get; set; }
    public string? VerdictModel { get; set; }
    public string? VerdictCap { get; set; }
    /// <summary>"model" or "operator" (a CLI override the model never overwrites).</summary>
    public string? VerdictBy { get; set; }
    public int? VerdictAiHeld { get; set; }
    public int? VerdictAiProbed { get; set; }
    public int? VerdictSample { get; set; }
    /// <summary>On a download job: the watch job that found the video.</summary>
    public string? Source { get; set; }
    /// <summary>0.13.128, on a channel source: its subscriber count as its last listing reported it (the walk takes channels with more subscribers first). Null: not known.</summary>
    public long? Subscribers { get; set; }
    /// <summary>0.13.151, on a channel source: its @handle and YouTube's title for the channel, as a listing, whoever added it or the uploads' records said them, so the list of sources can be searched by them. Null: not known.</summary>
    public string? Handle { get; set; }
    public string? ChannelTitle { get; set; }
    /// <summary>0.13.128, on a source: when the download service last folded a FULL listing of it (every video, with the subscriber count). Null: never; in walk mode such a source is listed before anything is downloaded.</summary>
    public string? ListedFull { get; set; }
    /// <summary>Claim priority (idx_priority): higher first, default 0. Jobs this job creates carry it; a source's priority goes to its downloads.</summary>
    public int Priority { get; set; }
    /// <summary>Every source (watch job id, e.g. "ch-UC..." / "pl-...") this video came from; <see cref="Source"/> is the first. A video in several sources gets the highest of their priorities.</summary>
    public List<string>? Sources { get; set; }
    /// <summary>A video added directly (enqueue --priority N, or sources priority &lt;video&gt; N): its own priority, which counts like one more source.</summary>
    public int? OwnPriority { get; set; }
    /// <summary>True when the priority was set by "priority set" on this job: it stays until a source priority of this video is changed again.</summary>
    public bool? Explicit { get; set; }

    // ---- unclassified download jobs: what classification needs, from the listing that found the video (0.9.1)
    public string? Title { get; set; }
    public double? Duration { get; set; }
    public string? ChannelId { get; set; }
    public string? ChannelName { get; set; }
    /// <summary>yt-dlp's availability of the video in the listing (private, needs_auth, ...), when it had one.</summary>
    public string? Availability { get; set; }
    /// <summary>The singleton classify job (index/jobs/classify/all.json): what it decided today (UTC day in <see cref="CountDay"/>).</summary>
    public string? CountDay { get; set; }
    public int? Classified { get; set; }
    public int? Rejected { get; set; }
    /// <summary>0.10.1: how many times the AI left this upload out of its classify answer (given up at 3).</summary>
    public int? ClassifyMisses { get; set; }
    /// <summary>0.13.26: what a refresh or classify run on a downloader hands back through the work queue (the service folds it into the full download queue); null in the old layout.</summary>
    public RunResult? Result { get; set; }
    /// <summary>0.13.26: the blob a work-queue availability sweep reads its input from (tracked videos, ingested channels), written by the download service when it adds the sweep.</summary>
    public string? InputBlob { get; set; }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Protocol.Json);
    public static JobDescriptor Parse(byte[] b) => JsonSerializer.Deserialize<JobDescriptor>(b, Protocol.Json) ?? throw new InvalidDataException("empty job");

    public static JobDescriptor NewDownload(string url, int maxHeight, string? format) => new()
    {
        Stage = "download", JobId = Protocol.JobIdFor(url), Url = url, MaxHeight = maxHeight, Format = format, Subs = true, AddedAt = Protocol.NowUtc(),
    };

    /// <summary>A followed source. <paramref name="schedule"/> is once | off | 6h | 1d | daily@03:00; a negative <paramref name="backfill"/> means no limit (every unknown video of a playlist is queued on the lookup).</summary>
    public static JobDescriptor NewSource(string kind, string id, string name, string schedule, string[] tabs, bool followChannels, int backfill, int maxHeight)
    {
        var sched = IndexNode.Schedule.Parse(schedule);
        return new()
        {
            Stage = "refresh", JobId = (kind == "playlist" ? "pl-" : "ch-") + id, Kind = kind, Id = id, Name = name, Schedule = sched.Text, Every = sched.Kind == "every" ? sched.Text : null, Tabs = tabs,
            FollowChannels = followChannels, Backfill = backfill < 0 ? null : backfill, MaxHeight = maxHeight, AddedAt = Protocol.NowUtc(), Attempts = 0, Run = "lookup",
        };
    }

    public static JobDescriptor NewStep(string step, string jobId) => new()
    {
        Stage = step, JobId = jobId, Steps = [step], Needs = Protocol.NeedsOf(step) is { Length: > 0 } n ? n : null, AddedAt = Protocol.NowUtc(),
    };

    public static JobDescriptor NewClassify(JobDescriptor watch, List<ClassifyEntry> entries, string addedAt) => new()
    {
        Stage = "classify", JobId = $"{watch.JobId}-{addedAt.Replace(":", "").Replace("-", "")}", Kind = "channel", Id = watch.Id, Name = watch.Name, Source = watch.JobId,
        MaxHeight = watch.MaxHeight, Entries = entries, AddedAt = addedAt, Attempts = 0,
    };

    public static JobDescriptor NewProcess(string jobId) => new()
    {
        Stage = "process", JobId = jobId, Steps = Protocol.DefaultSteps, AddedAt = Protocol.NowUtc(),
    };
}

/// <summary>0.13.26: the outcome of a refresh (new uploads, followed channels, the source's modified time) or a classify run (decisions), carried on the work queue's done line. Large ones are written to a blob (<see cref="Blob"/>) and only its path is on the line.</summary>
public sealed class RunResult
{
    public List<JobDescriptor>? Videos { get; set; }
    public List<JobDescriptor>? Follow { get; set; }
    public List<RunDecision>? Decisions { get; set; }
    public string? Modified { get; set; }
    public string? Blob { get; set; }
    /// <summary>0.13.117: a refresh's whole listing of its source (what the downloader saw; it reads nothing). Null from a node older than 0.13.117, which sends only <see cref="Videos"/> (the new ones).</summary>
    public List<ListedEntry>? Listed { get; set; }
    /// <summary>0.13.117: true when <see cref="Listed"/> is every video of the source (flat, every page). Only a full listing can mark a member missing.</summary>
    public bool? Full { get; set; }
    /// <summary>0.13.128: the channel's subscriber count, when the listing gave one.</summary>
    public long? Subscribers { get; set; }
    /// <summary>0.13.151: the channel's @handle and title, when the listing gave them.</summary>
    public string? Handle { get; set; }
    public string? ChannelTitle { get; set; }
    /// <summary>0.13.220: the AI's verdict on the source, asked by the listing node when the source had none (see SourceVerdict).</summary>
    public SourceVerdict.Result? Verdict { get; set; }
    public const int InlineMax = 8_000;   // 0.13.117: a full listing is big; the done line (body + result) must stay under JobQueue.MaxLineBytes (16 KiB)
}

/// <summary>0.13.117: one video of a source's listing.</summary>
public sealed class ListedEntry
{
    public string Id { get; set; } = "";
    public string? Title { get; set; }
    public double? Duration { get; set; }
    public string? ChannelId { get; set; }
    public string? ChannelName { get; set; }
    public string? Availability { get; set; }
    public string? Pub { get; set; }
    public string? PubSource { get; set; }
}

/// <summary>One classify decision: Candidate null means no answer (Misses counts them).</summary>
public sealed class RunDecision
{
    public string Id { get; set; } = "";
    public bool? Candidate { get; set; }
    public string? Kind { get; set; }
    public string? Reason { get; set; }
    public int? Misses { get; set; }
}

public sealed class ClassifyEntry
{
    public string? Availability { get; set; }
    public string Id { get; set; } = "";
    public string? Title { get; set; }
    public double? Duration { get; set; }
    public string? ChannelName { get; set; }
    /// <summary>0.13.114: the upload's AI misses so far (JobDescriptor.ClassifyMisses), carried to the node so the third miss gives it up; before, every hand-over started at 0 and the unanswered few looped forever. Absent when none, so the hand-over's size is unchanged.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public int? Misses { get; set; }
}

public sealed class CompressSettings
{
    public string Codec { get; set; } = "av1";
    public int Crf { get; set; } = 38;
    public int Preset { get; set; } = 8;
    public int AudioKbps { get; set; } = 48;
    public bool KeepOriginal { get; set; }
}

public enum Level { Run = 0, Drain = 1, Stop = 2 }

public sealed class ControlFile
{
    public int V { get; set; } = 1;
    public string Mode { get; set; } = "run";
    public Dictionary<string, string>? Stages { get; set; }
    public string? Message { get; set; }
    public string? ChangedAt { get; set; }
    public string? ChangedBy { get; set; }
    /// <summary>Per-node run limits; they win over the node's own settings.</summary>
    public Dictionary<string, NodeLimits>? Nodes { get; set; }
    /// <summary>GPU routing (0.8.6): absent or no hold = off, CPU nodes claim sscd/clip/cast at once and no gpu-ready markers are written.</summary>
    public GpuControl? Gpu { get; set; }
    /// <summary>Download limits (0.8.8): absent, null or maxPerIp 0 = no cap (the default).</summary>
    public DownloadsControl? Downloads { get; set; }
    /// <summary>0.13.1: "on" lets nodes claim an AI-held drama (the pre-check flagged it AI); "off" or absent: they stay pending. Default off.</summary>
    public string? AiDramas { get; set; }
    /// <summary>0.13.32: the version each versioned step / stage must have finished at (e.g. { "cast": 2 }); a done step below it is ready again in its repair mode. Absent: no requirement (nothing re-runs).</summary>
    public Dictionary<string, int>? Versions { get; set; }
    public int RequiredVersion(string step) => Versions != null && Versions.TryGetValue(step, out var v) ? v : 0;
    /// <summary>0.13.26: "on" lets the download service seed refreshes of sources with a dynamic schedule; "off" or absent (the default): it seeds none for them (explicit schedules, a manual refresh and a new source's first listing are always seeded).</summary>
    public string? DynamicRefresh { get; set; }
    /// <summary>0.13.26: "on" lets the download service seed the classify singleton and a node claim it; "off" or absent (the default): classify is paused (it needs an AI endpoint).</summary>
    public string? Classify { get; set; }
    /// <summary>0.13.37: control media-table-read on|off (default off): whether readers may use the media table.</summary>
    public string? MediaTableRead { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool MediaTableReadOn => string.Equals(MediaTableRead, "on", StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore] public bool WalkOn => string.Equals(Downloads?.Source, SourceWalk.Mode, StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore] public bool ClassifyOn => string.Equals(Classify, "on", StringComparison.OrdinalIgnoreCase);
    [System.Text.Json.Serialization.JsonIgnore] public bool DynamicRefreshOn => string.Equals(DynamicRefresh, "on", StringComparison.OrdinalIgnoreCase);
    /// <summary>0.13.17: the store's Azure region (e.g. "westus2"). Nodes with a region-only stage (RegionGate.OnlyStages) must run in it. Absent: no rule. Older nodes ignore the field.</summary>
    public string? Region { get; set; }
    /// <summary>0.13.18: "stop" is the global kill switch for storage use: every node stops claiming within one poll (running steps finish or fail on their own budget). Absent / "run": normal.</summary>
    public string? Storage { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool StorageStopped => string.Equals(Storage, "stop", StringComparison.OrdinalIgnoreCase);
    /// <summary>0.13.155 (owner, 2026-12-05: "I thought we were able to set these caps in config rather than having to restart the nodes every time"): store-op limits every running node applies live,
    /// over its own config's StorageBreaker; nodes.&lt;node&gt;.storageLimits wins per field. Absent: the node's config alone. Older nodes ignore the field, and an older binary's `control` write drops it.</summary>
    public StorageLimitsControl? StorageLimits { get; set; }
    /// <summary>0.13.169 (owner, 2026-12-08: "put the index node version number ... in a config file that the processing nodes poll ... when that changes it will do a shutdown and reload"):
    /// the IndexNode version a node started with --restart-for-version must at least run. Such a node on an older build takes no new claim, finishes its jobs and exits with code 75
    /// (<see cref="ExitRestartForVersion"/>); what started it then fetches the newest release and starts it again. Absent: no rule. Every other node ignores the field, older builds too
    /// (an older binary's `control` write drops it). Set by `indexnode control node-version &lt;v&gt;|off`.</summary>
    public string? NodeVersion { get; set; }
    /// <summary>0.13.169: the exit code of a node that left for a newer version (EX_TEMPFAIL: try again).</summary>
    public const int ExitRestartForVersion = 75;
    /// <summary>A refused Copilot token (CopilotDeniedException, after one renewal): finished work is kept, run again to continue. Never 75: that one means fetch the newest release.</summary>
    public const int ExitCopilotDenied = 76;
    /// <summary>0.13.169: true when <paramref name="wanted"/> is a later version than <paramref name="own"/> (numeric parts; a "-suffix" or "+build" is ignored). False when either does not parse: a node never leaves over a value it cannot read.</summary>
    public static bool IsNewer(string? wanted, string? own)
    {
        static Version? P(string? s) { s = s?.Trim().TrimStart('v'); if (string.IsNullOrEmpty(s)) return null; var cut = s.IndexOfAny(['-', '+']); if (cut >= 0) s = s[..cut]; return s.Contains('.') && Version.TryParse(s, out var v) ? v : null; }
        return P(wanted) is { } w && P(own) is { } o && w > o;
    }
    /// <summary>0.13.155: (the global storage limits, this node's own): the node's entry is nodes.&lt;nodeId&gt;, else nodes.&lt;name&gt;, else the longest "prefix*" key matching either.</summary>
    public (StorageLimitsControl? All, StorageLimitsControl? Node) StorageFor(string? nodeId, string? name)
    {
        NodeLimits? n = null;
        if (Nodes != null)
        {
            if (!(nodeId != null && Nodes.TryGetValue(nodeId, out n)) && !(name != null && Nodes.TryGetValue(name, out n)))
                n = Nodes.Where(kv => kv.Key.EndsWith('*') && kv.Value?.StorageLimits != null && (nodeId?.StartsWith(kv.Key[..^1], StringComparison.Ordinal) == true || name?.StartsWith(kv.Key[..^1], StringComparison.Ordinal) == true))
                         .OrderByDescending(kv => kv.Key.Length).Select(kv => kv.Value).FirstOrDefault();
        }
        return (StorageLimits, n?.StorageLimits);
    }
    [System.Text.Json.Serialization.JsonIgnore] public bool AiDramasOn => string.Equals(AiDramas, "on", StringComparison.OrdinalIgnoreCase);

    public static Level ParseLevel(string? s) => s?.ToLowerInvariant() switch
    {
        "drain" => Level.Drain, "stop" => Level.Stop, _ => Level.Run,
    };

    /// <summary>The stricter of the global mode and the per-stage setting.</summary>
    public Level Effective(string stage)
    {
        var g = ParseLevel(Mode);
        var s = Stages != null && Stages.TryGetValue(stage, out var v) ? ParseLevel(v)
            : stage == "refresh" && Stages != null && Stages.TryGetValue("watch", out var wv) ? ParseLevel(wv) // the control file's pre-0.10.3 "watch" key is the refresh stage
            : stage == "sample" && Stages != null && Stages.TryGetValue("download", out var sv) ? ParseLevel(sv) // 0.13.16: the sample stage follows "download" unless set itself
            : stage == "check" && Stages != null && Stages.TryGetValue("process", out var kv) ? ParseLevel(kv) // and the check follows "process"
            : Protocol.IsStep(stage) && Stages != null && Stages.TryGetValue("process", out var pv) ? ParseLevel(pv) : Level.Run; // a step follows "process" unless set itself
        return (Level)Math.Max((int)g, (int)s);
    }

    /// <summary>0.13.158 (fleet control): this node's own run|drain|stop (nodes.&lt;nodeId&gt;.mode, else nodes.&lt;name&gt;.mode, else the longest "prefix*" key with a mode). Null: not set.</summary>
    public string? NodeMode(string? nodeId, string? name)
    {
        if (Nodes == null || (nodeId == null && name == null)) return null;
        name ??= Fleet.NameOfId(nodeId!);   // a node id is <name>-<6 hex>
        if (nodeId != null && Nodes.TryGetValue(nodeId, out var a) && a?.Mode != null) return a.Mode;
        if (name != null && Nodes.TryGetValue(name, out var b) && b?.Mode != null) return b.Mode;
        return Nodes.Where(kv => kv.Key.EndsWith('*') && kv.Value?.Mode != null && (nodeId?.StartsWith(kv.Key[..^1], StringComparison.Ordinal) == true || name?.StartsWith(kv.Key[..^1], StringComparison.Ordinal) == true))
                    .OrderByDescending(kv => kv.Key.Length).Select(kv => kv.Value!.Mode).FirstOrDefault();
    }

    /// <summary>0.13.158: the stricter of <see cref="Effective(string)"/> and the node's own mode (<see cref="NodeMode"/>).</summary>
    public Level Effective(string stage, string? nodeId, string? name) => (Level)Math.Max((int)Effective(stage), (int)ParseLevel(NodeMode(nodeId, name)));

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Protocol.Json);
    public static ControlFile Parse(byte[]? b) => b == null || b.Length == 0 ? new() : JsonSerializer.Deserialize<ControlFile>(b, Protocol.Json) ?? new();
}

public sealed class DownloadsControl
{
    /// <summary>At most this many downloads at once across the nodes that share one public address (same IPv4 or IPv6 /64). Best effort: two nodes may start at the same moment.</summary>
    public int? MaxPerIp { get; set; }
    /// <summary>0.13.76 (owner, 2026-11-26: "we should start throttling the downloads ... at least those coming from a particular exit"): each node waits at least this many seconds (with +-20% jitter) between the starts of its YouTube jobs (samples and downloads). Each runner node has its own VPN exit, so this is a per-exit rate. A node's --youtube-gap wins.</summary>
    public int? YoutubeGapSeconds { get; set; }
    /// <summary>0.13.79 (owner, 2026-11-27: "Can we switch to downloading the H.264 version instead of the AV1 version ... have that in the control file"): the video codec a download prefers among the formats of its chosen resolution: h264, vp9 or av01. Unset = yt-dlp's own order (AV1, VP9, H.264). Resolution still wins. A node's --video-codec wins.</summary>
    public string? VideoCodec { get; set; }
    /// <summary>0.13.128: "walk" = the download service hands work out in the order of the source walk (see SourceWalk); "queue", unset = by the priority stamped on each upload, as before.</summary>
    public string? Source { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Empty => MaxPerIp == null && YoutubeGapSeconds == null && VideoCodec == null && Source == null;
}

public sealed class GpuControl
{
    /// <summary>How long a CPU node holds a marker-stage job for the GPU node, e.g. "30m"; absent = no hold.</summary>
    public string? Hold { get; set; }
}

public sealed class NodeLimits
{
    /// <summary>0.13.158 (fleet control): run | drain | stop for this node alone, on top of the global and per-stage settings (the stricter wins). Null: run. Older nodes ignore it; the download service refuses them hand-overs anyway.</summary>
    public string? Mode { get; set; }
    public int? Budget { get; set; }
    /// <summary>0.13.16: the budget of the `sample` stage alone (samples never count against <see cref="Budget"/>); null = unlimited.</summary>
    public int? SampleBudget { get; set; }
    public string? Schedule { get; set; }
    public string? Window { get; set; }
    /// <summary>0.13.155: this node's live store-op limits (see <see cref="ControlFile.StorageLimits"/>); they win over the global ones per field.</summary>
    public StorageLimitsControl? StorageLimits { get; set; }
}

public sealed class RunningJob
{
    public string JobId { get; set; } = "";
    public string Stage { get; set; } = "";
    public string? Step { get; set; }
    public string? Progress { get; set; }
    public int? Worker { get; set; }
    /// <summary>When the job started (UTC), so the admin page can show how long a node has been on it; reset when the step changes.</summary>
    public string? StartedAt { get; set; }
}

public sealed class NodeInfo
{
    public int V { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "desktop";
    public string Version { get; set; } = "";
    public string Platform { get; set; } = "";
    public string[] Stages { get; set; } = [];
    public Dictionary<string, int> Jobs { get; set; } = new(); // old nodes (before 0.8.9) report their per-stage jobs; 0.8.9 reports Workers
    public int Workers { get; set; }
    public int WorkerThreads { get; set; }
    public int Threads { get; set; }
    public string? Conditions { get; set; }
    /// <summary>Process steps the node can run; a job needing another step is never claimed by it.</summary>
    public string[]? Steps { get; set; }
    public string State { get; set; } = "idle";
    public string Control { get; set; } = "run";
    public List<RunningJob> Running { get; set; } = new();
    /// <summary>State of the sources this node polls, e.g. { "watch-later": "ok" | "signed-out" }.</summary>
    public Dictionary<string, string>? Sources { get; set; }
    /// <summary>Bytes this node moved: totals since it started and the last 48 hourly buckets.</summary>
    public TrafficReport? Traffic { get; set; }
    /// <summary>0.13.0: this node's storage operations per minute (reads, writes, lists) over the last five minutes, and totals since start.</summary>
    public OpsReport? Ops { get; set; }
    /// <summary>Where the node runs, detected at start and refreshed daily.</summary>
    public Placement? Placement { get; set; }
    /// <summary>The node's public network (0.8.8), re-checked every 30 minutes.</summary>
    public NetworkInfo? Network { get; set; }
    /// <summary>When this node first registered; kept across restarts.</summary>
    public string? FirstSeen { get; set; }
    /// <summary>A per-process GUID of the process that wrote the record last.</summary>
    public string? Instance { get; set; }
    /// <summary>Processes writing under this node id in the last 2 minutes: instance GUID to its lastSeen.</summary>
    public Dictionary<string, string>? Instances { get; set; }
    public string LastSeen { get; set; } = "";
    public string StartedAt { get; set; } = "";
    /// <summary>Seconds between this node's timed record writes (its heartbeat). Null on a record of a node before the heartbeat came back: that node wrote only on start, stop, a control change and the 30-minute network check, so its lastSeen does not say whether it is up.</summary>
    public int? Heartbeat { get; set; }
    /// <summary>2026-12-15: since this process started (absent until the first bot block): bot blocks / rate limits seen, exit rotations that worked, parks.</summary>
    public int? BotBlocks { get; set; }
    public int? Rotates { get; set; }
    public int? Parks { get; set; }
    /// <summary>0.13.212: counters of this process (jobs by outcome, failures by kind, step halts, breaker trips, aggregate stats, uptime), written at every heartbeat and at exit even while a rate breaker is open.</summary>
    public ExitCounters? Counters { get; set; }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Protocol.Json);
    public static NodeInfo? Parse(byte[] b) { try { return JsonSerializer.Deserialize<NodeInfo>(b, Protocol.Json); } catch { return null; } }

    /// <summary>A node whose lastSeen is older than 5 minutes counts as offline.</summary>
    public string EffectiveState(DateTimeOffset now) =>
        State == "offline" || !DateTimeOffset.TryParse(LastSeen, out var seen) || now - seen > TimeSpan.FromMinutes(5) ? "offline" : State;
}

public static class PlatformInfo
{
    public static string Platform()
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        return $"{os}-{arch}";
    }
}
