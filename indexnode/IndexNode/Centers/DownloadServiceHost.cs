namespace IndexNode;

/// <summary>
/// 0.13.26 `indexnode serve --download-service`: the one reader and writer of the full download queue (index/jobs/download/), under a singleton lease on index/jobs/download/service.json (a second serve waits and takes over when the lease lapses).
/// A loop runs <see cref="DownloadService.RunOnceAsync"/> every `download.service-seconds` (default 20 s). The work queue's size is `download.work-max` (default 1000). Needs a SAS that can write.
/// </summary>
public static class DownloadServiceHost
{
    public static async Task StartAsync(PreCheckServer server, IStore store, Paths paths, NodeConfig cfg, Args a, CancellationToken ct)
    {
        var node = cfg.NodeName ?? Environment.MachineName; int workMax = cfg.Download?.WorkMax ?? QueueSplit.DefaultWorkMax; int every = Math.Max(5, cfg.Download?.ServiceSeconds ?? 20);
        server.ContainerUrl = Uri.TryCreate(cfg.Sas, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path) is var p && p.Length > 0 ? new UriBuilder(u) { Query = "", Fragment = "" }.Uri.ToString().TrimEnd('/') : null : null;
        var root = await JobQueue.ResolveAsync(store, paths, ct); if (root.IsLegacyLayout) throw new QueueNotMigratedException("indexnode: --download-service needs the split queue (run: indexnode queue split)");
        var full = new JobQueue(store, paths.DownloadQueue, "service-" + node); var work = new JobQueue(store, paths.DownloadWork, "service-" + node); var proc = new JobQueue(store, paths.ProcessQueue, "service-" + node);
        var svc = new DownloadService(full, work, proc, async (id, t) => (await server.CheckAsync(id, false, t))["record"] as System.Text.Json.Nodes.JsonObject, workMax, store);
        svc.IndexBuiltAt = server.IndexBuiltAtAsync;
        // 0.13.60: the service follows the control file itself (read at start, then only when a "ctl" line on the work queue announces a change)
        var control = new ControlWatcher(store, paths);
        control.Changed += () => { var (all, mine) = control.Current.StorageFor(null, node); StoreMeter.Current.ApplyControl(all, mine); };   // 0.13.155: live store-op limits from control.json
        try { await control.RefreshAsync(ct, force: true); } catch (Exception e) when (e is not OperationCanceledException) { Log.Info("download service: control not read at start (" + Redact.Sas(e.Message) + "); handing out as if downloads were on"); }
        svc.NodeOn = id => control.Current.Effective("download", id, Fleet.NameOfId(id)) == Level.Run;   // 0.13.158: nodes.<name>.mode drain|stop: no hand-over
        svc.StageOn = st => control.Effective(st) == Level.Run;   // 0.13.55: a download is checked again when the index was built after its check
        server.Downloads = svc; bool ready = false, warmed = false;
        if (server.Look is { } look0) look0.SharedQueues = () => ready ? (proc, full) : null;
        // 0.13.158: fleet control (GET /v1/fleet, POST /v1/fleet/actions); 0.13.161: T4s start and stop by a message in their trigger queue
        FleetController? fleet = null;
        fleet = new FleetController(store, paths, FleetQueue.FromEnvironment(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }), FleetGitHub.FromEnvironment(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }));
        server.Fleet = fleet;
        Log.Info("fleet: T4 " + (fleet.QueueConfigured ? "through the trigger queues" : "trigger queue not configured (" + FleetQueue.EnvVar + "): T4 actions need dry mode") + "; GitHub: " + (fleet.GitHubConfigured ? "token configured" : "no GitHub token configured (FLEET_GITHUB_TOKEN): downloaders cannot be started"));
        _ = Task.Run(async () =>
        {
            var name = paths.DownloadQueue.Prefix + "jobs/download/service.json"; string? lease = null; bool loaded = false;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (lease == null)
                    {
                        await store.PutAsync(name, System.Text.Encoding.UTF8.GetBytes("{\"service\":\"download\"}"), null, null, true, ct);
                        lease = await store.AcquireLeaseAsync(name, Protocol.LeaseSeconds, ct);
                        if (lease == null) { await Task.Delay(TimeSpan.FromSeconds(every), ct); continue; }   // another serve owns the queue
                        Log.Info("download service: holding the singleton lease; reading the download queue");
                    }
                    else await store.RenewLeaseAsync(name, lease, ct);
                    if (!loaded)
                      {
                          await full.LoadAsync(ct); await work.LoadAsync(ct); await proc.LoadAsync(ct); loaded = true; ready = true;
                          // 2026-12-16: the holds list shares these queues (no second copy), and is built once now so the first phone request is warm (not periodic; a shadow serve skips it unless --warm-holds)
                          if (server.Look is { } lk && !warmed && (Commands.Shadow == null || a.Has("warm-holds"))) { warmed = true; _ = lk.WarmHoldsAsync(ct); }
                      }
                    var pass = await svc.RunOnceAsync(ct);
                    await svc.RecordStatsAsync(ct);   // 0.13.126: once per quarter hour, the counts for the phone's graph
                    try { await fleet.TickAsync(ct); } catch (Exception e) when (e is not OperationCanceledException) { Log.Info("fleet: tick failed: " + Redact.Sas(e.Message)); }   // 0.13.158: a drained node is turned off
                    await control.RefreshIfAnnouncedAsync(work.Read(st => st.ControlETag), ct);   // the pass polled the work queue: a control change announced there is read now
                    if (pass.Cleared > 0 && work.Blocks >= 200) await svc.RollOverWorkAsync(ct);   // the snapshot then holds only the live items
                    if (pass.FoldedBack + pass.Checked + pass.Entered + pass.ToppedUp + pass.Cleared > 0) Log.Info($"download service: folded back {pass.FoldedBack}, checked {pass.Checked}, entered {pass.Entered}, topped up {pass.ToppedUp}, cleared {pass.Cleared}");
                }
                catch (OperationCanceledException) { break; }
                catch (LeaseLostException) { lease = null; loaded = false; ready = false; }
                catch (Exception e) { Log.Info("download service: pass failed: " + Redact.Sas(e.Message)); if (e is StorageException { Status: 409 or 404 }) lease = null; }
                try { await Task.Delay(TimeSpan.FromSeconds(every), ct); } catch (OperationCanceledException) { break; }
            }
            if (lease != null) try { await store.ReleaseLeaseAsync(name, lease, CancellationToken.None); } catch { }
        }, ct);
        Log.Info($"download service: work queue max {workMax}, pass every {every} s");
    }
}
