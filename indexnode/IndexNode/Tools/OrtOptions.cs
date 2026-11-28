using Microsoft.ML.OnnxRuntime;

namespace IndexNode;

/// <summary>The one way IndexNode builds ONNX Runtime session options. Spinning is off: with more ORT threads than cores, spin-waiting halves the throughput (OCR measured 13 fps with 16x2 threads against 27 fps with 1 thread each or spinning off). The sum of the intra-op threads of all sessions running at once must stay within the node's thread budget: pass each session its share, not the whole budget.
/// With <see cref="Device"/> = "cuda" every session runs on the CUDA execution provider and the build fails hard instead of falling back to the CPU: appending the provider throws when the CUDA libraries do not load, and session.disable_cpu_ep_fallback makes session creation throw when a graph node would run on the CPU (only in strict mode, INDEXNODE_CUDA_STRICT=1; by default the CUDA provider must load and be registered, and small shape ops may stay on the CPU).</summary>
public static class OrtOptions
{
    /// <summary>"cpu" (default) or "cuda"; set once at start by `run --gpu` / `--device` / INDEXNODE_DEVICE.</summary>
    public static string Device { get => StepDevice.Current ?? device; set => device = value; }   // 0.13.96: inside a step, that step's device (StepDevice)
    static string device = "cpu";
    public static int DeviceId { get; set; }
    public static bool Cuda => Device == "cuda";
    /// <summary>Strict mode (INDEXNODE_CUDA_STRICT=1): refuse any graph node on the CPU. Default: the CUDA provider must load and be registered, small shape ops may stay on the CPU.</summary>
    public static bool Strict => Environment.GetEnvironmentVariable("INDEXNODE_CUDA_STRICT") == "1";

    public static string ParseDevice(string? v)
    {
        var d = (v ?? "cpu").Trim().ToLowerInvariant();
        return d is "cpu" or "cuda" ? d : throw new ArgumentException($"--device: cpu or cuda (got '{v}')");
    }

    /// <summary>Frames per model call: the CPU size, or the GPU size (64-256 keeps an A100 busy).</summary>
    public static int Batch(int cpu, int gpu) => Cuda ? gpu : cpu;

    /// <summary>Config entries every session gets, on every device. session.x64quantprecision=1: without it ONNX Runtime's u8s8 int8 kernels on x64 CPUs with AVX2 but no VNNI (AMD Zen 3, ...) saturate their 16-bit intermediate sums, so an int8 model (SSCD) gives different vectors on different machines. With 1 every CPU takes the non-saturating path. It only affects quantised ops (fp32 models are unchanged) and is a plain config entry the CUDA provider ignores.</summary>
    public static readonly IReadOnlyList<(string Key, string Value)> ConfigEntries =
    [
        ("session.intra_op.allow_spinning", "0"),
        ("session.inter_op.allow_spinning", "0"),
        ("session.x64quantprecision", "1"),
    ];

    public static SessionOptions Make(int intraThreads, bool quiet = false) => Make(intraThreads, quiet, Device, DeviceId);

    /// <summary>0.13.92: the CUDA arena's growth (env INDEXNODE_CUDA_ARENA; default kSameAsRequested).</summary>
    public static string CudaArena => Environment.GetEnvironmentVariable("INDEXNODE_CUDA_ARENA") is "kNextPowerOfTwo" ? "kNextPowerOfTwo" : "kSameAsRequested";

    /// <summary>0.13.85: the cuDNN convolution algorithm search for a CUDA session: null = the provider's default (EXHAUSTIVE: best for fixed shapes such as SSCD's),
    /// "HEURISTIC" or "DEFAULT" for models whose input shape changes call to call (the OCR reader), where an exhaustive search for every new shape costs more than it saves.</summary>
    public static string? CheckConvSearch(string? v) => v == null ? null : v.Trim().ToUpperInvariant() is "EXHAUSTIVE" or "HEURISTIC" or "DEFAULT" ? v.Trim().ToUpperInvariant() : throw new ArgumentException($"cudnn conv algo search: EXHAUSTIVE, HEURISTIC or DEFAULT (got '{v}')");

    public static SessionOptions Make(int intraThreads, bool quiet, string device, int deviceId = 0, string? convSearch = null)
    {
        var so = new SessionOptions { IntraOpNumThreads = Math.Max(1, intraThreads), InterOpNumThreads = 1 };
        foreach (var (k, v) in ConfigEntries) so.AddSessionConfigEntry(k, v);
        if (quiet) so.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
        if (device == "cuda")
        {
            try
            {
                if (!OrtEnv.Instance().GetAvailableProviders().Contains("CUDAExecutionProvider")) throw new InvalidOperationException("CUDAExecutionProvider is not available in this ONNX Runtime build");
                // 0.13.92: every CUDA session takes options. The arena grows by what is asked (kSameAsRequested), not in powers of two: with two lanes on the T4 the
                // default arenas filled the 16 GB card and the OCR session could not start (CUBLAS_STATUS_ALLOC_FAILED, 2026-11-28). Env overrides for measuring:
                // INDEXNODE_CUDA_ARENA (kSameAsRequested | kNextPowerOfTwo), INDEXNODE_CUDA_MAX_WORKSPACE (1 | 0: cuDNN's largest convolution workspace).
                using var cuda = new OrtCUDAProviderOptions();
                var o = new Dictionary<string, string> { ["device_id"] = deviceId.ToString(System.Globalization.CultureInfo.InvariantCulture), ["arena_extend_strategy"] = CudaArena };
                if (CheckConvSearch(convSearch) is { } cs) o["cudnn_conv_algo_search"] = cs;
                if (Environment.GetEnvironmentVariable("INDEXNODE_CUDA_MAX_WORKSPACE") is "0" or "1") o["cudnn_conv_use_max_workspace"] = Environment.GetEnvironmentVariable("INDEXNODE_CUDA_MAX_WORKSPACE")!;
                cuda.UpdateOptions(o);
                so.AppendExecutionProvider_CUDA(cuda);
            }
            catch (Exception e)
            {
                so.Dispose();
                throw new InvalidOperationException($"--device cuda: the ONNX Runtime CUDA provider could not be loaded ({e.Message}). This build needs the GPU package (Microsoft.ML.OnnxRuntime.Gpu.Linux), CUDA 12 and cuDNN 9; refusing to fall back to the CPU.", e);
            }
            if (Strict) so.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
        }
        return so;
    }

