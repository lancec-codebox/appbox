using System.Text;
using System.Text.Json;

namespace IndexNode;

/// <summary>
/// 0.13.158: the fleet's state machine, run by the check server. Run / Drain / Abort per node; a timed <see cref="TickAsync"/> turns a drained node off once it holds no claims.
/// T4 (processing) nodes are container apps scaled by a KEDA azure-queue rule on their own queue (0.13.161): Run = one never-expiring message in the app's queue, within the environment's GPU quota
/// (apps in the env whose queue holds a message); Drain = control nodes.&lt;node&gt;.mode=drain, then the tick deletes the messages; Abort = stop in control and delete them now.
/// The box stops about 5 min after its queue is empty. The server no longer changes a box's version (scripts/mkt4.py upgrade does).
/// Dry mode (settings.dry) logs every step and calls nothing outside. Every outside call and its result is a line of the fleet log.
/// </summary>
public sealed class FleetController(IStore store, Paths paths, IFleetQueue? queue, IFleetGitHub? github)
{
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>0.13.161: is the T4 trigger queue configured (FLEET_T4_QUEUE_CONN)?</summary>
    public bool QueueConfigured => queue != null;
    /// <summary>0.13.160: is a GitHub token there (downloaders can be started)?</summary>
    public bool GitHubConfigured => github is { Configured: true };
    readonly SemaphoreSlim gate = new(1, 1);
    readonly LinkedList<FleetLogEntry> recent = new();
    public const int RecentMax = 500;
    /// <summary>A node seen within this long counts as alive.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    public string FleetPath => paths.Prefix + "jobs/fleet.json";
    public string LogPath(DateTimeOffset at) => paths.Prefix + "jobs/fleet-log/" + at.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".jsonl";

    public async Task<FleetFile> ReadAsync(CancellationToken ct) { var f = FleetFile.Parse((await store.GetAsync(FleetPath, ct))?.Data); Settings = f.Settings; return f; }
    /// <summary>The settings as last read (the ARM client's subscription and resource group).</summary>
    public FleetSettings Settings { get; private set; } = new();
    async Task WriteAsync(FleetFile f, string by, CancellationToken ct) { f.ChangedAt = Protocol.Utc(Now()); f.ChangedBy = by; await store.PutAsync(FleetPath, f.ToBytes(), null, null, false, ct); }

    // ---------------------------------------------------------------- log

    public async Task LogAsync(FleetLogEntry e, CancellationToken ct)
    {
        e.At = string.IsNullOrEmpty(e.At) ? Protocol.Utc(Now()) : e.At;
        Log.Info($"fleet: {(e.Dry ? "[dry] " : "")}{e.Node ?? "-"} {e.Action}{(e.Call != null ? " " + e.Call : "")} -> {(e.Ok ? "ok" : "FAILED")} {Redact.Sas(e.Result ?? "")}");
        lock (recent) { recent.AddLast(e); while (recent.Count > RecentMax) recent.RemoveFirst(); }
        try
        {   // one file a day; a few lines an hour, so a read and a put each time is cheap
            var p = LogPath(Now()); var old = (await store.GetAsync(p, ct))?.Data ?? [];
            var line = JsonSerializer.SerializeToUtf8Bytes(e, Protocol.Json);
            await store.PutAsync(p, [.. old, .. line, (byte)'\n'], null, null, false, ct, "application/x-ndjson");
        }
        catch (Exception x) when (x is not OperationCanceledException) { Log.Info("fleet: the log line was not stored (" + Redact.Sas(x.Message) + ")"); }
    }

