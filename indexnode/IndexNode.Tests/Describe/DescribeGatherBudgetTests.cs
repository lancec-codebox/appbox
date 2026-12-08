using System.Text;

namespace IndexNode.Tests;

/// <summary>0.13.170: the describe gather opens only its listed stage zips (never sscd / thumbs / centers) and stays well under the step's op budget (target: whole step under 40 of the 80 limit).</summary>
public class DescribeGatherBudgetTests
{
    const string Vid = "vgath1";
    static readonly Paths P = new("index/");
    static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
    static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];
    const string Vtt = "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\n你好\n\n00:00:04.000 --> 00:00:06.000\n再见\n";
    static string G(string n) => Path.Combine(AppContext.BaseDirectory, "Describe", "golden", n);

    [Fact]
    public async Task Gather_OpensOnlyAllowedZips_AndStaysUnderBudget()
    {
        var root = Directory.CreateTempSubdirectory("gbud").FullName;
        try
        {
            var files = new Dictionary<string, byte[]>
            {
                ["info.json"] = B("""{"id":"vgath1","title":"Reborn Bride","description":"A bride returns."}"""),
                ["thumb.jpg"] = Jpg, ["downloaded.json"] = B("""{"durationSeconds":600}"""),
                ["ocr/subs.zh.vtt"] = B(Vtt), ["asr/large.zh.vtt"] = B(Vtt),
                ["cast/clusters.json"] = B("""{"clusters":[{"id":3,"main":true,"screenSeconds":42,"first":5,"masked":false}]}"""),
                ["cast/credits.json"] = B("""{"lines":[{"text":"主演：张三"}]}"""), ["cast/sheet_3.jpg"] = Jpg,
                ["comments/c1.json"] = B("""{"comments":[]}"""),
                ["sscd/index.json"] = B("{}"), ["thumbs/t0001.jpg"] = Jpg, ["centers/centers.json"] = B("{}"),
            };
            var fs = new FakeStore(); var build = StageZipStore.Wrap(fs, Path.Combine(root, "build-cache"));
            foreach (var (n, b) in files) await build.PutAsync(P.Video(Vid, n), b, null, null, false, default);
            await VideoJsonSeed.PutAsync(build, P, Vid, 600);
            foreach (var st in new[] { "download", "ocrsubs", "transcribe", "cast", "comments", "sscd", "thumbs", "centers" })
                await StageZipStore.Stage(build)!.CommitStageAsync(Vid, st, "n1", false, false, default);
            fs.Ops.Clear(); while (fs.Seen.TryDequeue(out _)) { }

            var r = await DescribeGather.RunAsync(fs, P, Vid, Path.Combine(root, "w"), DescribeRules.Load(G("rules.json")), default);

            var allowed = DescribeGather.Zips.Select(z => P.Video(Vid, z)).Append(P.Video(Vid, "video.json")).ToHashSet();
            var bad = fs.Seen.Where(n => n.Contains("/videos/" + Vid + "/") && !n.EndsWith("/") && !allowed.Contains(n)).Distinct().ToList();
            Assert.True(bad.Count == 0, "opened outside the allowed list: " + string.Join(", ", bad));
            Assert.DoesNotContain(fs.Seen, n => n.Contains("sscd.zip") || n.Contains("thumbs.zip") || n.Contains("centers.zip"));
            var total = fs.Ops.Values.Sum();
            Assert.True(total < 40, $"gather made {total} store ops: " + string.Join(", ", fs.Ops.Select(k => k.Key + "=" + k.Value)));
            Assert.Equal(0, fs.Ops.GetValueOrDefault("put"));
        }
        finally { Directory.Delete(root, true); }
    }
}
