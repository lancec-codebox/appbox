using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode describe repair-cast-ids [id...|--ids file|--all-affected] [--dry-run] [--export dir] [--limit N]` (owner, 2026-12-22): an entry whose cast step wrote names where roster ids belong lost every cast row
/// (Entry.cs dropped them) while entryFaces still holds the cN assignments. The roster is not stored, so the rows are rebuilt from the stored entry: id and name from the standing check:cast-roster problem rows
/// ("X is listed in the roster as c1"), faces from entryFaces, the role inferred (lead: the two most prominent faces whose character the description names; main when unsure). The repair is recorded as
/// cast:ids-restored (approximate) and needs:redescribe, and entryVersion + 1. Reads: the upload row and cast.zip's faces.json by byte range (the 200 ops/min breaker holds).
/// </summary>
public static class RepairCastIdsCommand
{
    static readonly string[] Skip = ["g-pb9TjVLmUow", "g-R1k_8b3soJg"];
    static readonly Regex Listed = new(@"listed in the roster as (c\d+)", RegexOptions.Compiled);

    /// <summary>Rebuilds the cast rows: (name, roster id) pairs from the problem rows, faces per id, appearances per face.</summary>
    public static (JsonArray Cast, List<string> Notes) Rebuild(IReadOnlyList<(string Name, string Id)> names, JsonArray faceRows, IReadOnlyDictionary<int, int> appearances, string description)
    {
        var notes = new List<string>();
        var byId = new Dictionary<string, (string Name, List<int> Faces)>();
        foreach (var (n, id) in names) if (!byId.ContainsKey(id)) byId[id] = (n, []);
        foreach (var f in faceRows.OfType<JsonObject>())
            if ((string?)f["c"] is { } c && (int?)f["face"] is { } fc && byId.TryGetValue(c, out var e)) e.Faces.Add(fc);
        int Screen(string id) => byId[id].Faces.Sum(f => appearances.GetValueOrDefault(f));
        var order = byId.Keys.OrderByDescending(Screen).ThenBy(k => int.TryParse(k.AsSpan(1), out var kn) ? kn : 0).ToList();
        var named = order.Where(id => description.Contains(byId[id].Name, StringComparison.OrdinalIgnoreCase) && byId[id].Faces.Count > 0).Take(2).ToHashSet();
        var cast = new JsonArray();
        foreach (var id in order)
        {
            var (name, faces) = byId[id]; bool han = name.Any(ch => ch >= '㐀' && ch <= '鿿');
            cast.Add(new JsonObject
            {
                ["role"] = named.Contains(id) ? RoleLabels.Lead : "main", ["villain"] = false, ["actor"] = null, ["actorEn"] = null, ["who"] = "",
                ["character"] = new JsonObject { ["en"] = han ? null : Cast.TitleCase(name), ["zh"] = han ? name : null, ["alt"] = new JsonArray() },
                ["cluster"] = faces.Count > 0 ? faces[0] : null, ["faces"] = new JsonArray(faces.Select(f => (JsonNode?)f).ToArray()),
            });
        }
        var unnamed = faceRows.OfType<JsonObject>().Select(f => (string?)f["c"]).Where(c => c != null && c != "?" && !byId.ContainsKey(c!)).Distinct().ToList();
        if (unnamed.Count > 0) notes.Add("faces on ids with no stored name (not restored): " + string.Join(",", unnamed));
        return (cast, notes);
    }

    static List<(string Name, string Id)> NamesOf(string? problems)
    {
        var res = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(problems) || JsonNode.Parse(problems) is not JsonObject o) return res;
        foreach (var r in (o["problems"] as JsonArray ?? []).OfType<JsonObject>())
            if ((string?)r["source"] == "check:cast-roster" && (string?)r["c"] is { Length: > 0 } name && Listed.Match((string?)r["repair"]?["why"] ?? "") is { Success: true } m) res.Add((name, m.Groups[1].Value));
        return res;
    }

    public static async Task<int> RunAsync(Args a)
    {
        var ct = CancellationToken.None;
        bool dry = a.Has("dry-run") || a.Has("dry");
        var export = a.Get("export") ?? "Q:/src/workspace/drama-index/entries-export-20261219";
        var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);
        var ids = new List<string>();
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        if (a.Has("all-affected"))
            foreach (var f in Directory.GetFiles(Path.Combine(export, "entries", "v1", "d"), "g-*.json").OrderBy(f => f, StringComparer.Ordinal))
            {   // empty cast and check:cast-roster findings (the local export snapshot)
                var j = JsonNode.Parse(File.ReadAllText(f)) as JsonObject; var id = Path.GetFileNameWithoutExtension(f);
                if (j == null || ((int?)j["entryVersion"] ?? 0) < 1 || ((j["cast"] as JsonArray)?.Count ?? 0) > 0 || Skip.Contains(id)) continue;
                if (((j["problems"]?["problems"] as JsonArray) ?? []).OfType<JsonObject>().Any(p => (string?)p["source"] == "check:cast-roster")) ids.Add(id);
            }
        if (a.Get("limit") is { } lim) ids = ids.Take(int.Parse(lim)).ToList();
        if (ids.Count == 0) throw new ArgumentException("describe repair-cast-ids <id>|--ids <file>|--all-affected [--dry-run] [--limit N]");
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas) || !cfg.HasTable) throw new InvalidOperationException("repair-cast-ids needs the store SAS and the media table");
        var http = Commands.NewHttp(); var paths = new Paths(a.Get("prefix") ?? "index/");
        var store = new OpCountingStore(new RestStore(http, cfg.Sas), true);   // the store is only ever read
        IMediaTable table = cfg.OpenCommandTable(http, dry);
        int restored = 0, applied = 0, skipped = 0, failed = 0; var outDir = a.Get("out-local"); if (outDir != null) Directory.CreateDirectory(outDir);
        bool first = true;
        foreach (var raw in ids)
        {
            if (!first) await Task.Delay(1500, ct); first = false;   // every id is paced, skipped ones too: a skip still costs a table read
            var id = RepairFacesCommand.Resolve(raw, export);
            try
            {
                if (Skip.Contains(raw)) { Console.WriteLine($"{raw}: left out (owner)"); skipped++; continue; }
                using var step = StoreMeter.Current.BeginStep(RepairFacesCommand.StepBudget, "repair-cast-ids " + id, "repair-cast-ids", id);
                var row = await table.GetAsync(MediaTables.Upload, id, ["entryCast", "entryFaces", "entryVersion", "entryProblems", "entryDescription"], ct) ?? throw new InvalidOperationException($"{id}: no upload row");
                if ((row.Num("entryVersion") ?? 0) < 1) throw new InvalidOperationException($"{id}: no entry");
                var cast0 = JsonNode.Parse(row.Str("entryCast") ?? "[]") as JsonArray ?? [];
                var faceRows = JsonNode.Parse(row.Str("entryFaces") ?? "[]") as JsonArray ?? [];
                var names = NamesOf(row.Str("entryProblems"));
                if (cast0.Count > 0) { Console.WriteLine($"{raw}: {cast0.Count} cast row(s) stored, {names.Count} dropped name(s): not an empty cast, left for the partial pass"); skipped++; continue; }
                if (names.Count == 0) { Console.WriteLine($"{raw}: no stored name to roster id pairs: skipped"); skipped++; continue; }
                var samples = await RepairFacesCommand.ReadSamplesAsync(store, paths, id, ct);
                var (cast, notes) = Rebuild(names, faceRows, samples.ToDictionary(kv => kv.Key, kv => kv.Value.Count), row.Str("entryDescription") ?? "");
                restored += cast.Count; await Task.Delay(5000, ct);   // the cast.zip reads cost about 5 ops: keep under the 200/min breaker
                Console.WriteLine($"{raw}: {cast.Count} row(s) restored ({cast.Count(c => RoleLabels.IsLead((string?)c!["role"]))} lead); " + string.Join("; ", cast.OfType<JsonObject>().Select(c => $"{c["role"]} {c["character"]?["en"] ?? c["character"]?["zh"]} faces {c["faces"]!.ToJsonString()}")) + (notes.Count > 0 ? " | " + string.Join("; ", notes) : ""));
                if (outDir != null) await File.WriteAllTextAsync(Path.Combine(outDir, raw + ".cast.json"), cast.ToJsonString(Roster.Pretty), ct);
                if (!dry)
                {
                    var props = RepairRecord.Props(row, new JsonObject { ["entryCast"] = cast.ToJsonString() }, "cast:ids-restored", "cast", "cast", $"{cast.Count} cast row(s) rebuilt from the stored entry (ids, names, faces exact; roles inferred): approximate");
                    props["entryProblems"] = RepairRecord.AddProblem((string?)props["entryProblems"], "needs:redescribe", "cast", "cast", "cast rows restored from the stored entry only (no roster): redescribe for the full cast", "open");
                    await table.MergeAsync(MediaTables.Upload, id, props, ct); applied++;
                    Console.WriteLine($"{raw}: applied (entryVersion {row.Num("entryVersion")} -> {props["entryVersion"]})");
                }
            }
            catch (Exception e) { failed++; Console.WriteLine($"{raw}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
        }
        Console.WriteLine($"totals: {ids.Count} id(s), {restored} row(s) restored, {skipped} skipped, {failed} failed, {applied} applied; store reads {store.Reads}");
        return failed == 0 ? 0 : 1;
    }
}
