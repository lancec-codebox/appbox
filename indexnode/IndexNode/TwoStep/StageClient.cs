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
/// Contract used (the response shapes are this client's reading of the design; the Worker follows them):
///   POST /stage/presign  {uploadId, kind?: "pieces", files:[{name,size,parts}]}   -> {files:[{name, urls:[one per part]}]}   (a file already complete is answered with {name, complete:true})
///   POST /stage/complete {uploadId, kind?, files:[{name,size,md5,parts?:[{n,etag}]}]} -> {ok, files:[{name, ok, reason?}]}
///   GET  /stage/status/&lt;id&gt;                 -> {files:[{name,size,complete}]}
///   POST /stage/release  {uploadId, reason?}  -> {ok}
///   GET  /stage/video/&lt;id&gt;                  -> {url}   (a presigned R2 GET)
/// </summary>
public sealed class StageClient(HttpClient http, string baseUrl, string nodeKey, Func<TimeSpan, CancellationToken, Task>? delay = null)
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

    public sealed record FileAsk(string Name, long Size, int Parts);
    public sealed record Presigned(string Name, bool Complete, string[] Urls);
    public sealed record FileDone(string Name, long Size, string Md5, IReadOnlyList<(int N, string Etag)>? Parts = null);
    public sealed record StatusFile(string Name, long Size, bool Complete);

    public async Task<List<Presigned>> PresignAsync(string uploadId, IEnumerable<FileAsk> files, bool pieces, CancellationToken ct)
    {
        var body = new JsonObject { ["uploadId"] = uploadId, ["files"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["name"] = f.Name, ["size"] = f.Size, ["parts"] = f.Parts }).ToArray()) };
        if (pieces) body["kind"] = "pieces";
        var r = await CallAsync(HttpMethod.Post, "/stage/presign", body, ct);
        return (r["files"]?.AsArray() ?? []).Select(x => new Presigned((string)x!["name"]!, x["complete"]?.GetValue<bool>() == true, (x["urls"]?.AsArray() ?? []).Select(u => (string)u!).ToArray())).ToList();
    }

    public async Task<JsonNode> CompleteAsync(string uploadId, IEnumerable<FileDone> files, bool pieces, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["uploadId"] = uploadId,
            ["files"] = new JsonArray(files.Select(f =>
            {
                var o = new JsonObject { ["name"] = f.Name, ["size"] = f.Size, ["md5"] = f.Md5 };
                if (f.Parts is { Count: > 0 }) o["parts"] = new JsonArray(f.Parts.Select(p => (JsonNode)new JsonObject { ["n"] = p.N, ["etag"] = p.Etag }).ToArray());
                return (JsonNode)o;
            }).ToArray()),
        };
        if (pieces) body["kind"] = "pieces";
        var r = await CallAsync(HttpMethod.Post, "/stage/complete", body, ct);
        var bad = (r["files"]?.AsArray() ?? []).Where(x => x!["ok"]?.GetValue<bool>() == false).Select(x => $"{(string?)x!["name"]}: {(string?)x["reason"] ?? "refused"}").ToList();
        if (bad.Count > 0) throw new StageException("complete refused: " + string.Join("; ", bad), 422);
        return r;
    }

    public async Task<List<StatusFile>> StatusAsync(string uploadId, CancellationToken ct)
    {
        var r = await CallAsync(HttpMethod.Get, "/stage/status/" + Uri.EscapeDataString(uploadId), null, ct);
        return (r["files"]?.AsArray() ?? []).Select(x => new StatusFile((string)x!["name"]!, x["size"]?.GetValue<long>() ?? 0, x["complete"]?.GetValue<bool>() == true)).ToList();
    }

    public Task<JsonNode> ReleaseAsync(string uploadId, string? reason, CancellationToken ct) =>
        CallAsync(HttpMethod.Post, "/stage/release", new JsonObject { ["uploadId"] = uploadId, ["reason"] = reason }, ct);

    /// <summary>The presigned GET of a staged video (a compute node pulls the video it was given from R2).</summary>
    public async Task<string> VideoUrlAsync(string id, CancellationToken ct) =>
        (string?)(await CallAsync(HttpMethod.Get, "/stage/video/" + Uri.EscapeDataString(id), null, ct))["url"] ?? throw new StageException($"stage/video/{id}: no url in the answer", 502);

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
