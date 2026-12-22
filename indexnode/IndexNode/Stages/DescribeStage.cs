using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.170: the "describe" queue stage: the windowed flow of `describe run` for the claimed upload (gather from the store, gate, windows, fix-up, tags), then the v3 entry write
/// (the upload's entry blobs, one merge of its upload row, one merge of its drama row). Store writes go through ctx.Store and its media table, so a --shadow run writes only its overlay.
/// Usage limit on the fix-up: the job goes back pending, due at the reset time (else 15 minutes); the writer's files stay in the lane's work folder and the fix-up starts again from them.
/// </summary>
public sealed class DescribeStage(HttpClient http, DescribeRunConfig cfg, DescribeRules rules, string workRoot) : IStageHandler, IClaimGate
{
    /// <summary>A held upload (its writer is done) may always resume; a new one only while fewer than the cap wait for a fix-up.</summary>
    public bool MayStart(string subject) => held.ContainsKey(subject) || Open;
    /// <summary>Test hook: marks an upload as held (as a usage limit does).</summary>
    internal static void Hold(string id, DateTime until) { if (held.TryAdd(id, until)) Interlocked.Increment(ref backlog); }
    static int backlog, notFixedUp, written, withOpen, found, repaired, standing, open, fixupRefused;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> held = new(StringComparer.Ordinal);
    /// <summary>Uploads whose writer is done and whose fix-up is held by a usage limit.</summary>
    public static int Backlog => Volatile.Read(ref backlog);
    /// <summary>0.13.204: entries written unfixed because every reviewer endpoint answered the fix-up with the content-filter 400.</summary>
    public static int FixupRefused => Volatile.Read(ref fixupRefused);
    public static int NotFixedUp => Volatile.Read(ref notFixedUp);
    public static int Written => Volatile.Read(ref written);
    /// <summary>0.13.171: entries written with open problems, and the problem counts over the stage's entries.</summary>
    public static int WrittenWithOpen => Volatile.Read(ref withOpen);
    public static string ProblemSummary => $"{Written} entr(ies) written, {WrittenWithOpen} with open problems; problems {Volatile.Read(ref found)} found, {Volatile.Read(ref repaired)} repaired, {Volatile.Read(ref standing)} standing, {Volatile.Read(ref open)} open{(FixupRefused > 0 ? $"; {FixupRefused} fix-up refused by every endpoint (written unfixed)" : "")}";
    /// <summary>False once <see cref="DescribeRunConfig.FixupBacklog"/> uploads wait for a fix-up: the stage stops claiming.</summary>
    public bool Open => Backlog < (cfg.FixupBacklog ?? DescribeRunConfig.DefaultFixupBacklog);
    public static void ResetCounters() { backlog = notFixedUp = written = withOpen = found = repaired = standing = open = fixupRefused = 0; held.Clear(); }

    public string WorkDir(string id) => Path.Combine(workRoot, id);
    /// <summary>The node's describe stage (the engine asks it whether to claim).</summary>
    public static DescribeStage? Current { get; set; }
    /// <summary>0.13.174: the face detector for the cover crop (null: the candidate's stored box).</summary>
    public IFaceDetector? Detector { get; set; }
    /// <summary>Test hook: replaces the windowed model run (id, src, run, from) so the stage's handling of a failed run can be tested without a model.</summary>
    internal Func<string, string, string, string, CancellationToken, Task<JsonObject>>? ModelRun { get; set; }

    /// <summary>--redo-ids (owner 2026-12-20): the subjects re-described even when their drama row already carries this entryVersion and source; null: none.</summary>
    public IReadOnlySet<string>? RedoIds { get; set; }
    /// <summary>--redo-ids: the run's start (UTC, yyyy-MM-ddTHH:mm:ssZ); a redo subject whose drama row was described at or after it is skipped, so a restarted run does not redo what it already redid.</summary>
    public string? RedoSince { get; set; }

    /// <summary>0.13.200: this node's progress record (null: none is kept, as in tests); set where the stage is made.</summary>
    public DescribeProgress? Progress { get; set; }

