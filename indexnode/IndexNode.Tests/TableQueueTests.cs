using System.Net;
using System.Text.Json.Nodes;
using Xunit;
namespace IndexNode.Tests;

/// <summary>The dh-table queue routes from the node side (fake HTTP): request shapes, parsing, the key header, redaction.</summary>
public class TableQueueTests
{
    const string Key = "k-queue-secret-456";
    sealed class Fake(Func<HttpRequestMessage, string, (HttpStatusCode, string)> on) : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body, string? Key)> Seen = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            var body = q.Content == null ? "" : await q.Content.ReadAsStringAsync(ct);
            Seen.Add((q.Method.Method, q.RequestUri!.PathAndQuery, body, q.Headers.TryGetValues("x-table-key", out var v) ? v.First() : null));
            var (c, text) = on(q, body); return new HttpResponseMessage(c) { Content = new StringContent(text) };
        }
    }
    static TableQueue Q(Fake f) => new(new HttpClient(f), "https://dh-table.example.workers.dev/", Key);

    [Fact]
    public async Task Claim_sends_node_n_ttl_source_ids_and_parses_items()
    {
        var f = new Fake((_, _) => (HttpStatusCode.OK, """{"items":[{"source":"s1","id":"a","props":{"resNode":"n1","url":"u"},"maxHeight":480},{"source":"s1","id":"b","props":{}}],"n":2}"""));
        var got = await Q(f).ClaimAsync("n1", 500, TimeSpan.FromSeconds(60), "s1", ["a", "b", "c"], "r9", default);
        Assert.Equal(["a", "b"], got.Select(g => g.Id)); Assert.Equal(480, got[0].MaxHeight); Assert.Null(got[1].MaxHeight); Assert.Equal("u", (string?)got[0].Props["url"]);
        var s = f.Seen.Single(); Assert.Equal("POST", s.Method); Assert.Equal("/claim", s.Path); Assert.Equal(Key, s.Key);
        var b = JsonNode.Parse(s.Body)!; Assert.Equal("n1", (string?)b["node"]); Assert.Equal(100, (int?)b["n"]); Assert.Equal(60, (int?)b["ttl"]); Assert.Equal("s1", (string?)b["source"]); Assert.Equal("r9", (string?)b["round"]); Assert.Equal(3, b["ids"]!.AsArray().Count);
    }

    [Fact]
    public async Task Complete_and_release_shapes()
    {
        var f = new Fake((q, _) => q.RequestUri!.AbsolutePath == "/complete" ? (HttpStatusCode.OK, """{"items":[{"source":"s","id":"a","result":"ok"},{"source":"s","id":"b","result":"lost"}]}""") : (HttpStatusCode.OK, """{"released":3}"""));
        var t = Q(f);
        var c = await t.CompleteAsync("n1", [("s", "a", "done", "u1"), ("s", "b", "failed", null)], default);
        Assert.Equal([true, false], c.Select(x => x.Ok));
        var cb = JsonNode.Parse(f.Seen[0].Body)!; Assert.Equal("u1", (string?)cb["items"]![0]!["uploadId"]); Assert.Null(cb["items"]![1]!["uploadId"]);
        Assert.Equal(3, await t.ReleaseAsync("n1", null, default)); Assert.True((bool?)JsonNode.Parse(f.Seen[1].Body)!["all"]);
        Assert.Equal(3, await t.ReleaseAsync("n1", [(null, "a"), ("s", "b")], default));
        var ib = JsonNode.Parse(f.Seen[2].Body)!["items"]!.AsArray(); Assert.Null(ib[0]!["source"]); Assert.Equal("s", (string?)ib[1]!["source"]);
        Assert.Equal(9, await t.ReleaseAsync("n1", Enumerable.Range(0, 250).Select(i => ((string?)null, "x" + i)).ToList(), default));   // 250 ids = 3 requests of at most 100
        Assert.Equal(6, f.Seen.Count);
    }

    [Fact]
    public async Task Status_and_list_are_gets_with_escaped_query()
    {
        var f = new Fake((_, _) => (HttpStatusCode.OK, """{"items":[],"next":null}"""));
        var t = Q(f); await t.StatusAsync("s 1", default); await t.ListAsync("s 1", "reserved", "n/1", "a b", null, 50, default);
        Assert.Equal("/status?source=s%201", f.Seen[0].Path); Assert.Equal("GET", f.Seen[0].Method);
        Assert.Equal("/list?limit=50&source=s%201&state=reserved&node=n%2F1&after=a%20b", f.Seen[1].Path);
    }

    [Fact]
    public async Task Errors_name_the_route_and_never_show_the_key_and_need_a_key()
    {
        var f = new Fake((_, _) => (HttpStatusCode.BadRequest, "bad x-table-key=" + Key + " " + Key));
        var ex = await Assert.ThrowsAsync<StorageException>(() => Q(f).ClaimAsync("n", 1, TimeSpan.FromSeconds(5), null, null, null, default));
        Assert.Contains("/claim", ex.Message); Assert.DoesNotContain(Key, ex.Message);
        Assert.Throws<InvalidOperationException>(() => new TableQueue(new HttpClient(), "https://x.example", ""));
        Assert.Null(new NodeConfig().OpenQueue(new HttpClient()));
        Assert.NotNull(new NodeConfig { TableUrl = "https://x.example", TableKey = "k" }.OpenQueue(new HttpClient()));
    }

    [Fact]
    public void Release_list_reads_ids_or_claim_output_objects()
    {
        var items = QueueCommand.ReleaseItems("""["a",{"id":"b","source":"s"},{"id":"c"}]""");
        Assert.Equal([(null, "a"), ("s", "b"), (null, "c")], items);
    }

    [Theory]
    [InlineData("/claim")] [InlineData("/complete")] [InlineData("/release")]
    public async Task Post_routes_retry_5xx_with_2_4_backoff_then_succeed(string route)
    {
        var waits = new List<TimeSpan>(); var old = TableQueue.Backoff; TableQueue.Backoff = (d, _) => { waits.Add(d); return Task.CompletedTask; };
        try
        {
            int n = 0;
            var f = new Fake((q, _) => ++n < 3 ? (HttpStatusCode.InternalServerError, "boom") : (HttpStatusCode.OK, route == "/release" ? """{"released":1}""" : """{"items":[]}"""));
            var qq = Q(f);
            if (route == "/claim") await qq.ClaimAsync("n1", 5, TimeSpan.FromSeconds(60), null, null, null, default);
            else if (route == "/complete") await qq.CompleteAsync("n1", [], default);
            else await qq.ReleaseAsync("n1", null, default);
            Assert.Equal(3, f.Seen.Count); Assert.All(f.Seen, s => Assert.Equal(route, s.Path));
            Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], waits);
        }
        finally { TableQueue.Backoff = old; }
    }

    [Fact]
    public async Task Post_gives_up_after_three_retries_with_the_existing_error()
    {
        var waits = new List<TimeSpan>(); var old = TableQueue.Backoff; TableQueue.Backoff = (d, _) => { waits.Add(d); return Task.CompletedTask; };
        try
        {
            var f = new Fake((_, _) => (HttpStatusCode.InternalServerError, "boom"));
            var ex = await Assert.ThrowsAsync<StorageException>(() => Q(f).ClaimAsync("n1", 5, TimeSpan.FromSeconds(60), null, null, null, default));
            Assert.Contains("/claim", ex.Message); Assert.Equal(4, f.Seen.Count);
            Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)], waits);
        }
        finally { TableQueue.Backoff = old; }
    }
}
