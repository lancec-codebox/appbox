using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace IndexNode;

/// <summary>0.13.18: thrown by a store call when the storage budget is used up (the node's breaker is open, or the step's own budget is spent). The step fails as a normal failure and is retried later.</summary>
public sealed class StorageBudgetExceeded(string message) : InvalidOperationException(message)
{
    /// <summary>0.13.66: the node-wide breaker was open (its per-minute window), not this step's own budget: the job did nothing wrong and is only paused.</summary>
    public bool NodeWide { get; init; }
    /// <summary>0.13.212: this is a step overflow (max-per-step). The step is stopped, but it is no failure of the job: the job is paused like a rate trip (no attempt counted).</summary>
    public bool StepOverflow { get; init; }
    /// <summary>True when the job is to be paused, not failed: a node-wide breaker or a step overflow.</summary>
    public bool Pauses => NodeWide || StepOverflow;
    /// <summary>The node-wide trip inside <paramref name="e"/> (itself, or one wrapped by an AggregateException or as an inner exception), or null.</summary>
    public static StorageBudgetExceeded? NodeWideIn(Exception? e)
    {
        for (int i = 0; e != null && i < 8; i++)
        {
            if (e is StorageBudgetExceeded { Pauses: true } s) return s;
            if (e is AggregateException a) { var f = a.Flatten().InnerExceptions.Select(NodeWideIn).FirstOrDefault(x => x != null); if (f != null) return f; }
            e = e.InnerException;
        }
        return null;
    }
}

/// <summary>0.13.18: one line of the per-site table.</summary>
/// <summary>One line of the per-site table. <c>Failed</c> counts real failures (404, 409, 412 ...); <c>NotModified</c> counts 304s of conditional reads, which are successes (not in <c>Failed</c>, not in the breaker). <c>Blobs</c>: distinct blobs behind the row in the breaker's one-minute window (0 = not tracked, e.g. the all-time table).</summary>
public sealed record SiteRow(string Site, string Op, long Count, long Failed, string? Example, long NotModified = 0, int Blobs = 0);

/// <summary>0.13.18 settings (config storage.*). Defaults (0.13.26, the normal budget is low: a 2-lane processor measured a median of ~41 ops/min): warn 150 / max 200 per minute, 1,000 per step, 100 failures per minute, 5 minutes cooldown. One-off commands widen it with --storage-max N.</summary>
public sealed class StorageLimits
{
    /// <summary>0.13.30: the per-minute cap is per lane (config storage.max-per-min-per-lane); the node's cap is this times its lanes. A 2-lane node may do 400 a minute.</summary>
    public int MaxPerMinPerLane { get; set; } = 200;
    /// <summary>The lanes of the node (set by the engine): the node-wide cap is MaxPerMinPerLane x Lanes.</summary>
    public int Lanes { get; set; } = 1;
    public int MaxPerMin { get => MaxPerMinPerLane * Math.Max(1, Lanes); set => MaxPerMinPerLane = Math.Max(1, (value + Math.Max(1, Lanes) - 1) / Math.Max(1, Lanes)); }
    int? warn; /// <summary>Warn at 75% of the node-wide cap unless set.</summary>
    public int WarnPerMin { get => warn ?? MaxPerMin * 3 / 4; set => warn = value; }
    /// <summary>0.13.30: a hard limit on the store ops of ONE job step (storage.max-per-step): the runaway signal. Over it the step fails Transient with the per-site report and the node stops claiming.</summary>
    public int MaxPerStep { get; set; } = 25;
    /// <summary>Named larger limits for singleton builds that legitimately read many files (stage name -> ops).</summary>
    public Dictionary<string, int> StepLimits { get; set; } = new() { ["actors-index"] = 250, ["search-index"] = 400, ["process"] = 150, ["availability"] = 12000 /* 0.13.103: the daily sweep's first run reads every downloaded video's info.json once (about 5,500 on 2026-11-29), then writes a state blob per newly unavailable video */,
        // 0.13.41: every stage that loads the search index or fetches one file per candidate / per output has its own budget (a cold node's first job of each tripped the default 25, one stage at a time, on 2026-11-24):
        // check = the pre-check alone (search index version + one frames file per uncached candidate); download and sample write their outputs (20 and 17 ops measured live); describe and translate read three or four stage zips and write one
        ["check"] = 80, ["search"] = 1000 /* 0.13.58: one screenshot search opens the uploads behind its top centers (about 200 for 300 centers): one whole GET each when not on local disk, or two or three range reads each in ranged mode. It used to run under the default 25 and answered 503 as soon as the index had grown past the local copy */, ["download"] = 60, ["sample"] = 40, ["describe"] = 80, ["translate"] = 80, ["actors"] = 135 /* 0.13.53 (owner, 2026-11-25: "you can triple the limit for the actor step"): 45 was too small when many earlier uploads have no units yet. On 2026-11-24, after 60 uploads were released from AI holds at once, a job read about 6 things for each of 16 such predecessors (96 ops), failed, paused its box for 5 minutes and was retried on a box with an empty cache: 50 failures in an hour and processing down to 17 claims. 0.13.40: a node's FIRST actors job also loads the actor index (4 files + up to 8 ranges of vec.f16: 12 ops) on top of its own 12-17; it tripped the default 25 on a cold node (live 2026-11-24) */, ["group"] = 250 /* 0.13.138 (owner, 2026-12-02: "up the stage operation cap for the gpu processing nodes"): the group step's pre-check fetches one search frames file per candidate (35 and more per upload on a fresh T4 with a cold frames cache) and tripped 80 on all eight T4s in their first half hour */ /* 0.13.40: the group step reads the search index version and ONE whole frames file per candidate upload the node has not cached yet (19 on a cold node, live 2026-11-24); it ran under the default 25 */, ["process:frames"] = 80, ["process:sscd"] = 60, ["process:centers"] = 50, ["process:thumbs"] = 60, ["process:transcribe"] = 60, ["process:ocrsubs"] = 60, ["process:cast"] = 60, ["process:sync"] = 60 /* 0.13.55: 40 could never pass on a box that takes an upload over (it opens the 9 stage zips from the store: 36 ops before it starts); LF7UxskYgAM failed 3 times on it, 2026-11-25 */, ["process:describe"] = 40, ["process:translate"] = 40 };   // 0.13.32: "process" = the claim outside its steps (pre-check, listings, queue lines); "process:<step>" = each step's own budget (sum of the standard steps 410, a measured full job was about 221 live)
    public int StepLimitFor(string? stage) => stage != null && StepLimits.TryGetValue(stage, out var n) ? n : MaxPerStep;
    public int MaxFailuresPerMin { get; set; } = 100;
    /// <summary>0.13.212: lost optimistic races (every "?412" and claim-race "?409") a rolling minute may hold before the node opens its breaker. Races are expected, so this is generous (300): only a runaway loop reaches it.</summary>
    public int MaxRacedPerMin { get; set; } = 300;
    public TimeSpan Cooldown { get; set; } = TimeSpan.FromMinutes(5);

