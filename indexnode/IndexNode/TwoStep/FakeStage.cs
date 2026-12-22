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
    /// <summary>The pieces the fake holds: (upload, type) to bytes, and the PUTs it took (the real Worker keeps them as D1 rows).</summary>
    public readonly ConcurrentDictionary<string, byte[]> PieceStore = new(StringComparer.Ordinal); public int PiecePuts;
    public int Puts, Presigns, Completes, Releases, Statuses, MaxPartsInFlight; int inFlight;
    public ConcurrentBag<string> Released { get; } = [];
      public ConcurrentBag<string> Heartbeats { get; } = [];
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
            if (path.StartsWith("/pieces/")) { await Pieces(c, m, path); return; }
            if (m == "POST" && path == "/stage/presign") { Interlocked.Increment(ref Presigns); await Presign(c); return; }
            if (m == "POST" && path == "/stage/complete") { Interlocked.Increment(ref Completes); await Complete(c); return; }
            if (m == "PUT" && path.StartsWith("/stage/status/nodes/")) { var hb = await Body(c); Heartbeats.Add(hb.ToJsonString()); Reply(c, 200, new JsonObject { ["ok"] = true }); return; }
            if (m == "GET" && path.StartsWith("/stage/status/")) { Interlocked.Increment(ref Statuses); Status(c, Uri.UnescapeDataString(path["/stage/status/".Length..])); return; }
            if (m == "GET" && path.StartsWith("/stage/get/")) { GetUrl(c, Uri.UnescapeDataString(path["/stage/get/".Length..]), c.Request.QueryString["name"] ?? ""); return; }
            if (m == "GET" && path.StartsWith("/stage/video/")) { Video(c, Uri.UnescapeDataString(path["/stage/video/".Length..])); return; }
            Reply(c, 404, new JsonObject { ["error"] = "no route" });
        }
        catch (Exception e) { try { Reply(c, 500, new JsonObject { ["error"] = e.Message }); } catch { } }
    }

    static async Task<JsonNode> Body(HttpListenerContext c) { using var r = new StreamReader(c.Request.InputStream, Encoding.UTF8); return JsonNode.Parse(await r.ReadToEndAsync())!; }
    static void Reply(HttpListenerContext c, int status, JsonNode body) { var b = Encoding.UTF8.GetBytes(body.ToJsonString()); c.Response.StatusCode = status; c.Response.ContentType = "application/json"; c.Response.ContentLength64 = b.Length; c.Response.OutputStream.Write(b); c.Response.Close(); }

    // the Worker's shapes (workers/stage): presign -> {uploadId, destPrefix, files:[{name,key,multipart:false,url} | {name,key,multipart:true,partSize,parts:[{partNumber,size,url}]}]}
    readonly ConcurrentDictionary<string, string> dest = new(); public string? LastDestPrefix;
    async Task Presign(HttpListenerContext c)
    {
        var b = await Body(c); var id = (string)b["uploadId"]!; var files = new JsonArray();
        var dp = (string?)b["destPrefix"] ?? "index/" + id; dest[id] = dp; LastDestPrefix = dp;
        foreach (var f in b["files"]!.AsArray())
        {
            var name = (string)f!["name"]!; long size = (long)f["size"]!; int parts = f["parts"] is { } pj ? (int)pj : 1; long ps = f["partSize"] is { } sj ? (long)sj : 0;
            if (name.Contains('/')) { Reply(c, 400, new JsonObject { ["error"] = "each file needs name ([A-Za-z0-9._-]) and integer size" }); return; }
            var key = $"stage/{id}/{name}";
            if (size > (100L << 20) || parts > 1)
            {
                var partSize = ps > 0 ? ps : parts > 1 ? (long)Math.Ceiling(size / (double)parts) : 64L << 20; int n = (int)Math.Max(1, Math.Ceiling(size / (double)partSize)); var arr = new JsonArray();
                for (int i = 1; i <= n; i++) arr.Add(new JsonObject { ["partNumber"] = i, ["size"] = i < n ? partSize : size - partSize * (n - 1), ["url"] = $"{Url}/r2/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(name)}?part={i}&parts={n}&X-Amz-Signature=SECRET{Guid.NewGuid():N}" });
                files.Add(new JsonObject { ["name"] = name, ["key"] = key, ["multipart"] = true, ["partSize"] = partSize, ["parts"] = arr, ["expiresIn"] = 900 });
            }
            else files.Add(new JsonObject { ["name"] = name, ["key"] = key, ["multipart"] = false, ["method"] = "PUT", ["url"] = $"{Url}/r2/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(name)}?part=1&parts=1&X-Amz-Signature=SECRET{Guid.NewGuid():N}", ["expiresIn"] = 900 });
            sizes[id + "/" + name] = size;
        }
        Reply(c, 200, new JsonObject { ["uploadId"] = id, ["destPrefix"] = dp, ["files"] = files });
    }
    readonly ConcurrentDictionary<string, long> sizes = new(StringComparer.Ordinal);

    async Task R2(HttpListenerContext c, string path)
    {
        var rest = path["/r2/".Length..]; var slash = rest.IndexOf('/'); var id = Uri.UnescapeDataString(rest[..slash]); var name = Uri.UnescapeDataString(rest[(slash + 1)..]);
        if (c.Request.HttpMethod == "GET" && c.Request.QueryString["get"] == "1") { var op = ObjectPath(id, name); if (!File.Exists(op)) { c.Response.StatusCode = 404; c.Response.Close(); return; } c.Response.ContentLength64 = new FileInfo(op).Length; await using (var fsr = File.OpenRead(op)) await fsr.CopyToAsync(c.Response.OutputStream); c.Response.Close(); return; }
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

    async Task Pieces(HttpListenerContext c, string m, string path)
    {
        var parts = path["/pieces/".Length..].Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (m == "PUT" && parts.Length == 2)
        {
            using var ms = new MemoryStream(); await c.Request.InputStream.CopyToAsync(ms); Interlocked.Increment(ref PiecePuts); PieceStore[parts[0] + "/" + parts[1]] = ms.ToArray();
            Reply(c, 200, new JsonObject { ["ok"] = true, ["bytes"] = ms.Length }); return;
        }
        if (m == "GET" && parts.Length == 1)
        {
            var rows = PieceStore.Where(k => k.Key.StartsWith(parts[0] + "/", StringComparison.Ordinal)).Select(k => (JsonNode)new JsonObject { ["type"] = k.Key[(parts[0].Length + 1)..], ["size"] = k.Value.Length }).ToArray();
            if (rows.Length == 0) { Reply(c, 404, new JsonObject { ["error"] = "no rows" }); return; }
            Reply(c, 200, new JsonObject { ["upload"] = parts[0], ["rows"] = new JsonArray(rows) }); return;
        }
        Reply(c, 404, new JsonObject { ["error"] = "no route" });
    }

    async Task Complete(HttpListenerContext c)
    {
        var b = await Body(c); var id = (string)b["uploadId"]!; var res = new JsonArray(); var problems = new JsonArray();
        foreach (var f in b["files"]!.AsArray())
        {
            var name = (string)f!["name"]!; long size = (long)f["size"]!; var md5 = (string)f["md5"]!;
            if (!sizes.TryGetValue(id + "/" + name, out var want)) { problems.Add(new JsonObject { ["name"] = name, ["error"] = "not presigned" }); continue; }
            if (complete.ContainsKey(id + "/" + name)) { res.Add(new JsonObject { ["name"] = name, ["state"] = "done" }); continue; }   // idempotent
            if (size != want) { problems.Add(new JsonObject { ["name"] = name, ["error"] = $"size {size} differs from presigned {want}" }); continue; }
            var final = ObjectPath(id, name); var parts = Directory.GetFiles(Path.GetDirectoryName(final) ?? dir, Path.GetFileName(final) + ".part*").OrderBy(p => int.Parse(p[(p.LastIndexOf(".part") + 5)..])).ToList();
            if (parts.Count == 0) { problems.Add(new JsonObject { ["name"] = name, ["error"] = "object not in staging" }); continue; }
            await using (var o = File.Create(final)) foreach (var p in parts) { await using var i = File.OpenRead(p); await i.CopyToAsync(o); }
            foreach (var p in parts) File.Delete(p);
            if (parts.Count > 1 && f["parts"] is not JsonArray { Count: > 0 }) { problems.Add(new JsonObject { ["name"] = name, ["error"] = "multipart file needs parts:[{partNumber,etag}]" }); continue; }
            if (new FileInfo(final).Length != size) { problems.Add(new JsonObject { ["name"] = name, ["error"] = "staged size differs" }); continue; }
            await using (var st = File.OpenRead(final)) if (Convert.ToHexString(await MD5.HashDataAsync(st)).ToLowerInvariant() != md5.ToLowerInvariant()) { problems.Add(new JsonObject { ["name"] = name, ["error"] = "md5 mismatch" }); continue; }
            complete[id + "/" + name] = size; res.Add(new JsonObject { ["name"] = name, ["state"] = "pending" });
        }
        if (problems.Count > 0) { Reply(c, 409, new JsonObject { ["uploadId"] = id, ["ok"] = false, ["problems"] = problems }); return; }
        Reply(c, 200, new JsonObject { ["uploadId"] = id, ["ok"] = true, ["files"] = res });
    }

    /// <summary>States the fake reports once a file is complete (the real Worker goes pending, copying, done by its cron); a test sets it to watch a transition.</summary>
    public string CompleteState = "pending";
    void Status(HttpListenerContext c, string id)
    {
        var any = sizes.Keys.Any(k => k.StartsWith(id + "/", StringComparison.Ordinal)); if (!any) { Reply(c, 404, new JsonObject { ["error"] = "unknown uploadId" }); return; }
        var files = new JsonObject();
        foreach (var kv in sizes.Where(k => k.Key.StartsWith(id + "/", StringComparison.Ordinal))) { var n = kv.Key[(id.Length + 1)..]; files[n] = complete.ContainsKey(kv.Key) ? new JsonObject { ["state"] = CompleteState, ["size"] = kv.Value, ["destKey"] = (dest.GetValueOrDefault(id) ?? "index/" + id) + "/" + n } : new JsonObject { ["state"] = "presigned" }; }
        Reply(c, 200, new JsonObject { ["uploadId"] = id, ["destPrefix"] = dest.GetValueOrDefault(id), ["files"] = files });
    }

    public int Gets; public readonly ConcurrentBag<string> GetNames = [];
    /// <summary>Puts an object into staging as if a node had uploaded it (a test's download-stage output).</summary>
    public void Seed(string id, string name, byte[] bytes) { var p = ObjectPath(id, name); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, bytes); sizes[id + "/" + name] = bytes.Length; complete[id + "/" + name] = bytes.Length; }
    void GetUrl(HttpListenerContext c, string id, string name)
    {
        if (!File.Exists(ObjectPath(id, name))) { Reply(c, 404, new JsonObject { ["error"] = "object is not staged" }); return; }
        Interlocked.Increment(ref Gets); GetNames.Add(id + "/" + name);
        Reply(c, 200, new JsonObject { ["uploadId"] = id, ["name"] = name, ["url"] = $"{Url}/r2/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(name)}?get=1&X-Amz-Signature=SECRET{Guid.NewGuid():N}", ["expiresIn"] = 900 });
    }

    void Video(HttpListenerContext c, string id)
    {
        if (!File.Exists(Path.Combine(dir, "videos", id + ".mp4"))) { Reply(c, 404, new JsonObject { ["error"] = "object is no longer staged (already copied to Azure or expired)" }); return; }
        Reply(c, 200, new JsonObject { ["uploadId"] = id, ["name"] = "video.mp4", ["size"] = new FileInfo(Path.Combine(dir, "videos", id + ".mp4")).Length, ["url"] = $"{Url}/r2/{Uri.EscapeDataString(id)}/video.mp4?X-Amz-Signature=SECRET{Guid.NewGuid():N}", ["expiresIn"] = 900 });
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
