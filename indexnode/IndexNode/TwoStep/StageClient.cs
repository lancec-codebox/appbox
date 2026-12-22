using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// The client of the dh-stage Worker (designs/r2-staging.md): a runner node talks to R2 only, through short-lived presigned URLs this Worker issues. The node key goes in `x-node-key`.
/// Nothing here ever prints a URL with its signature: every message that leaves this class goes through <see cref="Scrub"/>.
/// Contract: workers/stage in dramahound-table (branch stage-worker), README and src/index.mjs: presign, complete, video, status. There is no release route: a reservation goes back through `queue release`.
/// </summary>
public sealed class StageClient(HttpClient http, string baseUrl, string nodeKey, Func<TimeSpan, CancellationToken, Task>? delay = null) : IPiecesApi
{
    public const int Retries = 3;
    public static readonly TimeSpan Backoff = TimeSpan.FromSeconds(2);
    readonly string root = baseUrl.TrimEnd('/');
    readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? ((t, ct) => Task.Delay(t, ct));

    /// <summary>A message without any URL query: the signature of a presigned URL lives there.</summary>
    public static string Scrub(string s) => Regex.Replace(s ?? "", @"(https?://[^\s""'<>?]+)\?[^\s""'<>]*", "$1?…");

    HttpRequestMessage Req(HttpMethod m, string path, JsonNode? body)
    {
        var r = new HttpRequestMessage(m, root + path);
        r.Headers.Add("x-node-key", nodeKey);
        if (body != null) r.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return r;
    }