    public StorageLimits Clone() => new() { MaxPerMinPerLane = MaxPerMinPerLane, Lanes = Lanes, warn = warn, MaxPerStep = MaxPerStep, StepLimits = new(StepLimits), MaxFailuresPerMin = MaxFailuresPerMin, MaxRacedPerMin = MaxRacedPerMin, Cooldown = Cooldown };
    /// <summary>0.13.155: puts the fields set in <paramref name="c"/> over these (Lanes must already be right: a node-wide cap is split over them). A cap set without a warning level puts the warning back at 75%.</summary>
    public StorageLimits With(StorageLimitsControl? c)
    {
        if (c == null) return this;
        if (c.MaxPerMinPerLane is int pl && pl > 0) MaxPerMinPerLane = pl;
        if (c.MaxPerMin is int m && m > 0) MaxPerMin = m;
        if (c.WarnPerMin is int w && w > 0) warn = w; else if (c.MaxPerMin is > 0 || c.MaxPerMinPerLane is > 0) warn = null;
        if (c.MaxPerStep is int s && s > 0) MaxPerStep = s;
        if (c.MaxFailuresPerMin is int f && f > 0) MaxFailuresPerMin = f;
        if (c.Steps != null) foreach (var kv in c.Steps) if (kv.Value > 0) StepLimits[kv.Key] = kv.Value;
        return this;
    }
}

/// <summary>0.13.18: the store-layer meter and circuit breaker. Every store call is counted per call site (the first frame outside the storage layer: member, file, line) and per op type
/// (get, range, head, list, put, append, delete, lease, meta), with its failures (404, 409, 412, 304) counted apart. A sliding one-minute window trips the breaker at max-per-min total ops or
/// max-failures-per-min failures: new claims stop and the next store call throws <see cref="StorageBudgetExceeded"/> with the top sites; it closes after the cooldown. A step scope (see <see cref="BeginStep"/>)
/// has its own budget and its own table. A 404 is remembered (<see cref="NegativeCache"/>).</summary>
public sealed class StoreMeter
{
    public static StoreMeter Current { get; set; } = new();
    StorageLimits limits = new();
    /// <summary>The limits in force. Setting them makes them the node's own (config) limits that control.json's live limits are laid over.</summary>
    public StorageLimits Limits { get => limits; set { lock (gate) { limits = value; baseLimits = null; } } }
    StorageLimits? baseLimits; StorageLimitsControl? ctlAll, ctlNode; string? ctlLine;
    /// <summary>0.13.155: lays control.json's live limits (global, then this node's) over the node's own limits; null for both goes back to the node's own. Steps already running keep the step limit they started with.</summary>
    public void ApplyControl(StorageLimitsControl? all, StorageLimitsControl? node) { lock (gate) { baseLimits ??= limits.Clone(); ctlAll = all; ctlNode = node; Rebuild(); } }
    /// <summary>The node's lanes (the per-minute cap is per lane); a node-wide cap from control.json is split over them again.</summary>
    public void SetLanes(int lanes) { lock (gate) { limits.Lanes = lanes; if (baseLimits != null) { baseLimits.Lanes = lanes; Rebuild(); } } }
    void Rebuild()
    {
        var l = baseLimits!.Clone(); l.Lanes = limits.Lanes; l.With(ctlAll).With(ctlNode);
        limits = l;
        var steps = ((IEnumerable<string>?)ctlAll?.Steps?.Keys ?? []).Concat((IEnumerable<string>?)ctlNode?.Steps?.Keys ?? []).Distinct().Order(StringComparer.Ordinal).Select(k => $"{k} {l.StepLimitFor(k)}");
        var line = ctlAll is null or { Empty: true } && ctlNode is null or { Empty: true } ? null
            : $"max-per-min {l.MaxPerMin} ({l.MaxPerMinPerLane} a lane x {l.Lanes}), warn {l.WarnPerMin}, max-per-step {l.MaxPerStep}, max-failures-per-min {l.MaxFailuresPerMin}" + (steps.Any() ? ", steps " + string.Join(", ", steps) : "");
        if (line == ctlLine) return;
        Log.Info(line == null ? $"storage: limits from the node's config again (max-per-min {l.MaxPerMin})" : $"storage: limits from control.json: {line}");
        ctlLine = line;
    }
    /// <summary>--storage-max N of a write-free command: the whole command may make at most N store ops (0 = no limit).</summary>
    public int CliMax { get; set; }
    readonly Func<DateTimeOffset> now;
    readonly object gate = new();
    readonly ConcurrentDictionary<(string Site, string Op), Cell> total = new();
    readonly Queue<(long Tick, bool Failed, string Site, string Op, string? Name)> window = new();
    DateTimeOffset? stepHaltAt; string? stepHaltMessage; StepHaltInfo? stepHaltNow; string tripKind = "rate";
    readonly Queue<(long Tick, string Site, string Op, string? Name)> raced = new();
    readonly List<StepHaltRecord> haltLog = new(); readonly List<BreakerTripRecord> tripLog = new();
    long retried, stepOverflows;
    /// <summary>0.13.212: store requests sent again after a 5xx / 429 / connection error or a failed Put Block. They count once, as the logical op, toward the step and the minute window.</summary>
    public long Retried => Interlocked.Read(ref retried);
    /// <summary>Step overflows seen, including the ones while a halt was already running (those do not extend it).</summary>
    public long StepOverflows => Interlocked.Read(ref stepOverflows);
    int winOps, winFails; long lastWarnMin = -1; DateTimeOffset? trippedAt; string? tripMessage;
    public StoreMeter(Func<DateTimeOffset>? clock = null) { now = clock ?? (() => DateTimeOffset.UtcNow); }

