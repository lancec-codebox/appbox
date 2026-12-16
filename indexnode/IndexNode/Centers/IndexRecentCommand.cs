using System.Text.Json;

namespace IndexNode;

/// <summary>`indexnode index recent [--top 100] [--since <date>] [--by-source] [--json]` (read-only): the newest uploads that entered the search index, from the published catalog (see <see cref="IndexRecent"/>).</summary>
public static class IndexRecentCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() != "recent") throw new ArgumentException("index recent [--top 100] [--since <date>] [--by-source] [--json]");
        int top = a.Get("top") is { } tp ? int.Parse(tp) : 100; var since = IndexRecent.ParseSince(a.Get("since"));
        var (cfg, store, paths, http) = Commands.Open(a);
        var cache = new RecentCache(TimeSpan.Zero);
        var snap = await cache.GetAsync(store, paths, default) ?? throw new InvalidOperationException("no search index published");
        var full = await JobQueue.OpenAsync(store, paths, "cli", true, default); var proc = await JobQueue.OpenAsync(store, paths, "cli", false, default);   // the download queue (sources live there) and the processing queue, read-only here
        bool by = a.Has("by-source");
        var (rows, info) = await IndexRecent.OfAsync(snap, full, proc, MediaTables.For(store), cache.Memo, since, top, default);   // --by-source groups the same rows (the newest --top, or all since --since with --top 0)
        Console.WriteLine($"search index v{snap.Catalog.Version}: {snap.Catalog.Uploads.Count(u => u.State == Catalog.Processed)} indexed uploads{(since != null ? "; entered since " + since : "")}; time = when the group step processed it (the catalog has none)");
        if (by)
        {
            var g = IndexRecent.BySource(rows, info);
            if (a.Has("json")) { Console.WriteLine(JsonSerializer.Serialize(g, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })); return 0; }
            foreach (var s in g) Console.WriteLine(IndexRecent.Line(s));
            Console.WriteLine($"{g.Count} source(s), {rows.Count} upload(s)");
            return 0;
        }
        if (a.Has("json")) { Console.WriteLine(JsonSerializer.Serialize(rows, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })); return 0; }
        foreach (var r in rows) Console.WriteLine(IndexRecent.Line(r));
        Console.WriteLine($"{rows.Count} upload(s), {rows.Count(r => r.NewDrama)} new drama(s), {rows.Count(r => !r.NewDrama)} further copies");
        return 0;
    }
}
