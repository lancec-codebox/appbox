using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// <c>indexnode describe leads --job &lt;id&gt;[,&lt;id&gt;...] | --ids-file &lt;file&gt; | --scan N [--out &lt;folder&gt;]</c> (2026-12-12): the leads step alone, for the sample before release. Reads each upload's comments.zip
/// and video.json (the store is read only: a write throws), writes only under <c>--out</c> (one folder per upload: comments.all.json, leads.json, calls.jsonl, sample.json) and prints one JSON line per upload:
/// what the pattern filter caught (the comments it kept and the actor names on their role lines) and what the leads step returned (names, cited comments, dropped-as-uncited, tokens).
/// </summary>
public static class LeadsCommand
{
    public static async Task<int> RunAsync(Args a)
    {
        const string use = "describe leads (--job <id>[,<id>...] | --ids-file <file> | --scan N [--skip K]) --out <folder> [--writer-model ..] [--copilot ..]   (read only on the store; writes only under --out)";
        var outRoot = a.Get("out") ?? throw new ArgumentException(use);
        var (cfg, _, paths, http) = Commands.Open(a); using var _h = http;
        var ai = AiConfig.Resolve(cfg.Ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        var rc = DescribeRunConfig.Resolve(cfg.DescribeRun, ai, k => a.Get(k), Environment.GetEnvironmentVariable);
        Console.WriteLine("describe leads: " + rc.Describe());
        if (string.IsNullOrEmpty(cfg.Sas)) throw new InvalidOperationException("no SAS: run 'indexnode config set-sas <url>' or set INDEXNODE_SAS_URL");
        var raw = new OpCountingStore(new RestStore(Commands.NewHttp(), cfg.Sas), true);   // read only: a write throws
        var ids = new List<string>();
        if (a.Get("job") is { } j) ids.AddRange(j.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (a.Get("ids-file") is { } f) ids.AddRange(File.ReadAllLines(f).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')));
        if (a.Get("scan") is { } sc)
        {
            int n = int.Parse(sc), skip = int.TryParse(a.Get("skip"), out var sk) ? sk : 0;
            var all = await raw.ListAsync(paths.Prefix + "videos/", false, false, default);
            ids.AddRange(all.Select(b => b.Name).Where(x => x.EndsWith("/comments.zip", StringComparison.Ordinal)).Select(x => x.Split('/')[^2]).Distinct().Skip(skip).Take(n));
        }
        if (ids.Count == 0) throw new ArgumentException(use);
        Directory.CreateDirectory(outRoot);
        using var only = StageZipStore.OnlyZips("comments.zip");
        var zip = StageZipStore.Wrap(raw);
        var run = new WindowedRun(Commands.NewHttp(), rc);
        foreach (var id in ids.Distinct())
        {
            var dir = Path.Combine(outRoot, id); Directory.CreateDirectory(dir);
            try
            {
                var comments = await Entry.CommentsAsync(new StoreJob(zip, paths, id), default);
                if (comments.Count == 0) { Console.WriteLine(new JsonObject { ["id"] = id, ["comments"] = 0 }.ToJsonString()); continue; }
                var video = await raw.GetAsync(paths.Video(id, "video.json"), default) is { } b ? JsonNode.Parse(b.Data) as JsonObject : null;
                File.WriteAllText(Path.Combine(dir, Leads.AllComments), Leads.ToJson(comments));
                File.WriteAllText(Path.Combine(dir, "manifest.json"), new JsonObject { ["youtube"] = new JsonObject { ["title"] = (string?)video?["youtube"]?["title"] ?? "" } }.ToJsonString());
                File.Delete(Path.Combine(dir, "calls.jsonl"));
                var res = await run.LeadsOnlyAsync(id, dir, default);
                var naming = Entry.CommentsNamingActors(comments);
                var calls = File.Exists(Path.Combine(dir, "calls.jsonl")) ? JsonNode.Parse(File.ReadAllLines(Path.Combine(dir, "calls.jsonl")).Last()) as JsonObject : null;
                var sample = new JsonObject
                {
                    ["id"] = id, ["title"] = (string?)video?["youtube"]?["title"], ["comments"] = comments.Count,
                    ["filter"] = new JsonObject { ["kept"] = naming.Count, ["names"] = new JsonArray(Entry.ActorCredits(string.Join("\n", naming)).Select(x => (JsonNode?)x).ToArray()), ["comments"] = new JsonArray(naming.Take(6).Select(x => (JsonNode?)x).ToArray()) },
                    ["leads"] = res["leads"]?.DeepClone(), ["call"] = calls == null ? null : new JsonObject { ["in"] = calls["in"]?.DeepClone(), ["cached"] = calls["cached"]?.DeepClone(), ["out"] = calls["out"]?.DeepClone(), ["reasoning"] = calls["reasoning"]?.DeepClone(), ["seconds"] = calls["seconds"]?.DeepClone(), ["error"] = calls["error"]?.DeepClone() },
                };
                File.WriteAllText(Path.Combine(dir, "sample.json"), sample.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                Console.WriteLine(sample.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or HttpRequestException or JsonException) { Console.WriteLine(new JsonObject { ["id"] = id, ["error"] = Redact.Sas(e.Message) }.ToJsonString()); }
        }
        return 0;
    }
}
