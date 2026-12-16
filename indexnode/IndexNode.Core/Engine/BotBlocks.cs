using System.Diagnostics;
using System.Text;

namespace IndexNode;

/// <summary>2026-12-15 (rotate the VPN exit on a bot block): what a node does when yt-dlp is bot-blocked or rate limited. Settings: config keys network.* (INDEXNODE_ROTATE_COMMAND, INDEXNODE_ROTATE_TIMEOUT, INDEXNODE_BOT_RETRY, INDEXNODE_BOT_PARK_AFTER, INDEXNODE_BOT_PARK_WINDOW, INDEXNODE_BOT_PARK, INDEXNODE_BOT_BACKOFF win over the config).</summary>
public sealed class NetworkConfig
{
    public string? RotateCommand { get; set; }
    /// <summary>Seconds (default 120).</summary>
    public int? RotateTimeoutSeconds { get; set; }
    /// <summary>Seconds (default 60): the wait before the stage runs again after a successful rotate.</summary>
    public int? BotRetrySeconds { get; set; }
    /// <summary>Blocks (default 3) within the window after which the node parks instead of rotating.</summary>
    public int? BotParkAfter { get; set; }
    /// <summary>Minutes (default 15).</summary>
    public int? BotParkWindowMinutes { get; set; }
    /// <summary>Minutes (default 15): the park with a rotate command (too many blocks, or the rotate failed).</summary>
    public int? BotParkMinutes { get; set; }
    /// <summary>Minutes (default 60): the park when no rotate command is set.</summary>
    public int? BotBackoffMinutes { get; set; }

    public static readonly string[] Keys = ["network.rotate-command", "network.rotate-timeout", "network.bot-retry", "network.bot-park-after", "network.bot-park-window", "network.bot-park", "network.bot-backoff"];

    /// <summary>The settings in force: the env var when set and valid, else the config value, else the default.</summary>
    public static BotSettings Resolve(NetworkConfig? c, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        int Pick(string name, int? cfg, int def, int min) => int.TryParse(env(name), out var n) && n >= min ? n : cfg is { } v && v >= min ? v : def;
        var cmd = env("INDEXNODE_ROTATE_COMMAND") is { Length: > 0 } e ? e : c?.RotateCommand;
        return new BotSettings
        {
            RotateCommand = string.IsNullOrWhiteSpace(cmd) ? null : cmd.Trim(),
            RotateTimeout = TimeSpan.FromSeconds(Pick("INDEXNODE_ROTATE_TIMEOUT", c?.RotateTimeoutSeconds, 120, 1)),
            BotRetry = TimeSpan.FromSeconds(Pick("INDEXNODE_BOT_RETRY", c?.BotRetrySeconds, 60, 0)),
            ParkAfter = Pick("INDEXNODE_BOT_PARK_AFTER", c?.BotParkAfter, 3, 1),
            ParkWindow = TimeSpan.FromMinutes(Pick("INDEXNODE_BOT_PARK_WINDOW", c?.BotParkWindowMinutes, 15, 1)),
            Park = TimeSpan.FromMinutes(Pick("INDEXNODE_BOT_PARK", c?.BotParkMinutes, 15, 1)),
            Backoff = TimeSpan.FromMinutes(Pick("INDEXNODE_BOT_BACKOFF", c?.BotBackoffMinutes, 60, 1)),
        };
    }
}

/// <summary>The resolved bot-block settings of a node.</summary>
public sealed class BotSettings
{
    public string? RotateCommand { get; init; }
    public TimeSpan RotateTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan BotRetry { get; init; } = TimeSpan.FromSeconds(60);
    public int ParkAfter { get; init; } = 3;
    public TimeSpan ParkWindow { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan Park { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan Backoff { get; init; } = TimeSpan.FromMinutes(60);
}

/// <summary>What a rotate command did: its exit code, its last output line, whether it timed out.</summary>
public sealed record RotateResult(int ExitCode, string Last, bool TimedOut)
{
    public bool Ok => ExitCode == 0 && !TimedOut;
}

/// <summary>Runs a rotate command through the shell (sh -c, or cmd /c on Windows), stdout and stderr captured; killed (with its children) at the timeout.</summary>
public static class RotateRunner
{
    public static async Task<RotateResult> RunAsync(string command, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        if (OperatingSystem.IsWindows()) { psi.FileName = "cmd.exe"; psi.Arguments = "/d /s /c \"" + command + "\""; }
        else { psi.FileName = "/bin/sh"; psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(command); }
        Process p;
        try { p = Process.Start(psi)!; }
        catch (Exception e) { return new RotateResult(-1, "could not start: " + e.Message, false); }
        using var _ = p;
        try { p.StandardInput.Close(); } catch { }
        var lines = new Queue<string>();
        void Add(string? l) { if (string.IsNullOrWhiteSpace(l)) return; lock (lines) { lines.Enqueue(l.Trim()); while (lines.Count > 20) lines.Dequeue(); } }
        p.OutputDataReceived += (_, e) => Add(e.Data); p.ErrorDataReceived += (_, e) => Add(e.Data);
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(timeout);
        bool timedOut = false;
        try { await p.WaitForExitAsync(cts.Token); p.WaitForExit(); }   // the second call lets the output readers drain
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
        }
        string last; lock (lines) last = lines.Count > 0 ? lines.Last() : "";
        return new RotateResult(timedOut ? -1 : p.ExitCode, Redact.Sas(last.Length > 200 ? last[..200] : last), timedOut);
    }
}

public sealed partial class NodeEngine
{
    private readonly object botGate = new();
    private readonly List<DateTimeOffset> botWindow = [];
    private Task<RotateResult>? rotating;
    private DateTimeOffset lastRotated = DateTimeOffset.MinValue, parkUntil = DateTimeOffset.MinValue;
    private int botBlocks, botRotates, botParks;
    /// <summary>Counters since this process started (registry record and exit summary).</summary>
    public int BotBlocks => Volatile.Read(ref botBlocks);
    public int Rotates => Volatile.Read(ref botRotates);
    public int Parks => Volatile.Read(ref botParks);
    private double parkMinutes; private string? lastParkAt;
    /// <summary>0.13.212: minutes this process has been parked in total, and when the last park began.</summary>
    public double ParkMinutes { get { lock (botGate) return parkMinutes; } }
    public string? LastParkAt { get { lock (botGate) return lastParkAt; } }
    private void NotePark(TimeSpan length) { parkMinutes += length.TotalMinutes; lastParkAt = Protocol.NowUtc(); }   // call with botGate held
    internal DateTimeOffset? BackoffUntilForTest(string stage) => stageBackoff.TryGetValue(stage, out var u) ? u : null;
    internal int RotateRuns;