    /// <summary>The log of the last <paramref name="days"/> days (newest last), at most <paramref name="max"/> lines.</summary>
    public async Task<List<FleetLogEntry>> ReadLogAsync(int days, int max, CancellationToken ct)
    {
        var all = new List<FleetLogEntry>();
        for (int d = Math.Max(1, days) - 1; d >= 0; d--)
        {
            var b = (await store.GetAsync(LogPath(Now().AddDays(-d)), ct))?.Data; if (b == null) continue;
            foreach (var l in Encoding.UTF8.GetString(b).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                try { if (JsonSerializer.Deserialize<FleetLogEntry>(l, Protocol.Json) is { } e) all.Add(e); } catch (JsonException) { }
        }
        if (all.Count == 0) lock (recent) all.AddRange(recent);
        return all.Count > max ? all.GetRange(all.Count - max, max) : all;
    }

    async Task<T> CallAsync<T>(string node, string action, string call, bool dry, Func<Task<T>> f, T dryValue, string by, CancellationToken ct)
    {
        if (dry) { await LogAsync(new FleetLogEntry { By = by, Node = node, Action = action, Call = call, Dry = true, Result = "not called (dry mode)" }, ct); return dryValue; }
        try { var r = await f(); await LogAsync(new FleetLogEntry { By = by, Node = node, Action = action, Call = call, Result = r?.ToString() }, ct); return r; }
        catch (Exception e) when (e is not OperationCanceledException) { await LogAsync(new FleetLogEntry { By = by, Node = node, Action = action, Call = call, Ok = false, Result = e.Message }, ct); throw new FleetCallException($"{call}: {e.Message}"); }
    }

    // ---------------------------------------------------------------- settings

    public async Task<FleetSettings> SetSettingsAsync(System.Text.Json.Nodes.JsonObject patch, string by, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var f = await ReadAsync(ct); var s = f.Settings; var changed = new List<string>();
            foreach (var (k, v) in patch)
            {
                string val = v?.ToString() ?? "";
                switch (k)
                {
                    case "version":
                        val = val.Trim().TrimStart('v'); if (val != "latest" && !Version.TryParse(val, out _)) throw new ArgumentException("version: latest or x.y.z");
                        s.Version = val; break;
                    case "downloadersPerRunner": s.DownloadersPerRunner = int.TryParse(val, out var n) && n is >= 1 and <= 8 ? n : throw new ArgumentException("downloadersPerRunner: 1 to 8"); break;
                    case "listing": s.Listing = val.ToLowerInvariant() is "on" or "true" ? "on" : val.ToLowerInvariant() is "off" or "false" ? "off" : throw new ArgumentException("listing: on or off"); break;
                    case "checkUrl": s.CheckUrl = Uri.TryCreate(val, UriKind.Absolute, out var cu) && cu.Scheme == "https" ? val.TrimEnd('/') : throw new ArgumentException("checkUrl: an https URL"); break;
                    case "listAllowance": s.ListAllowance = int.TryParse(val, out var la) && la >= 0 ? la : throw new ArgumentException("listAllowance: 0 or more"); break;
                    case "dry": s.Dry = val.ToLowerInvariant() is "true" or "on" or "1" ? true : val.ToLowerInvariant() is "false" or "off" or "0" ? false : throw new ArgumentException("dry: true or false"); break;
                    case "subscription": s.Subscription = string.IsNullOrWhiteSpace(val) ? null : val.Trim(); break;
                    case "resourceGroup": s.ResourceGroup = string.IsNullOrWhiteSpace(val) ? "ddindex" : val.Trim(); break;
                    case "defaultEnvQuota": s.DefaultEnvQuota = int.TryParse(val, out var q) && q >= 0 ? q : throw new ArgumentException("defaultEnvQuota: 0 or more"); break;
                    case "apps": s.Apps = v.Deserialize<List<FleetApp>>(Protocol.Json) ?? throw new ArgumentException("apps: a list of { name, env, node? }"); val = string.Join(",", s.Apps.Select(a => a.Name)); break;
                    case "workflow": s.Workflow = v == null ? null : v.Deserialize<FleetWorkflow>(Protocol.Json); val = s.Workflow == null ? "none" : $"{s.Workflow.Repo}/{s.Workflow.File}@{s.Workflow.Ref}"; break;
                    case "t4Breaker": s.T4Breaker = v is System.Text.Json.Nodes.JsonObject bo ? (System.Text.Json.Nodes.JsonObject)bo.DeepClone() : v == null ? FleetSettings.DefaultBreaker() : throw new ArgumentException("t4Breaker: the StorageBreaker JSON object"); val = "(" + s.T4Breaker.Count + " keys)"; break;
                    case "envQuota": s.EnvQuota = v?.Deserialize<Dictionary<string, int>>(Protocol.Json); break;
                    default: throw new ArgumentException($"unknown fleet setting '{k}' (version, downloadersPerRunner, listing, listAllowance, checkUrl, dry, subscription, resourceGroup, defaultEnvQuota, envQuota, t4Breaker, apps, workflow)");
                }
                changed.Add(k + "=" + val);
            }
            await WriteAsync(f, by, ct);
            await LogAsync(new FleetLogEntry { By = by, Action = "settings", Result = string.Join(", ", changed) }, ct);
            return s;
        }
        finally { gate.Release(); }
    }

    // ---------------------------------------------------------------- view

