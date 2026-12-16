namespace IndexNode;

/// <summary>0.13.0: storage operations (requests) of this node by kind, so the cost of finding work shows in status: reads, writes and lists per minute over the last five minutes.</summary>
public sealed class OpCounter
{
    public static OpCounter Current { get; } = new();
    public const int WindowMinutes = 5;
    private readonly object gate = new();
    private readonly long[] reads = new long[WindowMinutes], writes = new long[WindowMinutes], lists = new long[WindowMinutes];
    private long bucket;   // minute number of the newest bucket
    private long totalReads, totalWrites, totalLists;
    private readonly Func<DateTimeOffset> now;
    public OpCounter(Func<DateTimeOffset>? clock = null) { now = clock ?? (() => DateTimeOffset.UtcNow); bucket = Minute(); }
    private long Minute() => now().ToUnixTimeSeconds() / 60;

    private void Roll()
    {
        var m = Minute();
        for (long b = bucket + 1; b <= m && b <= bucket + WindowMinutes; b++) { int i = (int)(b % WindowMinutes); reads[i] = writes[i] = lists[i] = 0; }
        bucket = m;
    }

    public void Read() { lock (gate) { Roll(); reads[(int)(bucket % WindowMinutes)]++; totalReads++; } }
    public void Write() { lock (gate) { Roll(); writes[(int)(bucket % WindowMinutes)]++; totalWrites++; } }
    public void List() { lock (gate) { Roll(); lists[(int)(bucket % WindowMinutes)]++; totalLists++; } }

    /// <summary>Per-minute rates over the last five minutes (fewer when the node is younger) and the totals since start.</summary>
    public OpsReport Snapshot(DateTimeOffset? startedAt = null)
    {
        lock (gate)
        {
            Roll();
            double minutes = Math.Clamp(startedAt == null ? WindowMinutes : (now() - startedAt.Value).TotalMinutes, 1, WindowMinutes);
            return new OpsReport { ReadsPerMin = Math.Round(reads.Sum() / minutes, 1), WritesPerMin = Math.Round(writes.Sum() / minutes, 1), ListsPerMin = Math.Round(lists.Sum() / minutes, 1), Reads = totalReads, Writes = totalWrites, Lists = totalLists };
        }
    }
}

public sealed class OpsReport
{
    public double ReadsPerMin { get; set; }
    public double WritesPerMin { get; set; }
    public double ListsPerMin { get; set; }
    public long Reads { get; set; }
    public long Writes { get; set; }
    public long Lists { get; set; }
    /// <summary>0.13.18: the node's top call sites by count (site, op, count, failed) and the failures in total.</summary>
    public List<string>? TopSites { get; set; }
    public long Failed { get; set; }
    /// <summary>0.13.22: conditional reads answered 304 (successes, not in <see cref="Failed"/>).</summary>
    public long NotModified { get; set; }
    /// <summary>Any trip (a step halt or the rate / ops breaker). BREAKER OPEN in status is only <see cref="RateTripped"/>.</summary>
    public bool Tripped { get; set; }
    /// <summary>0.13.212: the rate, ops-per-minute or raced breaker is open (status: BREAKER OPEN).</summary>
    public bool RateTripped { get; set; }
    /// <summary>0.13.212: a per-step halt is running (status: STEP HALT (stage ops/limit, until time)).</summary>
    public StepHaltInfo? StepHalt { get; set; }
    /// <summary>0.13.212: lost optimistic races (op?412 and claim-race ?409), expected and not in <see cref="Failed"/>.</summary>
    public long Raced { get; set; }
    /// <summary>0.13.212: requests sent again after a 5xx, 429 or a failed Put Block (not counted as ops again).</summary>
    public long Retried { get; set; }
    public override string ToString() => $"{ReadsPerMin:0.#} reads/min, {WritesPerMin:0.#} writes/min, {ListsPerMin:0.#} lists/min";
}


/// <summary>0.13.212: finished jobs of this process by stage and outcome (done, duplicate, transient, paused, permanent, bot, ...), for the registry record's exit counters.</summary>
public sealed class FinishedCounts
{
    readonly object gate = new(); readonly Dictionary<string, Dictionary<string, int>> byStage = new(StringComparer.Ordinal);
    public void Note(string stage, string outcome) { lock (gate) { if (!byStage.TryGetValue(stage, out var m)) byStage[stage] = m = new(StringComparer.Ordinal); m[outcome] = m.GetValueOrDefault(outcome) + 1; } }
    public Dictionary<string, Dictionary<string, int>> ByStage() { lock (gate) return byStage.ToDictionary(k => k.Key, k => new Dictionary<string, int>(k.Value)); }
    int Sum(Func<string, string, bool> pick) { lock (gate) return byStage.Sum(s => s.Value.Where(o => pick(s.Key, o.Key)).Sum(o => o.Value)); }
    public int Samples => Sum((s, o) => s == "sample" && o == "Done");
    public int Downloads => Sum((s, o) => s == "download" && o == "Done");
    public int Duplicates => Sum((s, o) => o == "Duplicate");
    public int Transients => Sum((s, o) => o == "Transient");
    public int Paused => Sum((s, o) => o == "Paused");
    public int PermanentFailures => Sum((s, o) => o == "Permanent");
}

/// <summary>0.13.212: what a process reports about itself at exit (and every heartbeat) so a round can be analysed without its log. Always written, not only after a bot block.</summary>
public sealed class ExitCounters
{
    public int Samples { get; set; }
    public int Downloads { get; set; }
    public int Duplicates { get; set; }
    public int Transients { get; set; }
    public int Paused { get; set; }
    public int PermanentFailures { get; set; }
    /// <summary>Finished jobs by stage, then outcome.</summary>
    public Dictionary<string, Dictionary<string, int>>? ByStage { get; set; }
    public int BotBlocks { get; set; }
    public int Rotates { get; set; }
    public int Parks { get; set; }
    public double ParkMinutes { get; set; }
    public string? LastPark { get; set; }
    /// <summary>"op!status" (real failures) and "op?status" (expected misses and lost races) to count.</summary>
    public Dictionary<string, long>? FailedByKind { get; set; }
    public long Raced { get; set; }
    public long Retried { get; set; }
    public List<StepHaltRecord>? StepHalts { get; set; }
    public List<BreakerTripRecord>? BreakerTrips { get; set; }
    /// <summary>VideoAggregate.Stats.Describe(), as numbers.</summary>
    public Dictionary<string, long>? AggStats { get; set; }
    public int UptimeMinutes { get; set; }
}
