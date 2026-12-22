using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace IndexNode;

public sealed class Args
{
    public List<string> Positional { get; } = new();
    public Dictionary<string, string?> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>0.13.32: every value of a repeated option (--set a=1 --set b=2).</summary>
    public Dictionary<string, List<string>> Multi { get; } = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase) { "ids", "shadow-records-to-check", "once", "only-missing", "keep-sample", "exclude-self", "help", "gpu", "follow-channels", "dry", "keep-input", "qr", "no-sas", "local-analyzer", "force", "json", "delete-loose", "split", "fp32", "download", "shadow", "repair-only", "no-table", "warm", "download-service", "people-lookup", "again", "from-scratch", "rows", "capture-searches", "all", "download-only", "consolidate" };

    public static Args Parse(IEnumerable<string> argv)
    {
        var a = new Args();
        var q = new Queue<string>(argv);
        bool rest = false;   // after a bare "--" everything is a positional argument (a video id may start with '-')
        while (q.Count > 0)
        {
            var t = q.Dequeue();
            if (!rest && t == "--") { rest = true; continue; }
            if (!rest && t.StartsWith("--"))
            {
                var key = t[2..]; string? val = null;
                var eq = key.IndexOf('=');
                if (eq >= 0) { val = key[(eq + 1)..]; key = key[..eq]; }
                else if (!Flags.Contains(key) && q.Count > 0 && !LooksLikeOption(q.Peek())) val = q.Dequeue();   // 0.13.40: an option never takes the NEXT OPTION as its value (`--warm --download-service` lost the second one; `--repair-only --stages x` lost the stages). A value that starts with "--" (a video id) is written --key=value, or after a bare "--"
                a.Options[key] = val ?? "true"; (a.Multi.TryGetValue(key, out var ml) ? ml : a.Multi[key] = []).Add(val ?? "true");
            }
            else a.Positional.Add(t);
        }
        return a;
    }

    /// <summary>--video=&lt;id&gt; is accepted wherever a video id is taken (--job, --videos): an id may start with '-', which no other spelling can carry.</summary>
    public string? Get(string key) => Options.TryGetValue(key, out var v) ? v : key is "job" or "videos" && Options.TryGetValue("video", out var vid) ? vid : null;
    public bool Has(string key) => Options.ContainsKey(key);
    /// <summary>"--name" or "--name=value" where name starts with a lowercase letter and holds only lowercase letters, digits and '-': an option, not a value. A YouTube id that starts with "--" (11 characters, e.g. --QfpuGhs0U, --DL3_0DNjg) is taken as an option only when it looks exactly like one; such ids are written --video=&lt;id&gt; anyway.</summary>
    internal static bool LooksLikeOption(string t)
    {
        if (!t.StartsWith("--", StringComparison.Ordinal) || t.Length < 4) return false;
        var name = t[2..]; var eq = name.IndexOf('='); if (eq >= 0) name = name[..eq];
        return name.Length >= 2 && name[0] is >= 'a' and <= 'z' && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }
}

public static class Program
{
    public const string Usage = """
        indexnode run [--shadow --out-local <dir> [--shadow-records-to-check (a node with no table key: records go to the check server, itself a serve --shadow)] [--set versions.cast=2]... [--with-import process,group]] [--set stage.check=stop]... (0.13.89: a live node's own stage switches, stop|drain only) [--step-device precheck=cpu,frames=cpu,sscd=cuda] (0.13.96: per-step device on a CUDA node; these two are the defaults) [--no-precheck] [--stages download,process,comments] [--no-refresh] [--gpu] [--device cpu|cuda] [--exit-when-idle 10m] [--exit-when-drained] (0.13.160: leave once control drains or stops this node and nothing runs) [--list-allowance N] (0.13.160: listing jobs this run may start; 0 = none) [--allow-out-of-region] [--lanes 1] [--ai-stages] [--gpu-fallback 30m|off] [--once] [--max-jobs N] [--jobs process=2,download=1] [--threads N] [--node-name N]
                      [--status-out <file> [--status-every 60s]] [--budget N] [--schedule "<cron>" --window 3h] [--ai-base-url U --ai-key K --ai-text-model M --ai-vision-model M --ai-api chat|responses|auto --ai-session-id S]
        indexnode cast recluster <id>|--ids <file> [--merge-at D] [--split [--split-sim S] [--split-min N]] [--threshold T] [--min-faces N] [--local <root>] [--out-local <dir>]   (0.13.23: re-clusters a drama's stored faces (cast.zip), read-only; old against new groups, merges with distances, proposed splits)
        indexnode cast reembed <id>|--ids <file> --rec w600k_mbf|w600k_r50|glintr100 [--rec-path <file.onnx>] [--decoder libjpeg|ffmpeg] [--fp32] [--out-local <dir>] [--threads N] [--local <root>]   (0.13.23, a dev tool; --fp32 also writes faces_<model>.f32, unrounded: re-embeds a drama's stored faces from the stored frames and landmarks with another recognizer; writes faces_<model>.f16 + json locally, read-only on the store)
        indexnode fleet list [--kind processing|downloader] [--json] | fleet run|drain|abort <nodes...>|--all [--kind K] | fleet log [--days 2] | fleet settings [key=value ...]   (0.13.158: the check server's fleet control: T4 apps and downloaders; --url/--token or config check.url/token)
        indexnode sources add <url> [--every 1d|6h|daily@03:00] [--backfill N] [--follow-channels] [--tabs videos|videos,shorts (default videos)] [--max-height 480] [--priority N]
        indexnode sources mark-unavailable [--dry-run] [--per-minute N]   (0.13.156, one-off: stamps what is already known as no longer available: failed / turned-down entries whose error says so, members with goneAt, the latest availability sweep; counts by reason and source; --per-minute paces it and it may go above the box limit)
        indexnode sources import-members [--dry-run] [--per-minute N]   (0.13.117, one-off; --per-minute paces the reads and writes under a box's storage limit: every sources/<id>/members.json becomes member-<id> rows and a source row in the media table; idempotent; the files stay)
        indexnode sources classify [--dry-run] [--limit N] [--ids <file>] [--redo] [--out-local <dir>] [--write]   (0.13.220: the verdict drama | not-drama | mixed on each source that has none, several sources to an AI call; --dry-run / --out-local write nothing to the store or the table and print each verdict with the per-upload classify's accepted / rejected counts)
        indexnode sources walk --dry-run [--min-priority N] [--out-local <dir>]   (0.13.156: what the walk would queue per source (members, never queued, would queue, unavailable by reason) and the table reads; reads only, writes nothing; the service queues them itself)
        indexnode sources migrate-seen [--dry-run]   (0.13.2: seen.json ids become members of members.json, then seen.json goes; a refresh does it for its own source on first touch)
        indexnode sources set-tabs videos|videos,shorts --all [--dry-run]   (0.13.2: the tabs of every followed source; the default is videos only)
        indexnode sources trust <id> [--off] [--dry-run] | rows [<id>]   (0.13.124: trust = the source's uploads skip the AI classify, the rules still apply; its unclassified uploads are decided by the rules and the ones only the AI turned down are opened again. rows = the list the phone's Sources tab shows)
        indexnode sources halt <id> [--reason R] [--ids <file>] [--claimed (0.13.121: also uploads a node still holds a claim on, ending the claim: for a claim left by a node that is gone)] [--dry-run] | resume <id> [--ids <file>] [--dry-run]   (0.13.119: halt = the source is no longer listed and everything of its uploads still waiting (sample, check, download, AI-held, processing) is failed for good with 'source halted: <id>' and dropped from the work queue; what is downloaded or indexed stays. resume re-opens exactly those entries)
        indexnode sources list | remove <id> | import <channels.json> [--every 1d] [--tabs videos,shorts] [--priority N]
        indexnode sources schedule <id> dynamic|off|once|1d|6h|daily@03:00   (dynamic: the next check follows the age of the newest upload; new sources are "once" unless --every says otherwise)
        indexnode sources lookup <id>   (full listing again: every member recorded, every listed video neither queue knows is queued as a sample, and so is every member never queued; a channel lists its newest 100, or --backfill N; unavailable ones are marked, not queued)
        indexnode sources refresh <id>|--all-due   (incremental: only videos new since the last run; due now at priority 500)
        indexnode ai test [--ai-base-url ...]
        indexnode run ... --ai-review-every 10m [--ai-review-limit 40]   (0.13.121: this node also runs the `ai review` pass on that interval; it needs the AI endpoint and store access: the host's classify node, one node only)
        indexnode ai review --leave --ids=<file> [--mark unsure] [--dry-run]   (0.13.121: these uploads are left for the owner without asking a model: ai.review is set, so no pass takes them)
        indexnode ai review [--limit 40] [--again] [--dry-run] [--per-minute 20] [--models a,b] [--arbiter m] [--out file]   (0.13.120: the AI holds without a verdict, oldest first: one contact sheet each, two models judge independently (ai.review-models), the same ai/real verdict is accepted, the rest goes to ai.review-arbiter; ai stays held, real is released, unsure is left for the owner. --again: also those left unsure before)
        indexnode ai rule-holds [--dry-run] [--limit N] [--ids <file>] [--threads N] [--per-minute 20] [--max-per-min N] [--out-local <dir>]   (0.13.157: the two-probe rule (0.13.144) on the AI holds checked before it: every hold without a verdict and without ai.rule, oldest first; the face probe on the stored sample's 60 frames (no YouTube, no download), the frame score of the record; release = verdict real by probes (released), ai = verdict ai by probes, held = left for the owner; no stored sample = left held, listed. --dry-run: reads only, counts and a local file per upload)
        indexnode ai release-below [T] [--scores=<file: 'id score' lines> --model <id>] [--dry-run] [--ids-out file] [--per-minute 50]   (0.13.118 --scores: judge only those holds, by the given new scores of that model; each one's record takes the new score and model. 0.13.52: releases every AI hold whose upload scores under T (default: the AI flag in force) and sets its record to flag false; no verdict is recorded. Kept: at or above T, marked ai by the owner, no score)
        indexnode ai set <videoId>... | --ids <file> real|ai [--reason R] [--by B] [--dry-run]   (0.13.44: the owner's verdict on an upload; it wins over the probe's flag. real releases its AI holds, ai holds its pending entries. 0.13.115: --by names who decided; the row gets aiVerdict/aiVerdictBy/aiVerdictAt)
        indexnode enqueue <url|playlist-url>... [--max-height 480] [--format F] [--priority N]
        indexnode videos add <url>... [--priority N]   (0.13.140: list here with this node's yt-dlp, the service queues each video by hand at that priority; no source, no store access: safe on a runner)
        indexnode enqueue --listing <file> [--priority N] [--dry-run]   (0.13.140: the videos of a listing made elsewhere: lines "url<TAB>id<TAB>channel_id<TAB>channel<TAB>duration<TAB>availability<TAB>upload_date<TAB>timestamp<TAB>title"; no yt-dlp call, one batch append per chunk)
        indexnode priority set <N> --job <id>... | --from <file> | --channel <id|url> [--stage download] [--with-steps]
        indexnode priority list [--stage S] [--top 20]
        indexnode sources names [--dry]   (0.13.151: channel sources get the @handle and YouTube title their uploads' records say, for the app's source filter; no YouTube call)
        indexnode sources priority <source id|url|video url> N   (re-tags the source's pending jobs; lists the playlist/channel with yt-dlp to match older jobs: run it on a machine YouTube allows, e.g. a residential one)
        indexnode enqueue --from watch-later [--max-height 480]
        indexnode browser login | status
        indexnode tools install --ytdlp-zipapp
        indexnode serve [--warm] [--capture-searches (0.13.150: every scene and actor search keeps its picture and answer under captures/)] [--people-lookup] [--port 8080] [--bind 0.0.0.0] [--threads N] [--block-cache-mb 512] [--concurrency 2] [--input-local <dir>] [--download-service] [--shadow --out-local <dir>]   (0.12.0: the query service, warm and read-only on the store: POST /v1/precheck (sampled frames + audio -> the pre-check record), POST /v1/search (screenshot image or vector -> best frames), GET /v1/health; SAS from INDEXNODE_SAS_URL)
        indexnode precheck <id|url>... [--ids <file>] [--output-local <dir>] [--window-position 0.5] [--order-tolerance-seconds 120] [--keep-sample] [--exclude-self] [--threads N] [--input-local <dir>]   (0.12.0: ONLY the pre-check, read-only on the store: sample, frames, SSCD, lookup, AI probe -> <dir>/<id>/precheck.json, default ./precheck-out)
        indexnode sample <id|url> --output-local <dir> [--timebox 120]   (0.13.16: ONLY the sample download (two 5-minute segments at 0.30/0.70, 360p, the first segment's audio, info, description, thumbnail) into <dir>/<id>/; writes no store or queue; prints the time split; run it on lancecl1, never the hexad host)
        indexnode check <id|url> --input-local <dir> [--exclude-self] [--output-local <dir>] [--timebox 120] [--threads N]   (0.13.16: ONLY the check on those local sample files (the search index is read from the store, read-only): record and time split; writes no store or queue; run it on the hexad host)
        indexnode jobs sample-first --download   (0.13.52: counts the pending downloads of uploads never sampled in the full download queue; the download service converts them itself, sample first)
        indexnode entries validate [--ids <file>] [--limit N] [--out <dir>] [--checks schema,files,vectors,identity,cast,cover,credits,twostory,prominent,ready] [--resume] [--rate 10] [--parallel 4] [--no-models] [--no-store]   (read-only: checks the entry manifests on R2 (entries/v1/d), their pictures, links and the actor centres; writes <out>/report.tsv, summary.txt, examples/; needs DH_SEARCH_R2_ENDPOINT / _ACCESS_KEY_ID / _SECRET_ACCESS_KEY)
        indexnode jobs sample-first [--dry-run]   (0.13.16: pending downloads become sample entries, pending process entries get a check entry; priority and due kept; batched, idempotent; prints the counts)
        indexnode seq assign [--dry-run]   (0.13.10: give every existing drama its sequence number, by first pre-check)
        indexnode seq clear-ungrouped [--dry-run]   (0.13.43, once at the cutover with no node running: numbers given at a pre-check to dramas not yet grouped are cleared; a drama is numbered when its group step starts)
        indexnode groups step <id> [--dry-run] [--threads N]   (0.13.15: the group step of ONE drama exactly as the node runs it (queue state, FramesCache, dedup set); --dry-run writes nothing to the store or the queue and prints the record it would write and the time split: membership with join-source counts, search, dedup, write-free total)
        indexnode precheck whatif [--ids <file>] [--limit N] [--pairs <file: 'idA idB' lines>] [--threads N]   (0.13.15: the two-segment pre-check on each drama's stored frames (itself excluded) against the old single window: decisions, possible false skips, AI flag changes, run time; works with --limit 1)
        indexnode groups enqueue [--dry-run]   (0.13.10: add the group step for every processed drama, in sequence order; create-only)
        indexnode frames convert [--dry-run] [--threads N] [--limit N]   (0.13.9: write index/search/frames/<id>.bin for every drama from its centers.zip; create-only, skips dramas under a claim)
        indexnode centers backfill [--ids <file>] [--since <time|6h|2d>] [--threads N] [--dry] [--limit N] [--input-local <dir>] [--output-local <dir>] [--local <dir>]   (build centers.zip for uploads that have sscd.zip and no current centers.zip)
        indexnode groups build [--dry-run] [--threads N] [--check-pairs <file>]   (the one-time drama groups by the frame-level full check; --check-pairs: lines "idA idB", reports how many share a group; then the search-index job keeps them)
        indexnode search-index build [--new-mean] | update [--threads N] [--input-local <dir>] [--output-local <dir>] [--local <dir>]   (the global search table under index/search/vN/)
        indexnode search --vector <f32|f16 file of 512> | --image <file> [--trim] [--top-centers 300] [--top 20] [--threads N] [--input-local <dir>] [--output-local <dir>] [--local <dir>]   (screenshot search over the centers; "search <text> --job <id>" is the clip text search)
        indexnode ai score [--ids <file>] [--all-frames] [--threads N] [--input-local <dir>] [--output-local <dir>] [--local <dir>]   (0.12.0: the AI-drama probe on processed uploads' stored sscd.zip -> videos/<id>/ai.json)
        indexnode status [--json] [--download]   (0.13.26: --download counts the full download queue, which only the download service otherwise reads)
        indexnode jobs migrate --to log [--dry-run]   (0.13.0: builds the first queue snapshot from today's job blobs; refuses while a job is running)
        indexnode jobs repair-steps [--dry-run]   (0.13.2: steps in a done list whose output is not on the store are taken out; a finished subject missing an output is re-opened with only the missing steps)
        indexnode jobs list [--stage S] | priority <subject> N | retry [--stage S] [<subject>] | release <subject>   (the queue)
        indexnode video <id>   (what the queue knows about one video)
        indexnode sheet <id>... [--at s,s,...] [--count 12] [--sample]   (0.13.47: a contact sheet of real frames per upload, from its stored frames or its sample; JPEG of at most --max-kb 100 under --output-local ./sheets)
        indexnode sheet pair <duplicate id>... [--match <id>] [--match-times s,s] [--per-segment 2] [--align 20]   (0.13.47: one two-row sheet per duplicate: top its sample, bottom the upload it matched at the corresponding moments; the match and its times come from the queue)
        indexnode videos aggregate [--dry-run] [--threads N]   (builds index/data/videos.agg, one block per upload, from the per-upload video.json files, and writes videos/<id>/stretches.json; per-upload files are never changed)
        indexnode videos backfill [--dry-run] [--threads N]   (0.13.2: create index/videos/<id>/video.json for every upload that has none, from idx_summary, info.json, precheck.json, transcribe.zip and the AI probe; create-only; a video under an active claim is skipped and reported. Run once, from a westus2 node, before the search-index job relies on it)
        (a video id that starts with '-': --video=<id>, or put it after a bare --, e.g. indexnode classify set drama -- --QfpuGhs0U)
        indexnode disk [--json]   (2026-12-12, read only: every local folder under the data root, its size, byte cap, what evicts it and its drive's free space. INDEXNODE_DATA_DIR=<dir> puts config, tools, caches, logs and temp all there; caps: index.local-cache-gb, disk.frame-codes-gb, disk.search-cache-gb, disk.temp-gb)
        indexnode repack [--videos <id>,<id>] [--dry] [--delete-loose] [--parallel <cores>]   one-off 0.9 -> 0.10.0 layout conversion (run on a node with all nodes stopped)
        indexnode process --job <id> [--steps cast,describe] [--threads N] [--ai-...]   (redo steps of one processed job in the store: real-data run; then 'publish --job <id>')
        indexnode describe ending --backfill [--dry-run N] [--limit N]   (0.10.4: adds the story ending to existing describe.zip; several dramas per AI call; --dry-run N prints the first prompt of N dramas, no AI call, nothing written)
        indexnode describe --local <job folder> [--dry] [--out <file>]   (AI step; --dry writes the request it would send, no AI call)
        indexnode publish [--out <dir>] [--job <id>] [--since <time>] [--local <dir>] [--force]   (site packs per PACK.md; default out: %LOCALAPPDATA%\indexnode\site)
        indexnode medusa-setup [--qr] [--file <path>.medusa-node.json] [--name N] [--conditions wifi+charging|wifi] [--daily-cap N] [--budget N] [--schedule C] [--window W] [--no-sas] [--no-check]
        indexnode dev cast --video <file> --out <dir> [--model buffalo_l|yunet-sface] [--threshold D] [--merge D] [--border D]
        indexnode requeue [--stage S]
        indexnode classify set <videoId> drama|not [--reason R]   (owner override: writes the decision and sets the download job)
        indexnode classify list --rejected [--since 1d]
        indexnode classify requeue --source <id>   (sets the source's pending downloads back to unclassified)
        indexnode control run|drain|stop [--stage download|process|comments] [--message M] [--max-per-ip N|off] [gpu-hold <30m|off>]
        indexnode control gpu-hold <duration like 30m>|off
        indexnode control node-version <version like 0.13.169>|off   (0.13.169: nodes started with run --restart-for-version on an older build finish their jobs and exit with code 75)
        indexnode control storage-limit <max-per-min|max-per-min-per-lane|warn-per-min|max-per-step|max-failures-per-min|step.<stage>> <n>|off [--node <id|name|prefix*>]   (0.13.155: running nodes and the download service apply it live, over their config's storage.*)
        indexnode control version <cast|actors> <n>|off   (0.13.32: the version a step must have finished at; raising it makes every done upload's step ready again in its repair mode, in seq order)
        indexnode run --repair-only   (0.13.37: claims only stale versioned-step repairs and actors / actors-index; never pending or missing process work)
        indexnode queue whatif --repair-only   (the same filter in the readiness check)
        indexnode queue whatif --stage <stage or step> [--set versions.cast=2] [--set stage.actors=run] [--top N] [--ids]   (0.13.32: read-only: what would be ready, and the blockers)
        indexnode queue compact --dry-run | --yes [--out-local <dir>]   (2026-12-16: the full download queue keeps only active work; the subjects that only wait for their first sample leave the snapshot, sealed segments stay; --yes refuses while a downloader runs)
        indexnode queue rebuild-snapshot [--dry-run]   (0.13.35: replays the sealed log segments and puts back the done entries an older snapshot compaction dropped; writes only if the snapshot is unchanged)
        indexnode control media-table-read on|off   (0.13.37: default off; readers use video.json and the aggregate; writes stay dual when a table is configured)
        indexnode media reflat --section ai [--dry-run]   (0.13.115: a section's flat query fields re-derived from each row's own s_<section>, only the differing ones merged, batches of 100; no blob)
        indexnode media youtube-repair [--dry-run] [--per-minute 150] [--limit N] [--hydrate] [--storage-max N]   (0.13.141: rows without the youtube metadata get it from video.json, or video.json and the row get it from the stored info.json; no YouTube call)
        indexnode media selftest | media verify [--limit N]   (0.13.37: selftest: the table's calls against a scratch partition, then cleanup; verify: read-only, row against video.json section by section)
        indexnode control ai-dramas on|off
        indexnode region [--stages a,b]   (0.13.17: read-only: what this machine detects (IMDS, placement, env), control.json's region, and whether a node here could run the region-only stages)
        indexnode control region <name like westus2>|off   (0.13.17: check, process and its steps, group and search-index run only on nodes in this Azure region; run --allow-out-of-region for a one-item test)
        indexnode control --max-per-ip N|off
        indexnode --version
        indexnode config set-sas <url>
        indexnode config set-media-table-sas <url>   (0.13.37: the Azure Table `media`; or INDEXNODE_MEDIA_TABLE_SAS_URL, or `media-table-sas` in the config file)
        indexnode media import [--out-local DIR | --from-local DIR]   (0.13.37: the aggregate -> the table, once)
        indexnode seq renumber [--out-local DIR | --from-local DIR]
        indexnode config set <budget|schedule|window|ai.base-url|ai.key|ai.text-model|ai.vision-model|ai.api|jobs|threads|model-url|model-path|node-name|ytdlp.command|ytdlp.js-runtime|browser.exe|browser.profile-dir|browser.port|serve.token|check.url|check.token|check.timeout-seconds|precheck.enabled|precheck.tau|precheck.skip-share|precheck.partial-share|precheck.duration-percent|precheck.duration-min|precheck.top-centers|precheck.vote-uploads|precheck.window-seconds|precheck.language-seconds|precheck.language-min-seconds|precheck.window-position|precheck.ai-flag|ai.review-models|ai.review-arbiter|sample-budget> <value>
        All commands take --prefix (default index/). INDEXNODE_SAS_URL overrides the stored SAS.
        """;

