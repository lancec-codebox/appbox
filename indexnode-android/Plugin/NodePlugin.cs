using System.Text.Json;
using System.Text.Json.Nodes;
using IndexNode.Hosting;

namespace IndexNode.Plugin;

/// <summary>Log lines of IndexNode.Core (already redacted by Log.Info) go to the host.</summary>
internal sealed class HostLogWriter(IHost host) : TextWriter
{
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    public override void WriteLine(string? value) => host.Log(value ?? "");
    public override void Write(char value) { }
    public override void Write(string? value) { if (!string.IsNullOrEmpty(value)) host.Log(value.TrimEnd('\n', '\r')); }
}

/// <summary>
/// The node loop for phones. 0.1.2: it is the downloader node of the desktop (<see cref="DownloaderNode"/> in IndexNode.Core: the same stages, handlers, sample step and check-server calls);
/// 0.2.0: the new flow (PhoneNode): D1 queue, R2 staging; the check server is gone.
/// </summary>
public sealed class NodePlugin : IPlugin
{
    public const string Version = "0.2.0";

    public Task<string> SmokeAsync(IHost host)
    {
        // no network: the embedded Core loads, the protocol round-trips, the store paths are what the desktop nodes use
        var paths = new Paths("index/");
        var job = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=abcdefghijk", 480, null);
        var back = JobDescriptor.Parse(job.ToBytes());
        if (back.Url != job.Url || paths.Job("download", "x") != "index/jobs/download/x.json") return Task.FromResult("protocol mismatch");
        if (!Protocol.Stages.Contains("download")) return Task.FromResult("no download stage");
        if (host.Kind != "android") return Task.FromResult("unexpected host kind " + host.Kind);
        return Task.FromResult("ok");
    }

    public async Task<string> RunAsync(IHost host, string args, CancellationToken ct)
    {
        // args with "op" are one operation, not a node run (the app's general "plugin" call, host 0.1.11): new ones need no new app
        if (!string.IsNullOrWhiteSpace(args) && JsonNode.Parse(args) is JsonObject ao && (string?)ao["op"] is { Length: > 0 } op) return await OpAsync(host, op, ao, ct);
        // 0.2.0: a node run is the new flow's node (PhoneNode): listing, claim on the dh-table Worker, compute, upload to R2 staging, complete. The sealed queue log is not touched.
        var a = string.IsNullOrWhiteSpace(args) ? new JsonObject() : JsonNode.Parse(args)!.AsObject();
        return await PhoneNode.RunAsync(host, a, ct);
    }

    /// <summary>0.2.0: one plugin operation (see <see cref="NewFlowOps.Names"/>). The check server operations of 0.1.6-0.1.9 (listSource, addSource, addVideos, clipSearch) are gone with the check server:
    /// listSource and addSource now write to the dh-table Worker; addVideos and clipSearch have no Worker route and say so.</summary>
    public static async Task<string> OpAsync(IHost host, string op, JsonObject a, CancellationToken ct, HttpClient? http = null)
    {
        Log.Out = new HostLogWriter(host);
        if (op is "addVideos" or "clipSearch") throw new InvalidOperationException($"{op} needed the check server, which is gone; there is no Worker route for it yet.");
        if (!NewFlowOps.Names.Contains(op)) throw new ArgumentException("unknown plugin operation " + op);
        return await NewFlowOps.RunAsync(host, op, a, ct, http);
    }

    /// <summary>One instance per phone: the id is made once and kept in the app's settings, so the app, WorkManager and a restart after an update all report as the same instance.</summary>
    public static string InstanceId(IHost host)
    {
        var id = host.GetSetting("instanceId");
        if (string.IsNullOrEmpty(id)) { id = Guid.NewGuid().ToString("N"); host.SetSetting("instanceId", id); }
        return id;
    }
}