    public async Task RunAsync(JobContext ctx)
    {
        string? outcome = DescribeProgress.Failed;
        try { outcome = await RunCoreAsync(ctx); }
        catch (OperationCanceledException) { outcome = null; throw; }   // a stop is no failure
        finally
        {   // one event per job: written, held, skipped (gated / not the canonical), or failed (an exception, or the writer / model gave no answer); the record is written at most once a minute and never fails the job
            if (Progress is { } pg && outcome != null)
            {
                pg.Record(outcome, DateTimeOffset.UtcNow);
                await pg.FlushAsync(ctx.Store, ctx.Paths, ctx.Queue?.Read(st => st.Subjects.Values.Count(x => x.Entries.TryGetValue("describe", out var e) && !e.Final)), false, CancellationToken.None);
            }
        }
    }

    async Task<string> RunCoreAsync(JobContext ctx)
    {
        var id = ctx.BlobName; var ct = ctx.Token; var dir = WorkDir(id); var src = Path.Combine(dir, "src"); var run = Path.Combine(dir, "run");
        if (held.TryRemove(id, out _)) Interlocked.Decrement(ref backlog);
        TrimWork();
        string from = "gate";
        // 0.13.174 (owner): the entry belongs to the drama group; when none of the group is described yet, the canonical is the one to describe
        var groups = await EntryDrama.LoadAsync(ctx.Store, ctx.Paths, ct);
        if (!EntryDrama.ShouldDescribe(groups, id, out var notMe)) { Log.Info($"describe {id}: not described: {notMe}"); ctx.StepVersion = StepVersions.DescribeWindowed; DescribeWork.Slim(dir); return DescribeProgress.Skipped; }
        // 0.13.190 (owner, write mode): the version check BEFORE any model call (and before the gather): one read of the group's drama row; skip when it already has this entryVersion and entrySource (the imported entries are not redone)
        var table = MediaTables.For(ctx.Store) ?? throw new InvalidOperationException("describe: no media table attached");
        var pickKey = EntryDrama.For(groups, id).DramaKey;
        await StoreMeter.Current.PaceAsync("describe version check", ct);
        bool redo = RedoIds?.Contains(id) == true;
        if (DescribeImport.SkipDescribe(await table.GetAsync(Entry.DramaPartition, pickKey, DescribeImport.SkipFields, ct), redo, RedoSince))
        { Log.Info($"describe {id}: skip: drama {pickKey} already has entryVersion {Entry.EntryVersion} from this source (no model call)"); ctx.StepVersion = StepVersions.DescribeWindowed; DescribeWork.Slim(dir); return DescribeProgress.Skipped; }
        var prev = Directory.Exists(src) && File.Exists(Path.Combine(run, "claims.windowed.json")) && File.Exists(Path.Combine(run, "result.json")) ? JsonNode.Parse(File.ReadAllText(Path.Combine(run, "result.json"))) as JsonObject : null;
        if ((string?)prev?["state"] == "held") from = (string?)prev["repair"] == "held" ? "critic" : "fixup";   // an earlier held run: the fix-up again from the writer's files, or (0.13.171) only the repair
        else
        {
            ctx.Report("describe", "gather");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            if (ModelRun == null) { var g = await DescribeGather.RunAsync(ctx.Store, ctx.Paths, id, src, rules, ct);
            if (g.FramesNote is { } fn) Log.Info($"describe {id}: {fn}"); }
        }
        ctx.Report("describe", from == "fixup" ? "fixup (resumed)" : "windows");
        JsonObject res;
        try { res = ModelRun != null ? await ModelRun(id, src, run, from, ct) : await new WindowedRun(http, cfg, error: s => Log.Info($"describe {id}: {s}")) { GatheredSource = true, RulesHash = rules.Hash }.RunAsync(id, src, run, from, ct); }
        catch (Exception e) when (e is IndexNode.Copilot.CopilotDeniedException or HttpRequestException)
        {   // 0.13.190 (owner): the model calls failed (Copilot denied, 5xx after the retries): nothing is written, the drama stays due (not a failed attempt) and is tried again later
            var at = DateTime.UtcNow.AddMinutes(15);
            Log.Info($"describe {id}: model calls failed ({e.GetType().Name}: {e.Message}); nothing written; due again {at:yyyy-MM-ddTHH:mm:ssZ}");
            ctx.NextDue = at.ToString("yyyy-MM-ddTHH:mm:ssZ"); return DescribeProgress.Failed;
        }
        var state = Windowed.PyStr(res["state"]);
        if (state == "held")
        {
            int secs = (int?)res["holdSeconds"] ?? (int)WindowedRun.DefaultHold.TotalSeconds; var at = DateTime.UtcNow.AddSeconds(secs);
            if (held.TryAdd(id, at)) Interlocked.Increment(ref backlog);
            Log.Info($"describe {id}: usage limit on the {((string?)res["repair"] == "held" ? "repair" : "fix-up")}: held until {at:yyyy-MM-ddTHH:mm:ssZ} ({Backlog} upload(s) waiting for a fix-up; the writer's result is kept)");
            ctx.NextDue = at.ToString("yyyy-MM-ddTHH:mm:ssZ"); return DescribeProgress.Held;
        }
        if (state == "failed")
        {   // 0.13.190 (owner): the writer gave no answer (5xx / usage limit after the retries, ...): nothing is written and the drama stays due
            var at = DateTime.UtcNow.AddMinutes(15);
            Log.Info($"describe {id}: the run failed ({res["why"]}); nothing written; due again {at:yyyy-MM-ddTHH:mm:ssZ}");
            ctx.NextDue = at.ToString("yyyy-MM-ddTHH:mm:ssZ"); return DescribeProgress.Failed;
        }
        if (state == "gated") { Log.Info($"describe {id}: gated: {res["why"]}"); ctx.StepVersion = StepVersions.DescribeWindowed; DescribeWork.Slim(dir); return DescribeProgress.Skipped; }
        if (state != "written") throw new InvalidOperationException($"describe {id}: the run ended {state}: {res["why"]}");
        bool fixedUp = (bool?)res["fixedUp"] == true;
        if (!fixedUp) Interlocked.Increment(ref notFixedUp);
        bool refused = res["fixupRefused"] != null;   // 0.13.204: every endpoint filtered the fix-up prompt: the entry is written anyway (problem record fixup-refused), the claim is done
        if (refused) Interlocked.Increment(ref fixupRefused);
        if (!fixedUp && cfg.AllowUnfixed != true && !refused) throw new InvalidOperationException($"describe {id}: not fixed up ({res["fixup"]}); no entry written (allow-unfixed is off)");
        // 0.13.171: no content finding refuses: the entry carries the settled problem record; only a missing input is a failure (Transient)
        // 0.13.174 (owner): the described upload's output is the group's entry, keyed by the group
        var pick = EntryDrama.For(groups, id);
        var (plan, bad) = DescribeImport.BuildPlan(run, id, Protocol.NowUtc(), Path.Combine(dir, "entry"), cfg.AllowUnfixed == true || refused, pick.DramaKey);
        if (plan == null) throw new InvalidOperationException($"describe {id}: missing input for the entry: {string.Join("; ", bad)}");
        if (ProminentFaces.Enabled)
        {   // owner gate 2026-12-21 (INDEXNODE_PROMINENT_FACES=1): prominent faces must be cast; one reviewer step settles the ones that are not; recorded as gate:prominent-face / check:lead-face
            await StoreMeter.Current.PaceAsync("describe prominent-faces", ct);
            var samples = await RepairFacesCommand.ReadSamplesAsync(ctx.Store, ctx.Paths, id, ct);
            var job = new StoreJob(ctx.Store, ctx.Paths, id); var gateRun = new WindowedRun(http, cfg, error: s => Log.Info($"describe {id}: {s}"));
            var gate = await ProminentFaces.GateAsync(plan.Upload.Row, samples, (p, imgs) => gateRun.FaceCallAsync(p, imgs, ct), f => ProminentFaces.StillsAsync(job, f.Id, ct).GetAwaiter().GetResult());
            if (gate != null) Log.Info($"describe {id}: prominent-face gate: {ProminentFaces.Summarize(gate.Found)}; settled {gate.Done.Count}, left {gate.Left.Count}, lead without face {gate.LeadFace.Count}");
        }
        if (redo)
        {   // --redo-ids: the entry is written over the old one (entryVersion stays 4, entryAt is now); the problems record says so
            await StoreMeter.Current.PaceAsync("describe redo previous cast", ct);
            var old = await table.GetAsync(MediaTables.Upload, id, ["entryCast"], ct);
            DescribeImport.AddRedoProblem(plan.Upload.Row, DescribeImport.CastRows(old?.Str("entryCast")));
        }
        var pr = res["problems"] as JsonObject; int pf = (int?)pr?["found"] ?? 0, prp = (int?)pr?["repaired"] ?? 0, pst = (int?)pr?["standing"] ?? 0, pop = (int?)pr?["open"] ?? 0;
        // the SAME write as `describe import` (DescribeImport.CommitAsync: cover, portraits, blobs, upload row, drama row last), each write paced by the store meter
        var (wnotes, _, wops) = await DescribeImport.CommitAsync(ctx.Store, table, ctx.Paths, id, run, plan, Detector, false, p => StoreMeter.Current.PaceAsync("describe write", p), ct);
        foreach (var n in wnotes) Log.Info($"describe {id}: {n}");
        var ops = wops!;
        Interlocked.Increment(ref written);
        Interlocked.Add(ref found, pf); Interlocked.Add(ref repaired, prp); Interlocked.Add(ref standing, pst); Interlocked.Add(ref open, pop);
        if (pop > 0) Interlocked.Increment(ref withOpen);
        ctx.StepVersion = StepVersions.DescribeWindowed;
        var freedNow = DescribeWork.Slim(dir);   // the entry is written: only the summary files stay (calls, result, problems, repairs, gate, manifest)
        Log.Info($"describe {id}: entry written ({ops}; drama row {plan.DramaKey}; {plan.Portraits.Count} portrait(s) referenced in place); fix-up {res["fixup"]}; problems {pf} found, {prp} repaired, {pst} standing, {pop} open{(pr?["repairSeconds"] is { } rs ? $" (repair {rs} s, {pr["repairIn"]} in / {pr["repairOut"]} out tokens)" : "")}; rules {rules.Hash}; work folder trimmed to its summary files, {freedNow >> 10} KB freed");
        return DescribeProgress.Written;
    }

