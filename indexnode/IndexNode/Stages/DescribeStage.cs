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
    static int backlog, notFixedUp, written;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> held = new(StringComparer.Ordinal);
    /// <summary>Uploads whose writer is done and whose fix-up is held by a usage limit.</summary>
    public static int Backlog => Volatile.Read(ref backlog);
    public static int NotFixedUp => Volatile.Read(ref notFixedUp);
    public static int Written => Volatile.Read(ref written);
    /// <summary>False once <see cref="DescribeRunConfig.FixupBacklog"/> uploads wait for a fix-up: the stage stops claiming.</summary>
    public bool Open => Backlog < (cfg.FixupBacklog ?? DescribeRunConfig.DefaultFixupBacklog);
    public static void ResetCounters() { backlog = notFixedUp = written = 0; held.Clear(); }

    public string WorkDir(string id) => Path.Combine(workRoot, id);
    /// <summary>The node's describe stage (the engine asks it whether to claim).</summary>
    public static DescribeStage? Current { get; set; }

    public async Task RunAsync(JobContext ctx)
    {
        var id = ctx.BlobName; var ct = ctx.Token; var dir = WorkDir(id); var src = Path.Combine(dir, "src"); var run = Path.Combine(dir, "run");
        if (held.TryRemove(id, out _)) Interlocked.Decrement(ref backlog);
        string from = "gate";
        if (Directory.Exists(src) && File.Exists(Path.Combine(run, "claims.windowed.json")) && File.Exists(Path.Combine(run, "result.json")) && File.ReadAllText(Path.Combine(run, "result.json")).Contains("\"held\"")) from = "fixup";   // the writer's files of an earlier held run
        else
        {
            ctx.Report("describe", "gather");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            var g = await DescribeGather.RunAsync(ctx.Store, ctx.Paths, id, src, rules, ct);
            if (g.FramesNote is { } fn) Log.Info($"describe {id}: {fn}");
        }
        ctx.Report("describe", from == "fixup" ? "fixup (resumed)" : "windows");
        var res = await new WindowedRun(http, cfg, error: s => Log.Info($"describe {id}: {s}")) { GatheredSource = true, RulesHash = rules.Hash }.RunAsync(id, src, run, from, ct);
        var state = Windowed.PyStr(res["state"]);
        if (state == "held")
        {
            int secs = (int?)res["holdSeconds"] ?? (int)WindowedRun.DefaultHold.TotalSeconds; var at = DateTime.UtcNow.AddSeconds(secs);
            if (held.TryAdd(id, at)) Interlocked.Increment(ref backlog);
            Log.Info($"describe {id}: usage limit on the fix-up: held until {at:yyyy-MM-ddTHH:mm:ssZ} ({Backlog} upload(s) waiting for a fix-up; the writer's result is kept)");
            ctx.NextDue = at.ToString("yyyy-MM-ddTHH:mm:ssZ"); return;
        }
        if (state == "gated") { Log.Info($"describe {id}: gated: {res["why"]}"); ctx.StepVersion = StepVersions.DescribeWindowed; return; }
        if (state != "written") throw new InvalidOperationException($"describe {id}: the run ended {state}: {res["why"]}");
        bool fixedUp = (bool?)res["fixedUp"] == true;
        if (!fixedUp) Interlocked.Increment(ref notFixedUp);
        if (!fixedUp && cfg.AllowUnfixed != true) throw new InvalidOperationException($"describe {id}: not fixed up ({res["fixup"]}); no entry written (allow-unfixed is off)");
        var (plan, bad) = WindowedEntry.Plan(run, id, Protocol.NowUtc(), Path.Combine(dir, "entry"), cfg.AllowUnfixed == true);
        if (plan == null) throw new InvalidOperationException($"describe {id}: entry refused: {string.Join("; ", bad)}");
        var table = MediaTables.For(ctx.Store) ?? throw new InvalidOperationException("describe: no media table attached");
        var ops = await Entry.WriteV3CountedAsync(ctx.Store, ctx.Paths, table, plan, ct);
        Interlocked.Increment(ref written);
        ctx.StepVersion = StepVersions.DescribeWindowed;
        Log.Info($"describe {id}: entry written ({ops}; drama row {plan.DramaKey}; {plan.Portraits.Count} portrait(s) referenced in place); fix-up {res["fixup"]}; rules {rules.Hash}");
    }

    /// <summary>The rules for a stage start: the local file when set, else ONE read of the store copy. Throws when neither gives one (the stage does not run without tag rules).</summary>
    public static async Task<DescribeRules> LoadRulesAsync(DescribeRunConfig cfg, IStore store, Paths paths, CancellationToken ct)
    {
        if (cfg.RulesFile is { Length: > 0 } f) return File.Exists(f) ? DescribeRules.Load(f) : throw new InvalidOperationException($"describe: rules file {f} does not exist");
        var b = await store.GetAsync(paths.Prefix + DescribeRules.StorePath, ct) ?? throw new InvalidOperationException($"describe: no rules: no local rules file (--rules / INDEXNODE_DESCRIBE_RULES / describeRun.rulesFile) and no {paths.Prefix}{DescribeRules.StorePath} in the store");
        return DescribeRules.Parse(System.Text.Encoding.UTF8.GetString(b.Data));
    }
}
