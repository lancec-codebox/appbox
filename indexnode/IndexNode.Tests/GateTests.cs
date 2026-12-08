using Xunit;

namespace IndexNode.Tests;

/// <summary>The input gate before describe (REPORT-1 finding 3 and the owner's OCR sanity pass), on folders shaped like the REPORT-1 dramas.</summary>
public class GateTests
{
    static string Folder(string title, double duration, string? en, string zh)
    {
        var d = Directory.CreateTempSubdirectory("gate").FullName;
        File.WriteAllText(Path.Combine(d, "manifest.json"), $$"""{"v":1,"upload":"t","youtube":{"title":{{System.Text.Json.JsonSerializer.Serialize(title)}}},"durationSeconds":{{duration}}}""");
        File.WriteAllText(Path.Combine(d, "text.zh.txt"), zh);
        if (en != null) File.WriteAllText(Path.Combine(d, "subs.en-ocr.txt"), en);
        return d;
    }

    static string Lines(int n, double every, Func<int, string> text) => string.Join("\n", Enumerable.Range(0, n).Select(i => { int t = (int)(i * every); return $"[{t / 3600}:{t / 60 % 60:D2}:{t % 60:D2}] {text(i)}"; }));
    static string GoodZh(int n, double every) => Lines(n, every, i => $"你到底想怎么样，第{i}次了");
    static string GoodEn(int n, double every) => Lines(n, every, i => $"What do you want from me, this is time {i}");

    [Fact]
    public void A_whole_drama_with_readable_text_passes()
    {
        var r = Gate.Check(Folder("[ENG SUB] 重生之我在豪门当保姆 全集", 3000, GoodEn(300, 9.9), GoodZh(300, 9.9)));
        Assert.True(r.Pass, string.Join("; ", r.Reasons));
    }

    [Fact]
    public void Watermark_OCR_english_is_junk_and_the_chinese_text_is_read_instead()   // 6tOonZfTyGU: [0:00:11] DRAHASHOP
    {
        var junk = Lines(200, 15, i => new[] { "DRAHASHOP", "PRAOP", "BAHASHOP", "D", "AMD", "SH", "OP" }[i % 7]);
        var r = Gate.Check(Folder("[ENG SUB] 我的女总裁", 3000, junk, GoodZh(300, 9.9)));
        Assert.True(r.Pass, string.Join("; ", r.Reasons));
        Assert.Contains(r.Notes, n => n.Contains("subs.en-ocr.txt") && n.Contains("Chinese text is read instead"));
        Assert.True(Gate.EnglishJunk(junk.Split('\n').Select(l => l[10..]).ToList()) > 0.9);
        Assert.True(Gate.EnglishJunk(GoodEn(50, 5).Split('\n').Select(l => l[10..]).ToList()) < 0.1);
    }

    [Fact]
    public void Junk_in_every_track_is_skipped()
    {
        var junk = Lines(200, 15, i => "DRAHASHOP");
        var r = Gate.Check(Folder("[ENG SUB] 我的女总裁", 3000, junk, Lines(10, 300, i => "DRAMA")));
        Assert.False(r.Pass);
        Assert.Contains(r.Reasons, x => x.StartsWith("junk text"));
    }

    [Fact]
    public void A_stated_duration_the_lines_run_past_is_wrong()   // Fkqbe7ljiAk: 297 s stated, lines to 0:49:21
    {
        var r = Gate.Check(Folder("[ENG SUB] 職場鬥爭", 297, GoodEn(300, 9.87), GoodZh(300, 9.87)));
        Assert.False(r.Pass);
        Assert.Contains(r.Reasons, x => x.StartsWith("wrong duration: 297 s stated"));
    }

    [Fact]
    public void A_clip_under_ten_minutes_is_skipped()   // LXN2U7ocOJU, 14 s
    {
        var r = Gate.Check(Folder("一句调戏惹怒了她", 14, null, GoodZh(5, 2.5)));
        Assert.False(r.Pass);
        Assert.Contains(r.Reasons, x => x.StartsWith("clip: 14 s"));
    }

    [Theory]
    [InlineData("ENG SUB | Song of Phoenix | EP53 | Love Across the Divide #Ma Ke")]   // hYMg5tp8FIg
    [InlineData("The Mysterious World | EP04")]   // UfH6n7JoJ0M
    [InlineData("凤凰之歌 第12集")]
    public void A_tv_series_episode_is_skipped(string title)
    {
        var r = Gate.Check(Folder(title, 2700, GoodEn(270, 9.9), GoodZh(270, 9.9)));
        Assert.False(r.Pass);
        Assert.Contains(r.Reasons, x => x.StartsWith("TV-series episode"));
    }

    [Theory]
    [InlineData("【抢先看】总裁的替身新娘")]   // eLV0rdiw3xE
    [InlineData("Boss's Secret Bride Part 1")]
    public void A_partial_upload_by_its_title_is_skipped(string title)
    {
        var r = Gate.Check(Folder(title, 2700, GoodEn(270, 9.9), GoodZh(270, 9.9)));
        Assert.False(r.Pass);
        Assert.Contains(r.Reasons, x => x.StartsWith("partial upload"));
    }

    [Fact]
    public void Text_that_stops_early_is_a_partial_upload()
    {
        var r = Gate.Check(Folder("总裁的替身新娘", 5000, GoodEn(200, 9.9), GoodZh(200, 9.9)));
        Assert.Contains(r.Reasons, x => x.StartsWith("partial upload: the text stops"));
    }

    [Fact]
    public void A_whole_series_title_with_episode_numbers_is_not_an_episode()
    {
        var r = Gate.Check(Folder("重生千金 全集 1-80集 EP1-80", 5000, GoodEn(500, 9.9), GoodZh(500, 9.9)));
        Assert.DoesNotContain(r.Reasons, x => x.StartsWith("TV-series episode"));
    }
}
