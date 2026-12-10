using System.Text;
using Xunit;

namespace IndexNode.Tests;

public class IndexStatsTests
{
    [Fact]
    public void The_search_head_carries_builtAt_and_uploads_and_still_parses()
    {
        var at = DateTimeOffset.Parse("2026-12-10T05:00:00Z");
        var h = SearchData.HeadYaml(536, "index/search/v536/", at, 10400);
        Assert.Equal(536, SearchData.ParseHead(h));
        Assert.Equal(at, SearchData.ParseBuiltAt(Encoding.UTF8.GetString(h)));
        Assert.Contains("uploads: 10400\n", Encoding.UTF8.GetString(h));
        Assert.Equal("version: 7\npath: p/\n", Encoding.UTF8.GetString(SearchData.HeadYaml(7, "p/")));   // an old-style head is unchanged
    }
}
