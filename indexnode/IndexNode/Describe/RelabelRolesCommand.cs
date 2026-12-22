using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// `indexnode describe relabel-roles [--ids file] [--limit N] [--dry-run]` (owner, 2026-12-21: cast roles are ungendered). Rewrites the role labels of stored entries: female lead / male lead -> lead,
/// second female lead / second male lead -> second lead. Only the role text inside entryCast changes (a text rewrite of the stored JSON, so every other byte of the entry is kept); entryVersion + 1 and a
/// repaired row "roles:ungendered" in entryProblems go in the same single merge of the upload row (the normal write path, like repair-faces: the dh-table put keeps the previous version under entries/v1/prev).
/// Without --ids every upload row with an entry is scanned. A row with no gendered label is left alone (so a rerun changes nothing).
/// </summary>
public static class RelabelRolesCommand
{
    public const string Source = "roles:ungendered";
    static readonly Regex Gendered = new("(\"role\"\\s*:\\s*\")(second )?(?:female|male) lead(\")", RegexOptions.Compiled);

    /// <summary>The entryCast text with every gendered role label made ungendered; the labels changed ("female lead -> lead": count). Nothing else in the text changes.</summary>
    public static (string Text, Dictionary<string, int> Changes) Relabel(string castJson)
    {
        var ch = new Dictionary<string, int>();
        var text = Gendered.Replace(castJson, m =>
        {
            var from = m.Value[(m.Value.IndexOf(':') + 1)..].Trim().Trim('"'); var to = m.Groups[2].Success ? RoleLabels.SecondLead : RoleLabels.Lead;
            var key = from + " -> " + to; ch[key] = ch.GetValueOrDefault(key) + 1;
            return m.Groups[1].Value + m.Groups[2].Value + "lead" + m.Groups[3].Value;
        });
        return (text, ch);
    }

    /// <summary>The cast rows as "role: name" lines, for the before/after view.</summary>
    public static string View(string castJson) => JsonNode.Parse(castJson) is JsonArray a ? string.Join("; ", a.OfType<JsonObject>().Select(c => $"{(string?)c["role"]}: {(string?)c["character"]?["en"]}")) : "";

    public static async Task<int> RunAsync(Args a)
    {
        bool dry = a.Has("dry-run") || a.Has("dry");
        var ids = new List<string>(); var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        int? limit = a.Get("limit") is { } lim ? int.Parse(lim) : null;
        var cfg = NodeConfig.Load();
        if (!cfg.HasTable) throw new InvalidOperationException("relabel-roles needs the media table (INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        var http = Commands.NewHttp();
        IMediaTable table = cfg.OpenCommandTable(http, dry);
        string[] cols = ["entryCast", "entryVersion", "entryProblems"];
        var rows = new List<(string Id, TableRow Row)>();
        if (ids.Count > 0)
            foreach (var raw in ids)
            {
                var id = RepairFacesCommand.Resolve(raw, a.Get("export"));
                if (await table.GetAsync(MediaTables.Upload, id, cols, default) is { } r) rows.Add((id, r)); else Console.WriteLine($"{id}: no upload row");
            }
        else rows = (await table.QueryAsync($"PartitionKey eq '{MediaTables.Upload}'", cols, default)).Where(r => (r.Num("entryVersion") ?? 0) >= 1).OrderBy(r => r.RowKey, StringComparer.Ordinal).Select(r => (r.RowKey, r)).ToList();
        int seen = 0, changed = 0, applied = 0, failed = 0, labels = 0;
        foreach (var (id, row) in rows)
        {
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("relabel-roles: a row with no key");
            seen++;
            try
            {
                var cast = row.Str("entryCast"); if (row.Num("entryVersion") is not { } v || v < 1 || string.IsNullOrEmpty(cast)) continue;
                var (text, ch) = Relabel(cast);
                if (ch.Count == 0) continue;
                if (limit != null && changed >= limit) break;
                changed++; labels += ch.Values.Sum();
                Console.WriteLine($"{id}: entryVersion {v} -> {v + 1}; {string.Join(", ", ch.Select(kv => $"{kv.Value}x {kv.Key}"))}{(dry ? " (dry run)" : "")}");
                Console.WriteLine($"  before: {View(cast)}");
                Console.WriteLine($"  after:  {View(text)}");
                if (!dry)
                {
                    var props = RepairRecord.Props(row, new JsonObject { ["entryCast"] = text }, Source, "cast", "cast.role", "cast roles made ungendered (owner 2026-12-21): " + string.Join(", ", ch.Select(kv => $"{kv.Value}x {kv.Key}")));
                    await table.MergeAsync(MediaTables.Upload, id, props, default); applied++;
                    Console.WriteLine($"  applied (entryVersion {v} -> {props["entryVersion"]})");
                }
            }
            catch (Exception e) { failed++; Console.WriteLine($"{id}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
        }
        Console.WriteLine($"totals: {seen} row(s) read, {changed} with gendered roles ({labels} label(s)), {applied} applied, {failed} failed{(dry ? "; dry run: nothing written" : "")}");
        return failed == 0 ? 0 : 1;
    }
}
