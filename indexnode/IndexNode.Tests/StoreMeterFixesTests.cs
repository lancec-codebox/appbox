using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.212: expected misses, attribution, step halt, pause on overflow, aggregate reads, retries and the registry counters.</summary>
[Collection("path-env")]
public class StoreMeterFixesTests
{
    const string Sas = "https://acct.blob.core.windows.net/media?sv=2021-12-02&sp=racwdlfti&sig=SIG";
    static readonly Paths P = new("index-test/");
    sealed class Clock { public DateTimeOffset T = new(2026, 12, 16, 4, 40, 0, TimeSpan.Zero); public DateTimeOffset Now() => T; }
    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public readonly List<string> Seen = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { lock (Seen) Seen.Add(r.Method + " " + r.RequestUri!.AbsolutePath); return Task.FromResult(respond(r)); }
    }
    static (RestStore, StoreMeter) Rest(Handler h) { var m = new StoreMeter { Limits = new StorageLimits { MaxFailuresPerMin = 100000, MaxPerMin = 1000000 } }; return (new RestStore(new HttpClient(h), Sas) { RetryDelay = _ => TimeSpan.Zero, Meter = m, Negative = new NegativeCache() }, m); }
    static StoreMeter Big(Func<DateTimeOffset>? c = null) => new(c) { Limits = new StorageLimits { MaxPerMin = 1000000, WarnPerMin = 1000000, MaxPerStep = 1000000, MaxFailuresPerMin = 1000000 } };

    [Fact]
    public async Task Expected_misses_of_a_sample_like_step_are_question_rows_and_no_failures()
    {
        var m = Big(); var s = new MeteredStore(new FakeStore(), m);
        await s.GetAsync("a/vectors.json", default); await s.HeadAsync("a/none", default); await s.GetAsync("a/other.json", default);
        await s.PutIfMatchAsync("a/p", [1], "\"stale\"", default);   // a lost optimistic write
        Assert.Equal(0, m.TotalFailed);
        var q = m.Table().Where(r => r.Op.Contains('?')).ToList();
        Assert.InRange(q.Count, 3, 4);
        Assert.Contains(q, r => r.Op == "get?404"); Assert.Contains(q, r => r.Op == "head?404");
        Assert.Contains("?", m.TableText());
    }

    [Fact]
    public async Task Raced_answers_have_their_own_breaker_and_a_required_404_stays_a_failure()
    {
        var c = new Clock(); var m = new StoreMeter(c.Now) { Limits = new StorageLimits { MaxPerMin = 1000000, WarnPerMin = 1000000, MaxRacedPerMin = 20, MaxFailuresPerMin = 5 } };
        using (StoreMeter.ExpectPresent()) { var s0 = m.Before("get", "need", "site-r"); m.Failed(s0, "get", "need", 404); }
        Assert.Equal(1, m.TotalFailed);
        Assert.Throws<StorageBudgetExceeded>(() => { for (int i = 0; i < 100; i++) { var s1 = m.Before("put", "n" + i, "site-412"); m.Failed(s1, "put", "n" + i, 412); } });
        Assert.True(m.RateTripped); Assert.True(m.TotalRaced >= 20); Assert.Equal(1, m.TotalFailed);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_block_put_is_attributed_to_its_caller_not_to_the_storage_plumbing()
    {
        var (s, m) = Rest(new Handler(_ => new(HttpStatusCode.Created)));
        await s.PutBlockAsync("x/blob", "AAAA", [1, 2, 3], default);
        var site = m.Table().Single(r => r.Op == "put").Site;
        Assert.Contains(nameof(A_block_put_is_attributed_to_its_caller_not_to_the_storage_plumbing), site); Assert.DoesNotContain("PutFileCoreAsync", site);
    }

    [Fact]
    public async Task A_second_overflow_during_a_halt_does_not_extend_it()
    {
        var c = new Clock(); var m = new StoreMeter(c.Now) { Limits = new StorageLimits { MaxPerStep = 40, MaxPerMin = 1000000, WarnPerMin = 1000000, Cooldown = TimeSpan.FromMinutes(5) } };
        var s = new MeteredStore(new FakeStore(), m);
        async Task Overflow(string p) { using (m.BeginStep(0, "[sample#1] v")) { var e = await Assert.ThrowsAsync<StorageBudgetExceeded>(async () => { for (int i = 0; i < 45; i++) await s.HeadAsync(p + i, default); }); Assert.True(e.StepOverflow); Assert.True(e.Pauses); } }
        await Overflow("a"); Assert.True(m.Tripped); Assert.False(m.RateTripped);
        Assert.Equal("sample", m.StepHalt!.Stage); Assert.Equal(40, m.StepHalt.Limit);
        c.T = c.T.AddMinutes(3); await Overflow("b"); Assert.True(m.Tripped);
        c.T = c.T.AddMinutes(3);   // 6 min after the first overflow
        Assert.False(m.Tripped); Assert.Equal(2, m.StepOverflows); Assert.Single(m.StepHalts);
    }

    [Fact]
    public async Task An_aggregate_412_makes_no_head()
    {
        var h = new Handler(_ => new(HttpStatusCode.PreconditionFailed)); var (s, m) = Rest(h);
        var r = await s.GetRangeAsync(VideoAggregate.Name(P), 0, 10, "\"e\"", default);
        Assert.True(r.Mismatch); Assert.DoesNotContain(h.Seen, x => x.StartsWith("HEAD")); Assert.Single(h.Seen);
        Assert.Equal(0, m.TotalFailed);
    }

    static JsonObject Doc(string id, long rev) => new() { ["id"] = id, ["rev"] = rev, ["youtube"] = new JsonObject { ["title"] = "t" + id } };

    [Fact]
    public async Task Committed_equality_is_one_list_free_ranged_read_of_one_block()
    {
        var fs = new FakeStore(); VideoAggregate.ClearCache();
        for (int i = 0; i < 6; i++) Assert.True(await VideoAggregate.WriteAsync(fs, P, "vid" + i, 1, Doc("vid" + i, 1), default));
        var m = Big(); var s = new MeteredStore(fs, m);
        using (m.BeginStep(0, null)) Assert.True(await VideoAggregate.WriteAsync(s, P, "vid3", 1, Doc("vid3", 1), default));   // same rev, same content: already in
        var t = m.Table();
        Assert.Equal(1, t.Where(r => r.Op == "range").Sum(r => r.Count));
        Assert.DoesNotContain(t, r => r.Op == "head");
        var other = Doc("vid3", 1); other["youtube"]!["title"] = "changed";
        Assert.False(await VideoAggregate.WriteAsync(s, P, "vid3", 1, other, default));
    }

    [Fact]
    public async Task A_cold_read_of_three_ids_reads_ranges_only()
    {
        var fs = new FakeStore(); VideoAggregate.ClearCache();
        for (int i = 0; i < 12; i++) await VideoAggregate.WriteAsync(fs, P, "vid" + i, 1, Doc("vid" + i, 1), default);
        VideoAggregate.ClearCache(); VideoAggregate.Stats.Reset();
        var m = Big(); var s = new MeteredStore(fs, m);
        var got = await VideoAggregate.ReadManyAsync(s, P, ["vid1", "vid5", "vid9"], default);
        Assert.Equal(3, got!.Count); Assert.Equal(0, VideoAggregate.Stats.BulkReads); Assert.Equal(1, VideoAggregate.Stats.RangeReads);
        Assert.InRange(m.Table().Where(r => r.Op == "range").Sum(r => r.Count), 1, 3);
        VideoAggregate.ClearCache();
    }

    [Fact]
    public async Task A_5xx_retry_counts_once_toward_the_step_and_once_as_retried()
    {
        int n = 0; var (s, m) = Rest(new Handler(_ => ++n == 1 ? new(HttpStatusCode.ServiceUnavailable) : new(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) }));
        using (m.BeginStep(0, null)) { Assert.NotNull(await s.GetAsync("x/y", default)); Assert.Equal(1, m.StepOps); }
        Assert.Equal(1, m.Retried); Assert.Equal(1, m.Total);
    }

    [Fact]
    public async Task The_registry_put_goes_through_an_open_rate_breaker_and_carries_the_counters()
    {
        var f = new FakeStore(); var m = new StoreMeter { Limits = new StorageLimits { MaxPerMin = 5, WarnPerMin = 4 } };
        try { for (int i = 0; i < 10; i++) await new MeteredStore(f, m).HeadAsync("x", default); } catch (StorageBudgetExceeded) { }
        Assert.True(m.RateTripped);
        var ms = new MeteredStore(f, m);
        await Assert.ThrowsAsync<StorageBudgetExceeded>(() => ms.PutAsync("index-test/nodes/x.json", [1], null, null, false, default));
        using (StoreMeter.BypassBreaker()) Assert.True(await ms.PutAsync("index-test/nodes/x.json", [1], null, null, false, default));   // the registry put gets through
        m = new StoreMeter();   // the engine itself needs a normal budget to start
        var o = new EngineOptions
        {
            NodeId = "test-node", Name = "test", Stages = ["download"], Workers = 1, Threads = 8, Once = true, PollInterval = TimeSpan.FromMilliseconds(30),
            RenewInterval = TimeSpan.FromMilliseconds(40), RegistryInterval = TimeSpan.FromMilliseconds(100), ControlInterval = TimeSpan.FromMilliseconds(40),
            BotBackoff = TimeSpan.FromHours(1), TransientBackoff = _ => TimeSpan.Zero, Ops = new OpCounter(), Meter = m,
        };
        await new NodeEngine(new MeteredStore(f, m), P, o, new Dictionary<string, IStageHandler>()).RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        var info = NodeInfo.Parse((await f.GetAsync(P.Node("test-node"), default))!.Data);
        Assert.NotNull(info.Counters); Assert.NotNull(info.Counters!.BreakerTrips);
        Assert.True(info.Counters.UptimeMinutes >= 0); Assert.NotNull(info.Counters.FailedByKind);
    }
}
