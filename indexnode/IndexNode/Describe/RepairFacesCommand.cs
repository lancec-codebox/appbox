using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode describe repair-faces &lt;id&gt;|--ids &lt;file&gt; [--dry-run] [--out-local &lt;dir&gt;] [--limit N]` (face pairing v1, 2026-12-19): re-pairs the faces of already-described entries from their stored data.
/// Reads per upload (read-only unless applying): the upload row (entryCast, entryFaces, entryTags), entry/claims.en.json, and cast/faces.json from cast.zip BY BYTE RANGE (end record, central directory, that one member;
/// a ghosted cast.zip is hydrated by the first range read). The alias question is the only model call. The per-box breaker stays: each drama runs in one metered step with its own budget.
/// </summary>
public static class RepairFacesCommand
{
    public const int StepBudget = 40;

    sealed record Loaded(string Upload, TableRow Row, JsonArray Cast, JsonArray Faces, JsonArray Claims, Dictionary<int, List<double>> Samples, string? Pov, string Plot = "");

    public static async Task<int> RunAsync(Args a)
    {
        var ct = CancellationToken.None;
        bool dry = a.Has("dry-run") || a.Has("dry");
        var outDir = a.Get("out-local"); if (dry && outDir == null) throw new ArgumentException("describe repair-faces --dry-run needs --out-local <dir>");
        var ids = new List<string>();
        var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);   // --dry-run takes a following value elsewhere (describe ending --dry-run 5): here it is a flag, so the value is an id
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        if (a.Get("limit") is { } lim) ids = ids.Take(int.Parse(lim)).ToList();
        if (ids.Count == 0) throw new ArgumentException("describe repair-faces <id>|--ids <file> [--dry-run] [--out-local <dir>] [--limit N]");
        if (a.Get("from-input") is { } fi)
        {   // offline replay of a saved <id>.input.json (--keep-input): no store, no model unless --alias-model is given
            var inp = JsonNode.Parse(File.ReadAllText(fi))!.AsObject();
            var smp = ((JsonObject)inp["samples"]!).ToDictionary(kv => int.Parse(kv.Key), kv => ((JsonArray)kv.Value!).Select(x => (double)x!).ToList());
            var al = new AliasAsker(Commands.NewHttp(), a);
            var oo = RepairFaces.Repair((JsonArray)inp["cast"]!, (JsonArray)inp["faces"]!, (JsonArray)inp["claims"]!, smp, inp["pov"]?.ToString(), a.Has("alias-model") ? q => al.Ask(q) : q => a.Get("alias") == "yes" ? true : false);
            var rp = new JsonObject(); foreach (var kv in oo.Report) rp[kv.Key] = kv.Value?.DeepClone();
            if (outDir != null) { Directory.CreateDirectory(outDir); File.WriteAllText(Path.Combine(outDir, "offline.repair.json"), rp.ToJsonString(Roster.Pretty)); }
            foreach (var c in (JsonArray)oo.Report["after"]!) Console.WriteLine($"{c!["c"]} {c["name"]} [{c["role"]}] {c["faces"]!.ToJsonString()}{(c["merged"] != null ? " merged->" + c["merged"] : "")}");
            foreach (var q in oo.Pairing.AliasQuestions) Console.WriteLine($"alias? {q["keepName"]} / {q["dropName"]} f{q["face"]}: {q["answer"]}");
            foreach (var pr in oo.Pairing.Problems) Console.WriteLine("problem: " + pr["what"]);
            return 0;
        }
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas) || !cfg.HasTable) throw new InvalidOperationException("repair-faces needs the store SAS and the media table (INDEXNODE_SAS_URL, then INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        var http = Commands.NewHttp();
        var raw = new RestStore(http, cfg.Sas); var paths = new Paths(a.Get("prefix") ?? "index/");
        var store = new OpCountingStore(raw, dry);
        IMediaTable table = cfg.OpenCommandTable(http, dry);   // 2026-12-20: the dh-table Worker (D1) when INDEXNODE_TABLE_URL is set, else the Azure table
        if (outDir != null) Directory.CreateDirectory(outDir);
        var alias = new AliasAsker(http, a);
        int applied = 0, dramas = 0, rowsChanged = 0, leadsChanged = 0, aliases = 0, failed = 0, merged = 0;
        foreach (var raw0 in ids)
        {
            var id = Resolve(raw0, a.Get("export"));
            var sw = Stopwatch.StartNew();
            try
            {
                using var step = StoreMeter.Current.BeginStep(StepBudget, "repair-faces " + id, "repair-faces", id);
                var l = await LoadAsync(store, table, paths, id, ct);
                var o = RepairFaces.Repair(l.Cast, l.Faces, l.Claims, l.Samples, l.Pov, q => alias.Ask(q), null, l.Plot);
                dramas++; rowsChanged += o.Changes.Count; leadsChanged += o.LeadChanges; aliases += o.Pairing.AliasQuestions.Count; merged += o.Merges;
                var rep = new JsonObject { ["upload"] = id, ["pov"] = l.Pov, ["entryVersion"] = l.Row.Num("entryVersion"), ["dryRun"] = dry, ["storeReads"] = store.Reads };
                foreach (var kv in o.Report) rep[kv.Key] = kv.Value?.DeepClone();
                if (outDir != null)
                {
                    await CopyPortraitsAsync(store, paths, id, l, o, outDir, ct);
                    await File.WriteAllTextAsync(Path.Combine(outDir, id + ".repair.json"), rep.ToJsonString(Roster.Pretty), ct);
                    if (a.Has("keep-input")) await File.WriteAllTextAsync(Path.Combine(outDir, id + ".input.json"), new JsonObject { ["cast"] = l.Cast.DeepClone(), ["faces"] = l.Faces.DeepClone(), ["claims"] = l.Claims.DeepClone(), ["pov"] = l.Pov,
                        ["samples"] = new JsonObject(l.Samples.Select(kv => KeyValuePair.Create(kv.Key.ToString(), (JsonNode?)new JsonArray(kv.Value.Select(t => (JsonNode?)Math.Round(t, 1)).ToArray())))) }.ToJsonString(), ct);
                }
                Console.WriteLine($"{id}: {o.Changes.Count} row(s) changed ({o.LeadChanges} lead), {o.Pairing.AliasQuestions.Count} alias question(s), {o.Merges} merge(s), {o.Pairing.Problems.Count} problem row(s); {l.Samples.Count} face(s), {store.Reads} read(s) so far; {sw.Elapsed.TotalSeconds:F1}s");
                if (!dry && o.Changes.Count > 0)
                {   // apply, one upload at a time: the changed cast and face rows, entryVersion + 1, the repair in the problems record (one merge of the upload row)
                    var what = string.Join("; ", o.Changes.Select(c => $"{c["role"]} {c["name"]}: faces {c["before"]!.ToJsonString()} -> {c["after"]!.ToJsonString()}" + (c["merged"] != null ? $" (merged into {c["merged"]})" : "") + $" ({c["why"]})"));
                    var props = RepairRecord.Props(l.Row, new JsonObject { ["entryCast"] = o.Cast.ToJsonString(), ["entryFaces"] = o.FaceRows.ToJsonString() }, "repair:faces", "faces", "cast.face", what);
                    await table.MergeAsync(MediaTables.Upload, id, props, ct); applied++;
                    Console.WriteLine($"{id}: applied (entryVersion {l.Row.Num("entryVersion")} -> {props["entryVersion"]})");
                }
            }
            catch (Exception e) { failed++; Console.WriteLine($"{id}: FAILED {Redact(e.Message)}"); }
        }
        Console.WriteLine($"totals: {dramas} drama(s), {rowsChanged} row(s) changed, {leadsChanged} lead(s) changed, {aliases} alias question(s) ({merged} confirmed), {failed} failed, {applied} applied; store reads {store.Reads} (writes {store.Writes})");
        return failed == 0 ? 0 : 1;
    }

    public static string Redact(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"sig=[^&\s""']+", "sig=REDACTED");

    /// <summary>A drama id (g-...) resolves to its described upload from the export folder; an upload id is itself.</summary>
    internal static string Resolve(string id, string? export)
    {
        var f = Path.Combine(export ?? "Q:/src/workspace/drama-index/entries-export-20261219", "entries", "v1", "d", id + ".json");
        if (!File.Exists(f)) return id;   // an upload id
        return JsonNode.Parse(File.ReadAllText(f))?["describedUpload"]?.GetValue<string>() ?? throw new InvalidOperationException($"{id}: no describedUpload in the export");
    }

    static async Task<Loaded> LoadAsync(OpCountingStore store, IMediaTable table, Paths paths, string id, CancellationToken ct)
    {
        var row = await table.GetAsync(MediaTables.Upload, id, ["entryCast", "entryFaces", "entryTags", "entryVersion", "entryClaimsBlob", "entryPlotOutline", "entryPlotBlob", "entryProblems", "entryCover", "entryCoverCast"], ct) ?? throw new InvalidOperationException($"{id}: no upload row");
        if (row.Num("entryVersion") is not { } v || v < 1) throw new InvalidOperationException($"{id}: no entry");
        var cast = JsonNode.Parse(row.Str("entryCast") ?? "[]") as JsonArray ?? [];
        var faces = JsonNode.Parse(row.Str("entryFaces") ?? "[]") as JsonArray ?? [];
        var tags = (JsonNode.Parse(row.Str("entryTags") ?? "[]") as JsonArray ?? []).OfType<JsonObject>().Select(t => t["tag"]?.ToString() ?? "").ToList();
        var pov = tags.FirstOrDefault(t => t.EndsWith("-pov", StringComparison.OrdinalIgnoreCase) && (t.StartsWith("female", StringComparison.OrdinalIgnoreCase) || t.StartsWith("male", StringComparison.OrdinalIgnoreCase)));
        var cb = (await store.GetAsync(paths.Video(id, row.Str("entryClaimsBlob") is { Length: > 0 } cbn ? cbn : "entry/claims.en.json"), ct))?.Data ?? throw new InvalidOperationException($"{id}: no entry/claims.en.json");
        var claims = (JsonNode.Parse(cb) as JsonObject)?["claims"] as JsonArray ?? [];
        var samples = await ReadSamplesAsync(store, paths, id, ct);
        var plot = row.Str("entryPlotOutline") is { Length: > 0 } po ? po : row.Str("entryPlotBlob") is { Length: > 0 } pb ? System.Text.Encoding.UTF8.GetString((await store.GetAsync(paths.Video(id, pb), ct))?.Data ?? []) : "";
          return new Loaded(id, row, cast, faces, claims, samples, pov, plot);
    }

    /// <summary>cast/faces.json from cast.zip: the end record, the central directory and that one member by byte range (a ghost is hydrated by the first read).</summary>
    internal static async Task<Dictionary<int, List<double>>> ReadSamplesAsync(IStore store, Paths paths, string id, CancellationToken ct)
    {
        var bytes = await ReadCastMemberAsync(store, paths, id, "cast/faces.json", ct) ?? throw new InvalidOperationException($"{id}: cast.zip has no cast/faces.json");
        var d = new Dictionary<int, List<double>>();
        var arr = (JsonNode.Parse(bytes) as JsonObject)?["faces"] as JsonArray ?? [];
        foreach (var x in arr.OfType<JsonObject>())
            if (x["cluster"] is JsonValue cv && cv.TryGetValue<int>(out var c) && c >= 0 && x["t"] is JsonValue tv && tv.TryGetValue<double>(out var t)) (d.TryGetValue(c, out var l) ? l : d[c] = []).Add(t);
        return d;
    }

    /// <summary>A face's stills for the reviewers: cast.zip's portrait and head shots, else the stored entry portrait.</summary>
    internal static async Task<IReadOnlyList<byte[]>> StillsAsync(IStore store, Paths paths, string id, int face, CancellationToken ct)
    {
        var res = new List<byte[]>();
        if (await ReadCastMemberAsync(store, paths, id, $"cast/portrait_{face}.jpg", ct) is { Length: > 0 } p) res.Add(p);
        for (int k = 0; k < 4 && res.Count < 3; k++) if (await ReadCastMemberAsync(store, paths, id, $"cast/cand_hs_{face}_{k}.jpg", ct) is { Length: > 0 } b) res.Add(b);
        if (res.Count == 0 && (await store.GetAsync(paths.Video(id, EntryPictures.PortraitBlob(face)), ct))?.Data is { Length: > 0 } d) res.Add(d);
        return res;
    }

    static async Task<byte[]?> ReadCastMemberAsync(IStore store, Paths paths, string id, string member, CancellationToken ct)
    {
        var blob = paths.Video(id, "cast.zip");
        var head = await ZipOpen.HeadReadableAsync(store, blob, ct); if (head == null) return null;
        IZipSource src = new BlobZipSource(store, blob, head.Size, head.ETag, head.Metadata.GetValueOrDefault("idx_sha256"));
        var e = (await ZipFormat.ReadDirectoryAsync(src, ct, tailHint: 8192)).FirstOrDefault(x => x.Name.EndsWith(member, StringComparison.Ordinal));
        return e == null ? null : await ZipFormat.ReadMemberAsync(src, e, ct);
    }

    /// <summary>For each lead whose face changed: before and after portraits into the out folder (the stored entry portrait, else the cast.zip head shot of the face's picked candidate).</summary>
    static async Task CopyPortraitsAsync(IStore store, Paths paths, string id, Loaded l, RepairFaces.Outcome o, string outDir, CancellationToken ct)
    {
        var dir = Path.Combine(outDir, id + "-portraits");
        foreach (var ch in o.Changes.Where(c => RoleLabels.IsLead(c["role"]?.ToString()) || RoleLabels.IsSecond(c["role"]?.ToString())))
            foreach (var key in new[] { "before", "after" })
                foreach (var f in (ch[key] as JsonArray ?? []).Select(x => (int)x!))
                {
                    var file = Path.Combine(dir, $"{ch["c"]}_{key}_f{f}.jpg"); if (File.Exists(file)) continue;
                    byte[]? b = (await store.GetAsync(paths.Video(id, EntryPictures.PortraitBlob(f)), ct))?.Data;
                    if (b == null && l.Faces.OfType<JsonObject>().FirstOrDefault(r => (int?)r["face"] == f) is { } fr && Entry.PortraitOf(fr)?["headShot"]?.ToString() is { } hs) b = await ReadCastMemberAsync(store, paths, id, hs, ct);
                    if (b == null) continue;
                    Directory.CreateDirectory(dir); await File.WriteAllBytesAsync(file, b, ct);
                }
    }

    /// <summary>The alias confirmation: one short call (record_alias) to the reviewer endpoint (the hexad gateway's claude-sonnet-5.5 (default while gpt-6.2-sol-1 returns 403; --alias-model overrides) when HEXAD_GATEWAY_URL is set, else the fix-up reviewer list).</summary>
    sealed class AliasAsker(HttpClient http, Args a)
    {
        readonly IReadOnlyList<ReviewerEndpoint> list = Endpoints(a);
        static IReadOnlyList<ReviewerEndpoint> Endpoints(Args a)
        {
            var url = a.Get("alias-base-url") ?? (Environment.GetEnvironmentVariable("HEXAD_GATEWAY_URL") is { Length: > 0 } g ? g.TrimEnd('/') + "/v1" : null);
            return url == null ? ReviewerEndpoints.Default()
                : [new ReviewerEndpoint { Name = "hexad", BaseUrl = url, Model = a.Get("alias-model") ?? "claude-sonnet-5.5", Protocol = AiConfig.ApiChat, Credential = a.Get("alias-base-url") != null ? "none" : "env:HEXAD_GATEWAY_KEY" }];
        }

        public static string Prompt(FacePairer.AliasQuestion q) => FacePairer.AliasPrompt(q);

        public bool? Ask(FacePairer.AliasQuestion q)
        {
            try
            {
                var r = ReviewerEndpoints.CallAsync(list, http, "low", null, Environment.GetEnvironmentVariable, Prompt(q), "alias", CancellationToken.None).GetAwaiter().GetResult();
                if (FacePairer.AliasVerdict(r.Answer, q) is { } b) return b;
                Console.Error.WriteLine("alias: no answer: " + Redact(string.Join("; ", r.Tried)));
            }
            catch (Exception e) { Console.Error.WriteLine("alias: call failed: " + Redact(e.Message)); }
            return null;
        }
    }
}