    private void SetBackoff(string stage, DateTimeOffset until, bool both)
    {
        stageBackoff[stage] = until;
        if (both || stage == "sample") { stageBackoff["sample"] = until; stageBackoff["download"] = until; }
    }

    /// <summary>One bot block of <paramref name="stage"/> (the job line is already written). Decides: park, rotate, or wait for the rotate that is already running.</summary>
    private async Task OnBotBlockAsync(int lane, string stage, string? note, DateTimeOffset claimStarted, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow; Task<RotateResult>? join = null;
        lock (botGate)
        {
            botBlocks++;
            Log.Info($"[{stage}] bot block / rate limit ({Redact.Sas(note ?? "").Replace('\n', ' ')})");
            if (now < parkUntil) { SetBackoff(stage, parkUntil, false); return; }   // a block of a job that was running when the node parked: the park stands
            if (rotating != null) { botWindow.RemoveAll(t => now - t > o.BotParkWindow); botWindow.Add(now); join = rotating; }   // a block that joins a running rotate still counts toward the park window
            else if (claimStarted < lastRotated && now - lastRotated < (o.BotRetry * 2 > TimeSpan.FromMinutes(2) ? o.BotRetry * 2 : TimeSpan.FromMinutes(2)))
            { SetBackoff(stage, lastRotated + o.BotRetry > now ? lastRotated + o.BotRetry : now + o.BotRetry, true); Log.Info($"[{stage}] bot block of a job that started before the last rotate: retry in {o.BotRetry.TotalSeconds:F0} s"); return; }
            else if (string.IsNullOrWhiteSpace(o.RotateCommand))
            { SetBackoff(stage, now + o.BotBackoff, false); botParks++; parkUntil = now + o.BotBackoff; NotePark(o.BotBackoff); Log.Info($"[{stage}] bot block / rate limit: backing off {o.BotBackoff.TotalMinutes:F0} min"); return; }
            else
            {
                botWindow.RemoveAll(t => now - t > o.BotParkWindow); botWindow.Add(now);
                if (botWindow.Count >= o.BotParkAfter)
                {
                    int n = botWindow.Count; botWindow.Clear(); botParks++; parkUntil = now + o.BotPark; NotePark(o.BotPark); SetBackoff(stage, parkUntil, true);
                    Log.Info($"[{stage}] {n} bot blocks in {o.BotParkWindow.TotalMinutes:F0} min: parking {o.BotPark.TotalMinutes:F0} min");
                    return;
                }
                join = rotating = Task.Run(() => RotateAsync(stage, ct), CancellationToken.None);
            }
        }
        var r = await join!;   // a second lane waits for the rotate that is running and starts none
        lock (botGate)
        {
            if (r.Ok) SetBackoff(stage, lastRotated + o.BotRetry, true);
            else SetBackoff(stage, parkUntil, true);
        }
    }

    private async Task<RotateResult> RotateAsync(string stage, CancellationToken ct)
    {
        Interlocked.Increment(ref RotateRuns);
        Log.Info($"[{stage}] bot block: rotating the exit ({o.RotateCommand})");
        RotateResult r;
        try { r = await (o.RunRotate ?? RotateRunner.RunAsync)(o.RotateCommand!, o.RotateTimeout, ct); }
        catch (OperationCanceledException) { r = new RotateResult(-1, "cancelled", false); }
        catch (Exception e) { r = new RotateResult(-1, e.Message, false); }
        var done = DateTimeOffset.UtcNow;
        lock (botGate)
        {
            if (r.Ok) { botRotates++; lastRotated = done; }
            else { botParks++; parkUntil = done + o.BotPark; NotePark(o.BotPark); }
            rotating = null;
        }
        if (r.Ok) Log.Info($"[{stage}] bot block: exit rotated ({r.Last}), retry in {o.BotRetry.TotalSeconds:F0} s");
        else Log.Info($"[{stage}] bot block: rotate {(r.TimedOut ? $"timed out after {o.RotateTimeout.TotalSeconds:F0} s" : $"failed (exit {r.ExitCode}{(r.Last.Length > 0 ? ": " + r.Last : "")})")}: parking {o.BotPark.TotalMinutes:F0} min");
        return r;
    }
}
