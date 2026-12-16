namespace IndexNode;

public static class StatusLines
{
    /// <summary>0.13.212: the exit counters of a node's registry record, as printable lines (status --node, fleet list --verbose).</summary>
    public static IEnumerable<string> Counters(ExitCounters c)
    {
        yield return $"counters: up {c.UptimeMinutes} min; samples {c.Samples}, downloads {c.Downloads}, duplicates {c.Duplicates}, transients {c.Transients}, paused {c.Paused}, permanent failures {c.PermanentFailures}";
        yield return $"  bot blocks {c.BotBlocks}, rotates {c.Rotates}, parks {c.Parks} ({c.ParkMinutes:0.#} min{(c.LastPark != null ? ", last " + c.LastPark : "")}); raced {c.Raced}, retried {c.Retried}";
        if (c.FailedByKind is { Count: > 0 } fk) yield return "  by kind: " + string.Join(", ", fk.OrderByDescending(k => k.Value).Select(k => $"{k.Key} x{k.Value}"));
        foreach (var h in c.StepHalts ?? []) yield return $"  step halt {h.At} {h.Stage} {h.Ops}/{h.Limit}: {h.TopSites}";
        foreach (var b in c.BreakerTrips ?? []) yield return $"  breaker {b.Kind} {b.OpenedAt} -> {b.ClosedAt ?? "open"}: {(b.Reason?.Length > 160 ? b.Reason[..160] + "..." : b.Reason)}";
        if (c.AggStats is { Count: > 0 } ag) yield return "  aggregate: " + string.Join(" ", ag.Select(k => $"{k.Key}={k.Value}"));
    }

    /// <summary>The status line of the media table SAS: whether it is configured and when it expires.</summary>
    public static string MediaTable(string? sas, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(sas)) return "media table: not configured (per-upload facts stay in video.json and the aggregate; config set-media-table-sas <url>)";
        var e = RestMediaTable.Expiry(sas);
        if (e == null) return "media table: configured (the SAS has no expiry field)";
        var left = e.Value - now;
        return $"media table: SAS expires {e.Value:yyyy-MM-dd HH:mm}Z ({(left <= TimeSpan.Zero ? "EXPIRED" : left.TotalDays >= 1 ? $"in {left.TotalDays:0} days" : $"in {left.TotalHours:0} hours")})";
    }
}
