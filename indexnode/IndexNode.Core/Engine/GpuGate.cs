using System.Diagnostics;

namespace IndexNode;

/// <summary>
/// 0.13.92 (owner, 2026-11-28: "if we did have a lock ... around the GPU ... maybe it would be fine to do the two-lane thing"): on a CUDA node, the steps that run on the card
/// take one process-wide lock, so with two lanes one lane's CPU steps (frames, centers, thumbs, a decode) run while the other lane's GPU step has the card, and two GPU steps
/// never share it (the T4's 16 GB filled with two lanes at once on 2026-11-28: CUBLAS_STATUS_ALLOC_FAILED in OCR). Env INDEXNODE_GPU_LOCK=0 turns it off.
/// </summary>
public static class GpuGate
{
    static readonly SemaphoreSlim gate = new(1, 1);
    /// <summary>The steps that run on the card with --device cuda.</summary>
    public static readonly IReadOnlySet<string> Steps = new HashSet<string>(StringComparer.Ordinal) { "sscd", "clip", "dino", "transcribe", "ocrsubs", "cast" };
    public static bool On => Environment.GetEnvironmentVariable("INDEXNODE_GPU_LOCK") != "0";
    /// <summary>Total time steps waited for the card (ms), for the run's summary.</summary>
    public static long WaitedMs;

    /// <summary>The lock for <paramref name="step"/> on <paramref name="device"/>, or null when the step does not take it (not CUDA, not a GPU step, or the lock is off).</summary>
    public static async Task<IDisposable?> EnterAsync(string? device, string step, CancellationToken ct)
    {
        if (device != "cuda" || !On || !StepDevice.Capable.Contains(step) || Sectioned.Contains(step) || InPhase) return null;   // 0.13.98: these take it in sections; 0.13.99: a phase holds it   // 0.13.96: any GPU-capable step that runs on cuda (precheck and frames too, when set to cuda)
        var sw = Stopwatch.StartNew();
        await gate.WaitAsync(ct);
        Interlocked.Add(ref WaitedMs, sw.ElapsedMilliseconds);
        if (sw.Elapsed.TotalSeconds >= 1) Log.Info($"gpu: {step} waited {sw.Elapsed.TotalSeconds:0.0}s for the card");
        return new Held();
    }

    /// <summary>0.13.95: releases every loaded GPU model (set by the node: the shared ONNX sessions and the sherpa recognisers). The CUDA arenas keep their memory between
    /// runs, so on a 1-lane T4 the models of sscd, transcribe, OCR and cast together held 15.9 of 16 GB and cast failed to allocate (2026-11-28, 0.13.94, two uploads).</summary>
    public static Action? Unload;
    public static int Unloads;

    /// <summary>0.13.95: after a GPU step, release the loaded GPU models so the next step starts on a clean card (each model then loads once per upload). 0.13.96: on any
    /// number of lanes: every use of the card is now under the lock (a step that does not take it runs on the CPU), and only CUDA sessions are released, so another lane's
    /// CPU models are untouched. Env INDEXNODE_GPU_UNLOAD=0 keeps them loaded.</summary>
    public static void AfterStep(string? device, string step, int lanes)
    {
        if (device != "cuda" || !StepDevice.Capable.Contains(step) || Unload == null || Environment.GetEnvironmentVariable("INDEXNODE_GPU_UNLOAD") == "0") return;
        var sw = Stopwatch.StartNew(); Unload(); Interlocked.Increment(ref Unloads);
        Log.Info($"gpu: models released after {step} ({sw.Elapsed.TotalSeconds:0.0}s)");
    }

    /// <summary>0.13.98 (owner: "Build a finer-grained lock"): steps that take the lock only around their model work (<see cref="SectionAsync"/>), so their CPU work
    /// (frames out of the zip, audio decode, voice detection, clustering, the zip and its upload) runs beside the other lane's model work.</summary>
    public static readonly IReadOnlySet<string> Sectioned = new HashSet<string>(StringComparer.Ordinal) { "sscd", "clip", "transcribe", "ocrsubs", "cast" };   // 2026-12-11: clip too: its handler takes SectionAsync, so a whole-step lock around it would wait on itself