    sealed class Cell { public long Count, Failed, NotModified; public string? Example; readonly HashSet<string> names = new(); public void Seen(string? n) { if (n == null) return; lock (names) if (names.Count < 1000) names.Add(n); } public int Blobs { get { lock (names) return names.Count; } } }
    /// <summary>One full stack sample per call site, refreshed at most once a minute (what the breaker logs on a warn or a trip).</summary>
    readonly ConcurrentDictionary<string, (DateTimeOffset At, string Stack)> samples = new();
    public static readonly TimeSpan SampleEvery = TimeSpan.FromMinutes(1);

    // ------------------------------------------------------------ the step scope
    sealed class StepScope { public string? Stage, Upload; public long Ops; public int Max; public ConcurrentDictionary<(string, string), Cell> Cells = new(); public string? Tripped; }
    static readonly AsyncLocal<StepScope?> step = new();
    /// <summary>Starts a per-step budget for everything this async flow does (a claimed step). Dispose ends it. maxOps 0 = the limit from <see cref="Limits"/>.</summary>
    public IDisposable BeginStep(int maxOps = 0, string? label = null, string? stage = null, string? upload = null) { var prev = step.Value; var sc = new StepScope { Max = maxOps > 0 ? maxOps : Limits.MaxPerStep, Stage = stage ?? StageOf(label) ?? prev?.Stage, Upload = upload ?? prev?.Upload }; step.Value = sc; return new End(prev, sc, label); }
    /// <summary>"[sample#1] id" gives "sample"; "[process:frames#2] id" gives "process:frames".</summary>
    static string? StageOf(string? label) { if (label == null || label.Length < 3 || label[0] != '[') return null; var e = label.IndexOfAny(['#', ']']); return e > 1 ? label[1..e] : null; }
    /// <summary>Root storage proxy: the pipeline stage of the step this async flow is in (null outside a step). Sent to the proxy as X-Stage on every store and table request.</summary>
    public static string? CurrentStage => step.Value?.Stage;
    /// <summary>The upload (job id) of the step this async flow is in, sent as X-Upload.</summary>
    public static string? CurrentUpload => step.Value?.Upload;
    /// <summary>Root storage proxy: true when the store's base address is a loopback address (the proxy is the breaker): the node's own per-minute window and failure breaker are off. The per-step budget stays.</summary>
    public bool ProxyIsBreaker { get; set; }
    /// <summary>Sets the X-Stage and X-Upload headers from the ambient step scope (nothing when there is none).</summary>
    public static void Attribute(HttpRequestMessage r)
    {
        if (step.Value is not { } s) return;
        if (!string.IsNullOrEmpty(s.Stage)) r.Headers.TryAddWithoutValidation("X-Stage", s.Stage);
        if (!string.IsNullOrEmpty(s.Upload)) r.Headers.TryAddWithoutValidation("X-Upload", s.Upload);
    }
    /// <summary>True for http(s)://127.x, ::1 or localhost.</summary>
    public static bool IsLoopback(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host == "localhost");
    sealed class End(StepScope? prev, StepScope sc, string? label) : IDisposable
    {
        public void Dispose()
        {
            step.Value = prev;
            if (label != null && sc.Ops > 0) Log.Info($"{label}: {sc.Ops} store ops ({sc.Cells.Values.Sum(x => x.Failed)} failed); top sites: {Top(Rows(sc.Cells), 5)}{FailedText(Rows(sc.Cells))}");
        }
    }
    /// <summary>0.13.88: everything inside the scope is outside the current step's budget (a cache fill such as the frame codes log's re-sync); the per-minute
    /// window and the totals still count every op.</summary>
    public IDisposable OutsideStep() { var prev = step.Value; step.Value = null; return new Restore(prev); }
    sealed class Restore(StepScope? prev) : IDisposable { public void Dispose() => step.Value = prev; }
    /// <summary>The ops of the current step so far (0 outside a step scope).</summary>
    public long StepOps => step.Value?.Ops ?? 0;
    public IReadOnlyList<SiteRow> StepTable() => Rows(step.Value?.Cells);

