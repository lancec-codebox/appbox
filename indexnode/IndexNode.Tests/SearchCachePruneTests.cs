using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.102: the local search index cache keeps one version (every version used to stay and filled the search service's disk in about a day, 2026-11-28).</summary>
public class SearchCachePruneTests
{
    [Fact]
    public void Only_the_loaded_version_stays_and_other_folders_are_left_alone()
    {
        var root = Path.Combine(Path.GetTempPath(), "scp-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            foreach (var d in new[] { "index/search/v346", "index/search/v347", "index/search/v348", "index/search/frames", "index/search/vx", "index/other/v1" })
            { Directory.CreateDirectory(Path.Combine(root, d)); File.WriteAllText(Path.Combine(root, d, "bits.bin"), "x"); }
            Assert.Equal(2, SearchIndexCache.PruneOthers(root, "index/search/v348/"));
            Assert.Equal(["frames", "v348", "vx"], Directory.GetDirectories(Path.Combine(root, "index/search")).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray());
            Assert.True(File.Exists(Path.Combine(root, "index/other/v1/bits.bin")));
            Assert.Equal(0, SearchIndexCache.PruneOthers(root, "index/search/v348/")); Assert.Equal(0, SearchIndexCache.PruneOthers(Path.Combine(root, "none"), "index/search/v1/"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
