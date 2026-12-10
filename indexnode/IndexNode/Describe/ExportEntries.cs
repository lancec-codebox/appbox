using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.174 (owner, 2026-12-09): `indexnode export entries --out &lt;dir&gt;`: what the Cloudflare side reads, as a local folder the dh-search session uploads to R2. Read-only:
/// the store is an <see cref="OpCountingStore"/> that throws on a write, the table is read-only. Writes &lt;out&gt;/entries/v1/:
/// <c>index.json</c> (one row per drama with an entry), <c>d/&lt;dramaId&gt;.json</c> (the entry plus every upload of the drama group) and <c>img/&lt;dramaId&gt;/cover.jpg</c>, <c>p&lt;face&gt;.jpg</c>.
/// YouTube ids sit only under <c>private</c> objects: the dh-search session decides what a public page shows.
/// Reads: one query of the drama partition, one query of the upload rows (entries and group members), the head and the groups (2 gets), then per drama its pictures (one get each).
/// </summary>
public static class ExportEntries
{
    public const string Root = "entries/v1";
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly string[] MemberFields = ["title", "channel", "durationSeconds", "searchExcluded", "aiVerdict"];

    public sealed record DramaOps(string DramaId, string Upload, int Reads, int Images);

    static JsonNode? Json(string? s) { if (string.IsNullOrEmpty(s)) return null; try { return JsonNode.Parse(s); } catch (JsonException) { return null; } }

    /// <summary>The entry part of a drama's file, from its described upload's row.</summary>
    public static JsonObject Entry(TableRow r, string dramaId, IReadOnlyDictionary<int, string> portraitFiles)
    {
        var cast = Json(r.Str("entryCast")) as JsonArray ?? [];
        var faces = (Json(r.Str("entryFaces")) as JsonArray ?? []).OfType<JsonObject>().ToList();
        var castOut = new JsonArray();
        foreach (var c in cast.OfType<JsonObject>())
        {
            var fs = ((JsonArray?)c["faces"] ?? []).Select(x => (int?)x).OfType<int>().ToList();
            var face = fs.Count > 0 ? fs[0] : (int?)null;
            var fr = face == null ? null : faces.FirstOrDefault(f => (int?)f["face"] == face);
            castOut.Add(new JsonObject
            {
                ["c"] = (string?)c["c"], ["role"] = (string?)c["role"], ["character"] = c["character"]?.DeepClone(), ["actor"] = c["actor"]?.DeepClone(),
                ["faces"] = new JsonArray(fs.Select(x => (JsonNode?)x).ToArray()),
                ["portrait"] = face != null && portraitFiles.TryGetValue(face.Value, out var pf) ? $"img/{dramaId}/{pf}" : null,
                ["portraitWhy"] = fr?["portrait"]?["why"]?.DeepClone() ?? fr?["portraitWhy"]?.DeepClone(),
            });
        }
        return new JsonObject
        {
            ["title"] = new JsonObject { ["en"] = r.Str("entryTitle"), ["zh"] = r.Str("entryTitleZh") },
            ["name"] = new JsonObject { ["en"] = r.Str("entryName"), ["zh"] = r.Str("entryNameZh") },
            ["description"] = r.Str("entryDescription"), ["plotOutline"] = r.Str("entryPlotOutline"),
            ["cast"] = castOut,
            ["actors"] = new JsonArray(castOut.OfType<JsonObject>().Select(c => c["actor"]).Where(a => a is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 || a is JsonObject).Select(a => a!.DeepClone()).ToArray()),
            ["tags"] = Json(r.Str("entryTags")) ?? new JsonArray(), ["tagsOther"] = Json(r.Str("entryTagsOther")) ?? new JsonArray(), ["period"] = Json(r.Str("entryPeriod")),
            ["problems"] = Json(r.Str("entryProblems")),
            ["cover"] = r.Str("entryCover") is { Length: > 0 } ? $"img/{dramaId}/cover.jpg" : null, ["coverCast"] = Json(r.Str("entryCoverCast")) ?? new JsonArray(), ["coverWhy"] = r.Str("entryCoverWhy"),
            ["entryAt"] = r.Str("entryAt"), ["entryVersion"] = r.Num("entryVersion"), ["entrySource"] = r.Str("entrySource"),
        };
    }

