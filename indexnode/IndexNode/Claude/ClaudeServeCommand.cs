namespace IndexNode.Claude;

/// <summary>indexnode claude-serve [--port 8791] [--claude &lt;path&gt;] [--parallel 1] [--timeout-minutes 15]: a local chat-completions endpoint over the Claude CLI (127.0.0.1 only).</summary>
public static class ClaudeServeCommand
{
    /// <summary>0.13.170: calls at once: --parallel, else INDEXNODE_CLAUDE_PARALLEL, else config claudeServe.parallel, else 1.</summary>
    public static int Parallel(string? flag, string? env, int? file)
    {
        foreach (var s in new[] { flag, env }) if (!string.IsNullOrWhiteSpace(s)) return int.TryParse(s.Trim(), out var v) && v > 0 ? v : throw new ArgumentException($"claude-serve: parallel must be a positive whole number, not '{s}'");
        return file is > 0 ? file.Value : 1;
    }

    public static async Task<int> RunAsync(Args a)
    {
        int port = a.Get("port") is { } p ? int.Parse(p) : 8791;
        int parallel = Parallel(a.Get("parallel"), Environment.GetEnvironmentVariable("INDEXNODE_CLAUDE_PARALLEL"), NodeConfig.Load().ClaudeServe?.Parallel);
        var exe = ClaudeCli.Find(a.Get("claude"));
        if (exe == null) { Console.Error.WriteLine("claude-serve: the Claude CLI was not found (give --claude <path>, set INDEXNODE_CLAUDE_EXE, or put claude on PATH)"); return 2; }
        using var cts = new CancellationTokenSource();
        var version = await ClaudeCli.VersionAsync(exe);
        if (version == null) { Console.Error.WriteLine($"claude-serve: {exe} did not answer --version"); return 2; }
        var server = new ClaudeServer
        {
            ClaudeExe = exe, CliVersion = version, Parallel = parallel,
            CallTimeout = TimeSpan.FromMinutes(a.Get("timeout-minutes") is { } t ? double.Parse(t, System.Globalization.CultureInfo.InvariantCulture) : 15),
            Log = l => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {l}"),
        };
        Console.WriteLine($"claude-serve: CLI {exe} ({version}); CLAUDE_CODE_OAUTH_TOKEN {(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN")) ? "not set (the CLI's own sign-in is used)" : "set")}");
        var ignored = new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL" }.Where(k => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k))).ToList();
        if (ignored.Count > 0) Console.WriteLine($"claude-serve: {string.Join(", ", ignored)} set here and not passed to the CLI (calls go through the CLI's own sign-in)");
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });
        var app = await server.StartAsync($"http://127.0.0.1:{port}", cts.Token);
        Console.WriteLine($"claude-serve: listening on {server.BaseUrl} (POST /v1/chat/completions, GET /v1/health, MCP at /mcp/<call>); {parallel} call(s) at once");
        try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (OperationCanceledException) { }
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5))) { try { await app.StopAsync(stop.Token); } catch (OperationCanceledException) { } }
        return 0;
    }
}