    /// <summary>0.13.98: the lock for one section of model work. Its models are taken inside it, and at its end they are released (and loaded again in the background), so
    /// one section at a time means one model's working memory on the card. Null off CUDA or with the lock off.</summary>
    public static async Task<IDisposable?> SectionAsync(string? device, string step, CancellationToken ct)
    {
        if (device != "cuda" || !On) return null;
        if (InPhase) return new PhaseSection(device, step);   // 0.13.99: the upload's GPU phase holds the lock: only the release at the section's end
        var sw = Stopwatch.StartNew(); await gate.WaitAsync(ct); Waited(step, sw);
        return new Section(device, step);
    }
    /// <summary>The same, for code that is not async (transcribe's decode loop).</summary>
    public static IDisposable? SectionSync(string? device, string step, CancellationToken ct)
    {
        if (device != "cuda" || !On) return null;
        if (InPhase) return new PhaseSection(device, step);
        var sw = Stopwatch.StartNew(); gate.Wait(ct); Waited(step, sw);
        return new Section(device, step);
    }
    static void Waited(string step, Stopwatch sw)
    {
        Interlocked.Add(ref WaitedMs, sw.ElapsedMilliseconds);
        if (sw.Elapsed.TotalSeconds >= 1) Log.Info($"gpu: {step} waited {sw.Elapsed.TotalSeconds:0.0}s for the card");
    }
    /// <summary>The step loop's release after a whole step: not for sectioned steps (their sections release).</summary>
    public static void AfterWholeStep(string? device, string step, int lanes) { if (!Sectioned.Contains(step)) AfterStep(device, step, lanes); }

    // ------------------------------------------------------------------ 0.13.99: the GPU phase of an upload
    static readonly AsyncLocal<bool> inPhase = new();
    /// <summary>True on the flow of an upload whose GPU phase holds the lock.</summary>
    public static bool InPhase => inPhase.Value;
    public static bool PhaseOn => Environment.GetEnvironmentVariable("INDEXNODE_GPU_PHASE") != "0";
    /// <summary>The order of an upload's steps on a CUDA node: the CPU head (frames), the GPU steps back to back, then the CPU tail; anything else keeps its place at the end.</summary>
    static readonly string[] phaseOrder = ["frames", "sscd", "clip", "transcribe", "ocrsubs", "cast", "centers", "thumbs", "dino", "sync"];
    public static List<string> PhaseOrder(IEnumerable<string> plan)
    {
        var list = plan.ToList();
        return list.Select((s, i) => (s, i)).OrderBy(x => Array.IndexOf(phaseOrder, x.s) is var k && k >= 0 ? k : phaseOrder.Length + x.i).Select(x => x.s).ToList();
    }
    /// <summary>Takes the lock for an upload's GPU phase and marks this flow as in it (the caller ends it with the returned handle, on the same flow).</summary>
    public static async Task<IDisposable?> PhaseAsync(string? device, CancellationToken ct)
    {
        if (device != "cuda" || !On || !PhaseOn) return null;
        var sw = Stopwatch.StartNew(); await gate.WaitAsync(ct); Waited("gpu phase", sw);
        return new Held();
    }
    public static void SetInPhase(bool v) => inPhase.Value = v;

    sealed class PhaseSection(string device, string step) : IDisposable
    {
        int done;
        public void Dispose() { if (Interlocked.Exchange(ref done, 1) == 0) AfterStep(device, step, 0); }
    }

    sealed class Section(string device, string step) : IDisposable
    {
        int done;
        public void Dispose() { if (Interlocked.Exchange(ref done, 1) != 0) return; try { AfterStep(device, step, 0); } finally { gate.Release(); } }
    }

    sealed class Held : IDisposable { int released; public void Dispose() { if (Interlocked.Exchange(ref released, 1) == 0) gate.Release(); } }
}
