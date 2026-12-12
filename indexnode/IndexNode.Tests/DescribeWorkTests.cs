using System.Text.Json.Nodes;
using Xunit;
namespace IndexNode.Tests;

/// <summary>2026-12-12: the describe work folder: a finished drama keeps its summary files only, a held one everything, a failed one a day; the folder as a whole has a cap (disk.work-gb) that never takes a held or in-flight folder.</summary>
public class DescribeWorkTests : IDisposable
{
    readonly string work = Path.Combine(Path.GetTempPath(), "dwork-" + Guid.NewGuid().ToString("N")[..8]);
    public DescribeWorkTests() => Directory.CreateDirectory(work);
    public void Dispose() { try { Directory.Delete(work, true); } catch { } }
    static readonly DateTime Now = new(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc);

    /// <summary>A drama folder as the stage leaves it: src/ and entry/ bulk, run/ with the summary files and bulk, all written at <paramref name="at"/>.</summary>
    string Drama(string id, string? state, DateTime at, int bulk = 1000)
    {
        var d = Path.Combine(work, id);
        void W(string rel, string text) { var p = Path.Combine(d, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); File.SetLastWriteTimeUtc(p, at); }
        void B(string rel) { var p = Path.Combine(d, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, new byte[bulk]); File.SetLastWriteTimeUtc(p, at); }
        B("src/frames/0001.mjpeg"); B("src/comments.zip"); B("entry/cover.jpg"); B("run/claims.windowed.json"); B("run/roster.fixed.json"); B("run/window-01.txt");
        W("src/manifest.json", "{}"); W("run/calls.jsonl", "{}\n"); W("run/problems.json", "{}"); W("run/repairs.json", "{}"); W("run/gate.json", "{}");
        if (state != null) W("run/result.json", new JsonObject { ["state"] = state }.ToJsonString());
        foreach (var x in Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories).Where(Directory.Exists)) Directory.SetLastWriteTimeUtc(x, at);
        Directory.SetLastWriteTimeUtc(d, at);
        return d;
    }
    static string[] Files(string d) => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(d, p).Replace('\\', '/')).Order().ToArray();

    [Fact]
    public void SlimKeepsOnlyTheSummaryFiles()
    {
        var d = Drama("u1", "written", Now.AddDays(-1));
        var freed = DescribeWork.Slim(d);
        Assert.Equal(6000, freed);
        Assert.Equal(["run/calls.jsonl", "run/gate.json", "run/problems.json", "run/repairs.json", "run/result.json", "src/manifest.json"], Files(d));
        Assert.False(Directory.Exists(Path.Combine(d, "entry")));   // folders left empty go too
        Assert.Equal(0, DescribeWork.Slim(Path.Combine(work, "nope")));
    }

    [Fact]
    public void SweepSlimsFinishedAndAgedFailedNeverHeldOrInFlight()
    {
        var fin = Drama("fin", "written", Now.AddHours(-3)); var gated = Drama("gated", "gated", Now.AddHours(-3));
        var held = Drama("held", "held", Now.AddDays(-3)); var failedNew = Drama("failnew", "failed", Now.AddHours(-5)); var failedOld = Drama("failold", "failed", Now.AddDays(-2));
        var flight = Drama("flight", "written", Now.AddMinutes(-20)); var none = Drama("noresult", null, Now.AddDays(-3));
        var r = DescribeWork.Sweep(work, 0, null, () => Now);
        Assert.Equal(3, r.Slimmed);   // fin, gated, failold
        Assert.Equal(6, Files(fin).Length); Assert.Equal(6, Files(gated).Length); Assert.Equal(6, Files(failedOld).Length);
        Assert.Equal(12, Files(held).Length); Assert.Equal(12, Files(failedNew).Length); Assert.Equal(12, Files(flight).Length); Assert.Equal(11, Files(none).Length);   // held: the whole folder, fix-up resumes from it
        var r2 = DescribeWork.Sweep(work, 0, id => id == "fin", () => Now);   // an id the stage holds in memory is skipped as well
        Assert.Equal(0, r2.Slimmed);
    }

    [Fact]
    public void OverTheCapFinishedFoldersGoOldestFirstAndHeldOnesNever()
    {
        var a = Drama("a", "written", Now.AddDays(-5)); var b = Drama("b", "written", Now.AddDays(-4)); var c = Drama("c", "written", Now.AddDays(-3));
        var held = Drama("held", "held", Now.AddDays(-9), 5000); var flight = Drama("flight", "written", Now.AddMinutes(-5), 5000);
        var before = DataRoot.Size(work);
        var r = DescribeWork.Sweep(work, 1, null, () => Now);   // a 1 byte cap: every finished folder goes, nothing else can
        Assert.Equal(3, r.Deleted); Assert.False(Directory.Exists(a)); Assert.False(Directory.Exists(b)); Assert.False(Directory.Exists(c));
        Assert.Equal(12, Files(held).Length); Assert.Equal(12, Files(flight).Length);
        Assert.Equal(DataRoot.Size(work), r.Remaining); Assert.True(r.Remaining > 1); Assert.True(DataRoot.Size(work) < before);
        // a cap that allows two summary folders keeps the newest ones
        var x = Drama("x", "written", Now.AddDays(-5)); var y = Drama("y", "written", Now.AddDays(-4)); var z = Drama("z", "written", Now.AddDays(-3));
        var fin = DataRoot.Size(Path.Combine(work, "x")); DescribeWork.Slim(x); DescribeWork.Slim(y); DescribeWork.Slim(z);
        long keep = DataRoot.Size(work) - DataRoot.Size(x);   // the cap sits just under the total: only the oldest goes
        var r2 = DescribeWork.Sweep(work, DataRoot.Size(work) - 1, null, () => Now);
        Assert.Equal(1, r2.Deleted); Assert.False(Directory.Exists(x)); Assert.True(Directory.Exists(y)); Assert.True(Directory.Exists(z));
    }

    [Fact]
    public void WorkCapIsInTheConfigAndTheDiskCommand()
    {
        Assert.Equal(20, new DiskSettings().WorkGb); Assert.Equal(20L << 30, DiskSettings.Bytes(new DiskSettings().WorkGb));
        Assert.Equal(0, DiskSettings.Bytes(0));
    }
}
