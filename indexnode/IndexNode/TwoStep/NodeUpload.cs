using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>Multipart policy: a file over <see cref="MultipartOver"/> goes up in parts of <see cref="PartSize"/> (the last one shorter), at most <see cref="PartsInFlight"/> at a time.</summary>
public sealed record UploadOptions(long MultipartOver = 100L << 20, long PartSize = 64L << 20, int PartsInFlight = 4)
{
    /// <summary>The parts of a file of <paramref name="size"/> bytes: one part for a file up to the threshold, else equal parts and a short last one (R2: every part but the last the same size, at least 5 MiB).</summary>
    public List<(int N, long Offset, long Length)> Plan(long size)
    {
        if (size <= MultipartOver) return [(1, 0, size)];
        var parts = new List<(int, long, long)>(); long off = 0; int n = 1;
        while (off < size) { var len = Math.Min(PartSize, size - off); parts.Add((n++, off, len)); off += len; }
        return parts;
    }
}

/// <summary>
/// `indexnode node upload --from &lt;dir&gt; --stage-url &lt;base&gt; --node-key-env NODE_KEY`: the second step of a runner node. For every finished `&lt;dir&gt;/&lt;id&gt;/`:
/// status (what the Worker already has complete is skipped), presign, PUT (multipart over 100 MB, 4 parts in flight, 3 retries with backoff), complete with sizes and MD5s, then the pieces the same way.
/// Items listed in `&lt;dir&gt;/released.json` (not started before the drain, or failed) are given back with /stage/release. The only secrets here are the node key and presigned URLs: neither is printed.
/// </summary>
public static class NodeUpload
{
    public sealed record IdSummary(string Id, int Files, int Skipped, long Bytes, double Seconds);
    public sealed record Summary(List<IdSummary> Ids, int Released, double Seconds)
    {
        public int Files => Ids.Sum(i => i.Files); public long Bytes => Ids.Sum(i => i.Bytes);
    }

    /// <summary>The finished item folders of <paramref name="dir"/> (compute moves a folder here only when the item is complete; dot-folders are work in progress).</summary>
    public static List<string> Ids(string dir) =>
        Directory.Exists(dir) ? Directory.GetDirectories(dir).Select(Path.GetFileName).Where(n => n != null && !n.StartsWith('.')).Select(n => n!).OrderBy(n => n, StringComparer.Ordinal).ToList() : [];

