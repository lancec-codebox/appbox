using System.Text.Json.Nodes;
using System.Text.Json;

namespace IndexNode;

/// <summary>`publish`, `describe` and `medusa-setup`.</summary>
public static class SiteCommands
{
    /// <summary>A face no cast member has goes to "Other appearances" when seen at least this many times (samples every ~4 s: about a minute on screen).</summary>
    public const int OtherMinSamples = 15;
    public static async Task<int> PublishAsync(Args a)
    {
        var outDir = a.Get("out") ?? Publish.DefaultOut(); Directory.CreateDirectory(outDir);
        var cfg = NodeConfig.Load(); var http = Commands.NewHttp(); var tools = new Tools(http, cfg); var ct = CancellationToken.None;
        var jobs = new List<IJobSource>(); bool force = a.Has("force");
        if (a.Get("local") is { } local)
        {
            // a job folder, or a folder of job folders
            if (File.Exists(Path.Combine(local, "processed.json"))) jobs.Add(new LocalJob(local, a.Get("job") ?? Path.GetFileName(Path.GetFullPath(local))));
            else foreach (var d in Directory.GetDirectories(local).OrderBy(x => x)) if (File.Exists(Path.Combine(d, "processed.json")) && (a.Get("job") is not { } j || j == Path.GetFileName(d))) jobs.Add(new LocalJob(d, Path.GetFileName(d)));
        }
        else
        {
            if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>', or publish a local job folder with --local <dir>");
            // 0.10.0 layout: a drama is its stage zips; the wrapper serves each old per-file name from the right zip (describe.json from describe.zip, info.json and downloaded.json from download.zip's contents and summary)
            var store = StageZipStore.Wrap(new RestStore(http, cfg.Sas)); var paths = new Paths(a.Get("prefix") ?? "index/");
            var since = a.Get("since") is { } s ? DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime() : (DateTimeOffset?)null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            // dramas are found by describe.zip (an older loose describe.json still counts)
            foreach (var b in await store.ListAsync(paths.Prefix + "videos/", false, false, ct))
            {
                if (!b.Name.EndsWith("/describe.zip") && !b.Name.EndsWith("/describe.json")) continue;
                var id = b.Name[(paths.Prefix + "videos/").Length..].Split('/')[0];
                if (a.Get("job") is { } only && only != id) continue;
                if (!seen.Add(id)) continue;
                var sj = new StoreJob(store, paths, id);
                if (since != null)
                {
                    // --since: describe.zip's idx_at; a loose describe.json carries its own "at"
                    string? at = (await store.HeadAsync(paths.Video(id, "describe.zip"), ct))?.Metadata.GetValueOrDefault("idx_at");
                    at ??= await sj.ReadAsync("describe.json", ct) is { } db ? System.Text.Json.Nodes.JsonNode.Parse(db)?["at"]?.GetValue<string>() : null;
                    if (at == null || DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture) < since) continue;
                }
                jobs.Add(sj);
            }
        }
        if (a.Has("dry-roles"))
        {
            // publish --dry-roles: no packs; counts the roleAtStart lines the spoiler-safe fallback replaces, by what replaced them
            int cast = 0, byDesc = 0, byLabel = 0, byRole = 0;
            foreach (var j in jobs)
            {
                if (await j.ReadAsync("describe.json", ct) is not { } db || System.Text.Json.Nodes.JsonNode.Parse(db) is not System.Text.Json.Nodes.JsonObject dj) continue;
                foreach (var c in (dj["cast"] as System.Text.Json.Nodes.JsonArray) ?? [])
                {
                    if (c is not System.Text.Json.Nodes.JsonObject co) continue; cast++;
                    var v = Publish.SafeRoleAtStart(co, out var rep); if (!rep) continue;
                    var line = v?.ToString();
                    if (line == (co["description"]?.ToString())) byDesc++; else if (line == (co["label"]?["en"]?.ToString())) byLabel++; else byRole++;
                    Console.WriteLine($"{j.JobId} c{co["cluster"]}: \"{co["roleAtStart"]}\" -> \"{line}\"");
                }
            }
            Console.WriteLine($"dry roles: {jobs.Count} describes, {cast} cast entries, replaced {byDesc + byLabel + byRole} (description {byDesc}, label {byLabel}, role line {byRole})");
            return 0;
        }
        int written = 0, skipped = 0;
        foreach (var j in jobs)
        {
            var r = await Publish.PublishOneAsync(tools, j, outDir, force, ct);
            Console.WriteLine(r.Written ? $"{r.Id}: published" : $"{r.Id}: skipped ({r.Skipped})");
            foreach (var w in r.Warnings ?? []) Console.WriteLine(w);
            if (r.Written) written++; else skipped++;
        }
        Publish.WriteIndex(outDir);
        Console.WriteLine($"publish: {written} written, {skipped} skipped -> {outDir}");
        return 0;
    }

    /// <summary>`process --job &lt;id&gt; --steps cast,describe`: redo steps of one already-processed job in the store (needs the SAS; describe needs the AI endpoint). Nothing is queued or leased; processed.json is not rewritten.</summary>
    /// <summary>The store a `process --job` redo works on: the raw store wrapped so downloaded.json, frames/, sscd/ ... are read from (and a step's outputs committed to) the stage zips.</summary>
    public static IStore ProcessStore(IStore raw) => StageZipStore.Wrap(raw);

    public static async Task<int> ProcessAsync(Args a)
    {
        var id = a.Get("job") ?? throw new ArgumentException("process --job <id> [--steps frames,...] [--threads N] [--ai-... ]  (no --steps: the steps whose outputs are missing; --steps: rerun those, replacing their outputs)");
        var cfg = NodeConfig.Load(); if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        // no --steps: process an unqueued video, running only what is missing; --steps: rerun exactly those steps
        bool redo = a.Get("steps") != null;
        var steps = (a.Get("steps") ?? string.Join(',', ProcessStage.FullSteps)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToArray();
        foreach (var s in steps) if (!ProcessStage.KnownSteps.Contains(s)) throw new ArgumentException($"unknown step '{s}' (known: {string.Join(',', ProcessStage.KnownSteps)})");
        ProcessStage.Ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        if ((steps.Contains("describe") || steps.Contains("translate")) && !ProcessStage.Ai.Configured) throw new InvalidOperationException("describe and translate need an AI endpoint: ai.* in the config, INDEXNODE_AI_* or --ai-base-url/--ai-key/--ai-text-model/--ai-vision-model");
        var http = Commands.NewHttp(); var tools = new Tools(http, cfg);
        // --shadow --out-local <dir> [--trace]: reads the live store, every write goes under <dir>; the ops a claimed step would make are counted (and listed with --trace) at the layer a RestStore sits
        IStore raw = new RestStore(http, cfg.Sas); StoreMeter? traceMeter = null; var traceLines = new List<string>();
        if (a.Has("shadow") || a.Has("out-local"))
        {
            var od = a.Get("out-local") ?? throw new ArgumentException("--shadow needs --out-local <dir>"); var sh = new ShadowStore(raw, od);
            traceMeter = new StoreMeter(); traceMeter.Limits = new StorageLimits { MaxPerStep = 100000, MaxPerMinPerLane = 1000000 };
            long seq = 0; traceMeter.Trace = (site, op, name) => { lock (traceLines) traceLines.Add($"{++seq,3} {op,-7} {name} <- {site}"); };
            // the node's media table (host config MediaTableSas, never printed): reads hit the real table, every write lands under <dir>/table/ (ReadOnlyMediaTable refuses it first); reads on, as on a live node
            if (cfg.HasTable && !a.Has("no-table"))
            {
                IMediaTable real = cfg.OpenTable(http);
                MediaTables.Attach(sh, new MeteredMediaTable(new ShadowMediaTable(new ReadOnlyMediaTable(real), od), traceMeter)); MediaTables.SetReads(sh, true);
            }
            raw = new MeteredStore(sh, traceMeter);
        }
        var restTrace = new List<string>(); var restMeter = StoreMeter.Current; restMeter.Limits = new StorageLimits { MaxPerStep = 100000, MaxPerMinPerLane = 1000000 };
        if (traceMeter != null) { long rs0 = 0; restMeter.Trace = (site, op, name) => { lock (restTrace) restTrace.Add($"{++rs0,3} {op,-7} {name} <- {site}"); }; }
        var store = ProcessStore(raw); var paths = new Paths(a.Get("prefix") ?? "index/");   // 0.10.8: the store holds only stage zips; downloaded.json, frames/ and the rest are served from them (and a step's zip is committed whole)
        using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var threads = a.Get("threads") is { } t ? int.Parse(t) : cfg.EffectiveThreads;
        var ctx = new JobContext
        {
            Job = a.Has("step-job") && steps.Length == 1 ? JobDescriptor.NewStep(steps[0], id) : new JobDescriptor { Stage = "process", JobId = id, Steps = steps }, Stage = a.Has("step-job") && steps.Length == 1 ? steps[0] : "process", BlobName = "", LeaseId = "", Worker = 0, Store = store, Paths = paths, NodeId = cfg.NodeId ?? "cli",
            Token = cts.Token, ThreadShare = () => threads, Report = (step, p) => Console.WriteLine($"  {step} {p}"),
        };
        using (traceMeter?.BeginStep(100000, a.Has("step-job") && steps.Length == 1 ? $"[process:{steps[0]}#1] {id}" : $"[process#1] {id}")) await new ProcessStage(tools, store, cfg, http) { Redo = redo }.RunAsync(ctx);
        if (traceMeter != null)
        {
            Console.WriteLine($"store ops of this step: {traceMeter.Total} ({traceMeter.TotalFailed} failed)");
            if (a.Has("trace")) { Console.WriteLine("--- ops at the REST layer (what the live store sees):"); foreach (var l in restTrace) Console.WriteLine(l); }
            Console.WriteLine(traceMeter.TableText(60));
        }
        Console.WriteLine($"process {id}: {string.Join(',', steps)} done ({(redo ? "outputs replaced" : "missing outputs made")} in the store; run 'indexnode publish --job {id}' next)");
        return 0;
    }

    /// <summary>describe ending --backfill [--dry-run N] [--limit N]: adds the 0.10.4 "ending" to existing describe.zip blobs (title, description, last 3 minutes of text and the synopsis only; several dramas per call).</summary>
    static async Task<int> DescribeEndingAsync(Args a)
    {
        const string use = "describe ending --backfill [--dry-run N] [--limit N] [--ai-...]   (--dry-run N: look at N dramas, print the first prompt, no AI call, nothing written)";
        if (!a.Has("backfill")) throw new ArgumentException(use);
        int? dryN = a.Has("dry-run") ? (int.TryParse(a.Get("dry-run"), out var dn) && dn > 0 ? dn : throw new ArgumentException(use)) : null;
        int? limit = dryN ?? (a.Get("limit") is { } ls ? (int.TryParse(ls, out var ln) && ln > 0 ? ln : throw new ArgumentException(use)) : null);
        var (cfg, store, paths, http) = Commands.Open(a); using var _h = http;
        var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        if (dryN == null && !ai.Configured) throw new InvalidOperationException("describe ending --backfill needs an AI endpoint (ai.* in the config), or --dry-run N");
        var work = Path.Combine(Path.GetTempPath(), "indexnode", "ending-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var (rep, prompt) = await EndingBackfill.RunAsync(store, paths, dryN == null ? new AiClient(http, ai) : null, ai.TextModel ?? ai.VisionModel, cfg.NodeName ?? Environment.MachineName, work, limit, dryN != null, default);
            if (dryN != null && prompt != null) Console.WriteLine(prompt);
            Console.WriteLine($"describe ending{(dryN != null ? " (dry)" : "")}: {rep.Found} describe.zip, {rep.Skipped} skipped (has an ending or unreadable), {rep.Asked} to do, {rep.Written} written, {rep.Raced} changed meanwhile, {rep.Unanswered} {(dryN != null ? "not asked" : "without an answer")}, {rep.Calls} AI call(s)");
            return 0;
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    /// <summary>0.13.166 describe run --upload <id> --out <folder> [--export <folder> | --src <entries root>] [--from step]: the windowed flow (local files only, no store writes).</summary>
    static async Task<int> DescribeRunAsync(Args a)
    {
        var id = a.Get("upload") ?? throw new ArgumentException("describe run --upload <id> --out <folder> [--export <export folder> | --src <entries root>] [--from gate|windows|fixup|d|faces|critic] [--to faces] [--writer-model ..] [--fixup on|off] [--fixup-base-url ..]");
        var outDir = a.Get("out") ?? throw new ArgumentException("describe run needs --out <folder>");
        var cfg = NodeConfig.Load(); var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        var rc = DescribeRunConfig.Resolve(cfg.DescribeRun, ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        Console.WriteLine("describe run: " + rc.Describe());
        string src; bool gathered = false; string? rulesHash = null;
        if (a.Get("job") is { } job)
        {   // 0.13.170: the stage's gather from the store (read only), into <out>/src, then the same flow
            if (job != id) throw new ArgumentException("describe run: --job and --upload name different uploads");
            if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
            var raw = new OpCountingStore(new RestStore(Commands.NewHttp(), cfg.Sas), true);   // read only: a write throws
            var paths = new Paths(a.Get("prefix") ?? "index/");
            var rules = await DescribeStage.LoadRulesAsync(rc, raw, paths, CancellationToken.None); rulesHash = rules.Hash;
            src = Path.Combine(outDir, "src");
            if (a.Get("from") is null or "gate") { var g = await DescribeGather.RunAsync(raw, paths, id, src, rules, CancellationToken.None); Console.WriteLine($"describe run: gathered {src} (frames {(g.Frames ? "yes" : "no")}{(g.FramesNote is { } fn ? "; " + fn : "")}; rules {rules.Hash})"); }
            gathered = true; outDir = Path.Combine(outDir, "run");
        }
        else
        {
            src = a.Get("export") ?? Path.Combine(a.Get("src") ?? Environment.GetEnvironmentVariable("INDEXNODE_DESCRIBE_SRC") ?? ".", id);
            if (!Directory.Exists(src)) throw new ArgumentException("no export folder " + src);
            gathered = a.Has("gathered");   // a stored stage run's <work>/<id>/src (a gather folder): re-run a step locally, no store read
        }
        var res = await new WindowedRun(Commands.NewHttp(), rc) { GatheredSource = gathered, RulesHash = rulesHash, StopAfterFaces = a.Get("to") == "faces" }.RunAsync(id, src, outDir, a.Get("from") ?? "gate", CancellationToken.None);
        Console.WriteLine(res.ToJsonString());
        return Windowed.PyStr(res["state"]) is "written" or "faces" ? 0 : Windowed.PyStr(res["state"]) == "gated" ? 2 : 1;
    }

    public static async Task<int> DescribeAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() == "ending") return await DescribeEndingAsync(a);
        if (a.Positional.FirstOrDefault() == "import") return await DescribeImportCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "check") return await DescribeImportCommand.CheckAsync(a);
        if (a.Positional.FirstOrDefault() == "readback") return await DescribeImportCommand.ReadbackAsync(a);
        if (a.Positional.FirstOrDefault() is "export" or "ingest") return await EntryAsync(a);
        if (a.Positional.FirstOrDefault() == "roster") return RosterCheck(a);
        if (a.Positional.FirstOrDefault() == "run") return await DescribeRunAsync(a);
        if (a.Positional.FirstOrDefault() == "leads") return await LeadsCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "repair-faces") return await RepairFacesCommand.RunAsync(a);
            if (a.Positional.FirstOrDefault() == "repair-cast-ids") return await RepairCastIdsCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "relabel-roles") return await RelabelRolesCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "repair-credits") return await RepairCreditsCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "bind-credits") return await BindCreditsCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "prominent-faces") return await ProminentFacesCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "face-census") return await FaceCensusCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "repair-pictures") return await RepairPicturesCommand.RunAsync(a);
        if (a.Positional.FirstOrDefault() == "gate")
        {
            var gd = a.Get("export") ?? throw new ArgumentException("describe gate --export <folder>   (after describe export; writes gate.json; exit 2 when the drama is skipped)");
            var gr = Gate.Check(gd);
            File.WriteAllText(Path.Combine(gd, Gate.File), Gate.ToJson(gr).ToJsonString(Roster.Pretty));
            foreach (var x in gr.Notes) Console.WriteLine("note: " + x);
            foreach (var x in gr.Reasons) Console.WriteLine("SKIP: " + x);
            Console.WriteLine(gr.Pass ? "describe gate: pass" : $"describe gate: skipped ({gr.Reasons.Count} reason(s))");
            return gr.Pass ? 0 : 2;
        }
        if (a.Positional.FirstOrDefault() == "chunks") return ChunksBuild(a);
        if (a.Positional.FirstOrDefault() == "chunk-check") return ChunkCheck(a);
        if (a.Positional.FirstOrDefault() == "faces")
        {
            var fd = a.Get("export") ?? throw new ArgumentException("describe faces --export <folder> [--scenes 4] [--width 330]   (export with --images)");
            var fs = Chunks.FacesPrompt(fd, a.Get("scenes") is { } sc ? int.Parse(sc) : 4, 6, a.Get("width") is { } w ? int.Parse(w) : 330);
            Console.WriteLine($"describe faces: {fs.Count} face(s): {string.Join(", ", fs)}; faces/prompt.json ({new FileInfo(Path.Combine(fd, "faces", "prompt.json")).Length / 1024} KB) and faces/prompt.md"); return 0;
        }
        if (a.Positional.FirstOrDefault() == "cast")
        {
            var cd = a.Get("export") ?? throw new ArgumentException("describe cast --export <folder>   (after the roster, faces and story steps)");
            var cf = Cast.BuildPrompt(cd); Console.WriteLine($"describe cast: {cf} ({new FileInfo(cf).Length / 1024} KB)"); return 0;
        }
        if (a.Positional.FirstOrDefault() == "cast-check")
        {
            var cd = a.Get("export") ?? throw new ArgumentException("describe cast-check --export <folder> [--from <reply>]");
            var cr = Cast.Check(cd, File.ReadAllText(a.Get("from") ?? Path.Combine(cd, Cast.Folder, "reply.txt")));
            foreach (var e in cr.Errors) Console.WriteLine("ERROR: " + e);
            if (cr.Errors.Count > 0) return 1;
            File.WriteAllText(Path.Combine(cd, Cast.Folder, "checked.json"), cr.Checked.ToJsonString(Roster.Pretty)); File.WriteAllText(Path.Combine(cd, Cast.Folder, "cast.txt"), cr.Readable);
            Console.Write(cr.Readable); foreach (var x in cr.Notes) Console.WriteLine("note: " + x); return 0;
        }
        if (a.Positional.FirstOrDefault() == "summary")
        {
            var sd = a.Get("export") ?? throw new ArgumentException("describe summary --export <folder>   (after describe story-check)");
            var (pf, df) = Summary.BuildPrompts(sd, 1.0 / 3, a.Get("soft") is { } sw ? int.Parse(sw) : Summary.SoftWords); Console.WriteLine($"describe summary: {pf} ({new FileInfo(pf).Length / 1024} KB), {df} ({new FileInfo(df).Length / 1024} KB)"); return 0;
        }
        if (a.Positional.FirstOrDefault() == "summary-keep")
        {
            var sd = a.Get("export") ?? throw new ArgumentException("describe summary-keep --export <folder> [--plot <reply>] [--rank <reply>] [--soft 700]");
            var plot = (string?)Roster.ParseReply(File.ReadAllText(a.Get("plot") ?? Path.Combine(sd, Summary.Folder, "plot.reply.txt")))?["plotOutline"]?["en"] ?? throw new ArgumentException("no plotOutline in the plot answer");
            int soft = a.Get("soft") is { } sw3 ? int.Parse(sw3) : Summary.SoftWords;
            var (kept, words) = Summary.Keep(plot, File.ReadAllText(a.Get("rank") ?? Path.Combine(sd, Summary.Folder, "plot.rank.reply.txt")), soft);
            File.WriteAllText(Path.Combine(sd, Summary.Folder, "plot.rewrite.prompt.md"), Summary.RewritePrompt(plot, kept, soft));
            Console.WriteLine($"describe summary-keep: kept {kept.Count} of {Summary.Sentences(plot).Count} sentences, {words} of {Summary.Words(plot)} words; summary/plot.rewrite.prompt.md"); return 0;
        }
        if (a.Positional.FirstOrDefault() == "summary-check")
        {
            var sd = a.Get("export") ?? throw new ArgumentException("describe summary-check --export <folder> [--plot <reply>] [--desc <reply>]");
            int soft = a.Get("soft") is { } sw2 ? int.Parse(sw2) : Summary.SoftWords, hard = a.Get("hard") is { } hw ? int.Parse(hw) : Summary.HardWords;
            var sr = Summary.Check(File.ReadAllText(a.Get("plot") ?? Path.Combine(sd, Summary.Folder, "plot.reply.txt")), File.ReadAllText(a.Get("desc") ?? Path.Combine(sd, Summary.Folder, "description.reply.txt")), soft, hard, sd);
            if (sr.Errors.Count == 0 && (bool?)sr.Checked["stats"]?["needsShortening"] == true)   // over the hard limit: the outline goes back to be shortened (owner)
            {
                File.WriteAllText(Path.Combine(sd, Summary.Folder, "plot.shorten.prompt.md"), Summary.ShortenPrompt((string)sr.Checked["plotOutline"]!["en"]!, soft, hard));   // the plain way: halve it
                if (a.Has("marked")) File.WriteAllText(Path.Combine(sd, Summary.Folder, "plot.rank.prompt.md"), Summary.RankPrompt((string)sr.Checked["plotOutline"]!["en"]!));   // the marked way, only on request (owner chose halving); then describe summary-keep
            }
            foreach (var e in sr.Errors) Console.WriteLine("ERROR: " + e);
            if (sr.Errors.Count > 0) return 1;
            File.WriteAllText(Path.Combine(sd, Summary.Folder, "checked.json"), sr.Checked.ToJsonString(Roster.Pretty)); File.WriteAllText(Path.Combine(sd, Summary.Folder, "entry.txt"), sr.Readable);
            Console.Write(sr.Readable); foreach (var x in sr.Notes) Console.WriteLine("note: " + x); return 0;
        }
        if (a.Positional.FirstOrDefault() == "story")
        {
            var sd = a.Get("export") ?? throw new ArgumentException("describe story --export <folder>");
            var sf = Story.BuildPrompt(sd, a.Has("frames")); Console.WriteLine($"describe story: {sf} ({new FileInfo(sf).Length / 1024} KB)"); return 0;
        }
        if (a.Positional.FirstOrDefault() == "story-check")
        {
            var sd = a.Get("export") ?? throw new ArgumentException("describe story-check --export <folder> [--from <reply>]");
            var sr = Story.Check(sd, File.ReadAllText(a.Get("from") ?? Path.Combine(sd, Story.Folder, "reply.txt")));
            foreach (var e in sr.Errors) Console.WriteLine("ERROR: " + e);
            if (sr.Errors.Count > 0) return 1;
            File.WriteAllText(Path.Combine(sd, Story.Folder, "checked.json"), sr.Checked.ToJsonString(Roster.Pretty)); File.WriteAllText(Path.Combine(sd, Story.Folder, "claims.txt"), sr.Readable);
            Console.Write(sr.Readable); foreach (var x in sr.Notes) Console.WriteLine("note: " + x); return 0;
        }
        if (a.Positional.FirstOrDefault() == "faces-frames")
        {
            var fd = a.Get("export") ?? throw new ArgumentException("describe faces-frames --job <id> --export <folder> [--scenes 4] [--long 384]"); var fid = a.Get("job") ?? throw new ArgumentException("--job <id>");
            var fcfg = NodeConfig.Load(); if (string.IsNullOrEmpty(fcfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
            var n = await FaceFrames.ExportAsync(StageZipStore.Wrap(new RestStore(Commands.NewHttp(), fcfg.Sas)), new Paths(a.Get("prefix") ?? "index/"), fid, fd, a.Get("scenes") is { } sc ? int.Parse(sc) : 4, a.Get("long") is { } lg ? int.Parse(lg) : 384, CancellationToken.None);
            Console.WriteLine($"describe faces-frames: {n} frame(s) with the face boxed in {Path.Combine(fd, "frames")}"); return 0;
        }
        if (a.Positional.FirstOrDefault() == "faces-check")
        {
            var fd = a.Get("export") ?? throw new ArgumentException("describe faces-check --export <folder> [--from <reply>]");
            var fr = Chunks.FacesCheck(fd, File.ReadAllText(a.Get("from") ?? Path.Combine(fd, "faces", "reply.txt")));
            foreach (var e in fr.Errors) Console.WriteLine("ERROR: " + e);
            if (fr.Errors.Count > 0) return 1;
            File.WriteAllText(Path.Combine(fd, "faces", "checked.json"), fr.Checked.ToJsonString(Roster.Pretty)); Console.Write(fr.Readable);
            foreach (var x in fr.Notes) Console.WriteLine("note: " + x);
            return 0;
        }
        if (a.Positional.FirstOrDefault() == "face-ask")
        {
            var fd = a.Get("export") ?? throw new ArgumentException("describe face-ask --export <folder> [--min-samples 10]");
            var asked = Chunks.FaceAsk(fd, a.Get("min-samples") is { } ms ? int.Parse(ms) : 10);
            Console.WriteLine($"describe face-ask: {asked.Count} face(s) to ask about: {string.Join(", ", asked)} (chunks/face_NN.prompt.md)"); return 0;
        }
        if (a.Positional.FirstOrDefault() == "face-check")
        {
            var fd = a.Get("export") ?? throw new ArgumentException("describe face-check --export <folder> --face N [--from <reply>]"); var fn = int.Parse(a.Get("face") ?? throw new ArgumentException("--face N"));
            var fr = Chunks.FaceCheck(fd, fn, File.ReadAllText(a.Get("from") ?? Path.Combine(fd, Chunks.Folder, $"face_{fn:D2}.reply.txt")));
            foreach (var e in fr.Errors) Console.WriteLine("ERROR: " + e);
            if (fr.Errors.Count > 0) return 1;
            foreach (var x in fr.Notes) Console.WriteLine("note: " + x);
            File.WriteAllText(Path.Combine(fd, Chunks.Folder, $"face_{fn:D2}.checked.json"), fr.Checked.ToJsonString(Roster.Pretty)); Console.Write(fr.Readable); return 0;
        }
        if (a.Positional.FirstOrDefault() == "chunks-join") { Console.Write(Chunks.Join(a.Get("export") ?? throw new ArgumentException("describe chunks-join --export <folder>"))); return 0; }
        var local = a.Get("local") ?? (a.Get("job") != null ? null : throw new ArgumentException("describe --local <job folder> | --job <id> [--dry] [--out <file>] [--raw-dir <dir>] [--ai-... ]  (--job reads the store, writes only --out)"));
        if (local == null && a.Get("out") == null) throw new ArgumentException("describe --job <id> needs --out <file>: it never writes the store");
        var cfg = NodeConfig.Load(); var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable); var ct = CancellationToken.None;
        var work = Path.Combine(Path.GetTempPath(), "indexnode", "describe-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            IJobSource src;
            if (local != null) src = new LocalJob(local, a.Get("job") ?? Path.GetFileName(Path.GetFullPath(local)));
            else
            {
                if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
                // the store keeps a drama's files inside its step zips (download.zip, ocrsubs.zip, transcribe.zip, cast.zip ...): the wrapper serves each per-file name from the right zip and hydrates a ghosted zip
                src = new StoreJob(StageZipStore.Wrap(new RestStore(Commands.NewHttp(), cfg.Sas)), new Paths(a.Get("prefix") ?? "index/"), a.Get("job")!);
            }
            var d = await DescribeJob.GatherAsync(src, work, ct);   // refuses a drama without text or duration, before any AI call
            if (a.Has("dry"))
            {
                var req = DescribeJob.Dry(d, ai); var dest = a.Get("out") ?? Path.Combine(local!, "describe.request.json");
                File.WriteAllText(dest, req); Console.WriteLine($"describe (dry): request written to {dest} ({req.Length} chars, 0 AI calls)");
                return 0;
            }
            if (!ai.Configured) { Console.WriteLine("describe: skipped (no ai.* configured)"); return 0; }
            IChat chat = new AiClient(Commands.NewHttp(), ai);
            if (a.Get("raw-dir") is { } rawDir) chat = new RecordingChat(chat, rawDir); // each JSON answer of the model, as received, before the post-processing
            var bytes = await DescribeJob.RunAsync(chat, ai, d, ct);
            File.WriteAllBytes(a.Get("out") ?? Path.Combine(local!, "describe.json"), bytes!);
            Console.WriteLine("describe: done"); return 0;
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    /// <summary>
    /// 0.13.138 (owner 2026-12-02: a manifest any model can answer, outside hexad; the entry's title and description as top-level table fields):
    /// `describe export --job <id> --out <folder>` writes the inputs and the prompt (see Entry.ExportAsync); it reads the store and writes only the folder.
    /// `describe ingest --job <id> --from <answer.json> [--write]` checks an answer and shows what it would write (the upload row's entry* properties, blobs for what is too big);
    /// only with --write does it write them.
    /// </summary>
    /// <summary>0.13.138 `describe roster --export <folder> [--from <roster.json>]`: checks a roster answer against its export folder (no store read), writes roster.checked.json there and prints one line per character.</summary>
    static int RosterCheck(Args a)
    {
        var dir = a.Get("export") ?? throw new ArgumentException("describe roster --export <folder> [--from <roster.json>]");
        var from = a.Get("from") ?? Path.Combine(dir, Roster.AnswerFile);
        var r = Roster.Check(Roster.ParseReply(File.ReadAllText(from)) ?? throw new ArgumentException(from + ": no JSON object in it"), dir);
        // REPORT-1: a 32-39 character roster pushed the ERROR line past the driver's `head -40`; errors go first and also to roster.errors.txt
        var errFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(from))!, "roster.errors.txt");
        if (r.Errors.Count > 0) { foreach (var e in r.Errors) Console.WriteLine("ERROR: " + e); File.WriteAllLines(errFile, r.Errors.Select(e => "ERROR: " + e)); }
        else if (File.Exists(errFile)) File.Delete(errFile);
        Console.Write(Roster.Table(r.Roster));
        foreach (var n in r.Notes) Console.WriteLine("note: " + n);
        if (r.Errors.Count > 0) { Console.WriteLine($"describe roster: {r.Errors.Count} ERROR(s): not written"); return 1; }
        var outFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(from))!, Roster.CheckedFile); File.WriteAllText(outFile, r.Roster.ToJsonString(Roster.Pretty));
        Console.WriteLine($"describe roster: {((JsonArray)r.Roster["characters"]!).Count} character(s), {r.Notes.Count} note(s); written {outFile}");
        return 0;
    }

    /// <summary>0.13.138 `describe chunks --export <folder> [--minutes 10] [--overlap 90]`: one whole prompt per piece (chunks/NN.prompt.md) from the export folder and its roster.checked.json; no store read.</summary>
    static int ChunksBuild(Args a)
    {
        var dir = a.Get("export") ?? throw new ArgumentException("describe chunks --export <folder> [--minutes 10] [--overlap 90]");
        var ps = Chunks.Build(dir, a.Get("minutes") is { } m ? double.Parse(m, System.Globalization.CultureInfo.InvariantCulture) : 10, a.Get("overlap") is { } o ? double.Parse(o, System.Globalization.CultureInfo.InvariantCulture) : 90);
        foreach (var p in ps) Console.WriteLine($"piece {p.N:D2}: core {p.CoreStart:0}-{p.CoreEnd:0} s, context {p.Start:0}-{p.End:0} s, {new FileInfo(Path.Combine(dir, Chunks.Folder, $"{p.N:D2}.prompt.md")).Length / 1024} KB");
        Console.WriteLine($"describe chunks: {ps.Count} piece(s) in {Path.Combine(dir, Chunks.Folder)}");
        return 0;
    }

    /// <summary>0.13.138 `describe chunk-check --export <folder> --piece N [--from <reply>]`: expands and checks a piece's reply (default chunks/NN.reply.txt) into chunks/NN.checked.json and a readable chunks/NN.lines.txt.</summary>
    static int ChunkCheck(Args a)
    {
        var dir = a.Get("export") ?? throw new ArgumentException("describe chunk-check --export <folder> --piece N [--from <reply>]");
        var n = int.Parse(a.Get("piece") ?? throw new ArgumentException("--piece N"));
        var from = a.Get("from") ?? Path.Combine(dir, Chunks.Folder, $"{n:D2}.reply.txt");
        var r = Chunks.Check(dir, n, File.ReadAllText(from));
        foreach (var e in r.Errors) Console.WriteLine("ERROR: " + e);
        if (r.Errors.Count > 0) return 1;
        File.WriteAllText(Path.Combine(dir, Chunks.Folder, $"{n:D2}.checked.json"), r.Checked.ToJsonString(Roster.Pretty));
        File.WriteAllText(Path.Combine(dir, Chunks.Folder, $"{n:D2}.lines.txt"), r.Readable);
        foreach (var x in r.Notes) Console.WriteLine("note: " + x);
        Console.WriteLine($"describe chunk-check: piece {n}: {r.Checked["stats"]!.ToJsonString()}");
        return 0;
    }

    /// <summary>ingest v3 (2026-12-08): the review's corrections applied, tags, period, faces, verdict, critic; the drama row. Dry run only in this build: no write path, no store access.</summary>
    static int IngestV3(Args a, string id, string exportDir)
    {
        if (a.Has("write")) { Console.WriteLine("describe ingest --v3: --write is not available yet (dry run only until the owner says so)"); return 2; }
        var work = Path.Combine(Path.GetTempPath(), "indexnode-ingest-v3", id);
        // 0.13.170: a describe run folder (the windowed flow) goes through the adapter; an old step-by-step export is read as before
        var (p3, why3) = WindowedEntry.IsRun(exportDir) ? WindowedEntry.Plan(exportDir, id, Protocol.NowUtc(), work, a.Has("allow-unfixed"), a.Get("drama"), problems: []) : Entry.FromStepsV3(exportDir, id, Protocol.NowUtc(), work, a.Get("drama"));
        if (WindowedEntry.IsRun(exportDir)) Console.WriteLine($"describe ingest: {id}: describe run folder: v3 layout written to {Path.Combine(exportDir, WindowedEntry.Sub)} (the run's own files are untouched)");
        if (p3 == null) { Console.WriteLine($"describe ingest: {id}: not written (v3):"); foreach (var w in why3) Console.WriteLine("  - " + w); return 1; }
        Console.WriteLine($"describe ingest: {id}: v3 dry run: the upload row gets {p3.Upload.Row.Count} entry properties:");
        foreach (var (k, v) in p3.Upload.Row) { var t = v?.ToString() ?? ""; Console.WriteLine($"  {k,-17} {(t.Length > 110 ? t.Head(110) + $"... ({t.Length} characters)" : t)}"); }
        foreach (var (name, bytes) in p3.Upload.Blobs) Console.WriteLine($"  blob videos/{id}/{name} ({bytes.Length:N0} bytes)");
        Console.WriteLine($"  drama row {p3.DramaKey}: {p3.DramaRow.ToJsonString()}");
        Console.WriteLine($"  portraits (already in videos/{id}/; the faces call's pick where it made one, else the cast step's portrait_<face>.jpg): {string.Join(", ", p3.Portraits)}");
        foreach (var n in p3.Upload.Notes) Console.WriteLine("  note: " + n);
        Console.WriteLine("dry run: nothing written"); return 0;
    }

    static async Task<int> EntryAsync(Args a)
    {
        var sub = a.Positional[0]; var id = a.Get("job") ?? throw new ArgumentException($"describe {sub} --job <upload id> ...");
        if (sub == "ingest" && a.Has("v3") && a.Get("export") is { } v3dir) return IngestV3(a, id, v3dir);
        var cfg = NodeConfig.Load(); var ct = CancellationToken.None;
        if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        var ehttp = Commands.NewHttp(); var raw = new RestStore(ehttp, cfg.Sas); var paths = new Paths(a.Get("prefix") ?? "index/");
        if (cfg.HasTable) MediaTables.Attach(raw, cfg.OpenTable(ehttp));   // 0.13.138: the entry write goes to the media table (as the node commands attach it at start)
        var src = new StoreJob(StageZipStore.Wrap(raw), paths, id);
        async Task<JsonObject?> VideoOf(string u) => await raw.GetAsync(paths.Video(u, "video.json"), ct) is { } b ? JsonNode.Parse(b.Data) as JsonObject : null;
        var video = await VideoOf(id) ?? throw new ArgumentException($"no upload {id} (no videos/{id}/video.json)");
        if (sub == "export")
        {
            var outDir = a.Get("out") ?? throw new ArgumentException("describe export --job <id> --out <folder>");
            var step = a.Get("step") ?? "entry";
            var m = await Entry.ExportAsync(src, video, outDir, ct, async u => (string?)(await VideoOf(u))?["youtube"]?["title"], a.Has("images"), step, a.Get("hide")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            Console.WriteLine($"describe export: {outDir}: {string.Join(", ", ((JsonArray)m["files"]!).Select(x => (string)x!).Where(x => x != "text.zh.txt"))}, text.zh.txt ({m["cues"]} lines, {m["textChars"]} characters), {((JsonArray)m["images"]!).Count} picture(s) (--images to add them), manifest.json; the answer goes to {m["answerFile"]} (step {step})");
            return 0;
        }
        if (a.Get("export") is { } exportDir)   // 0.13.138: the entry from the pipeline's step outputs, with the checks across the steps (owner)
        {
            var (sp, why) = Entry.FromSteps(exportDir, id, Protocol.NowUtc());
            if (sp == null) { Console.WriteLine($"describe ingest: {id}: not written:"); foreach (var w in why) Console.WriteLine("  - " + w); return 1; }
            if (a.Get("portraits") is { } pdir2)   // 0.13.142: the cast stage's portrait of each cast member's faces, to look at (read-only; written only to that folder as <face>.jpg)
            {
                Directory.CreateDirectory(pdir2);
                foreach (var l in JsonNode.Parse((string)sp.Row["entryCast"]!)!.AsArray().OfType<JsonObject>())
                    foreach (var fc in (l["faces"] as JsonArray)?.Select(x => (int?)x) ?? [])
                        if (fc is { } c && !File.Exists(Path.Combine(pdir2, $"{c}.jpg")) && await src.ReadAsync($"cast/portrait_{c}.jpg", ct) is { } pb) File.WriteAllBytes(Path.Combine(pdir2, $"{c}.jpg"), pb);
                // the faces no cast member has, seen at least OtherMinSamples times (about a minute on screen): "Other appearances" (owner 2026-12-03: "face shots for other characters
                // that aren't named ... It would need to have over a certain number of occurrences")
                foreach (var g in Chunks.FacesAt(exportDir).SelectMany(f => f.Clusters).GroupBy(c => c).Where(g => g.Count() >= OtherMinSamples))
                    if (!File.Exists(Path.Combine(pdir2, $"{g.Key}.jpg")) && await src.ReadAsync($"cast/portrait_{g.Key}.jpg", ct) is { } ob) File.WriteAllBytes(Path.Combine(pdir2, $"{g.Key}.jpg"), ob);
                Console.WriteLine($"describe ingest: portraits in {pdir2}: {Directory.GetFiles(pdir2, "*.jpg").Length}");
            }
            Console.WriteLine($"describe ingest: {id}: the upload row gets {sp.Row.Count} entry properties:");
            foreach (var (k, v) in sp.Row) { var t = v?.ToString() ?? ""; Console.WriteLine($"  {k,-17} {(t.Length > 110 ? t.Head(110) + $"... ({t.Length} characters)" : t)}"); }
            foreach (var (name, bytes) in sp.Blobs) Console.WriteLine($"  blob videos/{id}/{name} ({bytes.Length:N0} bytes)");
            foreach (var n in sp.Notes) Console.WriteLine("  note: " + n);
            if (!a.Has("write")) { Console.WriteLine("dry run: nothing written (add --write to write the row and the blobs)"); return 0; }
            var stable = MediaTables.For(raw) ?? throw new InvalidOperationException("no media table: 'indexnode config set-media-table-sas <url>' (or INDEXNODE_MEDIA_TABLE_SAS_URL)");
            Console.WriteLine($"describe ingest: written ({await Entry.WriteAsync(raw, paths, stable, sp, ct)} request(s))"); return 0;
        }
        var from = a.Get("from") ?? throw new ArgumentException("describe ingest --job <id> (--export <folder> | --from <answer.json>) [--write]");
        var answer = JsonNode.Parse(File.ReadAllText(from)) as JsonObject ?? throw new ArgumentException(from + " is not a JSON object");
        double dur = video["youtube"]?["durationSeconds"] is JsonValue dsv ? (dsv.TryGetValue<double>(out var dn) ? dn : double.TryParse(dsv.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv) ? dv : 0) : 0;   // a number, or a number written as text
        var clusters = await src.ReadAsync("cast/clusters.json", ct) is { } cb && JsonNode.Parse(cb)?["clusters"] is JsonArray ca ? ca.OfType<JsonObject>().Select(c => (int)c["id"]!).ToList() : null;
        var plan = Entry.Check(answer, id, dur, clusters, Protocol.NowUtc());
        // the cast's faces from their speaking times: the text track's lines and the main clusters' faces (cast/faces.json); no picture is looked at
        var track = TextTrack.Merge(DescribeJob.TextCues(await src.ReadAsync("ocr/subs.zh.vtt", ct)), DescribeJob.TextCues(await src.ReadAsync("asr/" + Transcribe.ModelName + ".zh.vtt", ct))).Select(c => new SpeakerFaces.Line(c.Start, c.End)).ToList();
        var main = await src.ReadAsync("cast/clusters.json", ct) is { } cb2 && JsonNode.Parse(cb2)?["clusters"] is JsonArray ca2 ? ca2.OfType<JsonObject>().Where(c => (bool?)c["main"] == true).Select(c => (int)c["id"]!).ToHashSet() : [];
        var faces = await src.ReadAsync("cast/faces.json", ct) is { } fb && JsonNode.Parse(fb)?["faces"] is JsonArray fa ? fa.OfType<JsonObject>().Where(f => main.Contains((int?)f["cluster"] ?? -1)).Select(f => new SpeakerFaces.Face((double)f["t"]!, (int)f["cluster"]!)).ToList() : [];
        Console.WriteLine($"describe ingest: faces from speaking times ({track.Count} lines, {faces.Count} faces of {main.Count} main clusters):");
        foreach (var line in Entry.ApplyFaces(plan, track, faces)) Console.WriteLine("  " + line);
        if (a.Get("portraits") is { } pdir)   // the cast step's portrait of each matched cast member, to look at (read-only; written only to that folder)
        {
            Directory.CreateDirectory(pdir);
            foreach (var l in JsonNode.Parse((string)plan.Row["entryCast"]!)!.AsArray().OfType<JsonObject>())
                if ((string?)l["portrait"] is { } pp && await src.ReadAsync(pp, ct) is { } pb) { var f = Path.Combine(pdir, $"{((string?)l["character"]?["en"] ?? "lead").Replace(' ', '_')}_{l["cluster"]}.jpg"); File.WriteAllBytes(f, pb); Console.WriteLine("  portrait " + f); }
        }
        Console.WriteLine($"describe ingest: {id}: the upload row gets {plan.Row.Count} entry properties:");
        foreach (var (k, v) in plan.Row) { var t = v?.ToString() ?? ""; Console.WriteLine($"  {k,-17} {(t.Length > 110 ? t.Head(110) + $"... ({t.Length} characters)" : t)}"); }
        foreach (var (name, bytes) in plan.Blobs) Console.WriteLine($"  blob videos/{id}/{name} ({bytes.Length:N0} bytes)");
        foreach (var n in plan.Notes) Console.WriteLine("  note: " + n);
        if (!a.Has("write")) { Console.WriteLine("dry run: nothing written (add --write to write the row and the blobs)"); return 0; }
        var table = MediaTables.For(raw) ?? throw new InvalidOperationException("no media table: 'indexnode config set-media-table-sas <url>' (or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        int reqs = await Entry.WriteAsync(raw, paths, table, plan, ct);
        Console.WriteLine($"describe ingest: written ({reqs} request(s))"); return 0;
    }

    /// <summary>Keeps every JSON answer of the model in a folder (describe --raw-dir), to look at what the post-processing was given.</summary>
    sealed class RecordingChat : IChat
    {
        readonly IChat inner; readonly string dir; int n;
        public RecordingChat(IChat inner, string dir) { this.inner = inner; this.dir = dir; Directory.CreateDirectory(dir); }
        public Task<string> ChatAsync(string model, System.Text.Json.Nodes.JsonNode content, CancellationToken ct) => inner.ChatAsync(model, content, ct);
        public async Task<System.Text.Json.Nodes.JsonObject> JsonAsync(string model, System.Text.Json.Nodes.JsonNode content, string tool, CancellationToken ct)
        {
            var r = await inner.JsonAsync(model, content, tool, ct);
            File.WriteAllText(Path.Combine(dir, $"{Interlocked.Increment(ref n):D2}-{tool}.json"), r.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return r;
        }
    }

    public static int MedusaSetup(Args a)
    {
        var cfg = NodeConfig.Load(); bool noSas = a.Has("no-sas");
        var o = new MedusaSetup.Options(cfg.Sas, a.Get("name"), a.Get("conditions") ?? "wifi+charging", a.Get("daily-cap") is { } dc ? int.Parse(dc) : 20,
            a.Get("budget") is { } b ? int.Parse(b) : null, a.Get("schedule"), a.Get("window"), a.Get("max-height") is { } mh ? int.Parse(mh) : 480);
        // 0.13.42: the phone is a downloader like this node, so it gets this node's check server (config check.url and its token) unless --no-check
        if (!a.Has("no-check") && cfg.Downloader() is { HasCheck: true } dl) o = o with { CheckUrl = dl.CheckUrl, CheckToken = dl.CheckToken };
        Console.Write(IndexNode.MedusaSetup.Run(o, a.Has("qr"), a.Get("file"), a.Get("dir"), noSas));
        return 0;
    }
}
