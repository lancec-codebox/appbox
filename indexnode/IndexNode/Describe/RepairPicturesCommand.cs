using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// `indexnode describe repair-pictures --landscape [--dry-run] [--limit N] [--ids &lt;file&gt;] [--out-local &lt;dir&gt;] [--samples N]` (owner, 2026-12-20): rewrites ONLY the pictures of entries whose cover was cut from landscape stills
/// (those were squashed into the 359x405 panel before the landscape window). The loose candidate stills were slimmed after describe, so the source is frames.zip (every described upload has it):
/// its frames/manifest.json gives the frame size (landscape = w &gt; h), and the still of a cover face is the frame at the candidate's time (cast/cand_&lt;face&gt;.json keeps k and t), read BY BYTE RANGE
/// (the chunk's NNNN.json, then that one JPEG inside NNNN.mjpeg, the way FrameChunks/SheetCommand read a shot). A landscape entry is rebuilt with <see cref="EntryPictures.AddAsync"/> (the faces come from the stored
/// candidate boxes, no detector). No cast or claims are touched. An entry without a frames.zip is counted as "no source". Without --dry-run it applies, one upload at a time (cover blob, then one row merge with entryVersion + 1 and a repair:pictures problem row); --ids and --limit pick the uploads. A dry run counts the entries
/// and writes before/after covers for the first --samples (default 5) landscape ones.
/// </summary>
public static class RepairPicturesCommand
{
    public const int StepBudget = 40;

    /// <summary>frames.zip by range: the frame size and one frame's JPEG at a time (members are stored, so a sub-range of a member is a range of the blob).</summary>
    sealed class FramesZip
    {
        readonly IStore store; readonly string blob; IZipSource? src; Dictionary<string, ZipEntry>? dir; readonly Dictionary<string, long> starts = [];
        public int W, H;
        FramesZip(IStore store, string blob) { this.store = store; this.blob = blob; }

        public static async Task<FramesZip?> OpenAsync(IStore store, Paths paths, string id, CancellationToken ct)
        {
            var z = new FramesZip(store, paths.Video(id, "frames.zip"));
            var head = await ZipOpen.HeadReadableAsync(store, z.blob, ct); if (head == null) return null;
            z.src = new BlobZipSource(store, z.blob, head.Size, head.ETag, head.Metadata.GetValueOrDefault("idx_sha256"));
            z.dir = (await ZipFormat.ReadDirectoryAsync(z.src, ct, tailHint: 8192)).ToDictionary(e => e.Name, StringComparer.Ordinal);
            if (z.dir.TryGetValue("frames/manifest.json", out var m) && JsonNode.Parse(await ZipFormat.ReadMemberAsync(z.src, m, ct)) is JsonObject mj)
            { z.W = mj["width"]?.GetValue<int>() ?? 0; z.H = mj["height"]?.GetValue<int>() ?? 0; }
            return z;
        }

        /// <summary>The stored frame nearest the time, as JPEG bytes (null when the chunk is missing).</summary>
        public async Task<byte[]?> FrameAtAsync(double t, CancellationToken ct)
        {
            var cn = FrameChunks.Name(FrameChunks.ChunkOf(t));
            if (!dir!.TryGetValue($"frames/{cn}.json", out var je) || !dir.TryGetValue($"frames/{cn}.mjpeg", out var de)) return null;
            var info = FrameChunks.ParseChunk(cn, await ZipFormat.ReadMemberAsync(src!, je, ct), cn + ".json");
            var f = info.Frames.Where(x => x.Off >= 0 && x.Len > 0).OrderBy(x => Math.Abs(x.T - t)).FirstOrDefault(); if (f == null || de.Method != 0) return null;
            if (!starts.TryGetValue(de.Name, out var s))
            {
                var lh = await src!.ReadAsync(de.LocalOffset, 30, ct);
                if (lh.Length < 30 || BitConverter.ToUInt32(lh, 0) != 0x04034b50) return null;
                starts[de.Name] = s = de.LocalOffset + 30 + BitConverter.ToUInt16(lh, 26) + BitConverter.ToUInt16(lh, 28);
            }
            var b = await src!.ReadAsync(s + f.Off, f.Len, ct);
            return b.Length == f.Len && b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 ? b : null;
        }
    }

