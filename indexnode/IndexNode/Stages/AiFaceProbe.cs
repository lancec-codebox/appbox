namespace IndexNode;

/// <summary>
/// 0.13.144 the face probe of the AI hold (owner, 2026-12-04): is this sample's cast generated? No LLM.
/// The faces of the sample frames are found, filtered and embedded as the cast step does it (buffalo_s: det_500m + w600k_mbf, <see cref="SampleFaces.FacesOf"/>) and grouped into people
/// (<see cref="SampleFaces.Group"/>). Each person with at least <see cref="MinFaces"/> faces, the most-seen <see cref="Top"/>, gets p = a logistic regression on the L2-normalised mean
/// of that person's vectors; the sample's score is the mean p weighted by how many faces each person has (a briefly seen figure counts little: one AI scene is not an AI drama).
/// Weights: the embedded resource ai-faces-v1.f32 (the layout of <see cref="AiProbe"/>: mu[512], sd[512], w[512], b), trained 2026-12-04 on 1,007 processed dramas
/// (207 AI, 800 real; the faces inside the sample windows; drama-index scripts/aiface_main.py). On 60 sample frames: AUC 0.97 on 893 held uploads it never saw.
/// </summary>
public static class AiFaceProbe
{
    public const string ModelId = "ai-faces-v1";
    public const int Top = 6, MinFaces = 2;

    static AiProbe? weights;
    static AiProbe Weights => weights ??= Load();
    static AiProbe Load()
    {
        using var s = typeof(AiFaceProbe).Assembly.GetManifestResourceStream(ModelId + ".f32") ?? throw new InvalidOperationException($"missing resource {ModelId}.f32");
        var b = new byte[s.Length]; s.ReadExactly(b); return new AiProbe(b);
    }

    /// <summary>The score of faces that are already grouped (<see cref="FaceRec.Cluster"/>; ungrouped faces are left out).</summary>
    public static AiFaceResult Score(IReadOnlyList<FaceRec> faces)
    {
        var people = faces.Where(f => f.Cluster >= 0 && f.Emb.Length == AiProbe.Dim).GroupBy(f => f.Cluster).Select(g => g.ToList()).Where(g => g.Count >= MinFaces)
            .OrderByDescending(g => g.Count).ThenBy(g => g.Min(f => f.T)).Take(Top).ToList();
        if (people.Count == 0) return new AiFaceResult(null, 0, faces.Count, [], ModelId);
        var ps = new List<double>(); double sum = 0, n = 0;
        foreach (var g in people)
        {
            var c = CastLogic.Centroid(g.Select(f => f.Emb)); FaceMath.L2(c);
            double p = Weights.P(c); ps.Add(p); sum += p * g.Count; n += g.Count;
        }
        return new AiFaceResult(sum / n, people.Count, faces.Count, ps, ModelId);
    }

    /// <summary>The frames of a check (000000.jpg ... in <paramref name="fdir"/>) through detection, embedding, grouping and the score.</summary>
    public static async Task<AiFaceResult> FromFramesAsync(string fdir, int count, IFaceDetector det, IFaceEmbedder emb, CancellationToken ct)
    {
        var faces = new List<FaceRec>(); var sw = System.Diagnostics.Stopwatch.StartNew(); double tDecode = 0, tFaces = 0;
        for (int i = 0; i < count; i++)
        {
            var path = Path.Combine(fdir, $"{i:D6}.jpg");
            if (!File.Exists(path)) continue;
            sw.Restart(); var im = CastReembed.DecodeYuv(await File.ReadAllBytesAsync(path, ct));   // the fast decoder the actors stage uses (as ffmpeg decodes a frame); falls back to the managed one tDecode += sw.Elapsed.TotalSeconds;
            sw.Restart(); faces.AddRange(SampleFaces.FacesOf(det, emb, im, i)); tFaces += sw.Elapsed.TotalSeconds;
        }
        sw.Restart(); SampleFaces.Group(faces, CastLogic.BuffaloS); var res = Score(faces);
        if (Environment.GetEnvironmentVariable("INDEXNODE_FACE_TIMING") == "1") Log.Info(FormattableString.Invariant($"face probe: {count} frames, {faces.Count} faces: decode {tDecode:0.00}s, detect+embed {tFaces:0.00}s, group+score {sw.Elapsed.TotalSeconds:0.00}s"));
        return res;
    }
}