    /// <summary>The newest registry record of each node name (a node id is name-xxxxxx).</summary>
    public async Task<Dictionary<string, NodeInfo>> RecordsAsync(CancellationToken ct)
    {
        var byName = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
        foreach (var b in await store.ListAsync(paths.NodesDir, false, false, ct))
        {
            if (await store.GetAsync(b.Name, ct) is not { } c || NodeInfo.Parse(c.Data) is not { } n) continue;
            var name = string.IsNullOrEmpty(n.Name) ? Fleet.NameOfId(n.NodeId) : n.Name;
            if (!byName.TryGetValue(name, out var o) || string.CompareOrdinal(n.LastSeen, o.LastSeen) > 0) byName[name] = n;
        }
        return byName;
    }

    /// <summary>A record with no heartbeat (a node from before the heartbeat) is written at start, stop, a control change and the 30-minute network check: its age says little.</summary>
    public static readonly TimeSpan NoHeartbeatFresh = TimeSpan.FromMinutes(45);
    /// <summary>Reporting: a fresh record. <paramref name="expected"/> = something else says the node should be up (its T4 queue holds a message, the fleet wants it running or draining): then a record with no heartbeat counts while its last word is not offline and it is under <see cref="NoHeartbeatFresh"/> old.</summary>
    bool Alive(NodeInfo? n, bool expected = false) => n != null && (n.EffectiveState(Now()) != "offline"
        || (expected && n.Heartbeat == null && n.State != "offline" && DateTimeOffset.TryParse(n.LastSeen, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var seen) && Now() - seen <= NoHeartbeatFresh));
    static bool SeenSince(NodeInfo? n, string? since) => n != null && (since == null || string.CompareOrdinal(n.LastSeen, since) >= 0);
    /// <summary>A downloader wanted running that wrote a record after its start and is no longer reporting: the note to show (null = reporting, or not yet heard from since the start).</summary>
    string? Quiet(FleetIntent it, NodeInfo? rec) => it.Want != "run" || rec == null || it.Since == null || Alive(rec, true) || string.CompareOrdinal(rec.LastSeen, it.Since) < 0 ? null
        : rec.State == "offline" ? "the node stopped by itself; its run may still be up" : "it reported, then went quiet; its run may still be up";