    /// <summary>The cover's source for <see cref="EntryPictures.AddAsync"/>: cast.zip members by range; the candidate stills (cast/cand_&lt;face&gt;_&lt;k&gt;.jpg) are cut from frames.zip at the candidate's time. Portraits are not cropped, so they are not read.</summary>
    sealed class Source(IStore store, Paths paths, string id, FramesZip frames) : IJobSource
    {
        public string JobId => id;
        IZipSource? src; List<ZipEntry>? dir;
        public async Task<byte[]?> ReadAsync(string file, CancellationToken ct)
        {
            if (Regex.IsMatch(file, @"cast/(cand_hs_|portrait_)")) return null;
            if (Regex.Match(file, @"^cast/cand_(\d+)_(\d+)\.jpg$") is { Success: true } m)
            {
                var cj = await ReadAsync($"cast/cand_{m.Groups[1].Value}.json", ct); if (cj == null) return null;
                var cc = (JsonNode.Parse(cj) as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => (int?)c["k"] == int.Parse(m.Groups[2].Value));
                return cc?["t"] is JsonValue tv && tv.TryGetValue<double>(out var t) ? await frames.FrameAtAsync(t, ct) : null;
            }
            if (src == null)
            {
                var blob = paths.Video(id, "cast.zip");
                var head = await ZipOpen.HeadReadableAsync(store, blob, ct); if (head == null) return null;
                src = new BlobZipSource(store, blob, head.Size, head.ETag, head.Metadata.GetValueOrDefault("idx_sha256"));
                dir = await ZipFormat.ReadDirectoryAsync(src, ct, tailHint: 8192);
            }
            var e = dir!.FirstOrDefault(x => x.Name.EndsWith(file, StringComparison.Ordinal));
            return e == null ? null : await ZipFormat.ReadMemberAsync(src, e, ct);
        }
    }

