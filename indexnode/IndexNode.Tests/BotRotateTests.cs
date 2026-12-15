using System.Collections.Concurrent;

namespace IndexNode.Tests;

/// <summary>2026-12-15: a bot block rotates the VPN exit (network.rotate-command) and retries soon, or parks; one rotate at a time per node.</summary>
public class BotRotateTests
{
    static readonly Paths P = new("index-test/");
    sealed class Fn(Func<JobContext, Task> f) : IStageHandler { public Task RunAsync(JobContext ctx) => f(ctx); }
    static string T(int minute) => $"2026-11-20T08:{minute:D2}:00Z";

    static EngineOptions Opts(int lanes = 1, string? command = null, TimeSpan? retry = null, int parkAfter = 3, TimeSpan? park = null, TimeSpan? backoff = null, Func<string, TimeSpan, CancellationToken, Task<RotateResult>>? rotate = null, TimeSpan? timeout = null, bool once = true) => new()
    {
        NodeId = "test-node", Name = "test", Stages = ["download"], Workers = lanes, Threads = 8, Once = once,
        PollInterval = TimeSpan.FromMilliseconds(30), RenewInterval = TimeSpan.FromMilliseconds(40), RegistryInterval = TimeSpan.FromMilliseconds(100), ControlInterval = TimeSpan.FromMilliseconds(40),
        BotBackoff = backoff ?? TimeSpan.FromMinutes(60), TransientBackoff = _ => TimeSpan.Zero, Ops = new OpCounter(),
        RotateCommand = command, BotRetry = retry ?? TimeSpan.FromSeconds(60), BotParkAfter = parkAfter, BotPark = park ?? TimeSpan.FromMinutes(15), RunRotate = rotate, RotateTimeout = timeout ?? TimeSpan.FromSeconds(120),
    };

    static NodeEngine Engine(FakeStore s, EngineOptions o, Func<JobContext, Task> stage)
    {
        var h = new Dictionary<string, IStageHandler>();
        foreach (var st in new[] { "download", "refresh", "classify", "availability" }) h[st] = new Fn(stage);
        return new NodeEngine(s, P, o, h);
    }

    static void Near(DateTimeOffset? at, TimeSpan from, string what) { Assert.NotNull(at); var d = at!.Value - DateTimeOffset.UtcNow; Assert.True(d > from - TimeSpan.FromSeconds(20) && d <= from + TimeSpan.FromSeconds(1), $"{what}: {d}"); }
    static async Task Within(Func<bool> cond, int ms = 8000) { var until = DateTime.UtcNow.AddMilliseconds(ms); while (!cond()) { if (DateTime.UtcNow > until) throw new TimeoutException("condition not met"); await Task.Delay(10); } }

