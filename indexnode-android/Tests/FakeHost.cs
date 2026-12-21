using IndexNode.Hosting;

namespace IndexNode.Android.Tests;

/// <summary>An IHost for tests: the store is a plain handler, settings a dictionary, tools whatever the test passes.</summary>
public sealed class FakeHost(ITools? tools = null, string? dir = null) : IHost
{
    public string NodeId { get; set; } = "android-pixel-abc123";
    public string NodeName { get; set; } = "android-pixel";
    public string Kind => "android";
    public string StoreUrl { get; set; } = "https://acct.blob.core.windows.net/index";
    public string FilesDir { get; } = dir ?? Directory.CreateTempSubdirectory("fakehost").FullName;
    public ITools Tools { get; } = tools!;
    public readonly List<string> Logs = new();
    public readonly Dictionary<string, string?> Settings = new();
    public readonly List<string> Statuses = new();
    public DeviceInfo Device { get; set; } = new() { Transport = "wifi", Vpn = false, Charging = true, BatteryPercent = 80, Model = "Pixel" };
    public Func<string, string, HostResponse>? Http;
    /// <summary>Like Http but it also sees the request body (and wins when both are set).</summary>
    public Func<string, string, string, HostResponse>? HttpBody;
    public Func<string, string, HostResponse>? Store;
    public Task<HostResponse> StoreAsync(string method, string pq, IReadOnlyDictionary<string, string>? h, byte[]? body, int max, CancellationToken ct) => Task.FromResult(Store != null ? Store(method, pq) : new HostResponse { Status = 404 });
    /// <summary>Every HttpAsync call, with its headers and body.</summary>
    public readonly List<(string Method, string Url, IReadOnlyDictionary<string, string>? Headers, string Body)> HttpCalls = new();
    public Task<HostResponse> HttpAsync(string method, string url, IReadOnlyDictionary<string, string>? h, byte[]? body, int max, CancellationToken ct)
    {
        lock (HttpCalls) HttpCalls.Add((method, url, h, body == null ? "" : System.Text.Encoding.UTF8.GetString(body)));
        var text = body == null ? "" : System.Text.Encoding.UTF8.GetString(body);
        return Task.FromResult(HttpBody != null ? HttpBody(method, url, text) : Http != null ? Http(method, url) : new HostResponse { Status = 404 });
    }
    public void Log(string m) { lock (Logs) Logs.Add(m); }
    public void SetStatus(string t, string? job = null, double? p = null) { lock (Statuses) Statuses.Add(t); }
    public string? GetSetting(string k) => Settings.GetValueOrDefault(k);
    public void SetSetting(string k, string? v) => Settings[k] = v;
    public DeviceInfo GetDeviceInfo() => Device;
}
