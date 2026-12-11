using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode clip dry-run|write-sample|search|text-model`: the clip segments from a shell (2026-12-10).
///   dry-run &lt;upload&gt;... [--clip-prefix P] [--from-test]      what the real writer would write and where, from the current block lists (reads only; nothing is written)
///   write-sample &lt;upload&gt;... --clip-prefix index-test/...     the real writer, refused unless the prefix is under index-test/; no clip.json marker is written
///   search "&lt;text&gt;" [--clip-prefix P] [--k 20] [--per-drama 0] [--exact-local]   the same search the check server runs, from here (the text tower runs on this CPU)
///   text-model                                         downloads the text tower (2 GB) from the store's model folder
/// The vectors of dry-run and write-sample come from the owner's 104-drama test (index-test/clip-metaclip2/vec/) with --from-test; without it, from a local folder of the clip dev command (--dir).
/// </summary>
public static class ClipCommand
{
    public const string TestPrefix = "index-test/clip-segments/";

    public static async Task<int> RunAsync(Args a)
    {
        var sub = a.Positional.FirstOrDefault() ?? throw new ArgumentException("clip dry-run|write-sample|search|text-model");
        var cfg = NodeConfig.Load(); var http = Commands.NewHttp();
        var store = new RestStore(http, Environment.GetEnvironmentVariable("INDEXNODE_STORE_SAS") ?? cfg.Sas);
        var paths = new Paths(a.Get("store-prefix") ?? "index/");
        var prefix = a.Get("clip-prefix") ?? ClipSegmentLayout.DefaultPrefix(paths);
        var layout = new ClipSegmentLayout(prefix, a.Get("segments") is { } sg ? int.Parse(sg) : ClipSegmentLayout.DefaultSegments);
        var ids = a.Positional.Skip(1).ToList();
        switch (sub)
        {
            case "text-model":
            {
                var (m, t) = await ClipTextEncoder.EnsureLocalAsync(store, a.Get("model-prefix") ?? ClipTextEncoder.TestModelPrefix, default);
                Console.WriteLine($"text tower: {m} ({new FileInfo(m).Length / 1048576.0:0} MB), tokenizer {t}");
                return 0;
            }
            case "dry-run":
            case "write-sample":
            {
                bool write = sub == "write-sample";
                if (write && !layout.Prefix.StartsWith("index-test/", StringComparison.Ordinal)) throw new ArgumentException("write-sample writes only under index-test/ (the step itself writes index/clip/)");
                if (ids.Count == 0) throw new ArgumentException("name the uploads");
                long version = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); var total = new ClipWriteStats(); var report = new JsonArray(); var writer = new ClipSegmentWriter(store, layout);
                foreach (var id in ids)
                {
                    var (f16, frames) = await LoadTestVectorsAsync(store, a.Get("test-prefix") ?? "index-test/clip-metaclip2/", id);
                    if (!write) { report.Add(await ClipStep.DryRunAsync(store, paths, id, frames, f16, layout, version, default)); continue; }
                    var b = ClipStep.Build(id, frames, f16, version, layout);
                    await writer.PutAsync(id, b.Vectors, b.Codes, version, default);
                    report.Add(new JsonObject { ["upload"] = id, ["frames"] = frames.Count, ["segment"] = layout.SegmentOf(id), ["vectorsBytes"] = b.Vectors.Length, ["codesBytes"] = b.Codes.Length, ["blockId"] = b.Marker.BlockId });
                }
                Console.WriteLine(new JsonObject { ["mode"] = write ? "written" : "dry run: nothing written", ["prefix"] = layout.Prefix, ["segments"] = layout.Segments, ["dramas"] = report, ["writerStats"] = write ? writer.Stats.ToString() : null }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            case "search":
            {
                var q = string.Join(' ', ids); if (q.Length == 0) throw new ArgumentException("clip search \"<text>\"");
                var enc = new ClipTextEncoder(store, a.Get("threads") is { } t ? int.Parse(t) : Math.Max(1, Environment.ProcessorCount / 2), a.Get("model-prefix") ?? ClipTextEncoder.TestModelPrefix);
                var s = new ClipSegmentSearch(store, layout, enc.EmbedAsync);
                var res = await s.SearchAsync(q, a.Get("k") is { } k ? int.Parse(k) : 20, a.Get("per-drama") is { } pd ? int.Parse(pd) : 0, default, a.Get("rerank") is { } rr ? int.Parse(rr) : null);
                foreach (var h in res["hits"]!.AsArray()) Console.WriteLine($"{(string)h!["upload"]!}  {(string)h["timestamp"]!}  {(double)h["score"]!:F4}  {(string)h["url"]!}");
                Console.WriteLine(res["timings"]!.ToJsonString());
                return 0;
            }
            default: throw new ArgumentException("clip dry-run|write-sample|search|text-model");
        }
    }

    /// <summary>The owner's test vectors of one drama (vec/&lt;id&gt;.f16 and vec/&lt;id&gt;.json: rows [t, chunk, off, len]).</summary>
    public static async Task<(byte[] F16, List<ClipFrame> Frames)> LoadTestVectorsAsync(IStore store, string testPrefix, string id)
    {
        var f16 = (await store.GetAsync(testPrefix + $"vec/{id}.f16", default))?.Data ?? throw new FileNotFoundException($"{testPrefix}vec/{id}.f16");
        var js = (await store.GetAsync(testPrefix + $"vec/{id}.json", default))?.Data ?? throw new FileNotFoundException($"{testPrefix}vec/{id}.json");
        var rows = JsonNode.Parse(Encoding.UTF8.GetString(js))!["rows"]!.AsArray();
        var frames = rows.Select(r => new ClipFrame((float)(double)r![0]!, uint.Parse((string)r[1]!), (uint)(long)r[2]!, (uint)(long)r[3]!)).ToList();
        if (f16.Length != frames.Count * Clip.Dim * 2) throw new InvalidDataException($"{id}: {f16.Length / (Clip.Dim * 2)} vectors, {frames.Count} frame rows");
        return (f16, frames);
    }
}
