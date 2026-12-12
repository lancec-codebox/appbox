namespace IndexNode;

/// <summary>
/// 2026-12-12 (owner: "anything we do with the disk needs to be capped and happen on the Q drive"): the one folder all of IndexNode's local files live under.
/// INDEXNODE_DATA_DIR names it; with it set the config, the tools and models, every cache, the logs, the browser profile, the ensure'd versions and the
/// temp files (<c>tmp/</c>, TMP/TEMP/TMPDIR of this process and its children) are all below it. Unset, the old per-OS places and the system temp stay as they were.
/// INDEXNODE_CONFIG_DIR still names just the config folder (caches under it, as before) when INDEXNODE_DATA_DIR is not set.
/// </summary>
public static class DataRoot
{
    public const string DataEnv = "INDEXNODE_DATA_DIR", ConfigEnv = "INDEXNODE_CONFIG_DIR";
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

    static string? Env(string name) { var v = Environment.GetEnvironmentVariable(name); return string.IsNullOrWhiteSpace(v) ? null : v; }

    /// <summary>True when INDEXNODE_DATA_DIR is set: everything is under <see cref="Dir"/>, temp included.</summary>
    public static bool Custom => Env(DataEnv) != null;

    /// <summary>The root: INDEXNODE_DATA_DIR, else INDEXNODE_CONFIG_DIR, else the per-OS config folder as before.</summary>
    public static string Dir() => Path.GetFullPath(Env(DataEnv) ?? Env(ConfigEnv) ?? DefaultDir());

