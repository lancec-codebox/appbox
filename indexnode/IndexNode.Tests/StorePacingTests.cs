using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.175: the actors stage paces its reads under the node's per-minute window instead of opening the breaker, and a predecessor's missing units file is an expected absence.</summary>
public class StorePacingTests
{
    [Fact]
    public async Task Pace_returns_at_once_below_the_pace_level()
    {
        var clock = DateTimeOffset.Parse("2026-12-10T01:00:00Z");
        var m = new StoreMeter(() => clock);
        for (int i = 0; i < 10; i++) m.Before("get", "x", "site");
        var t = m.PaceAsync("test", CancellationToken.None);
        Assert.True(t.IsCompleted);
        await t;
    }

    [Fact]
    public async Task Pace_waits_while_the_window_is_full_and_goes_on_once_it_rolls()
    {
        var clock = DateTimeOffset.Parse("2026-12-10T01:00:00Z");
        var m = new StoreMeter(() => clock);
        for (int i = 0; i < m.Limits.WarnPerMin; i++) m.Before("get", "x", "site");
        Assert.False(m.Tripped);
        using var cts = new CancellationTokenSource();
        var t = m.PaceAsync("test", cts.Token);
        await Task.Delay(200);
        Assert.False(t.IsCompleted);   // full window: it waits, it does not throw or trip
        clock = clock.AddSeconds(61);  // the window rolls past those ops
        await t.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(m.Tripped);
    }

    [Fact]
    public void Expected_absent_404_is_not_a_failure()
    {
        var m = new StoreMeter();
        using (StoreMeter.ExpectAbsent()) for (int i = 0; i < 150; i++) { m.Before("get", "u", "site"); m.Failed("site", "get", "u", 404); }
        Assert.Equal(0, m.TotalFailed);
        using (StoreMeter.ExpectPresent()) { m.Before("get", "v", "site"); m.Failed("site", "get", "v", 404); }
        Assert.Equal(1, m.TotalFailed);   // a read the caller marked required stays a failure
        m.Before("get", "w", "site"); m.Failed("site", "get", "w", 404);
        Assert.Equal(1, m.TotalFailed);   // 0.13.212: an unmarked get 404 is an expected miss
    }
}