    /// <summary>GET /v1/fleet: every T4 app, every downloader the fleet started, and every other live node (view only).</summary>
    public async Task<(FleetSettings Settings, List<FleetRow> Rows)> ListAsync(CancellationToken ct)
    {
        var f = await ReadAsync(ct); var recs = await RecordsAsync(ct); var rows = new List<FleetRow>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var app in f.Settings.Apps)
        {
            var it = f.Nodes.GetValueOrDefault(app.NodeName); recs.TryGetValue(app.NodeName, out var rec); seen.Add(app.NodeName);
            int? msgs = null; string? note = it?.Note;
            if (!f.Settings.Dry && queue != null) try { msgs = await queue.CountAsync(app.Name, ct); } catch (Exception e) when (e is not OperationCanceledException) { note = "queue: " + Redact.Sas(e.Message); }
            bool active = msgs != null ? msgs > 0 : it?.Want is "run" or "drain";
            rows.Add(new FleetRow
            {
                Name = app.NodeName, Kind = "processing", Controllable = true, Env = app.Env, Messages = msgs,
                State = T4State(it, active, rec) is var st ? st : "", Version = rec != null && Alive(rec, active) ? rec.Version : rec?.Version ?? it?.Version,
                Jobs = Alive(rec, active) ? rec!.Running.Count : 0, Running = Alive(rec, active) ? rec!.Running.Select(r => r.Step ?? r.Stage).ToList() : null,
                LastSeen = rec?.LastSeen, Want = it?.Want, Since = it?.Since, Note = Disagreement(it, st, rec) is { } dn ? (note == null ? dn : note + "; " + dn) : note,
            });
        }
        foreach (var (name, it) in f.Nodes.Where(kv => kv.Value.RunId != null || kv.Key.StartsWith("dl-", StringComparison.Ordinal)))
        {
            if (!seen.Add(name)) continue; recs.TryGetValue(name, out var rec);
            bool wanted = it.Want is "run" or "drain";
            rows.Add(new FleetRow { Name = name, Kind = "downloader", Controllable = true, State = DownloaderState(it, rec), Version = rec?.Version ?? it.Version, Jobs = Alive(rec, wanted) ? rec!.Running.Count : 0,
                Running = Alive(rec, wanted) ? rec!.Running.Select(r => r.Stage).ToList() : null, LastSeen = rec?.LastSeen, Want = it.Want, Since = it.Since, Note = Quiet(it, rec) is { } qn ? (it.Note == null ? qn : it.Note + "; " + qn) : it.Note });
        }
        foreach (var (name, rec) in recs)
        {
            if (seen.Contains(name) || !Alive(rec)) continue;
            bool dl = rec.Stages.Contains("download") || rec.Stages.Contains("sample");
            rows.Add(new FleetRow { Name = name, Kind = dl ? "downloader" : rec.Kind == "serve" ? "service" : "processing", Controllable = false, State = rec.EffectiveState(Now()), Version = rec.Version, Jobs = rec.Running.Count, Running = rec.Running.Select(r => r.Step ?? r.Stage).ToList(), LastSeen = rec.LastSeen, Note = "not started by the fleet: view only" });
        }
        return (f.Settings, rows);
    }

    /// <summary>The state follows reality: a fresh heartbeat is running (draining when its control says drain), whatever the last action was; stopped needs no heartbeat and no message in the app's queue; a message without a heartbeat is starting.</summary>
    public string T4State(FleetIntent? it, bool active, NodeInfo? rec)
    {
        if (Alive(rec) && it?.Want == "stopped" && !active && rec!.Running.Count == 0) return "stopped";   // drained and turned off: its last heartbeat is still fresh
        if (Alive(rec) && it?.Want == "stopped" && !SeenSince(rec, it.Since)) return "aborting";   // no heartbeat since the abort: going away
        if (Alive(rec, active)) return rec!.Control == "drain" || rec.State == "draining" || it?.Want == "drain" ? "draining" : "running";
        if (!active) return it?.Want == "run" ? "starting" : "stopped";
        return it?.Want switch { "stopped" => "aborting", "drain" => "draining", _ => "starting" };
    }

    /// <summary>A note when the last action and reality differ (null when they agree).</summary>
    public string? Disagreement(FleetIntent? it, string state, NodeInfo? rec)
    {
        var want = it?.Want;
        if (state is "running" or "draining" && want == "stopped") return "stopped by fleet but still reporting";
        if (state is "running" or "draining" && want == null) return "started outside the fleet (reporting)";
        if (state == "stopped" && want is "run" or "drain" && it?.Since is { } s && Now() - DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture) > Fresh) return $"asked to {want} but not reporting";
        return null;
    }

    string DownloaderState(FleetIntent it, NodeInfo? rec) => it.Want switch
    {
        "run" => Alive(rec, true) ? "running" : Quiet(it, rec) != null ? "offline" : "starting",   // 0.13.168: "starting" only until its first record; two downloaders showed "starting" three hours into a run (2026-12-08; they were on 0.13.164, no heartbeat, and busy: their download claims kept the network check fresh, so the 30-minute write never came)
        "drain" => Alive(rec, true) ? "draining" : "stopped",
        _ => Alive(rec) ? "aborting" : "stopped",
    };

    // ---------------------------------------------------------------- actions

    public sealed record ActionResult(string Node, bool Ok, string Message);

    /// <summary>POST /v1/fleet/actions: one action for each named node. A node the fleet does not know is refused; every result is returned and logged.</summary>
    public async Task<List<ActionResult>> ActAsync(IReadOnlyList<string> nodes, string action, string by, CancellationToken ct)
    {
        action = action.ToLowerInvariant(); if (action is not ("run" or "drain" or "abort")) throw new ArgumentException("action: run, drain or abort");
        await gate.WaitAsync(ct);
        try
        {
            var f = await ReadAsync(ct); var results = new List<ActionResult>();
            foreach (var node in nodes.Distinct(StringComparer.Ordinal))
            {
                var app = f.Settings.Apps.FirstOrDefault(a => a.NodeName == node || a.Name == node);
                string msg; bool ok = true;
                try
                {
                    if (app != null) msg = await T4ActAsync(f, app, action, by, ct);
                    else if (f.Nodes.TryGetValue(node, out var it) && (it.RunId != null || node.StartsWith("dl-", StringComparison.Ordinal))) msg = await DownloaderActAsync(f, node, it, action, by, ct);
                    else { ok = false; msg = "not a fleet node (only the T4 apps and the downloaders the fleet started can be controlled)"; }
                }
                catch (Exception e) when (e is FleetCallException or ArgumentException or InvalidOperationException) { ok = false; msg = e.Message; }
                await LogAsync(new FleetLogEntry { By = by, Node = node, Action = action, Ok = ok, Dry = f.Settings.Dry, Result = msg }, ct);
                results.Add(new ActionResult(node, ok, msg));
            }
            await WriteAsync(f, by, ct);
            return results;
        }
        finally { gate.Release(); }
    }

    FleetIntent SetIntent(FleetFile f, string node, string want, string by, string? version = null)
    {
        var it = f.Nodes.GetValueOrDefault(node) ?? new FleetIntent();
        it.Want = want; it.Since = Protocol.Utc(Now()); it.By = by; it.Note = null; if (version != null) it.Version = version;
        f.Nodes[node] = it; return it;
    }

    async Task T4ModeAsync(string node, string? mode, string by, CancellationToken ct) => await ControlWatcher.SetNodeModeAsync(store, paths, [node], mode, "fleet:" + by, ct);

    async Task<string> T4ActAsync(FleetFile f, FleetApp app, string action, string by, CancellationToken ct)
    {
        var s = f.Settings; bool dry = s.Dry; var node = app.NodeName;
        if (!dry && queue == null) throw new InvalidOperationException($"the T4 trigger queue is not configured on this server ({FleetQueue.EnvVar}); turn dry mode on or set it up");
        switch (action)
        {
            case "drain":
            {
                if (f.Nodes.GetValueOrDefault(node)?.Want == "stopped") return "already stopped";
                await T4ModeAsync(node, "drain", by, ct); SetIntent(f, node, "drain", by);
                return "draining: it finishes what it holds, then the server empties its queue and it stops";
            }
            case "abort":
            {
                await T4ModeAsync(node, "stop", by, ct); SetIntent(f, node, "stopped", by);
                int n = await DeleteMessagesAsync(app, "abort", dry, by, ct);
                return dry ? "stopped (dry: queue not touched)" : $"stopped: {n} queue message(s) deleted, the box stops after the cooldown (~5 min); its unfinished claims return to the queue when their leases lapse";
            }
            default:
            {
                await T4ModeAsync(node, null, by, ct);   // run: the node's own mode goes before it starts
                if (dry) { SetIntent(f, node, "run", by); await CallAsync(node, "run", $"queue {app.Name}: add 'run' (ttl -1)", true, () => Task.FromResult(""), "", by, ct); return "running (dry)"; }
                int have = await CallAsync(node, "run", $"queue {app.Name}: count", false, () => queue!.CountAsync(app.Name, ct), 0, by, ct);
                if (have > 0) { SetIntent(f, node, "run", by); return $"already triggered ({have} message(s) in its queue)"; }
                // the env's GPU quota: other apps in this env whose queue holds a message
                int used = await TriggeredInEnvAsync(s, app, by, ct); int quota = s.QuotaOf(app.Env);
                if (used >= quota) { f.Nodes[node] = f.Nodes.GetValueOrDefault(node) ?? new FleetIntent(); f.Nodes[node].Note = $"waiting: {app.Env} has {used} of {quota} GPUs in use"; throw new InvalidOperationException($"{app.Env} has {used} of {quota} GPU apps triggered: drain or abort one first"); }
                await CallAsync(node, "run", $"queue {app.Name}: add 'run' (ttl -1)", false, () => queue!.AddAsync(app.Name, "run", ct), "", by, ct);
                SetIntent(f, node, "run", by);
                return "starting (message in its queue; the box comes up within a minute or two at the version its app carries)";
            }
        }
    }

    async Task<int> TriggeredInEnvAsync(FleetSettings s, FleetApp self, string by, CancellationToken ct)
    {
        int n = 0;
        foreach (var other in s.Apps.Where(x => x.Env == self.Env && x.Name != self.Name))
            if (await CallAsync(self.NodeName, "quota", $"queue {other.Name}: count", false, () => queue!.CountAsync(other.Name, ct), 0, by, ct) > 0) n++;
        return n;
    }

    async Task<int> DeleteMessagesAsync(FleetApp app, string action, bool dry, string by, CancellationToken ct)
    {
        if (dry || queue == null) { await CallAsync(app.NodeName, action, $"queue {app.Name}: delete messages", true, () => Task.FromResult(0), 0, by, ct); return 0; }
        return await CallAsync(app.NodeName, action, $"queue {app.Name}: delete messages", false, () => queue.DeleteAllAsync(app.Name, ct), 0, by, ct);
    }

    async Task<string> DownloaderActAsync(FleetFile f, string node, FleetIntent it, string action, string by, CancellationToken ct)
    {
        switch (action)
        {
            case "drain": await T4ModeAsync(node, "drain", by, ct); SetIntent(f, node, "drain", by); return "draining: it finishes its jobs and stops; the runner ends with it";
            case "abort":
            {   // Abort = cancel the run: every node of that runner goes, so all of them are stopped in control and marked; only a run this fleet dispatched is ever cancelled
                var mates = it.Run != null ? f.Nodes.Where(kv => kv.Value.Run == it.Run).Select(kv => kv.Key).ToList() : [node];
                await ControlWatcher.SetNodeModeAsync(store, paths, mates, "stop", "fleet:" + by, ct);
                long? run = it.RunId; var wf = f.Settings.Workflow;
                foreach (var m in mates) { var x = SetIntent(f, m, "stopped", by); x.Run = it.Run; x.RunId = run; }
                if (it.Run == null || wf == null) return "stopped in control (no run of this fleet to cancel)";
                if (f.Settings.Dry) { await CallAsync(node, "abort", $"POST {wf.Repo}/actions/runs/{(run?.ToString() ?? it.Run)}/cancel", true, () => Task.FromResult(""), "", by, ct); return $"stopped (dry: run {it.Run} not cancelled; {mates.Count} node(s))"; }
                if (github is not { Configured: true }) return "stopped in control; no GitHub token configured, so the run was not cancelled";
                run ??= await CallAsync(node, "abort", $"find run {it.Run}", false, () => github.FindRunAsync(wf, it.Run, ct), null, by, ct);
                if (run == null) return $"stopped in control; GitHub does not list run {it.Run} yet (the nodes stop when they read control)";
                foreach (var m in mates) f.Nodes[m].RunId = run;
                await CallAsync(node, "abort", $"POST {wf.Repo}/actions/runs/{run}/cancel", false, () => github.CancelAsync(wf.Repo, run.Value, ct), "", by, ct);
                return $"stopped; run {run} cancelled ({mates.Count} node(s) on that runner)";
            }
            default:
                if (it.Want == "run") return "already running (run " + (it.Run ?? "?") + ")";
                throw new InvalidOperationException("a stopped downloader is started again as a new one: use Start downloaders (fleet run --kind downloader --count N)");
        }
    }

    // ---------------------------------------------------------------- downloaders (0.13.160)

    /// <summary>A short fleet run name: the UTC minute and a letter per runner, e.g. 1207t0715a. Node k of it is dl-&lt;run&gt;-&lt;k&gt;.</summary>
    public string NewRunName(int runner, ISet<string> taken)
    {
        var stem = Now().ToString("MMdd'u'HHmm", System.Globalization.CultureInfo.InvariantCulture);
        for (int i = runner; ; i++) { var n = stem + (char)('a' + i % 26) + (i >= 26 ? (i / 26).ToString(System.Globalization.CultureInfo.InvariantCulture) : ""); if (!taken.Contains(n)) return n; }
    }

    /// <summary>The workflow inputs of one runner (the workflow file names these inputs).</summary>
    public static Dictionary<string, string> Inputs(FleetSettings s, string run, int nodes) => new()
    {
        ["run"] = run, ["nodes"] = nodes.ToString(System.Globalization.CultureInfo.InvariantCulture), ["listing"] = s.Listing,
        ["list_allowance"] = s.ListAllowance.ToString(System.Globalization.CultureInfo.InvariantCulture), ["hours"] = (s.Workflow?.Hours ?? 5.4).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
        ["version"] = s.Version, ["check_url"] = s.CheckUrl, ["test_args"] = s.Workflow?.TestArgs ?? "",
    };

    /// <summary>
    /// Start <paramref name="count"/> new downloaders: ceil(count / per runner) workflow runs, each with up to downloadersPerRunner nodes dl-&lt;run&gt;-1..k (starting until they report).
    /// No token (and not dry): nothing is dispatched and the answer says "no GitHub token configured".
    /// </summary>
    public async Task<List<ActionResult>> StartDownloadersAsync(int count, string by, CancellationToken ct)
    {
        if (count is < 1 or > 64) throw new ArgumentException("count: 1 to 64 downloaders");
        await gate.WaitAsync(ct);
        try
        {
            var f = await ReadAsync(ct); var s = f.Settings; var wf = s.Workflow ?? throw new InvalidOperationException("no downloader workflow in the fleet settings (workflow: { repo, file, ref })");
            var results = new List<ActionResult>();
            if (!s.Dry && github is not { Configured: true })
            {
                await LogAsync(new FleetLogEntry { By = by, Node = "downloaders", Action = "run", Ok = false, Result = $"no GitHub token configured: {count} downloader(s) not started" }, ct);
                return [new ActionResult("downloaders", false, "no GitHub token configured")];
            }
            int per = Math.Max(1, s.DownloadersPerRunner), runners = (count + per - 1) / per, left = count;
            var taken = f.Nodes.Values.Select(x => x.Run).Where(x => x != null).ToHashSet(StringComparer.Ordinal)!;
            for (int i = 0; i < runners; i++)
            {
                int n = Math.Min(per, left); left -= n;
                var run = NewRunName(i, taken!); taken.Add(run);
                string msg; bool ok = true; long? id = null;
                try
                {
                    var d = await CallAsync("dl-" + run, "run", $"POST {wf.Repo}/actions/workflows/{wf.File}/dispatches run={run} nodes={n} listing={s.Listing} allowance={s.ListAllowance} version={s.Version}", s.Dry,
                        () => github!.DispatchAsync(wf, Inputs(s, run, n), ct), new FleetDispatch(null, "not dispatched (dry mode)"), by, ct);
                    id = d.RunId; msg = (s.Dry ? "dry: " : "") + $"{n} downloader(s) starting (run {run})";
                }
                catch (FleetCallException e) { ok = false; msg = e.Message; }
                if (ok) for (int k = 1; k <= n; k++) { var it = SetIntent(f, $"dl-{run}-{k}", "run", by, s.Version); it.Run = run; it.RunId = id; it.Note = s.Dry ? "dry: no run was dispatched" : null; }
                results.Add(new ActionResult("dl-" + run, ok, msg));
            }
            await WriteAsync(f, by, ct);
            return results;
        }
        finally { gate.Release(); }
    }

    DateTimeOffset nextRunCheck;
    /// <summary>The tick's downloader part: learn the run id of a dispatched run (by its name), and mark the nodes of a run that ended stopped. At most every 2 minutes; never in dry mode or without a token.</summary>
    async Task<int> DownloaderTickAsync(FleetFile f, Dictionary<string, NodeInfo> recs, CancellationToken ct)
    {
        if (f.Settings.Dry || github is not { Configured: true } || f.Settings.Workflow is not { } wf || Now() < nextRunCheck) return 0;
        nextRunCheck = Now().AddMinutes(2); int changed = 0;
        foreach (var g in f.Nodes.Where(kv => kv.Value.Run != null && kv.Value.Want is "run" or "drain").GroupBy(kv => kv.Value.Run!).ToList())
        {
            var its = g.Select(kv => kv.Value).ToList(); var run = g.Key;
            try
            {
                long? id = its.Select(x => x.RunId).FirstOrDefault(x => x != null);
                if (id == null)
                {
                    id = await github.FindRunAsync(wf, run, ct);
                    if (id != null) { foreach (var x in its) x.RunId = id; changed++; await LogAsync(new FleetLogEntry { By = "fleet", Node = "dl-" + run, Action = "run", Result = $"run {run} is GitHub run {id}" }, ct); }
                    continue;
                }
                if (g.Any(kv => Alive(recs.GetValueOrDefault(kv.Key)))) continue;   // reporting: the run is up
                var st = await github.RunStatusAsync(wf.Repo, id.Value, ct);
                if (!st.StartsWith("completed", StringComparison.Ordinal)) continue;
                foreach (var (name, x) in g) { x.Want = "stopped"; x.Since = Protocol.Utc(Now()); x.By = "fleet"; x.Note = "run ended (" + st + ")"; }
                await LogAsync(new FleetLogEntry { By = "fleet", Node = "dl-" + run, Action = "ended", Result = $"GitHub run {id}: {st}" }, ct);
                changed++;
            }
            catch (FleetCallException e) { foreach (var x in its) x.Note = "GitHub: " + e.Message; }
        }
        return changed;
    }

    // ---------------------------------------------------------------- the tick

    static DateTimeOffset? SinceOf(FleetIntent it) => it.Since != null && DateTimeOffset.TryParse(it.Since, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    public const string DryNote = "dry: no run was dispatched";

    /// <summary>0.13.163: downloader rows tidy themselves in every mode (dry too). Pass 1 (before the GitHub step): a dry dispatch (no run id, the dry note) becomes stopped after DlDryStopMinutes; a stopped dl- row leaves after DlRemoveMinutes (one log line per run). Node records are read only when a row is a candidate; a row whose node is Alive (fresh heartbeat) is never stopped by pass 2 nor removed. Pass 2 (after it): a non-dry row whose GitHub run is still not found after DlNoRunMinutes becomes stopped. T4 rows are never touched. Returns the rows changed; the caller writes only when that is above 0.</summary>
    async Task<int> DownloaderCleanupAsync(FleetFile f, bool afterGitHub, Func<Task<Dictionary<string, NodeInfo>>> loadRecs, CancellationToken ct)
    {
        var s = f.Settings; var now = Now(); int changed = 0;
        foreach (var (name, it) in f.Nodes.Where(kv => kv.Key.StartsWith("dl-", StringComparison.Ordinal)).ToList())
        {
            if (it.Want != "run" || it.RunId != null || SinceOf(it) is not { } since) continue;
            if (it.Note == DryNote && !afterGitHub && now - since >= TimeSpan.FromMinutes(s.DlDryStopMinutes))
            { it.Want = "stopped"; it.Since = Protocol.Utc(now); it.By = "fleet"; it.Note = "dry: nothing was started"; changed++; }
            else if (afterGitHub && !s.Dry && it.Note != DryNote && it.Run != null && now - since >= TimeSpan.FromMinutes(s.DlNoRunMinutes) && !Alive((await loadRecs()).GetValueOrDefault(name)))
            { it.Want = "stopped"; it.Since = Protocol.Utc(now); it.By = "fleet"; it.Note = "no GitHub run was found"; changed++; }
        }
        if (afterGitHub) return changed;
        var gone = f.Nodes.Where(kv => kv.Key.StartsWith("dl-", StringComparison.Ordinal) && kv.Value.Want == "stopped" && SinceOf(kv.Value) is { } sn && now - sn >= TimeSpan.FromMinutes(s.DlRemoveMinutes)).ToList();
        if (gone.Count > 0) { var recs = await loadRecs(); gone = gone.Where(kv => !Alive(recs.GetValueOrDefault(kv.Key))).ToList(); }   // a node still reporting keeps its row
        foreach (var g in gone.GroupBy(kv => kv.Value.Run != null ? "dl-" + kv.Value.Run : kv.Key))
        {
            foreach (var kv in g) f.Nodes.Remove(kv.Key);
            await LogAsync(new FleetLogEntry { By = "fleet", Node = g.Key, Action = "cleanup", Dry = s.Dry, Result = $"{g.Key}: {g.Count()} stopped rows removed" }, ct);
            changed += g.Count();
        }
        return changed;
    }

    /// <summary>Every 30 s on the check server: a draining T4 that has seen the drain and holds nothing has its queue emptied (it stops after the cooldown); one that is gone (offline) is turned off too.</summary>
    public async Task<int> TickAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var f = await ReadAsync(ct); var draining = f.Nodes.Where(kv => kv.Value.Want == "drain").ToList();
            Dictionary<string, NodeInfo>? recsCache = null;
            async Task<Dictionary<string, NodeInfo>> LoadRecs() => recsCache ??= await RecordsAsync(ct);
            int cleaned = await DownloaderCleanupAsync(f, false, LoadRecs, ct);
            bool dlWork = !f.Settings.Dry && github is { Configured: true } && f.Nodes.Values.Any(x => x.Run != null && x.Want is "run" or "drain") && Now() >= nextRunCheck;
            if (draining.Count == 0 && !dlWork) { if (cleaned > 0) await WriteAsync(f, "fleet", ct); return 0; }
            var recs = await LoadRecs(); int done = 0;
            int dlChanged = dlWork ? await DownloaderTickAsync(f, recs, ct) : 0;
            cleaned += await DownloaderCleanupAsync(f, true, LoadRecs, ct);
            foreach (var (node, it) in draining)
            {
                recs.TryGetValue(node, out var rec);
                bool idle = rec != null && SeenSince(rec, it.Since) && rec.Running.Count == 0 && rec.State is "draining" or "stopped" or "offline";
                bool gone = !Alive(rec, true) && Now() - DateTimeOffset.Parse(it.Since ?? Protocol.Utc(Now()), System.Globalization.CultureInfo.InvariantCulture) > Fresh;
                if (!idle && !gone) continue;
                var app = f.Settings.Apps.FirstOrDefault(a => a.NodeName == node);
                try
                {
                    if (app != null) await DeleteMessagesAsync(app, "drained", f.Settings.Dry, "fleet", ct);
                    await T4ModeAsync(node, "stop", "fleet", ct);
                    SetIntent(f, node, "stopped", "fleet").Note = idle ? "drained" : "drained (the node was gone)";
                    await LogAsync(new FleetLogEntry { By = "fleet", Node = node, Action = "drained", Dry = f.Settings.Dry, Result = (idle ? "no claims left" : "offline") + (app != null ? ": queue emptied" : ": node stopped") }, ct);
                    done++;
                }
                catch (FleetCallException e) { it.Note = "drain: " + e.Message; }
            }
            if (done + dlChanged + cleaned > 0) await WriteAsync(f, "fleet", ct);
            return done;
        }
        finally { gate.Release(); }
    }
}

public static class Fleet
{
    /// <summary>A node id is &lt;name&gt;-&lt;6 hex&gt; (Config): the name, or the id itself when it has no such suffix.</summary>
    public static string NameOfId(string id) => id.Length > 7 && id[^7] == '-' && id[^6..].All(Uri.IsHexDigit) ? id[..^7] : id;
}