    /// <summary>The files of one item, relative names with '/', pieces/ included.</summary>
    public static List<(string Name, string Path, long Size)> FilesOf(string dir, string id)
    {
        var root = Path.Combine(dir, id);
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => (Name: Path.GetRelativePath(root, f).Replace('\\', '/'), Path: f, Size: new FileInfo(f).Length)).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
    }

    public static async Task<Summary> UploadAsync(StageClient client, string dir, UploadOptions opt, Action<string> say, CancellationToken ct)
    {
        var total = Stopwatch.StartNew(); var done = new List<IdSummary>();
        foreach (var id in Ids(dir)) { ct.ThrowIfCancellationRequested(); done.Add(await UploadOneAsync(client, dir, id, opt, ct)); var s = done[^1]; say($"upload {id}: {s.Files} file(s) ({s.Skipped} already there), {s.Bytes} bytes, {s.Seconds:F1} s"); }
        int released = await ReleaseAsync(client, dir, say, ct);
        var sum = new Summary(done, released, total.Elapsed.TotalSeconds);
        say($"upload total: {done.Count} item(s), {sum.Files} file(s), {sum.Bytes} bytes, {released} released, {sum.Seconds:F1} s");
        return sum;
    }

    public static async Task<IdSummary> UploadOneAsync(StageClient client, string dir, string id, UploadOptions opt, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var all = FilesOf(dir, id);
        var have = (await client.StatusAsync(id, ct)).Where(f => f.Complete).ToDictionary(f => f.Name, f => f.Size, StringComparer.Ordinal);
        int skipped = 0; long bytes = 0; int files = 0;
        // the item's files first, its pieces after them (the Worker verifies the files at complete; the pieces feed consolidation)
        foreach (bool pieces in new[] { false, true })
        {
            var group = all.Where(f => f.Name.StartsWith("pieces/", StringComparison.Ordinal) == pieces).ToList();
            var todo = group.Where(f => !(have.TryGetValue(f.Name, out var sz) && sz == f.Size)).ToList();
            skipped += group.Count - todo.Count;
            if (todo.Count == 0) continue;
            var asks = todo.Select(f => new StageClient.FileAsk(f.Name, f.Size, opt.Plan(f.Size).Count)).ToList();
            var presigned = (await client.PresignAsync(id, asks, pieces, ct)).ToDictionary(p => p.Name, StringComparer.Ordinal);
            using var gate = new SemaphoreSlim(opt.PartsInFlight);
            var results = new List<StageClient.FileDone>(); var lk = new object();
            await Task.WhenAll(todo.Select(async f =>
            {
                if (!presigned.TryGetValue(f.Name, out var p)) throw new StageException($"presign: no answer for {f.Name}", 502);
                if (p.Complete) { lock (lk) skipped++; return; }
                var plan = opt.Plan(f.Size);
                if (p.Urls.Length != plan.Count) throw new StageException($"presign: {f.Name} needs {plan.Count} url(s), got {p.Urls.Length}", 502);
                var etags = new (int N, string Etag)[plan.Count];
                var md5 = StageClient.Md5Async(f.Path, ct);
                await Task.WhenAll(plan.Select(async (pt, i) =>
                {
                    await gate.WaitAsync(ct);
                    try { etags[i] = (pt.N, await client.PutRangeAsync(p.Urls[i], f.Path, pt.Offset, pt.Length, ct) ?? ""); }
                    finally { gate.Release(); }
                }));
                var done = new StageClient.FileDone(f.Name, f.Size, await md5, plan.Count > 1 ? etags : null);
                lock (lk) { results.Add(done); files++; bytes += f.Size; }
            }));
            if (results.Count > 0) await client.CompleteAsync(id, results.OrderBy(r => r.Name, StringComparer.Ordinal), pieces, ct);
        }
        return new IdSummary(id, files, skipped, bytes, sw.Elapsed.TotalSeconds);
    }

    /// <summary>released.json (a list of {id, reason}) written by compute: the items it did not start before the drain, or could not finish. Each is given back; the file is then renamed so a rerun does not repeat it.</summary>
    public static async Task<int> ReleaseAsync(StageClient client, string dir, Action<string> say, CancellationToken ct)
    {
        var f = Path.Combine(dir, ReleasedFile); if (!File.Exists(f)) return 0;
        var list = JsonNode.Parse(await File.ReadAllTextAsync(f, ct))?.AsArray() ?? [];
        foreach (var x in list) { var id = (string)x!["id"]!; await client.ReleaseAsync(id, (string?)x["reason"], ct); say($"upload {id}: released ({(string?)x["reason"]})"); }
        File.Move(f, Path.Combine(dir, "released.done.json"), true);
        return list.Count;
    }
    public const string ReleasedFile = "released.json";

    public static async Task<int> RunAsync(Args a)
    {
        var from = a.Get("from") ?? throw new ArgumentException("node upload --from <dir> --stage-url <base> --node-key-env NODE_KEY");
        var url = a.Get("stage-url") ?? throw new ArgumentException("node upload needs --stage-url <dh-stage base>");
        var keyEnv = a.Get("node-key-env") ?? "NODE_KEY";
        var key = Environment.GetEnvironmentVariable(keyEnv); if (string.IsNullOrEmpty(key)) throw new ArgumentException($"node upload: environment variable {keyEnv} is empty");
        Redact.Register(key);
        using var cts = new CancellationTokenSource(); Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        using var http = Commands.NewHttp();
        var opt = new UploadOptions(); if (a.Get("part-mb") is { } pm) opt = opt with { PartSize = long.Parse(pm) << 20 }; if (a.Get("multipart-over-mb") is { } mo) opt = opt with { MultipartOver = long.Parse(mo) << 20 };
        try { await UploadAsync(new StageClient(http, url, key), from, opt, Console.WriteLine, cts.Token); return 0; }
        catch (StageException e) { Console.Error.WriteLine("node upload: " + e.Message); return 1; }
    }
}
