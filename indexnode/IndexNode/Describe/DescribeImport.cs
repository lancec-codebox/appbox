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

    static bool Finished(string run)
    {
        try { return (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(run, "result.json")))?["state"] is "written" or "faces"; }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { return false; }
    }

    /// <summary>Seconds on screen of the faces matched to a character (v3/faces/checked.json, c set): the tie-break between two described uploads of one group.</summary>
    public static double MatchedSeconds(string run)
    {
        var s = Screen(run); double t = 0;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path.Combine(run, "v3", "faces", "checked.json")))?["faces"] is JsonArray a)
                foreach (var f in a.OfType<JsonObject>()) if ((string?)f["c"] is { Length: > 0 } c && c != "?" && f["face"] is JsonValue fv && s.TryGetValue((int)fv, out var sec)) t += sec;
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { }
        return t;
    }

    /// <summary>THE plan of a finished run, built the same way by `describe import` and the live stage (entryVersion set).</summary>
    public static (Entry.PlanV3? Plan, List<string> Bad) BuildPlan(string run, string id, string nowUtc, string work, bool allowUnfixed, string dramaKey)
    {
        var (plan, bad) = WindowedEntry.Plan(run, id, nowUtc, work, allowUnfixed, dramaKey: dramaKey, problems: []);
        if (plan != null) plan.Upload.Row["entryVersion"] = Entry.EntryVersion;
        return (plan, bad);
    }

    /// <summary>True when the row already carries this entry (same version and source): the writer skips it.</summary>
    public static bool Current(TableRow? row, JsonObject planRow) =>
        row != null && row.Num("entryVersion") is { } v && planRow["entryVersion"] is JsonValue pv && (pv.TryGetValue<int>(out var pvi) ? v == pvi : pv.TryGetValue<double>(out var pvd) && v == pvd) && row.Str("entrySource") is { } s && s == (string?)planRow["entrySource"];

    /// <summary>The fields the live stage's skip check reads (the version fields and when the drama was described).</summary>
    public static readonly string[] SkipFields = [.. Entry.VersionFields, "describedAt"];

    /// <summary>The live stage's skip decision. Normally: the drama row has this entryVersion and source. A redo subject (--redo-ids) is not skipped for that, only when its row was described at or after <paramref name="redoSince"/> (already redone by this run).</summary>
    public static bool SkipDescribe(TableRow? row, bool redo, string? redoSince)
    {
        if (!Current(row, Entry.EntryVersion, Entry.ExpectedDramaSource())) return false;
        if (!redo) return true;
        return redoSince != null && row!.Str("describedAt") is { } at && string.CompareOrdinal(at, redoSince) >= 0;
    }

    /// <summary>Number of rows in a stored entryCast (0 when missing or not an array).</summary>
    public static int CastRows(string? entryCast)
    {
        try { return !string.IsNullOrWhiteSpace(entryCast) && JsonNode.Parse(entryCast) is JsonArray a ? a.Count : 0; }
        catch (System.Text.Json.JsonException) { return 0; }
    }

    /// <summary>--redo-ids: appends the repaired problems row (source repair:redescribe) to the plan's upload row.</summary>
    public static void AddRedoProblem(JsonObject uploadRow, int previousCastRows) =>
        uploadRow["entryProblems"] = RepairRecord.AddProblem(uploadRow["entryProblems"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null, "repair:redescribe", "describe", "entry", $"re-described; previous cast had {previousCastRows} rows");

    /// <summary>The queue lines of a describe run for the listed uploads: a forced add, so a done or failed describe entry is claimable again (live or shadow).</summary>
    public static List<QLine> ForcedDescribeLines(IEnumerable<string> ids, string at) =>
        ids.Select(id => QLine.Add(id, "describe", new JobDescriptor { Stage = "describe", JobId = id, Priority = 100, AddedAt = at }, at, force: true)).ToList();

    /// <summary>Reads an ids file: the first tab-separated column of each line; blanks, "#" comments and a "dramaId" header skipped.</summary>
    public static HashSet<string> ReadIds(string path) =>
        File.ReadAllLines(path).Select(l => l.Split('\t')[0].Trim()).Where(l => l.Length > 0 && !l.StartsWith('#') && l != "dramaId").ToHashSet(StringComparer.Ordinal);

    /// <summary>True when the row carries this entryVersion and entrySource: the live write's check BEFORE any model call (the expected values come from <see cref="Entry.ExpectedDramaSource"/>).</summary>
    public static bool Current(TableRow? row, int version, string source) =>
        row != null && row.Num("entryVersion") is { } v && v == version && row.Str("entrySource") is { } s && s == source;

    /// <summary>
    /// THE write plan, shared by `describe import` and the live describe stage (one copy): the pictures (cover, portraits; one whole GET of cast.zip), then, unless dry, the blobs, the upload row merge and the drama row merge LAST.
    /// pace: called before every write (the live stage passes StoreMeter.PaceAsync). Returns the notes, the cover bytes and the write ops (null when dry).
    /// </summary>
    public static async Task<(List<string> Notes, byte[]? Cover, Entry.WriteOps? Ops)> CommitAsync(IStore store, IMediaTable table, Paths paths, string id, string run, Entry.PlanV3 plan, IFaceDetector? det, bool dry, Func<CancellationToken, Task>? pace, CancellationToken ct)
    {
        var notes = new List<string>(); byte[]? cover = null;
        using (StageZipStore.OnlyZips("cast.zip"))
        {
            var pics = await EntryPictures.AddAsync(plan.Upload, new StoreJob(StageZipStore.Wrap(store), paths, id), Screen(run), det, ct);
            notes.AddRange(pics.Notes);
            if (pics.Blobs.TryGetValue(EntryPictures.CoverBlob, out var cv)) cover = cv;
        }
        if (dry) return (notes, cover, null);
        return (notes, cover, await Entry.WriteV3CountedAsync(store, paths, table, plan, ct, pace));
    }

    /// <summary>One upload. store: the counting store (read-only in a dry run); table: the media table (never written in a dry run).</summary>
    public static async Task<Item> OneAsync(OpCountingStore store, IMediaTable table, Paths paths, string id, string run, IFaceDetector? det, bool dry, string work, string nowUtc, string? coversOut, CancellationToken ct, GroupSet groups, string? loserOf = null)
    {
        int r0 = store.Reads, w0 = store.Writes, tr = 0, tw = 0; var notes = new List<string>();
        Item Done(string action, string why, List<Blob>? blobs = null, JsonObject? row = null) =>
            new(id, action, why, run, blobs ?? [], store.Reads - r0, store.Writes - w0, tr, tw, (string?)row?["entryCover"], (string?)row?["entryCoverCast"], notes);
        var res = JsonNode.Parse(File.ReadAllText(Path.Combine(run, "result.json"))) as JsonObject;
        var state = (string?)res?["state"];
        if (state == "gated") return Done("refused", "gated: " + (res?["why"]?.ToString() ?? "the gate"));
        if (state is not ("written" or "faces")) return Done("refused", $"the run ended {state}");
        if (state == "faces" && !Directory.Exists(Path.Combine(run, "faces.prev"))) return Done("refused", "result.json says faces but there is no faces.prev/ (not a re-picked finished run)");
        if (loserOf != null) return Done("duplicate", $"same drama group as {loserOf}, which writes the group's entry ({(EntryDrama.For(groups, id).Canonical == loserOf ? "the canonical" : "more matched screen time")})");
        var pick = EntryDrama.For(groups, id);
        notes.Add("drama: " + pick.Why);
        var (plan, bad) = BuildPlan(run, id, nowUtc, Path.Combine(work, id), false, pick.DramaKey);
        if (plan == null) return Done("refused", "missing input: " + string.Join("; ", bad));
        notes.AddRange(plan.Upload.Notes);
        await StoreMeter.Current.PaceAsync("describe import version check", ct);
        var cur = await table.GetAsync(Entry.DramaPartition, pick.DramaKey, Entry.VersionFields, ct); tr++;
        if (Current(cur, plan.DramaRow)) return Done("skip", $"drama {pick.DramaKey} already has entryVersion {Entry.EntryVersion} from this source");
        var (cnotes, cover, ops) = await CommitAsync(store, table, paths, id, run, plan, det, dry, p => StoreMeter.Current.PaceAsync("describe import write", p), ct);
        notes.AddRange(cnotes);
        if (coversOut != null && cover != null) { Directory.CreateDirectory(coversOut); await File.WriteAllBytesAsync(Path.Combine(coversOut, id + ".jpg"), cover, ct); }
        var blobs = plan.Upload.Blobs.Select(kv => new Blob(kv.Key, kv.Value.Length)).OrderBy(b => b.Name, StringComparer.Ordinal).ToList();
        var why = cur == null ? $"no drama row {pick.DramaKey}" : $"drama {pick.DramaKey} has entryVersion {cur.Num("entryVersion")?.ToString() ?? "-"}, source {(cur.Str("entrySource") is { } s ? "'" + s + "'" : "-")}";
        if (dry)
        {
            tw = 2;   // what the write would do: the upload row merge and the drama row merge
            return Done("write", why, blobs, plan.Upload.Row) with { Writes = blobs.Count };
        }
        tw = ops!.UploadMerge + ops.DramaMerge;
        return Done("write", why, blobs, plan.Upload.Row);
    }

    public static async Task<List<Item>> RunAsync(OpCountingStore store, IMediaTable table, Paths paths, IReadOnlyList<string> roots, IFaceDetector? det, bool dry, string work, string? coversOut, IReadOnlyCollection<string>? only, Action<Item>? each, CancellationToken ct, GroupSet groups)
    {
        var items = new List<Item>(); var now = Protocol.NowUtc();
        var runs = Runs(roots).Where(kv => only == null || only.Contains(kv.Key)).ToList();
        // one writer per drama group among the finished (not gated) runs: the canonical, else the most matched screen time
        var lose = EntryDrama.Winners(groups, runs.Where(kv => Finished(kv.Value.Run)).ToDictionary(kv => kv.Key, kv => MatchedSeconds(kv.Value.Run)));
        foreach (var (id, (run, others)) in runs)
        {
            Item it;
            try { it = await OneAsync(store, table, paths, id, run, det, dry, work, now, coversOut, ct, groups, lose.GetValueOrDefault(id)); }
            catch (Exception e) when (e is not OperationCanceledException) { it = new(id, "refused", "error: " + e.Message, run, [], 0, 0, 0, 0, null, null, []); }
            if (others.Count > 0) it.Notes.Add("also in " + string.Join(", ", others) + " (this run is used)");
            items.Add(it); each?.Invoke(it);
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
