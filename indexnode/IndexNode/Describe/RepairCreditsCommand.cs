using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode describe repair-credits [--ids file | ids...] [--limit N] [--dry-run] [--export dir]` (owner, 2026-12-21: "Zhang Ting Rui / Lan Bo" was one actor). Re-reads the actor of every cast row of
/// stored entries through <see cref="CreditNames"/>: one person with variants keeps one actor (the Chinese name, actorEn the Latin one); a slot naming SEVERAL persons is never one actor string: the row's actor
/// is cleared and the persons are recorded as unassigned credits in the repair record (binding them to rows by face identity needs the people index: not done here). Only the actor and actorEn text of the cast
/// changes; entryVersion + 1 and a repaired row "credits:persons" go in the same single merge of the upload row as the other repairs. A row with nothing to change is left alone.
/// </summary>
public static class RepairCreditsCommand
{
    public const string Source = "credits:persons";

    /// <summary>The cast with each actor made one person; the changes ("Xufeng: 'A / B' -> unassigned (A; B)").</summary>
    public static (string Text, List<string> Changes) Repair(string castJson)
    {
        var changes = new List<string>();
        if (JsonNode.Parse(castJson) is not JsonArray cast) return (castJson, changes);
        foreach (var c in cast.OfType<JsonObject>())
        {
            var actor = (string?)c["actor"]; if (string.IsNullOrWhiteSpace(actor)) continue;
            var persons = CreditNames.Persons(actor); var who = (string?)c["character"]?["en"] ?? (string?)c["c"] ?? "?";
            if (persons.Count > 1)
            {
                changes.Add($"{who}: '{actor}' -> unassigned ({string.Join("; ", persons)})");
                c["actor"] = null; c["actorEn"] = null;
            }
            else if (persons.Count == 1)
            {
                var p = persons[0]; var en = p.Latin; var primary = p.Zh ?? p.Latin;
                if (primary != actor)   // the slot carried variants (a Latin and a Chinese form, a bracketed name): one actor, the Chinese name, actorEn the Latin one; a plain single name is left as it is
                {
                    changes.Add($"{who}: '{actor}' -> {p}");
                    c["actor"] = primary; if (en != null) c["actorEn"] = en;
                }
            }
        }
        return (changes.Count == 0 ? castJson : cast.ToJsonString(), changes);
    }

    public static async Task<int> RunAsync(Args a)
    {
        bool dry = a.Has("dry-run") || a.Has("dry");
        var ids = new List<string>(); var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        if (a.Get("limit") is { } lim) ids = ids.Take(int.Parse(lim)).ToList();
        if (ids.Count == 0) throw new ArgumentException("describe repair-credits <id>|--ids <file> [--dry-run] [--limit N] [--export dir]");
        var cfg = NodeConfig.Load();
        if (!cfg.HasTable) throw new InvalidOperationException("repair-credits needs the media table (INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        IMediaTable table = cfg.OpenCommandTable(Commands.NewHttp(), dry);
        string[] cols = ["entryCast", "entryVersion", "entryProblems"];
        int seen = 0, changed = 0, applied = 0, failed = 0;
        foreach (var raw in ids)
        {
            var id = RepairFacesCommand.Resolve(raw, a.Get("export")); seen++;
            try
            {
                if (await table.GetAsync(MediaTables.Upload, id, cols, default) is not { } row) { Console.WriteLine($"{raw}: no upload row ({id})"); continue; }
                var cast = row.Str("entryCast"); if (row.Num("entryVersion") is not { } v || v < 1 || string.IsNullOrEmpty(cast)) continue;
                var (text, ch) = Repair(cast); if (ch.Count == 0) { Console.WriteLine($"{raw} ({id}): nothing to change"); continue; }
                changed++;
                Console.WriteLine($"{raw} ({id}): entryVersion {v} -> {v + 1}{(dry ? " (dry run)" : "")}");
                foreach (var c in ch) Console.WriteLine("  " + c);
                if (!dry)
                {
                    var props = RepairRecord.Props(row, new JsonObject { ["entryCast"] = text }, Source, "cast", "cast.actor", "credit slots split into persons (owner 2026-12-21): " + string.Join(" | ", ch));
                    await table.MergeAsync(MediaTables.Upload, id, props, default); applied++;
                    Console.WriteLine($"  applied (entryVersion {v} -> {props["entryVersion"]})");
                }
            }
            catch (Exception e) { failed++; Console.WriteLine($"{raw}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
        }
        Console.WriteLine($"totals: {seen} id(s), {changed} with credits to change, {applied} applied, {failed} failed{(dry ? "; dry run: nothing written" : "")}");
        return failed == 0 ? 0 : 1;
    }
}
