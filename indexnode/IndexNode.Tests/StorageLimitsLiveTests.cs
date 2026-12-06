namespace IndexNode.Tests;

/// <summary>0.13.155: store-op limits set in control.json apply live (owner, 2026-12-05: "I thought we were able to set these caps in config rather than having to restart the nodes every time").</summary>
public class StorageLimitsLiveTests
{
    static readonly Paths P = new("index/");
    static StoreMeter Meter(int perLane = 10, int lanes = 2)
    {
        var m = new StoreMeter { Limits = new StorageLimits { MaxPerMinPerLane = perLane, MaxPerStep = 25, MaxFailuresPerMin = 100 } };
        m.SetLanes(lanes); return m;
    }

    [Fact]
    public void A_node_wide_cap_is_split_over_the_lanes_and_lanes_set_later_split_it_again()
    {
        var m = new StoreMeter { Limits = new StorageLimits { MaxPerMinPerLane = 200 } };
        m.ApplyControl(new StorageLimitsControl { MaxPerMin = 1000 }, null);
        Assert.Equal(1000, m.Limits.MaxPerMin);
        m.SetLanes(2);   // the engine sets its lanes after the first control read
        Assert.Equal(1000, m.Limits.MaxPerMin); Assert.Equal(500, m.Limits.MaxPerMinPerLane); Assert.Equal(750, m.Limits.WarnPerMin);
    }

    [Fact]
    public void The_node_entry_wins_per_field_and_removing_both_goes_back_to_the_config()
    {
        var m = Meter();
        var cfgActors = m.Limits.StepLimitFor("actors");
        m.ApplyControl(new StorageLimitsControl { MaxPerMin = 1000, MaxPerStep = 40, Steps = new() { ["actors"] = 600, ["group"] = 300 } },
                       new StorageLimitsControl { MaxPerMin = 2000, Steps = new() { ["group"] = 500 } });
        Assert.Equal(2000, m.Limits.MaxPerMin); Assert.Equal(40, m.Limits.MaxPerStep);
        Assert.Equal(600, m.Limits.StepLimitFor("actors")); Assert.Equal(500, m.Limits.StepLimitFor("group"));
        Assert.Equal(400, m.Limits.StepLimitFor("search-index"));   // untouched defaults stay
        m.ApplyControl(null, null);
        Assert.Equal(20, m.Limits.MaxPerMin); Assert.Equal(25, m.Limits.MaxPerStep); Assert.Equal(cfgActors, m.Limits.StepLimitFor("actors"));
    }

    [Fact]
    public void A_configured_warning_level_is_kept_unless_control_sets_a_cap()
    {
        var m = new StoreMeter { Limits = new StorageLimits { MaxPerMinPerLane = 500, Lanes = 2, WarnPerMin = 800 } };
        m.ApplyControl(new StorageLimitsControl { MaxPerStep = 50 }, null); Assert.Equal(800, m.Limits.WarnPerMin);
        m.ApplyControl(new StorageLimitsControl { MaxPerMin = 2000 }, null); Assert.Equal(1500, m.Limits.WarnPerMin);
        m.ApplyControl(new StorageLimitsControl { MaxPerMin = 2000, WarnPerMin = 1900 }, null); Assert.Equal(1900, m.Limits.WarnPerMin);
    }

    [Fact]
    public async Task A_raised_cap_stops_the_breaker_opening_without_a_restart()
    {
        var m = Meter(perLane: 5, lanes: 1); var s = new MeteredStore(new FakeStore(), m);
        for (int i = 0; i < 4; i++) await s.PutAsync("a" + i, [1], null, null, false, default);
        m.ApplyControl(new StorageLimitsControl { MaxPerMin = 100 }, null);
        for (int i = 0; i < 20; i++) await s.PutAsync("b" + i, [1], null, null, false, default);
        Assert.False(m.Tripped);
        m.ApplyControl(null, null);   // back to 5 a minute: the next op opens the breaker and the one after it is refused
        await s.PutAsync("c", [1], null, null, false, default); Assert.True(m.Tripped);
        await Assert.ThrowsAsync<StorageBudgetExceeded>(() => s.PutAsync("d", [1], null, null, false, default));
    }

    [Fact]
    public async Task The_command_writes_control_json_and_a_watcher_reads_it_for_the_right_node()
    {
        var f = new FakeStore();
        await ControlWatcher.SetStorageLimitAsync(f, P, "max-per-min", "1000", null, "t", default);
        await ControlWatcher.SetStorageLimitAsync(f, P, "step.actors", "600", "ddindex-t4-*", "t", default);
        await ControlWatcher.SetStorageLimitAsync(f, P, "step.group", "700", "ddindex-t4-3", "t", default);
        var w = new ControlWatcher(f, P); await w.RefreshAsync(default, force: true);
        var (all, t1) = w.Current.StorageFor("ddindex-t4-1-ab12cd", "ddindex-t4-1");
        Assert.Equal(1000, all!.MaxPerMin); Assert.Equal(600, t1!.Steps!["actors"]);
        var (_, t3) = w.Current.StorageFor("x-1", "ddindex-t4-3"); Assert.Equal(700, t3!.Steps!["group"]); Assert.False(t3.Steps.ContainsKey("actors"));   // an exact entry wins over the prefix
        var (_, other) = w.Current.StorageFor("proc-38-zz", "proc-38"); Assert.Null(other);
        // off removes the field, and an emptied node entry goes
        await ControlWatcher.SetStorageLimitAsync(f, P, "step.group", "off", "ddindex-t4-3", "t", default);
        var c = ControlFile.Parse((await f.GetAsync(P.Control, default))!.Data);
        Assert.False(c.Nodes!.ContainsKey("ddindex-t4-3")); Assert.True(c.Nodes.ContainsKey("ddindex-t4-*"));
        await Assert.ThrowsAsync<ArgumentException>(() => ControlWatcher.SetStorageLimitAsync(f, P, "max-per-hour", "5", null, "t", default));
        await Assert.ThrowsAsync<ArgumentException>(() => ControlWatcher.SetStorageLimitAsync(f, P, "max-per-min", "0", null, "t", default));
    }

    [Fact]
    public void Other_control_fields_survive_and_old_files_parse()
    {
        var c = ControlFile.Parse("""{"v":1,"mode":"run","storage":"stop","nodes":{"n1":{"budget":5}}}"""u8.ToArray());
        Assert.Null(c.StorageLimits); Assert.True(c.StorageStopped);
        var (all, mine) = c.StorageFor("n1", "n1"); Assert.Null(all); Assert.Null(mine);
        c.StorageLimits = new StorageLimitsControl { MaxPerMin = 900 };
        var back = ControlFile.Parse(c.ToBytes());
        Assert.Equal(900, back.StorageLimits!.MaxPerMin); Assert.Equal(5, back.Nodes!["n1"].Budget); Assert.True(back.StorageStopped);
        Assert.Contains("\"storageLimits\"", System.Text.Encoding.UTF8.GetString(c.ToBytes()));
    }
}
