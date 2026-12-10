using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.176: within one group step a fresh upload is read once, whatever the number of search calls.</summary>
public class FreshMemoTests
{
    [Fact]
    public async Task Memo_serves_later_chunks_without_reads()
    {
        var memo = new PreCheckSearch.FreshMemo();
        var up = new SearchUpload("a", "", "", 0, 0, 0, 0, 1, 0, "en", false, null, "index/search/frames/a.bin", 0);
        memo.Uploads["a"] = new PreCheckSearch.FreshUpload(up, [(new float[CentersFile.Dim], new float[] { 1f })]);
        memo.Uploads["gone"] = null;
        memo.Retained = [];
        var store = new FakeStore();
        var idx = new SearchData { Version = 1, Mean = new float[CentersFile.Dim], Bits = [], RefUpload = [], RefCenter = [], Uploads = [] };
        var q = new float[CentersFile.Dim]; q[0] = 1;
        var best = new FrameBest?[1];
        var used = await PreCheckSearch.MergeFreshAsync(store, new Paths("index/"), idx, ["a", "gone"], [q], best, 1, CancellationToken.None, memo);
        Assert.Single(used);
        Assert.Equal("a", used[0].Id);
        Assert.Empty(store.Ops);   // no store call of any kind
    }

}
