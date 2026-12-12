namespace IndexNode;

/// <summary>
/// 2026-12-12 (owner: everything local is capped): the describe stage's work folder (&lt;work&gt;/indexnode-describe/&lt;id&gt;/{src,run,entry}) is ~7.6 MB per drama and used to stay for ever.
/// A drama whose entry is written (or that was skipped or gated) keeps only its small summary files; a HELD drama keeps everything (the fix-up resumes from it); a failed one keeps it for a day, then the same trim.
/// The folder as a whole has a byte cap (disk.work-gb): finished folders go oldest first; a held or in-flight one (nothing final in its result.json, or written in the last hour) never.
/// </summary>
public static class DescribeWork
{
    /// <summary>The files a finished drama keeps (anywhere in its folder).</summary>
    public static readonly string[] Keep = ["calls.jsonl", "result.json", "problems.json", "repairs.json", "gate.json", "manifest.json"];
    public static readonly TimeSpan FailedKeep = TimeSpan.FromDays(1), InFlight = TimeSpan.FromHours(1);

    /// <summary>Deletes everything of the drama's folder except the summary files (and the folders that hold them). Returns the bytes freed.</summary>
    public static long Slim(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long freed = 0;
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList())
            {
                if (Keep.Contains(f.Name, StringComparer.OrdinalIgnoreCase)) continue;
                try { var n = f.Length; f.Delete(); freed += n; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
                try { if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
        return freed;
    }

    /// <summary>The state of the drama's run (result.json), null when there is none or it cannot be read.</summary>
    public static string? State(string dir)
    {
        try { var p = Path.Combine(dir, "run", "result.json"); return File.Exists(p) ? (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p)) as System.Text.Json.Nodes.JsonObject)?["state"]?.ToString() : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>The newest write of any FILE in the folder (a folder's own time moves when its files are deleted, which says nothing about the run); the folder's time when it holds no file.</summary>
    static DateTime NewestFile(string dir)
    {
        try
        {
            var t = DateTime.MinValue;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })) if (f.LastWriteTimeUtc > t) t = f.LastWriteTimeUtc;
            return t == DateTime.MinValue ? Directory.GetLastWriteTimeUtc(dir) : t;
        }
        catch (IOException) { return DateTime.UtcNow; } catch (UnauthorizedAccessException) { return DateTime.UtcNow; }
    }

    static bool Finished(string? state) => state is "written" or "gated" or "faces";

    /// <summary>The sweep over the work folder: a failed drama a day old is slimmed, a finished one is slimmed, then over <paramref name="maxBytes"/> the finished folders are deleted whole, oldest first. A held id (<paramref name="held"/>), a folder whose state is not final, and anything written in the last hour are never touched. Returns (folders slimmed, folders deleted, bytes freed, bytes in use).</summary>
    public static (int Slimmed, int Deleted, long Freed, long Remaining) Sweep(string workDir, long maxBytes, Func<string, bool>? held = null, Func<DateTime>? now = null)
    {
        if (!Directory.Exists(workDir)) return (0, 0, 0, 0);
        var clock = (now ?? (() => DateTime.UtcNow))(); int slim = 0, del = 0; long freed = 0;
        var items = new List<(string Dir, string? State, DateTime Newest, long Size)>();
        foreach (var d in Directory.GetDirectories(workDir))
        {
            if (held != null && held(Path.GetFileName(d))) continue;
            var state = State(d); var newest = NewestFile(d);
            if (clock - newest < InFlight) { items.Add((d, null, newest, DataRoot.Size(d))); continue; }   // in flight (or just ended): not touched
            if (Finished(state) || (state == "failed" && clock - newest >= FailedKeep)) { var f = Slim(d); if (f > 0) { slim++; freed += f; } items.Add((d, "final", newest, DataRoot.Size(d))); }
            else items.Add((d, null, newest, DataRoot.Size(d)));   // held, failed within the day, or no result yet
        }
        long total = items.Sum(i => i.Size);
        if (maxBytes > 0 && total > maxBytes)
            foreach (var i in items.Where(i => i.State == "final").OrderBy(i => i.Newest))
            {
                if (total <= maxBytes) break;
                try { Directory.Delete(i.Dir, true); total -= i.Size; freed += i.Size; del++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        return (slim, del, freed, Math.Max(0, total));
    }
}