    /// <summary>`describe repair-pictures --find-landscape [N=5] [--scan M=200] --out-local &lt;dir&gt;`: the first M drama ids of the export's entries folder (sorted by name), only each frames.zip's manifest read (the zip's head, its directory, the manifest: a few range reads), paced under 150 reads a minute, stopping at N landscape entries. Writes landscape-ids.txt.</summary>
    static async Task<int> FindAsync(Args a, CancellationToken ct)
    {
        int want = a.Get("find-landscape") is { } fv && int.TryParse(fv, out var fn) ? fn : 5, scan = a.Get("scan") is { } sv ? int.Parse(sv) : 200;
        var outDir = a.Get("out-local") ?? throw new ArgumentException("--find-landscape needs --out-local <dir>"); Directory.CreateDirectory(outDir);
        var export = a.Get("export") ?? "Q:/src/workspace/drama-index/entries-export-20261219";
        var dramas = (File.Exists(Path.Combine(export, "ids.txt")) ? File.ReadAllLines(Path.Combine(export, "ids.txt")).Select(l => l.Trim()).Where(l => l.Length > 0) : Directory.GetFiles(Path.Combine(export, "entries", "v1", "d"), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).OrderBy(x => x, StringComparer.Ordinal)).Take(scan).ToList();
        var cfg = NodeConfig.Load(); if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("--find-landscape needs INDEXNODE_SAS_URL");
        var http = Commands.NewHttp(); var paths = new Paths(a.Get("prefix") ?? "index/"); var store = new OpCountingStore(new RestStore(http, cfg.Sas), true);
        var found = new List<string>(); int looked = 0, portrait = 0, noSource = 0, failed = 0; var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var d in dramas)
        {
            if (found.Count >= want) break;
            string id; try { id = RepairFacesCommand.Resolve(d, export); } catch (Exception e) { failed++; Console.WriteLine($"{d}: {e.Message}"); continue; }
            int before = store.Reads;
            try
            {
                using var step = StoreMeter.Current.BeginStep(StepBudget, "repair-pictures find " + id, "repair-pictures", id);
                var fz = await FramesZip.OpenAsync(store, paths, id, ct); looked++;
                if (fz == null || fz.W <= 0 || fz.H <= 0) { noSource++; Console.WriteLine($"{d} ({id}): no source"); }
                else if (fz.W > fz.H) { found.Add(d); Console.WriteLine($"{d} ({id}): LANDSCAPE {fz.W}x{fz.H}"); }
                else portrait++;
            }
            catch (Exception e) { failed++; Console.WriteLine($"{d}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
            await Task.Delay((int)Math.Max(0, (store.Reads - before) * 60000.0 / 140));   // under 150 reads a minute
        }
        await File.WriteAllLinesAsync(Path.Combine(outDir, "landscape-ids.txt"), found, ct);
        Console.WriteLine($"find-landscape: looked at {looked} of the first {dramas.Count}: {found.Count} landscape, {portrait} portrait, {noSource} no source, {failed} failed; store reads {store.Reads} in {sw.Elapsed.TotalSeconds:F0}s (writes {store.Writes})");
        return 0;
    }

    /// <summary>Covers applied by the last <see cref="RunAsync"/> (for the prominent-faces swap chain).</summary>
    public static int LastApplied;

    public static async Task<int> RunAsync(Args a)
    {
        LastApplied = 0;
        var ct = CancellationToken.None;
        bool dry = a.Has("dry-run") || a.Has("dry");
        if (!a.Has("landscape")) throw new ArgumentException("describe repair-pictures needs --landscape (the only repair this build has)");
        var outDir = a.Get("out-local"); if (dry && outDir == null) throw new ArgumentException("describe repair-pictures --dry-run needs --out-local <dir>");
        if (a.Has("find-landscape")) return await FindAsync(a, ct);
        var ids = new List<string>(); var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        if (a.Get("limit") is { } lim) ids = ids.Take(int.Parse(lim)).ToList();
        if (ids.Count == 0) throw new ArgumentException("describe repair-pictures --landscape <id>|--ids <file> [--dry-run] [--out-local <dir>] [--limit N] [--samples N]");
        int samples = a.Get("samples") is { } sv ? int.Parse(sv) : 5;
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas) || !cfg.HasTable) throw new InvalidOperationException("repair-pictures needs the store SAS and the media table (INDEXNODE_SAS_URL, then INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY or INDEXNODE_MEDIA_TABLE_SAS_URL)");
        var http = Commands.NewHttp(); var paths = new Paths(a.Get("prefix") ?? "index/");
        var store = new OpCountingStore(new RestStore(http, cfg.Sas), dry);
        IMediaTable table = cfg.OpenCommandTable(http, dry);   // the dh-table Worker (D1) when INDEXNODE_TABLE_URL is set
        if (outDir != null) Directory.CreateDirectory(outDir);
        int applied = 0, seen = 0, landscape = 0, portrait = 0, noSource = 0, noCover = 0, failed = 0, shown = 0; var report = new JsonArray();
        foreach (var raw0 in ids)
        {
            var id = RepairFacesCommand.Resolve(raw0, a.Get("export"));
            try
            {
                using var step = StoreMeter.Current.BeginStep(StepBudget, "repair-pictures " + id, "repair-pictures", id);
                var row = await table.GetAsync(MediaTables.Upload, id, ["entryCast", "entryFaces", "entryVersion", "entryCover", "entryCoverCast", "entryProblems"], ct) ?? throw new InvalidOperationException($"{id}: no upload row");
                if (row.Num("entryVersion") is not { } v || v < 1) throw new InvalidOperationException($"{id}: no entry");
                seen++;
                var fz = await FramesZip.OpenAsync(store, paths, id, ct);
                if (fz == null || fz.W <= 0 || fz.H <= 0) { noSource++; Console.WriteLine($"{id}: no source (no frames.zip or no frame size)"); continue; }
                if (fz.W <= fz.H) { portrait++; Console.WriteLine($"{id}: portrait frames {fz.W}x{fz.H}; {store.Reads} read(s) so far"); continue; }
                landscape++;
                if (string.IsNullOrEmpty(row.Str("entryCover"))) { noCover++; Console.WriteLine($"{id}: LANDSCAPE frames {fz.W}x{fz.H}, no cover"); continue; }
                var plan = new Entry.Plan(id, new JsonObject { ["entryCast"] = row.Str("entryCast") ?? "[]", ["entryFaces"] = row.Str("entryFaces") ?? "[]" }, [], []);
                var res = await EntryPictures.AddAsync(plan, new Source(store, paths, id, fz), new Dictionary<int, double>(), null, ct);
                Console.WriteLine($"{id}: LANDSCAPE frames {fz.W}x{fz.H}; cover {string.Join(", ", res.Cover.Select(c => $"{c.Role} {c.Name} face {c.Face}"))}{(res.NoCover != null ? " (no cover: " + res.NoCover + ")" : "")}; {store.Reads} read(s) so far");
                report.Add(new JsonObject { ["upload"] = id, ["entryVersion"] = v, ["frame"] = $"{fz.W}x{fz.H}", ["cover"] = new JsonArray(res.Cover.Select(c => (JsonNode?)$"{c.Role} {c.Name} face {c.Face}").ToArray()), ["notes"] = new JsonArray(res.Notes.Where(n => n.StartsWith("cover") || n.StartsWith("no cover")).Select(n => (JsonNode?)n).ToArray()) });
                if (outDir != null && shown < samples && res.Blobs.TryGetValue(EntryPictures.CoverBlob, out var after))
                {
                    var before = (await store.GetAsync(paths.Video(id, EntryPictures.CoverBlob), ct))?.Data;
                    if (before != null) await File.WriteAllBytesAsync(Path.Combine(outDir, id + "-cover-before.jpg"), before, ct);
                    await File.WriteAllBytesAsync(Path.Combine(outDir, id + "-cover-after.jpg"), after, ct); shown++;
                }
                if (!dry && res.Blobs.TryGetValue(EntryPictures.CoverBlob, out var cover))
                {   // apply, one upload at a time: the new cover first, then one merge of the row (cover fields, entryVersion + 1, the repair in the problems record)
                    await store.PutAsync(paths.Video(id, EntryPictures.CoverBlob), cover, null, null, false, ct, null);
                    var what = $"cover re-cut from the landscape stills ({fz.W}x{fz.H}), faces no longer squashed: {string.Join(", ", res.Cover.Select(c => $"{c.Role} {c.Name} face {c.Face}"))}";
                    var props = RepairRecord.Props(row, new JsonObject { ["entryCover"] = plan.Row["entryCover"]?.DeepClone(), ["entryCoverWhy"] = plan.Row["entryCoverWhy"]?.DeepClone(), ["entryCoverCast"] = plan.Row["entryCoverCast"]?.DeepClone() }, "repair:pictures", "cover", "cover", what + "; why: the cover was cut from a landscape still squashed into the 359x405 panel");
                    await table.MergeAsync(MediaTables.Upload, id, props, ct); applied++;
                    Console.WriteLine($"{id}: applied (entryVersion {v} -> {props["entryVersion"]})");
                }
            }
            catch (Exception e) { failed++; Console.WriteLine($"{id}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
        }
        if (outDir != null) await File.WriteAllTextAsync(Path.Combine(outDir, "landscape.repair.json"), new JsonObject { ["seen"] = seen, ["landscape"] = landscape, ["portrait"] = portrait, ["noSource"] = noSource, ["noCover"] = noCover, ["failed"] = failed, ["entries"] = report }.ToJsonString(Roster.Pretty), ct);
        LastApplied = applied;
        Console.WriteLine($"totals: {seen} entr(y/ies): {landscape} landscape ({noCover} without a cover), {portrait} portrait, {noSource} no source, {failed} failed, {applied} applied; {shown} before/after cover pair(s); store reads {store.Reads} (writes {store.Writes})");
        return failed == 0 ? 0 : 1;
    }
}