    /// <summary>0.13.80: the x-indexnode-node value: the node name, else the machine name; letters, digits, '-', '_', '.' only, at most 64 characters.</summary>
    internal static string ClientName(string? nodeName)
    {
        var raw = string.IsNullOrWhiteSpace(nodeName) ? Environment.MachineName : nodeName.Trim();
        var clean = new string(raw.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray());
        return clean.Length > 64 ? clean[..64] : clean;
    }

    public static async Task<int> Main(string[] argv)
    {
        // UTF-8 on the console, in and out (Windows defaults to the OEM code page, which cannot hold most of what a drama's text holds)
        try { Console.OutputEncoding = Console.InputEncoding = TextFile.Utf8; } catch (IOException) { }
        try
        {
            // 0.13.34: a background task nobody awaited (an HTTP copy into a file that hits a full disk) must not take the node down: it is logged and observed
            TaskScheduler.UnobservedTaskException += (_, e) => { e.SetObserved(); Log.Info($"background task failed (ignored): {Redact.Sas(DiskGuard.Root(e.Exception).Message)}"); };
            var a = Args.Parse(argv);
            if (a.Has("version") && a.Positional.Count == 0) { Console.WriteLine(Commands.VersionString); return 0; }
            if (a.Positional.Count == 0 || a.Has("help")) { Console.WriteLine(Usage); return a.Has("help") ? 0 : 2; }
            var cmd = a.Positional[0].ToLowerInvariant();
            a.Positional.RemoveAt(0);
            try { DataRoot.ApplyTemp(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("indexnode: cannot use the data dir's tmp (" + e.Message + ")"); return 1; }   // 2026-12-12: INDEXNODE_DATA_DIR: temp files too go under the root
            StoreProxyLauncher.StartIfRequested(cmd);   // INDEXNODE_STORE_PROXY=1: run/serve start the storage proxy and drop the SAS from their environment
            try { FramesCache.Configure(NodeConfig.Load()); } catch (Exception e) when (e is not OperationCanceledException) { }
            if (cmd != "disk") try { var dcfg = NodeConfig.Load(); if (cmd is "run" or "serve" or "precheck-serve") DiskCommand.StartPeriodic(dcfg); else { var ds = DiskCommand.Enforce(dcfg); if (ds.Length > 0) Console.Error.WriteLine(ds); } } catch (Exception e) when (e is not OperationCanceledException) { }   // 2026-12-12: stale temp swept and the caches evicted to their caps at start (a node: again every 10 minutes)
            try { CacheMirror.Current = CacheMirror.FromEnvironment(Environment.GetEnvironmentVariable(NodeConfig.NodeNameEnv) ?? Environment.MachineName); } catch (Exception e) when (e is not OperationCanceledException) { Console.Error.WriteLine("indexnode: no cache mirror (" + e.Message + ")"); }   // 0.13.91
            try { RestStore.ClientName = ClientName(a.Get("node-name") ?? NodeConfig.Load().NodeName); } catch (Exception e) when (e is not OperationCanceledException) { RestStore.ClientName = ClientName(null); }   // 0.13.80: x-indexnode-node for the storage proxy
            StoreMeter.Current.Limits = NodeConfig.TryLoadStorageLimits();   // 0.13.18: the breaker settings (config storage.*)
        { int mi = Array.IndexOf(argv, "--max-per-min"); if (mi >= 0 && mi + 1 < argv.Length && int.TryParse(argv[mi + 1], out var mx) && mx > 0) { StoreMeter.Current.Limits.MaxPerMin = mx; StoreMeter.Current.Limits.MaxFailuresPerMin = mx; } }   // 2026-12-10: a one-off raise for THIS process (repairs, shadow proofs); control.json is untouched
            if (a.Get("storage-max") is { } smax) { var n = int.Parse(smax); StoreMeter.Current.Limits.MaxPerStep = n; StoreMeter.Current.Limits.MaxPerMin = Math.Max(StoreMeter.Current.Limits.MaxPerMin, n); StoreMeter.Current.Limits.WarnPerMin = Math.Max(StoreMeter.Current.Limits.WarnPerMin, n); StoreMeter.Current.CliMax = n; }   // 0.13.9: the node's local copy of the frames files (index.local-cache-gb)
            var rc = await Dispatch(cmd, a);
            // 0.13.18: a write-free command (check --input-local, groups step --dry-run, whatif, region, ...) prints its per-site table at the end
            if (cmd is not ("run" or "serve" or "precheck-serve" or "status" or "config" or "control") && StoreMeter.Current.Total > 0 && !a.Has("json")) Console.WriteLine("\n" + StoreMeter.Current.TableText());
            return rc;
        }
        catch (StorageBudgetExceeded e) { Console.Error.WriteLine("error: " + e.Message); if (StoreMeter.Current.Total > 0) Console.Error.WriteLine(StoreMeter.Current.TableText()); return 1; }
        catch (QueueNotMigratedException e) { Console.Error.WriteLine(e.Message); return 1; }
        catch (IndexNode.Copilot.CopilotDeniedException e) { Console.Error.WriteLine("error: " + e.Message + " (finished work is kept; run again to continue)"); return IndexNode.Copilot.CopilotDeniedException.ExitCode; }
        catch (Exception e)
        {
            Console.Error.WriteLine("error: " + Redact.Sas(e.Message));
            Console.Error.WriteLine(Redact.Trace(e));
            if (StoreMeter.Current.Total > 0) Console.Error.WriteLine(StoreMeter.Current.TableText());   // 2026-12-10: every failure shows what the run had done
            return 1;
        }
    }

    private static async Task<int> Dispatch(string cmd, Args a)
    {
        {
            return cmd switch
            {
                "run" => await Commands.RunAsync(a),
                "enqueue" => await Commands.EnqueueAsync(a),
                "videos" when a.Positional.FirstOrDefault() == "add" => await Commands.VideosAsync(a),
                "download" => await Commands.DownloadAsync(a),
                "precheck" => await PreCheckCommand.RunAsync(a),
                "sample" => await SampleCommands.SampleAsync(a),
                "check" => await SampleCommands.CheckAsync(a),
            "vectors-parity" => await VectorsParity.RunAsync(a),
                "region" => await RegionCommand.RunAsync(a),   // 0.13.17: read-only diagnostic of the region rule
                "claude-serve" => await IndexNode.Claude.ClaudeServeCommand.RunAsync(a),   // 0.13.165: a local chat-completions endpoint over the Claude CLI
                "storage-proxy" => await StorageProxyCommand.RunAsync(a),   // the local storage proxy with ledger and budgets (docs/storage-proxy.md)
                "serve" or "precheck-serve" => await ServeCommand.RunAsync(a),   // precheck-serve: the old name, a hidden alias
                "unprocessed" => await Commands.UnprocessedAsync(a),
                "seeds" => await Commands.SeedsAsync(a),
                "dev" => await DevCommands.RunAsync(a),
                "clip" => await ClipCommand.RunAsync(a),   // 2026-12-10: clip segments: dry-run, write-sample (index-test/ only), search
                "stages" => await StagesCommand.RunAsync(a),
                "ensure" => await EnsureCommand.RunAsync(a),
                "disk" => await DiskCommand.RunAsync(a),   // 2026-12-12: read only: each local folder's size, cap and its drive's free space
                "repack" => await Commands.RepackAsync(a),
                "jobs" => await JobsCommand.RunAsync(a),
                "trash" => await JobsCommand.TrashAsync(a),
                "video" => await JobsCommand.VideoAsync(a),
                "sheet" => await SheetCommand.RunAsync(a),
                "videos" => await VideosBackfill.RunAsync(a),
                "scripts" => await ScriptsCommand.RunAsync(a),
                "search" => a.Positional.FirstOrDefault() == "recall" ? await RecallBench.RunAsync(a) : a.Positional.FirstOrDefault() == "codes-parity" ? await CodesParity.RunAsync(a) : a.Positional.FirstOrDefault() == "codes-bench" ? await CodesBench.RunAsync(a) : a.Has("vector") || a.Has("image") ? await CentersCommands.SearchAsync(a) : await Commands.SearchAsync(a),   // 0.13.68: search recall (a measurement)
                "centers" => await CentersCommands.CentersAsync(a),
                "search-index" => await CentersCommands.SearchIndexAsync(a),
                "groups" => await GroupsCommand.RunAsync(a),
                "seq" when a.Positional.FirstOrDefault() == "renumber" => await MediaCommand.RenumberAsync(a),
                "media" => await MediaCommand.RunAsync(a),
            "index-stats" => await Commands.IndexStatsCommandAsync(a),
                "seq" => await SeqCommand.RunAsync(a),
                "queue" => await QueueCommand.RunAsync(a),
                "frames" => await FramesCommand.RunAsync(a),
                "status" => await Commands.StatusAsync(a),
                "requeue" => await JobsCommand.RunAsync(Args.Parse(["retry", .. (a.Get("stage") is { } rs ? new[] { "--stage", rs } : [])])),
                "classify" => await ClassifyCommand.RunAsync(a),
                "availability" => await Commands.AvailabilityAsync(a),
                "control" => await Commands.ControlAsync(a),
                "job" => await JobCommand.RunAsync(a),   // `job status`: the per-node status write (docs/listing-step.md)
                "fleet" => await FleetCommand.RunAsync(a),   // 0.13.158: the check server's fleet control
                "config" => Commands.Config(a),
                "browser" => await Commands.BrowserAsync(a),
                "tools" => await Commands.ToolsAsync(a),
                "sources" => await Commands.SourcesAsync(a),
                "index" => await IndexRecentCommand.RunAsync(a),
                "priority" => await Commands.PriorityAsync(a),
                "ai" => a.Positional.FirstOrDefault() == "faces" ? await SampleFaces.RunAsync(a) : a.Positional.FirstOrDefault() == "score" ? await CentersCommands.AiScoreAsync(a) : a.Positional.FirstOrDefault() == "set" ? await Commands.AiSetAsync(a) : a.Positional.FirstOrDefault() == "release-below" ? await Commands.AiReleaseBelowAsync(a) : a.Positional.FirstOrDefault() == "review" ? await Commands.AiReviewAsync(a) : a.Positional.FirstOrDefault() == "rule-holds" ? await Commands.AiRuleHoldsAsync(a) : await Commands.AiAsync(a),
                "publish" => await SiteCommands.PublishAsync(a),
                "cast-candidates" => await CastCandidates.RunAsync(a),
                "cast" => a.Positional.FirstOrDefault() == "recluster" ? await CastRecluster.RunAsync(a) : a.Positional.FirstOrDefault() == "reembed" ? await CastReembed.Main2(a) : Fail("cast: recluster <id>|--ids <file> [--merge-at D] [--split] [--out-local <dir>]"),
                "actors" => await ActorsCommand.RunAsync(a),
                "thumbs-bench" => await ThumbsBench.RunAsync(a),
                "dino-bench" => await DinoBench.RunAsync(a),
                "describe" => await SiteCommands.DescribeAsync(a),
                "entries" => await EntriesValidateCommand.RunAsync(a),   // read-only validator of the entry manifests (designs/entry-manifest.md)
                "export" when a.Positional.FirstOrDefault() == "entries" => await ExportEntriesCommand.RunAsync(a),   // 0.13.174: read-only, for the Cloudflare site
                "process" => await SiteCommands.ProcessAsync(a),
                  "consolidate" => await Consolidate.RunAsync(a),   // pieces in D1 -> segments on R2 (docs/pieces-d1.md in dramahound)
                "node" => await NodeCommand.RunAsync(a),   // two-step runner node: compute (no storage) then upload (R2 staging only)
                "medusa-setup" => SiteCommands.MedusaSetup(a),
                _ => Fail($"unknown command '{cmd}'"),
            };
        }
    }

    private static int Fail(string m) { Console.Error.WriteLine(m + "\n" + Usage); return 2; }
}

public static class Commands
{
    public static HttpClient NewHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromMinutes(30) };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("indexnode", "0.1"));
        return h;
    }

    /// <summary>The shadow store of a --shadow run (its append overlay is saved at the end).</summary>
    internal static ShadowStore? Shadow;

    /// <summary>0.13.177: `indexnode index-stats [--shadow --out-local DIR]`: writes index/stats.json now (what the index jobs write after a publish), from the heads, the queue and one table query.</summary>
    internal static async Task<int> IndexStatsCommandAsync(Args a)
    {
        var (_, store, paths, _) = Open(a);
        var q = new JobQueue(store, paths, "index-stats"); await q.LoadAsync(default);
        await IndexStats.WriteAsync(store, paths, q, default);
        if (Shadow != null) Shadow.Flush();
        Console.WriteLine(System.Text.Encoding.UTF8.GetString((await store.GetAsync(IndexStats.File(paths), default))?.Data ?? []));
        return 0;
    }
    internal static (NodeConfig Cfg, IStore Store, Paths Paths, HttpClient Http) Open(Args a)
    {
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        var http = NewHttp();
        IStore rest = new RestStore(http, cfg.Sas);
        if (a.Has("shadow")) { var od = a.Get("out-local") ?? throw new ArgumentException("--shadow needs --out-local <dir>: the run reads the real store and writes only there"); rest = Shadow = new ShadowStore(rest, od); Console.Error.WriteLine($"indexnode: SHADOW run: reads the real store, writes nothing to it; every write goes under {od}"); }
        var wrapped = StageZipStore.Wrap(rest, Shadow != null ? Path.Combine(Shadow.Dir, "zips") : null);
        if (cfg.HasTable && !a.Has("no-table"))
        {
            IMediaTable table = cfg.OpenTable(http);
            if (Shadow != null) { var overlay = new ShadowMediaTable(table, Shadow.Dir); MediaTables.Attach(Shadow, overlay); }   // the shadow's table: reads the real one, writes under <out-local>/table/
            else { if (a.Has("out-local")) table = new ReadOnlyMediaTable(table); MediaTables.Attach(rest, table); }          // --out-local without --shadow: local only, a table write throws
        }   // 0.13.37: per-upload facts live in the table `media`
        else if (!a.Has("no-table") && cfg.Downloader() is { HasCheck: true } ds && !string.IsNullOrEmpty(ds.CheckToken))
        {   // 2026-12-10 (owner): a node with no table key (the runner downloaders) writes its records through the check server (POST /v1/records), which holds the key
            IMediaTable table = new CheckServerMediaTable(http, ds.CheckUrl!.Trim(), ds.CheckToken, cfg.NodeName ?? Environment.MachineName);
            if (Shadow != null && a.Has("shadow-records-to-check")) { MediaTables.Attach(Shadow, table); Console.Error.WriteLine("indexnode: SHADOW run sends its records to the check server (that server should be a serve --shadow)"); }   // the local proof of POST /v1/records
            else if (Shadow != null) MediaTables.Attach(Shadow, new ShadowMediaTable(new ReadOnlyMediaTable(table), Shadow.Dir));
            else if (a.Has("out-local")) MediaTables.Attach(rest, new ReadOnlyMediaTable(table));
            else MediaTables.Attach(rest, table);
        }
        return (cfg, wrapped, new Paths(a.Get("prefix") ?? "index/"), http);
    }

    public static string VersionString => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.1.0";

    /// <summary>2026-12-10: the stages that write upload records through VideoJson.UpdateAsync (and so need the media table).</summary>
    public static readonly HashSet<string> RecordStages = new(StringComparer.Ordinal) { "sample", "check", "download", "process", "group" };   // DownloadStage, SampleStage, ProcessStage, PreCheckStage, GroupStage

    public static async Task<int> RunAsync(Args a)
    {
        if (StageRun.Wanted(NodeConfig.Load())) return await StageRun.RunAsync(a);   // stage URL + key and no SAS: the D1 / dh-stage flow, no storage credential
        var (cfg, store, paths, http) = Open(a);
        await JobQueue.RequireSnapshotAsync(store, paths, default);   // 0.13.0 cutover: no queue, no node (and never old job blobs)
        // --gpu: a node that runs only the GPU stages (sscd, clip, cast, ocrsubs) on the CUDA provider and never falls back to the CPU
        bool gpu = a.Has("gpu");
        var device = OrtOptions.ParseDevice(gpu ? "cuda" : a.Get("device") ?? Environment.GetEnvironmentVariable("INDEXNODE_DEVICE") ?? cfg.Device);
        OrtOptions.Device = device;
        OrtOptions.DeviceId = int.TryParse(Environment.GetEnvironmentVariable("INDEXNODE_CUDA_DEVICE"), out var cudaDev) ? cudaDev : 0;
        if (gpu && OrtOptions.Device != "cuda") throw new ArgumentException("--gpu needs --device cuda");
        var requested = (a.Get("stages") ?? (gpu ? string.Join(',', GpuRouting.MarkerStages) : string.Join(',', Protocol.DefaultNodeStages))).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var stages = Protocol.ExpandStages(requested);
        foreach (var s in stages) if (!Protocol.Stages.Contains(s)) throw new ArgumentException($"unknown stage '{s}'");
        if (!gpu) stages = DownloaderNode.WithRefresh(stages, a.Has("no-refresh")); // 0.10.3: a download node also lists sources (a lookup on add, scheduled refreshes), unless --no-refresh
        if (gpu)
        {
            stages = GpuRouting.GpuNodeStages(stages);
            if (stages.Length == 0) throw new ArgumentException("--gpu runs only sscd, clip, cast and ocrsubs; --stages names none of them");
        }
        // 0.13.17: the region rule, before anything is claimed (the write-free check/groups-step/whatif commands never come through here)
        if (stages.Any(s => RegionGate.OnlyStages.Contains(s)))
        {
            var ctlRegion = ControlFile.Parse((await store.GetAsync(paths.Control, default))?.Data).Region;
            var own = await RegionGate.DetectAsync(null, Environment.GetEnvironmentVariable("INDEXNODE_REGION"), null, cfg.StorageRegion ?? "westus2", default);
            Console.Error.WriteLine($"indexnode: region {own.Region ?? "(none)"} (source: {own.Source}), control region {ctlRegion ?? "(none)"}");
            var rv = RegionGate.Evaluate(stages, ctlRegion, own, a.Has("allow-out-of-region"));
            if (rv.Warning != null) Console.Error.WriteLine("indexnode: " + rv.Warning);
            if (!rv.Run) { Console.Error.WriteLine(rv.Error); return 4; }
        }
        if (!a.Has("shadow") && a.Multi.GetValueOrDefault("set") is { Count: > 0 } liveSets && liveSets.FirstOrDefault(s => !WhatIf.IsLocalStageSet(s)) is { } badSet)
        {   // 0.13.89: versions.*, mode and the rest change what the node WRITES: shadow only
            Console.Error.WriteLine($"indexnode: --set {badSet}: a live node takes only stage.<stage>=stop|drain (its own stage switches); anything else needs --shadow"); return 2;
        }
        // 2026-12-10 (owner): a node that writes upload records (video.json) without the media table left rows behind the blob (3,155 rows backfilled). It fails here, at start, not mid-write.
        if (!a.Has("shadow") && MediaTables.For(store) == null && stages.FirstOrDefault(s => RecordStages.Contains(s)) is { } recStage)
        {
            Console.Error.WriteLine($"indexnode: stage {recStage} writes upload records, and this node has neither a media table nor a check server to write them through: 'indexnode config set-media-table-sas <url>' (INDEXNODE_MEDIA_TABLE_SAS_URL), or check.url and check.token (INDEXNODE_CHECK_TOKEN)"); return 2;
        }
        TimeSpan? exitIdle = a.Get("exit-when-idle") is { } ew ? RefreshStage.ParseEvery(ew) : null;
        foreach (var old in new[] { "jobs", "max-heavy", "workers", "batch", "batch-hours" }) if (a.Get(old) != null) Console.Error.WriteLine($"indexnode: --{old} is ignored since 0.13.0 (one video per claim; --lanes N runs more claims at once)");
        int lanes = a.Get("lanes") is { } ln ? int.Parse(ln) : 1;
        if (lanes < 1) throw new ArgumentException("--lanes needs at least 1");
        int workers = lanes;
        int? workerThreads = a.Get("worker-threads") is { } wt ? int.Parse(wt) : cfg.WorkerThreads;
        int threads = a.Get("threads") is { } t ? int.Parse(t) : cfg.EffectiveThreads;
        if (!string.IsNullOrWhiteSpace(a.Get("node-name"))) ClipSegmentLayout.RunNode = a.Get("node-name");   // 0.13.185: the run's --node-name names its clip segments (seg-t4-N-NNNN), ahead of config, env and machine name
        var (nodeId, nodeName) = cfg.ResolveIdentity(a.Get("node-name"), Environment.GetEnvironmentVariable(NodeConfig.NodeNameEnv));
        try { var lf = RollingFile.FileFor(Environment.GetEnvironmentVariable("INDEXNODE_LOG_DIR") ?? RollingFile.DefaultDir(), nodeName); Log.UseFile(new RollingFile(lf)); Log.Info($"logging to {lf}"); } catch (Exception e) { Console.Error.WriteLine("indexnode: no log file (" + e.Message + ")"); }

        var tools = new Tools(http, cfg);
        if (a.Get("child-timeout-minutes") is { } ctm) tools.Limits = tools.Limits with { Timeout = TimeSpan.FromMinutes(double.Parse(ctm, System.Globalization.CultureInfo.InvariantCulture)) };
        if (a.Get("child-idle-minutes") is { } cim) tools.Limits = tools.Limits with { Idle = TimeSpan.FromMinutes(double.Parse(cim, System.Globalization.CultureInfo.InvariantCulture)) };
        try { await tools.CheckFfmpegAsync(stages, default); }
        catch (InvalidOperationException e) { Console.Error.WriteLine("indexnode: " + e.Message); return 2; }
        var gate = new DownloadGate();
        NodeEngine? engineRef = null;
        var childProbe = await ActorsBuild.ResolveProbeAsync(store, paths, a.Get("child-probe"), default);
        if (childProbe == null) Log.Info($"actors: this node does not claim the actors stage: no child probe (no --child-probe and no {ActorsBuild.StoreProbe(paths)} in the store); without it no child unit would be left out");
        bool aiStages = a.Has("ai-stages");
        TimeSpan? gpuFlag = a.Get("gpu-fallback") is { } gfv ? GpuRouting.ParseFlag(gfv) : null; // null: follow control.json gpu.hold (absent = no hold)
        var preStage = new PreCheckStage(tools, MakeNodePreCheck(tools, cfg, http, store, paths), NoPre(a, cfg.PreCheck), Commands.VersionString);
        var downloader = cfg.Downloader();
        var handlers = new Dictionary<string, IStageHandler>(DownloaderNode.Handlers(tools, store, gate, http, downloader))   // 0.13.42: download, sample, refresh, availability: the handlers a phone node runs too
        {
            ["precheck"] = preStage,
            ["check"] = new CheckStage(preStage),
            ["process"] = new ProcessStage(tools, store, cfg, http) { GpuFlag = gpuFlag },
            ["group"] = new GroupStage(store, cfg.PreCheck),
            ["search-index"] = new SearchIndexStage(store, cfg.Search?.KeepVersions ?? 3, cfg.PreCheck),
            ["actors-index"] = new ActorsIndexStage(store) { People = cfg.ActorsPeopleIndex == true },
            ["classify"] = new ClassifyStage(store) { Ai = () => ProcessStage.Ai is { Configured: true } ai0 ? (new AiClient(http, ai0), ai0.TextModel ?? ai0.VisionModel!) : null },
        };
        // 2026-12-13 (owner: the download nodes compute the sample's vectors): the sample stage uploads vectors.bin + vectors.json with the sample; --no-sample-vectors (or INDEXNODE_NO_SAMPLE_VECTORS=1) leaves it to the check server as before
        if (handlers.TryGetValue("sample", out var sampleH) && sampleH is SampleStage sampleStage && !a.Has("no-sample-vectors") && Environment.GetEnvironmentVariable("INDEXNODE_NO_SAMPLE_VECTORS") != "1")
            { var vecTools = new Tools(http, cfg); sampleStage.Vectors = new NodeSampleVectors(new PreCheckAnalyzer(vecTools, cfg, http, store, paths, new SearchIndexCache(Path.Combine(NodeConfig.ConfigDir(), "search-cache"), TimeSpan.FromMinutes((cfg.PreCheck ?? new()).IndexRecheckMinutes))) { InProcess = true }, vecTools, nodeId, Commands.VersionString); }
        if (childProbe != null)
        {
            var actorsStage = ActorsCommand.NewStage(store, http, a, false, null, childProbe); handlers["actors"] = actorsStage;
            // 0.13.32: this node can make the repaired cast state (it has the r50 model and the child probe): the cast step's repair mode, and the actors job that reads it
            ((ProcessStage)handlers["process"]).CastRepair = async (c, t) => await ActorsCommand.CastRepairAsync(actorsStage, c, t);
            StepVersions.SetCode("cast", StepVersions.CastRepaired); StepVersions.SetCode("actors", StepVersions.ActorsLinked);
        }   // no probe: no handler, so the node never claims actors
        foreach (var st in Protocol.StepStages) handlers[st] = handlers["process"]; // a step job is a process job with one step
        if (aiStages && (stages.Contains("describe") || a.Get("stages") is null))
        {   // 0.13.170: the describe queue stage runs the windowed flow (DescribeStage); rules: the local file, else ONE store read here at start; none: the node does not start
            var drc = DescribeRunConfig.Resolve(cfg.DescribeRun, AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable), k => a.Get(k), Environment.GetEnvironmentVariable);
            DescribeRules drules;
            try { drules = await DescribeStage.LoadRulesAsync(drc, store, paths, default); }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or IOException) { Console.Error.WriteLine("indexnode: describe stage: " + e.Message); return 2; }
            var dstage = new DescribeStage(http, drc, drules, Path.Combine(a.Get("work") ?? Path.GetTempPath(), "indexnode-describe"));
            try { var (dp, _) = await Models.EnsureBuffaloSAsync(http, default); dstage.Detector = new Scrfd(dp, 2); }   // 0.13.174: the cover crop's face detector (none: the stored box)
            catch (Exception e) when (e is not OperationCanceledException) { Log.Info("describe stage: no face detector for covers (" + e.Message + "): the candidates' stored boxes are used"); }
            dstage.Progress = new DescribeProgress(nodeId, typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.1.0", workers);   // 0.13.200: this node's describe progress record (see DescribeProgress)
            handlers["describe"] = dstage; DescribeStage.Current = dstage;
            StepVersions.SetCode("describe", StepVersions.DescribeWindowed);
            Log.Info($"describe stage: windowed flow; {drc.Describe()}; rules {drules.Hash} ({(drc.RulesFile != null ? "local file" : "store")})");
        }
        GpuGate.Unload = () =>
        {   // 0.13.96: after each GPU step its GPU models are disposed (that frees the working memory the arenas hold) and loaded again at once, in the background
            var again = OrtOptions.UnloadCudaReloadable(); again.AddRange(Transcribe.UnloadCudaReloadable());
            if (again.Count == 0 || Environment.GetEnvironmentVariable("INDEXNODE_GPU_RELOAD") == "0") return;
            _ = Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew(); int ok = 0;
                foreach (var load in again) try { load(); ok++; } catch (Exception e) when (e is not OutOfMemoryException) { Log.Info("gpu: loading a model again failed (" + e.Message + "); the next step loads it"); }
                Log.Info($"gpu: {ok} model(s) loaded again in the background ({sw.Elapsed.TotalSeconds:0.0}s)");
            });
        };
        var stepDevices = StepDevice.Parse(a.Get("step-device"));   // 0.13.96
        if (OrtOptions.Device == "cuda") Console.Error.WriteLine("indexnode: step devices: " + string.Join(", ", StepDevice.Capable.OrderBy(x => x).Select(s => $"{s}={StepDevice.For(s, "cuda", stepDevices)}")));
        var limits = BuildLimits(a, cfg, nodeId);
        var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        Redact.Register(ai.Key);
        ProcessStage.Ai = ai;
        if (ai.Configured && ai.TextModel is { } vModel)
        {   // 0.13.220: a listing on this node asks for the source's verdict when the source has none
            var vHttp = NewHttp(); var vChat = new AiClient(vHttp, ai);
            SourceVerdict.Ai = async (p, ct) => (await vChat.JsonAsync(vModel, System.Text.Json.Nodes.JsonValue.Create(p)!, "submit_source_verdicts", ct), vModel);
        }
        if (a.Get("ai-review-every") is { } reviewEvery)
        {   // 0.13.121 (owner 2026-12-01: the probe nominates, the AI review decides): this node also runs the AI review pass on that interval. It needs the AI endpoint and store access
            // (the host's classify node); a downloader on a runner must not have it. One node only: two would ask the models about the same holds.
            if (!ai.Configured) { Console.Error.WriteLine("indexnode: --ai-review-every needs the AI endpoint (ai.base-url, ai.key)"); return 2; }
            var every = RefreshStage.ParseEvery(reviewEvery); int reviewLimit = a.Get("ai-review-limit") is { } rl ? int.Parse(rl) : 40;
            var def = new AiReview(store, paths, tools, new AiClient(http, ai));
            var review = new AiReview(store, paths, tools, new AiClient(http, ai)) { Pair = cfg.AiReviewModels is { Length: > 0 } rm ? rm : def.Pair, Arbiter = cfg.AiReviewArbiter ?? def.Arbiter, UseModels = a.Has("ai-review-models") };   // 0.13.144: the two-probe rule decides; --ai-review-models also asks the models about holds without the rule
            Log.Info($"ai-review: every {reviewEvery}, at most {reviewLimit} a pass ({(review.UseModels ? $"the two-probe rule, else {string.Join(" + ", review.Pair)}; arbiter {review.Arbiter}" : "the two-probe rule only, no model")})");
            _ = Task.Run(async () =>
            {
                JobQueue? rp = null, rd = null;
                while (true)
                {
                    try
                    {
                        rp ??= await JobQueue.OpenAsync(store, paths, nodeName + "-review", false, default); rd ??= await JobQueue.OpenAsync(store, paths, nodeName + "-review", true, default);
                        var r = await review.RunAsync(rp, rd, reviewLimit, false, false, TimeSpan.FromSeconds(3), default, Log.Info);
                        if (r.Taken > 0) Log.Info($"ai-review: {r.Taken} of {r.Listed} hold(s) without a verdict taken: {r.Ai} ai, {r.Real} real ({r.Released} released), {r.Unsure} unsure, {r.NoPictures} without pictures");
                    }
                    catch (Exception e) { Log.Info("ai-review: the pass failed: " + Redact.Sas(e.Message).Split('\n')[0]); }
                    await Task.Delay(every);
                }
            });
        }
        IReadOnlySet<string>? shadowOnly = (a.Get("shadow-describe") ?? a.Get("describe-only")) is { } sdIds ? File.ReadAllLines(sdIds).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToHashSet(StringComparer.Ordinal) : null;
        // --redo-ids <file> (owner 2026-12-20): re-describe these subjects even when their drama row is current; the claims are limited to them and their describe lines are forced into the queue (live or shadow)
        IReadOnlySet<string>? redoIds = a.Get("redo-ids") is { } redoFile ? DescribeImport.ReadIds(redoFile) : null;
        if (redoIds != null) { shadowOnly = shadowOnly == null ? redoIds : shadowOnly.Union(redoIds).ToHashSet(StringComparer.Ordinal); if (DescribeStage.Current is { } ds) { ds.RedoIds = redoIds; ds.RedoSince = Protocol.NowUtc(); } else { Console.Error.WriteLine("indexnode: --redo-ids needs the describe stage (--stages describe)"); return 2; } }
        var bot = NetworkConfig.Resolve(cfg.Network);   // 2026-12-15: env wins over config
        var opts = new EngineOptions
        {
            OnlySubjects = shadowOnly,
            Device = () => OrtOptions.Device, StepDevices = stepDevices,
            NodeId = nodeId, Name = nodeName, AiStages = aiStages && ai.Configured, Ready = new ReadyOptions(cfg.Actors?.IndexMinUploads ?? 25, cfg.Actors?.IndexMaxWaitMinutes ?? 10),
            Version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.1.0",
            Steps = ProcessStage.SupportedSteps(cfg),
            Stages = stages, Workers = workers, WorkerThreads = workerThreads, Threads = threads, Once = a.Has("once"), Gpu = gpu, ExitWhenIdle = exitIdle, ExitWhenDrained = a.Has("exit-when-drained"), RestartForVersion = a.Has("restart-for-version"),
            GpuFallback = gpuFlag,
              RotateCommand = bot.RotateCommand, RotateTimeout = bot.RotateTimeout, BotRetry = bot.BotRetry, BotParkAfter = bot.ParkAfter, BotParkWindow = bot.ParkWindow, BotPark = bot.Park, BotBackoff = bot.Backoff,   // 2026-12-15
            FetchNext = DownloaderNode.FetchNext(http, downloader, nodeId),
            FetchSampled = DownloaderNode.FetchSampled(http, downloader, nodeId),
            HeadBuiltAt = async ct => (await SearchData.LoadAsync(store, paths, null, ct)) is { } head && head.CodesMissing <= 0 ? head.BuiltAt : null,   // 0.13.180: a head with uploads still without frame codes is behind (v540 left 75 uncoded and no build came, as no drama changed: every search took the centers route, 2026-12-10)
            EnsureVideoJson = async (st, pa, vid, t) => { await VideosBackfill.EnsureAsync(st, pa, vid, new PreCheckSettings().AiFlag, t); },
            Kind = gpu ? "gpu" : "desktop",
            RepairOnly = a.Has("repair-only"), Shadow = a.Has("shadow"), ControlOverride = a.Multi.GetValueOrDefault("set") is { Count: > 0 } shadowSets ? (a.Has("shadow") ? (c => WhatIf.Apply(c, shadowSets)) : (c => WhatIf.ApplyLocalStages(c, shadowSets))) : null,   // 0.13.89: a live node takes stage.<stage>=stop|drain MaxJobs = a.Get("max-jobs") is { } mj ? int.Parse(mj) : null, YoutubeGapSeconds = a.Get("youtube-gap") is { } yg ? int.Parse(yg) : null, VideoCodec = a.Get("video-codec") is { } nvc ? YtDlp.NormalizeCodec(nvc) : null, Limits = limits,
            StorageHost = Uri.TryCreate(cfg.Sas, UriKind.Absolute, out var sasUri) ? sasUri.Host : null, StorageRegion = cfg.StorageRegion ?? "westus2",
        };
        if (aiStages && !ai.Configured) Console.Error.WriteLine("indexnode: --ai-stages needs an AI endpoint (--ai-base-url ... or the config); describe and translate stay off");
        if (a.Get("with-import") is { } imports)
        {   // 0.13.32: the lines the imports WOULD append go to the shadow overlay's queue log only (the real store is never written)
            if (Shadow == null) { Console.Error.WriteLine("indexnode: --with-import needs --shadow"); return 2; }
            await JobQueue.RequireSnapshotAsync(store, paths, default); var iq = new JobQueue(store, paths, "shadow-import"); await iq.LoadAsync(default);
            foreach (var what in imports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (what == "group") { var gr = await QueueCommand.ImportDoneGroupAsync(iq, store, paths, false, default); Console.Error.WriteLine($"indexnode: shadow import group: {gr.GroupDone} group done, {gr.Seqs} seq, {gr.Joins} join, {gr.Holds} holds (overlay only)"); }
                else if (what == "process") { var pr = await QueueCommand.ImportDoneProcessAsync(iq, store, paths, false, default); Console.Error.WriteLine($"indexnode: shadow import process: {pr.Imported} imported, {pr.Partial} lack a zip, {pr.NotFull} not full (overlay only)"); }
                else { Console.Error.WriteLine($"indexnode: --with-import {what}: process and group are known"); return 2; }
            }
        }
        if (shadowOnly is { } only && a.Get("shadow-describe") != null)
        {   // 0.13.170: the describe proof: describe entries for the listed uploads go to the shadow overlay's queue only; the run claims nothing else
            if (Shadow == null) { Console.Error.WriteLine("indexnode: --shadow-describe needs --shadow"); return 2; }
            await JobQueue.RequireSnapshotAsync(store, paths, default); var dq = new JobQueue(store, paths, "shadow-describe"); await dq.LoadAsync(default);
            var at = Protocol.NowUtc();
            await dq.AppendLinesAsync(only.Select(id => QLine.Add(id, "describe", new JobDescriptor { Stage = "describe", JobId = id, Priority = 100, AddedAt = at }, at, force: true)), default);
            Console.Error.WriteLine($"indexnode: shadow describe: {only.Count} upload(s) queued for describe in the overlay only; claims limited to them");
        }
        if (redoIds is { Count: > 0 })
        {
            await JobQueue.RequireSnapshotAsync(store, paths, default); var rq = new JobQueue(store, paths, "redo-ids"); await rq.LoadAsync(default);
            await rq.AppendLinesAsync(DescribeImport.ForcedDescribeLines(redoIds, Protocol.NowUtc()), default);
            Console.Error.WriteLine($"indexnode: --redo-ids: {redoIds.Count} upload(s) re-described even when their drama row is current{(Shadow != null ? " (shadow overlay)" : "")}; claims limited to them");
        }
        var engine = new NodeEngine(store, paths, opts, handlers); engineRef = engine;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Log.Info("Ctrl+C: releasing current jobs"); cts.Cancel(); };
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });

        var budgetText = limits.Budget is { } bd ? $" budget={limits.Remaining}/{bd}" : "";
        var schedText = (a.Get("schedule") ?? cfg.Schedule) is { } sc ? " schedule=" + sc.Replace(' ', '_') + " window=" + (a.Get("window") ?? cfg.Window ?? "1h") : "";
        Log.Info($"node {nodeId}: stages={string.Join(',', stages)} lanes={lanes} ai-stages={(aiStages && ai.Configured ? "on" : "off")} threads={threads} worker-threads={opts.ThreadsPerWorker} prefix={paths.Prefix}{budgetText}{schedText} ai=[{ai.Describe()}]");
        Task? statusLoop = null;
        if (a.Get("status-out") is { } statusOut)
        {
            var every = StatusSnapshot.ParseEvery(a.Get("status-every"));
            statusLoop = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try { StatusSnapshot.WriteAtomic(statusOut, StatusSnapshot.Serialize(await StatusSnapshot.BuildAsync(store, paths, DateTimeOffset.UtcNow, cts.Token))); }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { Log.Info("status snapshot failed: " + Redact.Sas(e.Message)); }
                    try { await Task.Delay(every, cts.Token); } catch (OperationCanceledException) { }
                }
            });
        }
        try { await engine.RunAsync(cts.Token); } finally { if (Shadow != null) { Shadow.Flush(); Console.Error.WriteLine($"indexnode: shadow run: {Shadow.BlockedWrites} aggregate writes dropped; the overlay is saved under {a.Get("out-local")}"); } }
        cts.Cancel();
        if (statusLoop != null) await statusLoop;
        if (engine.BotBlocks > 0) Log.Info($"bot blocks: {engine.BotBlocks}, rotates: {engine.Rotates}, parks: {engine.Parks}");
          Log.Info("node stopped");
        return engine.ExitedForUpdate ? ControlFile.ExitRestartForVersion : 0;   // 0.13.169: 75 tells what started the node to fetch the newest release and start it again
    }

    /// <summary>Flags win over the config file. A --budget flag counts from the first run with that value; a config budget from when it was set.</summary>
    public static LimitState BuildLimits(Args a, NodeConfig cfg, string nodeId)
    {
        var local = new NodeLimits
        {
            Budget = a.Get("budget") is { } b ? int.Parse(b) : cfg.Budget,
            SampleBudget = a.Get("sample-budget") is { } sbf ? int.Parse(sbf) : cfg.SampleBudget,
            Schedule = a.Get("schedule") ?? cfg.Schedule,
            Window = a.Get("window") ?? cfg.Window,
        };
        if (local.Schedule != null) CronExpr.Parse(local.Schedule);
        if (local.Window != null) RefreshStage.ParseEvery(local.Window);
        var stamp = a.Has("budget") || a.Has("sample-budget") ? "flag" : cfg.BudgetSetAt ?? "";
        return new LimitState(nodeId, local, stamp, Path.Combine(NodeConfig.ConfigDir(), "state.json")) { ListAllowance = a.Get("list-allowance") is { } la ? int.Parse(la) : null };   // 0.13.160: listing operations this run may start
    }

    public static async Task<int> PriorityAsync(Args a)
    {
        var (_, store, paths, _) = Open(a);
        var q = await JobQueue.OpenAsync(store, paths, "cli", true, default);   // 0.13.26: the full download queue
        return await PriorityTool.RunAsync(a, q);
    }

    /// <summary>0.13.117: the media table of this store, else one from the configured SAS; null when there is none.</summary>
    static IMediaTable? SourceTableOf(NodeConfig cfg, HttpClient http, IStore store) => (MediaTables.For(store) is { } t && t is not IWriteOnlyMediaTable ? t : null) ?? (!cfg.HasTable ? null : cfg.OpenTable(http));

    public static async Task<int> SourcesAsync(Args a)
    {
        int priority = PriorityTool.ParseOption(a.Get("priority"));
        var sub = a.Positional.FirstOrDefault();
        var (cfg, store, paths, http) = Open(a);
        if (sub == "recount") return await SourceRecountCommand.RunAsync(a, store, paths);   // opens the queues read-only itself
        var queue = await JobQueue.OpenAsync(store, paths, "cli", true, default);   // 0.13.26: sources live in the full download queue
        int maxHeight = a.Get("max-height") is { } h ? int.Parse(h) : 480;
        var every = a.Get("every") ?? a.Get("schedule"); // null: "once" (a lookup on add, then nothing unless scheduled)
        switch (sub)
        {
            case "add":
            {
                var url = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources add <url>");
                var job = await Sources.ResolveAsync(new Tools(http, cfg), url, every ?? "once", Sources.ParseTabs(a.Get("tabs")), a.Has("follow-channels"), a.Get("backfill") is { } bf ? int.Parse(bf) : -1, maxHeight, default);
                if (a.Get("backfill") == null && job.Kind == "channel") job.Backfill = 0; // a channel's lookup takes its newest uploads as before (100); a playlist's takes every video
                job.Priority = priority;
                var created = await Sources.AddAsync(queue, job, default);
                Console.WriteLine($"{(created ? "added " : "exists")} {job.JobId}  {job.Kind}  {job.Name}  schedule={Schedule.Of(job).Describe()} backfill={(job.Backfill?.ToString() ?? "all")} followChannels={job.FollowChannels}{(created ? "  lookup due now (priority " + Protocol.RefreshNowPriority + ")" : "")}");
                return 0;
            }
            case "verdict" when a.Positional.ElementAtOrDefault(1) == "set":
                  return await SourceClassifyCommand.SetAsync(a, store, paths, queue);   // the operator's verdict (never overwritten by the model)
              case "classify":
                return await SourceClassifyCommand.RunAsync(a, cfg, store, paths, http, queue);   // 0.13.220: the verdict on each source (see SourceVerdict)
            case "import-members":
            {
                // 0.13.117 (one-off): every sources/<id>/members.json becomes member-<id> rows and a source row in the media table
                bool dry = a.Has("dry-run");
                var tab = SourceTableOf(cfg, http, store) ?? throw new InvalidOperationException("no media table: 'indexnode config set-media-table-sas <url>' (or INDEXNODE_MEDIA_TABLE_SAS_URL)");
                var rep = await SourceTable.ImportAsync(store, paths, tab, dry, default, a.Get("per-minute") is { } pm ? int.Parse(pm) : 0);
                Console.WriteLine($"{(dry ? "would import" : "imported")} {rep.Members} member(s) of {rep.Sources} source(s): {rep.MemberBatches} member batch(es) + {(rep.SourceRows + SourceTable.BatchSize - 1) / SourceTable.BatchSize} source batch(es) + 1 query = {rep.Operations} table request(s){(dry ? " (dry run: nothing written)" : "")}; {rep.SkippedSourceCounts} source row(s) keep the counts of their last full listing");
                return 0;
            }
            case "mark-unavailable":
            {
                // 0.13.156 (one-off): what is already known as no longer available gets its marks (see UnavailableRepair); --per-minute N paces it
                bool dry = a.Has("dry-run");
                var tab = SourceTableOf(cfg, http, store) ?? throw new InvalidOperationException("no media table: 'indexnode config set-media-table-sas <url>' (or INDEXNODE_MEDIA_TABLE_SAS_URL)");
                var rep = await UnavailableRepair.RunAsync(queue, store, paths, tab, dry, a.Get("per-minute") is { } pm2 ? int.Parse(pm2) : 0, Protocol.NowUtc(), default);
                Console.WriteLine($"{(dry ? "would mark" : "marked")} {rep.Items.Count} upload(s) no longer available: {rep.QueueEntries} from failed / turned-down queue entries, {rep.GoneMembers} member rows and {rep.GoneUploads} upload rows with goneAt, {rep.SweepEntries} from the latest availability sweep ({rep.AlreadyMarked} already marked)");
                Console.WriteLine("  by reason: " + (rep.Items.Count == 0 ? "none" : Unavailable.Text(rep.ByReason)));
                Console.WriteLine("  found by: " + (rep.Items.Count == 0 ? "none" : Unavailable.Text(rep.ByFrom)));
                Console.WriteLine($"  with a source: {rep.WithSource} of {rep.Items.Count} (queue subject or member rows; {rep.MemberLookups} member lookup query(ies)); write batches: {rep.UploadBatches} upload + {rep.MemberBatches} member");
                foreach (var kv in rep.BySource.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal)) Console.WriteLine($"  {kv.Value,6}  {kv.Key}");
                Console.WriteLine($"  table requests: {rep.Reads} read(s) + {rep.Writes} write batch(es) = {rep.Operations}{(dry ? " (dry run: nothing written)" : "")}");
                return 0;
            }
            case "walk":
            {
                // 0.13.156: the inspection of the walk's queueing (the service does the real queueing in its periodic work); reads only, writes nothing
                if (!a.Has("dry-run")) throw new ArgumentException("sources walk --dry-run [--min-priority N] [--out-local <dir>]: only the dry run exists; the download service queues never-queued members itself");
                var tab = SourceTableOf(cfg, http, store) ?? throw new InvalidOperationException("no media table: 'indexnode config set-media-table-sas <url>' (or INDEXNODE_MEDIA_TABLE_SAS_URL)");
                var procW = await JobQueue.OpenAsync(store, paths, "cli", false, default);
                var rep = await WalkInspect.RunAsync(queue, procW, tab, a.Get("min-priority") is { } mp ? int.Parse(mp) : int.MinValue, default);
                var lines = WalkInspect.Text(rep); foreach (var l in lines) Console.WriteLine(l);
                if (a.Get("out-local") is { } dir)
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllLines(Path.Combine(dir, "walk-dry-run.txt"), lines);
                    File.WriteAllText(Path.Combine(dir, "walk-dry-run.json"), WalkInspect.Json(rep).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                    Console.WriteLine("written to " + Path.GetFullPath(dir));
                }
                return 0;
            }
            case "migrate-seen":
            {
                bool dry = a.Has("dry-run"); int srcs = 0, ids = 0, files = 0; var at = Protocol.NowUtc();
                foreach (var j in Sources.List(queue))
                {
                    if (await SourceMembers.MigrateSeenAsync(store, paths, j.JobId, j.Seen, at, default, dry) is not { } n) continue;
                    if (n > 0 || await store.HeadAsync(paths.SourceSeen(j.JobId), default) != null) { srcs++; ids += n; }
                    if (dry && await store.HeadAsync(paths.SourceSeen(j.JobId), default) != null) files++;
                }
                Console.WriteLine($"{(dry ? "would migrate" : "migrated")} {srcs} source(s): {ids} id(s) {(dry ? "would become" : "became")} members{(dry ? $", {files} seen.json file(s) would be deleted (dry run: nothing written)" : "; seen.json deleted")}");
                return 0;
            }
            case "set-tabs":
            {
                var tabs = Sources.ParseTabs(a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources set-tabs videos|videos,shorts --all [--dry-run]"));
                if (!a.Has("all")) throw new ArgumentException("sources set-tabs <tabs> --all [--dry-run] (every followed source)");
                bool dry = a.Has("dry-run"); int n = await Sources.SetTabsAsync(queue, tabs, dry, default);
                Console.WriteLine($"{(dry ? "would set" : "set")} tabs={string.Join(',', tabs)} on {n} source(s){(dry ? " (dry run: nothing written)" : "")}");
                return 0;
            }
            case "list":
            {
                var list = Sources.List(queue);
                if (list.Count == 0) Console.WriteLine("(no followed sources)");
                var states = queue.Read(st => st.Subjects.Values.Where(s => s.Entries.ContainsKey("refresh")).ToDictionary(s => s.Id, s => s.Entries["refresh"].State));
                // 0.13.117: the source rows of the media table (one query): the counts of each source's last full listing
                var counts = new Dictionary<string, TableRow>(StringComparer.Ordinal);
                if (SourceTableOf(cfg, http, store) is { } ctab)
                    try { foreach (var r in await ctab.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", SourceTable.SourceFields, default)) counts[r.RowKey] = r; }
                    catch (Exception e) when (e is not OperationCanceledException) { Console.WriteLine("(source counts unavailable: " + Redact.Sas(e.Message) + ")"); }
                foreach (var j in list) Console.WriteLine(Sources.FormatRow(j, states.GetValueOrDefault(j.JobId), counts.GetValueOrDefault(j.JobId)));
                return 0;
            }
            case "schedule":
            {
                var sid = PriorityTool.SourceId(a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources schedule <id> dynamic|off|once|6h|1d|daily@03:00"));
                var j = await Sources.SetScheduleAsync(queue, sid, a.Positional.ElementAtOrDefault(2) ?? throw new ArgumentException("sources schedule <id> dynamic|off|once|6h|1d|daily@03:00"), default);
                Console.WriteLine($"{sid}: schedule {Schedule.Of(j).Describe()}{(j.NextRefresh != null ? ", next refresh " + j.NextRefresh : ", no further refresh unless triggered (sources refresh " + sid + ")")}");
                return 0;
            }
            case "lookup":
            case "refresh":
            {
                if (sub == "refresh" && a.Has("all-due"))
                {
                    var due = await Sources.DueAsync(queue);
                    int n = 0; foreach (var d in due) if (await Sources.TriggerAsync(queue, d, "refresh", default)) n++;
                    Console.WriteLine($"{n} scheduled refresh(es) made due now at priority {Protocol.RefreshNowPriority}");
                    return 0;
                }
                var sid = PriorityTool.SourceId(a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException($"sources {sub} <id>|--all-due"));
                int? bfl = a.Get("backfill") is { } bfs ? int.Parse(bfs) : null;   // 0.13.74: how deep a channel lookup lists (its newest N uploads)
                Console.WriteLine(await Sources.TriggerAsync(queue, sid, sub, default, backfill: bfl) ? $"{sid}: {sub} due now (priority {Protocol.RefreshNowPriority}){(bfl != null ? $", backfill {bfl}" : "")}; the next free downloader runs it" : $"{sid}: a node is running it right now");
                return 0;
            }
            case "priority":
            {
                var what = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources priority <source id|url> N");
                int np = PriorityTool.ParseOption(a.Positional.ElementAtOrDefault(2) ?? throw new ArgumentException("sources priority <source id|url> N"));
                var sid = PriorityTool.SourceOrVideoId(what);
                List<string>? listed = null;
                if (!sid.StartsWith("v-") && !a.Has("no-list"))
                {
                    var w = Sources.List(queue).FirstOrDefault(x => x.JobId == sid) ?? throw new ArgumentException($"no source {sid}");
                    try { listed = await PriorityTool.ListIdsAsync(new Tools(http, cfg), w, default); }
                    catch (Exception e) { Console.Error.WriteLine($"could not list {sid} with yt-dlp ({e.Message}); only videos with a recorded source are re-tagged (run this on a machine YouTube allows, e.g. a residential one, to match older jobs)"); }
                }
                var r = await PriorityTool.SetSourceAsync(queue, sid, np, listed, default);
                Console.WriteLine($"{sid}: priority {np}; {r.Videos} video(s), {r.Changed} job(s) changed, skipped {r.Skipped.Values.Sum()}{(r.Skipped.Count > 0 ? " (" + string.Join(", ", r.Skipped.Select(k => $"{k.Value} {k.Key}")) + ")" : "")}{(r.Matched > 0 ? $"; {r.Matched} older job(s) matched by the listing" : "")}");
                return 0;
            }
            case "names":
            {
                // 0.13.151: `sources names [--dry]`: every channel source without a @handle or a YouTube title gets the one its uploads' records say (one read of videos.agg, no YouTube call),
                // so the list of sources (GET /v1/sources, the app's filter) finds it by them
                var docs = await VideoAggregate.ReadManyAsync(store, paths, null, default) ?? throw new ArgumentException("this store has no videos.agg");
                var names = SourceAdmin.NamesFromRecords(docs.Values.Select(d => d.Root));
                var (chans, changed) = await SourceAdmin.SetNamesAsync(queue, names, a.Has("dry"), default);
                Console.WriteLine($"{chans} channel source(s); the records name {names.Count} channel(s); {changed} source(s) {(a.Has("dry") ? "would get" : "got")} a @handle or a title{(a.Has("dry") ? " (dry run: nothing written)" : "")}");
                return 0;
            }
            case "trust":
            case "rows":
            {
                // 0.13.124: `sources trust <id> [--off] [--dry-run]` (see SourceAdmin: the AI classify is skipped, the rules stay) and `sources rows [<id>]` (the list the phone shows)
                if (sub == "rows")
                {
                    if (a.Has("stats"))   // 0.13.126: `sources rows --stats`: the counts GET /v1/stats answers, from the two queues as they are now (read-only)
                    {
                        var pq = await JobQueue.OpenAsync(store, paths, "cli", false, default); var wq = new JobQueue(store, paths.DownloadWork, "cli"); await wq.LoadAsync(default); var cs = QueueStats.Count(queue, pq, queue.NowUtc(), wq);
                        foreach (var k in QueueStats.Keys) Console.WriteLine($"{cs[k],8}  {k}");
                        return 0;
                    }
                    if (a.Has("walk") && a.Has("table"))   // 0.13.134: `sources rows --walk --table [--top N] [--reads N]`: the walk from the table as the download service would make it now (read-only): the sources' rows, the member rows of the first sources, against the queues
                    {
                        var tbl = MediaTables.For(store) ?? throw new ArgumentException("this node has no media table (mediaTableSas)");
                        var pqT = await JobQueue.OpenAsync(store, paths, "cli", false, default); var wqT = new JobQueue(store, paths.DownloadWork, "cli"); await wqT.LoadAsync(default);
                        var nowT = queue.NowUtc(); int topT = int.TryParse(a.Get("top"), out var tt) ? tt : SourceWalk.Window, readsT = int.TryParse(a.Get("reads"), out var rr) ? rr : 12;
                        var rowsT = (await tbl.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", null, default)).ToDictionary(r => r.RowKey, StringComparer.Ordinal);
                        var srcT = TableWalk.Order(queue.Read(st => st.Subjects.Values.Where(s => s.Entries.ContainsKey("refresh")).Select(s =>
                        {
                            var cfgT = TableWalk.ConfigOf(s.Id, s.Entries["refresh"]); var rowT = rowsT.GetValueOrDefault(s.Id); if (rowT?.Num("subscribers") is { } sbT) cfgT["subscribers"] = (long)sbT;
                            return TableWalk.SrcOf(s.Id, cfgT, rowT?.Str("lastFullAt"));
                        }).ToList()));
                        var onWorkT = wqT.Read(w => w.Subjects.Values.Where(s => s.Entries.ContainsKey("sample")).Select(s => s.Id).ToHashSet(StringComparer.Ordinal));
                        TableWalk.State StateT(string id) => queue.Read(st => TableWalk.StateOf(st.Get(id), onWorkT.Contains(id) || pqT.Read(p => p.Get(id) != null), nowT));
                        var winT = await TableWalk.NextAsync(srcT, async s => ((await SourceTable.ReadMembersAsync(tbl, s.Id, default)).Values, true), StateT, nowT, topT, readsT);
                        int nT = 0;
                        foreach (var st in winT.Steps) Console.WriteLine($"{++nT,4}  priority {st.Source.Priority,4}  {st.Source.Kind,-8}  {(st.Source.NeverListed ? "never listed in full: its listing comes first" : $"members {st.Members,5}  taken {st.Eligible,5}  open {st.Open,5}"),-46}  {st.Source.Id}  {st.Source.Name}");
                        Console.WriteLine($"{srcT.Count} source(s) in the walk ({rowsT.Count} have a row in the table, {srcT.Count(s => !s.NeverListed)} listed in full); this window: {winT.Items.Count} upload(s) from {winT.Steps.Count(s => s.Open > 0)} source(s), {winT.Items.Count(i => queue.Read(st => st.Get(i.Id) == null))} of them with no queue entry yet, {winT.Steps.Count(s => s.Source.NeverListed)} source(s) to list first, {winT.Reads} member read(s){(winT.All ? "" : "; more follows")}");
                        foreach (var it in winT.Items.Take(int.TryParse(a.Get("show"), out var sh) ? sh : 10)) Console.WriteLine($"      {it.Id}  {it.Source}  {(it.Pub is { Length: >= 10 } pb ? pb[..10] : "?")}  {(queue.Read(st => st.Get(it.Id) == null) ? "no queue entry yet" : "its waiting entry")}");
                        return 0;
                    }
                    if (a.Has("walk"))   // 0.13.128: `sources rows --walk [--top N]`: the source walk as it stands, from the queue as it is now (read-only): the order the download service hands work out in when control download-source is walk
                    {
                        var now = queue.NowUtc(); var plan = queue.Read(st => SourceWalk.Plan(st, now)); int top = int.TryParse(a.Get("top"), out var tn) ? tn : 40, n = 0;
                        if (a.Get("dump") is { Length: > 0 } dumpTo)   // 0.13.131: --dump <file>: every upload that waits (a sample to take, or a download ready) with the sources its entries record, one per line
                        {
                            var waitingRows = queue.Read(st => st.Subjects.Values.Where(s => !s.Entries.ContainsKey("refresh") && s.Entries.Values.Any(e => !e.Final && e.Hold == null && e.State == "pending" && e.Stage is "sample" or "download")).Select(s => s.Id + "	" + string.Join(",", SourceWalk.SourcesOf(s)) + "	" + string.Join(",", s.Entries.Values.Where(e => !e.Final).Select(e => e.Stage))).ToList());
                            await File.WriteAllLinesAsync(dumpTo, waitingRows); Console.WriteLine($"{waitingRows.Count} waiting upload(s) written to {dumpTo}");
                        }
                        foreach (var p in plan.Take(top)) Console.WriteLine($"{++n,4}  priority {p.Source.Key.Priority,4}  {p.Source.Kind ?? "-",-8}  {(p.Source.Key.Subscribers > 0 ? p.Source.Key.Subscribers + " subs" : ""),-14}  to sample {p.Waiting,6}  ready {p.Ready,4}  {(p.Source.ListingDue ? "listing due  " : "")}{(p.Newest is { Length: >= 10 } nw ? "newest " + nw[..10] + "  " : "")}{p.Source.Id}  {p.Source.Name}");
                        Console.WriteLine($"{plan.Count} step(s): {plan.Sum(p => p.Waiting)} upload(s) to sample, {plan.Sum(p => p.Ready)} ready to download, {plan.Count(p => p.Source.ListingDue)} listing(s) due, {queue.Read(st => SourceWalk.Sources(st, now).Values.Count(x => x.NeverListed))} source(s) never listed in full (each is listed when the walk reaches it); control download-source = {(ControlFile.Parse((await store.GetAsync(paths.Control, default))?.Data).WalkOn ? "walk" : "queue")}");
                        return 0;
                    }
                    if (a.Has("account") && a.Positional.ElementAtOrDefault(1) is { } accId)   // 0.13.132: `sources rows <id> --account`: where every upload of the source stands (read-only)
                    {
                        var pq2 = await JobQueue.OpenAsync(store, paths, "cli", false, default);
                        var rec = SourceAccount.ByRecordedSource(queue, pq2).GetValueOrDefault(accId); var accMem = await SourceAccount.OfMembersAsync(queue, pq2, MediaTables.For(store), accId, default);
                        Console.WriteLine($"{accId}: uploads that record it: {(rec == null ? 0 : SourceAccount.Total(rec))}{(rec == null ? "" : " (" + SourceAccount.Text(rec) + ")")}");
                        Console.WriteLine(accMem == null ? "  no member rows in the table (never listed in full)" : $"  members in the table: {accMem.Listed} ({SourceAccount.Text(accMem.Account)}){(accMem.Gone > 0 ? $"; {accMem.Gone} marked gone" : "")}");
                        return 0;
                    }
                    var only = a.Positional.ElementAtOrDefault(1);
                    var lengths = only == null ? null : await SourceAdmin.LengthsAsync(queue, MediaTables.For(store), null, true, default, only);   // one source asked for: its member rows give the lengths the walk sees; the whole list uses what the jobs record
                    // 2026-12-16: the members with no queue subject wait too: one source asked for = its member rows (exact); the whole list = each source row's member count less its resident uploads (an estimate)
                    var tblR = MediaTables.For(store); var pqR = await JobQueue.OpenAsync(store, paths, "cli", false, default);
                    var presentR = tblR == null ? [] : (await tblR.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", ["present", "listed"], default)).Where(r => (r.Num("present") ?? r.Num("listed")) != null).ToDictionary(r => r.RowKey, r => (int)(r.Num("present") ?? r.Num("listed"))!.Value, StringComparer.Ordinal);
                    var memR = only != null && tblR != null ? (await SourceTable.ReadMembersAsync(tblR, only, default)).Values.ToList() : null;
                    SourceCounts.Tally? NoSub(string sid, int resident) => memR != null && sid == only ? SourceCounts.FromMembers(memR, id => queue.Read(st => st.Get(id) != null) || pqR.Read(pr => pr.Get(id) != null)) : presentR.TryGetValue(sid, out var pn) ? SourceCounts.Estimate(pn, resident) : null;
                    var rows = await SourceAdmin.WithListingsAsync(SourceAdmin.List(queue, lengths, NoSub), tblR, default);
                    foreach (var r in rows.Where(r => only == null || r.Id == only)) Console.WriteLine($"{r.Id}  priority {r.Priority}  {(r.Trusted ? "trusted  " : "")}{(r.Halted ? "halted  " : "")}{r.Kind}  listed {r.Members?.ToString() ?? "?"}  waiting {r.Waiting}{(r.WaitingFrom != null ? " (" + r.WaitingFrom + ")" : "")}  ready {r.Ready}  held-ai {r.HeldAi}  unclassified {r.Unclassified}  {(r.ListingQueued ? "listing queued  " : "")}last listed {r.LastListed ?? "never"}{(r.LastResult != null ? " (" + r.LastResult + ")" : "")}  {r.Name}  unknown length {r.UnknownLength}  too short {r.TooShort}");
                    Console.WriteLine($"{rows.Count} source(s): {rows.Count(r => r.Trusted)} trusted, {rows.Count(r => r.Halted)} halted; {rows.Sum(r => r.Waiting)} upload(s) waiting for a sample, {rows.Sum(r => r.Ready)} ready to download");
                    return 0;
                }
                var id = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources trust <id> [--off] [--dry-run]");
                var mem = (await SourceMembers.ReadAsync(store, paths, id, default)).Members.Select(m => m.Id).ToList(); bool dry = a.Has("dry-run"), on = !a.Has("off");
                var t = await SourceAdmin.SetTrustedAsync(queue, id, on, mem, dry, default);
                Console.WriteLine($"{id}: {(dry ? "would be " : "")}{(on ? "trusted" : "no longer trusted")} ({mem.Count} member(s)); {t.Decided} unclassified upload(s) decided by the rules ({t.Candidates} go on), {t.Reopened} the AI had turned down opened again, {t.StillRejected} stay turned down by a rule");
                if (dry) Console.WriteLine("dry run: nothing written");
                return 0;
            }
            case "list-direct":
            {
                // 0.13.133: `sources list-direct <id>`: list the source here (this node's yt-dlp) and hand the whole listing to the download service, which folds it at once. No queue item, no store access from here.
                var lid = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources list-direct <id>");
                var lds = cfg.Downloader(); if (string.IsNullOrWhiteSpace(lds.CheckUrl)) throw new ArgumentException("no check server in this node's config (check.url)");
                using var lhttp = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                var lr = await DownloadServiceClient.ListDirectAsync(new Tools(lhttp, cfg), lhttp, lds.CheckUrl!, lds.CheckToken, cfg.NodeName ?? Environment.MachineName, lid, () => DateTimeOffset.UtcNow, default);
                Console.WriteLine($"{lid}: {lr["listed"]} listed{(lr["subscribers"] is { } sb ? $", {sb} subscribers" : "")}; the service says: {lr["result"]}");
                return 0;
            }
            case "halt":
            case "resume":
            {
                // 0.13.119 (owner, 2026-12-01): see SourceHalt. The members are the source's members.json; --ids <file> adds to them (or stands in for a file that is gone).
                var id = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException($"sources {sub} <id> [--reason R] [--ids <file>] [--dry-run]");
                var mem = (await SourceMembers.ReadAsync(store, paths, id, default)).Members.Select(m => m.Id).ToList();
                if (a.Get("ids") is { } idf) mem.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')));
                mem = mem.Distinct(StringComparer.Ordinal).ToList(); bool dry = a.Has("dry-run");
                var processing = await JobQueue.OpenAsync(store, paths, "cli", false, default);
                SourceHalt.Report r;
                if (sub == "halt") { var work = new JobQueue(store, paths.DownloadWork, "cli"); await work.LoadAsync(default); r = await SourceHalt.HaltAsync(queue, work, processing, id, mem, a.Get("reason"), dry, default, a.Has("claimed")); }
                else r = await SourceHalt.ResumeAsync(queue, processing, id, mem, dry, default);
                Console.WriteLine($"{id}: {r.Members} member(s); {(dry ? "would " : "")}{(sub == "halt" ? "stop" : "re-open")} {r.Download} entr{(r.Download == 1 ? "y" : "ies")} in the download queue and {r.Process} in the processing queue ({r.Ids.Count} upload(s)){(sub == "halt" ? $", drop {r.Work} from the work queue" : "")}; the source itself: {(r.Source ? (sub == "halt" ? "no longer listed" : "listed again") : "unchanged")}{(r.Claimed > 0 ? $"; {r.Claimed} claimed subject(s) left alone: run it again when their node is done" : "")}");
                foreach (var kv in r.ByEntry) Console.WriteLine($"  {kv.Value,5}  {kv.Key}");
                if (a.Get("ids-out") is { } of) File.WriteAllLines(of, r.Ids);
                if (dry) Console.WriteLine("dry run: nothing written");
                return 0;
            }
            case "remove":
            {
                var id = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources remove <id>");
                if (queue.Read(st => st.Entry(id, "refresh")) == null) { Console.Error.WriteLine($"no source {id}"); return 1; }
                await queue.AppendLinesAsync([new QLine { T = "drop", S = id, Stage = "refresh" }], default);
                Console.WriteLine($"removed {id} (its downloaded videos stay)");
                return 0;
            }
            case "import":
            {
                var file = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("sources import <channels.json>");
                var r = await Sources.ImportAsync(queue, File.ReadAllBytes(file), every ?? "dynamic", Sources.ParseTabs(a.Get("tabs")), maxHeight, default, priority);
                Console.WriteLine($"{r.Added} added, {r.Existed} already existed{(r.Skipped > 0 ? $", {r.Skipped} skipped (no channelId)" : "")}");
                return 0;
            }
            default: throw new ArgumentException("sources add <url> | list | remove <id> | import <channels.json> | schedule <id> off|once|6h|1d|daily@03:00 | lookup <id> | refresh <id>|--all-due | priority <source id|url> N");
        }
    }

    /// <summary>0.13.120: `ai review [--limit 40] [--again] [--dry-run] [--per-minute 20] [--models a,b] [--arbiter m] [--out file]`: one pass of <see cref="AiReview"/> over the AI holds without a verdict.</summary>
    public static async Task<int> AiReviewAsync(Args a)
    {
        var (cfg, store, paths, http) = Open(a); using var _h = http;
        var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable); Redact.Register(ai.Key);
        if (!ai.Configured) throw new InvalidOperationException("ai review needs the AI endpoint (ai.base-url, ai.key)");
        bool dry = a.Has("dry-run"); int limit = a.Get("limit") is { } l ? int.Parse(l) : 40, perMin = a.Get("per-minute") is { } pm ? Math.Max(1, int.Parse(pm)) : 20;
        if (a.Has("leave"))
        {   // 0.13.121: `ai review --leave --ids=<file> [--mark unsure]`: these uploads are left for the owner without asking a model (a review made outside the command found them unsure): ai.review is set, so no pass takes them
            var ids = File.ReadAllLines(a.Get("ids") ?? throw new ArgumentException("ai review --leave --ids=<file>")).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')).Distinct(StringComparer.Ordinal).ToList();
            string mark = a.Get("mark") ?? "unsure", at = Protocol.NowUtc(); int n = 0, skipped = 0;
            foreach (var id in ids)
            {
                bool set = false;
                if (!dry) await VideoJson.UpdateAsync(store, paths, id, root => { if ((root["ai"] as System.Text.Json.Nodes.JsonObject)?["review"] == null) set = AiReview.Mark(root, mark, at, null); }, default);
                else set = (await VideoJson.ReadAsync(store, paths, id, default))?.Root is { } r0 && AiHold.Verdict(r0) == null && (r0["ai"] as System.Text.Json.Nodes.JsonObject)?["review"] == null;
                if (set) n++; else skipped++;
                await Task.Delay(TimeSpan.FromSeconds(60.0 / perMin));
            }
            Console.WriteLine($"{(dry ? "would mark" : "marked")} {n} upload(s) ai.review = {mark}; {skipped} skipped (a verdict, a mark already, or no record)");
            if (dry) Console.WriteLine("dry run: nothing written");
            return 0;
        }
        if (a.Get("sheets-to") is { } sheetDir)
        {   // 0.13.142 `ai review --sheets-to <dir> --ids <file> [--threads 8]` (owner 2026-12-03: "create sheets and maybe some kind of manifest for all of the existing dramas ... tell Sonnet to just go through each of the sheets"):
            // the review's own contact sheet per upload (8 frames, 4 to a row, no text) as <id>.jpg, and manifest.jsonl (id, kind, title, channel, duration, probe score and flag, any verdict). Reads only; a sheet already there is kept.
            var ids = File.ReadAllLines(a.Get("ids") ?? throw new ArgumentException("ai review --sheets-to <dir> --ids <file>")).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')).Distinct(StringComparer.Ordinal).ToList();
            Directory.CreateDirectory(sheetDir); int threads = a.Get("threads") is { } th ? int.Parse(th) : 8, made = 0, kept = 0, none = 0, done = 0;
            var maker = new AiReview(store, paths, new Tools(http, cfg), new AiClient(http, ai)); var lines = new System.Collections.Concurrent.ConcurrentBag<string>();
            await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = threads }, async (id, ct) =>
            {
                var file = Path.Combine(sheetDir, id + ".jpg"); bool have = File.Exists(file); string? err = null;
                try { if (!have) { if (await maker.SheetAsync(id, ct) is { } jpg) { await File.WriteAllBytesAsync(file, jpg, ct); Interlocked.Increment(ref made); } else { Interlocked.Increment(ref none); err = "fewer than 4 frames"; } } else Interlocked.Increment(ref kept); }
                catch (Exception e) when (e is not OperationCanceledException) { Interlocked.Increment(ref none); err = e.Message.Split('\n')[0]; }
                var root = (await VideoJson.ReadAsync(store, paths, id, ct))?.Root; var y = root?["youtube"] as System.Text.Json.Nodes.JsonObject; var aiSec = root?["ai"] as System.Text.Json.Nodes.JsonObject;
                lines.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = id, ["kind"] = root?["download"] != null ? "processed" : "sampled", ["sheet"] = File.Exists(file) ? id + ".jpg" : null, ["error"] = err,
                    ["title"] = (string?)y?["title"], ["channel"] = (string?)y?["channel"], ["durationSeconds"] = (double?)y?["durationSeconds"],
                    ["score"] = (double?)aiSec?["score"], ["flag"] = (bool?)aiSec?["flag"], ["verdict"] = AiHold.Verdict(root ?? new()), ["review"] = (string?)aiSec?["review"] }.ToJsonString());
                var n = Interlocked.Increment(ref done); if (n % 200 == 0) Console.WriteLine($"{n}/{ids.Count}: {made} made, {kept} already there, {none} without a sheet");
            });
            File.WriteAllLines(Path.Combine(sheetDir, "manifest.jsonl"), lines.OrderBy(x => x, StringComparer.Ordinal));
            Console.WriteLine($"sheets: {ids.Count} upload(s): {made} made, {kept} already there, {none} without a sheet; manifest.jsonl written");
            return 0;
        }
        await JobQueue.RequireSnapshotAsync(store, paths, default);
        var processing = await JobQueue.OpenAsync(store, paths, "cli", false, default);
        var download = await JobQueue.OpenAsync(store, paths, "cli", true, default);
        var def = new AiReview(store, paths, new Tools(http, cfg), new AiClient(http, ai));
        var review = new AiReview(store, paths, new Tools(http, cfg), new AiClient(http, ai))
        {
            Pair = a.Get("models") is { } ms ? ms.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : cfg.AiReviewModels is { Length: > 0 } cm ? cm : def.Pair,
            Arbiter = a.Get("arbiter") ?? cfg.AiReviewArbiter ?? def.Arbiter,
            UseModels = a.Has("models") || a.Has("arbiter") || a.Has("use-models"),   // 0.13.144: without one of these the pass settles holds from the two-probe rule only
        };
        var r = await review.RunAsync(processing, download, limit, a.Has("again"), dry, TimeSpan.FromSeconds(60.0 / perMin), default, Console.WriteLine);
        foreach (var v in r.Verdicts) Console.WriteLine($"{v.Upload}: {v.Value} by {v.By} ({string.Join(", ", v.Models.Select(m => m.Key + " " + (m.Value ?? "no answer")))}){(v.Why != null ? ": " + v.Why : "")}");
        Console.WriteLine($"AI review ({string.Join(" + ", review.Pair)}; arbiter {review.Arbiter}): {r.Listed} hold(s) without a verdict, {r.Taken} taken: {r.Ai} ai, {r.Real} real ({(dry ? "holds to release" : "released")}: {(dry ? r.Real : r.Released)}), {r.Unsure} unsure, {r.NoPictures} without pictures");
        if (a.Get("out") is { } f) File.WriteAllText(f, System.Text.Json.JsonSerializer.Serialize(r.Verdicts, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        if (dry) Console.WriteLine("dry run: nothing written");
        return 0;
    }

    /// <summary>0.13.157: `ai rule-holds`: see <see cref="AiRuleHolds"/>. The store is wrapped read-only for --dry-run (any write throws), and every op is counted.</summary>
    public static async Task<int> AiRuleHoldsAsync(Args a)
    {
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        bool dry = a.Has("dry-run");
        int limit = a.Get("limit") is { } l ? int.Parse(l, System.Globalization.CultureInfo.InvariantCulture) : int.MaxValue;
        int perMin = a.Get("per-minute") is { } pm ? Math.Max(1, int.Parse(pm, System.Globalization.CultureInfo.InvariantCulture)) : 20;
        int threads = a.Get("threads") is { } th ? Math.Max(1, int.Parse(th, System.Globalization.CultureInfo.InvariantCulture)) : Math.Max(1, Environment.ProcessorCount);
        var outDir = a.Get("out-local"); if (dry && outDir == null) throw new ArgumentException("ai rule-holds --dry-run needs --out-local <dir> (the per-upload results)");
        if (outDir != null) { Directory.CreateDirectory(outDir); foreach (var f in new[] { "results.tsv", "contradictions.tsv", "summary.json" }) File.Delete(Path.Combine(outDir, f)); }
        IReadOnlySet<string>? ids = a.Get("ids") is { } idf ? File.ReadAllLines(idf).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')).ToHashSet(StringComparer.Ordinal) : null;
        // a one-off may go above the per-box storage limit (owner, 2026-12-03): the meter's per-minute cap is raised to what the pace needs
        int maxPerMin = a.Get("max-per-min") is { } mp ? int.Parse(mp, System.Globalization.CultureInfo.InvariantCulture) : Math.Max(StoreMeter.Current.Limits.MaxPerMin, perMin * 20);
        StoreMeter.Current.Limits.MaxPerMin = Math.Max(StoreMeter.Current.Limits.MaxPerMin, maxPerMin); StoreMeter.Current.Limits.WarnPerMin = Math.Max(StoreMeter.Current.Limits.WarnPerMin, maxPerMin);
        StoreMeter.Current.Limits.MaxPerStep = Math.Max(StoreMeter.Current.Limits.MaxPerStep, 1_000_000);
        using var http = NewHttp();
        IStore rest = new RestStore(http, cfg.Sas);
        var counting = new OpCountingStore(rest, dry);
        if (cfg.HasTable) { IMediaTable table = cfg.OpenTable(http); if (dry) table = new ReadOnlyMediaTable(table); MediaTables.Attach(rest, table); }
        var store = StageZipStore.Wrap(counting); var paths = new Paths(a.Get("prefix") ?? "index/");
        var settings = cfg.PreCheck ?? new PreCheckSettings(); var tools = new Tools(http, cfg); var ct = CancellationToken.None;
        var (detPath, recPath) = await Models.EnsureBuffaloSAsync(http, ct);
        using var det = new Scrfd(detPath, threads); using var emb = new ArcFace(recPath, threads);
        var probeSecs = new List<double>();
        async Task<AiFaceResult?> FaceOf(string id, CancellationToken t)
        {
            var r = await SampleFaces.ProbeAsync(store, paths, tools, cfg, id, settings.Frames, det, emb, t);
            if (r != null) lock (probeSecs) probeSecs.Add(r.ExtractSeconds + r.ProbeSeconds);
            return r?.Result;
        }
        await JobQueue.RequireSnapshotAsync(store, paths, ct);
        var processing = await JobQueue.OpenAsync(store, paths, "cli", false, ct);
        var download = await JobQueue.OpenAsync(store, paths, "cli", true, ct);
        Console.Error.WriteLine($"ai rule-holds: {(dry ? "DRY RUN (the store is read-only)" : "REAL RUN")}, {perMin} upload(s) a minute at most, {threads} model threads, storage cap {StoreMeter.Current.Limits.MaxPerMin} ops/min; face {settings.AiFaceReal}/{settings.AiFaceAi}, frames {settings.AiFlag}/{settings.AiFrameAi}");
        var all = await VideoJson.ReadManyAsync(store, paths, Array.Empty<string>(), ct, all: true);   // the aggregate: owner verdicts by channel and drama group
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var job = new AiRuleHolds(store, paths, settings, FaceOf);
        var r = await job.RunAsync(processing, download, dry, limit, ids, TimeSpan.FromSeconds(60.0 / perMin), all, ct, Console.Error.WriteLine, row => { if (outDir != null) AiRuleHolds.WriteRow(outDir, row); });
        var judged = r.Rows.Where(x => x.Result is not (AiRuleHolds.NoSample or AiRuleHolds.Failed)).ToList();
        string Avg(IEnumerable<double> xs) => xs.Any() ? xs.Average().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "-";
        foreach (var c in r.Contradictions) Console.WriteLine($"contradiction: {c.Id} {c.Result} vs owner {c.OtherVerdict} on {c.Over} {c.Key} ({c.Other})");
        Console.WriteLine($"ai rule-holds{(dry ? " (dry run)" : "")}: {r.Holds} AI hold(s): {r.WithVerdict} with a verdict (skipped), {r.WithRule} with the rule already (skipped), {r.Candidates} to judge, {r.Rows.Count} taken");
        Console.WriteLine($"  release {r.Release}, ai {r.Ai}, held {r.Held}, no sample {r.NoSample}, failed {r.Failed}; frame score of another or unknown model (band unsure): {r.OtherFrameModel}");
        Console.WriteLine($"  contradictions with owner verdicts: {r.Contradictions.Count(c => c.Over == "upload")} on the upload itself, {r.Contradictions.Count(c => c.Over == "channel")} by channel, {r.Contradictions.Count(c => c.Over == "group")} by drama group");
        if (!dry) Console.WriteLine($"  written: {r.RecordsWritten} record(s), {r.VerdictsSet} verdict(s) by {AiReview.ProbesBy}, {r.Released} upload(s) released; {r.SkippedAtWrite.Count} left (a verdict or the rule arrived meanwhile)");
        Console.WriteLine($"  time: {sw.Elapsed.TotalMinutes:F1} min; per upload {Avg(r.Rows.Select(x => x.Seconds))} s with pacing, probe {Avg(probeSecs)} s (frames + faces)");
        Console.WriteLine($"  store ops: {counting.Reads} read(s), {counting.Writes} write(s); {string.Join(", ", counting.Ops.Select(kv => kv.Key.Replace("Async", "") + " " + kv.Value))}; per judged upload {(judged.Count == 0 ? "-" : ((double)(counting.Reads + counting.Writes) / judged.Count).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))}");
        if (outDir != null)
        {
            File.WriteAllLines(Path.Combine(outDir, "contradictions.tsv"), new[] { "id	result	over	key	other	otherVerdict" }.Concat(r.Contradictions.Select(c => string.Join('	', c.Id, c.Result, c.Over, c.Key, c.Other, c.OtherVerdict))));
            var summary = new System.Text.Json.Nodes.JsonObject
            {
                ["dry"] = dry, ["at"] = Protocol.NowUtc(), ["version"] = VersionString, ["holds"] = r.Holds, ["withVerdict"] = r.WithVerdict, ["withRule"] = r.WithRule, ["candidates"] = r.Candidates, ["taken"] = r.Rows.Count,
                ["release"] = r.Release, ["ai"] = r.Ai, ["held"] = r.Held, ["noSample"] = r.NoSample, ["failed"] = r.Failed, ["otherFrameModel"] = r.OtherFrameModel,
                ["contradictions"] = r.Contradictions.Count, ["recordsWritten"] = r.RecordsWritten, ["verdictsSet"] = r.VerdictsSet, ["released"] = r.Released,
                ["minutes"] = Math.Round(sw.Elapsed.TotalMinutes, 2), ["reads"] = counting.Reads, ["writes"] = counting.Writes,
            };
            File.WriteAllText(Path.Combine(outDir, "summary.json"), summary.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"  output: {outDir} (results.tsv, uploads/<id>.json, contradictions.tsv, summary.json)");
        }
        if (dry) Console.WriteLine("dry run: nothing written");
        return r.Failed == 0 ? 0 : 1;
    }

    /// <summary>0.13.52: `ai release-below [T] [--dry-run] [--ids-out file] [--per-minute N]`: see <see cref="AiHold.ReleaseBelowAsync"/>. T defaults to the AI flag in force.</summary>
    public static async Task<int> AiReleaseBelowAsync(Args a)
    {
        var (cfg, store, paths, http) = Open(a); using var _h = http;
        double t = a.Positional.ElementAtOrDefault(1) is { } tv ? double.Parse(tv, System.Globalization.CultureInfo.InvariantCulture) : (cfg.PreCheck ?? new()).AiFlag;
        bool dry = a.Has("dry-run"); int perMin = a.Get("per-minute") is { } pm ? Math.Max(1, int.Parse(pm)) : 50;
        await JobQueue.RequireSnapshotAsync(store, paths, default);
        var processing = await JobQueue.OpenAsync(store, paths, "cli", false, default);
        var download = await JobQueue.OpenAsync(store, paths, "cli", true, default);
        Dictionary<string, double>? scores = null; string? model = a.Get("model");
        if (a.Get("scores") is { } sf)
        {
            if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("--scores needs --model <id> (the model the scores come from)");
            scores = new(StringComparer.Ordinal);
            foreach (var l in File.ReadAllLines(sf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))) { var p = l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries); scores[p[0]] = double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture); }
            Console.WriteLine($"{scores.Count} new score(s) of {model} from {sf}");
        }
        var r = await AiHold.ReleaseBelowAsync(processing, download, store, paths, t, cfg.NodeName ?? Environment.UserName, dry, TimeSpan.FromSeconds(60.0 / perMin), default, Console.WriteLine, scores, model);
        Console.WriteLine($"AI holds under {t.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}: {(dry ? "would release" : "released")} {r.Download} in the download queue and {r.Process} in the processing queue ({r.Ids.Count} upload(s), {r.Records} record(s) {(dry ? "to " : "")}{(scores != null ? "rescore" + (dry ? "" : "d") : "set" + " to flag false")}); kept: {r.KeptAtOrAbove} at or above it, {r.KeptVerdictAi} the owner marked ai, {r.KeptNoScore} without a score");
        if (a.Get("ids-out") is { } f) File.WriteAllLines(f, r.Ids);
        if (dry) Console.WriteLine("dry run: nothing written");
        return 0;
    }

    public static async Task<int> AiSetAsync(Args a)
    {
        var rest = a.Positional.Skip(1).ToList();
        if (rest.Count < (a.Get("ids") != null ? 1 : 2) || rest[^1] is not ("real" or "ai")) throw new ArgumentException("ai set <videoId>... | --ids=<file> real|ai [--reason R] [--by B] [--dry-run]");   // 0.13.116: --ids alone is enough (0.13.115 still asked for one id on the line)
        var verdict = rest[^1]; var ids = rest.Take(rest.Count - 1).ToList(); if (a.Get("video") is { } one) ids.Add(one);
        if (a.Get("ids") is { } idsFile) ids.AddRange(File.ReadAllLines(idsFile).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')));   // 0.13.115: many uploads, one id per line
        bool dry = a.Has("dry-run");
        var (cfg, store, paths, http) = Open(a); using var _h = http;
        await JobQueue.RequireSnapshotAsync(store, paths, default);
        var processing = await JobQueue.OpenAsync(store, paths, "cli", false, default);
        var download = await JobQueue.OpenAsync(store, paths, "cli", true, default);
        var by = a.Get("by") ?? cfg.NodeName ?? Environment.UserName;   // 0.13.115 --by: who decided (e.g. ai-review:sonnet), so a model's verdict is told apart from the owner's
        if (!dry && MediaTables.For(store) == null) Console.Error.WriteLine("ai set: no media table configured: the verdict goes to video.json and the aggregate only (config set-media-table-sas or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        foreach (var id in ids)
        {
            var r = await AiHold.SetVerdictAsync(processing, download, store, paths, id, verdict, a.Get("reason"), by, dry, default);
            Console.WriteLine($"{id}: {(dry ? "would be" : "is")} marked {verdict}{(r.Known ? "" : " (no video.json: nothing recorded)")}; released: {(r.Released.Count == 0 ? "none" : string.Join(", ", r.Released))}; held: {(r.Held.Count == 0 ? "none" : string.Join(", ", r.Held))}");
        }
        if (dry) Console.WriteLine("dry run: nothing written");
        return 0;
    }

    public static async Task<int> AiAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() != "test") throw new ArgumentException("ai test");
        var cfg = NodeConfig.Load();
        var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        Redact.Register(ai.Key);
        if (!ai.Configured) throw new InvalidOperationException("no AI endpoint: set ai.base-url and ai.text-model (config set, --ai-* flags or INDEXNODE_AI_* variables)");
        if (!AiConfig.ValidApi(ai.EffectiveApi)) throw new ArgumentException("ai.api must be chat, responses or auto");
        Console.WriteLine(ai.Describe());
        var client = new AiClient(NewHttp(), ai);
        Console.WriteLine($"text   ({ai.TextModel}): {Redact.Sas(await client.TextAsync(default))}");
        if (string.IsNullOrEmpty(ai.VisionModel)) Console.WriteLine("vision: skipped (no ai.vision-model)");
        else Console.WriteLine($"vision ({ai.VisionModel}): {Redact.Sas(await client.VisionAsync(default))}");
        return 0;
    }

    /// <summary>
    /// `download <url|id>... [--no-process] [--max-height 480] [--format F]`: a one-off download on this node (a yt-dlp node), no queue. The video is
    /// stored like a queued download and recorded as a finished download job (so it is known and tracked); its processing is queued unless --no-process.
    /// </summary>
    public static async Task<int> DownloadAsync(Args a)
    {
        var (cfg, store, paths, http) = Open(a); using var _h = http;
        if (a.Positional.Count == 0) throw new ArgumentException("download <url|id>... [--no-process] [--max-height 480] [--format F]");
        var jq = new JobQueue(store, paths, cfg.NodeId ?? "cli"); await jq.LoadAsync(default);
        var tools = new Tools(http, cfg); int maxHeight = a.Get("max-height") is { } h ? int.Parse(h) : 480; bool queue = !a.Has("no-process");
        using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        int failed = 0;
        foreach (var input in a.Positional)
        {
            var id = System.Text.RegularExpressions.Regex.IsMatch(input, @"^[A-Za-z0-9_-]{11}$") ? input : YtDlp.VideoId(input) ?? throw new ArgumentException($"not a video url or id: {input}");
            var job = JobDescriptor.NewDownload($"https://www.youtube.com/watch?v={id}", maxHeight, a.Get("format")); job.JobId = id; job.Source = "one-off";
            var ctx = new JobContext { Job = job, Stage = "download", BlobName = id, LeaseId = "", Worker = 0, Queue = jq, Store = store, Paths = paths, NodeId = cfg.NodeId ?? "", Token = cts.Token, ThreadShare = () => 1, Report = (s, p) => Console.WriteLine($"  {s} {p}") };
            try
            {
                await new DownloadStage(tools, store, new DownloadGate()) { QueueProcessing = queue }.RunAsync(ctx);   // 0.13.0: no pre-check here; it is the first step of the process claim
                job.FinishedAt = Protocol.NowUtc();
                // a one-off: known and tracked as a finished download; the stage's follow-ups (process) go to the queue in the same append
                job.Stage = "download";
                await jq.AppendLinesAsync([QLine.Add(id, "download", job, job.AddedAt, null, null, "done", force: true), .. ctx.FollowUps], cts.Token);
                Console.WriteLine($"{id}: downloaded{(queue ? ", processing queued" : " (processing not queued: `indexnode process --job " + id + "` runs it)")}");
            }
            catch (Exception e) when (e is not OperationCanceledException) { failed++; Console.Error.WriteLine($"{id}: {Redact.Sas(e.Message)}"); Console.Error.WriteLine(Redact.Trace(e)); }
        }
        return failed == 0 ? 0 : 1;
    }

    /// <summary>`unprocessed`: downloaded videos missing a step's output, with no processing job queued or running (e.g. `download --no-process`).</summary>
    public static async Task<int> UnprocessedAsync(Args a)
    {
        var (_, store, paths, http) = Open(a); using var _h = http; Console.OutputEncoding = System.Text.Encoding.UTF8;
        (string Step, string File)[] outputs = [("frames", "frames/manifest.json"), ("sscd", "sscd/manifest.json"), ("thumbs", "thumbs/manifest.json"), ("transcribe", "asr/" + Transcribe.ModelName + ".zh.json"), ("ocrsubs", "ocr/lines.json"), ("cast", "cast/clusters.json"), ("describe", "describe.json")];
        var uq = new JobQueue(store, paths, "cli"); await uq.LoadAsync(default);
        var ids = uq.Read(st => st.Subjects.Values.Where(s => s.Entries.TryGetValue("download", out var e) && e.State == "done").Select(s => s.Id).OrderBy(x => x, StringComparer.Ordinal).ToList());
        int n = 0;
        foreach (var id in ids)
        {
            var missing = new List<string>();
            foreach (var (step, file) in outputs) if (await store.GetTagsAsync(paths.Video(id, file), default) == null) missing.Add(step);
            if (missing.Count == 0) continue;
            bool queued = uq.Read(st => st.Get(id) is { } s && (s.ClaimBy != null || s.Entries.Values.Any(e => e.Stage is "process" or "describe" or "translate" && e.State == "pending")));
            if (queued) continue;
            var info = await store.GetAsync(paths.Video(id, "info.json"), default) is { } ib ? StoredJson.Parse(ib.Data, paths.Video(id, "info.json")) : null;
            var dl = await store.GetAsync(paths.Video(id, "downloaded.json"), default) is { } db ? StoredJson.Parse(db.Data, paths.Video(id, "downloaded.json")) : null;
            Console.WriteLine($"{id}  {(info?["duration"]?.GetValue<double>() is { } d ? $"{d / 60:F0} min" : "?"),7}  missing {string.Join(',', missing),-40}  {info?["title"]}");
            n++;
        }
        Console.WriteLine($"{n} unprocessed and unqueued of {ids.Count} downloaded (process one with: indexnode process --job <id>)");
        return 0;
    }

    /// <summary>0.13.140 `videos add <url>... [--priority N]`: the desktop twin of the phone's "Add videos only" (DownloadServiceClient.AddVideosAsync through this node's check server).</summary>
    public static async Task<int> VideosAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() != "add" || a.Positional.Count < 2) throw new ArgumentException("videos add <url>... [--priority N]");
        var cfg = NodeConfig.Load(); var ds = cfg.Downloader(); if (string.IsNullOrWhiteSpace(ds.CheckUrl)) throw new ArgumentException("no check server in this node's config (check.url)");
        int priority = PriorityTool.ParseOption(a.Get("priority"));
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        foreach (var u in a.Positional.Skip(1))
        {
            var r = await DownloadServiceClient.AddVideosAsync(new Tools(http, cfg), http, ds.CheckUrl!, ds.CheckToken, cfg.NodeName ?? Environment.MachineName, u, priority, default);
            Console.WriteLine($"{u}: {r["kind"]} {r["name"]}: {r["listed"]} listed, {r["added"]} added, {r["existed"]} already on the queue (priority {r["priority"]})");
        }
        return 0;
    }

    public static async Task<int> EnqueueAsync(Args a)
    {
        var (cfg, store, paths, http) = Open(a);
        int maxHeight = a.Get("max-height") is { } h ? int.Parse(h) : 480;
        if (a.Has("from")) throw new ArgumentException("enqueue --from watch-later is gone: Watch Later only seeds channels now, use: indexnode seeds watch-later");
        var format = a.Get("format"); int priority = PriorityTool.ParseOption(a.Get("priority"));
        if (a.Get("listing") is { } listing)
        {   // 0.13.140 (owner 2026-12-03: playlists listed elsewhere, their videos queued here, no sources): a listing file as yt-dlp printed it ("url<TAB>" + RefreshStage.ListPrint, one video a line). No yt-dlp call here.
            var entries = new List<RefreshStage.Entry>(); int bad = 0;
            foreach (var line in File.ReadAllLines(listing))
            {
                var cut = line.IndexOf('\t'); var u = cut < 0 ? line.Trim() : line[..cut].Trim();
                if (!u.StartsWith("http") || cut < 0 || RefreshStage.ParseLine(line[(cut + 1)..]) is not { } le) { if (line.Trim().Length > 0) bad++; continue; }
                entries.Add(le);
            }
            var jobs = ClassifyJobs.HandAdded(entries, priority, maxHeight, format);
            var lq = await JobQueue.OpenAsync(store, paths, "cli", true, default);
            int already = lq.Read(st => jobs.Count(j => st.Entry(j.JobId, "download") != null));
            Console.WriteLine($"{listing}: {jobs.Count} distinct video(s), {already} already on the download queue, {jobs.Count - already} new; {bad} line(s) not understood; priority {priority}");
            if (a.Has("dry-run")) { Console.WriteLine("dry run: nothing written"); return 0; }
            var made = await ClassifyJobs.CreateUnclassifiedBatchAsync(lq, jobs, default);
            Console.WriteLine($"{made.Count} added (unclassified, for the classifier), {jobs.Count - made.Count} already existed");
            return 0;
        }
        if (a.Positional.Count == 0) throw new ArgumentException("enqueue needs at least one url");
        var tools = new Tools(http, cfg);
        var eq = await JobQueue.OpenAsync(store, paths, "cli", true, default);   // 0.13.26: new downloads go to the full download queue
        int added = 0, existed = 0;
        var meta = new Dictionary<string, RefreshStage.Entry>();
        foreach (var input in a.Positional)
        {
            var urls = new List<string>();
            if (YtDlp.IsSingleVideoUrl(input)) urls.Add(input);
            else
            {
                Log.Info($"expanding {Redact.Sas(input)}");
                var r = await tools.RunYtDlpAsync(["--flat-playlist", "--no-warnings", "--print", "%(webpage_url,url)s\t" + RefreshStage.ListPrint, input], default);
                if (r.ExitCode != 0) throw new InvalidOperationException(YtDlp.LastErrorLine(r.Stderr));
                foreach (var line in r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var cut = line.IndexOf('\t'); var u = cut < 0 ? line : line[..cut];
                    if (!u.StartsWith("http")) continue;
                    urls.Add(u);
                    if (cut >= 0 && RefreshStage.ParseLine(line[(cut + 1)..]) is { } le) meta[u] = le;
                }
            }
            foreach (var url in urls.Distinct())
            {
                var job = JobDescriptor.NewDownload(url, maxHeight, format); job.Priority = priority; if (priority != 0) job.OwnPriority = priority;
                if (!meta.TryGetValue(url, out var m) && YtDlp.IsSingleVideoUrl(url))
                {   // a single video: one metadata call for the classifier (best effort: without it the AI is told the length is unknown)
                    try
                    {
                        var mr = await tools.RunYtDlpAsync(["--no-warnings", "--skip-download", "--print", RefreshStage.ListPrint, url], default);
                        if (mr.ExitCode == 0 && mr.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { } ml) m = RefreshStage.ParseLine(ml);
                    }
                    catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"enqueue: no metadata for {url}: {e.Message}"); }
                }
                if (m != null) { job.Title = m.Title; job.Duration = m.Duration; job.ChannelId = m.ChannelId; job.ChannelName = m.ChannelName; job.Availability = m.Availability; }
                var created = await ClassifyJobs.CreateUnclassifiedAsync(eq, job, default);
                if (created) added++; else existed++;
                Console.WriteLine($"{(created ? "added " : "exists")} {job.JobId} {url}");
            }
        }
        Console.WriteLine($"{added} added, {existed} already existed");
        return 0;
    }

    /// <summary>`availability start [--every 1d]`: creates the daily availability sweep (run by a node with --stages ...,availability; it needs yt-dlp).</summary>
    public static async Task<int> AvailabilityAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() != "start") throw new ArgumentException("availability start [--every 1d]");
        var (_, store, paths, http) = Open(a); using var _h = http;
        var aq = await JobQueue.OpenAsync(store, paths, "cli", true, default);
        var job = AvailabilityStage.NewSweep(a.Get("every") ?? "1d"); RefreshStage.ParseEvery(job.Every);
        bool made = false;
        await aq.AppendLinesAsync(st => { made = false; if (st.Entry(AvailabilityStage.SweepId, "availability") != null) return null; made = true; return [QLine.Add(AvailabilityStage.SweepId, "availability", job, job.AddedAt)]; }, default);
        Console.WriteLine(made ? $"availability sweep created (every {job.Every}); a yt-dlp node runs it with --stages ...,availability" : "the availability sweep already exists");
        return 0;
    }


    public static async Task<int> ControlAsync(Args a)
    {
        var (cfg, store, paths, _) = Open(a);
        var level = a.Positional.FirstOrDefault()?.ToLowerInvariant();
        if (a.Get("video-codec") is { } vcs)
        {   // 0.13.79: the codec downloads prefer
            var vc = await ControlWatcher.SetVideoCodecAsync(store, paths, vcs, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: downloads prefer video codec = {vc.Downloads?.VideoCodec ?? "default (yt-dlp order: AV1, VP9, H.264)"} (resolution first)");
            return 0;
        }
        if (a.Get("youtube-gap") is { } ygs)
        {   // 0.13.76: the per-exit pace of YouTube jobs
            var yc = await ControlWatcher.SetYoutubeGapAsync(store, paths, ygs, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: YouTube gap per node = {(yc.Downloads?.YoutubeGapSeconds is > 0 ? yc.Downloads.YoutubeGapSeconds + " s (+-20%)" : "none")}");
            return 0;
        }
        if (a.Get("max-per-ip") is { } mpi)
        {
            var mc = await ControlWatcher.SetMaxPerIpAsync(store, paths, mpi, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: downloads per IP = {(mc.Downloads?.MaxPerIp is > 0 ? mc.Downloads.MaxPerIp.ToString() : "no cap")}");
            if (level == null) return 0;
        }
        if (level == "storage")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control storage stop|run");
            var sc = await ControlWatcher.SetStorageAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: storage = {(sc.StorageStopped ? "stop (no node claims; running steps finish)" : "run")}");
            return 0;
        }
        if (level == "storage-limit")
        {   // 0.13.155: live store-op limits (control.json storageLimits, or nodes.<node>.storageLimits with --node)
            var key = a.Positional.ElementAtOrDefault(1); var v = a.Positional.ElementAtOrDefault(2);
            if (key == null || v == null) throw new ArgumentException("control storage-limit <max-per-min|max-per-min-per-lane|warn-per-min|max-per-step|max-failures-per-min|step.<stage>> <n>|off [--node <id|name|prefix*>]");
            var node = a.Get("node");
            var sc = await ControlWatcher.SetStorageLimitAsync(store, paths, key, v, node, cfg.NodeName ?? Environment.UserName, default);
            var shown = node == null ? sc.StorageLimits : sc.Nodes != null && sc.Nodes.TryGetValue(node, out var nl) ? nl.StorageLimits : null;
            Console.WriteLine($"control: storage limits for {(node == null ? "every node" : "node " + node)} = {(shown == null ? "none (each node's config)" : System.Text.Json.JsonSerializer.Serialize(shown, Protocol.Json))}; running nodes apply it at their next queue read");
            return 0;
        }
        if (level == "region")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control region <name like westus2>|off");
            var rc = await ControlWatcher.SetRegionAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: region = {rc.Region ?? "off (no region rule)"} (region-only stages: {string.Join(",", RegionGate.OnlyStages)})");
            return 0;
        }
        if (level == "ai-dramas")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control ai-dramas on|off");
            var ac = await ControlWatcher.SetAiDramasAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: aiDramas = {(ac.AiDramasOn ? "on (AI-held dramas are claimable and resume from frames)" : "off (AI-held dramas stay pending)")}");
            return 0;
        }
        if (level == "version")
        {   // 0.13.32: indexnode control version <step> <n>|off
            var vs = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control version <cast|actors> <n>|off"); var vn = a.Positional.ElementAtOrDefault(2) ?? throw new ArgumentException("control version <cast|actors> <n>|off");
            var vc = await ControlWatcher.SetVersionAsync(store, paths, vs, vn, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: versions = {(vc.Versions == null ? "none" : string.Join(", ", vc.Versions.Select(kv => kv.Key + " >= v" + kv.Value)))} (a done step below it is ready again in its repair mode; try 'indexnode queue whatif --stage {vs}' first)");
            return 0;
        }
        if (level == "classify")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control classify on|off");
            var cc = await ControlWatcher.SetClassifyAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: classify = {(cc.ClassifyOn ? "on (classify is seeded and claimed)" : "off (classify is paused: not seeded, not claimed)")}");
            return 0;
        }
        if (level == "media-table-read")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control media-table-read on|off");
            var mc = await ControlWatcher.SetMediaTableReadAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: media-table-read = {(mc.MediaTableReadOn ? "on (readers use the media table)" : "off (readers use video.json and the aggregate, as in 0.13.36)")}");
            return 0;
        }
        if (level == "download-source")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control download-source walk|queue");
            var wc = await ControlWatcher.SetDownloadSourceAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: download-source = {(wc.WalkOn ? "walk (the download service hands work out in the order of the source walk: `sources rows --walk` shows it)" : "queue (by the priority on each upload, as before 0.13.128)")}");
            return 0;
        }
        if (level == "dynamic-refresh")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control dynamic-refresh on|off");
            var dc = await ControlWatcher.SetDynamicRefreshAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: dynamicRefresh = {(dc.DynamicRefreshOn ? "on (sources with a dynamic schedule are refreshed)" : "off (no refresh is seeded for a dynamic-schedule source; explicit schedules, manual refreshes and first listings still run)")}");
            return 0;
        }
        if (level == "node-version")
        {   // 0.13.169: the version nodes started with --restart-for-version must at least run
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control node-version <version like 0.13.169>|off");
            var nc = await ControlWatcher.SetNodeVersionAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: nodeVersion = {nc.NodeVersion ?? "off"} ({(nc.NodeVersion == null ? "no node leaves for a version" : "a node started with --restart-for-version on an older build finishes its jobs and exits with code " + ControlFile.ExitRestartForVersion)})");
            return 0;
        }
        if (level == "gpu-hold")
        {
            var v = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("control gpu-hold <duration like 30m>|off");
            var gc = await ControlWatcher.SetGpuHoldAsync(store, paths, v, cfg.NodeName ?? Environment.UserName, default);
            Console.WriteLine($"control: gpu hold = {gc.Gpu?.Hold ?? "off"} (CPU nodes {(gc.Gpu?.Hold == null ? "claim sscd/clip/cast at once and no gpu-ready markers are written" : "wait that long for a GPU node before taking sscd/clip/cast; markers are written")}; a node's --gpu-fallback overrides this)");
            return 0;
        }
        if (level is not ("run" or "drain" or "stop")) throw new ArgumentException("control needs run, drain, stop, gpu-hold, ai-dramas or --max-per-ip N|off");
        var stage = a.Get("stage");
        if (stage != null && !Protocol.Stages.Contains(stage = Protocol.CanonicalStage(stage))) throw new ArgumentException("--stage must be download, process, comments or refresh (watch is the old name)");
        var c = await ControlWatcher.WriteAsync(store, paths, level, stage, a.Get("message"), cfg.NodeName ?? Environment.UserName, default);
        Console.WriteLine($"control: mode={c.Mode} download={c.Effective("download")} process={c.Effective("process")}{(c.Message != null ? " message=" + c.Message : "")}");
        return 0;
    }

    public static async Task<int> RepackAsync(Args a)
    {
        var (cfg, store, paths, _) = Open(a);
        var only = a.Get("videos")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Concat(a.Positional.Skip(1)).ToList();
        using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        return await Repack.RunAsync(store, paths, cfg.NodeId ?? "repack", only is { Count: > 0 } ? only : null, a.Has("dry"), a.Has("delete-loose"), int.TryParse(a.Get("parallel"), out var par) ? par : Environment.ProcessorCount, Console.WriteLine, cts.Token);
    }

