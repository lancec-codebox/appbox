using System.Diagnostics;

namespace IndexNode;

/// <summary>"indexnode storage-proxy [--port N] [--stdin-watch]": runs the local storage proxy until Ctrl-C / SIGTERM (or, with --stdin-watch, until stdin closes). Prints "INDEXNODE_PROXY_URL=http://127.0.0.1:PORT" on stdout once it listens. Config: INDEXNODE_PROXY_* environment (docs/storage-proxy.md).</summary>
public static class StorageProxyCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        var opts = ProxyOptions.FromEnvironment();
        int port = a.Get("port") is { } p ? int.Parse(p) : int.TryParse(Environment.GetEnvironmentVariable("INDEXNODE_PROXY_PORT"), out var ep) ? ep : 0;
        await using var proxy = new StorageProxy(opts);
        await proxy.StartAsync(port);
        Console.Out.WriteLine("INDEXNODE_PROXY_URL=" + proxy.Url); Console.Out.Flush();
        using var done = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Cancel(); };
        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; done.Cancel(); });
        if (a.Has("stdin-watch")) _ = Task.Run(async () => { try { while (await Console.In.ReadLineAsync() != null) { } } catch { } done.Cancel(); });
        try { await Task.Delay(Timeout.Infinite, done.Token); } catch (OperationCanceledException) { }
        await proxy.StopAsync();   // the final ledger snapshot
        return 0;
    }
}

/// <summary>INDEXNODE_STORE_PROXY=1 on run/serve: starts "indexnode storage-proxy" as a child with the SAS from this process's own environment (or config), points this process at it
/// (INDEXNODE_SAS_URL = http://127.0.0.1:PORT/blob, INDEXNODE_MEDIA_TABLE_SAS_URL = http://127.0.0.1:PORT/table) and removes every SAS variable from the environment the node and its tools inherit.</summary>
public static class StoreProxyLauncher
{
    static Process? child;
    public static readonly string[] SasVariables = ["INDEXNODE_SAS_URL", "INDEXNODE_MEDIA_TABLE_SAS_URL", "INDEXNODE_PROXY_BLOB_SAS", "INDEXNODE_PROXY_TABLE_SAS"];

    public static void StartIfRequested(string cmd)
    {
        if (cmd is not ("run" or "serve") || Environment.GetEnvironmentVariable("INDEXNODE_STORE_PROXY") is not ("1" or "true")) return;
        NodeConfig cfg = NodeConfig.Load();
        if (!string.IsNullOrWhiteSpace(cfg.TableUrl)) throw new InvalidOperationException("INDEXNODE_STORE_PROXY=1 does not support the dh-table backend (INDEXNODE_TABLE_URL): the proxy's table route forwards an Azure table SAS; unset one of them");
        var blob = cfg.Sas; var table = cfg.MediaTableSas;
        if (string.IsNullOrEmpty(blob)) throw new InvalidOperationException("INDEXNODE_STORE_PROXY=1 needs the container SAS (INDEXNODE_SAS_URL or the config) to give the proxy");
        if (StoreMeter.IsLoopback(blob)) return;   // already pointing at a proxy
        var node = Environment.GetEnvironmentVariable("INDEXNODE_PROXY_NODE") ?? cfg.NodeName ?? Environment.MachineName;
        var round = Environment.GetEnvironmentVariable("INDEXNODE_PROXY_ROUND") ?? "";
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) is "dotnet" && Environment.GetCommandLineArgs().Length > 0) psi.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);   // "dotnet indexnode.dll"
        psi.ArgumentList.Add("storage-proxy"); psi.ArgumentList.Add("--stdin-watch");
        foreach (var v in SasVariables) psi.Environment.Remove(v);
        psi.Environment["INDEXNODE_STORE_PROXY"] = "0";
        psi.Environment["INDEXNODE_PROXY_BLOB_SAS"] = blob;
        if (!string.IsNullOrEmpty(table)) psi.Environment["INDEXNODE_PROXY_TABLE_SAS"] = table;
        psi.Environment["INDEXNODE_PROXY_NODE"] = node; psi.Environment["INDEXNODE_PROXY_ROUND"] = round;
        if (Environment.GetEnvironmentVariable("INDEXNODE_PROXY_LEDGER") is not { Length: > 0 } && round.Length > 0) psi.Environment["INDEXNODE_PROXY_LEDGER"] = $"index/jobs/rounds/{round}/ledger/{node}.jsonl";
        child = Process.Start(psi) ?? throw new InvalidOperationException("the storage proxy did not start");
        string? url = null;
        var read = child.StandardOutput.ReadLineAsync();
        if (!read.Wait(TimeSpan.FromSeconds(30)) || (url = read.Result) == null || !url.StartsWith("INDEXNODE_PROXY_URL=")) { try { child.Kill(); } catch { } throw new InvalidOperationException("the storage proxy did not report its address"); }
        url = url["INDEXNODE_PROXY_URL=".Length..];
        _ = Task.Run(async () => { try { while (await child.StandardOutput.ReadLineAsync() != null) { } } catch { } });   // keep the pipe drained
        foreach (var v in SasVariables) Environment.SetEnvironmentVariable(v, null);
        Environment.SetEnvironmentVariable("INDEXNODE_SAS_URL", url + "/blob");
        if (!string.IsNullOrEmpty(table)) Environment.SetEnvironmentVariable("INDEXNODE_MEDIA_TABLE_SAS_URL", url + "/table");
        Log.Info($"storage proxy started at {url} (node {node}, round {(round.Length > 0 ? round : "-")}); the SAS is no longer in this process's environment");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
    }

    /// <summary>Closes the proxy's stdin (it then writes its final ledger snapshot and exits) and waits for it.</summary>
    public static void Stop()
    {
        var c = Interlocked.Exchange(ref child, null); if (c == null) return;
        try { c.StandardInput.Close(); if (!c.WaitForExit(15000)) c.Kill(); } catch { }
    }
}
