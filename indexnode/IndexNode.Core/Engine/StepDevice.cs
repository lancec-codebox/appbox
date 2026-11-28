namespace IndexNode;

/// <summary>
/// 0.13.96 (owner, 2026-11-28: "It'd be good if we could specify whether things run on the GPU or CPU for the steps that allow it"): the device of the step running on this
/// async flow. The node's step loop sets it around each step (run --step-device precheck=cpu,frames=cpu ...); the model code reads it through OrtOptions.Device, so a CPU step
/// on a CUDA node loads CPU models and never touches the card (and never takes the GPU lock).
/// </summary>
public static class StepDevice
{
    static readonly AsyncLocal<string?> current = new();
    /// <summary>The device of the running step; null outside a step (the node's own device applies).</summary>
    public static string? Current => current.Value;

    public static IDisposable Use(string? device) { var prev = current.Value; current.Value = device; return new Restore(prev); }
    sealed class Restore(string? prev) : IDisposable { public void Dispose() => current.Value = prev; }

    /// <summary>Steps that can run on either device (the others never touch a model on the card).</summary>
    public static readonly IReadOnlySet<string> Capable = new HashSet<string>(StringComparer.Ordinal) { "precheck", "frames", "sscd", "clip", "dino", "transcribe", "ocrsubs", "cast" };

    /// <summary>On a CUDA node, by default: the pre-check (its SSCD lookup) and the frames step (its subtitle-band search) run on the CPU, so they never wait for the card.</summary>
    public static readonly IReadOnlyDictionary<string, string> CudaDefaults = new Dictionary<string, string>(StringComparer.Ordinal) { ["precheck"] = "cpu", ["frames"] = "cpu" };

    /// <summary>"precheck=cpu,frames=cpu,sscd=cuda": step -> device; only steps of <see cref="Capable"/>, only cpu or cuda.</summary>
    public static Dictionary<string, string> Parse(string? spec)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (spec ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('='); if (eq <= 0) throw new ArgumentException($"--step-device {part}: expected step=cpu|cuda");
            var step = part[..eq].Trim(); var dev = part[(eq + 1)..].Trim().ToLowerInvariant();
            if (!Capable.Contains(step)) throw new ArgumentException($"--step-device {step}: one of {string.Join(", ", Capable)}");
            if (dev is not ("cpu" or "cuda")) throw new ArgumentException($"--step-device {part}: the device is cpu or cuda");
            d[step] = dev;
        }
        return d;
    }

    /// <summary>The device a step runs on: the node's device for a step that cannot choose; on a CPU node always cpu; on a CUDA node the --step-device entry, else the default.</summary>
    public static string For(string step, string nodeDevice, IReadOnlyDictionary<string, string>? chosen)
    {
        if (nodeDevice != "cuda" || !Capable.Contains(step)) return nodeDevice;
        if (chosen != null && chosen.TryGetValue(step, out var d)) return d;
        return CudaDefaults.TryGetValue(step, out var dd) ? dd : "cuda";
    }
}
