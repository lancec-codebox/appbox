using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace IndexNode.Wasm;

/// <summary>
/// The JS host's side of the bridge. The module never blocks: every HTTP request is handed to JS (host.fetch_start) and its Task stays pending;
/// JS runs fetch() and calls the export fetch_done, which completes the Task and runs the C# continuation inline (no thread, no event loop)
/// until it awaits the next request or the operation ends (host.op_done).
/// </summary>
internal static unsafe class HostImports
{
    [DllImport("host", EntryPoint = "fetch_start"), WasmImportLinkage]
    public static extern void FetchStart(int reqId, byte* req, int reqLen, byte* body, int bodyLen);

    [DllImport("host", EntryPoint = "op_done"), WasmImportLinkage]
    public static extern void OpDone(int opId, int status, byte* meta, int metaLen, byte* body, int bodyLen);

    [DllImport("host", EntryPoint = "log"), WasmImportLinkage]
    public static extern void HostLog(byte* msg, int len);

    public static void Log(string s) { var b = Encoding.UTF8.GetBytes(s); fixed (byte* p = b) HostLog(p, b.Length); }
}

/// <summary>HttpMessageHandler over the host's fetch: RestStore's HttpClient and the Azure SDK's transport both use it.</summary>
internal sealed class JsFetchHandler : HttpMessageHandler
{
    private static int nextId;
    internal static readonly Dictionary<int, (TaskCompletionSource<HttpResponseMessage> Tcs, HttpRequestMessage Req)> Pending = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        byte[] body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        var sb = new StringBuilder();
        sb.Append(request.Method.Method).Append('\n').Append(request.RequestUri!.AbsoluteUri).Append('\n');
        foreach (var h in request.Headers) sb.Append(h.Key).Append(':').Append(string.Join(",", h.Value)).Append('\n');
        if (request.Content != null) foreach (var h in request.Content.Headers) sb.Append(h.Key).Append(':').Append(string.Join(",", h.Value)).Append('\n');
        var head = Encoding.UTF8.GetBytes(sb.ToString());
        var id = ++nextId;
        var tcs = new TaskCompletionSource<HttpResponseMessage>();   // continuations run inline, inside fetch_done
        Pending[id] = (tcs, request);
        unsafe { fixed (byte* hp = head) fixed (byte* bp = body) HostImports.FetchStart(id, hp, head.Length, bp, body.Length); }
        return await tcs.Task;
    }

    /// <summary>JS finished a fetch: status, "name:value\n" headers, the body (status 0 = network error, the body is its message).</summary>
    internal static void Complete(int id, int status, string headers, byte[] body)
    {
        if (!Pending.Remove(id, out var p)) return;
        if (status == 0) { p.Tcs.SetException(new HttpRequestException(Encoding.UTF8.GetString(body))); return; }
        var r = new HttpResponseMessage((HttpStatusCode)status) { RequestMessage = p.Req, Content = new ByteArrayContent(body) };
        foreach (var line in headers.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = line.IndexOf(':'); if (i <= 0) continue;
            var k = line[..i]; var v = line[(i + 1)..];
            if (!r.Headers.TryAddWithoutValidation(k, v)) r.Content.Headers.TryAddWithoutValidation(k, v);
        }
        p.Tcs.SetResult(r);
    }
}

internal static unsafe class Exports
{
    private static HttpClient? http;
    private static readonly Dictionary<string, RestStore> stores = new();
    private static int nextOp;
    private static bool meterOff;

    static RestStore StoreFor(string sasUrl)
    {
        if (stores.TryGetValue(sasUrl, out var s)) return s;
        if (!meterOff) { meterOff = true; var big = int.MaxValue / 4; StoreMeter.Current.Limits = new StorageLimits { MaxPerMinPerLane = big, MaxPerStep = big, MaxFailuresPerMin = big, MaxRacedPerMin = big, StepLimits = new(), Cooldown = TimeSpan.Zero }; }   // 2026-12-19: the node's 200 ops/min breaker opened on a 67-file scroll (3 ops per ready); in the Worker it guards nothing, so it can never trip (counting stays)
        http ??= new HttpClient(new JsFetchHandler())
 { Timeout = Timeout.InfiniteTimeSpan };   // no timers in the module: the Worker's own limits bound a request
        var opts = new Azure.Storage.Blobs.BlobClientOptions { Transport = new JsTransport(http) };
        opts.Retry.MaxRetries = 0; opts.Retry.NetworkTimeout = Timeout.InfiniteTimeSpan;   // RestStore retries; the SDK must not start timers
        s = new RestStore(http, sasUrl) { SdkOptions = opts, RetryDelay = _ => TimeSpan.Zero };
        RestStore.ClientName = "deghost-wasm";
        stores[sasUrl] = s;
        return s;
    }

    internal static void Done(int id, int status, byte[] mb, byte[] body) { fixed (byte* mp = mb) fixed (byte* bp = body) HostImports.OpDone(id, status, mp, mb.Length, bp, body.Length); }

    static string Str(byte* p, int n) => Encoding.UTF8.GetString(p, n);

    [UnmanagedCallersOnly(EntryPoint = "dg_alloc")]
    public static byte* Alloc(int n) => (byte*)NativeMemory.Alloc((nuint)Math.Max(n, 1));

    [UnmanagedCallersOnly(EntryPoint = "dg_free")]
    public static void Free(byte* p) => NativeMemory.Free(p);

    /// <summary>
    /// Starts one ready: IndexNode's server-Date touch + make-readable (RestStore.ReadyAsync = TouchForReadAsync, hydrate through NexisGhost / snapshot), no bytes.
    /// Returns the op id; host.op_done reports status 200 with meta where/snapshot/size/etag, 404, 503 (retryable) or another failure.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "dg_ready")]
    public static int Ready(byte* sas, int sasLen, byte* name, int nameLen)
    {
        var id = ++nextOp;
        var store = StoreFor(Str(sas, sasLen)); var blob = Str(name, nameLen);
        _ = Ops.Ready(id, store, blob);
        return id;
    }

    [UnmanagedCallersOnly(EntryPoint = "dg_fetch_done")]
    public static void FetchDone(int reqId, int status, byte* headers, int headersLen, byte* body, int bodyLen)
    {
        var b = new byte[bodyLen]; if (bodyLen > 0) new ReadOnlySpan<byte>(body, bodyLen).CopyTo(b);
        JsFetchHandler.Complete(reqId, status, Str(headers, headersLen), b);
    }
}

internal static class Ops
{
    public static async Task Ready(int id, RestStore store, string name)
    {
        int status; string meta = ""; byte[] body = [];
        try
        {
            var r = await store.ReadyAsync(name, CancellationToken.None);
            if (r == null) status = 404;
            else { status = 200; meta = $"where:{(r.Snapshot == null ? "base" : "snapshot")}\nsnapshot:{r.Snapshot}\nsize:{r.Size}\netag:{r.ETag}\n"; }
        }
        catch (Exception e) { status = e is PermanentFailure ? 409 : e is StorageException se ? (se.Status is >= 400 and < 600 ? se.Status : 502) : 500; body = Encoding.UTF8.GetBytes(e.GetType().Name + ": " + e.Message); }
        Exports.Done(id, status, Encoding.UTF8.GetBytes(meta), body);
    }
}
