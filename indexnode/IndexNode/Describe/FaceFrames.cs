using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.138 full scenes for the faces call (owner, 2026-12-02: "I wasn't necessary thinking to crop to just the face. I was thinking to show the full scene. Potentially with the face bounding box"):
/// for each main face, the stored frames at the moments the faces call shows (<see cref="Chunks.ScenePicks"/>), each with that face boxed in red, shrunk to <c>longSide</c> px, written to the export
/// folder as frames/f&lt;face&gt;_&lt;k&gt;.jpg with frames/index.json. Reads the store (cast/faces.json for the boxes, frames/ for the pictures, by byte range like cast-candidates) and writes
/// only the export folder.
/// </summary>
public static class FaceFrames
{
    public static async Task<int> ExportAsync(IStore store, Paths paths, string id, string dir, int scenes, int longSide, CancellationToken ct)
    {
        async Task<byte[]?> Read(string f) => (await store.GetAsync(paths.Video(id, f), ct))?.Data;   // 0.13.170: members of the stage zips: the zip store reads them (one whole GET per zip under OnlyZips); no per-member touch
        var facesDoc = StoredJson.Object(await Read("cast/faces.json") ?? throw new InvalidOperationException($"{id}: no cast/faces.json"), $"{id}/cast/faces.json");
        var boxes = (facesDoc["faces"] as JsonArray ?? []).OfType<JsonObject>().Where(f => f["box"] is JsonArray)
            .Select(f => (T: (double)f["t"]!, Cluster: (int?)f["cluster"] ?? -1, Box: ((JsonArray)f["box"]!).Select(v => (double)v!).ToArray())).ToList();
        // the moments the faces call shows: the same picks over the export's faces.json
        var at = Chunks.FacesAt(dir);
        var picks = at.SelectMany(f => f.Clusters).Distinct().OrderBy(c => c)
            .SelectMany(face => Chunks.ScenePicks(at.Where(f => f.Clusters.Contains(face)).Select(f => f.T).ToList(), scenes).Select((t, k) => (Face: face, K: k, T: t))).ToList();
        var work = Path.Combine(Path.GetTempPath(), "indexnode", "face-frames-" + id); Directory.CreateDirectory(work);
        var man = await Read("frames/manifest.json") ?? throw new InvalidOperationException($"{id}: no frames/");
        File.WriteAllBytes(Path.Combine(work, "manifest.json"), man);
        foreach (var c in JsonDocument.Parse(man).RootElement.GetProperty("chunks").EnumerateArray()) { var n = c.GetProperty("chunk").GetString()!; File.WriteAllBytes(Path.Combine(work, n + ".json"), await Read($"frames/{n}.json") ?? throw new InvalidOperationException($"{id}: no frames/{n}.json")); }
        var fs = ChunkDir.Open(work);
        if (fs.Container != "mjpeg") throw new InvalidOperationException($"{id}: frames are {fs.Container} chunks; only mjpeg frames are read by range");
        var rows = fs.Chunks.SelectMany(c => c.Frames.Select(f => (C: c, F: f))).OrderBy(x => x.F.T).ToList();
        var whole = new Dictionary<string, byte[]>();
        async Task<byte[]> FrameJpeg(ChunkInfo c, ChunkFrame f)
        {
            var name = paths.Video(id, $"frames/{c.Chunk}.mjpeg");
            // 0.13.170: no range series: frames.zip is one whole GET under the gather's OnlyZips scope, so each chunk is read once from it and sliced here
            if (!whole.TryGetValue(c.Chunk, out var all)) whole[c.Chunk] = all = await Read($"frames/{c.Chunk}.mjpeg") ?? throw new FileNotFoundException(name);
            return all.AsSpan((int)f.Off, f.Len).ToArray();
        }
        var outDir = Path.Combine(dir, "frames"); Directory.CreateDirectory(outDir);
        var index = new JsonArray();
        foreach (var (face, k, t) in picks)
        {
            var row = rows.MinBy(x => Math.Abs(x.F.T - t));
            if (Math.Abs(row.F.T - t) > 0.6) continue;
            var im = Imaging.DecodeJpeg(await FrameJpeg(row.C, row.F));
            double scale = (double)longSide / Math.Max(im.W, im.H); int thick = Math.Max(2, (int)Math.Round(3 / scale));
            foreach (var b in boxes.Where(x => x.Cluster == face && Math.Abs(x.T - t) < 0.05)) Box(im, b.Box, thick);
            var small = Imaging.Resize(im, Math.Max(1, (int)Math.Round(im.W * scale)), Math.Max(1, (int)Math.Round(im.H * scale)));
            var file = $"f{face}_{k}.jpg"; File.WriteAllBytes(Path.Combine(outDir, file), Imaging.EncodeJpeg(small));
            index.Add(new JsonObject { ["face"] = face, ["t"] = Math.Round(t, 1), ["file"] = file });
        }
        File.WriteAllText(Path.Combine(outDir, "index.json"), index.ToJsonString(Roster.Pretty));
        try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }   // 2026-12-12: the manifest and chunk indexes are scratch
        return index.Count;
    }

    /// <summary>A red rectangle (x, y, w, h) <paramref name="thick"/> pixels wide, drawn into the picture.</summary>
    public static void Box(Rgb im, double[] b, int thick)
    {
        int x0 = (int)Math.Max(0, b[0]), y0 = (int)Math.Max(0, b[1]), x1 = (int)Math.Min(im.W - 1, b[0] + b[2]), y1 = (int)Math.Min(im.H - 1, b[1] + b[3]);
        void Px(int x, int y) { if (x < 0 || y < 0 || x >= im.W || y >= im.H) return; var i = (y * im.W + x) * 3; im.Data[i] = 255; im.Data[i + 1] = 30; im.Data[i + 2] = 30; }
        for (int d = 0; d < thick; d++)
        {
            for (int x = x0 - d; x <= x1 + d; x++) { Px(x, y0 - d); Px(x, y1 + d); }
            for (int y = y0 - d; y <= y1 + d; y++) { Px(x0 - d, y); Px(x1 + d, y); }
        }
    }
}
