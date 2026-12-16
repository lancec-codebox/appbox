using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>2026-12-16: one big in-process holder as /v1/health lists it. <c>Bytes</c> comes from a counter or an array length the holder keeps (never a walk of the object graph); <c>Exact</c> is false when it is
/// items times a typical size (an estimate).</summary>
public readonly record struct MemoryHolder(string Name, long Bytes, long Items, bool Exact = true)
{
    public JsonObject ToJson() => new() { ["name"] = Name, ["bytes"] = Bytes, ["items"] = Items, ["exact"] = Exact };
}

/// <summary>2026-12-16: the <c>memory</c> block of /v1/health: the GC's numbers, the process's working set, and the holders' sizes next to each other.</summary>
public static class MemoryReport
{
    public static long Bytes(byte[]? a) => a?.LongLength ?? 0;
    public static long Bytes(float[]? a) => (a?.LongLength ?? 0) * 4;
    public static long Bytes(int[]? a) => (a?.LongLength ?? 0) * 4;

    public static JsonObject Build(IEnumerable<MemoryHolder> holders, long peakWorkingSetBytes = 0)
    {
        var info = GC.GetGCMemoryInfo(); var ps = System.Diagnostics.Process.GetCurrentProcess();
        long ws = ps.WorkingSet64, total = GC.GetTotalMemory(false);
        var list = holders.OrderByDescending(h => h.Bytes).ToList(); long held = list.Sum(h => h.Bytes);
        var gens = new JsonArray(); var names = new[] { "gen0", "gen1", "gen2", "loh", "poh" };
        for (int i = 0; i < info.GenerationInfo.Length && i < names.Length; i++) gens.Add(new JsonObject { ["gen"] = names[i], ["sizeAfterBytes"] = info.GenerationInfo[i].SizeAfterBytes, ["fragmentationAfterBytes"] = info.GenerationInfo[i].FragmentationAfterBytes });
        return new JsonObject
        {
            ["gcTotalBytes"] = total,
            ["gc"] = new JsonObject
            {
                ["heapSizeBytes"] = info.HeapSizeBytes, ["fragmentedBytes"] = info.FragmentedBytes, ["committedBytes"] = info.TotalCommittedBytes, ["promotedBytes"] = info.PromotedBytes,
                ["totalAvailableMemoryBytes"] = info.TotalAvailableMemoryBytes, ["highMemoryLoadThresholdBytes"] = info.HighMemoryLoadThresholdBytes, ["memoryLoadBytes"] = info.MemoryLoadBytes,
                ["gen0Collections"] = GC.CollectionCount(0), ["gen1Collections"] = GC.CollectionCount(1), ["gen2Collections"] = GC.CollectionCount(2), ["generations"] = gens,
                ["lastIndex"] = info.Index, ["lastGeneration"] = info.Generation, ["lastCompacted"] = info.Compacted, ["lastPinnedObjects"] = info.PinnedObjectsCount,
            },
            ["workingSetBytes"] = ws, ["peakWorkingSetBytes"] = Math.Max(peakWorkingSetBytes, SafePeak(ps)), ["privateBytes"] = ps.PrivateMemorySize64,
            ["unmanagedEstimateBytes"] = Math.Max(0, ws - info.TotalCommittedBytes),
            ["lastFullGc"] = LastFull(),
            ["holders"] = new JsonArray(list.Select(h => (JsonNode?)h.ToJson()).ToArray()),
            ["holdersBytes"] = held, ["unaccountedManagedBytes"] = total - held,
        };
    }
    /// <summary>2026-12-16: the heap as the last full blocking GC left it (what was live then; gcTotal minus this is garbage waiting for the next gen2, mostly dead LOH arrays). Null before the first.</summary>
    static JsonObject? LastFull()
    {
        var f = GC.GetGCMemoryInfo(GCKind.FullBlocking); if (f.Index == 0) return null;
        var gens = new JsonArray(); var names = new[] { "gen0", "gen1", "gen2", "loh", "poh" };
        for (int k = 0; k < f.GenerationInfo.Length && k < names.Length; k++) gens.Add(new JsonObject { ["gen"] = names[k], ["sizeAfterBytes"] = f.GenerationInfo[k].SizeAfterBytes });
        return new JsonObject { ["index"] = f.Index, ["heapSizeBytes"] = f.HeapSizeBytes, ["fragmentedBytes"] = f.FragmentedBytes, ["promotedBytes"] = f.PromotedBytes, ["compacted"] = f.Compacted, ["generations"] = gens };
    }
    static long SafePeak(System.Diagnostics.Process p) { try { return p.PeakWorkingSet64; } catch { return 0; } }
}
