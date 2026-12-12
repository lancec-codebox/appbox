using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-12: the phone's Sync button route (POST /v1/search/sync): serve token only, one Worker step per call, status read only, the Worker key never shown.</summary>
[Collection("console")]
public class SyncTriggerTests
{
    sealed class Worker : HttpMessageHandler
    {
        public List<(string Url, string? Key, string Body)> Calls = []; public Func<string, (int, string)> Answer = _ => (200, "{\"done\":true}"); public TaskCompletionSource? Hold;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = await r.Content!.ReadAsStringAsync(ct); Calls.Add((r.RequestUri!.ToString(), r.Headers.TryGetValues("x-sync-key", out var v) ? v.First() : null, body));
            if (Hold != null) await Hold.Task;
            var (code, text) = Answer(body); return new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    static async Task<(WebApplication App, string Url)> Serve(SyncTrigger t)
    {
        var app = WebApplication.CreateBuilder().Build(); app.Urls.Add("http://127.0.0.1:0");
        t.Map(app, c => c.Request.Headers.Authorization.ToString() == "Bearer serve-tok");
        await app.StartAsync(); return (app, app.Urls.First().Replace("[::]", "127.0.0.1"));
    }
    static Task<HttpResponseMessage> Post(string url, string body, string? bearer = "serve-tok")
    {
        var r = new HttpRequestMessage(HttpMethod.Post, url + "/v1/search/sync") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (bearer != null) r.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        return new HttpClient().SendAsync(r);
    }

    [Fact]
    public async Task Needs_the_serve_token_and_calls_the_Worker_with_the_trigger_key_only_on_sync()
    {
        var w = new Worker(); var (app, url) = await Serve(new SyncTrigger(new HttpClient(w), "https://search.example/", "trig-key"));
        try
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Post(url, "{}", null)).StatusCode); Assert.Equal(HttpStatusCode.Unauthorized, (await Post(url, "{}", "other")).StatusCode);
            Assert.Empty(w.Calls);
            var r = await Post(url, "{}"); Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("https://search.example/sync", w.Calls[0].Url); Assert.Equal("trig-key", w.Calls[0].Key); Assert.Equal("{}", w.Calls[0].Body);
            Assert.DoesNotContain("trig-key", await r.Content.ReadAsStringAsync());
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task Status_is_read_only_and_a_bad_body_is_400()
    {
        var w = new Worker { Answer = _ => (200, "{\"status\":true,\"version\":543,\"uploads\":10432}") }; var (app, url) = await Serve(new SyncTrigger(new HttpClient(w), "https://search.example", "k"));
        try
        {
            var r = await Post(url, "{\"status\":true}"); var o = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
            Assert.Equal(543, (int)o["version"]!); Assert.Equal("{\"status\":true}", w.Calls[0].Body);
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(url, "not json")).StatusCode); Assert.Single(w.Calls);
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task A_Worker_error_is_a_502_without_the_key_and_an_unset_service_is_404()
    {
        var w = new Worker { Answer = _ => (500, "{\"error\":\"boom\"}") }; var t = new SyncTrigger(new HttpClient(w), "https://search.example", "secret-trig");
        var (app, url) = await Serve(t);
        try
        {
            var r = await Post(url, "{}"); Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode); var text = await r.Content.ReadAsStringAsync();
            Assert.Contains("boom", text); Assert.DoesNotContain("secret-trig", text); Assert.Equal(1, (long)t.Counters()["failures"]!);
            w.Answer = _ => (200, "<html>"); Assert.Equal(HttpStatusCode.BadGateway, (await Post(url, "{}")).StatusCode);
        }
        finally { await app.StopAsync(); }
        Assert.False(new SyncTrigger(new HttpClient(), null, "k").Configured); Assert.False(new SyncTrigger(new HttpClient(), "https://x.example", null).Configured); Assert.False(new SyncTrigger(new HttpClient(), "http://remote.example", "k").Configured);
        Assert.Equal(404, (await new SyncTrigger(new HttpClient(), null, null).StepAsync(false, default)).Status);
    }

    [Fact]
    public async Task One_step_at_a_time()
    {
        var w = new Worker { Hold = new TaskCompletionSource() }; var t = new SyncTrigger(new HttpClient(w), "https://search.example", "k");
        var first = t.StepAsync(false, default); while (w.Calls.Count == 0) await Task.Delay(10);
        Assert.Equal(409, (await t.StepAsync(false, default)).Status);
        w.Hold.SetResult(); Assert.Equal(200, (await first).Status); Assert.Equal(200, (await t.StepAsync(false, default)).Status);
    }
}