    [Fact]
    public async Task A_bot_block_with_no_rotate_command_parks_for_the_bot_backoff()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "v1", T(0));
        var e = Engine(s, Opts(backoff: TimeSpan.FromMinutes(7)), _ => throw new BotBlocked("Sign in to confirm you're not a bot"));
        await e.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Near(e.BackoffUntilForTest("download"), TimeSpan.FromMinutes(7), "download");
        Assert.Equal(1, e.BotBlocks); Assert.Equal(0, e.Rotates); Assert.Equal(1, e.Parks); Assert.Equal(0, e.RotateRuns);
        var q = s.Replay(P.Prefix).Entry("v1", "download")!;
        Assert.Equal("pending", q.State); Assert.Equal(0, q.Attempts);   // the job line is as before: pending, no attempt
    }

    [Fact]
    public async Task A_bot_block_with_a_rotate_command_that_exits_0_retries_after_the_bot_retry_and_runs_the_command_once()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "v1", T(0));
        var ran = new List<string>();
        var e = Engine(s, Opts(command: "rotate-it", retry: TimeSpan.FromSeconds(45), rotate: (c, t, ct) => { ran.Add(c); return Task.FromResult(new RotateResult(0, "exit: test", false)); }), _ => throw new BotBlocked("429"));
        await e.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(["rotate-it"], ran);
        Near(e.BackoffUntilForTest("download"), TimeSpan.FromSeconds(45), "download"); Near(e.BackoffUntilForTest("sample"), TimeSpan.FromSeconds(45), "sample");   // both stages
        Assert.Equal(1, e.BotBlocks); Assert.Equal(1, e.Rotates); Assert.Equal(0, e.Parks);
        Assert.Equal("pending", s.Replay(P.Prefix).Entry("v1", "download")!.State);
    }

    [Fact]
    public async Task The_third_block_in_the_window_parks_for_the_bot_park_without_running_the_command()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "v1", T(0));
        int ran = 0;
        var e = Engine(s, Opts(command: "rotate-it", retry: TimeSpan.Zero, park: TimeSpan.FromMinutes(9), once: false, rotate: (c, t, ct) => { Interlocked.Increment(ref ran); return Task.FromResult(new RotateResult(0, "exit: n", false)); }), _ => throw new BotBlocked("429"));
        using var cts = new CancellationTokenSource(); var run = e.RunAsync(cts.Token);
        await Within(() => e.Parks >= 1);
        cts.Cancel(); await run;
        Assert.Equal(2, ran); Assert.Equal(2, e.Rotates); Assert.Equal(3, e.BotBlocks); Assert.Equal(1, e.Parks);
        Near(e.BackoffUntilForTest("download"), TimeSpan.FromMinutes(9), "download");
    }

    [Fact]
    public async Task A_rotate_command_that_exits_1_parks_for_the_bot_park()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "v1", T(0));
        var e = Engine(s, Opts(command: "rotate-it", park: TimeSpan.FromMinutes(9), rotate: (c, t, ct) => Task.FromResult(new RotateResult(1, "no city works", false))), _ => throw new BotBlocked("429"));
        await e.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Near(e.BackoffUntilForTest("download"), TimeSpan.FromMinutes(9), "download"); Near(e.BackoffUntilForTest("sample"), TimeSpan.FromMinutes(9), "sample");
        Assert.Equal(0, e.Rotates); Assert.Equal(1, e.Parks);
    }

    [Fact]
    public async Task A_rotate_command_that_times_out_parks_for_the_bot_park()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "v1", T(0));
        var e = Engine(s, Opts(command: "rotate-it", park: TimeSpan.FromMinutes(9), rotate: (c, t, ct) => Task.FromResult(new RotateResult(-1, "", true))), _ => throw new BotBlocked("429"));
        await e.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Near(e.BackoffUntilForTest("download"), TimeSpan.FromMinutes(9), "download");
        Assert.Equal(1, e.Parks); Assert.Equal(0, e.Rotates);
    }

    [Fact]
    public async Task Two_lanes_blocked_at_once_run_the_rotate_command_once()
    {
        var s = new FakeStore(); await s.AddJob(P, "download", "a", T(0)); await s.AddJob(P, "download", "b", T(1));
        int ran = 0; var arrived = new CountdownEvent(2);
        var e = Engine(s, Opts(lanes: 2, command: "rotate-it", rotate: async (c, t, ct) => { Interlocked.Increment(ref ran); await Task.Delay(400, ct); return new RotateResult(0, "exit: n", false); }),
            async _ => { arrived.Signal(); arrived.Wait(TimeSpan.FromSeconds(5)); await Task.Yield(); throw new BotBlocked("429"); });
        await e.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, ran); Assert.Equal(2, e.BotBlocks); Assert.Equal(1, e.Rotates); Assert.Equal(0, e.Parks);
        Assert.Equal("pending", s.Replay(P.Prefix).Entry("a", "download")!.State); Assert.Equal("pending", s.Replay(P.Prefix).Entry("b", "download")!.State);
    }

    [Fact]
    public async Task The_real_runner_reports_the_last_line_the_exit_code_and_a_timeout()
    {
        var ok = await RotateRunner.RunAsync(OperatingSystem.IsWindows() ? "echo first& echo exit: test" : "echo first; echo exit: test", TimeSpan.FromSeconds(20), default);
        Assert.True(ok.Ok); Assert.Equal("exit: test", ok.Last);
        var bad = await RotateRunner.RunAsync(OperatingSystem.IsWindows() ? "echo nope 1>&2& exit /b 3" : "echo nope >&2; exit 3", TimeSpan.FromSeconds(20), default);
        Assert.False(bad.Ok); Assert.Equal(3, bad.ExitCode); Assert.Equal("nope", bad.Last);
        var slow = await RotateRunner.RunAsync(OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 >nul" : "sleep 30", TimeSpan.FromMilliseconds(800), default);
        Assert.True(slow.TimedOut); Assert.False(slow.Ok);
    }

    [Fact]
    public void The_counters_are_on_the_registry_record_once_a_block_was_seen()
    {
        var i = new NodeInfo { BotBlocks = 3, Rotates = 2, Parks = 1 };
        var back = NodeInfo.Parse(i.ToBytes())!;
        Assert.Equal((3, 2, 1), (back.BotBlocks!.Value, back.Rotates!.Value, back.Parks!.Value));
        Assert.DoesNotContain("BotBlocks", System.Text.Encoding.UTF8.GetString(new NodeInfo().ToBytes()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Every_network_key_round_trips_through_config_set_and_an_env_var_wins_over_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "netcfg-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(root);
        var old = Environment.GetEnvironmentVariable("INDEXNODE_CONFIG_DIR"); Environment.SetEnvironmentVariable("INDEXNODE_CONFIG_DIR", root);
        try
        {
            var d = NetworkConfig.Resolve(new NodeConfig().Network, _ => null);   // the defaults
            Assert.Null(d.RotateCommand); Assert.Equal(120, d.RotateTimeout.TotalSeconds); Assert.Equal(60, d.BotRetry.TotalSeconds); Assert.Equal(3, d.ParkAfter);
            Assert.Equal(15, d.ParkWindow.TotalMinutes); Assert.Equal(15, d.Park.TotalMinutes); Assert.Equal(60, d.Backoff.TotalMinutes);
            foreach (var (k, v) in new[] { ("network.rotate-command", "~/bin/rotate-vpn-1"), ("network.rotate-timeout", "90"), ("network.bot-retry", "30"), ("network.bot-park-after", "4"), ("network.bot-park-window", "20"), ("network.bot-park", "25"), ("network.bot-backoff", "50") })
            {
                var capture = new StringWriter(); var oldOut = Console.Out; Console.SetOut(capture);
                try { Assert.Equal(0, Commands.Config(Args.Parse(["set", k, v]))); } finally { Console.SetOut(oldOut); }
            }
            var s = NetworkConfig.Resolve(NodeConfig.Load().Network, _ => null);
            Assert.Equal("~/bin/rotate-vpn-1", s.RotateCommand); Assert.Equal(90, s.RotateTimeout.TotalSeconds); Assert.Equal(30, s.BotRetry.TotalSeconds); Assert.Equal(4, s.ParkAfter);
            Assert.Equal(20, s.ParkWindow.TotalMinutes); Assert.Equal(25, s.Park.TotalMinutes); Assert.Equal(50, s.Backoff.TotalMinutes);
            var env = new Dictionary<string, string> { ["INDEXNODE_ROTATE_COMMAND"] = "other", ["INDEXNODE_ROTATE_TIMEOUT"] = "10", ["INDEXNODE_BOT_RETRY"] = "5", ["INDEXNODE_BOT_PARK_AFTER"] = "2", ["INDEXNODE_BOT_PARK_WINDOW"] = "3", ["INDEXNODE_BOT_PARK"] = "4", ["INDEXNODE_BOT_BACKOFF"] = "6" };
            var e = NetworkConfig.Resolve(NodeConfig.Load().Network, k => env.GetValueOrDefault(k));
            Assert.Equal("other", e.RotateCommand); Assert.Equal(10, e.RotateTimeout.TotalSeconds); Assert.Equal(5, e.BotRetry.TotalSeconds); Assert.Equal(2, e.ParkAfter);
            Assert.Equal(3, e.ParkWindow.TotalMinutes); Assert.Equal(4, e.Park.TotalMinutes); Assert.Equal(6, e.Backoff.TotalMinutes);
            Assert.Throws<ArgumentException>(() => Commands.Config(Args.Parse(["set", "network.bot-park-after", "0"])));
            Assert.Throws<ArgumentException>(() => Commands.Config(Args.Parse(["set", "network.nope", "1"])));
        }
        finally { Environment.SetEnvironmentVariable("INDEXNODE_CONFIG_DIR", old); try { Directory.Delete(root, true); } catch { } }
    }
}
