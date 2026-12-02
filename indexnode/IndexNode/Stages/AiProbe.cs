using System.Reflection;

namespace IndexNode;

/// <summary>
/// 0.12.0 AI-drama probe (0.13.123: model "ai-frames-v5"): a logistic regression on each L2-normalised SSCD frame vector,
/// p = sigmoid(((x - mu) / sd) . w + b); the drama score is the mean p over the sample frames. The weights are the embedded resource
/// Resources/ai-frames-v5.f32 (and ai-frames-v3.f32): little-endian f32, 1537 values in order mu[512], sd[512], w[512], b.
/// v5 (0.13.123, owner 2026-12-01: "the probe nominates, the AI review decides"): the probe no longer has to be right, it has to miss little. The score is the higher of two probes:
/// the one trained on the verdicts only (60 frames per upload), and v3 counted 0.09 lower. At the cut 0.45 that is "v5 at or above 0.45, or v3 at or above 0.54": on review-judged uploads neither
/// probe trained on (540 AI + 157 real of the 27-29 Nov holds; 6 AI + 285 real of uploads v3 never held) it nominates about 98% of the AI and sends about 31% of all uploads to the review.
/// v4 as shipped in 0.13.118-0.13.122 (trained with the AI-actor set added, and not re-checked on never-held uploads: root's mistake) nominated 65% of the AI at 29% of the uploads.
/// Scripts: drama-index scripts/ai_nominate_cut.py.
/// v4 (owner 2026-12-01, fewer real uploads called AI): trained on verdicts only (537 AI, 128 real, 60 frames each as the check scores them) plus the owner's
/// AI-actor set (155 uploads of four AI faces the actor index linked across dramas, which v3 passed). Out-of-half: at the cut that keeps 90% of AI held
/// it holds 25 of 128 real (v3 at its own 90% cut: 48); of 293 uploads v3 never held it holds 1; of the AI-actor set (held out) 127 of 155 (v3 at 0.62: 1).
/// Scripts: drama-index scripts/ai_v4_eval.py, ai_fp_curve.py.
/// </summary>
public sealed class AiProbe
{
    public const string ModelId = PreCheckSettings.AiModel;
    public const int Dim = 512;
    public float[] Mu { get; }
    public float[] Sd { get; }
    public float[] W { get; }
    public float B { get; }

    public AiProbe(ReadOnlySpan<byte> f32le)
    {
        if (f32le.Length != (3 * Dim + 1) * 4) throw new InvalidDataException($"{ModelId}: {f32le.Length} bytes, expected {(3 * Dim + 1) * 4}");
        var v = new float[3 * Dim + 1]; for (int i = 0; i < v.Length; i++) v[i] = BitConverter.ToSingle(f32le.Slice(i * 4, 4));   // little-endian hosts only (x64, arm64)
        Mu = v[..Dim]; Sd = v[Dim..(2 * Dim)]; W = v[(2 * Dim)..(3 * Dim)]; B = v[3 * Dim];
    }

    /// <summary>0.13.123: a second probe whose score, plus <see cref="AlsoOffset"/>, counts when it is the higher one (see <see cref="Score"/>). Null: this probe alone.</summary>
    public AiProbe? Also { get; init; }
    public double AlsoOffset { get; init; }
    /// <summary>ai-frames-v5: v3's score counts 0.09 lower, so one cut of 0.45 means "v5 at or above 0.45, or v3 at or above 0.54".</summary>
    public const double V3Offset = -0.09;

    static AiProbe? shared;
    public static AiProbe Default => shared ??= Load();
    static AiProbe Load()
    {
        static byte[] Res(string name) { using var s = typeof(AiProbe).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"missing resource {name}"); var b = new byte[s.Length]; s.ReadExactly(b); return b; }
        return new AiProbe(Res(ModelId + ".f32")) { Also = new AiProbe(Res("ai-frames-v3.f32")), AlsoOffset = V3Offset };
    }

    /// <summary>p of one (normalised) vector.</summary>
    public double P(ReadOnlySpan<float> x)
    {
        double z = B;
        for (int d = 0; d < Dim; d++) z += ((double)x[d] - Mu[d]) / Sd[d] * W[d];
        return 1.0 / (1.0 + Math.Exp(-z));
    }

    /// <summary>The drama score: the mean p over the rows (n x 512, each row normalised by the caller or here); with <see cref="Also"/>, the higher of that and the other probe's mean p plus its offset.</summary>
    public double Score(IReadOnlyList<float[]> rows)
    {
        if (rows.Count == 0) return 0;
        double sum = 0; var t = new float[Dim];
        foreach (var r in rows) { r.CopyTo(t, 0); Sscd.L2Normalize(t); sum += P(t); }
        double own = sum / rows.Count;
        return Also == null ? own : Math.Max(own, Also.Score(rows) + AlsoOffset);
    }

    /// <summary>Rows of f16 (as stored in sscd.zip): n x 512.</summary>
    public static float[][] RowsFromF16(byte[] f16)
    {
        int n = f16.Length / (Dim * 2); var rows = new float[n][];
        for (int i = 0; i < n; i++) { rows[i] = new float[Dim]; for (int d = 0; d < Dim; d++) rows[i][d] = (float)BitConverter.ToHalf(f16, (i * Dim + d) * 2); }
        return rows;
    }
}
