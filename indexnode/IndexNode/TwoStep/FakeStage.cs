using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// A local stand-in for the dh-stage Worker (designs/r2-staging.md), speaking the contract <see cref="StageClient"/> documents; the objects are kept in a folder instead of R2. It serves the "presigned" URLs itself
/// (`/r2/&lt;uploadId&gt;/&lt;name&gt;?part=N&amp;sig=…`). For tests (the counters) and for the local sample run (`indexnode node fake-stage --dir D --port N`); it is not the real Worker.
/// </summary>
public sealed class FakeStage : IDisposable
{
    readonly HttpListener listener = new(); readonly string dir, key; readonly CancellationTokenSource cts = new(); Task? loop;
    public string Url { get; }
    /// <summary>PUTs to answer 503 before one succeeds (retry tests).</summary>
    public int FailPuts;
    public int Puts, Presigns, Completes, Releases, Statuses, MaxPartsInFlight; int inFlight;
    public ConcurrentBag<string> Released { get; } = [];
    public ConcurrentBag<string> PutNames { get; } = [];
    readonly ConcurrentDictionary<string, long> complete = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> expectedMd5 = new();

    public FakeStage(string dir, string key, int port = 0, string? videosDir = null)
    {
        this.dir = Directory.CreateDirectory(dir).FullName; this.key = key; this.videos = videosDir;
        if (port == 0) { var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); }
        Url = $"http://127.0.0.1:{port}"; listener.Prefixes.Add(Url + "/"); listener.Start();
        loop = Task.Run(Loop);
    }
    readonly string? videos;

    public string ObjectPath(string id, string name) => Path.Combine(dir, "staging", id, name.Replace('/', Path.DirectorySeparatorChar));
    public bool Has(string id, string name) => complete.ContainsKey(id + "/" + name);

    async Task Loop()
    {
        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => Handle(c));
        }
    }

    async Task Handle(HttpListenerContext c)
    {
        try
        {
            var path = c.Request.Url!.AbsolutePath; var m = c.Request.HttpMethod;
            if (path.StartsWith("/r2/")) { await R2(c, path); return; }
            if (c.Request.Headers["x-node-key"] != key) { Reply(c, 401, new JsonObject { ["error"] = "bad node key" }); return; }
            if (m == "POST" && path == "/stage/presign") { Interlocked.Increment(ref Presigns); await Presign(c); return; }
            if (m == "POST" && path == "/stage/complete") { Interlocked.Increment(ref Completes); await Complete(c); return; }
            if (m == "POST" && path == "/stage/release") { Interlocked.Increment(ref Releases); var b = await Body(c); Released.Add((string)b["uploadId"]!); Reply(c, 200, new JsonObject { ["ok"] = true }); return; }
            if (m == "GET" && path.StartsWith("/stage/status/")) { Interlocked.Increment(ref Statuses); Status(c, Uri.UnescapeDataString(path["/stage/status/".Length..])); return; }
            if (m == "GET" && path.StartsWith("/stage/video/")) { Video(c, Uri.UnescapeDataString(path["/stage/video/".Length..])); return; }
            Reply(c, 404, new JsonObject { ["error"] = "no route" });
        }
        catch (Exception e) { try { Reply(c, 500, new JsonObject { ["error"] = e.Message }); } catch { } }
    }

    static async Task<JsonNode> Body(HttpListenerContext c) { using var r = new StreamReader(c.Request.InputStream, Encoding.UTF8); return JsonNode.Parse(await r.ReadToEndAsync())!; }
    static void Reply(HttpListenerContext c, int status, JsonNode body) { var b = Encoding.UTF8.GetBytes(body.ToJsonString()); c.Response.StatusCode = status; c.Response.ContentType = "application/json"; c.Response.ContentLength64 = b.Length; c.Response.OutputStream.Write(b); c.Response.Close(); }

    async Task Presign(HttpListenerContext c)
    {
        var b = await Body(c); var id = (string)b["uploadId"]!; var files = new JsonArray();
        foreach (var f in b["files"]!.AsArray())
        {
            var name = (string)f!["name"]!; int parts = (int)f["parts"]!; long size = (long)f["size"]!;
            if (complete.TryGetValue(id + "/" + name, out var sz) && sz == size) { files.Add(new JsonObject { ["name"] = name, ["complete"] = true }); continue; }
            var urls = new JsonArray(); for (int i = 1; i <= parts; i++) urls.Add($"{Url}/r2/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(name)}?part={i}&parts={parts}&sig=SECRET{Guid.NewGuid():N}");
            files.Add(new JsonObject { ["name"] = name, ["urls"] = urls });
        }
        Reply(c, 200, new JsonObject { ["files"] = files });
    }

    async Task R2(HttpListenerContext c, string path)
    {
        var rest = path["/r2/".Length..]; var slash = rest.IndexOf('/'); var id = Uri.UnescapeDataString(rest[..slash]); var name = Uri.UnescapeDataString(rest[(slash + 1)..]);
        if (c.Request.HttpMethod == "GET") { var p = Path.Combine(dir, "videos", id + ".mp4"); if (!File.Exists(p)) { c.Response.StatusCode = 404; c.Response.Close(); return; } c.Response.ContentLength64 = new FileInfo(p).Length; await using var fs = File.OpenRead(p); await fs.CopyToAsync(c.Response.OutputStream); c.Response.Close(); return; }
        int part = int.Parse(c.Request.QueryString["part"] ?? "1");
        var now = Interlocked.Increment(ref inFlight); int max; do { max = MaxPartsInFlight; } while (now > max && Interlocked.CompareExchange(ref MaxPartsInFlight, now, max) != max);
        try
        {
            if (Interlocked.Decrement(ref FailPuts) >= 0) { c.Response.StatusCode = 503; c.Response.Close(); return; }
            Interlocked.Increment(ref Puts); PutNames.Add(id + "/" + name + "#" + part);
            var target = ObjectPath(id, name) + ".part" + part; Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var md5 = MD5.Create();
            await using (var fs = File.Create(target)) { var buf = new byte[1 << 16]; int n; while ((n = await c.Request.InputStream.ReadAsync(buf)) > 0) { fs.Write(buf, 0, n); md5.TransformBlock(buf, 0, n, null, 0); } md5.TransformFinalBlock([], 0, 0); }
            await Task.Delay(30);   // a part takes time on a real network: lets the parts-in-flight counter see the overlap
            c.Response.StatusCode = 200; c.Response.Headers["ETag"] = "\"" + Convert.ToHexString(md5.Hash!).ToLowerInvariant() + "\""; c.Response.Close();
        }
        finally { Interlocked.Decrement(ref inFlight); }
    }

    async Task Complete(HttpListenerContext c)
    {
        var b = await Body(c); var id = (string)b["uploadId"]!; var files = new JsonArray(); bool all = true;
        foreach (var f in b["files"]!.AsArray())
        {
            var name = (string)f!["name"]!; long size = (long)f["size"]!; var md5 = (string)f["md5"]!;
            var final = ObjectPath(id, name); var parts = Directory.GetFiles(Path.GetDirectoryName(final)!, Path.GetFileName(final) + ".part*").OrderBy(p => int.Parse(p[(p.LastIndexOf(".part") + 5)..])).ToList();
            string? reason = null;
            if (parts.Count == 0) reason = "no object";
            else
            {
                await using (var o = File.Create(final)) foreach (var p in parts) { await using var i = File.OpenRead(p); await i.CopyToAsync(o); }
                foreach (var p in parts) File.Delete(p);
                var fi = new FileInfo(final);
                if (fi.Length != size) reason = $"size {fi.Length} != {size}";
                else { await using var s = File.OpenRead(final); if (Convert.ToHexString(await MD5.HashDataAsync(s)).ToLowerInvariant() != md5) reason = "md5 mismatch"; }
            }
            if (reason == null) complete[id + "/" + name] = size; else all = false;
            files.Add(new JsonObject { ["name"] = name, ["ok"] = reason == null, ["reason"] = reason });
        }
        Reply(c, 200, new JsonObject { ["ok"] = all, ["files"] = files });
    }

    void Status(HttpListenerContext c, string id)
    {
        var files = new JsonArray();
        foreach (var kv in complete.Where(k => k.Key.StartsWith(id + "/", StringComparison.Ordinal))) files.Add(new JsonObject { ["name"] = kv.Key[(id.Length + 1)..], ["size"] = kv.Value, ["complete"] = true });
        Reply(c, 200, new JsonObject { ["files"] = files });
    }

    void Video(HttpListenerContext c, string id)
    {
        if (!File.Exists(Path.Combine(dir, "videos", id + ".mp4"))) { Reply(c, 404, new JsonObject { ["error"] = "no video" }); return; }
        Reply(c, 200, new JsonObject { ["url"] = $"{Url}/r2/{Uri.EscapeDataString(id)}/video.mp4?sig=SECRET{Guid.NewGuid():N}" });
    }

    public void Dispose() { cts.Cancel(); try { listener.Stop(); listener.Close(); } catch { } }

    /// <summary>`indexnode node fake-stage --dir D [--port N] [--key-env NODE_KEY]`: serves until Ctrl+C.</summary>
    public static async Task<int> RunAsync(Args a)
    {
        var key = Environment.GetEnvironmentVariable(a.Get("key-env") ?? "NODE_KEY") ?? throw new ArgumentException("fake-stage: the node key variable is empty");
        using var s = new FakeStage(a.Get("dir") ?? throw new ArgumentException("fake-stage --dir D [--port N]"), key, int.Parse(a.Get("port") ?? "0"));
        Console.WriteLine("fake dh-stage at " + s.Url); using var stop = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
        return 0;
    }
}
