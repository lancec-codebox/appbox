namespace IndexNode;

/// <summary>The validator's cache folder is bigger than --cache-max-gb: stop loudly instead of filling the disk (the first full run kept 66 GB).</summary>
public sealed class CacheCapExceededException(string dir, long bytes, long cap) : Exception($"validator cache {dir} holds {bytes / 1048576} MB, over the --cache-max-gb cap of {cap / 1048576} MB: stopping (nothing is evicted fast enough, or a zip is bigger than the cap)");

/// <summary>Where the validator's downloaded stage zips live, and the hard cap on them.</summary>
public static class ValidateCache
{
    /// <summary>TEMP, else TMP, else the OS temp path (which on Windows is TMP/TEMP/USERPROFILE and on Linux TMPDIR): never a hard-coded user folder. --cache-dir overrides.</summary>
    public static string Root(string? explicitDir = null)
    {
        if (!string.IsNullOrEmpty(explicitDir)) return Path.GetFullPath(explicitDir);
        foreach (var n in new[] { "TEMP", "TMP" }) if (Environment.GetEnvironmentVariable(n) is { Length: > 0 } v) return Path.Combine(v, "indexnode");
        return Path.Combine(Path.GetTempPath(), "indexnode");
    }
    /// <summary>The folder this process's StageZipStore uses: &lt;root&gt;/zips-&lt;pid&gt; (the name the dead-process sweep knows).</summary>
    public static string Dir(string root) => Path.Combine(root, "zips-" + Environment.ProcessId);
    public static long Size(string dir) { try { return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } }) : 0; } catch { return 0; } }
    public static void Check(string dir, long cap) { if (cap <= 0) return; var n = Size(dir); if (n > cap) throw new CacheCapExceededException(dir, n, cap); }
}
