using System.Text.Json;

namespace IndexNode;

/// <summary>`indexnode describe import --runs &lt;root&gt;[,&lt;root&gt;..] [--dry-run] [--only id,id] [--covers &lt;dir&gt;] [--report &lt;file&gt;]` (0.13.174).
/// --dry-run: the store and the table are read-only (any write throws); the report says per upload write / skip / refused, the blobs and sizes, and the ops.</summary>
public static class DescribeImportCommand
{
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
        Console.WriteLine(groups == null ? "describe import: no drama groups in the store: every upload is keyed by itself" : $"describe import: drama groups v{groups.IndexVersion}: {groups.Groups.Count} group(s)");
        var items = await DescribeImport.RunAsync(store, table, paths, roots, det, dry, work, a.Get("covers"), only,
            it => Console.WriteLine($"{it.Upload}: {it.Action} ({it.Why}); {it.Blobs.Count} blob(s) {it.Blobs.Sum(b => (long)b.Bytes)} bytes; ops store {it.Reads}r/{it.Writes}w table {it.TableReads}r/{it.TableWrites}w; cover [{it.CoverCast}]"),
            CancellationToken.None, groups);
        var rep = DescribeImport.Report(items, dry);
        if (a.Get("report") is { } rf) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(rf))!); File.WriteAllText(rf, rep.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })); }
        Console.WriteLine("describe import: " + rep["counts"]!.ToJsonString());
        return items.Any(i => i.Why.StartsWith("error:")) ? 1 : 0;
    }
}
