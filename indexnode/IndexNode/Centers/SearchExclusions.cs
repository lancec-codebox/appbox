using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.164 (owner 2026-12-07: "a write to Azure Table and an exclusion that gets applied when the index scans"): the uploads left out of /v1/search, /v1/actors/search and /v1/actors/{actor}, and named
/// by the search export ("removed"). An upload is excluded when its row in the videos table has searchExcluded true (the phone's Mark AI, POST /v1/search/exclude) or aiVerdict "ai" (the Review tab,
/// `ai review`, the CLI: no change to those paths). Nothing is deleted; /v1/check and /v1/precheck do not look at this; /v1/frames and /v1/actors/shots still serve an excluded upload by id.
/// Reads: ONE filtered query of the table when the server sees an index version it has not loaded the set for (the start, then each new version); a mark or undo through this server updates the set in memory. No periodic reads.
/// Writes: one Merge Entity per upload (searchExcluded, searchExcludedBy, searchExcludedAt, searchExcludedReason); undo is the same merge with searchExcluded false.
/// </summary>
public sealed class SearchExclusions
{
    public const string Field = "searchExcluded", By = "searchExcludedBy", At = "searchExcludedAt", Reason = "searchExcludedReason";
    public const string Filter = "PartitionKey eq 'upload' and (searchExcluded eq true or aiVerdict eq 'ai')";
    readonly ConcurrentDictionary<string, bool> set = new(StringComparer.Ordinal);
    readonly SemaphoreSlim gate = new(1, 1);
    int loadedFor = int.MinValue;
    public int Queries { get; private set; }
    /// <summary>2026-12-16: the excluded ids (an estimate of 90 B each).</summary>
    public MemoryHolder MemoryHolder() => new("search-exclusions", set.Count * 90L, set.Count, false);

    /// <summary>The set for this index version: one query the first time a version is seen (a failed query is retried at the next call; until one succeeds the set is what it was). No table: empty.</summary>
    public async Task RefreshAsync(IStore store, int version, CancellationToken ct)
    {
        if (Volatile.Read(ref loadedFor) == version || MediaTables.For(store) is not { } table) return;
        await gate.WaitAsync(ct);
        try
        {
            if (loadedFor == version) return;
            var rows = await table.QueryAsync(Filter, [Field, "aiVerdict"], ct); Queries++;
            var now = rows.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
            foreach (var k in set.Keys) if (!now.Contains(k)) set.TryRemove(k, out _);
            foreach (var k in now) set[k] = true;
            loadedFor = version;
            Log.Info($"serve: {set.Count} upload(s) excluded from search (index v{version}, one table query)");
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info($"serve: search exclusions not read ({Redact.Sas(e.Message)}); trying again at the next request"); }
        finally { gate.Release(); }
    }

    public bool Contains(string upload) => set.ContainsKey(upload);
    /// <summary>The filter the scans apply; null when nothing is excluded.</summary>
    public Func<string, bool>? Skip() => set.IsEmpty ? null : Contains;
    public List<string> All() => set.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();

    /// <summary>The mark (exclude) or its undo on each upload, in order: one Merge Entity each. Stops at the first failure and throws it (with what was written before it). No table: an error.</summary>
    public async Task<List<string>> SetAsync(IStore store, IReadOnlyList<string> uploads, bool exclude, string by, string? reason, CancellationToken ct)
    {
        var table = MediaTables.For(store) ?? throw new InvalidOperationException("this server has no videos table attached: nothing can be marked");
        var done = new List<string>();
        // the refresh's gate: a query that started before this mark cannot apply its older answer over it
        await gate.WaitAsync(ct);
        try
        {
            foreach (var id in uploads)
            {
                try { await table.MergeAsync(MediaTables.Upload, id, new JsonObject { [Field] = exclude, [By] = by, [At] = Protocol.NowUtc(), [Reason] = reason ?? "" }, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { throw new PartialWriteException(done, e); }
                if (exclude) set[id] = true; else set.TryRemove(id, out _);
                done.Add(id);
            }
        }
        finally { gate.Release(); }
        return done;
    }

    /// <summary>A table write failed part-way: the uploads written before it are in <see cref="Written"/>.</summary>
    public sealed class PartialWriteException(List<string> written, Exception inner) : Exception(inner.Message, inner) { public List<string> Written { get; } = written; }

    /// <summary>The drama of an upload as the catalog has it (groupId) and every upload of it, the given one first. No drama: only that upload.</summary>
    public static (string? Drama, List<string> Uploads) DramaOf(Catalog? cat, string upload)
    {
        if (cat?.Find(upload)?.GroupId is not { Length: > 0 } g) return (null, [upload]);
        var ids = cat.Uploads.Where(u => u.GroupId == g && u.Id != upload).Select(u => u.Id).Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal).ToList();
        ids.Insert(0, upload);
        return (g, ids);
    }
}
