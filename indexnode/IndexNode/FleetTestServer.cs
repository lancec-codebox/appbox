using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace IndexNode;

/// <summary>
/// 0.13.158 `indexnode fleet test-serve <dir> [--port 8099]`: the fleet routes on a LOCAL folder store, nothing else. Never opens the SAS, the media table, Azure or GitHub (dry mode is forced).
/// Seeds the folder (once) with the fleet settings and fake T4 nodes t4-1..t4-4 that heartbeat every few seconds and obey their control mode like a real node:
/// run = busy with a job, drain = finish the job after --drain-seconds (default 20) and report draining with none, stop = offline. The fleet tick runs every 5 s, so a drain ends in stopped.
/// GET / serves the phone page with a browser stand-in for the app bridge (token: local-test).
/// </summary>
public static class FleetTestServer
{
    public const string Token = "local-test";
    public static readonly string[] Fake = ["t4-1", "t4-2", "t4-3", "t4-4"];

    public static async Task<int> RunAsync(Args a)
    {
        var dir = Path.GetFullPath(a.Positional.Skip(1).FirstOrDefault() ?? a.Get("dir") ?? throw new ArgumentException("fleet test-serve <dir>: a local folder (created if missing)"));
        int port = int.TryParse(a.Get("port"), out var pp) ? pp : 8099; int drainSecs = int.TryParse(a.Get("drain-seconds"), out var ds) ? ds : 20;
        Directory.CreateDirectory(dir);
        IStore store = new LocalStore(dir); var paths = new Paths("index/");
        var fleet = new FleetController(store, paths, null, null);
        using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); }; var ct = cts.Token;
        var f = await fleet.ReadAsync(ct);
        if (!f.Settings.Dry || await store.GetAsync(fleet.FleetPath, ct) == null) await fleet.SetSettingsAsync(new JsonObject { ["dry"] = "true" }, "test-serve", ct);
        var started = DateTimeOffset.UtcNow;
        var since = new Dictionary<string, DateTimeOffset>();
        async Task Beat()
        {
            var ctl = ControlFile.Parse((await store.GetAsync(paths.Control, ct))?.Data); var ff = await fleet.ReadAsync(ct); var now = DateTimeOffset.UtcNow;
            int k = 0;
            foreach (var name in Fake)
            {
                k++;
                var mode = ctl.Nodes?.GetValueOrDefault(name)?.Mode ?? "run";
                var want = ff.Nodes.GetValueOrDefault(name)?.Want;
                if (!since.TryGetValue(name + mode, out var t0)) { since.Remove(name + "run"); since.Remove(name + "drain"); since.Remove(name + "stop"); since[name + mode] = t0 = now; }
                bool on = want is "run" or "drain" || want == null;   // never touched: all four are up (started outside the fleet, as mkt4.py does today)
                if (mode == "stop" || !on) continue;   // offline: no heartbeat
                bool done = mode == "drain" && now - t0 > TimeSpan.FromSeconds(drainSecs);
                var rec = new NodeInfo { NodeId = name + "-a1b2c3", Name = name, Kind = "linux", Version = Commands.VersionString, Platform = "linux-x64 (fake, test-serve)", Stages = ["process", "actors"],
                    State = mode == "drain" ? "draining" : "busy", Control = mode, LastSeen = Protocol.Utc(now), StartedAt = Protocol.Utc(started),
                    Running = done ? [] : [new RunningJob { JobId = "fake" + k + "abcdef", Stage = "process", Step = "sscd", StartedAt = Protocol.Utc(t0) }] };
                await store.PutAsync(paths.NodesDir + rec.NodeId + ".json", rec.ToBytes(), null, null, false, ct);
            }
            // 0.13.160: downloaders the fleet "dispatched" (dry: nothing was) report 15 s after their start, as a runner's nodes would after setup
            foreach (var (name, it) in ff.Nodes.Where(kv => kv.Key.StartsWith("dl-", StringComparison.Ordinal) && kv.Value.Want is "run" or "drain"))
            {
                var mode = ctl.Nodes?.GetValueOrDefault(name)?.Mode ?? "run"; if (mode == "stop") continue;
                var t0 = DateTimeOffset.Parse(it.Since ?? Protocol.Utc(now), System.Globalization.CultureInfo.InvariantCulture); if (now - t0 < TimeSpan.FromSeconds(15)) continue;
                if (!since.TryGetValue(name + mode, out var m0)) since[name + mode] = m0 = now;
                bool done = mode == "drain" && now - m0 > TimeSpan.FromSeconds(drainSecs);
                var rec = new NodeInfo { NodeId = name + "-d1e2f3", Name = name, Kind = "linux", Version = Commands.VersionString, Platform = "linux-x64 (fake downloader, test-serve)", Stages = ["sample", "download"],
                    State = mode == "drain" ? "draining" : "working", Control = mode, LastSeen = Protocol.Utc(now), StartedAt = Protocol.Utc(t0),
                    Running = done ? [] : [new RunningJob { JobId = "fakedl" + name[^1], Stage = "sample", StartedAt = Protocol.Utc(now) }] };
                await store.PutAsync(paths.NodesDir + rec.NodeId + ".json", rec.ToBytes(), null, null, false, ct);
            }
        }
        _ = Task.Run(async () => { while (!ct.IsCancellationRequested) { try { await Beat(); await fleet.TickAsync(ct); } catch (Exception e) when (e is not OperationCanceledException) { Log.Info("test-serve: " + e.Message); } try { await Task.Delay(5000, ct); } catch { } } }, ct);

        var b = WebApplication.CreateSlimBuilder(); b.Logging.ClearProviders(); b.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = b.Build();
        string? page = FindPage(a.Get("page"));
        app.MapGet("/", () => page == null ? Results.Text("phone page not found: pass --page <index.html>", "text/plain") : Results.Text(Shim(File.ReadAllText(page)), "text/html"));
        app.MapGet("/v1/health", () => Results.Json(new { ok = true, ready = true, name = "indexnode fleet test-serve", version = Commands.VersionString }));
        FleetRoutes.Map(app, async (c, fn) =>
        {
            var h = c.Request.Headers.Authorization.ToString();
            if (h != "Bearer " + Token) return Results.Json(new { error = "unauthorized (token: " + Token + ")" }, statusCode: 401);
            if (c.Request.Method == "POST" && c.Request.Path.StartsWithSegments("/v1/fleet/settings"))
            {   // dry mode stays on here: nothing outside is ever called
                c.Request.EnableBuffering(); var j = await JsonNode.ParseAsync(c.Request.Body) as JsonObject; c.Request.Body.Position = 0;
                if (j?["dry"] is { } d && d.ToString().ToLowerInvariant() is "false" or "off" or "0") return Results.BadRequest(new { error = "test-serve: dry mode cannot be turned off here" });
            }
            try { return await fn(fleet); }
            catch (Exception e) when (e is ArgumentException or System.Text.Json.JsonException or InvalidOperationException) { return Results.BadRequest(new { error = e.Message }); }
        });
        Console.WriteLine($"fleet test-serve: store {dir} (local folder only), dry mode; http://127.0.0.1:{port}/ (phone page), token {Token}; Ctrl+C stops");
        await app.StartAsync(ct); try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } await app.StopAsync();
        return 0;
    }

    static string? FindPage(string? given)
    {
        if (given != null) return File.Exists(given) ? given : null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            foreach (var c in new[] { "indexnode-android/Host/Assets/web/index.html", "web/index.html" })
                if (File.Exists(Path.Combine(d.FullName, c))) return Path.Combine(d.FullName, c);
        var cwd = Path.Combine(Directory.GetCurrentDirectory(), "indexnode-android/Host/Assets/web/index.html");
        return File.Exists(cwd) ? cwd : null;
    }

    /// <summary>A browser stand-in for the app bridge: 'service' calls go to this server with the test token; the rest answer a fixed status or an error.</summary>
    static string Shim(string html) => html.IndexOf("<script>", StringComparison.Ordinal) is var i && i < 0 ? html : html.Insert(i + 8, "\n" + @"
var hostBridge={postMessage:async function(s){var q=JSON.parse(s),a=q.a?JSON.parse(q.a):{},r;
 try{if(q.m==='service'){var o={method:a.method||'GET',headers:{'Authorization':'Bearer " + Token + @"'}};if(a.json){o.headers['Content-Type']='application/json';o.body=JSON.stringify(a.json);}
  var res=await fetch(a.path,o);var t=await res.text();var j;try{j=JSON.parse(t);}catch(e){j=t;}if(!res.ok)throw new Error((j&&j.error)||('HTTP '+res.status));r={id:q.id,ok:true,result:j};}
 else if(q.m==='getState')r={id:q.id,ok:true,result:{state:'idle',configured:true,storeUrl:'(local folder)',nodeName:'test-serve',hostVersion:'test-serve',pluginVersion:'test-serve',pluginSource:'local',doneToday:0,settings:{checkUrl:location.origin,checkToken:'set',periodic:false},device:{transport:'wifi',charging:true,battery:100},medusa:{running:false},appUpdate:{state:'current'},uiVersion:'test-serve'}};
 else if(q.m==='getLog')r={id:q.id,ok:true,result:'(test-serve: no phone log)'};
 else if(q.m==='status'||q.m==='config'||q.m==='settings'||q.m==='getSettings')r={id:q.id,ok:true,result:{checkUrl:location.origin,checkToken:'set',nodeName:'test-serve'}};
 else r={id:q.id,ok:false,error:'not in test-serve: '+q.m};}catch(e){r={id:q.id,ok:false,error:e.message};}
 hostBridge.onmessage({data:JSON.stringify(r)});}};
");
}
