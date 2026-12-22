using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>The live read-only environment: R2 (entries, images, links, centres), the store (face tables) and the ONNX face models.</summary>
public sealed class LiveEnv(IBlobSource r2, IFaceProbe? probe, Centres? centres, IStore? store, Paths paths, IReadOnlySet<string>? indexIds = null, string? cacheDir = null, long cacheCapBytes = 0) : IValidateEnv
{
    public long LinksFromHead, LinksFromOld;   // entries whose links came from people/head.json's version / from the old people/ folder
    public string? LinksBase;                  // what the head resolved to (null: no usable head, the old people/ links were read)
    readonly SemaphoreSlim headGate = new(1); bool headRead;

    async Task<string> LinksPrefixAsync(CancellationToken ct)
    {
        await headGate.WaitAsync(ct);
        try
        {
            if (!headRead)
            {
                headRead = true;
                try
                {
                    if (await r2.GetAsync("people/head.json", ct) is { } hb && JsonNode.Parse(hb) is JsonObject h)
                    {
                        var v = h["version"] is JsonValue jv ? (jv.TryGetValue<string>(out var vs) ? vs : jv.ToString()) : null;
                        var custom = h["links"] is JsonValue lv && lv.TryGetValue<string>(out var ls) ? ls : null;
                        if (!string.IsNullOrEmpty(custom)) LinksBase = custom.TrimEnd('/') + "/";
                        else if (!string.IsNullOrEmpty(v)) LinksBase = (v.StartsWith("people") ? v : "people-" + v).TrimEnd('/') + "/links/";
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException) { Console.WriteLine("WARNING: people/head.json unreadable (" + e.GetType().Name + "): reading the OLD people/links"); }
                Console.WriteLine(LinksBase != null ? $"identity links: people/head.json -> {LinksBase}" : "WARNING: no usable people/head.json: identity links are read from the OLD people/links/ and may be stale");
            }
            return LinksBase ?? "people/links/";
        }
        finally { headGate.Release(); }
    }

    /// <summary>An entry's store reads are done: the cache is checked against its cap, then the upload's downloaded zips and .part files go (the cleanup a claim end runs).</summary>
    public void ReleaseUpload(string upload)
    {
        if (store == null) return;
        try { if (cacheDir != null) ValidateCache.Check(cacheDir, cacheCapBytes); }
        finally { StageZipStore.ReleaseAll(store, upload); }
    }

    public IReadOnlySet<string>? IndexIds => indexIds;
    public IBlobSource R2 => r2; public IFaceProbe? Probe => probe; public Centres? Centres => centres;

    public async Task<JsonObject?> LinksAsync(string dramaId, CancellationToken ct)
    {
        var pre = await LinksPrefixAsync(ct);
        var b = await r2.GetAsync($"{pre}{dramaId}.json", ct);
        if (b != null) { if (LinksBase != null) Interlocked.Increment(ref LinksFromHead); else Interlocked.Increment(ref LinksFromOld); }
        else if (LinksBase != null && await r2.GetAsync($"people/links/{dramaId}.json", ct) is { } ob) { b = ob; Interlocked.Increment(ref LinksFromOld); }   // fallback, counted and reported
        return b != null ? JsonNode.Parse(b) as JsonObject : null;
    }

    /// <summary>Appearances per face (cluster) number: the cluster's own count when cast/clusters.json has one, else the faces of cast/faces.json tallied by their cluster.</summary>
    readonly SemaphoreSlim storeGate = new(1); DateTime storeNext = DateTime.MinValue;
    public double StorePerSecond = 0.4;   // uploads per second: one upload's cast.zip is about 5 store ops, so 0.4 is ~120 ops/min against the 200/min per-box breaker (--store-rate sets it)

    /// <summary>One upload's face table, paced; a store-budget refusal waits and tries again instead of failing the entry.</summary>
    public async Task<Dictionary<int, int>?> AppearancesAsync(string upload, CancellationToken ct)
    {
        if (store == null) return null;
        for (int attempt = 0; ; attempt++)
        {
            await storeGate.WaitAsync(ct);
            try
            {
                var wait = storeNext - DateTime.UtcNow; if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                storeNext = DateTime.UtcNow.AddSeconds(1 / StorePerSecond);
                return await ReadAppearancesAsync(upload, ct);
            }
            catch (Exception e) when (e.GetType().Name == "StorageBudgetExceeded" && attempt < 20) { storeNext = DateTime.UtcNow.AddSeconds(30); }
            finally { storeGate.Release(); }
        }
    }

    async Task<Dictionary<int, int>?> ReadAppearancesAsync(string upload, CancellationToken ct)
    {
        if (await FrameChunks.ReadAsync(store, paths.Video(upload, "cast/clusters.json"), ct) is { } cb && JsonNode.Parse(cb)?["clusters"] is JsonArray ca)
        {
            var d = new Dictionary<int, int>();
            foreach (var c in ca.OfType<JsonObject>())
            {
                if (c["id"] is not JsonValue iv || !iv.TryGetValue<int>(out var id)) { d.Clear(); break; }
                var n = new[] { "n", "count", "size", "samples", "faces" }.Select(f => c[f] is JsonValue v && v.TryGetValue<int>(out var x) ? (int?)x : null).FirstOrDefault(x => x != null);
                if (n == null) { d.Clear(); break; }
                d[id] = n.Value;
            }
            if (d.Count > 0) return d;
        }
        if (await FrameChunks.ReadAsync(store, paths.Video(upload, "cast/faces.json"), ct) is not { } fb || JsonNode.Parse(fb)?["faces"] is not JsonArray fa) return null;
        var tally = new Dictionary<int, int>();
        foreach (var f in fa.OfType<JsonObject>()) if (f["cluster"] is JsonValue cv && cv.TryGetValue<int>(out var c) && c >= 0) tally[c] = tally.GetValueOrDefault(c) + 1;
        return tally;
    }

    public async Task<byte[]?> FaceCropAsync(string upload, int k, CancellationToken ct)
    {
        if (store == null) return null;
        return await FrameChunks.ReadAsync(store, paths.Video(upload, $"cast/portrait_{k}.jpg"), ct);
    }
}

/// <summary>Scrfd (det_500m) + w600k_r50: the actor index's own models. One call at a time (the sessions are shared).</summary>
public sealed class OnnxProbe(Scrfd det, ArcFace emb) : IFaceProbe, IDisposable
{
    readonly object gate = new();
    public Rgb Decode(byte[] image) => InProcessMedia.DecodeImage(image);
    public List<ProbeFace> Faces(Rgb im)
    {
        lock (gate)
        {
            var dets = det.Detect(im).OrderByDescending(x => x.W * x.H).Take(8).ToList();
            if (dets.Count == 0) return [];
            var vecs = emb.EmbedBatch(dets.Select(x => Imaging.AlignFace(im, x.Kps)).ToList());
            return dets.Select((x, i) => { var v = vecs[i]; FaceMath.L2(v); return new ProbeFace(x.X, x.Y, x.W, x.H, x.Score, v); }).ToList();
        }
    }
    public void Dispose() { det.Dispose(); emb.Dispose(); }
}

/// <summary>`indexnode entries validate`: read-only; writes only report.tsv, summary.txt and examples/ under --out.</summary>
public static class EntriesValidateCommand
{
    public const string Usage = "entries validate [--ids <file>] [--limit N] [--out <dir>] [--checks schema,files,vectors,identity,cast,cover,credits,twostory,prominent,ready] [--resume] [--rate 10] [--store-rate 120] [--cache-max-gb 5] [--cache-dir <dir>] [--parallel 4] [--bucket dramahound-search] [--model mbf|r50] [--identity-cos 0.75] [--identity-fail 0.40] [--no-models] [--no-store]";
    static readonly Regex Secret = new(@"(?i)\b(key|token|sig|signature|secret)=[^&\s;""]+", RegexOptions.Compiled);
    public static string Redact(string s) => Secret.Replace(s, "$1=***");
    static string Cell(string s) => Redact(s).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    public static async Task<int> RunAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() != "validate") throw new ArgumentException(Usage);
        var outDir = a.Get("out") ?? "validate-out"; Directory.CreateDirectory(outDir);
        var checks = a.Get("checks") is { } cs ? cs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => EntryValidator.Resolve(x) ?? throw new ArgumentException($"unknown check '{x}'")).ToList() : null;
        string Env(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{n} is not set (the entries bucket's R2 credentials: DH_SEARCH_R2_ENDPOINT, DH_SEARCH_R2_ACCESS_KEY_ID, DH_SEARCH_R2_SECRET_ACCESS_KEY)");
        var http = Commands.NewHttp(); http.Timeout = TimeSpan.FromSeconds(120);
        var r2 = new R2Source(http, Env("DH_SEARCH_R2_ENDPOINT"), a.Get("bucket") ?? "dramahound-search", Env("DH_SEARCH_R2_ACCESS_KEY_ID"), Env("DH_SEARCH_R2_SECRET_ACCESS_KEY"), double.Parse(a.Get("rate") ?? "10", System.Globalization.CultureInfo.InvariantCulture));
        var ct = CancellationToken.None;
        if (a.Get("identity-cos") is { } ic) EntryValidator.IdentityCos = double.Parse(ic, System.Globalization.CultureInfo.InvariantCulture);
        if (a.Get("identity-fail") is { } ih) EntryValidator.IdentityHard = double.Parse(ih, System.Globalization.CultureInfo.InvariantCulture);
        var on = (checks ?? EntryValidator.AllChecks.ToList()).ToHashSet();

        Centres? centres = null; OnnxProbe? probe = null; IStore? store = null;
        if (!a.Has("no-models") && (on.Contains("4-identity") || on.Contains("5b-cover") || on.Contains("3-vectors")))
        {
            var (dp, _) = await Models.EnsureBuffaloSAsync(http, ct);
            // the actor index's centres are made from its main vectors: w600k_mbf (the r50 rows are a tie-break side vector), so mbf is the default; --model r50 for the other
            var model = (a.Get("model") ?? "mbf").ToLowerInvariant();
            var recPath = model switch { "mbf" => (await Models.EnsureBuffaloSAsync(http, ct)).Rec, "r50" => await CastReembed.ModelPathAsync("w600k_r50", http, ct), _ => throw new ArgumentException("--model mbf|r50") };
            probe = new OnnxProbe(new Scrfd(dp, 2), new ArcFace(recPath, 2));
            Console.WriteLine($"face model: w600k_{model}");
            var ver = a.Get("centres-version") ?? (JsonNode.Parse(await r2.GetAsync("actors-centres/index.json", ct) ?? throw new InvalidOperationException("actors-centres/index.json is not on R2"))?["version"]?.GetValue<string>() ?? throw new InvalidOperationException("actors-centres/index.json has no version"));
            var b = $"actors-centres/{ver}/";
            centres = Centres.Parse(await r2.GetAsync(b + "centres.i8", ct) ?? throw new InvalidOperationException(b + "centres.i8 missing"), await r2.GetAsync(b + "centres.json", ct) ?? throw new InvalidOperationException(b + "centres.json missing"));
            Console.WriteLine($"centres {ver}: {centres.Identities} identities");
        }
        var capGb = double.Parse(a.Get("cache-max-gb") ?? "5", System.Globalization.CultureInfo.InvariantCulture); var capBytes = (long)(capGb * (1L << 30));
        var cacheRoot = ValidateCache.Root(a.Get("cache-dir")); var cacheDir = ValidateCache.Dir(cacheRoot);
        if (!a.Has("no-store") && on.Contains("7b-prominent")) { var cfg = NodeConfig.Load(); if (!string.IsNullOrEmpty(cfg.Sas)) { try { StageZipStore.SweepStaleDirs(cacheRoot); } catch { } Directory.CreateDirectory(cacheDir); store = StageZipStore.Wrap(new OpCountingStore(new RestStore(http, cfg.Sas), true), cacheDir); Console.WriteLine($"zip cache {cacheDir}, cap {capGb} GB"); } /* the cast files are inside cast.zip */ else Console.WriteLine("no store SAS: check 7b will be skipped"); }
        using var _p = probe;
        var indexIds = JsonNode.Parse(await r2.GetAsync("entries/v1/index.json", ct) ?? throw new InvalidOperationException("entries/v1/index.json is not on R2")) is JsonArray ia ? ia.OfType<JsonObject>().Select(x => (string?)x["dramaId"]).OfType<string>().ToHashSet(StringComparer.Ordinal) : [];
        var env = new LiveEnv(r2, probe, centres, store, new Paths(a.Get("prefix") ?? "index/"), indexIds, cacheDir, capBytes);
        if (a.Get("store-rate") is { } sr) env.StorePerSecond = double.Parse(sr, System.Globalization.CultureInfo.InvariantCulture) / 60.0 / 5.0;   // ops/min -> uploads/s at ~5 ops each
        else if (a.Has("store-rate")) throw new ArgumentException("--store-rate <ops/min>");

        var listed = (await r2.ListAsync("entries/v1/d/", ct)).Where(k => k.EndsWith(".json")).Select(k => k["entries/v1/d/".Length..^5]).ToHashSet(StringComparer.Ordinal);
        Console.WriteLine($"entries/v1/d: {listed.Count} files; index.json: {indexIds.Count} rows; in d but not in the index {listed.Count(x => !indexIds.Contains(x))}; in the index but no file {indexIds.Count(x => !listed.Contains(x))}");
        var ids = listed.Concat(indexIds).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var idsFile = a.Has("ids") ? (a.Get("ids") is { } iv && iv != "true" ? iv : a.Positional.ElementAtOrDefault(1)) : null;
        if (idsFile != null)
        {
            var want = File.ReadAllLines(idsFile).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToHashSet(StringComparer.Ordinal);
            ids = ids.Where(i => want.Contains(i) || want.Contains("g-" + i) || (i.StartsWith("g-") && want.Contains(i[2..]))).ToList();
        }
        var reportPath = Path.Combine(outDir, "report.tsv"); var exDir = Path.Combine(outDir, "examples");
        var done = new HashSet<string>(StringComparer.Ordinal);
        if (a.Has("resume") && File.Exists(reportPath))
        {
            // append only: an entry whose rows are just an error row runs again and its new rows are appended after the old error row (the summary drops an error row that a later run superseded)
            var rows = File.ReadLines(reportPath).Skip(1).Select(l => l.Split('\t')).Where(p => p.Length > 1).ToList();
            var errored = rows.Where(p => p[1] == "error").Select(p => p[0]).Except(rows.Where(p => p[1] != "error").Select(p => p[0])).ToHashSet(StringComparer.Ordinal);
            foreach (var p in rows) if (!errored.Contains(p[0])) done.Add(p[0]);
            if (errored.Count > 0) Console.WriteLine($"resume: {errored.Count} entries ended in an error last time; they run again");
        }
        else { File.WriteAllText(reportPath, "dramaId\tcheck\tstatus\treason\n"); if (Directory.Exists(exDir)) Directory.Delete(exDir, true); }
        if (a.Get("limit") is { } lim) ids = ids.Take(int.Parse(lim)).ToList();
        var todo = ids.Where(i => !done.Contains(i)).ToList();
        Console.WriteLine($"{ids.Count} entries ({done.Count} already in the report); validating {todo.Count} with {string.Join(",", on.OrderBy(x => x, StringComparer.Ordinal))}");

        var examples = new Dictionary<string, int>();
        if (Directory.Exists(exDir)) foreach (var d in Directory.GetDirectories(exDir)) examples[Path.GetFileName(d)] = Directory.GetFiles(d).Length;
        int par = Math.Max(1, int.Parse(a.Get("parallel") ?? "4")), n = 0; var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < todo.Count; i += par)
        {
            var batch = todo.Skip(i).Take(par).ToList();
            var res = await Task.WhenAll(batch.Select(id => OneAsync(id, env, checks, ct)));
            foreach (var (results, files) in res)
            {
                File.AppendAllLines(reportPath, results.Select(r => $"{r.DramaId}\t{r.Check}\t{r.Status}\t{Cell(r.Reason)}"));
                foreach (var f in files)
                {
                    var c = examples.GetValueOrDefault(f.Check); if (c >= 20) continue;
                    var dir = Path.Combine(exDir, f.Check); Directory.CreateDirectory(dir); File.WriteAllBytes(Path.Combine(dir, f.Name), f.Bytes); examples[f.Check] = c + 1;
                }
            }
            n += batch.Count; if (n % 100 < par || n == todo.Count) Console.WriteLine($"{n}/{todo.Count} entries, {sw.Elapsed.TotalMinutes:0.0} min, {r2.Requests} R2 requests");
        }
        var all = ReadReport(reportPath);
        var linkNote = env.LinksBase != null ? $"identity links read from {env.LinksBase} ({env.LinksFromHead} entries; {env.LinksFromOld} fell back to the old people/ folder)" : (env.LinksFromOld > 0 ? $"WARNING: identity links were read from the OLD people/ folder ({env.LinksFromOld} entries): no usable people/head.json, so identity results may be stale-link artefacts" : "identity links: none read");
        Console.WriteLine(linkNote);
        File.WriteAllText(Path.Combine(outDir, "summary.txt"), Summary(all));
        Console.WriteLine(Summary(all));
        File.AppendAllText(Path.Combine(outDir, "summary.txt"), $"\nface model w600k_{(a.Get("model") ?? "mbf")}; identity: ok >= {EntryValidator.IdentityCos}, warn >= {EntryValidator.IdentityHard}, fail below; R2 requests this run {r2.Requests}\n{linkNote}\n");
        if (store != null) try { Directory.Delete(cacheDir, true); } catch { }
        return 0;
    }

    static async Task<(List<CheckResult>, List<ExampleFile>)> OneAsync(string id, IValidateEnv env, IReadOnlyCollection<string>? checks, CancellationToken ct)
    {
        try
        {
            var b = await env.R2.GetAsync($"entries/v1/d/{id}.json", ct);
            if (b == null) return ([new CheckResult(id, "1-schema", EntryValidator.Fail, "entry file missing")], []);
            JsonObject? e; try { e = JsonNode.Parse(b) as JsonObject; } catch (System.Text.Json.JsonException) { e = null; }
            if (e == null) return ([new CheckResult(id, "1-schema", EntryValidator.Fail, "entry file is not a JSON object")], []);
            return await EntryValidator.ValidateAsync(id, e, env, checks, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not CacheCapExceededException)
        {
            return ([new CheckResult(id, "error", EntryValidator.Fail, ex.GetType().Name + ": " + ex.Message)], []);
        }
    }

    public static List<CheckResult> ReadReport(string path)
    {
        var all = File.ReadLines(path).Skip(1).Select(l => l.Split('\t')).Where(p => p.Length >= 3).Select(p => new CheckResult(p[0], p[1], p[2], p.Length > 3 ? p[3] : "")).ToList();
        var good = all.Where(r => r.Check != "error").Select(r => r.DramaId).ToHashSet(StringComparer.Ordinal);
        return all.Where(r => r.Check != "error" || !good.Contains(r.DramaId)).ToList();   // an error row superseded by a later run of the entry is history
    }

    static string Shape(string reason) => Regex.Replace(reason, @"\d+(\.\d+)?|P\d{3,}|g-[\w-]+", "N");

    public static string Summary(IReadOnlyList<CheckResult> all)
    {
        var sb = new StringBuilder(); var statuses = new[] { "ok", "warn", "fail", "skip" };
        var entries = all.Select(r => r.DramaId).Distinct().Count();
        sb.AppendLine($"entries: {entries}; with a fail: {all.Where(r => r.Status == "fail").Select(r => r.DramaId).Distinct().Count()}; with a warn: {all.Where(r => r.Status == "warn").Select(r => r.DramaId).Distinct().Count()}");
        sb.AppendLine(); sb.AppendLine("check\t" + string.Join('\t', statuses));
        var order = EntryValidator.AllChecks.ToList();
        foreach (var g in all.GroupBy(r => r.Check).OrderBy(g => order.IndexOf(g.Key) < 0 ? 99 : order.IndexOf(g.Key)).ThenBy(g => g.Key, StringComparer.Ordinal))
            sb.AppendLine(g.Key + "\t" + string.Join('\t', statuses.Select(s => g.Count(r => r.Status == s))));
        foreach (var g in all.GroupBy(r => r.Check).OrderBy(g => order.IndexOf(g.Key) < 0 ? 99 : order.IndexOf(g.Key)).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var top = g.Where(r => r.Status is "fail" or "warn" or "skip" && r.Reason.Length > 0).SelectMany(r => r.Reason.Split("; ").Select(x => (Status: r.Status, Shape: Shape(x)))).GroupBy(x => (x.Status, x.Shape)).OrderByDescending(x => x.Count()).ThenBy(x => x.Key.Shape, StringComparer.Ordinal).Take(8).ToList();
            if (top.Count == 0) continue;
            sb.AppendLine(); sb.AppendLine($"top reasons, {g.Key}:");
            foreach (var t in top) sb.AppendLine($"  {t.Count(),6}  {t.Key.Status}  {t.Key.Shape}");
        }
        return sb.ToString();
    }
}
