using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `indexnode job status --node NAME [--round ID] [--listing FILE] [--done N] [--released N] [--dry-run]`: the per-node status write at the end of a run (docs/listing-step.md).
/// Builds status/nodes/&lt;node&gt;.json and PUTs it through the stage Worker (INDEXNODE_STAGE_URL + the key in the env variable named by --node-key-env, default NODE_KEY) at /stage/status/nodes/&lt;node&gt;.
/// A Worker cron rolls the node files and the D1 counts into status/latest.json. --dry-run prints the JSON and writes nothing.
/// </summary>
public static class JobCommand
{
    public const int Schema = 1;
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static async Task<int> RunAsync(Args a)
    {
        if (a.Positional.FirstOrDefault() != "status") throw new ArgumentException(Usage);
        var node = a.Get("node") ?? throw new ArgumentException(Usage);
        JsonNode? listing = a.Get("listing") is { } f && File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f)) : null;
        var json = BuildNodeStatus(node, a.Get("round"), DateTimeOffset.UtcNow, listing, a.Get("done") is { } d ? int.Parse(d) : null, a.Get("released") is { } r ? int.Parse(r) : null, typeof(JobCommand).Assembly.GetName().Version?.ToString());
        Console.WriteLine(json.ToJsonString(Pretty));
        if (a.Has("dry-run")) { Console.WriteLine("(dry run: status/nodes/" + node + ".json not written)"); return 0; }
        var url = Environment.GetEnvironmentVariable("INDEXNODE_STAGE_URL") ?? a.Get("stage-url") ?? throw new InvalidOperationException("INDEXNODE_STAGE_URL (or --stage-url) is not set");
        var key = Environment.GetEnvironmentVariable(a.Get("node-key-env") ?? "NODE_KEY") ?? throw new InvalidOperationException("the node key variable is not set");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        await new StageClient(http, url, key).CallAsync(HttpMethod.Put, "/stage/status/nodes/" + Uri.EscapeDataString(node), json, default);
        Console.WriteLine("status/nodes/" + node + ".json written");
        return 0;
    }

    /// <summary>status/nodes/&lt;node&gt;.json (schema 1): who, which round, when, what the listing step did, what the compute step finished.</summary>
    public static JsonObject BuildNodeStatus(string node, string? round, DateTimeOffset now, JsonNode? listing, int? done, int? released, string? version) => new()
    {
        ["schema"] = Schema, ["node"] = node, ["round"] = round, ["at"] = Protocol.Utc(now), ["version"] = version,
        ["listing"] = listing?.DeepClone(),
        ["work"] = done == null && released == null ? null : new JsonObject { ["done"] = done ?? 0, ["released"] = released ?? 0 },
    };

    const string Usage = "job status --node NAME [--round ID] [--listing FILE] [--done N] [--released N] [--dry-run]";
}
