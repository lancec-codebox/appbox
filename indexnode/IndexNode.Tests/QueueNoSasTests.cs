using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
namespace IndexNode.Tests;

/// <summary>queue claim / release from INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY alone: no SAS, no store (webbox run 50886201262 died on 'no SAS').</summary>
[Collection("stage-run")]
public class QueueNoSasTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "qnosas-" + Guid.NewGuid().ToString("N")[..8]);
    readonly Dictionary<string, string?> env = new();
    void Env(string k, string? v) { if (!env.ContainsKey(k)) env[k] = Environment.GetEnvironmentVariable(k); Environment.SetEnvironmentVariable(k, v); }
    public void Dispose() { foreach (var kv in env) Environment.SetEnvironmentVariable(kv.Key, kv.Value); try { Directory.Delete(root, true); } catch { } }

    [Fact]
    public async Task Claim_and_release_work_with_table_env_only_and_no_sas()
    {
        Directory.CreateDirectory(root);
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        using var hl = new HttpListener(); hl.Prefixes.Add($"http://127.0.0.1:{port}/"); hl.Start();
        var seen = new List<string>();
        var loop = Task.Run(async () => { while (hl.IsListening) { HttpListenerContext c; try { c = await hl.GetContextAsync(); } catch { return; }
            var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync(); seen.Add(c.Request.Url!.AbsolutePath + " key=" + c.Request.Headers["x-table-key"] + " " + body);
            var r = c.Request.Url.AbsolutePath == "/claim" ? """{"items":[{"source":"s1","id":"vidA","props":{"url":"https://www.youtube.com/watch?v=vidA"},"maxHeight":480}]}""" : """{"released":1}""";
            var b = Encoding.UTF8.GetBytes(r); c.Response.ContentType = "application/json"; c.Response.OutputStream.Write(b); c.Response.Close(); } });
        Env("INDEXNODE_DATA_DIR", Path.Combine(root, "data")); Env("INDEXNODE_SAS_URL", null); Env("INDEXNODE_MEDIA_TABLE_SAS_URL", null); Env("INDEXNODE_STORE_PROXY", null);
        Env("INDEXNODE_TABLE_URL", $"http://127.0.0.1:{port}"); Env("INDEXNODE_TABLE_KEY", "tk-1");
        var list = Path.Combine(root, "list.json");
        Assert.Equal(0, await QueueCommand.RunAsync(Args.Parse(["claim", "--n", "3", "--out", list, "--node", "n1", "--round", "r1", "--no-queue", "--source", "s1"])));
        var items = JsonNode.Parse(File.ReadAllText(list))!.AsArray(); Assert.Equal("vidA", (string?)items[0]!["id"]); Assert.Equal("s1", (string?)items[0]!["source"]);
        Assert.Equal(0, await QueueCommand.RunAsync(Args.Parse(["claim", "--n", "3", "--out", list, "--node", "n1"])));   // the fleet's call: no --no-queue, no --source
        Assert.Equal(0, await QueueCommand.RunAsync(Args.Parse(["release", "--ids", list, "--node", "n1"])));
        hl.Stop(); await loop;
        Assert.Contains(seen, s => s.StartsWith("/claim key=tk-1")); Assert.Contains(seen, s => s.StartsWith("/release key=tk-1"));
    }
}
