using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 2026-12-12: what IndexNode keeps on the local disk. One row per folder under the data root (INDEXNODE_DATA_DIR, see <see cref="DataRoot"/>) with its size, byte cap, what evicts it and the free space of its drive.
/// <c>indexnode disk [--json]</c> prints it (read only: nothing is written or deleted); serve's health JSON carries the same rows under "disk"; <see cref="Enforce"/> is the eviction the node runs at start and every <see cref="Every"/>.
/// </summary>
public static class DiskCommand
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    /// <summary>A cache file written this recently is in use and is not evicted.</summary>
    public static readonly TimeSpan Protect = TimeSpan.FromMinutes(10);
    /// <summary>A temp entry (folder or file) whose newest write is younger than this is never evicted.</summary>
    public static readonly TimeSpan TempMinAge = TimeSpan.FromHours(1);

    public sealed record Row(string Name, string Path, string Kind, long? CapBytes, string Evicts, long Bytes, long? DriveFreeBytes, string Drive)
    {
        public bool OverCap => CapBytes is { } c && Bytes > c;
        public JsonObject ToJson() => new() { ["name"] = Name, ["path"] = Path, ["kind"] = Kind, ["capBytes"] = CapBytes, ["evicts"] = Evicts, ["bytes"] = Bytes, ["mb"] = Bytes >> 20, ["overCap"] = OverCap, ["driveFreeBytes"] = DriveFreeBytes, ["drive"] = Drive };
    }

    static string DriveOf(string path) { try { return System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path)) ?? ""; } catch { return ""; } }

    /// <summary>The folders, from the config: caches (capped, evicted oldest first), required files (tools, models, ensure'd versions: counted, never evicted), temp, logs, and everything else under the root.</summary>
    public static List<Row> Rows(NodeConfig cfg)
    {
        var root = DataRoot.Dir(); var d = cfg.DiskCaps;
        var rows = new List<Row>();
        Row Make(string name, string path, string kind, long? cap, string evicts) { var full = System.IO.Path.GetFullPath(path); return new Row(name, full, kind, cap is > 0 ? cap : null, evicts, DataRoot.Size(full), DiskGuard.Free(full), DriveOf(full)); }
        long Gb(double g) => DiskSettings.Bytes(g);
        var framesGb = cfg.Search?.LocalCacheGb ?? 20;
        rows.Add(Make("frames-cache", System.IO.Path.Combine(root, "frames-cache"), "cache", Gb(framesGb), "least recently used file first (index.local-cache-gb)"));
        rows.Add(Make("frame-codes", System.IO.Path.Combine(root, "frame-codes"), "cache", Gb(d.FrameCodesGb), "oldest written file first (disk.frame-codes-gb)"));
        rows.Add(Make("search-cache", System.IO.Path.Combine(root, "search-cache"), "cache", Gb(d.SearchCacheGb), "oldest file first; only the loaded version stays (disk.search-cache-gb)"));
        rows.Add(Make("tmp", DataRoot.Custom ? DataRoot.TempRoot() : System.IO.Path.Combine(DataRoot.TempRoot(), "indexnode"), "temp", Gb(d.TempGb), "deleted after use; files untouched for a day swept at start; oldest first over the cap (disk.temp-gb)"));
        rows.Add(Make("tools", NodeConfig.ToolsDir(), "required", null, "never (ffmpeg, yt-dlp, model files)"));
        rows.Add(Make("clip-metaclip2", System.IO.Path.Combine(root, "clip-metaclip2"), "required", null, "never (the clip text model)"));
        rows.Add(Make("versions", System.IO.Path.Combine(DataRoot.EnsureRoot(), "versions"), "required", null, "never (indexnode ensure downloads)"));
        rows.Add(Make("logs", RollingFile.DefaultDir(), "log", null, "each node's log rolls at 20 MB, two files"));
        rows.Add(Make("brave-profile", cfg.Browser?.ResolveProfileDir() ?? BrowserConfig.DefaultProfileDir(), "profile", null, "never (the watch-later browser's cookies; its disk cache is capped at 256 MB)"));
        // everything else under the root (config.json, state.json, copilot.json, ...), so the total is the whole root
        var known = rows.Select(r => r.Path).Where(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase)).ToList();
        long other = DataRoot.Size(root) - known.Sum(DataRoot.Size);
        rows.Add(new Row("other", root, "other", null, "config and state files", Math.Max(0, other), DiskGuard.Free(root), DriveOf(root)));
        return rows;
    }

    public static JsonObject Json(NodeConfig cfg)
    {
        var rows = Rows(cfg); var root = DataRoot.Dir();
        return new JsonObject { ["root"] = root, ["dataDirSet"] = DataRoot.Custom, ["drive"] = DriveOf(root), ["driveFreeBytes"] = DiskGuard.Free(root), ["tempRoot"] = DataRoot.TempRoot(), ["folders"] = new JsonArray(rows.Select(r => (JsonNode)r.ToJson()).ToArray()) };
    }

    static JsonObject? cached; static DateTime cachedAt;
    /// <summary>The same numbers for serve's health JSON, at most once a minute (sizing a big cache folder is not free).</summary>
    public static JsonNode? CachedJson()
    {
        lock (typeof(DiskCommand))
        {
            if (cached == null || DateTime.UtcNow - cachedAt > TimeSpan.FromMinutes(1)) { try { cached = Json(NodeConfig.Load()); cachedAt = DateTime.UtcNow; } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; } }
            return cached.DeepClone();
        }
    }

    public static string Text(NodeConfig cfg)
    {
        var rows = Rows(cfg); var root = DataRoot.Dir(); var sb = new StringBuilder();
        sb.AppendLine($"root: {root}{(DataRoot.Custom ? "" : "   (INDEXNODE_DATA_DIR is not set: the default places)")}");
        sb.AppendLine($"temp: {DataRoot.TempRoot()}");
        sb.AppendLine($"{"folder",-15}{"kind",-9}{"size",11}{"cap",11}  {"drive free",11}  path");
        foreach (var r in rows) sb.AppendLine($"{r.Name,-15}{r.Kind,-9}{DiskGuard.Fmt(r.Bytes),11}{(r.CapBytes is { } c ? DiskGuard.Fmt(c) : "-"),11}  {DiskGuard.Fmt(r.DriveFreeBytes),11}  {r.Path}{(r.OverCap ? "   OVER CAP" : "")}");
        sb.AppendLine($"total under the root: {DiskGuard.Fmt(DataRoot.Size(root))}; drive {DriveOf(root)} free {DiskGuard.Fmt(DiskGuard.Free(root))}");
        return sb.ToString();
    }

    public static Task<int> RunAsync(Args a)
    {
        var cfg = NodeConfig.Load();
        Console.WriteLine(a.Has("json") ? Json(cfg).ToJsonString(NodeConfig.Json) : Text(cfg).TrimEnd());
        return Task.FromResult(0);
    }

    /// <summary>Evicts the caches down to their caps and sweeps stale temp. The frames cache evicts as it fills (and is trimmed here too, for a lowered cap); the frame-codes and search-cache folders go oldest first; temp over its cap goes oldest first. Required files are never touched. Returns a line for the log (empty when nothing was done).</summary>
    public static string Enforce(NodeConfig cfg, bool sweepTemp = true, Func<DateTime>? now = null)
    {
        var root = DataRoot.Dir(); var d = cfg.DiskCaps; var sb = new StringBuilder();
        void Note(string name, (int Files, long Bytes) r) { if (r.Files > 0) sb.Append($" {name}: evicted {r.Files} file(s), {DiskGuard.Fmt(r.Bytes)};"); }
        try { if (sweepTemp) { var n = DataRoot.SweepTemp(null, now); if (n > 0) sb.Append($" tmp: swept {n} stale entr{(n == 1 ? "y" : "ies")};"); } } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Note("frames-cache", DataRoot.Trim(System.IO.Path.Combine(root, "frames-cache"), DiskSettings.Bytes(cfg.Search?.LocalCacheGb ?? 20), Protect, f => !f.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase), now));
        Note("frame-codes", DataRoot.Trim(System.IO.Path.Combine(root, "frame-codes"), DiskSettings.Bytes(d.FrameCodesGb), Protect, null, now));
        Note("search-cache", DataRoot.Trim(System.IO.Path.Combine(root, "search-cache"), DiskSettings.Bytes(d.SearchCacheGb), Protect, null, now));
        // temp: whole top-level entries only, and only when nothing in them was written for an hour (a describe run holds its folder for 15+ minutes)
        var t = DataRoot.TrimTemp(DataRoot.Custom ? DataRoot.TempRoot() : System.IO.Path.Combine(DataRoot.TempRoot(), "indexnode"), DiskSettings.Bytes(d.TempGb), TempMinAge, now);
        Note("tmp", (t.Entries, t.Bytes));
        if (DiskSettings.Bytes(d.TempGb) is > 0 and var cap && t.Remaining > cap) sb.Append($" tmp over cap: {t.Remaining / (double)(1L << 30):0.#} GB in use;");
        return sb.Length == 0 ? "" : "disk:" + sb.ToString().TrimEnd(';');
    }

    /// <summary>2026-12-12: the one-shot "who" lookup's index cache: a temp folder that is removed when the command ends.</summary>
    public static string WhoCache() { var d = Path.Combine(Path.GetTempPath(), "who-" + Guid.NewGuid().ToString("N")[..8]); AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(d, true); } catch { } }; return d; }
    static Timer? timer;
    /// <summary>A long-running node (run, serve): the first <see cref="Enforce"/> now, then every <see cref="Every"/>; each line that did something goes to the log.</summary>
    public static void StartPeriodic(NodeConfig cfg)
    {
        void Tick(bool first) { try { var s = Enforce(cfg, first); if (s.Length > 0) Log.Info(s); } catch (Exception e) when (e is not OperationCanceledException) { Log.Info("disk: enforcement failed (" + e.Message + ")"); } }
        Tick(true);
        timer ??= new Timer(_ => Tick(false), null, Every, Every);
    }
}