    // ------------------------------------------------------------ the call site
    /// <summary>Type names of helpers that many callers share: a site that starts in one of them also names its callers.</summary>
    static readonly HashSet<string> SharedHelpers = new(StringComparer.Ordinal) { "VideoJson", "FramesReader", "CentersBlob", "CentersFile", "Catalog", "CatalogBuild", "ZipOpen", "FramesFile" };
    /// <summary>0.13.22: the call chain outside the storage layer, "A.m (A.cs:1) <- B.n (B.cs:2) <- ...": the first frame, and while the frame just taken is a shared helper (<see cref="SharedHelpers"/>) its caller too, up to 3 frames. An explicit tag (<see cref="Tag"/>) wins.</summary>
    public static string SiteOf([CallerMemberName] string? _ = null) => tag.Value is { } t ? t : SiteFrom(new System.Diagnostics.StackTrace(2, true));
    public static string SiteFrom(System.Diagnostics.StackTrace st)
    {
        var labels = new List<string>(3); string? curTop = null;
        for (int i = 0; i < st.FrameCount; i++)
        {
            var f = st.GetFrame(i); var m = f?.GetMethod(); var type = m?.DeclaringType; if (m == null || type == null) continue;
            var ns = type.FullName ?? "";
            if (type == typeof(StoreMeter) || ns.StartsWith("System.", StringComparison.Ordinal) || ns.StartsWith("Microsoft.", StringComparison.Ordinal)) continue;
            // the storage plumbing is not a call site: the caller of the store is
            if (IsPlumbing(type)) continue;
            var rt = type; while (rt.DeclaringType != null) rt = rt.DeclaringType; var top = rt.Name;
            if (top == curTop) continue;   // another frame of the helper already taken (an overload, its async state machine): the chain goes on with ITS caller
            var file = f!.GetFileName(); var name = type.DeclaringType != null && type.Name.StartsWith('<') ? rt.Name : type.Name;
            var member = m.Name; if (type.Name.StartsWith('<')) { var s = type.Name; var a = s.IndexOf('<') + 1; var b = s.IndexOf('>'); if (b > a) member = s[a..b]; }
            labels.Add($"{name}.{member}" + (file != null ? $" ({Path.GetFileName(file)}:{f.GetFileLineNumber()})" : ""));
            curTop = top;
            if (labels.Count >= 3 || !SharedHelpers.Contains(top)) break;
        }
        return labels.Count == 0 ? "(unknown)" : string.Join(" <- ", labels);
    }
    static bool IsPlumbing(Type t) { var n = t.FullName ?? ""; var top = t; while (top.DeclaringType != null) top = top.DeclaringType; var tn = top.Name; /* 0.13.212: the root type, however deep a compiler closure or state machine is nested */ return tn is "RestStore" or "LocalCacheStore" or "StageZipStore" or "RecordingStore" or "RedirectStore" or "SplitStore" or "MeteredStore" or "GhostSafeRead" or "NexisAccess" or "RestGhostBlob" or "ZipOpen" && n.Length > 0; }
    static readonly AsyncLocal<string?> tag = new();
    /// <summary>An explicit call-site tag for everything inside the scope (for a helper that many callers share).</summary>
    public static IDisposable Tag(string site) { var prev = tag.Value; tag.Value = site; return new TagEnd(prev); }
    sealed class TagEnd(string? prev) : IDisposable { public void Dispose() => tag.Value = prev; }

    // ------------------------------------------------------------ counting and the breaker
    long Minute() => now().ToUnixTimeSeconds();
    void Roll(long nowSec) { while (raced.Count > 0 && raced.Peek().Tick <= nowSec - 60) raced.Dequeue(); while (window.Count > 0 && window.Peek().Tick <= nowSec - 60) { var o = window.Dequeue(); if (o.Failed) winFails--; else winOps--; } }

