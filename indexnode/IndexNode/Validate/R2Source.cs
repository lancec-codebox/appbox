using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace IndexNode;

/// <summary>Read-only access to the entries bucket: what the entry validator needs (and nothing that writes).</summary>
public interface IBlobSource
{
    Task<byte[]?> GetAsync(string key, CancellationToken ct);
    Task<bool> ExistsAsync(string key, CancellationToken ct);
    Task<List<string>> ListAsync(string prefix, CancellationToken ct);
}

/// <summary>
/// S3 (SigV4) GET / HEAD / ListObjectsV2 against R2, paced to <c>perSecond</c> requests (all callers share the pace). No PUT, no DELETE: the type has no way to write.
/// The access key and secret never leave this object (they are not part of any message or log line).
/// </summary>
public sealed class R2Source : IBlobSource
{
    const string EmptySha = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    readonly HttpClient http; readonly Uri endpoint; readonly string bucket, ak, sk; readonly double interval; readonly object gate = new(); DateTime next = DateTime.MinValue;
    public long Requests;

    public R2Source(HttpClient http, string endpoint, string bucket, string accessKey, string secretKey, double perSecond = 10)
    {
        this.http = http; this.endpoint = new Uri(endpoint.TrimEnd('/')); this.bucket = bucket; ak = accessKey; sk = secretKey; interval = perSecond <= 0 ? 0 : 1.0 / perSecond;
    }

    async Task Pace(CancellationToken ct)
    {
        if (interval <= 0) return;
        TimeSpan wait; lock (gate) { var now = DateTime.UtcNow; var slot = next > now ? next : now; next = slot.AddSeconds(interval); wait = slot - now; }
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
    }

    static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    static byte[] Hmac(byte[] key, string s) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(s));
    static string Enc(string s) => Uri.EscapeDataString(s);

    HttpRequestMessage Build(HttpMethod m, string key, SortedDictionary<string, string>? query)
    {
        var path = "/" + bucket + (key.Length > 0 ? "/" + string.Join('/', key.Split('/').Select(Enc)) : "");
        var q = query == null ? "" : string.Join('&', query.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => Enc(x.Key) + "=" + Enc(x.Value)));
        var now = DateTime.UtcNow; var amz = now.ToString("yyyyMMdd'T'HHmmss'Z'"); var date = now.ToString("yyyyMMdd");
        var host = endpoint.Authority;
        const string signed = "host;x-amz-content-sha256;x-amz-date";
        var canonical = $"{m.Method}\n{path}\n{q}\nhost:{host}\nx-amz-content-sha256:{EmptySha}\nx-amz-date:{amz}\n\n{signed}\n{EmptySha}";
        var scope = $"{date}/auto/s3/aws4_request";
        var sts = $"AWS4-HMAC-SHA256\n{amz}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var k = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + sk), date), "auto"), "s3"), "aws4_request");
        var sig = Hex(HMACSHA256.HashData(k, Encoding.UTF8.GetBytes(sts)));
        var req = new HttpRequestMessage(m, new Uri(endpoint, path + (q.Length > 0 ? "?" + q : "")));
        req.Headers.TryAddWithoutValidation("x-amz-content-sha256", EmptySha);
        req.Headers.TryAddWithoutValidation("x-amz-date", amz);
        req.Headers.TryAddWithoutValidation("Authorization", $"AWS4-HMAC-SHA256 Credential={ak}/{scope}, SignedHeaders={signed}, Signature={sig}");
        return req;
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod m, string key, SortedDictionary<string, string>? query, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            await Pace(ct); Interlocked.Increment(ref Requests);
            try
            {
                var resp = await http.SendAsync(Build(m, key, query), HttpCompletionOption.ResponseContentRead, ct);
                if ((int)resp.StatusCode is 429 or >= 500 && attempt < 4) { resp.Dispose(); await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); continue; }
                return resp;
            }
            catch (HttpRequestException) when (attempt < 4) { await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); }
        }
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken ct)
    {
        using var r = await SendAsync(HttpMethod.Get, key, null, ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!r.IsSuccessStatusCode) throw new IOException($"R2 GET {key}: {(int)r.StatusCode}");
        return await r.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        using var r = await SendAsync(HttpMethod.Head, key, null, ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        if (!r.IsSuccessStatusCode) throw new IOException($"R2 HEAD {key}: {(int)r.StatusCode}");
        return true;
    }

    public async Task<List<string>> ListAsync(string prefix, CancellationToken ct)
    {
        var keys = new List<string>(); string? token = null;
        do
        {
            var q = new SortedDictionary<string, string> { ["list-type"] = "2", ["prefix"] = prefix };
            if (token != null) q["continuation-token"] = token;
            using var r = await SendAsync(HttpMethod.Get, "", q, ct);
            if (!r.IsSuccessStatusCode) throw new IOException($"R2 LIST {prefix}: {(int)r.StatusCode}");
            var doc = XDocument.Parse(await r.Content.ReadAsStringAsync(ct)); var ns = doc.Root!.Name.Namespace;
            keys.AddRange(doc.Descendants(ns + "Contents").Select(c => c.Element(ns + "Key")!.Value));
            token = doc.Root.Element(ns + "IsTruncated")?.Value == "true" ? doc.Root.Element(ns + "NextContinuationToken")?.Value : null;
        } while (token != null);
        return keys;
    }
}
