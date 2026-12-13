using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>The vectors of a sample's frames as a node computed them: float16 SSCD rows (frame order across the segments), per-segment frame counts, frame times, the face probe's result.</summary>
public sealed record SegmentVectors(byte[] F16, int Count, List<PreCheckAnalyzer.SegInfo> Info, List<double> Times, AiFaceResult? Face, Dictionary<string, double> Secs)
{
    public string? NodeVersion { get; init; }
}

/// <summary>What must match between the node that wrote a vectors file and the server that reads it (a different model, a different frame setting: the file is not used).</summary>
public sealed record VectorsIdentity(string Sscd, string SscdSha, string Faces, string FacesSha, string AiFrames, int Frames, int JpegQ, string Preprocess, string Ffmpeg = "")
{
    public JsonObject ToJson() => new() { ["ffmpeg"] = Ffmpeg, ["sscd"] = Sscd, ["sscdSha256"] = SscdSha, ["faces"] = Faces, ["facesSha256"] = FacesSha, ["aiFrames"] = AiFrames, ["preprocess"] = Preprocess, ["frames"] = Frames, ["jpegQ"] = JpegQ };

    /// <summary>Null when the file's identity is this one; else what differs. Faces are compared only when this side needs them (<see cref="Faces"/> not empty).</summary>
    public string? Mismatch(JsonObject? m)
    {
        if (m == null) return "no identity";
        string S(string k) => (string?)m[k] ?? "";
        if (S("sscd") != Sscd) return $"sscd model {S("sscd")} != {Sscd}";
        if (S("sscdSha256") != SscdSha) return "sscd model file differs (sha256)";
        if (S("aiFrames") != AiFrames) return $"ai probe {S("aiFrames")} != {AiFrames}";
        if (S("ffmpeg") != Ffmpeg) return $"ffmpeg {S("ffmpeg")} != {Ffmpeg}";   // the frames are cut, scaled and JPEG-encoded by ffmpeg: another build may differ in the last bits
        if (S("preprocess") != Preprocess) return $"preprocessing {S("preprocess")} != {Preprocess}";
        if ((int?)m["frames"] != Frames) return $"frames setting {(int?)m["frames"]} != {Frames}";
        if ((int?)m["jpegQ"] != JpegQ) return $"jpeg quality {(int?)m["jpegQ"]} != {JpegQ}";
        if (Faces.Length > 0 && (S("faces") != Faces || S("facesSha256") != FacesSha)) return $"face models {S("faces")} != {Faces}";
        return null;
    }
}

/// <summary>The sha256 of a model file, once per file (path, size, time).</summary>
static class ModelSha
{
    static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);
    public static async Task<string> OfAsync(string path, CancellationToken ct)
    {
        var fi = new FileInfo(path); var key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        if (Cache.TryGetValue(key, out var s)) return s;
        return Cache[key] = await Fetch.Sha256Async(path, ct);
    }
}

