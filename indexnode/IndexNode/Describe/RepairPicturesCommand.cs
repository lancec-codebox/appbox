using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// `indexnode describe repair-pictures --landscape [--dry-run] [--limit N] [--ids &lt;file&gt;] [--out-local &lt;dir&gt;] [--samples N]` (owner, 2026-12-20): rewrites ONLY the pictures of entries whose cover was cut from landscape stills
/// (those were squashed into the 359x405 panel before the landscape window). The loose candidate stills were slimmed after describe, so the source is frames.zip (every described upload has it):
/// its frames/manifest.json gives the frame size (landscape = w &gt; h), and the still of a cover face is the frame at the candidate's time (cast/cand_&lt;face&gt;.json keeps k and t), read BY BYTE RANGE
/// (the chunk's NNNN.json, then that one JPEG inside NNNN.mjpeg, the way FrameChunks/SheetCommand read a shot). A landscape entry is rebuilt with <see cref="EntryPictures.AddAsync"/> (the faces come from the stored
/// candidate boxes, no detector). No cast or claims are touched. An entry without a frames.zip is counted as "no source". Apply (entryVersion bump) is not enabled in this build: a dry run counts the entries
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

    public static async Task<int> RunAsync(Args a)
    {
        var ct = CancellationToken.None;
        bool dry = a.Has("dry-run") || a.Has("dry");
        if (!a.Has("landscape")) throw new ArgumentException("describe repair-pictures needs --landscape (the only repair this build has)");
        var outDir = a.Get("out-local"); if (dry && outDir == null) throw new ArgumentException("describe repair-pictures --dry-run needs --out-local <dir>");
        var ids = new List<string>(); var pos = a.Positional.Skip(1).ToList();
        if (a.Get("dry-run") is { } dv && dv != "true") pos.Insert(0, dv);
        if (a.Has("ids")) { var idf = a.Get("ids") is { } iv && iv != "true" ? iv : pos.FirstOrDefault() ?? throw new ArgumentException("--ids <file>"); if (a.Get("ids") == "true" && pos.Count > 0) pos.RemoveAt(0); ids.AddRange(File.ReadAllLines(idf).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))); }
        ids.AddRange(pos);
        if (a.Get("limit") is { } lim) ids = ids.Take(int.Parse(lim)).ToList();
        if (ids.Count == 0) throw new ArgumentException("describe repair-pictures --landscape <id>|--ids <file> [--dry-run] [--out-local <dir>] [--limit N] [--samples N]");
        int samples = a.Get("samples") is { } sv ? int.Parse(sv) : 5;
        var cfg = NodeConfig.Load();
        if (string.IsNullOrEmpty(cfg.Sas) || string.IsNullOrWhiteSpace(cfg.MediaTableSas)) throw new InvalidOperationException("repair-pictures needs the store SAS and the media table SAS (INDEXNODE_SAS_URL, INDEXNODE_MEDIA_TABLE_SAS_URL)");
        var http = Commands.NewHttp(); var paths = new Paths(a.Get("prefix") ?? "index/");
        var store = new OpCountingStore(new RestStore(http, cfg.Sas), dry);
        IMediaTable table = dry ? new ReadOnlyMediaTable(new RestMediaTable(http, cfg.MediaTableSas)) : new RestMediaTable(http, cfg.MediaTableSas);
        if (outDir != null) Directory.CreateDirectory(outDir);
        int seen = 0, landscape = 0, portrait = 0, noSource = 0, noCover = 0, failed = 0, shown = 0; var report = new JsonArray();
        foreach (var raw0 in ids)
        {
            var id = RepairFacesCommand.Resolve(raw0, a.Get("export"));
            try
            {
                using var step = StoreMeter.Current.BeginStep(StepBudget, "repair-pictures " + id, "repair-pictures", id);
                var row = await table.GetAsync(MediaTables.Upload, id, ["entryCast", "entryFaces", "entryVersion", "entryCover", "entryCoverCast"], ct) ?? throw new InvalidOperationException($"{id}: no upload row");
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
                if (!dry) throw new NotSupportedException("apply is not enabled in this build: run with --dry-run");
            }
            catch (Exception e) when (e is not NotSupportedException) { failed++; Console.WriteLine($"{id}: FAILED {RepairFacesCommand.Redact(e.Message)}"); }
        }
        if (outDir != null) await File.WriteAllTextAsync(Path.Combine(outDir, "landscape.repair.json"), new JsonObject { ["seen"] = seen, ["landscape"] = landscape, ["portrait"] = portrait, ["noSource"] = noSource, ["noCover"] = noCover, ["failed"] = failed, ["entries"] = report }.ToJsonString(Roster.Pretty), ct);
        Console.WriteLine($"totals: {seen} entr(y/ies): {landscape} landscape ({noCover} without a cover), {portrait} portrait, {noSource} no source, {failed} failed; {shown} before/after cover pair(s); store reads {store.Reads} (writes {store.Writes})");
        return failed == 0 ? 0 : 1;
    }
}
