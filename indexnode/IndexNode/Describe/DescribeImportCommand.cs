using System.Text.Json.Nodes;
using System.Text.Json;

namespace IndexNode;

/// <summary>`indexnode describe import --runs &lt;root&gt;[,&lt;root&gt;..] [--dry-run] [--only id,id] [--covers &lt;dir&gt;] [--report &lt;file&gt;]` (0.13.174).
/// --dry-run: the store and the table are read-only (any write throws); the report says per upload write / skip / refused, the blobs and sizes, and the ops.</summary>
public static class DescribeImportCommand
{
    /// <summary>`describe check --ids a,b,c` (read-only): per upload its drama key and the drama row's entryVersion / entrySource (one table read each; "no row" = no entry yet), and the group's canonical.</summary>
    public static async Task<int> CheckAsync(Args a)
    {
        var ids = (a.Get("only") ?? throw new ArgumentException("describe check --only a,b,c")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cfg = NodeConfig.Load(); var http = Commands.NewHttp();
        var store = new OpCountingStore(new RestStore(http, cfg.Sas!), true); var table = new ReadOnlyMediaTable(new RestMediaTable(http, cfg.MediaTableSas!));
        var paths = new Paths(a.Get("prefix") ?? "index/"); var groups = await EntryDrama.LoadAsync(store, paths, default);
        foreach (var id in ids)
        {
            var d = EntryDrama.For(groups, id); var row = await table.GetAsync(Entry.DramaPartition, d.DramaKey, Entry.VersionFields, default);
            var up = await table.GetAsync("upload", id, ["entryVersion", "entryTitle"], default);
            Console.WriteLine($"{id}: drama {d.DramaKey}; {(EntryDrama.ShouldDescribe(groups, id, out var why) ? "describes" : "NOT the representative")} ({d.Why}); drama row {(row == null ? "none" : "entryVersion " + row.Num("entryVersion") + ", " + row.Str("entrySource"))}; upload row entryVersion {up?.Num("entryVersion")?.ToString() ?? "-"}");
        }
        return 0;
    }

    /// <summary>describe readback --only a,b --covers <dir>: read-only; the drama row and upload row of each upload, its entry/ blobs (names, bytes) and the cover saved to a folder.</summary>
    public static async Task<int> ReadbackAsync(Args a)
    {
        var ids = (a.Get("only") ?? throw new ArgumentException("describe readback --only a,b,c [--covers <dir>]")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cfg = NodeConfig.Load(); var http = Commands.NewHttp();
        var store = new OpCountingStore(new RestStore(http, cfg.Sas!), true); var table = new ReadOnlyMediaTable(new RestMediaTable(http, cfg.MediaTableSas!));
        var paths = new Paths(a.Get("prefix") ?? "index/"); var groups = await EntryDrama.LoadAsync(store, paths, default);
        var covers = a.Get("covers");
        foreach (var id in ids)
        {
            await StoreMeter.Current.PaceAsync("describe readback", default);
            var d = EntryDrama.For(groups, id);
            var drow = await table.GetAsync(Entry.DramaPartition, d.DramaKey, null, default);
            var urow = await table.GetAsync("upload", id, null, default);
            Console.WriteLine($"== {id} (drama {d.DramaKey})");
            Console.WriteLine($"drama row: {(drow == null ? "MISSING" : $"entryVersion {drow.Num("entryVersion")}, entrySource '{drow.Str("entrySource")}', entryTitle '{drow.Str("entryTitle")}'")}");
            if (urow == null) { Console.WriteLine("upload row: MISSING"); continue; }
            Console.WriteLine($"upload row: entryVersion {urow.Num("entryVersion")}; title '{urow.Str("entryTitle")}'; titleZh '{urow.Str("entryTitleZh")}'; name '{urow.Str("entryName")}'; at {urow.Str("entryAt")}");
            Console.WriteLine($"  source: {urow.Str("entrySource")}");
            Console.WriteLine($"  cover: {urow.Str("entryCover")} cast {urow.Str("entryCoverCast")}; description {urow.Str("entryDescription")?.Length} chars; plot {urow.Str("entryPlotOutline")?.Length} chars (blob '{urow.Str("entryPlotBlob")}'); problems {urow.Str("entryProblems")?.Length} chars");
            if (JsonNode.Parse(urow.Str("entryCast") ?? "[]") is JsonArray cast)
                foreach (var c in cast.OfType<JsonObject>()) Console.WriteLine($"  cast: {c["role"]}: {c["character"]?["en"]} / {c["character"]?["zh"]}; actor {c["actor"] ?? "-"}; cluster {c["cluster"]}");
            var names = (await store.ListAsync(paths.Video(id, "entry/"), false, false, default)).Select(b => b.Name).OrderBy(x => x, StringComparer.Ordinal).ToList();
            long total = 0; int n = 0;
            foreach (var name in names) { n++; if (covers != null && name.EndsWith("/entry/cover.jpg")) { await StoreMeter.Current.PaceAsync("describe readback cover", default); var c = await store.GetAsync(name, default); if (c == null) { Console.WriteLine("  cover MISSING " + name); continue; } total += c.Data.Length; Directory.CreateDirectory(covers); await File.WriteAllBytesAsync(Path.Combine(covers, id + ".jpg"), c.Data, default); Console.WriteLine($"  cover saved: {Path.GetFullPath(Path.Combine(covers, id + ".jpg"))} ({c.Data.Length} bytes)"); } }
            Console.WriteLine($"  blobs under entry/: {names.Count} listed (cover {total} bytes)");
        }
        return 0;
    }

    public static async Task<int> RunAsync(Args a)
    {
        var roots = (a.Get("runs") ?? throw new ArgumentException("describe import --runs <root>[,<root>..] [--dry-run] [--only id,..] [--covers <dir>] [--report <file>] [--work <dir>]"))
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool dry = a.Has("dry-run");
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        if (string.IsNullOrWhiteSpace(cfg.MediaTableSas)) throw new InvalidOperationException("describe import needs the media table (no table SAS)");
        var http = Commands.NewHttp();
        var store = new OpCountingStore(new RestStore(http, cfg.Sas), dry);
        IMediaTable table = new RestMediaTable(http, cfg.MediaTableSas);
        if (dry) table = new ReadOnlyMediaTable(table);
        var paths = new Paths(a.Get("prefix") ?? "index/");
        var (detPath, _) = await Models.EnsureBuffaloSAsync(http, CancellationToken.None);
        using var det = new Scrfd(detPath, 2);
        var work = a.Get("work") ?? Path.Combine(Path.GetTempPath(), "indexnode-describe-import");
        var only = a.Get("only")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        Console.WriteLine($"describe import: {(dry ? "DRY RUN (store and table read-only)" : "WRITE")}; roots {string.Join(", ", roots)}; entryVersion {Entry.EntryVersion}");
        var groups = await EntryDrama.LoadAsync(store, paths, CancellationToken.None);
        Console.WriteLine($"describe import: drama groups v{groups.IndexVersion}: {groups.Groups.Count} group(s)");
        var items = await DescribeImport.RunAsync(store, table, paths, roots, det, dry, work, a.Get("covers"), only,
            it => Console.WriteLine($"{it.Upload}: {it.Action} ({it.Why}); {it.Blobs.Count} blob(s) {it.Blobs.Sum(b => (long)b.Bytes)} bytes; ops store {it.Reads}r/{it.Writes}w table {it.TableReads}r/{it.TableWrites}w; cover [{it.CoverCast}]"),
            CancellationToken.None, groups);
        var rep = DescribeImport.Report(items, dry);
        if (a.Get("report") is { } rf) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(rf))!); File.WriteAllText(rf, rep.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })); }
        Console.WriteLine("describe import: " + rep["counts"]!.ToJsonString());
        return items.Any(i => i.Why.StartsWith("error:")) ? 1 : 0;
    }
}
