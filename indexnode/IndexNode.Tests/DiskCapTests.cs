using Xunit;
namespace IndexNode.Tests;

/// <summary>2026-12-12: INDEXNODE_DATA_DIR is the one root (config, tools, caches, logs, temp), every cache has a byte cap that evicts oldest first, required files are counted but never evicted, stale temp is swept, `indexnode disk` only reads.</summary>
public class DiskCapTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "dcap-" + Guid.NewGuid().ToString("N")[..8]);
    readonly Dictionary<string, string?> saved = new();
    public DiskCapTests() { Directory.CreateDirectory(root); foreach (var v in new[] { "INDEXNODE_DATA_DIR", "INDEXNODE_CONFIG_DIR", "TMP", "TEMP", "TMPDIR" }) saved[v] = Environment.GetEnvironmentVariable(v); }
    public void Dispose() { foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v); try { Directory.Delete(root, true); } catch { } }
    static void Set(string k, string? v) => Environment.SetEnvironmentVariable(k, v);

    static string Put(string dir, string name, int bytes, DateTime written)
    {
        Directory.CreateDirectory(dir); var p = Path.Combine(dir, name); File.WriteAllBytes(p, new byte[bytes]); File.SetLastWriteTimeUtc(p, written); return p;
    }
    static readonly DateTime Now = new(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TrimEvictsOldestFirstUntilUnderTheCap()
    {
        var d = Path.Combine(root, "c");
        var a = Put(d, "a.bin", 400, Now.AddHours(-5)); var b = Put(d, "b.bin", 400, Now.AddHours(-4)); var c = Put(d, "c.bin", 400, Now.AddHours(-3)); var e = Put(Path.Combine(d, "sub"), "e.bin", 400, Now.AddHours(-1));
        var (files, bytes) = DataRoot.Trim(d, 900, TimeSpan.FromMinutes(10), null, () => Now);
        Assert.Equal(2, files); Assert.Equal(800, bytes);
        Assert.False(File.Exists(a)); Assert.False(File.Exists(b)); Assert.True(File.Exists(c)); Assert.True(File.Exists(e));
        Assert.True(DataRoot.Size(d) <= 900);
    }

    [Fact]
    public void TrimLeavesRecentFilesExemptFilesAndZeroCapAlone()
    {
        var d = Path.Combine(root, "c");
        var fresh = Put(d, "fresh.bin", 500, Now.AddMinutes(-1)); var keep = Put(d, "model.onnx", 500, Now.AddDays(-9)); var old = Put(d, "old.bin", 500, Now.AddDays(-8));
        var (n, _) = DataRoot.Trim(d, 100, TimeSpan.FromMinutes(10), f => f.Name.EndsWith(".onnx"), () => Now);
        Assert.Equal(1, n); Assert.True(File.Exists(fresh)); Assert.True(File.Exists(keep)); Assert.False(File.Exists(old));   // over the cap still: what is in use or required stays
        Assert.Equal((0, 0L), DataRoot.Trim(d, 0, TimeSpan.Zero, null, () => Now));
        Assert.Equal((0, 0L), DataRoot.Trim(Path.Combine(root, "nope"), 10, TimeSpan.Zero, null, () => Now));
    }

    [Fact]
    public void DataDirIsTheRootAndWinsOverConfigDir()
    {
        Set("INDEXNODE_DATA_DIR", null); Set("INDEXNODE_CONFIG_DIR", Path.Combine(root, "cfg"));
        Assert.Equal(Path.Combine(root, "cfg"), NodeConfig.ConfigDir()); Assert.False(DataRoot.Custom);
        Assert.Equal(Path.GetTempPath(), DataRoot.TempRoot());   // no data dir: the system temp, as before
        Assert.Null(DataRoot.ApplyTemp());
        Set("INDEXNODE_DATA_DIR", Path.Combine(root, "data"));
        Assert.Equal(Path.Combine(root, "data"), NodeConfig.ConfigDir()); Assert.Equal(Path.Combine(root, "data", "tools"), NodeConfig.ToolsDir()); Assert.Equal(Path.Combine(root, "data", "config.json"), NodeConfig.ConfigPath());
        Assert.Equal(Path.Combine(root, "data", "logs"), RollingFile.DefaultDir()); Assert.Equal(Path.Combine(root, "data", "site"), Publish.DefaultOut()); Assert.Equal(Path.Combine(root, "data", "setup"), MedusaSetup.DefaultDir());
        Assert.Equal(Path.Combine(root, "data", "brave-profile"), BrowserConfig.DefaultProfileDir()); Assert.Equal(Path.Combine(root, "data"), DataRoot.EnsureRoot());
    }

    [Fact]
    public void WithADataDirTempFilesAndChildrenUseItsTmpFolder()
    {
        var data = Path.Combine(root, "data"); Set("INDEXNODE_DATA_DIR", data);
        var t = DataRoot.ApplyTemp(); Assert.Equal(Path.Combine(data, "tmp"), t); Assert.True(Directory.Exists(t));
        Assert.StartsWith(t, Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        var sub = Directory.CreateTempSubdirectory("dcap-"); Assert.StartsWith(t, sub.FullName, StringComparison.OrdinalIgnoreCase); sub.Delete();
        Assert.Equal(t, Environment.GetEnvironmentVariable("TMP")); Assert.Equal(t, Environment.GetEnvironmentVariable("TEMP"));
    }

    [Fact]
    public void StartupSweepRemovesOnlyDayOldTempUnderTheRoot()
    {
        var data = Path.Combine(root, "data"); Set("INDEXNODE_DATA_DIR", data); var tmp = DataRoot.ApplyTemp()!;
        var oldDir = Path.Combine(tmp, "indexnode", "p-1"); Put(oldDir, "x.mp4", 100, Now.AddDays(-3)); Directory.SetLastWriteTimeUtc(oldDir, Now.AddDays(-3));
        var oldFile = Put(tmp, "leftover.part", 100, Now.AddDays(-2));
        var mixed = Path.Combine(tmp, "busy"); var live = Put(mixed, "live.tmp", 100, Now.AddHours(-1)); Put(mixed, "old.tmp", 100, Now.AddDays(-5)); Directory.SetLastWriteTimeUtc(mixed, Now.AddDays(-5));
        var fresh = Put(tmp, "fresh.tmp", 100, Now.AddHours(-2));
        var outside = Put(Path.Combine(root, "elsewhere"), "keep.txt", 10, Now.AddDays(-30));
        Assert.Equal(3, DataRoot.SweepTemp(null, () => Now));   // the stale job folder under the shared tmp/indexnode, the stale file, the stale file inside a busy folder
        Assert.False(Directory.Exists(oldDir)); Assert.False(File.Exists(oldFile)); Assert.True(File.Exists(live)); Assert.False(File.Exists(Path.Combine(mixed, "old.tmp"))); Assert.True(File.Exists(fresh)); Assert.True(File.Exists(outside));
    }

    [Fact]
    public void EnforceEvictsEachCacheToItsOwnCapAndNeverTouchesRequiredFiles()
    {
        var data = Path.Combine(root, "data"); Set("INDEXNODE_DATA_DIR", data); DataRoot.ApplyTemp();
        var old = Now.AddDays(-2);   // older than the 10 minutes a written file is protected, whatever the clock says
        var codes = new[] { Put(Path.Combine(data, "frame-codes", "m1"), "log-0001.bin", 600, old.AddHours(-3)), Put(Path.Combine(data, "frame-codes", "m1"), "log-0002.bin", 600, old.AddHours(-1)) };
        var frames = new[] { Put(Path.Combine(data, "frames-cache"), "a.bin", 600, old.AddHours(-3)), Put(Path.Combine(data, "frames-cache"), "b.bin", 600, old.AddHours(-1)) };
        var search = new[] { Put(Path.Combine(data, "search-cache", "v1"), "bits.bin", 600, old.AddHours(-3)), Put(Path.Combine(data, "search-cache", "v2"), "bits.bin", 600, old.AddHours(-1)) };
        var tmpF = new[] { Put(Path.Combine(data, "tmp"), "w1.dat", 600, old.AddHours(-3)), Put(Path.Combine(data, "tmp"), "w2.dat", 600, old.AddHours(-1)) };
        var model = Put(Path.Combine(data, "tools", "models"), "m.onnx", 5000, old.AddDays(-30)); var clip = Put(Path.Combine(data, "clip-metaclip2"), "t.onnx", 5000, old.AddDays(-30));
        double Gb(long bytes) => bytes / (double)(1L << 30);
        var cfg = new NodeConfig { Search = new SearchSettings { LocalCacheGb = Gb(5000) }, Disk = new DiskSettings { FrameCodesGb = Gb(5000), SearchCacheGb = Gb(5000), TempGb = Gb(5000) } };
        var line = DiskCommand.Enforce(cfg, sweepTemp: false, now: () => DateTime.UtcNow);
        Assert.Equal("", line);   // each folder is within its cap: no eviction
        Assert.All(codes.Concat(frames).Concat(search).Concat(tmpF), f => Assert.True(File.Exists(f)));
        cfg.Disk.FrameCodesGb = Gb(5000); cfg.Disk.SearchCacheGb = Gb(700); cfg.Disk.TempGb = Gb(1300); cfg.Search.LocalCacheGb = Gb(100);
        line = DiskCommand.Enforce(cfg, sweepTemp: false, now: () => DateTime.UtcNow);
        Assert.Contains("search-cache: evicted 1", line); Assert.Contains("frames-cache: evicted 2", line); Assert.DoesNotContain("frame-codes", line); Assert.DoesNotContain("tmp:", line);
        Assert.False(File.Exists(search[0])); Assert.True(File.Exists(search[1])); Assert.False(File.Exists(frames[0])); Assert.False(File.Exists(frames[1])); Assert.True(File.Exists(codes[0])); Assert.True(File.Exists(tmpF[1]));
        cfg.Disk.FrameCodesGb = Gb(700); cfg.Disk.TempGb = Gb(700);
        line = DiskCommand.Enforce(cfg, sweepTemp: false, now: () => DateTime.UtcNow);
        Assert.False(File.Exists(codes[0])); Assert.True(File.Exists(codes[1])); Assert.False(File.Exists(tmpF[0])); Assert.True(File.Exists(tmpF[1]));
        Assert.True(File.Exists(model)); Assert.True(File.Exists(clip));   // required files are exempt
    }

    [Fact]
    public void TempOverCapEvictsWholeOldEntriesOnlyAndNeverAFolderWithARecentFile()
    {
        var data = Path.Combine(root, "data"); Set("INDEXNODE_DATA_DIR", data); var tmp = DataRoot.ApplyTemp()!;
        var busy = Path.Combine(tmp, "busy"); Put(busy, "old1.dat", 500, Now.AddDays(-2)); Put(busy, "old2.dat", 500, Now.AddDays(-2)); Put(busy, "fresh.dat", 500, Now.AddMinutes(-20));
        var oldDir = Path.Combine(tmp, "olddir"); Put(oldDir, "a.dat", 500, Now.AddHours(-5)); Put(oldDir, "b.dat", 500, Now.AddHours(-3));
        Directory.SetLastWriteTimeUtc(busy, Now.AddDays(-2)); Directory.SetLastWriteTimeUtc(oldDir, Now.AddHours(-5));   // a folder's own write time counts too
        var oldFile = Put(tmp, "loose.part", 500, Now.AddHours(-4));
        var young = Put(tmp, "young.dat", 500, Now.AddMinutes(-30));
        var r = DataRoot.TrimTemp(tmp, 1700, TimeSpan.FromHours(1), () => Now);
        Assert.Equal(2, r.Entries); Assert.Equal(1500, r.Bytes);   // the oldest-written entries go whole: olddir (newest write 3 h) and loose.part (4 h): oldest first
        Assert.False(Directory.Exists(oldDir)); Assert.False(File.Exists(oldFile));
        Assert.Equal(3, Directory.GetFiles(busy).Length); Assert.True(File.Exists(young));   // a folder with one fresh file is untouched, old files in it included
        Assert.Equal(2000, r.Remaining);
        var r2 = DataRoot.TrimTemp(tmp, 100, TimeSpan.FromHours(1), () => Now);   // still over the cap: nothing else is old enough
        Assert.Equal(0, r2.Entries); Assert.Equal(2000, r2.Remaining); Assert.Equal(3, Directory.GetFiles(busy).Length);
        var cfg = new NodeConfig { Disk = new DiskSettings { FrameCodesGb = 0, SearchCacheGb = 0, TempGb = 100.0 / (1L << 30) } };
        Assert.Contains("tmp over cap: ", DiskCommand.Enforce(cfg, sweepTemp: false, now: () => Now));
    }

    [Fact]
    public async Task DiskCommandPrintsSizesCapsAndFreeSpaceAndWritesNothing()
    {
        var data = Path.Combine(root, "data"); Set("INDEXNODE_DATA_DIR", data);
        Put(Path.Combine(data, "frames-cache"), "a.bin", 3000, Now); Put(Path.Combine(data, "tools"), "ffmpeg.exe", 7000, Now); Directory.CreateDirectory(data); File.WriteAllText(Path.Combine(data, "config.json"), "{}");
        string Snapshot() => string.Join("|", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order().Select(p => p + ":" + (File.Exists(p) ? new FileInfo(p).Length : -1)));
        var before = Snapshot(); var oldOut = Console.Out; var sw = new StringWriter(); Console.SetOut(sw);
        try { Assert.Equal(0, await DiskCommand.RunAsync(Args.Parse(["disk"]))); Assert.Equal(0, await DiskCommand.RunAsync(Args.Parse(["disk", "--json"]))); } finally { Console.SetOut(oldOut); }
        var o = sw.ToString();
        Assert.Contains("frames-cache", o); Assert.Contains("frame-codes", o); Assert.Contains("search-cache", o); Assert.Contains("tools", o); Assert.Contains("tmp", o); Assert.Contains(data, o);
        Assert.Contains("\"capBytes\"", o); Assert.Contains("\"driveFreeBytes\"", o);
        Assert.Equal(before, Snapshot());   // read only: no folder was created, nothing deleted
        var rows = DiskCommand.Rows(new NodeConfig());
        Assert.Equal(20L << 30, rows.Single(r => r.Name == "frames-cache").CapBytes); Assert.Equal(20L << 30, rows.Single(r => r.Name == "frame-codes").CapBytes); Assert.Equal(2L << 30, rows.Single(r => r.Name == "search-cache").CapBytes);
        Assert.Null(rows.Single(r => r.Name == "tools").CapBytes); Assert.Equal(7000, rows.Single(r => r.Name == "tools").Bytes); Assert.Equal(3000, rows.Single(r => r.Name == "frames-cache").Bytes);
        Assert.Equal(2, rows.Single(r => r.Name == "other").Bytes);
    }
}
