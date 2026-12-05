namespace IndexNode;

/// <summary>The face probe's result on a sample: the score (null: no person with enough faces), how many people and faces it rests on, and each person's own score.</summary>
public sealed record AiFaceResult(double? Score, int People, int Faces, IReadOnlyList<double> PersonScores, string Model);

/// <summary>
/// 0.13.144 the AI hold by two probes, no LLM (owner, 2026-12-04: "it should be between the frame probe and the face probe").
/// Each probe says real, ai or unsure: the frame probe (SSCD frames, <see cref="PreCheckSettings.AiFlag"/> and <see cref="PreCheckSettings.AiFrameAi"/>) and the face probe
/// (the people seen most in the sample, <see cref="PreCheckSettings.AiFaceReal"/> and <see cref="PreCheckSettings.AiFaceAi"/>); a probe without a score is unsure.
///   - one says real, the other real or unsure: released (no hold);
///   - one says ai, the other ai or unsure: ai (held, and the review pass records the verdict);
///   - both unsure, or one ai and the other real: held for the owner (no verdict).
/// Measured 2026-12-04 on 60 sample frames (drama-index scripts/aiface_frames.py, aiface_slice.py): of 119 owner verdicts with a face score none is contradicted
/// (the one that was, 7SGqaEzMOv8, the owner corrected to ai); of 815 processed uploads judged real, 813 released, 0 called ai.
/// </summary>
public static class AiRule
{
    public const string Release = "release", Ai = "ai", Held = "held";
    public const string Real = "real", Unsure = "unsure";

    /// <summary>real below <paramref name="realBelow"/>, ai from <paramref name="aiFrom"/>, unsure between; no score is unsure.</summary>
    public static string Band(double? score, double realBelow, double aiFrom) => score is not { } s ? Unsure : s < realBelow ? Real : s >= aiFrom ? Ai : Unsure;

    public static string FrameBand(double? frame, PreCheckSettings s) => Band(frame, s.AiFlag, s.AiFrameAi);
    public static string FaceBand(double? face, PreCheckSettings s) => Band(face, s.AiFaceReal, s.AiFaceAi);

    /// <summary>The outcome for the two bands (see the class summary).</summary>
    public static string Decide(string face, string frame)
    {
        if ((face == Ai && frame == Real) || (face == Real && frame == Ai)) return Held;
        if (face == Real || frame == Real) return Release;
        if (face == Ai || frame == Ai) return Ai;
        return Held;
    }

    public static string Decide(double? face, double? frame, PreCheckSettings s) => Decide(FaceBand(face, s), FrameBand(frame, s));

    /// <summary>
    /// What a check records for an analysis: with the rule on and a face probe run, the rule's outcome; otherwise the frame probe's flag alone, as before 0.13.144
    /// (<see cref="Release"/> below the flag, <see cref="Held"/> from it: no verdict, the upload waits for a look).
    /// </summary>
    public static string Outcome(PreCheckAnalysis a, PreCheckSettings s) =>
        s.AiRule && a.Face != null ? Decide(a.Face.Score, a.AiScore, s) : a.AiScore >= s.AiFlag ? Held : Release;

    /// <summary>The hold flag of a check record: everything but a release is held.</summary>
    public static bool Flag(PreCheckAnalysis a, PreCheckSettings s) => Outcome(a, s) != Release;
}
