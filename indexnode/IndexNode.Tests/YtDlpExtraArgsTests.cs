using Xunit;
namespace IndexNode.Tests;

[Collection("stage-run")]
public class YtDlpExtraArgsTests
{
    [Fact]
    public void Split_keeps_quoted_values_whole()
    {
        Assert.Equal(["--extractor-args", "youtubepot-bgutilhttp:base_url=http://127.0.0.1:4416", "--x", "a b"], Tools.SplitArgs("--extractor-args \"youtubepot-bgutilhttp:base_url=http://127.0.0.1:4416\"  --x 'a b'"));
        Assert.Empty(Tools.SplitArgs(null)); Assert.Empty(Tools.SplitArgs("   "));
    }

    [Fact]
    public void Extra_args_go_after_the_js_runtime_and_before_the_call_so_the_url_stays_last()
        => Assert.Equal(["--js-runtimes", "node", "--extractor-args", "k=v", "--simulate", "URL"], Tools.ExtraArgs("--extractor-args k=v", "node", ["--simulate", "URL"]));

    [Fact]
    public async Task Every_yt_dlp_call_gets_the_env_args_listing_and_download_alike()
    {
        var old = Environment.GetEnvironmentVariable(Tools.ExtraArgsEnv); Environment.SetEnvironmentVariable(Tools.ExtraArgsEnv, "--extractor-args \"youtubepot-bgutilhttp:base_url=http://127.0.0.1:4416\"");
        try
        {
            var seen = new List<IReadOnlyList<string>>();
            var tools = new Tools(new HttpClient()) { YtDlpOverride = (a, _, _) => { seen.Add(a); return Task.FromResult(new ProcResult(0, "", "")); } };
            await tools.RunYtDlpAsync(new List<string> { "--flat-playlist", "https://www.youtube.com/@c" }, default);
            var ws = await tools.CreateWorkspaceAsync("xa", default);
            await tools.RunAsync(ws, "yt-dlp", ["--write-comments", "https://www.youtube.com/watch?v=abc"], default);
            Assert.Equal(2, seen.Count);
            Assert.All(seen, a => { Assert.Contains("youtubepot-bgutilhttp:base_url=http://127.0.0.1:4416", a); Assert.StartsWith("http", a[^1]); });
        }
        finally { Environment.SetEnvironmentVariable(Tools.ExtraArgsEnv, old); }
    }
}