internal const int StatusMaxPerMin = 2000;
    internal static void StatusLimits(StorageLimits l) { if (l.MaxPerMin < StatusMaxPerMin) { l.MaxPerMin = StatusMaxPerMin; l.WarnPerMin = StatusMaxPerMin * 3 / 4; } }
    public static async Task<int> StatusAsync(Args a)
    {
        var (cfg, store, paths, _) = Open(a);
        var now = DateTimeOffset.UtcNow;
        // 0.13.201: status reads every node's record (about 200 on the live store), then the queue and the Describe block; the default 200 a minute (a one-lane node's) opened its breaker before the block. A one-off read-only command: its own limit is 2,000 a minute unless --max-per-min says otherwise.
        if (!a.Has("max-per-min")) StatusLimits(StoreMeter.Current.Limits);
        if (a.Has("json")) { Console.WriteLine(StatusSnapshot.Serialize(await StatusSnapshot.BuildAsync(store, paths, now, default))); return 0; }
        Console.WriteLine($"prefix {paths.Prefix}   this node: {cfg.NodeId ?? "(none yet)"}  threads={cfg.EffectiveThreads}");
        Console.WriteLine((string.IsNullOrWhiteSpace(cfg.TableUrl) ? StatusLines.MediaTable(cfg.MediaTableSas, now) : "media table: dh-table Worker " + new Uri(cfg.TableUrl).Host));

        var layout = await Repack.CountAsync(Repack.Raw(store), paths, default);
        Console.WriteLine($"\nLayout: {layout.Repacked} repacked, {layout.Loose} loose, {layout.Mixed} mixed (0.10.0 nodes refuse loose and mixed dramas until `indexnode repack --delete-loose` has run){(layout.Loose + layout.Mixed > 0 ? "\n  " + string.Join(" ", layout.LooseIds.Concat(layout.MixedIds).Take(20)) : "")}");
        Console.WriteLine("\nNodes");
        var nodeBlobs = await store.ListAsync(paths.NodesDir, false, false, default);
        var nodes = new List<NodeInfo>();
        foreach (var b in nodeBlobs.Where(b => a.Get("node") is not { } only || b.Name.Contains(only, StringComparison.OrdinalIgnoreCase)))
            if ((await store.GetAsync(b.Name, default)) is { } c && NodeInfo.Parse(c.Data) is { } n) nodes.Add(n);
        if (nodes.Count == 0) Console.WriteLine("  (none)");
        foreach (var n in nodes.OrderBy(n => n.NodeId))
        {
            Console.WriteLine($"  {n.NodeId,-24} {n.Kind,-8} stages={string.Join('+', n.Stages)} lanes={n.Workers} threads={n.Threads} state={n.EffectiveState(now)} control={n.Control} lastSeen={n.LastSeen}{(n.Ops != null ? "  storage ops: " + n.Ops + (n.Ops.Failed > 0 ? $", {n.Ops.Failed} failed" : "") + (n.Ops.Raced > 0 ? $", {n.Ops.Raced} raced" : "") + (n.Ops.Retried > 0 ? $", {n.Ops.Retried} retried" : "") + (n.Ops.StepHalt is { } sh0 ? $", {sh0}" : "") + ((n.Ops.RateTripped || (n.Ops.Tripped && n.Ops.StepHalt == null)) ? ", BREAKER OPEN" : "") + (!a.Has("ops") && n.Ops.TopSites is { Count: > 0 } ts0 ? "; top: " + string.Join("; ", ts0.Take(5)) : "") : "")}");
            if ((a.Has("verbose") || a.Get("node") != null) && n.Counters is { } xc) foreach (var line in StatusLines.Counters(xc)) Console.WriteLine("      " + line);
            if (a.Has("ops") && n.Ops?.TopSites is { } ts) { foreach (var s in ts) Console.WriteLine("      ops  " + s); }
            foreach (var r in n.Running)
                Console.WriteLine($"      lane {r.Worker}: {r.Stage}/{r.JobId} {r.Step} {r.Progress}");
        }

        bool fullDownload = a.Has("download") && !(await JobQueue.ResolveAsync(store, paths, default)).IsLegacyLayout;   // 0.13.26: status --download counts the FULL download queue (a host one-off: it reads the whole of it)
        var queue = await JobQueue.OpenAsync(store, paths, "status", fullDownload, default);
        if (fullDownload) Console.WriteLine($"\nFULL DOWNLOAD queue ({queue.Paths.QueueDir}): every sample / download / refresh / classify entry; processing and the work queue are not counted here");
        Console.WriteLine($"\nQueue (segment {queue.Segment}, {queue.Blocks} appends, {queue.Offset} bytes read)");
        var subjects = queue.Read(st => st.Subjects.Values.SelectMany(s => s.Entries.Values.Select(e => (Subject: s, Entry: e))).ToList());
        foreach (var stage in Protocol.Stages)
        {
            var inStage = subjects.Where(x => x.Entry.Stage == stage).ToList();
            var counts = (stage == "download" ? new[] { Tags.Unclassified, "pending", "done", Tags.Duplicate, "failed" } : new[] { "pending", "done", "failed" }).Select(s => $"{s}={inStage.Count(x => x.Entry.State == s && !(s == "failed" && Unavailable.ReasonOf(x.Entry.LastError) != null))}");   // 0.13.156: failed excludes the uploads that are no longer available
            int prio = inStage.Count(x => x.Entry.State == "pending" && x.Entry.Priority != 0);
            Console.WriteLine($"  {stage,-9} {string.Join("  ", counts)}  claimed={inStage.Count(x => x.Subject.ClaimBy != null && x.Subject.ClaimStages?.Contains(stage) == true)}{(prio > 0 ? $"  pending with priority={prio}" : "")}");
        }
        {   // 0.13.156: no longer available, as its own line (one count; the reason is an annotation on the rows only)
            var gone = queue.Read(st => st.Subjects.Values.Count(x => !x.Entries.Values.Any(e => e.State is "done" or "duplicate") && Unavailable.QueueReason(x) != null));
            Console.WriteLine($"  no longer available  {gone}  (not counted as failed; sources view <id> shows them per source)");
        }
        if (!queue.Paths.IsLegacyLayout && !fullDownload)
        {   // 0.13.26: the split layout: this is the PROCESSING queue; the downloaders' work queue is small and shown too; the full download queue belongs to `indexnode serve --download-service` and is never read here
            var wq = new JobQueue(store, paths.DownloadWork, "status"); await wq.LoadAsync(default);
            var wc = wq.Read(st => st.Subjects.Values.SelectMany(x => x.Entries.Values).GroupBy(e => e.Stage + ":" + e.State).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}={g.Count()}").ToList());
            Console.WriteLine($"\nQueue split: the numbers above are the processing queue ({queue.Paths.QueueDir}).\nDownload work queue ({wq.Paths.QueueDir}): {(wc.Count == 0 ? "empty" : string.Join("  ", wc))}\n  (the full download queue is the download service's; see its log)");
        }
        var (cDay, cDone, cRejected) = ClassifyCommand.Today(queue, now);
        Console.WriteLine($"  classify  unclassified={subjects.Count(x => x.Entry.Stage == "download" && x.Entry.State == Tags.Unclassified)}  classified today={cDone}  rejected today={cRejected}  (UTC {cDay}; review: indexnode classify list --rejected)");
        Console.WriteLine();   // 0.13.200: the Describe block (the nodes' progress records, else the queue's describe entries)
        foreach (var dl in DescribeProgress.Lines(await DescribeProgress.BuildAsync(store, paths, nodes, queue, now, default), now)) Console.WriteLine(dl);
        var claimed = queue.Read(st => st.Subjects.Values.Where(s => s.ClaimBy != null).ToList());
        if (claimed.Count > 0)
        {
            Console.WriteLine("\nClaimed subjects");
            foreach (var s in claimed.OrderBy(s => s.Id, StringComparer.Ordinal))
                Console.WriteLine($"  {string.Join('+', s.ClaimStages ?? [])}/{s.Id}  node={s.ClaimBy} epoch={s.Epoch} since={s.ClaimAt}");
        }

        {   // 0.13.32: per versioned step, how many uploads are at each version (a finished process entry: its recorded step version, v1 when none)
            var vers = queue.Read(st => st.Subjects.Values.Where(s => s.Entries.GetValueOrDefault("process") is { State: "done" }).ToList());
            var ctl0 = ControlFile.Parse((await store.GetAsync(paths.Control, default))?.Data);
            foreach (var step in StepVersions.Steps) { var g = vers.GroupBy(s => s.VerOf(step)).OrderBy(x => x.Key).Select(x => $"v{x.Key}={x.Count()}"); Console.WriteLine($"Step version {step}: {string.Join("  ", g)}  (required: {(ctl0.RequiredVersion(step) is > 0 and var rq ? "v" + rq : "none")})"); }
            var acts = queue.Read(st => st.Subjects.Values.Select(s => s.Entries.GetValueOrDefault("actors")).Where(e => e is { State: "done" }).ToList());
            Console.WriteLine($"Stage version actors: {string.Join("  ", acts.GroupBy(e => e!.Ver ?? 1).OrderBy(x => x.Key).Select(x => $"v{x.Key}={x.Count()}"))}  (required: {(ctl0.RequiredVersion("actors") is > 0 and var ra ? "v" + ra : "none")})");
        }
        var ctl = ControlFile.Parse((await store.GetAsync(paths.Control, default))?.Data);
        Console.WriteLine($"\nAI dramas: {(ctl.AiDramasOn ? "on" : "off")}  held (pre-check flagged AI): {queue.Read(st => st.Subjects.Values.Count(s => s.Entries.Values.Any(e => e.Hold == "ai" && !e.Final)))}");
        Console.WriteLine($"Classify: {(ctl.ClassifyOn ? "on" : "off (paused)")}");
        Console.WriteLine($"Dynamic refresh: {(ctl.DynamicRefreshOn ? "on" : "off (dynamic-schedule sources are not refreshed)")}");
        Console.WriteLine($"Download source: {(ctl.WalkOn ? "walk (by source)" : "queue (by the priority on each upload)")}");
        Console.WriteLine($"\nControl: mode={ctl.Mode} download={ctl.Effective("download")} process={ctl.Effective("process")}  changed {ctl.ChangedAt} by {ctl.ChangedBy}{(ctl.Message != null ? "  \"" + ctl.Message + "\"" : "")}");
        return 0;
    }

    /// <summary>The user-only config file as stored (without the SAS that an environment variable may supply).</summary>
    private static NodeConfig LoadFileConfig() =>
        File.Exists(NodeConfig.ConfigPath()) ? JsonSerializer.Deserialize<NodeConfig>(File.ReadAllText(NodeConfig.ConfigPath()), NodeConfig.Json) ?? new() : new();

    /// <summary>A JSON array, or a single program path.</summary>
    public static string[] ParseCommand(string val) =>
        val.TrimStart().StartsWith('[') ? JsonSerializer.Deserialize<string[]>(val) ?? throw new ArgumentException("bad command") : [val];

    public static async Task<int> SearchAsync(Args a)
    {
        var text = string.Join(' ', a.Positional);
        var job = a.Get("job") ?? throw new ArgumentException("search \"<text>\" --job <id> [--top 8]");
        if (text.Length == 0) throw new ArgumentException("search needs a text");
        int top = a.Get("top") is { } tp ? int.Parse(tp) : 8;
        var (cfg, store, paths, http) = Open(a);
        var sj = new StoreJob(store, paths, job);
        var cv = await ClipSegmentReader.ReadVectorsAsync(sj, default) ?? throw new InvalidOperationException($"{job} has no clip vectors for {Clip.ModelId} yet (run the clip step)");
        var times = cv.Frames.Select(f => (double)f.T).ToList();
        var rows = Clip.FromF16Bytes(cv.F16);
        var (textModel, tokPath) = await ClipTextEncoder.EnsureLocalAsync(store, ClipTextEncoder.TestModelPrefix, default);
        var tok = Clip.LoadTokenizer(tokPath);
        var q = Clip.EmbedText(textModel, tok, text);
        foreach (var h in Clip.Search(rows, times, q, top))
            Console.WriteLine($"{Clip.Stamp(h.T)}  {h.Score:F3}  (shot of {h.ShotFrames} frame(s))");
        return 0;
    }

    public static async Task<int> SeedsAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() != "watch-later") throw new ArgumentException("seeds watch-later");
        var (cfg, store, paths, http) = Open(a);
        var r = await WatchLater.RunAsync(cfg.Browser ?? new BrowserConfig(), http, new Tools(http, cfg), store, paths, default);
        if (r.State == SourceState.SignedOut) { Console.Error.WriteLine(WatchLater.SignedOutMessage); return 3; }
        Console.WriteLine($"Watch Later: {r.Videos} video(s) from {r.Channels} channel(s) written to {paths.Seed("")}  (nothing enqueued)");
        return 0;
    }

    public static async Task<int> ToolsAsync(Args a)
    {
        var sub = a.Positional.FirstOrDefault();
        var cfg = NodeConfig.Load();
        if (sub == "status")
        {
            foreach (var l in new Tools(NewHttp(), cfg).Status()) Console.WriteLine(l);
            foreach (var l in Models.Status()) Console.WriteLine(l);
            return 0;
        }
        if (sub != "install") throw new ArgumentException("tools status | tools install [--all] [--ffmpeg] [--ytdlp] [--ytdlp-zipapp] [--models [serve]]");
        var http = NewHttp();
        var tools = new Tools(http, cfg);
        bool all = a.Has("all");
        bool any = all || a.Has("ffmpeg") || a.Has("ytdlp") || a.Has("ytdlp-zipapp") || a.Has("models");
        if (all || a.Has("ytdlp"))
        {
            var yd = await tools.InstallYtDlpPinnedAsync(default);
            Console.WriteLine($"yt-dlp {Tools.YtDlpVersion} ready: {yd}");
        }
        if (a.Has("ytdlp-zipapp"))
        {
            var file = LoadFileConfig();
            var cmd = await tools.InstallYtDlpZipappAsync(default);
            file.Ytdlp = new YtDlpConfig { Command = cmd, JsRuntime = file.Ytdlp?.JsRuntime };
            file.Save();
            Console.WriteLine("yt-dlp zipapp installed; ytdlp.command = " + JsonSerializer.Serialize(cmd));
        }
        if (all || a.Has("ffmpeg") || !any)
        {
            await tools.InstallFfmpegPinnedAsync(default);
            Console.WriteLine($"ffmpeg {Tools.FfmpegVersion} installed in {NodeConfig.ToolsDir()}");
        }
        if (all || a.Has("models"))
        {
            var which = a.Get("models");   // --models (default pipeline, no SigLIP), --models serve (only what serve loads), --all (everything, SigLIP too)
            var set = all ? Models.All : which == "serve" ? Models.Serve : which is null or "true" or "default" ? Models.Default : throw new ArgumentException("--models takes no value (the default pipeline, without SigLIP) or 'serve'; --all installs every model");
            foreach (var m in set) { await Models.EnsureAsync(m, http, default); Console.WriteLine($"model {m.Id} ready"); }
        }
        return 0;
    }

    /// <summary>`indexnode gpu markers [--dry]`: writes the marker of every pending sscd/clip/cast job whose frames are done and that has none (videos framed before 0.6.0), so the GPU container starts for them.</summary>
    public static async Task<int> BrowserAsync(Args a)
    {
        var cfg = (LoadFileConfig().Browser ?? new BrowserConfig());
        var sub = a.Positional.FirstOrDefault();
        if (sub == "login")
        {
            BrowserLauncher.Start(cfg, false, "https://accounts.google.com", "https://www.youtube.com");
            Console.WriteLine("Sign in to Google/YouTube in the Brave window that opened (or turn on Brave Sync), then close it or leave it open.");
            return 0;
        }
        if (sub == "status")
        {
            var http = NewHttp();
            bool running = await CdpBrowser.TryGetEndpointAsync(http, cfg.ResolvePort(), default) != null;
            Console.WriteLine($"browser running with port {cfg.ResolvePort()}: {(running ? "yes" : "no")}");
            bool signedIn;
            try
            {
                await using var b = await CdpBrowser.OpenAsync(cfg, http, default);
                var page = await b.NewPageAsync(default);
                try { signedIn = await WatchLater.IsSignedInAsync(page, default); } finally { await page.CloseAsync(); }
            }
            catch (Exception e) { Console.Error.WriteLine("could not check YouTube: " + e.Message); signedIn = false; }
            Console.WriteLine($"YouTube signed in: {(signedIn ? "yes" : "no")}");
            return 0;
        }
        throw new ArgumentException("browser login | browser status");
    }

    /// <summary>The pre-check analyzer of this node: the search index is cached under the config folder (search-cache/), re-checked at most every precheck.IndexRecheckMinutes.</summary>
    public static IPreCheckAnalyzer MakePreCheck(Tools tools, NodeConfig cfg, HttpClient http, IStore store, Paths paths, Func<DateTimeOffset?, IReadOnlyList<string>>? fresh = null) =>
        new PreCheckAnalyzer(tools, cfg, http, store, paths, new SearchIndexCache(Path.Combine(NodeConfig.ConfigDir(), "search-cache"), TimeSpan.FromMinutes((cfg.PreCheck ?? new()).IndexRecheckMinutes))) { FreshUploads = fresh };

    /// <summary>
    /// 0.13.54 (owner, 2026-11-24: "it shouldn't be fetching frame files"; "I'm not sure we need to optimize for concurrently downloading duplicates that have not already been added to the index"):
    /// the pre-check a node runs at the start of processing compares with the PUBLISHED index only. Until 0.13.53 it also merged the uploads processed since the last build, which made a box fetch
    /// their vector files (index/search/frames/&lt;id&gt;.bin, about 7 MB each) and tipped it over the per-minute store limit. The group step is different and keeps its scan of fresh uploads (it needs them for the index).
    /// </summary>
    public static IPreCheckAnalyzer MakeNodePreCheck(Tools tools, NodeConfig cfg, HttpClient http, IStore store, Paths paths) => MakePreCheck(tools, cfg, http, store, paths, null);

    static PreCheckSettings NoPre(Args a, PreCheckSettings? s) { s ??= new(); if (a.Has("no-precheck")) s.Enabled = false; return s; }

    public static int Config(Args a)
    {
        var sub = a.Positional.FirstOrDefault();
        var file = File.Exists(NodeConfig.ConfigPath()) ? JsonSerializer.Deserialize<NodeConfig>(File.ReadAllText(NodeConfig.ConfigPath()), NodeConfig.Json) ?? new() : new();
        if (sub == "set-sas")
        {
            var url = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("config set-sas needs the SAS URL");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !u.Query.Contains("sig=")) throw new ArgumentException("that does not look like a container SAS URL (https://<account>.blob.core.windows.net/<container>?...&sig=...)");
            file.Sas = url;
            file.Save();
            Console.WriteLine($"SAS stored in {NodeConfig.ConfigPath()} (permissions: {RestStore.Permissions(url) ?? "unknown"})");
            return 0;
        }
        if (sub == "set-media-table-sas")
        {
            var url = a.Positional.ElementAtOrDefault(1) ?? throw new ArgumentException("config set-media-table-sas needs the table SAS URL");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !u.Query.Contains("sig=") || !u.Host.Contains(".table.")) throw new ArgumentException("that does not look like a table SAS URL (https://<account>.table.core.windows.net/media?...&sig=...)");
            file.MediaTableSas = url; file.Save();
            Console.WriteLine($"table SAS stored in {NodeConfig.ConfigPath()} (expires {RestMediaTable.Expiry(url)?.ToString("u") ?? "unknown"})");
            return 0;
        }
        if (sub == "set")
        {
            var key = a.Positional.ElementAtOrDefault(1)?.ToLowerInvariant();
            var val = a.Positional.ElementAtOrDefault(2) ?? throw new ArgumentException("config set <key> <value>");
            switch (key)
            {
                case "budget": file.Budget = int.Parse(val); file.BudgetSetAt = Protocol.NowUtc(); break;
                case "sample-budget": file.SampleBudget = val.Equals("off", StringComparison.OrdinalIgnoreCase) || val.Equals("unlimited", StringComparison.OrdinalIgnoreCase) ? null : int.Parse(val); file.BudgetSetAt = Protocol.NowUtc(); break;
                case "schedule": CronExpr.Parse(val); file.Schedule = val; break;
                case "window": RefreshStage.ParseEvery(val); file.Window = val; break;
                case "ai.base-url": (file.Ai ??= new()).BaseUrl = val; break;
                case "ai.key": (file.Ai ??= new()).Key = val; break;
                case "ai.text-model": (file.Ai ??= new()).TextModel = val; break;
                case "ai.vision-model": (file.Ai ??= new()).VisionModel = val; break;
                case "ai.api": if (!AiConfig.ValidApi(val.ToLowerInvariant())) throw new ArgumentException("ai.api: chat, responses or auto"); (file.Ai ??= new()).Api = val.ToLowerInvariant(); break;
                case "jobs": file.Jobs = NodeConfig.ParseJobs(val); break;
                case "threads": file.Threads = int.Parse(val); break;
                case "max-heavy": file.MaxHeavy = int.Parse(val); break;
                case "workers": file.Workers = int.Parse(val); break;
                case "worker-threads": file.WorkerThreads = int.Parse(val); break;
                case "device": file.Device = OrtOptions.ParseDevice(val); break;
                case "cast.model": CastLogic.ModelFor(val); file.CastModel = val.ToLowerInvariant(); break;
                case "frames.crf": file.FrameCrf = int.Parse(val); break;

                case "prune.grid": file.PruneGrid = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;

                case "prune.sscd": file.PruneSscd = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;

                case "prune.lookback": file.PruneLookback = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;

                case "storage.region": file.StorageRegion = val.Trim(); break;
                case "serve.token": (file.Serve ??= new()).Token = val.Trim(); break;
                case "check.url": (file.Check ??= new()).Url = val.Trim().Length == 0 || val.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : val.Trim().TrimEnd('/'); break;
                case "download.work-max": { var n = int.Parse(val); if (n < 2) throw new ArgumentException("download.work-max must be 2 or more"); (file.Download ??= new()).WorkMax = n; break; }
                case "download.service-seconds": { var n = int.Parse(val); if (n < 5) throw new ArgumentException("download.service-seconds must be 5 or more"); (file.Download ??= new()).ServiceSeconds = n; break; }
                case "check.token": (file.Check ??= new()).Token = val.Trim(); break;
                case "check.timeout-seconds": { var n = int.Parse(val); if (n < 1) throw new ArgumentException("check.timeout-seconds must be 1 or more"); (file.Check ??= new()).TimeoutSeconds = n; break; }
                case "storage.warn-per-min": { var n = int.Parse(val); if (n < 1) throw new ArgumentException("storage.warn-per-min must be 1 or more"); (file.StorageBreaker ??= new()).WarnPerMin = n; break; }
                case "storage.max-per-min-per-lane": { var n = int.Parse(val); if (n < 1) throw new ArgumentException("storage.max-per-min-per-lane must be 1 or more"); (file.StorageBreaker ??= new()).MaxPerMinPerLane = n; break; }
                case "storage.max-per-min": { var n = int.Parse(val); if (n < 1) throw new ArgumentException("storage.max-per-min must be 1 or more"); (file.StorageBreaker ??= new()).MaxPerMin = n; break; }
                case var sk when sk.StartsWith("storage.step.", StringComparison.Ordinal): { var n = int.Parse(val); if (n < 1) throw new ArgumentException($"{sk} must be 1 or more"); (file.StorageBreaker ??= new()).StepLimits[sk["storage.step.".Length..]] = n; break; }   // 0.13.138: one stage's own step limit (e.g. storage.step.group 400), without a release
                case "storage.max-per-step": { var n = int.Parse(val); if (n < 1) throw new ArgumentException("storage.max-per-step must be 1 or more"); (file.StorageBreaker ??= new()).MaxPerStep = n; break; }
                case "storage.max-failures-per-min": { var n = int.Parse(val); if (n < 1) throw new ArgumentException("storage.max-failures-per-min must be 1 or more"); (file.StorageBreaker ??= new()).MaxFailuresPerMin = n; break; }
                case "storage.cooldown": { var d = RefreshStage.ParseEvery(val); if (d <= TimeSpan.Zero) throw new ArgumentException("storage.cooldown must be a positive duration like 5m"); (file.StorageBreaker ??= new()).Cooldown = d; break; }
                case "model-url": file.ModelUrl = val; break;
                case "model-path": file.ModelPath = val; break;
                case "actors.index-min-uploads": { var n = int.Parse(val); if (n < 1) throw new ArgumentException("actors.index-min-uploads must be 1 or more"); (file.Actors ??= new()).IndexMinUploads = n; break; }
                case "actors.index-max-wait-minutes": { var n = int.Parse(val); if (n < 0) throw new ArgumentException("actors.index-max-wait-minutes must be 0 or more"); (file.Actors ??= new()).IndexMaxWaitMinutes = n; break; }
                case "search.keep-versions": case "search.keepversions": { var kv = int.Parse(val); if (kv < 0) throw new ArgumentException("search.keep-versions must be 0 or more"); (file.Search ??= new()).KeepVersions = kv; break; }
                case "index.local-cache-gb": { var gb = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); if (gb < 0) throw new ArgumentException("index.local-cache-gb must be 0 or more"); (file.Search ??= new()).LocalCacheGb = gb; break; }
                case "disk.frame-codes-gb": { var gb = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); if (gb < 0) throw new ArgumentException("disk.frame-codes-gb must be 0 (no cap) or more"); (file.Disk ??= new()).FrameCodesGb = gb; break; }
                case "disk.search-cache-gb": { var gb = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); if (gb < 0) throw new ArgumentException("disk.search-cache-gb must be 0 (no cap) or more"); (file.Disk ??= new()).SearchCacheGb = gb; break; }
                case "disk.work-gb": { var gb = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); if (gb < 0) throw new ArgumentException("disk.work-gb must be 0 (no cap) or more"); (file.Disk ??= new()).WorkGb = gb; break; }
                  case "disk.temp-gb": { var gb = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); if (gb < 0) throw new ArgumentException("disk.temp-gb must be 0 (no cap) or more"); (file.Disk ??= new()).TempGb = gb; break; }
                case "scan.mode": { var m = val.Trim().ToLowerInvariant(); if (m is not ("fast" or "exact")) throw new ArgumentException("scan.mode must be fast or exact"); (file.Search ??= new()).ScanMode = m; break; }
                case "scan.rerank": { var rr = int.Parse(val); if (rr < 1) throw new ArgumentException("scan.rerank must be 1 or more"); (file.Search ??= new()).ScanRerank = rr; break; }
                case "retain.enabled": (file.PreCheck ??= new()).RetainEnabled = bool.Parse(val); break;
                case "retain.t": (file.PreCheck ??= new()).RetainT = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "retain.f": (file.PreCheck ??= new()).RetainF = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.enabled": (file.PreCheck ??= new()).Enabled = bool.Parse(val); break;
                case "precheck.tau": (file.PreCheck ??= new()).Tau = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.skip-share": (file.PreCheck ??= new()).SkipShare = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.partial-share": (file.PreCheck ??= new()).PartialShare = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.duration-percent": (file.PreCheck ??= new()).DurationPercent = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.duration-slack-percent": (file.PreCheck ??= new()).DurationSlackPercent = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.duration-slack-seconds": (file.PreCheck ??= new()).DurationSlackSeconds = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.duration-min": (file.PreCheck ??= new()).DurationMinSeconds = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.vote-uploads": { var vu = int.Parse(val); if (vu < 0) throw new ArgumentException("precheck.vote-uploads must be 0 (read every upload with a top row) or more"); (file.PreCheck ??= new()).VoteUploads = vu; break; }
                case "precheck.top-centers": (file.PreCheck ??= new()).TopCenters = int.Parse(val); break;
                case "precheck.window-seconds": (file.PreCheck ??= new()).WindowSeconds = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.language-seconds": (file.PreCheck ??= new()).LanguageSeconds = PreCheckSettings.ParseLanguageSeconds(val); break;
                case "precheck.language-min-seconds": (file.PreCheck ??= new()).LanguageMinSeconds = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.frames": (file.PreCheck ??= new()).Frames = PreCheckSettings.ParseFrames(val); break;
                case "precheck.video-height": (file.PreCheck ??= new()).VideoHeight = int.Parse(val); break;
                case "precheck.audio-format": (file.PreCheck ??= new()).AudioFormat = val.Trim(); break;
                case "precheck.window-positions": (file.PreCheck ??= new()).WindowPositions = val.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray(); break;
                case "precheck.order-tolerance-seconds": (file.PreCheck ??= new()).OrderToleranceSeconds = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "describe.main-min-screen": { var mv = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); if (mv < 0) throw new ArgumentException("describe.main-min-screen must be 0 or more"); file.DescribeMainMinScreen = mv; break; }
                case "describe.main-max": { var mx = int.Parse(val); if (mx < 0) throw new ArgumentException("describe.main-max must be 0 or more"); file.DescribeMainMax = mx; break; }
                case "precheck.window-position": (file.PreCheck ??= new()).WindowPosition = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "ai.review-models": file.AiReviewModels = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
                case "ai.review-arbiter": file.AiReviewArbiter = val.Trim(); break;
                case "actors.people-lookup": file.ActorsPeopleLookup = val.Trim().ToLowerInvariant() is "on" or "true" or "1"; break;
                case "actors.people-index": file.ActorsPeopleIndex = val.Trim().ToLowerInvariant() is "on" or "true" or "1"; break;
                case "precheck.ai-flag": (file.PreCheck ??= new()).AiFlag = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.ai-rule": (file.PreCheck ??= new()).AiRule = val.Trim().ToLowerInvariant() is "on" or "true" or "1"; break;
                case "precheck.ai-frame-ai": (file.PreCheck ??= new()).AiFrameAi = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.ai-face-real": (file.PreCheck ??= new()).AiFaceReal = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.ai-face-ai": (file.PreCheck ??= new()).AiFaceAi = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "precheck.min-minutes": (file.PreCheck ??= new()).MinMinutes = double.Parse(val, System.Globalization.CultureInfo.InvariantCulture); break;
                case "groups.check-frames": (file.PreCheck ??= new()).GroupCheckFrames = PreCheckSettings.ParseFrames(val); break;
                case "groups.cache-mb": (file.PreCheck ??= new()).GroupCacheMb = Math.Max(16, int.Parse(val)); break;
                case "groups.max-new-per-build": (file.PreCheck ??= new()).GroupMaxNewPerBuild = Math.Max(0, int.Parse(val)); break;
                case "precheck.group-min-hits": (file.PreCheck ??= new()).GroupMinHits = int.Parse(val); break;
                case "precheck.index-recheck-minutes": (file.PreCheck ??= new()).IndexRecheckMinutes = int.Parse(val); break;
                case "node-name": file.NodeName = NodeConfig.SanitizeName(val); break;
                case "ytdlp.command": file.Ytdlp = new YtDlpConfig { Command = ParseCommand(val) }; break;
                case "ytdlp.js-runtime": (file.Ytdlp ??= new()).JsRuntime = val; break;
                case var nk when nk.StartsWith("network."): NetworkKeys.Set(file, nk, val); break;
                case "browser.exe": (file.Browser ??= new()).Exe = val; break;
                case "browser.profile-dir": (file.Browser ??= new()).ProfileDir = val; break;
                case "browser.port": (file.Browser ??= new()).Port = int.Parse(val); break;
                default: throw new ArgumentException("unknown config key (budget, schedule, window, ai.base-url, ai.key, ai.text-model, ai.vision-model, ai.api, jobs, threads, storage.region, model-url, model-path, node-name, ytdlp.command, ytdlp.js-runtime, browser.exe, browser.profile-dir, browser.port, network.rotate-command, network.rotate-timeout, network.bot-retry, network.bot-park-after, network.bot-park-window, network.bot-park, network.bot-backoff)");
            }
            file.Save();
            Console.WriteLine($"{key} saved{(key is "ai.key" or "serve.token" or "check.token" ? " (hidden)" : "")}");
            return 0;
        }
        throw new ArgumentException("config set-sas <url> | config set <key> <value>");
    }
}
