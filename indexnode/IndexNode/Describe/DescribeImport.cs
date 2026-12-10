using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.174 (owner, 2026-12-09): `describe import`: writes the finished local describe runs (stored run folders &lt;root&gt;/indexnode-describe/&lt;id&gt;/run) to the store and the table.
/// Per upload: ONE point read of its row (entryVersion, entrySource); skipped when both already equal what this import would write; else the whole plan:
/// the entry blobs (text, cover, portraits; overwritten in place), one merge of the upload row, one merge of the drama row. Gated runs are refused. Nothing is deleted.
/// The pictures come from the upload's cast.zip (one whole GET). With dry run the store is read-only (a write throws) and the table is never written.
/// </summary>
public static class DescribeImport
{
    /// <summary>The pause after each upload that touched the store.</summary>
    public static int PaceMs = 2000;
    public sealed record Blob(string Name, int Bytes);
    public sealed record Item(string Upload, string Action, string Why, string? RunDir, List<Blob> Blobs, int Reads, int Writes, int TableReads, int TableWrites, string? Cover, string? CoverCast, List<string> Notes)
    {
        public int Ops => Reads + Writes + TableReads + TableWrites;
    }

    /// <summary>The run folders by upload: the later root wins when an upload is in two (work-200b after work-200). Only folders with run/result.json.</summary>
    public static SortedDictionary<string, (string Run, List<string> Others)> Runs(IReadOnlyList<string> roots)
    {
        var d = new SortedDictionary<string, (string Run, List<string> Others)>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            var dir = Directory.Exists(Path.Combine(root, "indexnode-describe")) ? Path.Combine(root, "indexnode-describe") : root;
            foreach (var u in Directory.GetDirectories(dir).OrderBy(x => x, StringComparer.Ordinal))
            {
                var run = Path.Combine(u, "run"); if (!File.Exists(Path.Combine(run, "result.json"))) continue;
                var id = Path.GetFileName(u);
                d[id] = d.TryGetValue(id, out var was) ? (run, [.. was.Others, was.Run]) : (run, []);
            }
        }
        return d;
    }

    /// <summary>Seconds on screen per face, from the run's manifest (clusters[].screenSeconds).</summary>
    public static Dictionary<int, double> Screen(string run)
    {
        var d = new Dictionary<int, double>();
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path.Combine(run, "manifest.json")))?["clusters"] is JsonArray a)
                foreach (var c in a.OfType<JsonObject>()) if (c["id"] is JsonValue && c["screenSeconds"] is JsonValue) d[(int)c["id"]!] = c["screenSeconds"]!.GetValue<JsonElement>().GetDouble();
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { }
        return d;
    }

    /// <summary>True when the row already carries this entry (same version and source): the writer skips it.</summary>
    public static bool Current(TableRow? row, JsonObject planRow) =>
        row != null && row.Num("entryVersion") is { } v && planRow["entryVersion"] is JsonValue pv && (pv.TryGetValue<int>(out var pvi) ? v == pvi : pv.TryGetValue<double>(out var pvd) && v == pvd) && row.Str("entrySource") is { } s && s == (string?)planRow["entrySource"];

    /// <summary>One upload. store: the counting store (read-only in a dry run); table: the media table (never written in a dry run).</summary>
    public static async Task<Item> OneAsync(OpCountingStore store, IMediaTable table, Paths paths, string id, string run, IFaceDetector? det, bool dry, string work, string nowUtc, string? coversOut, CancellationToken ct, GroupSet? groups = null)
    {
        int r0 = store.Reads, w0 = store.Writes, tr = 0, tw = 0; var notes = new List<string>();
        Item Done(string action, string why, List<Blob>? blobs = null, JsonObject? row = null) =>
            new(id, action, why, run, blobs ?? [], store.Reads - r0, store.Writes - w0, tr, tw, (string?)row?["entryCover"], (string?)row?["entryCoverCast"], notes);
        var res = JsonNode.Parse(File.ReadAllText(Path.Combine(run, "result.json"))) as JsonObject;
        var state = (string?)res?["state"];
        if (state == "gated") return Done("refused", "gated: " + (res?["why"]?.ToString() ?? "the gate"));
        if (state is not ("written" or "faces")) return Done("refused", $"the run ended {state}");
        if (state == "faces" && !Directory.Exists(Path.Combine(run, "faces.prev"))) return Done("refused", "result.json says faces but there is no faces.prev/ (not a re-picked finished run)");
        var pick = EntryDrama.For(groups, id);
        if (!pick.Write) return Done(pick.Canonical != null ? "duplicate" : "refused", pick.Why);
        notes.Add("drama: " + pick.Why);
        var (plan, bad) = WindowedEntry.Plan(run, id, nowUtc, Path.Combine(work, id), false, dramaKey: pick.DramaKey, problems: []);
        if (plan == null) return Done("refused", "missing input: " + string.Join("; ", bad));
        plan.Upload.Row["entryVersion"] = Entry.EntryVersion;
        notes.AddRange(plan.Upload.Notes);
        var cur = await table.GetAsync(MediaTables.Upload, id, Entry.VersionFields, ct); tr++;
        if (Current(cur, plan.Upload.Row)) return Done("skip", $"the row already has entryVersion {Entry.EntryVersion} from this source");
        using (StageZipStore.OnlyZips("cast.zip"))
        {
            var pics = await EntryPictures.AddAsync(plan.Upload, new StoreJob(StageZipStore.Wrap(store), paths, id), Screen(run), det, ct);
            notes.AddRange(pics.Notes);
            if (coversOut != null && pics.Blobs.TryGetValue(EntryPictures.CoverBlob, out var cv)) { Directory.CreateDirectory(coversOut); await File.WriteAllBytesAsync(Path.Combine(coversOut, id + ".jpg"), cv, ct); }
        }
        var blobs = plan.Upload.Blobs.Select(kv => new Blob(kv.Key, kv.Value.Length)).OrderBy(b => b.Name, StringComparer.Ordinal).ToList();
        var why = cur == null ? "no row" : $"row has entryVersion {cur.Num("entryVersion")?.ToString() ?? "-"}, source {(cur.Str("entrySource") is { } s ? "'" + s + "'" : "-")}";
        if (dry)
        {
            tw = 2;   // what the write would do: the upload row merge and the drama row merge
            return Done("write", why, blobs, plan.Upload.Row) with { Writes = blobs.Count };
        }
        var ops = await Entry.WriteV3CountedAsync(store, paths, table, plan, ct); tw = ops.UploadMerge + ops.DramaMerge;
        return Done("write", why, blobs, plan.Upload.Row);
    }

    public static async Task<List<Item>> RunAsync(OpCountingStore store, IMediaTable table, Paths paths, IReadOnlyList<string> roots, IFaceDetector? det, bool dry, string work, string? coversOut, IReadOnlyCollection<string>? only, Action<Item>? each, CancellationToken ct, GroupSet? groups = null)
    {
        var items = new List<Item>(); var now = Protocol.NowUtc();
        foreach (var (id, (run, others)) in Runs(roots))
        {
            if (only != null && !only.Contains(id)) continue;
            Item it;
            try { it = await OneAsync(store, table, paths, id, run, det, dry, work, now, coversOut, ct, groups); }
            catch (Exception e) when (e is not OperationCanceledException) { it = new(id, "refused", "error: " + e.Message, run, [], 0, 0, 0, 0, null, null, []); }
            if (others.Count > 0) it.Notes.Add("also in " + string.Join(", ", others) + " (this run is used)");
            items.Add(it); each?.Invoke(it);
            if (it.Reads + it.Writes > 0) await Task.Delay(PaceMs, ct);   // ~5 real ops per upload (meta, tags, get, table): stay well under the 200/min storage breaker
        }
        return items;
    }

    public static JsonObject Report(List<Item> items, bool dry) => new()
    {
        ["dryRun"] = dry, ["at"] = Protocol.NowUtc(), ["entryVersion"] = Entry.EntryVersion,
        ["counts"] = new JsonObject { ["uploads"] = items.Count, ["write"] = items.Count(i => i.Action == "write"), ["skip"] = items.Count(i => i.Action == "skip"), ["refused"] = items.Count(i => i.Action == "refused"), ["duplicate"] = items.Count(i => i.Action == "duplicate"),
            ["covers2"] = items.Count(i => i.Cover is { Length: > 0 } && i.CoverCast?.Count(c => c == ',') == 1), ["covers1"] = items.Count(i => i.Cover is { Length: > 0 } && i.CoverCast?.Count(c => c == ',') == 0), ["noCover"] = items.Count(i => i.Action == "write" && i.Cover is not { Length: > 0 }),
            ["blobs"] = items.Sum(i => i.Blobs.Count), ["bytes"] = items.Sum(i => i.Blobs.Sum(b => (long)b.Bytes)), ["ops"] = items.Sum(i => i.Ops) },
        ["uploads"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject
        {
            ["upload"] = i.Upload, ["action"] = i.Action, ["why"] = i.Why, ["run"] = i.RunDir,
            ["ops"] = new JsonObject { ["storeReads"] = i.Reads, ["storeWrites"] = i.Writes, ["tableReads"] = i.TableReads, ["tableWrites"] = i.TableWrites, ["total"] = i.Ops },
            ["cover"] = i.Cover, ["coverCast"] = i.CoverCast,
            ["blobs"] = new JsonArray(i.Blobs.Select(b => (JsonNode)new JsonObject { ["name"] = b.Name, ["bytes"] = b.Bytes }).ToArray()),
            ["notes"] = new JsonArray(i.Notes.Select(n => (JsonNode)n).ToArray()),
        }).ToArray()),
    };
}
