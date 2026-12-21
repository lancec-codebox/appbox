using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode describe face-census --out <dir> [--sample N] [--export <folder>]` (scratch, read-only): for every cast row with a gendered role, compares the role's gender with the paired face's looks.gender
/// stored on the upload row (entryFaces). --sample N point-reads N described uploads (ids from the export); without it one paged table query reads every upload row with an entry. No blob reads, no writes.
/// </summary>
public static class FaceCensusCommand
{
    public static readonly DateTime PairerWired = DateTime.Parse("2026-12-20T07:48:14Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal);
    static readonly string[] Select = ["entryCast", "entryFaces", "entryVersion", "entryAt", "entryProblems"];

    public static async Task<int> RunAsync(Args a)
    {
        var outDir = a.Get("out") ?? throw new ArgumentException("--out <dir>");
        Directory.CreateDirectory(outDir);
        var export = a.Get("export") ?? "Q:/src/workspace/drama-index/entries-export-20261219";
        var cfg = NodeConfig.Load();
        var http = Commands.NewHttp();
        var table = cfg.OpenCommandTable(http, true);
        var rows = new List<(string Drama, string Upload, TableRow Row)>();
        int ops = 0;
        var dramaOf = new Dictionary<string, string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(export, "entries", "v1", "d"), "*.json"))
        {
            var j = JsonNode.Parse(File.ReadAllText(f));
            var up = j?["describedUpload"]?.GetValue<string>(); if (up != null) dramaOf[up] = j!["dramaId"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(f);
        }
        if (a.Get("sample") is { } sn && int.TryParse(sn, out var n))
        {
            var rnd = new Random(20261220);
            foreach (var up in dramaOf.Keys.OrderBy(_ => rnd.Next()).Take(n))
            {
                var r = await table.GetAsync(MediaTables.Upload, up, Select, default); ops++;
                if (r != null) rows.Add((dramaOf[up], up, r));
            }
        }
        else
        {
            var all = await table.QueryAsync("PartitionKey eq '" + MediaTables.Upload + "' and entryVersion ge 1", Select, default);
            foreach (var r in all) rows.Add((dramaOf.GetValueOrDefault(r.RowKey, ""), r.RowKey, r));
            Console.WriteLine($"query returned {all.Count} rows");
        }
        var tsv = new StringBuilder("dramaId\tupload\trow\trole\tface\tlooksGender\tentryVersion\tdescribedAt\troster\tclass\tpreWired\n");
        int uploads = 0, gendered = 0, contra = 0, unclear = 0, noLooks = 0, noFace = 0, ok = 0, pre = 0, preUploads = 0, noEntry = 0;
        var contraUploads = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (drama, up, row) in rows)
        {
            if (JsonNode.Parse(row.Str("entryCast") ?? "[]") is not JsonArray cast || cast.Count == 0) { noEntry++; continue; }
            var faces = JsonNode.Parse(row.Str("entryFaces") ?? "[]") as JsonArray ?? [];
            var looks = new Dictionary<int, JsonObject?>();
            foreach (var f in faces.OfType<JsonObject>()) if (f["face"] is JsonValue fv && fv.TryGetValue<int>(out var fi)) looks[fi] = f["looks"] as JsonObject;
            var at = row.Str("entryAt") ?? ""; var ver = row.Num("entryVersion");
            bool preWired = !DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var dt) || dt < PairerWired;
            uploads++; if (preWired) preUploads++;
            int i = -1;
            foreach (var c in cast.OfType<JsonObject>())
            {
                i++;
                var role = c["role"]?.ToString();
                var rg = FacePairer.RosterGender(c, role); if (rg == null) continue;
                gendered++;
                var fl = (c["faces"] as JsonArray)?.Select(x => (int?)x?.GetValue<int>()).Where(x => x != null).Select(x => x!.Value).ToList() ?? [];
                if (fl.Count == 0) { noFace++; tsv.Append($"{drama}\t{up}\t{i}\t{role}\t\t\t{ver}\t{at}\t{rg}\tno-face\t{preWired}\n"); continue; }
                foreach (var fc in fl)
                {
                    looks.TryGetValue(fc, out var lk);
                    var lg = lk == null ? "" : lk["gender"]?.ToString() ?? "";
                    string cls;
                    if (lk == null || lg.Length == 0) { cls = "no-looks"; noLooks++; }
                    else if (FacePairer.LooksGender(lk) is not { } g) { cls = "unclear"; unclear++; }
                    else if (g != rg) { cls = "contradiction"; contra++; contraUploads.Add(up); if (preWired) pre++; }
                    else { cls = "ok"; ok++; }
                    tsv.Append($"{drama}\t{up}\t{i}\t{role}\t{fc}\t{lg}\t{ver}\t{at}\t{rg}\t{cls}\t{preWired}\n");
                }
            }
        }
        var tag = a.Has("sample") ? "sample" + a.Get("sample") : "all";
        File.WriteAllText(Path.Combine(outDir, $"census-{tag}.tsv"), tsv.ToString());
        var sum = $"{tag}: uploads with entry {uploads} (pre-pairer-wiring {preUploads}); gendered cast rows {gendered}; ok {ok}; contradictions {contra} (in {contraUploads.Count} uploads; {pre} of them pre-pairer); unclear {unclear}; no looks {noLooks}; no face {noFace}; no entry {noEntry}; table point-reads {ops}";
        File.WriteAllText(Path.Combine(outDir, $"summary-{tag}.txt"), sum + "\n" + string.Join("\n", contraUploads) + "\n");
        Console.WriteLine(sum);
        return 0;
    }
}
