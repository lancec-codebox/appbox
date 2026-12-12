using System.Net;
using Xunit;
namespace IndexNode.Tests;

/// <summary>2026-12-12: after a reboot the active markers of killed runs are lapsed (expired, unlocked); every lane picks the same few candidates and races for them. The create-only put (409 BlobAlreadyExists) and the lease (409 LeaseAlreadyPresent) lose that race by design: they stay ops but are not breaker failures. Lanes start at different places in the candidate list.</summary>
public class ClaimRaceTests
{
    static readonly Paths P = new("index/");
    sealed class Clock { public DateTimeOffset T = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero); public DateTimeOffset Now() => T; }

    /// <summary>The Azure answers FakeBlobHttp does not model: a create-only put of a blob that exists is 409 BlobAlreadyExists; Lease Acquire is 201 with the id, or 409 LeaseAlreadyPresent.</summary>
    sealed class Azure(FakeStore fs, FakeBlobHttp inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            var u = q.RequestUri!; var qs = System.Web.HttpUtility.ParseQueryString(u.Query);
            var name = Uri.UnescapeDataString(u.AbsolutePath.TrimStart('/')); name = name.Contains('/') ? name[(name.IndexOf('/') + 1)..] : "";
            if (q.Method == HttpMethod.Put && qs["comp"] == "lease" && q.Headers.TryGetValues("x-ms-lease-action", out var act) && act.First() == "acquire")
            {
                inner.Log.Enqueue("PUT " + name + "?lease");
                var lease = await fs.AcquireLeaseAsync(name, 60, ct);
                if (lease == null) return Err(HttpStatusCode.Conflict, "LeaseAlreadyPresent");
                var ok = new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([]) }; ok.Headers.TryAddWithoutValidation("x-ms-lease-id", lease); return ok;
            }
            var r = await base.SendAsync(q, ct);
            if (q.Method == HttpMethod.Put && qs["comp"] == null && r.StatusCode == HttpStatusCode.Conflict && !r.Headers.Contains("x-ms-error-code")) r.Headers.TryAddWithoutValidation("x-ms-error-code", "BlobAlreadyExists");
            return r;
        }
        static HttpResponseMessage Err(HttpStatusCode c, string code) { var r = new HttpResponseMessage(c) { Content = new ByteArrayContent([]) }; r.Headers.TryAddWithoutValidation("x-ms-error-code", code); return r; }
    }

    static StoreMeter Meter(int maxFailures) => new() { Limits = new StorageLimits { MaxPerMin = 1000000, WarnPerMin = 1000000, MaxPerStep = 1000000, MaxFailuresPerMin = maxFailures } };
    static RestStore Rest(FakeStore fs, StoreMeter m)
    {
        var inner = new FakeBlobHttp(fs);
        return new RestStore(new HttpClient(new Azure(fs, inner)), "https://acct.blob.core.windows.net/c?sv=1&sig=x") { Meter = m, Counters = new Traffic(), Ops = new OpCounter(), RetryDelay = _ => TimeSpan.Zero, Negative = new NegativeCache(), GhostBlobFor = name => new Plain(fs, name) };
    }
    sealed class Plain(FakeStore fs, string name) : IGhostBlob
    {
        public string Name => name;
        public async Task<GhostState?> ReadAsync(CancellationToken ct) { var p = await fs.HeadAsync(name, ct); return p == null ? null : new GhostState(p.Size, p.ETag ?? "\"0\"", new Dictionary<string, string>(), p.Metadata); }
        public Task<long?> SnapshotLengthAsync(string snapshot, CancellationToken ct) => Task.FromResult<long?>(null);
        public Task CommitGhostAsync(GhostState state, CancellationToken ct) => Task.CompletedTask;
    }
    static string[]? Pick(QSubject s) => s.Entries.Values.Any(e => e.State == "pending") ? s.Entries.Values.Where(e => e.State == "pending").Select(e => e.Stage).ToArray() : null;

    [Fact]
    public async Task ManyLanesRacingForALapsedMarkerTripNothingAndExactlyOneWins()
    {
        var c = new Clock(); var fs = new FakeStore { Clock = c.Now };
        var seed = new JobQueue(fs, P, "seed", c.Now); await seed.LoadAsync(default);
        await seed.AppendLinesAsync([QLine.Add("v1", "process", new JobDescriptor { Stage = "process", JobId = "v1", AddedAt = "2026-12-12T08:00:00Z" }, "2026-12-12T08:00:00Z")], default);
        await fs.PutAsync(P.Active("v1"), "{\"subject\":\"v1\",\"node\":\"killed\"}"u8.ToArray(), null, null, true, default);   // a killed run's marker: there, unlocked
        const int lanes = 20;
        var m = Meter(maxFailures: 100000);   // loading the queues makes its own probes (404s): not what is measured
        var rest = Rest(fs, m);
        var qs = new List<JobQueue>(); for (int i = 0; i < lanes; i++) { var q = new JobQueue(rest, P, "lane" + i, c.Now); await q.LoadAsync(default); qs.Add(q); }
        m.Reset(); m.Limits = new StorageLimits { MaxPerMin = 1000000, WarnPerMin = 1000000, MaxPerStep = 1000000, MaxFailuresPerMin = 5 };   // the real limit is 100 a minute; 5 would trip on the first handful of lost races if they counted
        var gate = new TaskCompletionSource(); var tasks = qs.Select(async q => { await gate.Task; return await q.TryClaimAsync("v1", Pick, default); }).ToList();
        gate.SetResult(); var got = (await Task.WhenAll(tasks)).Where(h => h != null).ToList();
        Assert.Single(got);
        Assert.False(m.Tripped); Assert.Equal(0, m.TotalFailed);
        var rows = m.Table();
        Assert.Equal(lanes, rows.Where(r => r.Op == "put?BlobAlreadyExists").Sum(r => r.Count));   // every lane lost the create-only put ... still counted as ops, not as failures
        Assert.Equal(lanes - 1, rows.Where(r => r.Op == "lease?LeaseAlreadyPresent").Sum(r => r.Count));   // ... and all but the winner the lease
        Assert.DoesNotContain(rows, r => r.Op.Contains('!'));
    }

    [Fact]
    public void OnlyThoseTwoAnswersInsideAClaimAreExpected()
    {
        var m = Meter(maxFailures: 1000);
        m.Failed("s", "put[BlobAlreadyExists]", "n", 409); m.Failed("s", "lease[LeaseAlreadyPresent]", "n", 409);
        Assert.Equal(2, m.TotalFailed);   // outside a claim they are failures as before
        m.Reset();
        using (StoreMeter.ExpectClaimRace())
        {
            m.Failed("s", "put[BlobAlreadyExists]", "n", 409); m.Failed("s", "lease[LeaseAlreadyPresent]", "n", 409);
            Assert.Equal(0, m.TotalFailed);
            m.Failed("s", "append[BlobIsSealed]", "n", 409); m.Failed("s", "append", "n", 412); m.Failed("s", "get", "n", 404); m.Failed("s", "put", "n", 409);
            Assert.Equal(4, m.TotalFailed);   // any other 409, a 412 or a 404 stays a failure
        }
        m.Failed("s", "put[BlobAlreadyExists]", "n", 409);
        Assert.Equal(5, m.TotalFailed);   // the scope ended
    }

    [Fact]
    public void LanesStartAtDifferentPlacesAndStillTryEveryCandidate()
    {
        var list = Enumerable.Range(0, 30).ToList();
        var firsts = Enumerable.Range(0, 20).Select(l => NodeEngine.StartAt(list, l)[0]).ToList();
        Assert.Equal(8, firsts.Distinct().Count());   // eight different first picks across the lanes, wrapping after that
        Assert.Equal(0, NodeEngine.StartAt(list, 0)[0]); Assert.Equal(3, NodeEngine.StartAt(list, 3)[0]); Assert.Equal(0, NodeEngine.StartAt(list, 8)[0]);
        for (int l = 0; l < 20; l++) Assert.Equal(list, NodeEngine.StartAt(list, l).Order().ToList());   // all of them, none twice
        Assert.Equal([1, 2, 0], NodeEngine.StartAt(new List<int> { 0, 1, 2 }, 1)); Assert.Equal([5], NodeEngine.StartAt(new List<int> { 5 }, 7));
        Assert.Empty(NodeEngine.StartAt(new List<int>(), 3));
    }
}