    /// <summary>Called before a store call: throws when the breaker is open or the step's budget is spent; otherwise counts the op and returns the site. <paramref name="name"/> is only for the example.</summary>
    public string Before(string op, string? name) => Before(op, name, null);
    /// <summary>A diagnostic hook: every counted op (site, op, name), in order; set by `process --trace`.</summary>
    public Action<string, string, string?>? Trace { get; set; }
    public string Before(string op, string? name, string? site)
    {
        bool computed = site == null; site ??= SiteOf();
        Trace?.Invoke(site, op, name);
        if (computed) Sample(site);
        var sc = step.Value;
        lock (gate)
        {
            var sec = Minute(); Roll(sec);
            if (bypass.Value > 0) { Count(total, site, op, name, false); window.Enqueue((sec, false, site, op, name)); winOps++; return site; }   // 0.13.212: the node's own registry write: counted, never refused (one op)
            if (ProxyIsBreaker) { Count(total, site, op, name, false); if (sc != null) { if (sc.Tripped != null) throw new StorageBudgetExceeded(sc.Tripped); if (sc.Ops >= sc.Max) { sc.Tripped = $"storage: this step made {sc.Ops} store ops (max-per-step {sc.Max}). Top sites: {Top(Rows(sc.Cells), 5, true)}"; throw new StorageBudgetExceeded(sc.Tripped); } sc.Ops++; Count(sc.Cells, site, op, name, false); } return site; }
            if (trippedAt is { } t)
            {
                if (now() - t >= Limits.Cooldown) { CloseTrip(); trippedAt = null; window.Clear(); raced.Clear(); winOps = winFails = 0; Log.Info($"storage: the breaker closed after {Limits.Cooldown.TotalMinutes:0.#} min"); tripMessage = null; }
                else throw new StorageBudgetExceeded(tripMessage ?? "storage breaker open") { NodeWide = true };
            }
            if (CliMax > 0 && Total >= CliMax) throw new StorageBudgetExceeded($"storage: --storage-max {CliMax} reached. Top sites: {Top(Table(), 5)}");
            if (sc != null && sc.Tripped != null) throw new StorageBudgetExceeded(sc.Tripped) { StepOverflow = true };
            if (sc != null && sc.Ops >= sc.Max)
            {
                var topSites = Top(Rows(sc.Cells), 5, true);
                sc.Tripped = $"storage: this step made {sc.Ops} store ops (max-per-step {sc.Max}). Top sites: {topSites}";
                Interlocked.Increment(ref stepOverflows); ExpireHalt();
                if (stepHaltAt == null)
                {   // 0.13.212: the halt lasts one cooldown from the FIRST overflow; later overflows while it runs do not move it
                    stepHaltAt = now(); var until = Protocol.Utc(now() + Limits.Cooldown);
                    stepHaltMessage = $"storage: a step made {sc.Ops} store ops (max-per-step {sc.Max}); the node stops claiming for {Limits.Cooldown.TotalMinutes:0.#} min. Top sites: {topSites}";   // 0.13.30: the node stops claiming (store calls stay open, so the step's failure line can still be written)
                    stepHaltNow = new StepHaltInfo { Reason = stepHaltMessage, Stage = sc.Stage, Ops = sc.Ops, Limit = sc.Max, Until = until };
                    Push(haltLog, new StepHaltRecord { At = Protocol.NowUtc(), Stage = sc.Stage, Ops = sc.Ops, Limit = sc.Max, TopSites = topSites });
                    Push(tripLog, new BreakerTripRecord { Kind = "step", Reason = $"{sc.Stage} {sc.Ops}/{sc.Max} store ops in one step", OpenedAt = Protocol.NowUtc() });
                    Log.Info(stepHaltMessage);
                }
                else Log.Info($"storage: another step overflowed ({sc.Stage} {sc.Ops}/{sc.Max}) while the halt ending {stepHaltNow?.Until} runs: the halt is not extended. Top sites: {topSites}");
                throw new StorageBudgetExceeded(sc.Tripped) { StepOverflow = true };
            }
            Count(total, site, op, name, false); if (sc != null) { sc.Ops++; Count(sc.Cells, site, op, name, false); }
            // 0.13.41: a step whose OWN budget is at least a lane's per-minute allowance (the singleton index builds: 250 and 400) is bounded by that budget and is not counted in the per-minute window:
            // on a one-lane node (200/min) an actors-index build, a search-index build and three jobs in the first minute opened the breaker although every one was inside its budget
            if (sc != null && sc.Max >= Limits.MaxPerMinPerLane) return site;
            window.Enqueue((sec, false, site, op, name)); winOps++;
            if (winOps >= Limits.MaxPerMin) Trip($"{winOps} store ops in the last minute (max-per-min {Limits.MaxPerMin})");
            else if (winOps >= Limits.WarnPerMin && sec / 60 != lastWarnMin) { lastWarnMin = sec / 60; { var wr = WindowRows(); Log.Info($"storage: {winOps} ops in the last minute (warn {Limits.WarnPerMin}). Top sites: {Top(wr, 5, true)}\n{Stacks(wr, 3)}"); } }
        }
        return site;
    }

    /// <summary>
    /// Records an answer that was not a plain success, with the blob name as an example. 0.13.22: a 304 is a SUCCESS (own column, row "get!304", never in the failure breaker).
    /// 0.13.212: expected answers are no failures. A 404 on an existence probe (get, head, tags, lease) is listed as "op?404" (as under <see cref="ExpectAbsent"/>), a 412 (a lost optimistic race: conditional put,
    /// SetTagsIf, append position, ranged read with If-Match, block-list commit) as "op?412", and a claim-race 409 as "op?code". They stay in the op totals and the per-site table, are counted as RACED (every ?412 and ?409)
    /// and have their own, generous breaker (<see cref="StorageLimits.MaxRacedPerMin"/>). A 404 where the blob must exist (a put, a block list after a put, a range after a list, any read inside <see cref="ExpectPresent"/>),
    /// and every other 409, stay real failures ("op!status", in Failed and the failure breaker).
    /// </summary>
    public void Failed(string site, string op, string? name, int status)
    {
        var sc = step.Value;
        lock (gate)
        {
            if (status == 304) { CountNotModified(total, site, op, name); if (sc != null) CountNotModified(sc.Cells, site, op, name); return; }
            if (ProxyIsBreaker) { Count(total, site, op + "!" + status, name, true); if (sc != null) Count(sc.Cells, site, op + "!" + status, name, true); return; }
            bool expected404 = status == 404 && (expectAbsent.Value > 0 || (expectPresent.Value == 0 && op is "head" or "get" or "tags" or "lease"));
            bool race409 = status == 409 && expectRace.Value > 0 && (op.Contains("[BlobAlreadyExists]") || op.Contains("[LeaseAlreadyPresent]"));
            if (expected404 || status == 412 || race409)
            {
                var rop = race409 ? op.Replace("[", "?").TrimEnd(']') : op + "?" + status;
                Count(total, site, rop, name, false); if (sc != null) Count(sc.Cells, site, rop, name, false);
                if (status != 404)
                {   // a lost race: counted apart, with its own breaker
                    var sec0 = Minute(); Roll(sec0); racedTotal++; raced.Enqueue((sec0, site, rop, name));
                    if (trippedAt == null && raced.Count >= Limits.MaxRacedPerMin) Trip($"{raced.Count} lost races (412/409) in the last minute (max-raced-per-min {Limits.MaxRacedPerMin}); racing sites: {Top(RacedRows(), 5, true)}", RacedRows(), "raced");
                }
                return;
            }
            var sec = Minute(); Roll(sec);
            Count(total, site, op + "!" + status, name, true); if (sc != null) Count(sc.Cells, site, op + "!" + status, name, true);
            window.Enqueue((sec, true, site, op + "!" + status, name)); winFails++;
            if (trippedAt == null && winFails >= Limits.MaxFailuresPerMin) { var wr = WindowRows(); Trip($"{winFails} failed store ops in the last minute (max-failures-per-min {Limits.MaxFailuresPerMin}; 304 not-modified answers and expected 404/412 answers are not failures); failing sites: {Top(wr.Where(r => r.Op.Contains('!')).ToList(), 5, true)}", wr.Where(r => r.Op.Contains('!')).ToList()); }
        }
    }
    long racedTotal;
    /// <summary>Lost races (every "?412" and claim-race "?409") since start.</summary>
    public long TotalRaced { get { lock (gate) return racedTotal; } }
    List<SiteRow> RacedRows() => raced.GroupBy(o => (o.Site, o.Op)).Select(g => new SiteRow(g.Key.Site, g.Key.Op, g.Count(), 0, g.Select(x => x.Name).FirstOrDefault(n => n != null), 0, g.Select(x => x.Name).Where(n => n != null).Distinct().Count())).OrderByDescending(r => r.Count).ToList();