    /// <summary>A session on the configured device; logs the provider the first time.</summary>
    public static InferenceSession Session(string path, int intraThreads, bool quiet = false, string? convSearch = null)
    {
        var so = Make(intraThreads, quiet, Device, DeviceId, convSearch);
        try
        {
            var s = new InferenceSession(path, so);
            LogProvider(Path.GetFileName(path));
            return s;
        }
        catch (OnnxRuntimeException e) when (Cuda) { throw new InvalidOperationException($"--device cuda: {Path.GetFileName(path)} cannot run entirely on the GPU ({e.Message}); refusing to fall back to the CPU. INDEXNODE_CUDA_STRICT=1 is set, which refuses any CPU node.", e); }
        finally { so.Dispose(); }
    }

    private static readonly Dictionary<string, Lazy<InferenceSession>> shared = new();
    /// <summary>
    /// One loaded copy per model file, device and thread count for the whole process: every worker (and every step instance) uses it, so two workers hold one model in memory, not two.
    /// InferenceSession.Run is documented as thread-safe (concurrent calls share the session's thread pool and read-only weights), so no lock is needed. The caller must NOT dispose it.
    /// </summary>
    public static InferenceSession Shared(string path, int intraThreads, bool quiet = false, string? convSearch = null)
    {
        var key = $"{Path.GetFullPath(path)}|{Device}:{DeviceId}|{intraThreads}|{convSearch}";
        Lazy<InferenceSession> l;
        lock (shared) { specs[key] = (path, intraThreads, quiet, convSearch); if (!shared.TryGetValue(key, out l!)) shared[key] = l = new Lazy<InferenceSession>(() => Session(path, intraThreads, quiet, convSearch), LazyThreadSafetyMode.ExecutionAndPublication); }
        return l.Value;
    }
    static readonly Dictionary<string, (string Path, int Threads, bool Quiet, string? Conv)> specs = new();

    /// <summary>0.13.96 (owner: "release not the model but its shared memory"): disposes the CUDA sessions (weights and the arena that holds the step's working memory) and
    /// returns, for each, how to load it again: the caller loads them again at once, in the background, so the weights are back before the next step and the arena starts empty.</summary>
    public static List<Action> UnloadCudaReloadable()
    {
        var sessions = new List<InferenceSession>(); var again = new List<Action>();
        lock (shared)
            foreach (var k in shared.Keys.Where(k => k.Contains("|cuda:", StringComparison.Ordinal)).ToList())
            {
                if (shared[k].IsValueCreated)
                {
                    sessions.Add(shared[k].Value);
                    if (specs.TryGetValue(k, out var sp)) again.Add(() => { using (StepDevice.Use("cuda")) Shared(sp.Path, sp.Threads, sp.Quiet, sp.Conv); });
                }
                shared.Remove(k);
            }
        foreach (var s in sessions) try { s.Dispose(); } catch { }
        return again;
    }
    /// <summary>Disposes every shared session and forgets it: the next Shared() loads again. A batch calls this between stages so only one stage's models are in memory; nothing may be running on them.</summary>
    public static int UnloadShared(bool cudaOnly = false)
    {   // 0.13.96: cudaOnly: only the sessions on the card (another lane may be using its CPU sessions)
        List<InferenceSession> sessions = new();
        lock (shared)
        {
            foreach (var k in shared.Keys.Where(k => !cudaOnly || k.Contains("|cuda:", StringComparison.Ordinal)).ToList())
            { if (shared[k].IsValueCreated) sessions.Add(shared[k].Value); shared.Remove(k); }
        }
        foreach (var s in sessions) try { s.Dispose(); } catch { }
        return sessions.Count;
    }
    /// <summary>Models loaded in this process (tests, and the memory report).</summary>
    public static int SharedCount { get { lock (shared) return shared.Count(x => x.Value.IsValueCreated); } }

    private static readonly HashSet<string> logged = new();
    private static void LogProvider(string model)
    {
        lock (logged) if (!logged.Add(Device)) return;
        Log.Info($"onnxruntime: session {model}: provider {(Cuda ? "CUDAExecutionProvider (device " + DeviceId + (Strict ? ", strict: no CPU nodes" : ", small shape ops may stay on CPU") + ")" : "CPUExecutionProvider")}");
    }
}
