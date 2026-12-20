namespace IndexNode;

/// <summary>0.13.37 "media import [--out-local DIR | --from-local DIR]" and "seq renumber [--out-local DIR | --from-local DIR]".</summary>
public static class MediaCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() == "selftest") return await SelfTestAsync(a);
        if (a.Positional.FirstOrDefault() == "verify") return await VerifyAsync(a);
        if (a.Positional.FirstOrDefault() == "reflat") return await ReflatAsync(a);
        if (a.Positional.FirstOrDefault() == "youtube-repair") return await YoutubeRepairAsync(a);
        if (a.Positional.FirstOrDefault() == "backfill") return await BackfillAsync(a);
        if (a.Positional.FirstOrDefault() == "partial") return await PartialAsync(a);
        if (a.Positional.FirstOrDefault() != "import") throw new ArgumentException("media import [--out-local <dir> | --from-local <dir>] | media selftest | media verify [--limit N] | media reflat --section ai [--dry-run]");
        var (_, store, paths, http) = Commands.Open(a); using var _h = http;
        var table = MediaTables.For(store);
        var from = a.Get("from-local"); var outDir = a.Get("out-local");
        List<(string Id, System.Text.Json.Nodes.JsonObject Props)> rows;
        if (from != null) rows = MediaImport.ReadLocal(from);
        else
        {
            var (r, rep) = await MediaImport.FromAggregateAsync(store, paths, default); rows = r;
            Console.WriteLine(MediaImport.ReportText(rep));
            if (outDir != null) { MediaImport.WriteLocal(rows, rep, outDir); Console.WriteLine($"rows written to {outDir} (nothing was written to the store or the table)"); return 0; }
        }
        if (table == null) throw new InvalidOperationException("no table SAS: 'indexnode config set-table-sas <url>' (or --out-local to plan only)");
        Console.WriteLine($"applied {await MediaImport.ApplyAsync(table, rows, default)} batch(es) for {rows.Count} row(s)");
        return 0;
    }

    /// <summary>0.13.177 "media backfill --dry-run [--limit N] [--out-local DIR] | --confirm": every upload row made full from its video.json (see <see cref="MediaBackfill"/>). Paced under the store breaker; without --dry-run it needs --confirm.</summary>
    static async Task<int> BackfillAsync(Args a)
    {
        bool dry = a.Has("dry-run");
        if (!dry && !a.Has("confirm")) throw new ArgumentException("media backfill --dry-run [--limit N] (report only) | media backfill --confirm (writes rows)");
        var (_, store, paths, http) = Commands.Open(a); using var _h = http;
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("media backfill needs the media table (config set-media-table-sas or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        int? limit = a.Get("limit") is { } l ? int.Parse(l) : null;
        var pacer = new OpPacer(() => StoreMeter.Current.Total, () => StoreMeter.Current.Limits.MaxPerMin, 0.5);
        if (a.Get("max-per-min") is { } mx) { StoreMeter.Current.Limits.MaxPerMin = int.Parse(mx); StoreMeter.Current.Limits.MaxFailuresPerMin = int.Parse(mx); }   // owner: the storage limit is not for repairs; this process only
        int perMin = a.Get("per-min") is { } pm ? int.Parse(pm) : 100; var gap = TimeSpan.FromMinutes(1.0 / perMin); var next = DateTime.UtcNow;
        async Task Pace(CancellationToken ct) { var w = next - DateTime.UtcNow; if (w > TimeSpan.Zero) await Task.Delay(w, ct); next = DateTime.UtcNow + gap; }
        long ops0 = StoreMeter.Current.Total;
        var (rep, rows) = await MediaBackfill.PlanAsync(table, store, paths, limit, Pace, default);
        Console.Write(MediaBackfill.Text(rep, dry));
        if (a.Get("out-local") is { } dir) { MediaImport.WriteLocal(rows, MediaImport.Plan(rows, rep.Planned), dir); Console.WriteLine($"planned rows written to {dir} (local only)"); }
        if (!dry) { int b = 0; for (int i = 0; i < rows.Count; i += MediaImport.BatchSize) { await pacer.WaitAsync(default); await table.BatchInsertOrMergeAsync(MediaTables.Upload, rows.Skip(i).Take(MediaImport.BatchSize).ToList(), default); b++; } Console.WriteLine($"applied {b} batch(es) for {rows.Count} row(s)"); }
        Console.WriteLine($"store ops {StoreMeter.Current.Total - ops0} (pacer waits {pacer.Waits})");
        return 0;
    }

    /// <summary>2026-12-10 "media partial": one query of the upload rows; the rows that are not full, counted by the properties they have (names only), their docRev/inBlob, writer and month. Read only.</summary>
    static async Task<int> PartialAsync(Args a)
    {
        var (_, store, _, http) = Commands.Open(a); using var _h = http;
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("media partial needs the media table");
        var rows = (await table.QueryAsync($"PartitionKey eq '{MediaTables.Upload}'", null, default)).Where(r => !MediaRecords.IsFull(r)).ToList();
        Console.WriteLine($"rows not full: {rows.Count}; with docRev {rows.Count(r => r.Num(MediaRecords.DocRev) != null)}, with inBlob {rows.Count(r => !string.IsNullOrEmpty(r.Str(MediaRecords.InBlob)))}, with a section {rows.Count(r => r.Props.Any(p => p.Key.StartsWith(MediaRecords.SectionPrefix)))}");
        void Tally(string title, Func<TableRow, string> key) { Console.WriteLine(title); foreach (var g in rows.GroupBy(key).OrderByDescending(g => g.Count()).Take(15)) Console.WriteLine($"  {g.Count(),6}  {g.Key}"); }
        Tally("by property names:", r => string.Join(',', r.Props.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal)));
        Tally("by month written (row Timestamp):", r => r.Timestamp is { Length: >= 7 } t ? t[..7] : "?");
        Tally("by day written:", r => r.Timestamp is { Length: >= 10 } t ? t[..10] : "?");
        foreach (var k in new[] { "unavailableFrom", "unavailableReason", "checkDecision", "aiFlag", "eligible", "data" }) if (rows.Any(r => r.Props[k] != null)) Tally($"by {k}:", r => r.Props[k]?.ToString() is { } v ? (v.Length > 60 ? v[..60] : v) : "(none)");
        Console.WriteLine($"store ops {StoreMeter.Current.Total}");
        return 0;
    }

    /// <summary>media selftest: the table calls against a scratch partition of the configured table (the real REST client, never an overlay); prints pass/fail per call, deletes its rows; exit 1 on any failure.</summary>
    static async Task<int> SelfTestAsync(Args a)
    {
        var cfg = NodeConfig.Load();
        if (!cfg.HasTable) throw new InvalidOperationException("no table SAS: 'indexnode config set-media-table-sas <url>' (or INDEXNODE_MEDIA_TABLE_SAS_URL), or INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY for the dh-table Worker");
        using var http = Commands.NewHttp();
        var table = cfg.OpenTable(http);
        if (table.IsWorker) Console.WriteLine("table backend: dh-table Worker (D1)");
        else if (RestMediaTable.Expiry(cfg.MediaTableSas!) is { } exp) Console.WriteLine($"table SAS expires {exp:u}");
        var res = await MediaSelfTest.RunAsync(table, default);
        foreach (var r in res) Console.WriteLine($"{(r.Ok ? "PASS" : "FAIL")}  {r.Call}: {r.Detail}");
        Console.WriteLine(res.All(r => r.Ok) ? "selftest: all calls passed" : $"selftest: {res.Count(r => !r.Ok)} call(s) FAILED");
        return res.All(r => r.Ok) ? 0 : 1;
    }

    /// <summary>media verify [--limit N]: read-only, the row against video.json section by section.</summary>
    static async Task<int> VerifyAsync(Args a)
    {
        var (_, store, paths, http) = Commands.Open(a); using var _h = http;
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("media verify needs the media table");
        int? limit = a.Get("limit") is { } l ? int.Parse(l) : null;
        var rep = await MediaVerify.RunAsync(table, store, paths, limit, default);
        foreach (var d in rep.Diffs) Console.WriteLine($"{d.Id}  {d.Section}  {d.Kind}: {d.Detail}");
        Console.WriteLine($"verify: {rep.Checked} upload(s) checked, {rep.Clean} identical, {rep.Diffs.Count} difference(s)");
        return rep.Diffs.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// 0.13.115 "media reflat --section S [--dry-run]": the flat query fields of section S re-derived from each upload row's own s_S property (rows written before a field existed, e.g. aiVerdict).
    /// One query of the upload partition ($select: s_S and its fields), then batches of 100 merges of only the fields that differ. Touches no blob.
    /// </summary>
    static async Task<int> ReflatAsync(Args a)
    {
        var section = a.Get("section") ?? throw new ArgumentException("media reflat --section ai|youtube|grouping|precheck|speech [--dry-run]");
        if (!MediaRecords.FlatNames.TryGetValue(section, out var names)) throw new ArgumentException($"no flat fields for section '{section}' (known: {string.Join(", ", MediaRecords.FlatNames.Keys)})");
        var (_, store, _, http) = Commands.Open(a); using var _h = http;
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("media reflat needs the media table (config set-media-table-sas or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        var (rows, changes, batches) = await ReflatRunAsync(table, section, names, a.Has("dry-run"), default);
        foreach (var (id, p) in changes.Take(10)) Console.WriteLine($"{id}  {p.ToJsonString()}");
        Console.WriteLine("  fields changed: " + string.Join(", ", changes.SelectMany(c => c.Props.Select(kv => kv.Key)).GroupBy(k => k).OrderBy(g => g.Key).Select(g => $"{g.Key} ({g.Count()})")));   // 0.13.177: which flat fields the write touches
        foreach (var g in changes.Where(c => c.Props[MediaRecords.DupAt] != null).GroupBy(c => (string?)c.Props[MediaRecords.DupAt]).OrderBy(g => g.Key)) Console.WriteLine($"  dupAt={g.Key}: {g.Count()}");   // 0.13.177: the duplicate split the backfill writes
        Console.WriteLine($"reflat {section}: {rows} row(s) read, {changes.Count} to update{(a.Has("dry-run") ? " (dry run: nothing written)" : $", {batches} batch(es) written")}");
        return 0;
    }

    public static async Task<(int Rows, List<(string Id, System.Text.Json.Nodes.JsonObject Props)> Changes, int Batches)> ReflatRunAsync(IMediaTable table, string section, string[] names, bool dry, CancellationToken ct)
    {
        var rows = await table.QueryAsync($"PartitionKey eq '{MediaTables.Upload}'", [MediaRecords.Prop(section), .. names], ct);
        var changes = new List<(string, System.Text.Json.Nodes.JsonObject)>();
        foreach (var r in rows) if (MediaRecords.Reflat(r, section) is { } p) changes.Add((r.RowKey, p));
        int batches = 0;
        if (!dry) for (int i = 0; i < changes.Count; i += 100) { await table.BatchInsertOrMergeAsync(MediaTables.Upload, changes.Skip(i).Take(100).ToList(), ct); batches++; }
        return (rows.Count, changes, batches);
    }

    public static async Task<int> RenumberAsync(Args a)
    {
        var (_, store, paths, http) = Commands.Open(a); using var _h = http;
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("seq renumber needs the media table");
        var from = a.Get("from-local"); var outDir = a.Get("out-local");
        if (from != null) { var plan = SeqBlobs.ReadLocal(from); await SeqBlobs.ApplyAsync(store, paths, table, plan, default); Console.WriteLine($"renumbered {plan.Map.Count}, dropped {plan.Dropped.Count}"); return 0; }
        var p = await SeqBlobs.PlanFromTableAsync(table, default);
        Console.WriteLine(SeqBlobs.ReportText(p).Split('\n')[0]);
        if (outDir == null) throw new ArgumentException("seq renumber --out-local <dir> (plan) then --from-local <dir> (apply, with the queue drained and no live leases)");
        SeqBlobs.WriteLocal(p, outDir); Console.WriteLine($"plan written to {outDir}"); return 0;
    }
    /// <summary>
    /// 0.13.141 "media youtube-repair [--dry-run] [--per-minute 150] [--limit N] [--hydrate]" (owner 2026-12-03: "whatever youtube derived data should be in the video.json and table entry";
    /// "I thought we already got all of the YouTube details"): no YouTube call. Every upload row whose youtube section or title is missing:
    ///   - its video.json has the youtube metadata (a sample-only upload: the runner nodes wrote video.json without the table): the row gets the youtube section and its flat fields (one batch merge per 100 rows);
    ///   - its video.json has only the url and duration: the section is rebuilt from the stored info.json (download.zip's, else sample/info.json) with VideoJson.YoutubeFrom, the download stage's own code,
    ///     adding only the keys the section lacks, through VideoJson.UpdateAsync (video.json, the aggregate and the row, as every writer does). A ghosted download.zip is skipped unless --hydrate.
    /// A row that had titleFrom "listing" (the listing fill of 2026-12-03) gets titleFrom "youtube".
    /// </summary>
    static async Task<int> YoutubeRepairAsync(Args a)
    {
        var (_, store, paths, http) = Commands.Open(a); using var _h = http;
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("media youtube-repair needs the media table (config set-media-table-sas or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        bool dry = a.Has("dry-run"), hydrate = a.Has("hydrate"); int per = a.Get("per-minute") is { } pm ? int.Parse(pm) : 150; int limit = a.Get("limit") is { } lm ? int.Parse(lm) : int.MaxValue;
        var ct = CancellationToken.None; var yt = MediaRecords.Prop("youtube");
        var rows = await table.QueryAsync($"PartitionKey eq '{MediaTables.Upload}'", [yt, "title", "titleFrom"], ct);
        static bool HasTitle(string? sec) { try { return sec != null && System.Text.Json.Nodes.JsonNode.Parse(sec) is System.Text.Json.Nodes.JsonObject o && o["title"] != null; } catch (System.Text.Json.JsonException) { return false; } }
        var need = rows.Where(r => !HasTitle(r.Str(yt)) || r.Str("title") == null).Take(limit).ToList();
        Console.WriteLine($"{rows.Count} upload row(s); {need.Count} without the youtube metadata{(dry ? " (dry run: nothing written)" : "")}");
        int tableOnly = 0, fromZip = 0, fromSample = 0, ghosts = 0, noDoc = 0, noInfo = 0, failed = 0, n = 0; var batch = new List<(string, System.Text.Json.Nodes.JsonObject)>();
        var gap = TimeSpan.FromMinutes(1) / Math.Max(1, per); var last = DateTime.UtcNow;
        async Task Pace(int ops) { var due = last + gap * ops; var w = due - DateTime.UtcNow; if (w > TimeSpan.Zero) await Task.Delay(w); last = DateTime.UtcNow; }
        async Task Flush() { if (batch.Count == 0) return; if (!dry) { await Pace(1); await table.BatchInsertOrMergeAsync(MediaTables.Upload, batch.ToList(), ct); } batch.Clear(); }
        foreach (var r in need)
        {
            var id = r.RowKey; n++;
            try
            {
                await Pace(1); var doc = await VideoJson.ReadBlobAsync(store, paths, id, ct, fresh: true);
                if (doc == null) { noDoc++; continue; }
                var y = doc.Root["youtube"] as System.Text.Json.Nodes.JsonObject;
                if (y?["title"] != null)
                {   // the metadata is in video.json: the row gets that section (and its flat fields) only
                    var props = MediaRecords.Props(doc.Root, ["youtube"]); if (r.Str("titleFrom") != null) props["titleFrom"] = "youtube";
                    batch.Add((id, props)); tableOnly++; if (batch.Count >= 100) await Flush(); continue;
                }
                System.Text.Json.Nodes.JsonObject? info = null; string? from = null;
                var zipName = paths.Video(id, "download.zip");
                await Pace(1); var h = await store.HeadAsync(zipName, ct);
                if (h != null && (h.Size >= ZipOpen.MinZip || hydrate))
                {
                    await Pace(3); var zh = await ZipOpen.HeadReadableAsync(store, zipName, ct, mustBeZip: false);
                    if (zh != null && zh.Size >= ZipOpen.MinZip)
                    {
                        var src = new BlobZipSource(store, zipName, zh.Size, zh.ETag, zh.Metadata.GetValueOrDefault("idx_sha256"));
                        var e = (await ZipFormat.ReadDirectoryAsync(src, ct, 4096)).FirstOrDefault(x => x.Name == "info.json");
                        if (e != null && e.Size < 64 * 1024 * 1024) { info = System.Text.Json.Nodes.JsonNode.Parse(await ZipFormat.ReadMemberAsync(src, e, ct)) as System.Text.Json.Nodes.JsonObject; from = "zip"; }
                    }
                }
                else if (h != null) ghosts++;
                if (info == null) { await Pace(1); if (await store.GetAsync(paths.Video(id, "sample/info.json"), ct) is { } sc) { info = System.Text.Json.Nodes.JsonNode.Parse(sc.Data) as System.Text.Json.Nodes.JsonObject; from = "sample"; } }
                if (info == null) { noInfo++; continue; }
                var fresh = VideoJson.YoutubeFrom(info, id, (string?)y?["url"], (double?)y?["durationSeconds"], (string?)doc.Root["download"]?["audioLanguage"]);
                if (from == "zip") fromZip++; else fromSample++;
                if (dry) continue;
                await Pace(4);
                await VideoJson.UpdateAsync(store, paths, id, root =>
                {
                    var cur = root["youtube"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
                    foreach (var kv in fresh) if (!cur.ContainsKey(kv.Key)) cur[kv.Key] = kv.Value?.DeepClone();
                    root["youtube"] = cur;
                }, ct);
                if (r.Str("titleFrom") != null) batch.Add((id, new System.Text.Json.Nodes.JsonObject { ["titleFrom"] = "youtube" }));
                if (batch.Count >= 100) await Flush();
            }
            catch (Exception e) when (e is not OperationCanceledException) { failed++; Console.WriteLine($"  {id}: {e.Message}"); }
            if (n % 200 == 0) Console.WriteLine($"{n}/{need.Count}: table only {tableOnly}, from download.zip {fromZip}, from sample/info.json {fromSample}, ghosts skipped {ghosts}, no video.json {noDoc}, no info.json {noInfo}, failed {failed}");
        }
        await Flush();
        Console.WriteLine($"youtube-repair: {need.Count} row(s): {(dry ? "would write " : "")}table only {tableOnly}, rebuilt from download.zip {fromZip}, from sample/info.json {fromSample}; ghosted download.zip skipped {ghosts}{(hydrate ? "" : " (--hydrate reads them)")}, no video.json {noDoc}, no info.json {noInfo}, failed {failed}");
        return failed > 0 ? 1 : 0;
    }
}