    /// <summary>One store request sent again (5xx, 429, a connection error, a failed Put Block): counted here, not as another op toward the step or the minute window.</summary>
    public void Retry() => Interlocked.Increment(ref retried);
    /// <summary>The call site of whoever is calling the store now (for a resend whose first send already named it).</summary>
    public string SiteOfCaller() => SiteOf();

    static readonly AsyncLocal<int> bypass = new(), expectPresent = new();
    /// <summary>0.13.212: inside this scope store calls are counted but never refused by the breaker or the step budget. Only for the node's own registry write (one op), so a node with an open rate breaker still reports it.</summary>
    public static IDisposable BypassBreaker() { bypass.Value++; return new Release(() => bypass.Value--); }
    /// <summary>0.13.212: inside this scope a 404 on a get / head / tags / lease is a REAL failure ("op!404"): the caller knows the blob must exist.</summary>
    public static IDisposable ExpectPresent() { expectPresent.Value++; return new Release(() => expectPresent.Value--); }
    sealed class Release(Action a) : IDisposable { bool done; public void Dispose() { if (!done) { done = true; a(); } } }

    /// <summary>0.13.175: waits (instead of failing) until the one-minute window has room for one more op below the warn level (75% of max-per-min), so a step that reads many files (the actors stage's predecessor and index reads) is paced under the node's limit and leaves room for the other lanes. Logs one line per wait. Returns at once when the window has room, when the step's own budget keeps it out of the window, or when the breaker is open (the call then fails as before).</summary>
    public async Task PaceAsync(string why, CancellationToken ct, System.Runtime.CompilerServices.StrongBox<bool>? once = null)
    {
        bool logged = once?.Value ?? false; var t0 = now();
        while (true)
        {
            TimeSpan wait;
            lock (gate)
            {
                var sec = Minute(); Roll(sec);
                if (trippedAt != null || window.Count == 0) return;
                if (step.Value is { } sc && sc.Max >= Limits.MaxPerMinPerLane) return;
                var room = Math.Max(1, Limits.WarnPerMin - 1);
                if (winOps < room) return;
                var oldest = window.Peek().Tick; wait = TimeSpan.FromSeconds(Math.Max(1, oldest + 61 - sec));
                if (!logged) { logged = true; if (once != null) once.Value = true; _ = t0; Log.Info($"storage: {why}: {winOps} ops in the last minute (pace at {room}, max-per-min {Limits.MaxPerMin}); waiting {wait.TotalSeconds:0} s for the window"); }
            }
            await Task.Delay(wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1), ct);   // re-check each second: the window rolls op by op
        }
    }

      static readonly AsyncLocal<int> expectRace = new();
      /// <summary>2026-12-12: inside this scope a 409 BlobAlreadyExists (the create-only put of a claim's active marker, which a lapsed one already holds) or LeaseAlreadyPresent (another lane took the lease first) is an expected lost race: it stays in the op totals, is listed as "op?code", and never counts toward the failure breaker. Every other 409 (and 412) is still a failure.</summary>
      public static IDisposable ExpectClaimRace() { expectRace.Value++; return new RaceScope(); }
      sealed class RaceScope : IDisposable { bool done; public void Dispose() { if (!done) { done = true; expectRace.Value--; } } }
    static readonly AsyncLocal<int> expectAbsent = new();
    /// <summary>0.13.174: inside this scope a 404 is an expected absence (a probe for a file that may well not exist, e.g. a predecessor's actor units file): it is listed as "op?404" and never counts toward the failure breaker.</summary>
    public static IDisposable ExpectAbsent() { expectAbsent.Value++; return new Scope(); }
    sealed class Scope : IDisposable { bool done; public void Dispose() { if (!done) { done = true; expectAbsent.Value--; } } }

    void Sample(string site)
    {
        var n = now();
        if (samples.TryGetValue(site, out var s) && n - s.At < SampleEvery) return;
        var lines = new System.Diagnostics.StackTrace(true).ToString().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.Contains(" IndexNode.StoreMeter.") && !l.TrimStart().StartsWith("at System.", StringComparison.Ordinal)).Take(25);
        samples[site] = (n, string.Join("\n", lines));
    }
    /// <summary>The sampled stacks of the top <paramref name="n"/> sites (at most one sample a minute each).</summary>
    string Stacks(IReadOnlyList<SiteRow> rows, int n) => string.Join("\n", rows.Select(r => r.Site).Distinct().Take(n).Select(s => samples.TryGetValue(s, out var x) ? $"  stack of {s} (sampled {x.At:HH:mm:ss}):\n{string.Join("\n", x.Stack.Split('\n').Select(l => "    " + l.TrimStart()))}" : $"  {s}: no stack sampled"));

    const int KeepRecords = 20;
    static void Push<T>(List<T> l, T x) { l.Add(x); if (l.Count > KeepRecords) l.RemoveAt(0); }
    /// <summary>Ends a step halt whose cooldown has passed (caller holds the gate).</summary>
    void ExpireHalt()
    {
        if (stepHaltAt is { } sh && now() - sh >= Limits.Cooldown)
        {
            stepHaltAt = null; stepHaltMessage = null; stepHaltNow = null;
            if (tripLog.LastOrDefault(r => r.Kind == "step" && r.ClosedAt == null) is { } r) r.ClosedAt = Protocol.NowUtc();
        }
    }
    /// <summary>Marks the open rate / ops / raced trip closed in the trip log (caller holds the gate).</summary>
    void CloseTrip() { if (tripLog.LastOrDefault(r => r.Kind != "step" && r.ClosedAt == null) is { } r) r.ClosedAt = Protocol.NowUtc(); }
    void Trip(string why, IReadOnlyList<SiteRow>? rows = null, string? kind = null)
    {
        if (trippedAt != null) return;
        var wr = rows ?? WindowRows();
        tripKind = kind ?? (why.Contains("ops in the last minute") && !why.Contains("failed") ? "ops" : "rate");
        Push(tripLog, new BreakerTripRecord { Kind = tripKind, Reason = why, OpenedAt = Protocol.NowUtc() });
        trippedAt = now(); tripMessage = $"storage breaker OPEN: {why}. Top sites: {Top(wr, 5, true)}. It closes after {Limits.Cooldown.TotalMinutes:0.#} min.";
        Log.Info(tripMessage + "\n" + Stacks(wr, 3));
    }

    static void Count(ConcurrentDictionary<(string, string), Cell> d, string site, string op, string? name, bool failed)
    {
        var c = d.GetOrAdd((site, op), _ => new Cell()); Interlocked.Increment(ref c.Count); if (failed) Interlocked.Increment(ref c.Failed); c.Example ??= name; c.Seen(name);
    }
    static void CountNotModified(ConcurrentDictionary<(string, string), Cell> d, string site, string op, string? name)
    {
        var c = d.GetOrAdd((site, op + "!304"), _ => new Cell()); Interlocked.Increment(ref c.Count); Interlocked.Increment(ref c.NotModified); c.Example ??= name; c.Seen(name);
    }

    static IReadOnlyList<SiteRow> Rows(ConcurrentDictionary<(string, string), Cell>? d) => d == null ? [] : d.Select(kv => new SiteRow(kv.Key.Item1, kv.Key.Item2, kv.Value.Count, kv.Value.Failed, kv.Value.Example, kv.Value.NotModified, kv.Value.Blobs)).OrderByDescending(r => r.Count).ToList();
    List<SiteRow> WindowRows() => window.GroupBy(o => (o.Site, o.Op)).Select(g => new SiteRow(g.Key.Site, g.Key.Op, g.Count(), g.Count(x => x.Failed), g.Select(x => x.Name).FirstOrDefault(n => n != null), 0, g.Select(x => x.Name).Where(n => n != null).Distinct().Count())).OrderByDescending(r => r.Count).ToList();