    public static async Task<(JsonArray Index, List<DramaOps> Ops)> RunAsync(OpCountingStore store, IMediaTable table, Paths paths, string outDir, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        var root = Path.Combine(outDir, Root.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.Combine(root, "d")); Directory.CreateDirectory(Path.Combine(root, "img"));
        var groups = await EntryDrama.LoadAsync(store, paths, ct);
        var dramas = await table.QueryAsync("PartitionKey eq 'drama'", ["describedUpload", "describedAt"], ct);
        var uploads = (await table.QueryAsync("PartitionKey eq 'upload' and entryVersion ge 1", null, ct)).ToDictionary(r => r.RowKey, StringComparer.Ordinal);   // only the rows with an entry
        var index = new JsonArray(); var ops = new List<DramaOps>();
        foreach (var d in dramas.OrderBy(x => x.RowKey, StringComparer.Ordinal))
        {
            var dramaId = d.RowKey; if (only != null && !only.Contains(dramaId)) continue;
            if (d.Str("describedUpload") is not { Length: > 0 } up || !uploads.TryGetValue(up, out var r) || r.Str("entryTitle") is not { Length: > 0 }) continue;
            int r0 = store.Reads, imgs = 0;
            var imgDir = Path.Combine(root, "img", dramaId); Directory.CreateDirectory(imgDir);
            if (r.Str("entryCover") is { Length: > 0 } cv && await store.GetAsync(paths.Video(up, cv), ct) is { } cb) { await File.WriteAllBytesAsync(Path.Combine(imgDir, "cover.jpg"), cb.Data, ct); imgs++; }
            var pfiles = new Dictionary<int, string>();
            var castFaces = (Json(r.Str("entryCast")) as JsonArray ?? []).OfType<JsonObject>().SelectMany(c => ((JsonArray?)c["faces"] ?? []).Select(x => (int?)x)).OfType<int>().Distinct();
            foreach (var f in castFaces)
                if (await store.GetAsync(paths.Video(up, EntryPictures.PortraitBlob(f)), ct) is { } pb) { await File.WriteAllBytesAsync(Path.Combine(imgDir, $"p{f}.jpg"), pb.Data, ct); pfiles[f] = $"p{f}.jpg"; imgs++; }
            var entry = Entry(r, dramaId, pfiles);
            var g = groups?.Groups.FirstOrDefault(x => x.Id == dramaId) ?? groups?.Groups.FirstOrDefault(x => x.Members.Any(m => m.Upload == up));
            var members = g?.Members.Select(m => m.Upload).ToList() ?? [up];
            var memberRows = new Dictionary<string, TableRow?>(StringComparer.Ordinal);
            foreach (var m in members) memberRows[m] = uploads.TryGetValue(m, out var hit) ? hit : await table.GetAsync(MediaTables.Upload, m, MemberFields, ct);   // one point get per other member
            entry["uploads"] = new JsonArray(members.Select(m =>
            {
                var mr = memberRows[m]; var gm = g?.Members.FirstOrDefault(x => x.Upload == m);
                return (JsonNode)new JsonObject
                {
                    ["upload"] = m, ["private"] = new JsonObject { ["youtubeId"] = m },
                    ["title"] = mr?.Str("title"), ["channel"] = mr?.Str("channel"), ["durationSeconds"] = mr?.Num("durationSeconds") ?? gm?.Duration,
                    ["representative"] = m == (g?.Canonical ?? up), ["duplicate"] = m != (g?.Canonical ?? up), ["kind"] = gm?.Kind,
                    ["searchRemoved"] = mr?.Bool("searchExcluded") == true || mr?.Str("aiVerdict") == "ai",
                };
            }).ToArray());
            entry["dramaId"] = dramaId; entry["describedUpload"] = up;
            await File.WriteAllTextAsync(Path.Combine(root, "d", dramaId + ".json"), entry.ToJsonString(Pretty), ct);
            var cast = entry["cast"] as JsonArray ?? [];
            index.Add(new JsonObject
            {
                ["dramaId"] = dramaId, ["title"] = entry["title"]!.DeepClone(), ["cover"] = entry["cover"]?.DeepClone(),
                ["leads"] = new JsonArray(cast.OfType<JsonObject>().Where(c => ((string?)c["role"])?.EndsWith("lead") == true && ((string?)c["role"])?.StartsWith("second") != true).Select(c => c["character"]?["en"]?.DeepClone()).Where(x => x != null).ToArray()),
                ["tags"] = new JsonArray((entry["tags"] as JsonArray ?? []).OfType<JsonObject>().Select(t => t["tag"]?.DeepClone()).Where(x => x != null).ToArray()),
                ["uploadCount"] = members.Count, ["entryAt"] = entry["entryAt"]?.DeepClone(),
            });
            ops.Add(new DramaOps(dramaId, up, store.Reads - r0, imgs));
        }
        await File.WriteAllTextAsync(Path.Combine(root, "index.json"), index.ToJsonString(Pretty), ct);
        return (index, ops);
    }
}

/// <summary>`indexnode export entries --out &lt;dir&gt; [--only dramaId,..]`: read-only (0.13.174).</summary>
public static class ExportEntriesCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        var outDir = a.Get("out") ?? throw new ArgumentException("export entries --out <dir> [--only dramaId,..] [--prefix index/]");
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        if (string.IsNullOrWhiteSpace(cfg.MediaTableSas)) throw new InvalidOperationException("export entries needs the media table (no table SAS)");
        var http = Commands.NewHttp();
        var store = new OpCountingStore(new RestStore(http, cfg.Sas), true);
        IMediaTable table = new ReadOnlyMediaTable(new RestMediaTable(http, cfg.MediaTableSas));
        var only = a.Get("only")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var (index, ops) = await ExportEntries.RunAsync(store, table, new Paths(a.Get("prefix") ?? "index/"), outDir, only, CancellationToken.None);
        foreach (var o in ops) Console.WriteLine($"{o.DramaId} ({o.Upload}): {o.Reads} store read(s), {o.Images} image(s)");
        Console.WriteLine($"export entries: {index.Count} drama(s); store reads {store.Reads} (writes {store.Writes}); table: 2 queries plus a point get per other group member; out {Path.GetFullPath(outDir)}");
        return 0;
    }
}
