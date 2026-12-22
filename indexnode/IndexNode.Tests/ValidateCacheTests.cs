using System.Text;
using System.Text.Json.Nodes;
using Xunit;
namespace IndexNode.Tests;

/// <summary>The validator's zip cache: emptied after every entry, capped, rooted at TEMP/TMP; --resume appends; identity links follow people/head.json.</summary>
public class ValidateCacheTests
{
    static readonly Paths P = new("index-test/");
    static string Tmp() => Path.Combine(Path.GetTempPath(), "vc-" + Guid.NewGuid().ToString("N")[..8]);
    sealed class Mem : IBlobSource
    {
        public Dictionary<string, byte[]> Files = new(); public List<string> Gets = [];
        public Task<byte[]?> GetAsync(string key, CancellationToken ct) { Gets.Add(key); return Task.FromResult(Files.TryGetValue(key, out var b) ? b : null); }
        public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(Files.ContainsKey(key));
        public Task<List<string>> ListAsync(string prefix, CancellationToken ct) => Task.FromResult(Files.Keys.Where(k => k.StartsWith(prefix)).ToList());
    }

    [Fact]
    public async Task The_cache_dir_is_empty_after_each_of_N_entries_and_something_was_downloaded()
    {
        var dir = Tmp();
        try
        {
            var fs = new FakeStore(); var put = new StageZipStore(fs, Path.Combine(dir, "put"));
            var ups = Enumerable.Range(0, 6).Select(i => "u" + i).ToList();
            foreach (var u in ups)
            {
                await put.PutAsync(P.Video(u, "cast/clusters.json"), Encoding.UTF8.GetBytes("{\"clusters\":[{\"id\":0,\"n\":9},{\"id\":1,\"n\":3}]}"), null, null, false, default);
                await put.PutAsync(P.Video(u, "cast/pad.bin"), new byte[40_000], null, null, false, default);
                await put.CommitStageAsync(u, "cast", "n", false, false, default);
            }
            var cache = Path.Combine(dir, "zips"); var m = new StoreMeter();
            var zs = new StageZipStore(FakeBlobHttp.Rest(fs, m, out _), cache) { WholeZipLimit = 1L << 30 };
            var env = new LiveEnv(new Mem(), null, null, zs, P, null, cache, 5L << 30) { StorePerSecond = 1000 };
            long peak = 0;
            foreach (var u in ups)
            {
                Assert.Equal(9, (await env.AppearancesAsync(u, default))![0]);
                peak = Math.Max(peak, ValidateCache.Size(cache));
                env.ReleaseUpload(u);
                Assert.Equal(0, ValidateCache.Size(cache));   // zips and .part files
            }
            Assert.True(peak > 0, "a zip was downloaded, so the test would see a leak");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void The_cap_fails_loudly()
    {
        var dir = Tmp(); Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "x.zip"), new byte[3000]);
            ValidateCache.Check(dir, 10_000);
            var e = Assert.Throws<CacheCapExceededException>(() => ValidateCache.Check(dir, 2000));
            Assert.Contains("--cache-max-gb", e.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void The_cache_root_follows_TEMP_then_TMP_and_never_a_fixed_folder()
    {
        var oT = Environment.GetEnvironmentVariable("TEMP"); var oM = Environment.GetEnvironmentVariable("TMP");
        try
        {
            Environment.SetEnvironmentVariable("TEMP", Path.Combine("x", "t")); Environment.SetEnvironmentVariable("TMP", Path.Combine("x", "m"));
            Assert.Equal(Path.Combine("x", "t", "indexnode"), ValidateCache.Root());
            Environment.SetEnvironmentVariable("TEMP", null);
            Assert.Equal(Path.Combine("x", "m", "indexnode"), ValidateCache.Root());
            Assert.Equal(Path.GetFullPath("elsewhere"), ValidateCache.Root("elsewhere"));
            Assert.StartsWith("zips-", Path.GetFileName(ValidateCache.Dir("r")));
        }
        finally { Environment.SetEnvironmentVariable("TEMP", oT); Environment.SetEnvironmentVariable("TMP", oM); }
    }

    [Fact]
    public async Task Identity_links_follow_people_head_json_and_fall_back_loudly_to_the_old_folder()
    {
        var r2 = new Mem();
        r2.Files["people/head.json"] = Encoding.UTF8.GetBytes("{\"version\":\"people-p70\"}");
        r2.Files["people-p70/links/a.json"] = Encoding.UTF8.GetBytes("{\"0\":\"P1\"}");
        r2.Files["people/links/a.json"] = Encoding.UTF8.GetBytes("{\"0\":\"OLD\"}");
        r2.Files["people/links/b.json"] = Encoding.UTF8.GetBytes("{\"0\":\"OLDB\"}");
        var env = new LiveEnv(r2, null, null, null, P);
        Assert.Equal("P1", (string?)(await env.LinksAsync("a", default))!["0"]);
        Assert.Equal("OLDB", (string?)(await env.LinksAsync("b", default))!["0"]);   // not in p70: the old file, counted
        Assert.Equal("people-p70/links/", env.LinksBase); Assert.Equal(1, env.LinksFromHead); Assert.Equal(1, env.LinksFromOld);
        Assert.Equal(1, r2.Gets.Count(g => g == "people/head.json"));   // the head is read once
        var none = new Mem(); none.Files["people/links/a.json"] = Encoding.UTF8.GetBytes("{\"0\":\"OLD\"}");
        var env2 = new LiveEnv(none, null, null, null, P);
        Assert.Equal("OLD", (string?)(await env2.LinksAsync("a", default))!["0"]); Assert.Null(env2.LinksBase); Assert.Equal(1, env2.LinksFromOld);
    }

    [Fact]
    public void A_superseded_error_row_is_dropped_from_the_report_and_rows_are_only_appended()
    {
        var f = Path.Combine(Tmp() + ".tsv");
        try
        {
            File.WriteAllText(f, "dramaId\tcheck\tstatus\treason\nA\t1-schema\tok\t\nB\terror\tfail\tHttpRequestException: x\nC\terror\tfail\ty\n");
            File.AppendAllText(f, "B\t1-schema\tok\t\n");   // what --resume appends for B
            var all = EntriesValidateCommand.ReadReport(f);
            Assert.DoesNotContain(all, r => r.DramaId == "B" && r.Check == "error");
            Assert.Contains(all, r => r.DramaId == "C" && r.Check == "error");   // still failing: kept
            Assert.StartsWith("dramaId\tcheck", File.ReadAllLines(f)[0]); Assert.Equal(5, File.ReadAllLines(f).Length);
        }
        finally { try { File.Delete(f); } catch { } }
    }
}
