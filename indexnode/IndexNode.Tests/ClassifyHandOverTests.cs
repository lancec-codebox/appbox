using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.105: the classify batch handed over on one work-queue line fits the 16 KB line limit (2026-11-29: 400 uploads made a 67,865-byte line and every pass of the download service failed).</summary>
public class ClassifyHandOverTests
{
    static (string Id, QEntry Entry) U(int i, string title) => ($"u{i:D10}", new QEntry { Stage = "download", State = Tags.Unclassified, Job = new JobDescriptor { Stage = "download", JobId = $"u{i:D10}", Title = title, Duration = 5400, ChannelName = "短剧频道短剧频道短剧频道" } });

    [Fact]
    public void A_batch_of_long_chinese_titles_stops_under_the_byte_cap_keeps_the_order_and_fits_a_queue_line()
    {
        var title = string.Concat(Enumerable.Repeat("霸道总裁的替身新娘重生归来复仇之路", 12));   // 204 characters, 3 bytes each
        var all = Enumerable.Range(0, 400).Select(i => U(i, title)).ToList();
        var got = ClassifyJobs.HandOver(all, DownloadService.ClassifyBatch);
        Assert.InRange(got.Count, 10, 399); Assert.Equal(all.Take(got.Count).Select(x => x.Id), got.Select(e => e.Id));
        Assert.All(got, e => Assert.True(e.Title!.Length <= 160));
        var job = new JobDescriptor { Stage = "classify", JobId = ClassifyJobs.Subject, Entries = got };
        var line = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(QLine.Add(ClassifyJobs.Subject, "classify", job, "2026-11-29T10:00:00Z", 1000, "2026-11-29T10:00:00Z", null));
        Assert.True(line.Length < JobQueue.MaxLineBytes, $"{line.Length} bytes");
        // short titles: the count cap applies, and one upload always goes even if alone it is large
        Assert.Equal(DownloadService.ClassifyBatch, ClassifyJobs.HandOver(Enumerable.Range(0, 600).Select(i => U(i, "a")).ToList(), DownloadService.ClassifyBatch, 1_000_000).Count);
        Assert.Single(ClassifyJobs.HandOver([U(0, title), U(1, title)], 10, 100));
    }
}