/// <summary>The vectors.bin / vectors.json pair: how a node writes it and how the check server reads and validates it.</summary>
public static class SampleVectorsIo
{
    static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    public static SampleVectorsOutput Build(SegmentVectors v, VectorsIdentity id, string nodeVersion, string nodeId, string at)
    {
        var meta = new JsonObject
        {
            ["v"] = SampleVectorsFile.Version, ["nodeVersion"] = nodeVersion, ["nodeId"] = nodeId, ["at"] = at,
            ["model"] = id.ToJson(),
            ["bin"] = new JsonObject { ["file"] = SampleVectorsFile.BinName, ["bytes"] = v.F16.Length, ["sha256"] = Hex(v.F16), ["dtype"] = "float16", ["dim"] = Sscd.Dim, ["rows"] = v.Count, ["layout"] = "row-major little-endian; frame order across the segments" },
            ["segments"] = new JsonArray(v.Info.Select(x => (JsonNode)new JsonObject { ["position"] = x.Position, ["start"] = x.Start, ["end"] = x.End, ["frames"] = x.Frames }).ToArray()),
            ["times"] = new JsonArray(v.Times.Select(t => (JsonNode)JsonValue.Create(Math.Round(t, 3))!).ToArray()),
            ["face"] = v.Face == null ? null : new JsonObject { ["score"] = v.Face.Score, ["people"] = v.Face.People, ["faces"] = v.Face.Faces, ["personScores"] = new JsonArray(v.Face.PersonScores.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()), ["model"] = v.Face.Model },
            ["seconds"] = new JsonObject(v.Secs.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, Math.Round(kv.Value, 3)))),
        };
        return new SampleVectorsOutput(v.F16, meta, v.Secs);
    }

    /// <summary>Reads videos/&lt;id&gt;/sample/vectors.json + vectors.bin and checks them against this server (identity, segments of sample.json, sizes, sha256). Vectors null: the reason says why the server analyses the segments itself.</summary>
    public static async Task<(SegmentVectors? Vectors, string Why)> TryLoadAsync(IStore store, Paths paths, string id, JsonObject marker, VectorsIdentity expect, CancellationToken ct)
    {
        BlobContent? jb;
        using (StoreMeter.ExpectAbsent()) jb = await store.GetAsync(paths.Video(id, SampleStage.Dir + SampleVectorsFile.JsonName), ct);   // an older node wrote none: "get?404", not a failed op
        if (jb == null) return (null, "no vectors file (an older node)");
        JsonObject m;
        try { m = JsonNode.Parse(jb.Data) as JsonObject ?? throw new JsonException("not an object"); }
        catch (JsonException e) { return (null, "vectors.json unreadable: " + e.Message); }
        if ((int?)m["v"] != SampleVectorsFile.Version) return (null, $"vectors.json version {(int?)m["v"]}");
        if (expect.Mismatch(m["model"] as JsonObject) is { } why) return (null, why);
        var bin = m["bin"] as JsonObject; var segs = m["segments"] as JsonArray;
        if (bin == null || segs == null) return (null, "vectors.json lacks bin or segments");
        // the segments are the sample's own (a re-sampled upload keeps no stale file)
        var mk = (marker["segments"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var info = segs.OfType<JsonObject>().Select(x => new PreCheckAnalyzer.SegInfo((double)x["position"]!, (double)x["start"]!, (double)x["end"]!, (int)x["frames"]!)).ToList();
        if (info.Count != mk.Count || info.Count == 0) return (null, "segment count differs from sample.json");
        for (int k = 0; k < info.Count; k++)
            if (Math.Abs(info[k].Start - (double)mk[k]["start"]!) > 1e-6 || Math.Abs(info[k].End - (double)mk[k]["end"]!) > 1e-6) return (null, $"segment {k} differs from sample.json");
        int rows = info.Sum(x => x.Frames);
        if (rows <= 0 || (int?)bin["rows"] != rows) return (null, "no frames");
        var bb = await store.GetAsync(paths.Video(id, SampleStage.Dir + ((string?)bin["file"] ?? SampleVectorsFile.BinName)), ct);
        if (bb == null) return (null, "vectors.bin missing");
        if (bb.Data.Length != rows * Sscd.Dim * 2 || bb.Data.Length != (long?)bin["bytes"]) return (null, $"vectors.bin is {bb.Data.Length} bytes, expected {rows * Sscd.Dim * 2}");
        if (!string.Equals(Hex(bb.Data), (string?)bin["sha256"], StringComparison.OrdinalIgnoreCase)) return (null, "vectors.bin sha256 differs");
        var times = (m["times"] as JsonArray)?.Select(t => (double)t!).ToList() ?? [];
        AiFaceResult? face = null;
        if (m["face"] is JsonObject f) face = new AiFaceResult((double?)f["score"], (int?)f["people"] ?? 0, (int?)f["faces"] ?? 0, (f["personScores"] as JsonArray)?.Select(p => (double)p!).ToList() ?? [], (string?)f["model"] ?? "");
        if (expect.Faces.Length > 0 && face == null) return (null, "the node ran no face probe");
        if (face != null && expect.Faces.Length > 0 && face.Model != AiFaceProbe.ModelId) return (null, $"face probe {face.Model}");
        var secs = new Dictionary<string, double>();
        if (m["seconds"] is JsonObject so) foreach (var (k, v) in so) if (v is JsonValue jv && jv.TryGetValue<double>(out var d)) secs[k] = d;
        return (new SegmentVectors(bb.Data, rows, info, times, face, secs) { NodeVersion = (string?)m["nodeVersion"] }, "");
    }
}

/// <summary>The analyzer half the check stage uses to take a node's vectors (the real <see cref="PreCheckAnalyzer"/>; tests' fake analyzers have none: the stage then analyses the segments).</summary>
public interface IVectorsAnalyzer
{
    Task<VectorsIdentity> VectorsIdentityAsync(PreCheckSettings s, CancellationToken ct);
    Task<PreCheckAnalysis> AnalyzeVectorsAsync(SegmentVectors v, PreCheckSettings s, int threads, Action<string> progress, string? excludeId, CancellationToken ct);
}

/// <summary>The desktop node's <see cref="ISampleVectors"/>: the analyzer's own frames, SSCD and face probe on the downloaded segments (CPU, in-process preprocessing, as the check server does it).</summary>
public sealed class NodeSampleVectors(PreCheckAnalyzer analyzer, Tools tools, string nodeId, string nodeVersion) : ISampleVectors
{
    public async Task<SampleVectorsOutput?> ComputeAsync(IReadOnlyList<SampleSegment> segments, PreCheckSettings s, int threads, Action<string> progress, CancellationToken ct)
    {
        await tools.UsePinnedFfmpegAsync(ct);   // the check server's build, installed once into the tools folder when the node has another
        var id = await analyzer.VectorsIdentityAsync(s, ct);
        var v = await analyzer.ComputeVectorsAsync(segments, s, threads, progress, ct);
        if (v.Count == 0) return null;
        if (s.AiRule && v.Face == null) return null;   // a failed face probe: the server decides by itself (same as a check with no probe result today would, but it must see the frames)
        return SampleVectorsIo.Build(v, id, nodeVersion, nodeId, Protocol.NowUtc());
    }
}
