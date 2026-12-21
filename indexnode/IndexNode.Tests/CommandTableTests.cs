using System.Net;
using System.Text.Json.Nodes;
using Xunit;
namespace IndexNode.Tests;

/// <summary>2026-12-20: with INDEXNODE_TABLE_URL set (D1 is the only writer), repair-faces, repair-pictures and source-classify open the dh-table Worker through NodeConfig.OpenCommandTable, never the Azure table, even when a table SAS is also configured.</summary>
public class CommandTableTests
{
    sealed class Spy(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public readonly List<(string Host, string? Key)> Seen = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            Seen.Add((q.RequestUri!.Host, q.Headers.TryGetValues("x-table-key", out var v) ? v.First() : null));
            return base.SendAsync(q, ct);
        }
    }

    [Fact]
    public async Task With_a_table_url_the_command_table_is_the_worker_not_the_azure_table()
    {
        var fake = new FakeMediaTable(); var spy = new Spy(new FakeTableHttp(fake));
        var cfg = new NodeConfig { TableUrl = "https://dh-table.example.workers.dev", TableKey = "k-cmd-secret-1", MediaTableSas = "https://azure.table.core.windows.net/media?sv=2020&sig=x" };
        Assert.True(cfg.HasTable);
        var t = cfg.OpenCommandTable(new HttpClient(spy));
        await t.InsertOrMergeAsync("upload", "u1", new JsonObject { ["a"] = "x" }, default);
        Assert.Equal("x", (await t.GetAsync("upload", "u1", ["a"], default))!.Str("a"));
        Assert.NotEmpty(spy.Seen);
        Assert.All(spy.Seen, s => { Assert.Equal("dh-table.example.workers.dev", s.Host); Assert.Equal("k-cmd-secret-1", s.Key); });
    }

    [Fact]
    public async Task A_dry_run_table_through_the_worker_reads_and_refuses_writes()
    {
        var fake = new FakeMediaTable(); var spy = new Spy(new FakeTableHttp(fake));
        var cfg = new NodeConfig { TableUrl = "https://dh-table.example.workers.dev", TableKey = "k-cmd-secret-1" };
        var t = cfg.OpenCommandTable(new HttpClient(spy), dry: true);
        Assert.IsType<ReadOnlyMediaTable>(t);
        Assert.Null(await t.GetAsync("upload", "none", null, default));
        Assert.All(spy.Seen, s => Assert.Equal("dh-table.example.workers.dev", s.Host));
    }

    [Fact]
    public void Without_a_table_url_the_azure_table_is_still_used()
    {
        var cfg = new NodeConfig { MediaTableSas = "https://azure.table.core.windows.net/media?sv=2020&sig=x" };
        Assert.False(cfg.OpenCommandTable(new HttpClient(), false) is null);
        Assert.False(((RestMediaTable)cfg.OpenCommandTable(new HttpClient())).IsWorker);
    }
}
