using System.Net;
using System.Text;
using System.Text.Json.Nodes;
namespace IndexNode.Tests;

/// <summary>Root storage proxy (docs/storage-proxy.md): routing, ledger, attribution, budgets, token bucket, and the node side (X-Stage / X-Upload, plain loopback addresses, breaker off).</summary>
public sealed class StorageProxyTests
{
    const string BlobSas = "https://acct.blob.core.windows.net/cont?sv=2021&sig=SECRETSIG";
    const string TableSas = "https://acct.table.core.windows.net/media?sv=2021&tn=media&sig=TABLESIG";

    sealed record Seen(HttpMethod Method, Uri Url, Dictionary<string, string> Headers, byte[] Body);
    sealed class Upstream : HttpMessageHandler
    {
        public List<Seen> Requests = new(); public Func<Seen, HttpResponseMessage>? Answer; public readonly object Gate = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in q.Headers) h[x.Key] = string.Join(",", x.Value);
            byte[] body = [];
            if (q.Content != null) { foreach (var x in q.Content.Headers) h[x.Key] = string.Join(",", x.Value); body = await q.Content.ReadAsByteArrayAsync(ct); }
            var s = new Seen(q.Method, q.RequestUri!, h, body); lock (Gate) Requests.Add(s);
            return (Answer ?? (_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) }))(s);
        }
    }
    static HttpResponseMessage Ok(string body, params (string, string)[] headers) { var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)) }; foreach (var (k, v) in headers) r.Headers.TryAddWithoutValidation(k, v); return r; }

    sealed class Rig : IAsyncDisposable
    {
        public Upstream Up = new(); public StorageProxy Proxy; public HttpClient C; public List<string> Logs = new(); public ProxyOptions O;
        public Rig(Action<ProxyOptions>? tweak = null)
        {
            O = new ProxyOptions { BlobSas = BlobSas, TableSas = TableSas, Node = "n1", Round = "r1", Upstream = new HttpClient(Up), Log = s => { lock (Logs) Logs.Add(s); }, SnapshotEvery = TimeSpan.FromHours(1) };
            tweak?.Invoke(O);
            Proxy = new StorageProxy(O); Proxy.StartAsync().GetAwaiter().GetResult();
            C = new HttpClient { BaseAddress = new Uri(Proxy.Url) };
        }
        public HttpRequestMessage Q(HttpMethod m, string path, string? stage = "describe", string? upload = null) { var r = new HttpRequestMessage(m, path); if (stage != null) r.Headers.Add("X-Stage", stage); if (upload != null) r.Headers.Add("X-Upload", upload); return r; }
        public async ValueTask DisposeAsync() { C.Dispose(); await Proxy.DisposeAsync(); }
    }

    [Fact]
    public async Task Routes_blob_and_keeps_query_method_headers_and_response()
    {
        await using var rig = new Rig();
        rig.Up.Answer = s => Ok("hello", ("ETag", "\"0x1\""), ("x-ms-request-id", "rid-1"), ("x-ms-meta-a", "b"));
        var q = rig.Q(HttpMethod.Get, "/blob/index/jobs/a%20b.json?comp=metadata&snapshot=s1"); q.Headers.TryAddWithoutValidation("x-ms-range", "bytes=0-4"); q.Headers.TryAddWithoutValidation("If-None-Match", "\"zz\"");
        var r = await rig.C.SendAsync(q);
        Assert.Equal("hello", await r.Content.ReadAsStringAsync());
        Assert.Equal("\"0x1\"", r.Headers.ETag!.Tag); Assert.Equal("rid-1", r.Headers.GetValues("x-ms-request-id").Single()); Assert.Equal("b", r.Headers.GetValues("x-ms-meta-a").Single());
        var s = rig.Up.Requests.Single();
        Assert.Equal(HttpMethod.Get, s.Method);
        Assert.Equal("https://acct.blob.core.windows.net/cont/index/jobs/a%20b.json?comp=metadata&snapshot=s1&sv=2021&sig=SECRETSIG", s.Url.OriginalString);
        Assert.Equal("bytes=0-4", s.Headers["x-ms-range"]); Assert.Equal("\"zz\"", s.Headers["If-None-Match"]);
        Assert.DoesNotContain("X-Stage", s.Headers.Keys); Assert.NotEqual(rig.Proxy.Url.Replace("http://", ""), s.Headers.GetValueOrDefault("Host"));
        Assert.DoesNotContain(rig.Logs, l => l.Contains("SECRETSIG") || l.Contains("sig="));
    }

    [Fact]
    public async Task Streams_an_upload_with_its_headers_and_counts_ingress()
    {
        await using var rig = new Rig();
        rig.Up.Answer = s => new HttpResponseMessage(HttpStatusCode.Created);
        var data = new byte[3_000_000]; new Random(1).NextBytes(data);
        var q = rig.Q(HttpMethod.Put, "/blob/index/jobs/big.bin", "download", "U1"); q.Content = new ByteArrayContent(data); q.Content.Headers.ContentType = new("application/octet-stream"); q.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
        var r = await rig.C.SendAsync(q);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var s = rig.Up.Requests.Single(); Assert.Equal(data, s.Body); Assert.Equal("BlockBlob", s.Headers["x-ms-blob-type"]); Assert.Equal("application/octet-stream", s.Headers["Content-Type"]);
        var j = rig.Proxy.Snapshot(false);
        Assert.Equal(3_000_000, (long)j["bytesIn"]!); Assert.Equal(0, (long)j["bytesOut"]!);
        Assert.Equal(3_000_000, (long)j["byStage"]!["download"]!["bytesIn"]!); Assert.Equal(3_000_000, (long)j["byUpload"]!["U1"]!["bytesIn"]!);
    }

    [Fact]
    public async Task Routes_table_and_rewrites_batch_operations_to_the_account()
    {
        await using var rig = new Rig();
        rig.Up.Answer = s => Ok("{}");
        var r = await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/table/media(PartitionKey='a',RowKey='b')?$select=x"));
        Assert.Equal("https://acct.table.core.windows.net/media(PartitionKey='a',RowKey='b')?$select=x&sv=2021&tn=media&sig=TABLESIG", rig.Up.Requests[0].Url.OriginalString);
        var host = rig.Proxy.Url;
        var batch = $"--batch_1\r\nContent-Type: multipart/mixed; boundary=changeset_1\r\n\r\n--changeset_1\r\nContent-Type: application/http\r\n\r\nMERGE {host}/table/media(PartitionKey='a',RowKey='b') HTTP/1.1\r\nAccept: application/json\r\n\r\n{{}}\r\n--changeset_1--\r\n--batch_1--\r\n";
        var q = rig.Q(HttpMethod.Post, "/table/$batch"); q.Content = new StringContent(batch); q.Content.Headers.Remove("Content-Type"); q.Content.Headers.TryAddWithoutValidation("Content-Type", "multipart/mixed; boundary=batch_1");
        await rig.C.SendAsync(q);
        var body = Encoding.UTF8.GetString(rig.Up.Requests[1].Body);
        Assert.Contains("MERGE https://acct.table.core.windows.net/media(PartitionKey='a',RowKey='b')?sv=2021&tn=media&sig=TABLESIG HTTP/1.1\r\n", body);
        Assert.DoesNotContain("127.0.0.1", body); Assert.Contains("--changeset_1--", body);
        Assert.Equal(2, (long)rig.Proxy.Snapshot(false)["requests"]!["byClass"]!["table"]!);
    }

    [Theory]
    [InlineData("index/videos/abc/video.mp4", "video")]
    [InlineData("index/videos/abc/video.webm", "video")]
    [InlineData("index/videos/abc/frames.zip", "frames")]
    [InlineData("index/videos/abc/sample/s1.jpg", "samples")]
    [InlineData("index/videos/abc/info.json", "videos-small")]
    [InlineData("index/videos/abc.agg", "videos-small")]
    [InlineData("index/search/v1/frames.bin", "search")]
    [InlineData("index/actors/units.json", "actors")]
    [InlineData("index/people/p1.json", "actors")]
    [InlineData("index/jobs/control.json", "jobs")]
    [InlineData("index/jobs/rounds/r1/ledger/n.jsonl", "jobs")]
    [InlineData("index/other/x", "other")]
    [InlineData("", "other")]
    public void Class_mapping(string path, string cls) => Assert.Equal(cls, ProxyClass.OfBlob(path));

    [Fact]
    public async Task Ledger_snapshot_has_the_schema_and_is_appended_at_shutdown()
    {
        var rig = new Rig(o => o.Ledger = "index/jobs/rounds/r1/ledger/n1.jsonl");
        rig.Up.Answer = s => s.Method == HttpMethod.Get ? Ok("12345") : new HttpResponseMessage(HttpStatusCode.Created);
        await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/x.json", "claim", "U1"));
        await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/videos/U2/info.json", "describe", "U2"));
        await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/y.json", null));
        var m = rig.Q(HttpMethod.Post, "/_proxy/mark", null); m.Content = new StringContent("""{"stage":"describe","lane":"1","upload":"U2","event":"start"}"""); Assert.Equal(HttpStatusCode.NoContent, (await rig.C.SendAsync(m)).StatusCode);
        m = rig.Q(HttpMethod.Post, "/_proxy/mark", null); m.Content = new StringContent("""{"stage":"describe","lane":"1","upload":"U2","event":"end"}"""); await rig.C.SendAsync(m);
        await rig.DisposeAsync();
        var puts = rig.Up.Requests.Where(r => r.Url.AbsolutePath.EndsWith("n1.jsonl")).ToList();
        Assert.Equal("AppendBlob", puts[0].Headers["x-ms-blob-type"]); Assert.Equal("*", puts[0].Headers["If-None-Match"]);
        Assert.Contains("comp=appendblock", puts[1].Url.Query); Assert.Contains("sig=SECRETSIG", puts[1].Url.Query);
        var lines = Encoding.UTF8.GetString(puts[1].Body).TrimEnd('\n').Split('\n'); Assert.Single(lines);
        var j = JsonNode.Parse(lines[0])!;
        Assert.Equal("n1", (string)j["node"]!); Assert.Equal("r1", (string)j["round"]!); Assert.True((bool)j["final"]!); Assert.NotNull(j["at"]);
        Assert.Equal(15, (long)j["bytesOut"]!); Assert.Equal(0, (long)j["bytesIn"]!);
        Assert.Equal(3, (long)j["requests"]!["total"]!); Assert.Equal(3, (long)j["requests"]!["byVerb"]!["GET"]!); Assert.Equal(2, (long)j["requests"]!["byClass"]!["jobs"]!); Assert.Equal(1, (long)j["requests"]!["byClass"]!["videos-small"]!);
        Assert.Equal(5, (long)j["byStage"]!["claim"]!["bytesOut"]!); Assert.Equal(1, (long)j["byStage"]!["describe"]!["requests"]!); Assert.Equal(5, (long)j["byUpload"]!["U2"]!["bytesOut"]!);
        Assert.Equal(1, (long)j["unattributed"]!["requests"]!); Assert.Equal(5, (long)j["unattributed"]!["bytesOut"]!);
        Assert.Equal(300_000_000, (long)j["budget"]!["egressLimit"]!); Assert.Equal(15, (long)j["budget"]!["egressUsed"]!); Assert.Equal(0, (long)j["budget"]!["egressRefusals"]!); Assert.Equal(0, (long)j["budget"]!["tokenDelays"]!);
        var st = j["stages"]!.AsArray().Single()!; Assert.Equal("describe", (string)st["stage"]!); Assert.Equal("1", (string)st["lane"]!); Assert.Equal("U2", (string)st["upload"]!); Assert.NotNull(st["startedAt"]); Assert.NotNull(st["endedAt"]);
    }

    [Fact]
    public async Task A_ledger_that_is_not_an_append_blob_is_logged_once_and_counting_goes_on()
    {
        var rig = new Rig(o => o.Ledger = "led.jsonl");
        rig.Up.Answer = s => s.Url.Query.Contains("comp=appendblock") ? new HttpResponseMessage(HttpStatusCode.Conflict) : s.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.Conflict) : Ok("x");
        await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/a"));
        await rig.Proxy.FlushAsync(false); await rig.Proxy.FlushAsync(false); await rig.Proxy.FlushAsync(true);
        Assert.Equal(1, rig.Logs.Count(l => l.Contains("not an append blob")));
        Assert.Equal(2, rig.Up.Requests.Count(r => r.Url.AbsolutePath.EndsWith("led.jsonl")));   // the create and one append, then nothing
        Assert.Equal(1, (long)rig.Proxy.Snapshot(false)["requests"]!["total"]!);
        await rig.DisposeAsync();
    }

    [Fact]
    public async Task Unattributed_requests_are_flagged_once_per_distinct_line_and_counted()
    {
        await using var rig = new Rig();
        rig.Up.Answer = s => Ok("ab");
        for (int i = 0; i < 3; i++) await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/a.json?x=" + i, null));
        await rig.C.SendAsync(rig.Q(HttpMethod.Put, "/blob/index/jobs/a.json", null));
        await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/b.json", "claim"));
        Assert.Equal(2, rig.Logs.Count(l => l.Contains("UNATTRIBUTED")));
        var j = rig.Proxy.Snapshot(false); Assert.Equal(4, (long)j["unattributed"]!["requests"]!); Assert.Equal(8, (long)j["unattributed"]!["bytesOut"]!);
        Assert.Equal(1, (long)j["byStage"]!["claim"]!["requests"]!);
    }

    [Fact]
    public async Task Unattributed_log_is_capped_at_200_lines()
    {
        await using var rig = new Rig(o => o.Burst = 100000);
        for (int i = 0; i < 230; i++) await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/f" + i, null));
        Assert.Equal(200, rig.Logs.Count(l => l.Contains("UNATTRIBUTED")));
        Assert.Equal(230, (long)rig.Proxy.Snapshot(false)["unattributed"]!["requests"]!);
    }

    [Fact]
    public async Task Unattributed_reject_answers_400_and_forwards_nothing()
    {
        await using var rig = new Rig(o => o.RejectUnattributed = true);
        var r = await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/a.json", null));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode); Assert.Empty(rig.Up.Requests);
        Assert.Equal(1, (long)rig.Proxy.Snapshot(false)["unattributed"]!["requests"]!);
        var ok = await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/a.json", "claim")); Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Egress_budget_refuses_a_get_that_would_exceed_the_remainder_with_507()
    {
        await using var rig = new Rig(o => o.EgressLimit = 100);
        rig.Up.Answer = s => s.Method == HttpMethod.Get ? Ok(new string('x', 60)) : new HttpResponseMessage(HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.OK, (await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/a"))).StatusCode);
        var r = await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/jobs/b"));
        Assert.Equal((HttpStatusCode)507, r.StatusCode);
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!; Assert.Equal("egress budget", (string)body["error"]!); Assert.Equal("jobs", (string)body["class"]!); Assert.Equal("index/jobs/b", (string)body["path"]!);
        Assert.Contains(rig.Logs, l => l.Contains("egress budget refused"));
        // ingress is never limited
        var put = rig.Q(HttpMethod.Put, "/blob/index/jobs/c"); put.Content = new ByteArrayContent(new byte[500]); Assert.NotEqual((HttpStatusCode)507, (await rig.C.SendAsync(put)).StatusCode);
        var j = rig.Proxy.Snapshot(false); Assert.Equal(1, (long)j["budget"]!["egressRefusals"]!); Assert.Equal(60, (long)j["budget"]!["egressUsed"]!);
    }

    [Fact]
    public async Task Read_deny_list_refuses_gets_of_those_classes_with_403_but_not_writes()
    {
        await using var rig = new Rig();
        foreach (var p in new[] { "index/videos/a/video.mp4", "index/videos/a/frames.zip", "index/videos/a/sample/1.jpg", "index/search/v/f.bin" })
        {
            var r = await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/" + p)); Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            var b = JsonNode.Parse(await r.Content.ReadAsStringAsync())!; Assert.Equal("read denied", (string)b["error"]!); Assert.Equal(p, (string)b["path"]!);
        }
        Assert.Empty(rig.Up.Requests);
        Assert.Equal(HttpStatusCode.OK, (await rig.C.SendAsync(rig.Q(HttpMethod.Put, "/blob/index/videos/a/video.mp4"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/videos/a/info.json"))).StatusCode);
    }

    [Fact]
    public async Task Read_deny_list_is_configurable()
    {
        await using var rig = new Rig(o => o.ReadDeny = new(["actors"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/actors/a"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rig.C.SendAsync(rig.Q(HttpMethod.Get, "/blob/index/videos/a/video.mp4"))).StatusCode);
    }

    [Fact]
    public void Token_bucket_refills_with_a_fake_clock_and_delays_when_dry()
    {
        var t = DateTimeOffset.Parse("2026-12-19T00:00:00Z"); var b = new TokenBucket(60, 3, () => t);
        for (int i = 0; i < 3; i++) Assert.Equal(TimeSpan.Zero, b.Take());
        Assert.Equal(TimeSpan.FromSeconds(1), b.Take());      // dry: the next token comes in 1 s at 60/min
        Assert.Equal(TimeSpan.FromSeconds(2), b.Take());      // reserved in order
        t += TimeSpan.FromSeconds(10);                          // refills 10 tokens, capped at the burst of 3 (the two reserved are repaid first)
        Assert.Equal(TimeSpan.Zero, b.Take()); Assert.Equal(TimeSpan.Zero, b.Take()); Assert.Equal(TimeSpan.Zero, b.Take()); Assert.True(b.Take() > TimeSpan.Zero);
    }

    [Fact]
    public async Task A_dry_bucket_delays_the_request_instead_of_failing_it_and_counts_the_delay()
    {
        var clock = DateTimeOffset.Parse("2026-12-19T00:00:00Z"); var delays = new List<TimeSpan>();
        await using var rig = new Rig(o => { o.Rpm = 60; o.Burst = 2; o.Now = () => clock; o.Delay = (d, ct) => { lock (delays) delays.Add(d); clock += d; return Task.CompletedTask; }; });
        rig.Up.Answer = s => new HttpResponseMessage(HttpStatusCode.PreconditionFailed);   // a 412 costs a token too
        for (int i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.PreconditionFailed, (await rig.C.SendAsync(rig.Q(HttpMethod.Put, "/blob/index/jobs/q" + i))).StatusCode);
        Assert.Equal(4, rig.Up.Requests.Count);
        Assert.Equal(2, delays.Count); Assert.All(delays, d => Assert.Equal(TimeSpan.FromSeconds(1), d));
        Assert.Equal(2, (long)rig.Proxy.Snapshot(false)["budget"]!["tokenDelays"]!);
    }

    // ------------------------------------------------------------------ node side
    sealed class Wire : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct) { lock (Seen) Seen.Add(q); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) }); }
    }

    [Fact]
    public async Task Store_sends_x_stage_and_x_upload_from_the_ambient_step_scope()
    {
        var meter = new StoreMeter(); var w = new Wire();
        var rs = new RestStore(new HttpClient(w), "http://127.0.0.1:9/blob") { Meter = meter, Counters = new Traffic(), Ops = new OpCounter(), RetryDelay = _ => TimeSpan.Zero };
        using (meter.BeginStep(0, null, "describe", "UP9")) await rs.HeadAsync("index/videos/UP9/info.json", CancellationToken.None);
        await rs.HeadAsync("index/videos/other/info.json", CancellationToken.None);
        Assert.Equal("describe", w.Seen[0].Headers.GetValues("X-Stage").Single()); Assert.Equal("UP9", w.Seen[0].Headers.GetValues("X-Upload").Single());
        Assert.False(w.Seen[1].Headers.Contains("X-Stage"));
        // a plain loopback address: no query at all, no SAS
        Assert.Equal("http://127.0.0.1:9/blob/index/videos/UP9/info.json", w.Seen[0].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Store_list_and_put_on_a_plain_address_have_no_dangling_query_separators()
    {
        var meter = new StoreMeter(); var w = new Wire();
        var rs = new RestStore(new HttpClient(w), "http://127.0.0.1:9/blob") { Meter = meter, Counters = new Traffic(), Ops = new OpCounter(), RetryDelay = _ => TimeSpan.Zero };
        try { await rs.ListAsync("index/jobs/", false, false, CancellationToken.None); } catch { }
        Assert.Equal("http://127.0.0.1:9/blob?restype=container&comp=list&prefix=index%2Fjobs%2F", w.Seen[0].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Table_client_sends_x_stage_x_upload_and_accepts_a_plain_table_address()
    {
        var meter = new StoreMeter(); var w = new Wire();
        var t = new RestMediaTable(new HttpClient(w), "http://127.0.0.1:9/table", meter);
        using (meter.BeginStep(0, null, "check", "UP1")) { try { await t.GetAsync("p", "r", null, CancellationToken.None); } catch { } }
        var q = w.Seen[0]; Assert.Equal("http://127.0.0.1:9/table/media(PartitionKey='p',RowKey='r')", q.RequestUri!.AbsoluteUri);
        Assert.Equal("check", q.Headers.GetValues("X-Stage").Single()); Assert.Equal("UP1", q.Headers.GetValues("X-Upload").Single());
        var t2 = new RestMediaTable(new HttpClient(w), "http://127.0.0.1:9/table/other", meter);
        try { await t2.GetAsync("p", "r", null, CancellationToken.None); } catch { }
        Assert.StartsWith("http://127.0.0.1:9/table/other(", w.Seen[^1].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Node_breaker_is_off_for_a_loopback_store_and_on_for_a_remote_one()
    {
        var limits = new StorageLimits { MaxPerMinPerLane = 5, MaxFailuresPerMin = 5 };
        var local = new StoreMeter { Limits = limits.Clone() }; var remote = new StoreMeter { Limits = limits.Clone() };
        var lw = new Wire(); var rw = new Wire();
        var ls = new RestStore(new HttpClient(lw), "http://127.0.0.1:9/blob") { Meter = local, Counters = new Traffic(), Ops = new OpCounter(), RetryDelay = _ => TimeSpan.Zero };
        var rs = new RestStore(new HttpClient(rw), "https://acct.blob.core.windows.net/c?sv=1&sig=x") { Meter = remote, Counters = new Traffic(), Ops = new OpCounter(), RetryDelay = _ => TimeSpan.Zero };
        for (int i = 0; i < 40; i++) await ls.HeadAsync("index/a" + i, CancellationToken.None);   // 40 ops and 40 failures (404) a minute: no trip
        Assert.Equal(40, lw.Seen.Count);
        await Assert.ThrowsAsync<StorageBudgetExceeded>(async () => { for (int i = 0; i < 40; i++) await rs.HeadAsync("index/a" + i, CancellationToken.None); });
    }

    [Fact]
    public void Options_come_from_the_proxys_own_environment_with_the_defaults_of_the_brief()
    {
        var env = new Dictionary<string, string> { ["INDEXNODE_PROXY_BLOB_SAS"] = BlobSas, ["INDEXNODE_PROXY_NODE"] = "n", ["INDEXNODE_PROXY_ROUND"] = "r" };
        var o = ProxyOptions.FromEnvironment(k => env.GetValueOrDefault(k));
        Assert.Equal(300_000_000, o.EgressLimit); Assert.Equal(1000, o.Rpm); Assert.Equal(3000, o.Burst); Assert.False(o.RejectUnattributed); Assert.Equal(["frames", "samples", "search", "video"], o.ReadDeny.Order().ToArray());
        env["INDEXNODE_PROXY_UNATTRIBUTED"] = "reject"; env["INDEXNODE_PROXY_EGRESS_LIMIT"] = "5"; env["INDEXNODE_PROXY_READ_DENY"] = "video, actors"; env["INDEXNODE_PROXY_RPM"] = "7"; env["INDEXNODE_PROXY_BURST"] = "9";
        o = ProxyOptions.FromEnvironment(k => env.GetValueOrDefault(k));
        Assert.True(o.RejectUnattributed); Assert.Equal(5, o.EgressLimit); Assert.Equal(7, o.Rpm); Assert.Equal(9, o.Burst); Assert.Equal(["actors", "video"], o.ReadDeny.Order().ToArray());
        env.Remove("INDEXNODE_PROXY_BLOB_SAS"); Assert.Throws<ArgumentException>(() => ProxyOptions.FromEnvironment(k => env.GetValueOrDefault(k)));
    }
}
