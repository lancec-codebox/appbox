using System.Net;
using System.Text.Json.Nodes;
using Xunit;
namespace IndexNode.Tests;

/// <summary>The dh-table Worker backend of the media table (INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY): the same REST client over a fake HTTP server, with the x-table-key header instead of a SAS.</summary>
public class WorkerTableTests
{
    const string Key = "k-worker-secret-123";
    sealed class Spy(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<(string Method, string Url, string? Key, bool HasSas)> Seen = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            Seen.Add((q.Method.Method, q.RequestUri!.ToString(), q.Headers.TryGetValues("x-table-key", out var v) ? v.First() : null, q.RequestUri.Query.Contains("sig=")));
            return base.SendAsync(q, ct);
        }
    }
    static (RestMediaTable T, FakeMediaTable Fake, Spy S) Make(string url = "https://dh-table.example.workers.dev")
    {
        var fake = new FakeMediaTable(); var spy = new Spy(new FakeTableHttp(fake));
        return (RestMediaTable.Worker(new HttpClient(spy), url, Key, new StoreMeter()), fake, spy);
    }

    [Fact]
    public async Task Worker_calls_carry_the_key_header_and_no_sas_and_hit_the_media_path()
    {
        var (t, _, spy) = Make("https://dh-table.example.workers.dev/");
        Assert.True(t.IsWorker);
        await t.InsertOrMergeAsync("member-s", "v1", new JsonObject { ["a"] = "x", ["n"] = 7 }, default);
        await t.MergeAsync("member-s", "v1", new JsonObject { ["b"] = true }, default);
        var row = await t.GetAsync("member-s", "v1", ["a"], default);
        Assert.Equal("x", row!.Str("a")); Assert.Null(row.Props["n"]);
        var q = await t.QueryAsync("PartitionKey eq 'member-s'", null, default);
        Assert.Single(q);
        Assert.All(spy.Seen, s => { Assert.Equal(Key, s.Key); Assert.False(s.HasSas); Assert.Contains("/media", s.Url); Assert.StartsWith("https://dh-table.example.workers.dev/media", s.Url); });
    }

    [Fact]
    public async Task Worker_conditional_write_is_a_compare_and_swap_412_is_false()
    {
        var (t, _, _) = Make();
        await t.InsertOrMergeAsync("member-s", "v1", new JsonObject { ["a"] = "x" }, default);
        var row = (await t.GetAsync("member-s", "v1", null, default))!;
        Assert.True(await t.MergeIfAsync("member-s", "v1", new JsonObject { ["resNode"] = "n1" }, Reservations.ETagOf(row), default));
        Assert.False(await t.MergeIfAsync("member-s", "v1", new JsonObject { ["resNode"] = "n2" }, Reservations.ETagOf(row), default));   // stale etag: 412 -> false
        Assert.False(await t.MergeIfAsync("member-s", "gone", new JsonObject { ["resNode"] = "n2" }, "W/\"x\"", default));   // missing row -> false
        Assert.Equal("n1", (await t.GetAsync("member-s", "v1", null, default))!.Str("resNode"));
    }

    [Fact]
    public async Task Worker_reservations_claim_and_release_through_the_same_code()
    {
        var (t, _, _) = Make();
        await t.InsertOrMergeAsync("member-s", "a", new JsonObject { ["i"] = 1 }, default); await t.InsertOrMergeAsync("member-s", "b", new JsonObject { ["i"] = 2 }, default);
        var now = DateTimeOffset.UtcNow;
        var got = await Reservations.ClaimAsync(t, ["a", "b"], 1, "node1", TimeSpan.FromMinutes(5), () => now, "r1", default);
        Assert.Single(got); Assert.Equal("a", got[0].Id);
        Assert.Equal(1, await Reservations.ReleaseAsync(t, "node1", null, default));
    }

    [Fact]
    public void Worker_needs_a_key_and_an_https_url_and_fails_loudly_at_start()
    {
        using var http = new HttpClient();
        var e1 = Assert.Throws<InvalidOperationException>(() => RestMediaTable.Worker(http, "https://x.example", "", null));
        Assert.Contains("INDEXNODE_TABLE_KEY", e1.Message);
        var e2 = Assert.Throws<InvalidOperationException>(() => RestMediaTable.Worker(http, "http://x.example", "k", null));
        Assert.Contains("INDEXNODE_TABLE_URL", e2.Message);
        var cfg = new NodeConfig { TableUrl = "https://x.example", TableKey = null };
        Assert.True(cfg.HasTable);
        Assert.Throws<InvalidOperationException>(() => cfg.OpenTable(http));
        Assert.False(new NodeConfig().HasTable);
        Assert.False(new NodeConfig { MediaTableSas = "https://a.table.core.windows.net/media?sv=1&sig=x" }.OpenTable(http).IsWorker);
        Assert.True(new NodeConfig { TableUrl = "https://x.example", TableKey = "k", MediaTableSas = "https://a.table.core.windows.net/media?sig=x" }.OpenTable(http).IsWorker);   // both set: the Worker wins
    }

    [Fact]
    public async Task Worker_key_is_redacted_from_errors()
    {
        var h = new Fail(HttpStatusCode.BadRequest, "bad request for x-table-key " + Key);
        var t = RestMediaTable.Worker(new HttpClient(h), "https://x.example", Key, new StoreMeter());
        var ex = await Assert.ThrowsAsync<StorageException>(() => t.QueryAsync("x eq 1", null, default));
        Assert.DoesNotContain(Key, ex.Message); Assert.Contains("REDACTED", ex.Message);
    }
    sealed class Fail(HttpStatusCode c, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(c) { Content = new StringContent(body) });
    }
}