/// <summary>0.13.201: each failed op by name, so a failure in the per-job line can be found: "; failed: Entry.WriteAsync put[<blob>]!409" (site, op, the blob of the first failure, the status). Empty when nothing failed.</summary>
      public static string FailedText(IReadOnlyList<SiteRow> rows)
      {
          var f = rows.Where(r => r.Failed > 0 && r.Op.Contains('!')).ToList(); if (f.Count == 0) return "";
          return "; failed: " + string.Join("; ", f.Take(8).Select(r => { var i = r.Op.IndexOf('!'); return $"{r.Site} {r.Op[..i]}[{r.Example ?? "?"}]{r.Op[i..]}" + (r.Failed > 1 ? $" x{r.Failed}" : ""); }));
      }
    /// <summary>"site op xN" per row; with examples: how many distinct blobs and one of them ("295 blobs, e.g. ..."), or "all on one blob" when it really is one: never a lone path that reads like a loop on one file.</summary>
    static string Top(IReadOnlyList<SiteRow> rows, int n, bool withExample = false) => string.Join("; ", rows.Take(n).Select(r => $"{r.Site} {r.Op} x{r.Count}" + (!withExample || r.Example == null ? "" : r.Blobs > 1 ? $" ({r.Blobs} blobs, e.g. {r.Example})" : r.Blobs == 1 && r.Count > 1 ? $" (all on one blob: {r.Example})" : $" (e.g. {r.Example})")));

    // ------------------------------------------------------------ reports
    /// <summary>Any trip: a step halt, or the failure-rate / ops-per-minute / raced breaker.</summary>
    public bool Tripped { get { lock (gate) { Roll(Minute()); ExpireHalt(); if (stepHaltAt != null) return true; return RateOpen(); } } }
    /// <summary>Only the rate, ops-per-minute and raced breakers ("BREAKER OPEN" in status); a step halt is <see cref="StepHalt"/>.</summary>
    public bool RateTripped { get { lock (gate) { Roll(Minute()); return RateOpen(); } } }
    /// <summary>The running step halt (stage, ops, limit, until), or null.</summary>
    public StepHaltInfo? StepHalt { get { lock (gate) { ExpireHalt(); return stepHaltNow; } } }
    public IReadOnlyList<StepHaltRecord> StepHalts { get { lock (gate) return haltLog.ToList(); } }
    public IReadOnlyList<BreakerTripRecord> BreakerTrips { get { lock (gate) { ExpireHalt(); return tripLog.Select(r => r.Clone()).ToList(); } } }
    bool RateOpen() { if (trippedAt is { } t && now() - t >= Limits.Cooldown) { CloseTrip(); trippedAt = null; tripMessage = null; window.Clear(); raced.Clear(); winOps = winFails = 0; Log.Info($"storage: the breaker closed after {Limits.Cooldown.TotalMinutes:0.#} min"); } return trippedAt != null; }
    public string? TripMessage { get { lock (gate) return tripMessage ?? stepHaltMessage; } }
    /// <summary>"rate", "ops" or "raced" while a rate-type breaker is open.</summary>
    public string? TripKind { get { lock (gate) return trippedAt != null ? tripKind : null; } }
    public long OpsLastMinute { get { lock (gate) { Roll(Minute()); return winOps; } } }
    public long Total => total.Where(kv => !kv.Key.Op.Contains('!') && !kv.Key.Op.Contains('?')).Sum(kv => kv.Value.Count);   // the "op!404" rows are failures of ops already counted
    /// <summary>"op!status" and "op?status" to count, over every site (the status line's failures and expected misses by kind).</summary>
    public Dictionary<string, long> FailedByKind() => total.Where(kv => kv.Key.Op.Contains('!') || kv.Key.Op.Contains('?')).Where(kv => !kv.Key.Op.EndsWith("!304")).GroupBy(kv => kv.Key.Op).ToDictionary(g => g.Key, g => g.Sum(x => x.Value.Count));
    public long TotalFailed => total.Values.Sum(c => c.Failed);
    /// <summary>Conditional reads answered 304: successes, kept out of <see cref="TotalFailed"/> and the failure breaker.</summary>
    public long TotalNotModified => total.Values.Sum(c => c.NotModified);
    public IReadOnlyList<SiteRow> Table() => Rows(total);
    /// <summary>"top 5: Site op xN, ..." for the time split and status.</summary>
    public string TopLine(int n = 5) => Total == 0 ? "no store ops" : Top(Table(), n);

    /// <summary>The per-site table for `indexnode status --ops` and the end of a write-free command.</summary>
    public string TableText(int max = 40)
    {
        var rows = Table(); var sb = new System.Text.StringBuilder();
        sb.AppendLine($"storage ops: {Total} total, {TotalFailed} failed (unexpected 404/409/412), {TotalRaced} raced (expected 412 and claim-race 409, listed as op?412), {TotalNotModified} not modified (304, a success), {Retried} retried; {OpsLastMinute} in the last minute{(RateTripped ? "; BREAKER OPEN" : "")}{(StepHalt is { } hh ? $"; STEP HALT ({hh.Stage} {hh.Ops}/{hh.Limit}, until {hh.Until})" : "")}");
        sb.AppendLine($"{"count",8} {"failed",7} {"304",7}  {"op",-10} site{"",-0}");
        foreach (var r in rows.Take(max)) sb.AppendLine($"{r.Count,8} {r.Failed,7} {r.NotModified,7}  {r.Op,-10} {r.Site}{(r.Example != null ? "  e.g. " + r.Example : "")}");
        if (rows.Count > max) sb.AppendLine($"  ... {rows.Count - max} more sites");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Clears the counters and the breaker (tests; a new write-free command).</summary>
    public void Reset() { lock (gate) { total.Clear(); samples.Clear(); window.Clear(); winOps = winFails = 0; trippedAt = null; tripMessage = null; stepHaltAt = null; stepHaltMessage = null; stepHaltNow = null; raced.Clear(); racedTotal = 0; haltLog.Clear(); tripLog.Clear(); retried = 0; stepOverflows = 0; lastWarnMin = -1; } }

    // ------------------------------------------------------------ the negative cache
    /// <summary>A 404 for a name is remembered until something says the name exists (a listing, a put, a queue line); asking again within <see cref="NegativeTtl"/> is answered "missing" with no request.</summary>
    public NegativeCache Negative { get; } = new();
}