    /// <summary>One JSON call to the Worker, retried 3 times with backoff on a network error or a 5xx (a 4xx is final).</summary>
    public async Task<JsonNode> CallAsync(HttpMethod m, string path, JsonNode? body, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var resp = await http.SendAsync(Req(m, path, body), ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if ((int)resp.StatusCode >= 500 && attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); continue; }
                if (!resp.IsSuccessStatusCode) throw new StageException($"{m} {path.Split('?')[0]}: HTTP {(int)resp.StatusCode} {Scrub(text.Length > 200 ? text[..200] : text)}", (int)resp.StatusCode);
                return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text) ?? new JsonObject();
            }
            catch (HttpRequestException e) when (attempt < Retries) { _ = e; await wait(Backoff * Math.Pow(2, attempt), ct); }
        }
    }

    public sealed record FileAsk(string Name, long Size, int Parts, long PartSize = 0);
    public sealed record PartUrl(int N, long Size, string Url);
    public sealed record Presigned(string Name, bool Multipart, string? Url, IReadOnlyList<PartUrl> Parts);
    public sealed record FileDone(string Name, long Size, string Md5, IReadOnlyList<(int N, string Etag)>? Parts = null);
    /// <summary>One file of /stage/status: state is presigned | pending | copying | staged | done | failed (done also means the staging object is gone: it is in Azure).</summary>
    public sealed record StatusFile(string Name, long Size, string State) { public bool Staged => State is "pending" or "copying" or "staged" or "done"; }

    /// <summary>POST /stage/presign {uploadId, destPrefix?, files:[{name,size,parts?,partSize?}]}: one presigned PUT per object, or per part above 100 MB (the Worker sets the part size).</summary>
    public async Task<List<Presigned>> PresignAsync(string uploadId, string? destPrefix, IEnumerable<FileAsk> files, CancellationToken ct)
    {
        var body = new JsonObject { ["uploadId"] = uploadId, ["files"] = new JsonArray(files.Select(f =>
        {
            var o = new JsonObject { ["name"] = f.Name, ["size"] = f.Size };
            if (f.Parts > 1) { o["parts"] = f.Parts; if (f.PartSize > 0) o["partSize"] = f.PartSize; }
            return (JsonNode)o;
        }).ToArray()) };
        if (destPrefix != null) body["destPrefix"] = destPrefix;
        var r = await CallAsync(HttpMethod.Post, "/stage/presign", body, ct);
        return (r["files"]?.AsArray() ?? []).Select(x => new Presigned((string)x!["name"]!, x["multipart"]?.GetValue<bool>() == true, (string?)x["url"],
            (x["parts"]?.AsArray() ?? []).Select(p => new PartUrl((int)p!["partNumber"]!, (long)p["size"]!, (string)p["url"]!)).ToList())).ToList();
    }

    /// <summary>POST /stage/complete {uploadId, files:[{name,size,md5,parts?:[{partNumber,etag}]}]}: the Worker verifies and starts the Azure copy; any problem is a 409 with the list and nothing is enqueued.</summary>
    public async Task<JsonNode> CompleteAsync(string uploadId, IEnumerable<FileDone> files, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["uploadId"] = uploadId,
            ["files"] = new JsonArray(files.Select(f =>
            {
                var o = new JsonObject { ["name"] = f.Name, ["size"] = f.Size, ["md5"] = f.Md5 };
                if (f.Parts is { Count: > 0 }) o["parts"] = new JsonArray(f.Parts.Select(p => (JsonNode)new JsonObject { ["partNumber"] = p.N, ["etag"] = p.Etag }).ToArray());
                return (JsonNode)o;
            }).ToArray()),
        };
        var r = await CallAsync(HttpMethod.Post, "/stage/complete", body, ct);
        if (r["ok"]?.GetValue<bool>() == false) throw new StageException("complete refused: " + r["problems"]?.ToJsonString(), 409);
        return r;
    }

    /// <summary>GET /stage/status/&lt;uploadId&gt;: {files:{name:{state,size,...}}}; an upload the Worker has not seen (404) has no files.</summary>
    public async Task<List<StatusFile>> StatusAsync(string uploadId, CancellationToken ct)
    {
        JsonNode r;
        try { r = await CallAsync(HttpMethod.Get, "/stage/status/" + Uri.EscapeDataString(uploadId), null, ct); }
        catch (StageException e) when (e.Status == 404) { return []; }
        return (r["files"] as JsonObject ?? []).Select(kv => new StatusFile(kv.Key, kv.Value?["size"]?.GetValue<long>() ?? 0, (string?)kv.Value?["state"] ?? "presigned")).ToList();
    }

    /// <summary>The presigned GET of a staged video (a compute node pulls the video it was given from R2); 404 once it has been copied away.</summary>
    public async Task<string> VideoUrlAsync(string id, CancellationToken ct) =>
        (string?)(await CallAsync(HttpMethod.Get, "/stage/video/" + Uri.EscapeDataString(id), null, ct))["url"] ?? throw new StageException($"stage/video/{id}: no url in the answer", 502);

    /// <summary>GET /stage/get/&lt;uploadId&gt;?name=: a presigned GET of one staged object (404: not staged, or past the 7-day lifecycle).</summary>
    public async Task<string> GetUrlAsync(string uploadId, string name, CancellationToken ct) =>
        (string?)(await CallAsync(HttpMethod.Get, "/stage/get/" + Uri.EscapeDataString(uploadId) + "?name=" + Uri.EscapeDataString(name), null, ct))["url"] ?? throw new StageException($"stage/get/{uploadId}: no url in the answer", 502);

    /// <summary>Downloads one staged object to a file through its presigned GET; 3 retries with backoff.</summary>
    public async Task DownloadAsync(string uploadId, string name, string path, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var url = await GetUrlAsync(uploadId, name, ct);
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode >= 500 && attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); continue; }
                if (!resp.IsSuccessStatusCode) throw new StageException($"GET {uploadId}/{name}: HTTP {(int)resp.StatusCode}", (int)resp.StatusCode);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                await using var o = File.Create(path); await resp.Content.CopyToAsync(o, ct);
                return;
            }
            catch (HttpRequestException) when (attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); }
        }
    }

    /// <summary>PUT one object (or one part of a multipart upload) to a presigned URL: the body is a range of a file, re-opened on every attempt; 3 retries with backoff. Returns the ETag.</summary>
    public async Task<string?> PutRangeAsync(string url, string path, long offset, long length, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, true);
                using var content = new StreamContent(new RangeStream(fs, offset, length), 1 << 20);
                content.Headers.ContentLength = length; content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var resp = await http.SendAsync(new HttpRequestMessage(HttpMethod.Put, url) { Content = content }, ct);
                if ((int)resp.StatusCode >= 500 || (int)resp.StatusCode == 429) { if (attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); continue; } }
                if (!resp.IsSuccessStatusCode) throw new StageException($"PUT {Path.GetFileName(path)}: HTTP {(int)resp.StatusCode}", (int)resp.StatusCode);
                return resp.Headers.ETag?.Tag.Trim('"');
            }
            catch (HttpRequestException e) when (attempt < Retries) { _ = e; await wait(Backoff * Math.Pow(2, attempt), ct); }
            catch (IOException) when (attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); }
        }
    }

    // ---- /pieces: code pieces as D1 rows (workers/stage/src/pieces.mjs, docs/pieces-d1.md) ----

    /// <summary>PUT /pieces/&lt;uploadId&gt;/&lt;type&gt;: the file's bytes; the Worker splits them into 1 MB rows and replaces the (upload, type) rows in one batch, so a retry is safe.</summary>
    public async Task PutPieceAsync(string uploadId, string type, string path, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(path, ct);
                using var req = new HttpRequestMessage(HttpMethod.Put, root + "/pieces/" + Uri.EscapeDataString(uploadId) + "/" + Uri.EscapeDataString(type)) { Content = new ByteArrayContent(bytes) };
                req.Headers.Add("x-node-key", nodeKey); req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var resp = await http.SendAsync(req, ct);
                if ((int)resp.StatusCode >= 500 && attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); continue; }
                if (!resp.IsSuccessStatusCode) throw new StageException($"PUT pieces/{uploadId}/{type}: HTTP {(int)resp.StatusCode} {Scrub((await resp.Content.ReadAsStringAsync(ct)).Take(200).Aggregate("", (x, c) => x + c))}", (int)resp.StatusCode);
                return;
            }
            catch (HttpRequestException) when (attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); }
        }
    }

    /// <summary>GET /pieces/&lt;uploadId&gt;: the (type, total bytes) the Worker holds for an upload; none (404) is an empty list.</summary>
    public async Task<List<(string Type, long Size)>> PieceStatusAsync(string uploadId, CancellationToken ct)
    {
        JsonNode r;
        try { r = await CallAsync(HttpMethod.Get, "/pieces/" + Uri.EscapeDataString(uploadId), null, ct); }
        catch (StageException e) when (e.Status == 404) { return []; }
        return (r["rows"]?.AsArray() ?? []).GroupBy(x => (string)x!["type"]!).Select(g => (g.Key, g.Sum(x => (long)x!["size"]!))).ToList();
    }

    public async Task<PiecesTail> TailAsync(int limit, CancellationToken ct)
    {
        var r = await CallAsync(HttpMethod.Get, "/pieces/tail?limit=" + limit, null, ct);
        return new PiecesTail((r["rows"]?.AsArray() ?? []).Select(x => new PieceRow((long)x!["id"]!, (string)x["upload"]!, (string)x["type"]!, (int)x["chunk"]!, (long)x["size"]!)).ToList(), (long)(r["uncoveredBytes"] ?? 0), (long)(r["uncoveredRows"] ?? 0), r["complete"]?.GetValue<bool>() ?? true);
    }

    /// <summary>GET /pieces/rows?ids=: the rows' bytes concatenated in id order (the caller passes at most 64 ids).</summary>
    public async Task<byte[]> RowsAsync(IReadOnlyList<long> ids, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, root + "/pieces/rows?ids=" + string.Join(',', ids)); req.Headers.Add("x-node-key", nodeKey);
                using var resp = await http.SendAsync(req, ct);
                if ((int)resp.StatusCode >= 500 && attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); continue; }
                if (!resp.IsSuccessStatusCode) throw new StageException($"GET pieces/rows: HTTP {(int)resp.StatusCode}", (int)resp.StatusCode);
                return await resp.Content.ReadAsByteArrayAsync(ct);
            }
            catch (HttpRequestException) when (attempt < Retries) { await wait(Backoff * Math.Pow(2, attempt), ct); }
        }
    }

    public async Task<bool> ClaimAsync(string holder, CancellationToken ct)
    {
        try { await CallAsync(HttpMethod.Post, "/pieces/consolidate/claim", new JsonObject { ["holder"] = holder }, ct); return true; }
        catch (StageException e) when (e.Status == 409) { return false; }
    }
    public async Task ReleaseAsync(string holder, CancellationToken ct) => await CallAsync(HttpMethod.Post, "/pieces/consolidate/release", new JsonObject { ["holder"] = holder }, ct);
    public async Task<int> CoverAsync(string holder, string segment, IReadOnlyList<long> rows, JsonNode ranges, CancellationToken ct) =>
        (int)((await CallAsync(HttpMethod.Post, "/pieces/cover", new JsonObject { ["holder"] = holder, ["segment"] = segment, ["rows"] = new JsonArray(rows.Select(i => (JsonNode)i).ToArray()), ["ranges"] = ranges }, ct))["covered"] ?? 0);
    public async Task<int> PruneAsync(string holder, string segment, CancellationToken ct) =>
        (int)((await CallAsync(HttpMethod.Post, "/pieces/prune", new JsonObject { ["holder"] = holder, ["segment"] = segment, ["verified"] = true }, ct))["deleted"] ?? 0);
    /// <summary>POST /pieces/segment-url: a presigned URL for one object of the search bucket (GET, PUT or HEAD).</summary>
    public async Task<string> SegmentUrlAsync(string key, string method, CancellationToken ct) =>
        (string?)(await CallAsync(HttpMethod.Post, "/pieces/segment-url", new JsonObject { ["key"] = key, ["method"] = method }, ct))["url"] ?? throw new StageException("segment-url: no url in the answer", 502);

    public static async Task<string> Md5Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        return Convert.ToHexString(await MD5.HashDataAsync(fs, ct)).ToLowerInvariant();
    }
}

public sealed class StageException(string message, int status) : Exception(StageClient.Scrub(message)) { public int Status { get; } = status; }

/// <summary>A read-only window of a stream (one part of a multipart upload); it never reads past <c>length</c> bytes.</summary>
public sealed class RangeStream : Stream
{
    readonly Stream inner; readonly long start, length; long pos;
    public RangeStream(Stream inner, long start, long length) { this.inner = inner; this.start = start; this.length = length; inner.Seek(start, SeekOrigin.Begin); }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => pos; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, (int)Math.Min(count, length - pos)); pos += n; return n; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { var n = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, length - pos)], ct); pos += n; return n; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