    public static string DefaultDir()
    {
        if (OperatingSystem.IsWindows()) return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "indexnode");
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var home = string.IsNullOrEmpty(xdg) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config") : xdg;
        return Path.Combine(home, "indexnode");
    }

    /// <summary>Where `indexnode ensure` keeps downloaded versions: the root when INDEXNODE_DATA_DIR or INDEXNODE_CONFIG_DIR is set, else the per-user local app data folder as before.</summary>
    public static string EnsureRoot() => Custom || Env(ConfigEnv) != null ? Dir() : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "indexnode");

    /// <summary>A folder under the root when INDEXNODE_DATA_DIR is set, else what it always was (<paramref name="legacy"/>).</summary>
    public static string Under(string sub, Func<string> legacy) => Custom ? Path.Combine(Dir(), sub) : legacy();

    /// <summary>The folder IndexNode's own temp files go in: <c>&lt;root&gt;/tmp</c> with a data dir, else the system temp.</summary>
    public static string TempRoot() => Custom ? Path.Combine(Dir(), "tmp") : Path.GetTempPath();

    /// <summary>With a data dir: TMP, TEMP and TMPDIR of this process point at <c>&lt;root&gt;/tmp</c>, so Path.GetTempPath() (every temp file and folder of the code, the libraries and the ffmpeg / yt-dlp children) lands there. Returns that folder, or null without a data dir.</summary>
    public static string? ApplyTemp()
    {
        if (!Custom) return null;
        var t = TempRoot(); Directory.CreateDirectory(t);
        foreach (var v in new[] { "TMP", "TEMP", "TMPDIR" }) Environment.SetEnvironmentVariable(v, t);
        return t;
    }

    /// <summary>Total bytes of the files under <paramref name="path"/> (0 when it is not there).</summary>
    public static long Size(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (!Directory.Exists(path)) return 0;
            long n = 0; foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })) n += f.Length;
            return n;
        }
        catch (IOException) { return 0; } catch (UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The newest write time of anything under the path (its own when it is a file).</summary>
    static DateTime Newest(string path)
    {
        try
        {
            if (File.Exists(path)) return File.GetLastWriteTimeUtc(path);
            var t = Directory.GetLastWriteTimeUtc(path);
            foreach (var f in new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })) if (f.LastWriteTimeUtc > t) t = f.LastWriteTimeUtc;
            return t;
        }
        catch (IOException) { return DateTime.UtcNow; } catch (UnauthorizedAccessException) { return DateTime.UtcNow; }
    }

    /// <summary>Evicts, oldest first, the files under <paramref name="dir"/> (all levels, those <paramref name="exempt"/> never) until the folder is at most <paramref name="maxBytes"/>. A file written in the last <paramref name="protect"/> is left alone (it is in use); a file that cannot be deleted (mapped, open) is skipped. Returns (files deleted, bytes freed). maxBytes of 0 or less: no cap.</summary>
    public static (int Files, long Bytes) Trim(string dir, long maxBytes, TimeSpan protect, Func<FileInfo, bool>? exempt = null, Func<DateTime>? now = null)
    {
        if (maxBytes <= 0 || !Directory.Exists(dir)) return (0, 0);
        var clock = (now ?? (() => DateTime.UtcNow))();
        List<FileInfo> files;
        try { files = new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList(); }
        catch (IOException) { return (0, 0); }
        long total = files.Sum(f => f.Length); int n = 0; long freed = 0;
        if (total <= maxBytes) return (0, 0);
        foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (total <= maxBytes) break;
            if (exempt != null && exempt(f)) continue;
            if (clock - f.LastWriteTimeUtc < protect) continue;
            long len = f.Length;
            try { f.Delete(); total -= len; freed += len; n++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        PruneEmptyDirs(dir);
        return (n, freed);
    }

    /// <summary>The temp folder's eviction: whole top-level entries (a work folder or a loose file) whose newest write anywhere inside is at least <paramref name="minAge"/> old, oldest first, until the folder is at most <paramref name="maxBytes"/>. Never part of a folder, never an entry with a recent write (a long job's files). Returns (entries deleted, bytes freed, bytes still in use). maxBytes of 0 or less: no cap.</summary>
    public static (int Entries, long Bytes, long Remaining) TrimTemp(string dir, long maxBytes, TimeSpan minAge, Func<DateTime>? now = null)
    {
        if (maxBytes <= 0 || !Directory.Exists(dir)) return (0, 0, 0);
        var clock = (now ?? (() => DateTime.UtcNow))();
        var items = new List<(string Path, DateTime Newest, long Size)>();
        try { foreach (var e in Directory.EnumerateFileSystemEntries(dir)) items.Add((e, Newest(e), Size(e))); }
        catch (IOException) { return (0, 0, 0); } catch (UnauthorizedAccessException) { return (0, 0, 0); }
        long total = items.Sum(i => i.Size); int n = 0; long freed = 0;
        foreach (var i in items.OrderBy(i => i.Newest))
        {
            if (total <= maxBytes) break;
            if (clock - i.Newest < minAge) continue;
            try { if (Directory.Exists(i.Path)) Directory.Delete(i.Path, true); else File.Delete(i.Path); total -= i.Size; freed += i.Size; n++; }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return (n, freed, Math.Max(0, total));
    }

    static void PruneEmptyDirs(string dir)
    {
        try { foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length)) try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch (IOException) { } }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The start-up sweep: what nobody has written for a day (the leftovers of a run that was killed) is deleted. With a data dir that is anything in <c>&lt;root&gt;/tmp</c>; without one only IndexNode's own entries of the system temp (names starting "indexnode") are touched. A shared parent folder (tmp/indexnode) stays, its stale children go. Returns the entries deleted.</summary>
    public static int SweepTemp(TimeSpan? olderThan = null, Func<DateTime>? now = null)
    {
        var age = olderThan ?? StaleAfter; var clock = (now ?? (() => DateTime.UtcNow))();
        var root = TempRoot(); if (!Directory.Exists(root)) return 0;
        try { return SweepDir(root, age, clock, 0, top: true); }
        catch (IOException) { return 0; } catch (UnauthorizedAccessException) { return 0; }
    }

    static int SweepDir(string dir, TimeSpan age, DateTime clock, int depth, bool top)
    {
        int n = 0;
        foreach (var e in Directory.EnumerateFileSystemEntries(dir))
        {
            if (top && !Custom && !Path.GetFileName(e).StartsWith("indexnode", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (clock - Newest(e) >= age) { if (Directory.Exists(e)) Directory.Delete(e, true); else File.Delete(e); n++; }
                else if (depth < 3 && Directory.Exists(e)) n += SweepDir(e, age, clock, depth + 1, false);
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return n;
    }
}
