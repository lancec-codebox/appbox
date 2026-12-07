using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>0.13.158: the fleet routes (GET /v1/fleet, POST /v1/fleet/actions, GET|POST /v1/fleet/settings, GET /v1/fleet/log), shared by `serve --download-service` and `fleet test-serve`.
/// <paramref name="call"/> checks the token and maps errors.</summary>
public static class FleetRoutes
{
    static RequestDelegate D(Func<HttpContext, Task<IResult>> f) => async c => await (await f(c)).ExecuteAsync(c);   // the IResult is executed (a lambda that binds to RequestDelegate drops it)
    public static void Map(WebApplication app, Func<HttpContext, Func<FleetController, Task<IResult>>, Task<IResult>> call)
    {
        var FleetCall = call;
        app.MapGet("/v1/fleet", D(async (HttpContext c) => await FleetCall(c, async f =>
        {
            var (s, rows) = await f.ListAsync(c.RequestAborted);
            return Results.Json(new { at = Protocol.NowUtc(), settings = s, nodes = rows, github = f.GitHubConfigured }, Protocol.Json);
        })));
        // 0.13.160: start N new downloaders (workflow runs of downloadersPerRunner nodes each)
        app.MapPost("/v1/fleet/downloaders", D(async (HttpContext c) => await FleetCall(c, async f =>
        {
            var j = await System.Text.Json.Nodes.JsonNode.ParseAsync(c.Request.Body, cancellationToken: c.RequestAborted) as System.Text.Json.Nodes.JsonObject ?? throw new ArgumentException("a JSON object expected");
            int count = j["count"]?.GetValue<int>() ?? throw new ArgumentException("count: how many downloaders");
            var by = j["by"]?.GetValue<string>() ?? "api";
            var res = await f.StartDownloadersAsync(count, by, c.RequestAborted);
            return Results.Json(new { action = "run", results = res }, Protocol.Json);
        })));
        app.MapPost("/v1/fleet/actions", D(async (HttpContext c) => await FleetCall(c, async f =>
        {
            var j = await System.Text.Json.Nodes.JsonNode.ParseAsync(c.Request.Body, cancellationToken: c.RequestAborted) as System.Text.Json.Nodes.JsonObject ?? throw new ArgumentException("a JSON object expected");
            var nodes = j["nodes"]?.AsArray().Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToList() ?? throw new ArgumentException("nodes: a list of node names");
            var action = j["action"]?.GetValue<string>() ?? throw new ArgumentException("action: run, drain or abort");
            var by = j["by"]?.GetValue<string>() ?? "api";
            var res = await f.ActAsync(nodes, action, by, c.RequestAborted);
            return Results.Json(new { action, results = res }, Protocol.Json);
        })));
        app.MapGet("/v1/fleet/settings", D(async (HttpContext c) => await FleetCall(c, async f => Results.Json((await f.ReadAsync(c.RequestAborted)).Settings, Protocol.Json))));
        app.MapPost("/v1/fleet/settings", D(async (HttpContext c) => await FleetCall(c, async f =>
        {
            var j = await System.Text.Json.Nodes.JsonNode.ParseAsync(c.Request.Body, cancellationToken: c.RequestAborted) as System.Text.Json.Nodes.JsonObject ?? throw new ArgumentException("a JSON object expected");
            var by = j["by"]?.GetValue<string>() ?? "api"; j.Remove("by");
            return Results.Json(await f.SetSettingsAsync(j, by, c.RequestAborted), Protocol.Json);
        })));
        app.MapGet("/v1/fleet/log", D(async (HttpContext c) => await FleetCall(c, async f =>
        {
            int days = int.TryParse(c.Request.Query["days"], out var d) ? Math.Clamp(d, 1, 30) : 2, max = int.TryParse(c.Request.Query["max"], out var m) ? Math.Clamp(m, 1, 5000) : 300;
            return Results.Json(new { entries = await f.ReadLogAsync(days, max, c.RequestAborted) }, Protocol.Json);
        })));
    }
}
