using System.Text;
using System.Text.Json.Nodes;
using IndexNode.Hosting;
using IndexNode.Hosting.Medusa;
using IndexNode.Plugin;
using IndexNode.Tests;

namespace IndexNode.Android.Tests;

/// <summary>An ITools that plays yt-dlp, ffprobe and ffmpeg in a local folder: the plugin only sees ITools.</summary>
public sealed class FakeTools : ITools
{
    public readonly List<string> Urls = new();
    public readonly string Root = Directory.CreateTempSubdirectory("fakewp").FullName;
    public Task<IToolWorkspace> CreateWorkspaceAsync(string name, CancellationToken ct)
    {
        var d = Path.Combine(Root, name + "-" + Guid.NewGuid().ToString("N")[..4]); Directory.CreateDirectory(d);
        return Task.FromResult<IToolWorkspace>(new LocalWorkspace(name, d));
    }
    public readonly List<string[]> Listings = new();
    /// <summary>What a flat listing prints (one tab-separated line per video, RefreshStage.ListPrint).</summary>
    public string ListingOutput = "";
    public Task<ProcResult> RunYtDlpAsync(IEnumerable<string> args, CancellationToken ct, Action<string>? onStdout = null) { Listings.Add(args.ToArray()); return Task.FromResult(new ProcResult(0, ListingOutput, "")); }
    public Task<ProcResult> RunAsync(IToolWorkspace ws, string tool, IReadOnlyList<string> args, CancellationToken ct, Action<string>? onStdout = null)
    {
        var d = ((LocalWorkspace)ws).Dir;
        if (tool != "yt-dlp") return Task.FromResult(new ProcResult(0, "12.5\n", ""));
        var url = args.Last(a => a.StartsWith("http")); Urls.Add(url);
        var o = args[args.ToList().IndexOf("-o") + 1];
        if (args.Contains("--skip-download")) return Task.FromResult(new ProcResult(0, "", ""));
        File.WriteAllText(Path.Combine(d, o.Replace("%(ext)s", "mp4")), "VIDEO");
        File.WriteAllText(Path.Combine(d, o.Replace("%(ext)s", "jpg")), "JPG");
        File.WriteAllText(Path.Combine(d, o.Replace("%(ext)s", "info.json")), """{"id":"x","description":"desc","height":480,"duration":12.5,"format_id":"18","vcodec":"avc1","acodec":"aac","comments":[]}""");
        onStdout?.Invoke("[download]  50.0% of 1MiB");
        return Task.FromResult(new ProcResult(0, "", ""));
    }
}

public class PluginTests
{
    [Fact]
    public async Task Smoke_test_passes_without_a_network()
    {
        Assert.Equal("ok", await new NodePlugin().SmokeAsync(new FakeHost()));
    }

    [Fact]
    public async Task The_check_server_operations_are_gone_and_say_so()
    {
        var h = new FakeHost(new FakeTools());
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => new NodePlugin().RunAsync(h, """{"op":"clipSearch","q":"x"}""", default));
        Assert.Contains("check server", e.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => new NodePlugin().RunAsync(h, """{"op":"nope"}""", default));
        Assert.Empty(h.HttpCalls);
    }

    [Fact]
    public async Task A_node_run_without_the_table_key_says_what_to_set()
    {
        var h = new FakeHost(new FakeTools());
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => new NodePlugin().RunAsync(h, """{"maxJobs":1}""", default));
        Assert.Contains("table key", e.Message);
        Assert.Empty(h.HttpCalls);
    }
}
