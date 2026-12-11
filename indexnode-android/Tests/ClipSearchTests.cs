using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IndexNode.Hosting;
using IndexNode.Plugin;

namespace IndexNode.Android.Tests;

/// <summary>Plugin 0.1.9 "clipSearch": the request it builds, where it sends it, the token header, error mapping and the wake wait; and the page's use of it.</summary>
public class ClipSearchTests
{
    static HostResponse Json(int status, string body) => new() { Status = status, ContentType = "application/json", Body = Encoding.UTF8.GetBytes(body) };
    const string Answer = """{"q":"x","k":30,"mode":"codes","dramas":3600,"hits":[{"upload":"abcdefghijk","t":61.5,"timestamp":"1:01","score":0.31,"frame":"/v1/clip/frame?upload=abcdefghijk&chunk=c0&off=1&len=2"}]}""";

    static FakeHost Host(string? url = "https://check.example.com/", string? token = "tok-secret-123")
    {
        var h = new FakeHost(); h.Settings["checkUrl"] = url; h.Settings["checkToken"] = token; return h;
    }
    static Task<string> Op(FakeHost h, string args) => new NodePlugin().RunAsync(h, args, CancellationToken.None);

    [Fact]
    public async Task It_posts_the_query_as_codes_with_the_bearer_token_and_returns_the_answer()
    {
        var h = Host(); h.Http = (m, u) => Json(200, Answer);
        var r = JsonNode.Parse(await Op(h, """{"op":"clipSearch","q":"  a woman in a red dress ","k":20,"perDrama":2}"""))!;
        var c = Assert.Single(h.HttpCalls);
        Assert.Equal("POST", c.Method);
        Assert.Equal("https://check.example.com/v1/clip/search", c.Url);
        Assert.Equal("Bearer tok-secret-123", c.Headers!["Authorization"]);
        Assert.Equal("application/json", c.Headers["Content-Type"]);
        var body = JsonNode.Parse(c.Body)!;
        Assert.Equal("a woman in a red dress", (string?)body["q"]); Assert.Equal(20, (int)body["k"]!); Assert.Equal(2, (int)body["perDrama"]!); Assert.Equal("codes", (string?)body["mode"]);
        Assert.Equal(3600, (int)r["dramas"]!); Assert.Equal("abcdefghijk", (string?)r["hits"]![0]!["upload"]); Assert.Equal(NodePlugin.Version, (string?)r["version"]);
        Assert.DoesNotContain("tok-secret-123", r.ToJsonString());
    }

    [Fact]
    public void Defaults_and_limits()
    {
        var b = ClipSearch.Body(new JsonObject { ["q"] = new string('x', 500), ["k"] = 9999 });
        Assert.Equal(300, ((string)b["q"]!).Length); Assert.Equal(100, (int)b["k"]!); Assert.Equal(1, (int)b["perDrama"]!);
        Assert.Equal(30, (int)ClipSearch.Body(new JsonObject { ["q"] = "x" })["k"]!);
        Assert.Throws<ArgumentException>(() => ClipSearch.Body(new JsonObject { ["q"] = "   " }));
    }

    [Fact]
    public async Task Without_a_check_server_in_the_setup_it_uses_the_stores_service_file()
    {
        var h = Host(url: null, token: null);
        h.Store = (m, pq) => pq == "/index/service.json" ? Json(200, """{"url":"https://moved.example.com/","token":"store-tok-456"}""") : new HostResponse { Status = 404 };
        h.Http = (m, u) => Json(200, Answer);
        await Op(h, """{"op":"clipSearch","q":"office"}""");
        var c = Assert.Single(h.HttpCalls);
        Assert.Equal("https://moved.example.com/v1/clip/search", c.Url); Assert.Equal("Bearer store-tok-456", c.Headers!["Authorization"]);
    }

    [Fact]
    public async Task No_service_at_all_says_to_scan_a_setup_QR()
    {
        var h = Host(url: null, token: null); h.Store = (m, pq) => new HostResponse { Status = 404 };
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"clipSearch","q":"x"}"""));
        Assert.Contains("setup QR", e.Message); Assert.Empty(h.HttpCalls);
    }

    [Theory]
    [InlineData(401, "{\"error\":\"unauthorized\"}", "refused this phone's token")]
    [InlineData(400, "{\"error\":\"mode must be codes\"}", "mode must be codes")]
    [InlineData(404, "", "IndexNode 0.13.186")]
    [InlineData(500, "", "HTTP 500")]
    public async Task Errors_map_like_the_other_service_calls(int status, string body, string says)
    {
        var h = Host(); h.Http = (m, u) => Json(status, body);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Op(h, """{"op":"clipSearch","q":"x"}"""));
        Assert.Contains(says, e.Message); Assert.Single(h.HttpCalls);
    }

    [Fact]
    public async Task A_sleeping_service_is_waited_for_then_given_up_on()
    {
        var waits = new List<TimeSpan>(); var old = ClipSearch.Delay;
        ClipSearch.Delay = (t, c) => { waits.Add(t); return Task.CompletedTask; };
        try
        {
            var h = Host(); int n = 0; h.Http = (m, u) => ++n < 3 ? Json(503, """{"error":"warming","retryAfterSeconds":2}""") : Json(200, Answer);
            await Op(h, """{"op":"clipSearch","q":"x"}""");
            Assert.Equal(3, h.HttpCalls.Count); Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], waits);

            var h2 = Host(); h2.Http = (m, u) => Json(503, "");
            var e = await Assert.ThrowsAsync<HttpRequestException>(() => Op(h2, """{"op":"clipSearch","q":"x"}"""));
            Assert.Contains("did not answer in 150 s", e.Message); Assert.Equal(31, h2.HttpCalls.Count);
        }
        finally { ClipSearch.Delay = old; }
    }

    static string Page()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "Host", "Assets", "web", "index.html"))) d = d.Parent;
        return File.ReadAllText(Path.Combine(d!.FullName, "Host", "Assets", "web", "index.html"));
    }

    [Fact]
    public async Task Page_smoke_every_plugin_op_the_page_calls_is_one_the_plugin_knows_and_text_search_is_gated_on_this_plugin()
    {
        var html = Page();
        var ops = Regex.Matches(html, @"call\('plugin',\{op:'([A-Za-z]+)'").Select(m => m.Groups[1].Value).Distinct().ToArray();
        Assert.Contains("clipSearch", ops);
        foreach (var op in ops)
        {   // an unknown op throws "unknown plugin operation"; a known one gets past dispatch (here: to its own argument or setup check)
            var h = new FakeHost(); h.Store = (m, pq) => new HostResponse { Status = 404 };
            var e = await Record.ExceptionAsync(() => NodePlugin.OpAsync(h, op, new JsonObject(), CancellationToken.None));
            Assert.False(e?.Message.Contains("unknown plugin operation") ?? false, op + ": " + e?.Message);
        }
        Assert.Contains($"srVer(S.pluginVersion,'{NodePlugin.Version}')", html);
        Assert.Contains("id=\"txq\"", html); Assert.Contains("Text search needs plugin", html);
        var tx = html[html.IndexOf("async function txSearch", StringComparison.Ordinal)..html.IndexOf("$('txform').onsubmit", StringComparison.Ordinal)];
        Assert.DoesNotContain("checkToken", tx); Assert.DoesNotContain("Authorization", tx);   // the page never handles the service token
    }
}
