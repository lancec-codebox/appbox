namespace IndexNode;

/// <summary>
/// `indexnode sources recount --dry-run | --yes [--min-priority N] [--only-missing]`: one-off recount of every source's waiting counts (see <see cref="SourceRecount"/>). Loads the full, processing and work queues read-only,
/// reads each source's members (one query) and, with --yes, merges cWaiting/cUnknown/cShort/countsAt on the source row (one op). At most about 150 store ops a minute. --dry-run does the reads and prints the same totals, writes nothing.
/// The server loads the kept tallies from the rows only at its start, so a restart (the rollout) follows a recount.
/// </summary>
public static class SourceRecountCommand
{
    public const string Usage = "sources recount --dry-run | --yes [--min-priority N] [--only-missing]   (one-off; paced to ~150 store ops/min; the server loads the kept tallies from the rows only at start, so restart it after a recount)";

    public static async Task<int> RunAsync(Args a, IStore store, Paths paths)
    {
        bool yes = a.Has("yes"), dry = a.Has("dry-run"); if (yes == dry) throw new ArgumentException(Usage);
        using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); }; var ct = cts.Token;
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("no media table is configured for this store");
        int? minPri = a.Get("min-priority") is { } mp ? int.Parse(mp) : null;
        var root = await JobQueue.ResolveAsync(store, paths, ct); if (root.IsLegacyLayout) throw new InvalidOperationException("the queue is not split: there is no full download queue");
        var full = await JobQueue.OpenAsync(store, paths, "recount", true, ct, readOnly: true);
        var proc = await JobQueue.OpenAsync(store, paths, "recount", false, ct, readOnly: true);
        var work = new JobQueue(store, root.DownloadWork, "recount") { ReadOnly = true }; await work.LoadAsync(ct);
        long ops0 = StoreMeter.Current.Total; long mine = 0;
        var pacer = new OpPacer(() => mine, () => 150, 1.0);
        var res = await SourceRecount.RunAsync(table, full, proc, work, yes, minPri, a.Has("only-missing"), pacer, Console.WriteLine, Protocol.Utc(DateTimeOffset.UtcNow), ct);
        foreach (var l in SourceRecount.Lines(res)) Console.WriteLine(l);
        Console.WriteLine($"store ops by the meter, whole command (queue loads included): {StoreMeter.Current.Total - ops0}");
        return res.Failed == 0 ? 0 : 1;
    }

    /// <summary>The table, with the pacer's count kept (the meter also counts the queue loads).</summary>
    sealed class CountingTable(IMediaTable t, Action tick) : IMediaTable
    {
        public Task MergeAsync(string p, string r, System.Text.Json.Nodes.JsonObject props, CancellationToken ct) => t.MergeAsync(p, r, props, ct);
        public Task InsertOrMergeAsync(string p, string r, System.Text.Json.Nodes.JsonObject props, CancellationToken ct) => t.InsertOrMergeAsync(p, r, props, ct);
        public Task BatchInsertOrMergeAsync(string p, IReadOnlyList<(string RowKey, System.Text.Json.Nodes.JsonObject Props)> rows, CancellationToken ct) => t.BatchInsertOrMergeAsync(p, rows, ct);
        public Task<TableRow?> GetAsync(string p, string r, IReadOnlyCollection<string>? s, CancellationToken ct) => t.GetAsync(p, r, s, ct);
        public Task<List<TableRow>> QueryAsync(string? f, IReadOnlyCollection<string>? s, CancellationToken ct) => t.QueryAsync(f, s, ct);
    }
}