/// <summary>0.13.18: names a store answered 404 for. Never ask for the same missing name twice in a step, and no more than once a minute per node, until something says it exists.</summary>
public sealed class NegativeCache
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(1);
    readonly ConcurrentDictionary<string, DateTimeOffset> missing = new(StringComparer.Ordinal);
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    public long Saved;
    public bool IsMissing(string name) { if (missing.TryGetValue(name, out var at)) { if (Now() - at < Ttl) { Interlocked.Increment(ref Saved); return true; } missing.TryRemove(name, out _); } return false; }
    public void Missing(string name) => missing[name] = Now();
    public void Exists(string name) => missing.TryRemove(name, out _);
    /// <summary>A listing saw these names: they exist now.</summary>
    public void ExistAll(IEnumerable<string> names) { foreach (var n in names) missing.TryRemove(n, out _); }
    public void Clear() => missing.Clear();
}

/// <summary>0.13.212: a step overflow that halts the node: which stage, how many ops against which limit, until when.</summary>
public sealed class StepHaltInfo
{
    public string? Reason { get; set; }
    public string? Stage { get; set; }
    public long Ops { get; set; }
    public int Limit { get; set; }
    public string? Until { get; set; }
    /// <summary>"STEP HALT (sample 40/40, until 2026-12-16T07:10:00Z)".</summary>
    public override string ToString() => $"STEP HALT ({Stage ?? "step"} {Ops}/{Limit}, until {Until})";
}
/// <summary>One step halt of the process, for the registry record.</summary>
public sealed class StepHaltRecord { public string At { get; set; } = ""; public string? Stage { get; set; } public long Ops { get; set; } public int Limit { get; set; } public string? TopSites { get; set; } }
/// <summary>One breaker opening of the process: kind "rate", "ops", "raced" or "step".</summary>
public sealed class BreakerTripRecord
{
    public string Kind { get; set; } = ""; public string? Reason { get; set; } public string OpenedAt { get; set; } = ""; public string? ClosedAt { get; set; }
    public BreakerTripRecord Clone() => (BreakerTripRecord)MemberwiseClone();
}