    static DateTime lastTrim;
    /// <summary>Test hook: the work folder's total cap in bytes (null: the config's disk.work-gb).</summary>
    internal static long? WorkCapOverride { get; set; }
    /// <summary>The work-folder sweep (see <see cref="DescribeWork.Sweep"/>), at most every 10 minutes: failed dramas a day old are trimmed, and over disk.work-gb the finished folders go oldest first; a held or in-flight one never.</summary>
    internal void TrimWork(bool force = false)
    {
        lock (typeof(DescribeStage))
        {
            if (!force && DateTime.UtcNow - lastTrim < DiskCommand.Every) return;
            lastTrim = DateTime.UtcNow;
        }
        try
        {
            var cap = WorkCapOverride ?? DiskSettings.Bytes(NodeConfig.Load().DiskCaps.WorkGb);
            var r = DescribeWork.Sweep(workRoot, cap, held.ContainsKey);
            if (r.Slimmed > 0 || r.Deleted > 0) Log.Info($"describe work: {r.Slimmed} folder(s) trimmed to their summary files, {r.Deleted} finished folder(s) deleted over the cap, {r.Freed >> 20} MB freed");
            if (cap > 0 && r.Remaining > cap) Log.Info($"describe work over cap: {r.Remaining / (double)(1L << 30):0.#} GB in use (held and in-flight folders are never deleted)");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { Log.Info("describe work: sweep failed (" + e.Message + ")"); }
    }

    /// <summary>The rules for a stage start: the local file when set, else ONE read of the store copy. Throws when neither gives one (the stage does not run without tag rules).</summary>
    public static async Task<DescribeRules> LoadRulesAsync(DescribeRunConfig cfg, IStore store, Paths paths, CancellationToken ct)
    {
        if (cfg.RulesFile is { Length: > 0 } f) return File.Exists(f) ? DescribeRules.Load(f) : throw new InvalidOperationException($"describe: rules file {f} does not exist");
        var b = await store.GetAsync(paths.Prefix + DescribeRules.StorePath, ct) ?? throw new InvalidOperationException($"describe: no rules: no local rules file (--rules / INDEXNODE_DESCRIBE_RULES / describeRun.rulesFile) and no {paths.Prefix}{DescribeRules.StorePath} in the store");
        return DescribeRules.Parse(System.Text.Encoding.UTF8.GetString(b.Data));
    }
}
