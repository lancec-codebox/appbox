namespace IndexNode;

/// <summary>Re-reads jobs/control.json with a conditional GET (If-None-Match on the ETag).</summary>
public sealed class ControlWatcher(IStore store, Paths paths)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? etag;
    private bool missing;
    private DateTimeOffset lastFetch = DateTimeOffset.MinValue;

    /// <summary>0.13.32 (run --shadow --set ...): in-memory overrides applied to every control.json this watcher reads; nothing is written back.</summary>
    public Func<ControlFile, ControlFile>? Override { get; set; }
    ControlFile current = new();
    public ControlFile Current { get => current; private set { current = Override != null ? Override(value) : value; MediaTables.SetReads(store, current.MediaTableReadOn); } }
    public void SetOverride(Func<ControlFile, ControlFile> f) { Override = f; Current = current; }
    public event Action? Changed;
    /// <summary>0.13.36: counts the control.json changes this watcher applied (a change signal for claims the node gave up on).</summary>
    public int Changes => Volatile.Read(ref changes); private int changes;

    /// <summary>Calls with <paramref name="force"/> always hit storage; others are throttled to 1 s.</summary>
    public async Task RefreshAsync(CancellationToken ct, bool force = false)
    {
        if (!force && DateTimeOffset.UtcNow - lastFetch < TimeSpan.FromSeconds(1)) return;
        await gate.WaitAsync(ct);
        try
        {
            lastFetch = DateTimeOffset.UtcNow;
            var r = await store.GetIfChangedAsync(paths.Control, etag, ct);
            if (!r.Changed) return;
            if (!r.Exists && missing) return; // still no control file: nothing to report
            missing = !r.Exists;
            etag = r.ETag;
            var before = Current;
            Current = r.Exists ? ControlFile.Parse(r.Data) : new ControlFile();
            Log.Info($"control: mode={Current.Mode} stages={string.Join(',', (Current.Stages ?? new()).Select(s => s.Key + "=" + s.Value))}{(Current.NodeVersion is { } nv ? " nodeVersion=" + nv : "")}");
            Interlocked.Increment(ref changes); Changed?.Invoke();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Log.Info($"control: read failed, keeping last setting ({e.Message})"); }
        finally { gate.Release(); }
    }

    private string? announced;
    /// <summary>0.13.28: control changes arrive as a "ctl" line on the processing queue (its etag names the new control.json): the file is read only when the queue says it changed, never on a timer.</summary>
    public async Task RefreshIfAnnouncedAsync(string? queueEtag, CancellationToken ct)
    {
        if (queueEtag == announced) return; announced = queueEtag; await RefreshAsync(ct, force: true);
    }

    /// <summary>After a control write: one "ctl" line on the processing queue and (0.13.48) one on the downloaders' work queue: a node reading either learns of it at its next tail.</summary>
    public static async Task AnnounceAsync(IStore store, Paths paths, string by, CancellationToken ct)
    {
        try
        {
            var et = (await store.HeadAsync(paths.Control, ct))?.ETag ?? Guid.NewGuid().ToString("N");
            var q = await JobQueue.OpenAsync(store, paths, by, false, ct);
            await q.AppendLinesAsync([new QLine { T = "ctl", S = "control", Ets = et, By = by }], ct);
            // 0.13.48: and on the downloaders' work queue. A download node tails that log, not the processing queue's, so it never learned of a change while it ran
            // (2026-11-24: a node went on downloading for 12 minutes after download=stop; its log had one "control:" line, from its start).
            var root = await JobQueue.ResolveAsync(store, paths, ct);
            if (!root.IsLegacyLayout)
            {
                var w = new JobQueue(store, new Paths(paths.Prefix).DownloadWork, by); await w.LoadAsync(ct);
                await w.AppendLinesAsync([new QLine { T = "ctl", S = "control", Ets = et, By = by }], ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info("control: written, but the queue line failed (" + e.Message + "); nodes pick it up at their next start"); }
    }

    /// <summary>0.13.158: the node this watcher serves (its nodes.&lt;node&gt;.mode applies); null for a watcher that is no node (serve, the CLI).</summary>
    public string? NodeId { get; set; }
    public string? NodeName { get; set; }
    /// <summary>0.13.169 (run --restart-for-version): this node's own version; set, the node follows control.json nodeVersion. Null: it ignores the field.</summary>
    public string? OwnVersion { get; set; }
    /// <summary>0.13.169: control asks for a newer version than this node runs. Every stage then reads as drain (no new claim), and the node exits once nothing runs (NodeEngine.UpdateLoop).</summary>
    public bool UpdateWanted => OwnVersion != null && ControlFile.IsNewer(Current.NodeVersion, OwnVersion);
    public Level Effective(string stage) { var l = Current.Effective(stage, NodeId, NodeName); return l == Level.Run && UpdateWanted ? Level.Drain : l; }

    /// <summary>0.13.169: indexnode control node-version &lt;v&gt;|off: the version nodes started with --restart-for-version must at least run (control.json nodeVersion). Everything else in the file stays.</summary>
    public static async Task<ControlFile> SetNodeVersionAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (value.Equals("off", StringComparison.OrdinalIgnoreCase)) cur.NodeVersion = null;
        else if (ControlFile.IsNewer(value, "0.0")) cur.NodeVersion = value.Trim().TrimStart('v');
        else throw new ArgumentException("control node-version <version like 0.13.169>|off");
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>0.13.158 (fleet control): sets nodes.&lt;node&gt;.mode (run | drain | stop; null or "run" removes it). Everything else in the file stays.</summary>
    public static async Task<ControlFile> SetNodeModeAsync(IStore store, Paths paths, IEnumerable<string> nodes, string? mode, string changedBy, CancellationToken ct)
    {
        if (mode != null && mode is not ("run" or "drain" or "stop")) throw new ArgumentException("a node mode is run, drain or stop");
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        foreach (var node in nodes)
        {
            cur.Nodes ??= new();
            if (!cur.Nodes.TryGetValue(node, out var nl) || nl == null) { if (mode is null or "run") continue; cur.Nodes[node] = nl = new NodeLimits(); }
            nl.Mode = mode is null or "run" ? null : mode;
            if (nl.Mode == null && nl.Budget == null && nl.SampleBudget == null && nl.Schedule == null && nl.Window == null && (nl.StorageLimits == null || nl.StorageLimits.Empty)) cur.Nodes.Remove(node);
        }
        if (cur.Nodes is { Count: 0 }) cur.Nodes = null;
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control gpu-hold &lt;duration&gt;|off: turns GPU routing on for every CPU node (and gpu-ready markers on), or off (no "gpu" entry).</summary>
    public static async Task<ControlFile> SetGpuHoldAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (value.Equals("off", StringComparison.OrdinalIgnoreCase)) cur.Gpu = null;
        else { var d = RefreshStage.ParseEvery(value); if (d <= TimeSpan.Zero) throw new ArgumentException("gpu-hold must be a positive duration or off"); cur.Gpu = new GpuControl { Hold = value }; }
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control storage stop|run: the kill switch (control.json "storage": "stop"). Everything else in the file stays.</summary>
    public static async Task<ControlFile> SetStorageAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var v = value.Trim().ToLowerInvariant(); if (v is not ("stop" or "run")) throw new ArgumentException("control storage stop|run");
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        cur.Storage = v == "stop" ? "stop" : null; cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>0.13.155: indexnode control storage-limit &lt;key&gt; &lt;n&gt;|off [--node NAME]: one live store-op limit, for every node or for one (a node id, a node name or "prefix*").
    /// Keys: max-per-min, max-per-min-per-lane, warn-per-min, max-per-step, max-failures-per-min, step.&lt;stage&gt;. Running nodes apply it when the queue announces the change; off removes it (the node's config again).</summary>
    public static async Task<ControlFile> SetStorageLimitAsync(IStore store, Paths paths, string key, string value, string? node, string changedBy, CancellationToken ct)
    {
        int? n = value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : int.TryParse(value, out var x) && x > 0 ? x : throw new ArgumentException("a storage limit must be a positive number or off");
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        StorageLimitsControl c;
        if (node == null) c = cur.StorageLimits ??= new();
        else { cur.Nodes ??= new(); if (!cur.Nodes.TryGetValue(node, out var nl) || nl == null) cur.Nodes[node] = nl = new NodeLimits(); c = nl.StorageLimits ??= new(); }
        switch (key.ToLowerInvariant())
        {
            case "max-per-min": c.MaxPerMin = n; break;
            case "max-per-min-per-lane": c.MaxPerMinPerLane = n; break;
            case "warn-per-min": c.WarnPerMin = n; break;
            case "max-per-step": c.MaxPerStep = n; break;
            case "max-failures-per-min": c.MaxFailuresPerMin = n; break;
            case var k when k.StartsWith("step.", StringComparison.Ordinal) && k.Length > 5:
                if (n is int v) (c.Steps ??= new(StringComparer.Ordinal))[k[5..]] = v; else { c.Steps?.Remove(k[5..]); if (c.Steps is { Count: 0 }) c.Steps = null; }
                break;
            default: throw new ArgumentException("storage-limit keys: max-per-min, max-per-min-per-lane, warn-per-min, max-per-step, max-failures-per-min, step.<stage>");
        }
        if (c.Empty) { if (node == null) cur.StorageLimits = null; else { var nl = cur.Nodes![node]; nl.StorageLimits = null; if (nl.Budget == null && nl.SampleBudget == null && nl.Schedule == null && nl.Window == null) cur.Nodes.Remove(node); if (cur.Nodes.Count == 0) cur.Nodes = null; } }
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control region &lt;name&gt;|off: the store's region for the region rule (off removes it). Everything else in the file stays.</summary>
    public static async Task<ControlFile> SetRegionAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("control region <name like westus2>|off");
        cur.Region = value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : Placement.NormRegion(value);
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control version &lt;step&gt; &lt;n&gt;|off: the version a step must have finished at (control.json versions). Raising it makes every done upload's step ready again, in its repair mode, in seq order; lowering or off stops it.</summary>
    public static async Task<ControlFile> SetVersionAsync(IStore store, Paths paths, string step, string value, string changedBy, CancellationToken ct)
    {
        if (Array.IndexOf(StepVersions.All, step) < 0) throw new ArgumentException("control version <" + string.Join('|', StepVersions.All) + "> <n>|off");
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (value.Equals("off", StringComparison.OrdinalIgnoreCase)) { cur.Versions?.Remove(step); if (cur.Versions is { Count: 0 }) cur.Versions = null; }
        else if (int.TryParse(value, out var n) && n >= 1) (cur.Versions ??= new(StringComparer.Ordinal))[step] = n;
        else throw new ArgumentException("the version must be a number (1 or more) or off");
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control ai-dramas on|off: whether nodes may claim a drama the pre-check held as AI.</summary>
    public static async Task<ControlFile> SetAiDramasAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (!value.Equals("on", StringComparison.OrdinalIgnoreCase) && !value.Equals("off", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("ai-dramas must be on or off");
        cur.AiDramas = value.ToLowerInvariant(); cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control media-table-read on|off: whether readers use the media table (default off: 0.13.36 read behaviour).</summary>
    public static async Task<ControlFile> SetMediaTableReadAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (!value.Equals("on", StringComparison.OrdinalIgnoreCase) && !value.Equals("off", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("media-table-read must be on or off");
        cur.MediaTableRead = value.ToLowerInvariant(); cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control classify on|off: whether classify is seeded and claimed (default off).</summary>
    public static async Task<ControlFile> SetClassifyAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (!value.Equals("on", StringComparison.OrdinalIgnoreCase) && !value.Equals("off", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("classify must be on or off");
        cur.Classify = value.ToLowerInvariant(); cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control dynamic-refresh on|off: whether the download service seeds refreshes of dynamic-schedule sources (default off).</summary>
    public static async Task<ControlFile> SetDynamicRefreshAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (!value.Equals("on", StringComparison.OrdinalIgnoreCase) && !value.Equals("off", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("dynamic-refresh must be on or off");
        cur.DynamicRefresh = value.ToLowerInvariant(); cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control --max-per-ip N|off: the per-IP download cap (downloads.maxPerIp); off removes it. Everything else in the file stays.</summary>
    /// <summary>0.13.76: indexnode control --youtube-gap N|off: the minimum seconds between one node's YouTube job starts (downloads.youtubeGapSeconds). Everything else in the file stays.</summary>
    /// <summary>0.13.79: indexnode control --video-codec h264|vp9|av01|default: the codec downloads prefer (downloads.videoCodec). Everything else in the file stays.</summary>
    public static async Task<ControlFile> SetVideoCodecAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var codec = YtDlp.NormalizeCodec(value);
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        cur.Downloads ??= new DownloadsControl(); cur.Downloads.VideoCodec = codec;
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>0.13.128: indexnode control download-source walk|queue: the order the download service hands work out in (downloads.source). Everything else in the file stays.</summary>
    public static async Task<ControlFile> SetDownloadSourceAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        value = value.ToLowerInvariant(); if (value is not (SourceWalk.Mode or SourceWalk.Queue)) throw new ArgumentException("download-source must be walk or queue");
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        cur.Downloads ??= new DownloadsControl(); cur.Downloads.Source = value == SourceWalk.Mode ? value : null; if (cur.Downloads.Empty) cur.Downloads = null;
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    public static async Task<ControlFile> SetYoutubeGapAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        int? gap = value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : int.TryParse(value, out var n) && n > 0 ? n : throw new ArgumentException("--youtube-gap must be a positive number of seconds or off");
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        cur.Downloads ??= new DownloadsControl(); cur.Downloads.YoutubeGapSeconds = gap; if (cur.Downloads.Empty) cur.Downloads = null;
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    public static async Task<ControlFile> SetMaxPerIpAsync(IStore store, Paths paths, string value, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        if (value.Equals("off", StringComparison.OrdinalIgnoreCase) || value == "0") { if (cur.Downloads != null) { cur.Downloads.MaxPerIp = null; if (cur.Downloads.Empty) cur.Downloads = null; } }
        else if (int.TryParse(value, out var n) && n > 0) { cur.Downloads ??= new DownloadsControl(); cur.Downloads.MaxPerIp = n; }
        else throw new ArgumentException("--max-per-ip must be a positive number or off");
        cur.V = 1; cur.ChangedAt = Protocol.NowUtc(); cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }

    /// <summary>indexnode control run|drain|stop [--stage S] [--message M]</summary>
    public static async Task<ControlFile> WriteAsync(IStore store, Paths paths, string level, string? stage, string? message, string changedBy, CancellationToken ct)
    {
        var cur = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data);
        cur.V = 1;
        if (stage != null) stage = Protocol.CanonicalStage(stage); // the old "watch" is the refresh stage
        if (stage == null)
        {
            cur.Mode = level;
            cur.Stages = new() { ["download"] = "run", ["process"] = "run", ["refresh"] = "run" }; // a global setting replaces per-stage overrides
        }
        else
        {
            cur.Stages ??= new() { ["download"] = "run", ["process"] = "run", ["refresh"] = "run" };
            if (stage == "refresh") cur.Stages.Remove("watch"); // an old key would be shadowed by the new one
            cur.Stages[stage] = level;
        }
        if (message != null) cur.Message = message;
        cur.ChangedAt = Protocol.NowUtc();
        cur.ChangedBy = changedBy;
        await store.PutAsync(paths.Control, cur.ToBytes(), null, null, false, ct); await AnnounceAsync(store, paths, changedBy, ct);
        return cur;
    }
}

