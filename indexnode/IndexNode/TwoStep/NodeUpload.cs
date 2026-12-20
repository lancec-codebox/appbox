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
/// status (what the Worker already has staged or copied is skipped), presign, PUT (multipart over 100 MB, 4 parts in flight, 3 retries with backoff), complete with sizes and MD5s, then the pieces the same way.
/// /// Items listed in `<dir>/released.json` (not started before the drain, or failed) are reported here and given back by `queue release`. The only secrets here are the node key and presigned URLs: neither is printed.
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

    /// <summary>`afterItem(false)` runs after every item's upload, `afterItem(true)` once at the end (the consolidator: threshold-gated after an item, whatever is left at the end).</summary>
    public static async Task<Summary> UploadAsync(StageClient client, string dir, UploadOptions opt, Action<string> say, CancellationToken ct, Func<bool, Task>? afterItem = null)
    {
        var total = Stopwatch.StartNew(); var done = new List<IdSummary>();
        foreach (var id in Ids(dir)) { ct.ThrowIfCancellationRequested(); done.Add(await UploadOneAsync(client, dir, id, opt, ct)); var s = done[^1]; say($"upload {id}: {s.Files} file(s) ({s.Skipped} already there), {s.Bytes} bytes, {s.Seconds:F1} s"); if (afterItem != null) await afterItem(false); }
        if (afterItem != null) await afterItem(true);
        int released = await ReleaseAsync(client, dir, say, ct);
        var sum = new Summary(done, released, total.Elapsed.TotalSeconds);
        say($"upload total: {done.Count} item(s), {sum.Files} file(s), {sum.Bytes} bytes, {released} released, {sum.Seconds:F1} s");
        return sum;
    }

    /// <summary>The Worker's file names hold no '/': a file in a sub-folder of the item (pieces/, search/) goes up as its own upload `&lt;id&gt;.&lt;dir&gt;` with destPrefix `index/&lt;id&gt;/&lt;dir&gt;`.</summary>
    public static (string UploadId, string? DestPrefix, string Leaf) Split(string id, string name)
    {
        var i = name.LastIndexOf('/'); if (i < 0) return (id, null, name);
        var dir = name[..i]; return (id + "." + dir.Replace('/', '.'), (id.StartsWith("_stage-test-", StringComparison.Ordinal) ? "index/_stage-test/" : "index/videos/") + $"{id}/{dir}", name[(i + 1)..]);
    }

    public static async Task<IdSummary> UploadOneAsync(StageClient client, string dir, string id, UploadOptions opt, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew(); int skipped = 0, files = 0; long bytes = 0;
        var groups = FilesOf(dir, id).Select(f => (F: f, S: Split(id, f.Name))).GroupBy(x => (x.S.UploadId, x.S.DestPrefix))
            .OrderBy(g => g.Key.DestPrefix == null ? 0 : g.Key.DestPrefix.EndsWith("/pieces", StringComparison.Ordinal) ? 2 : 1).ThenBy(g => g.Key.UploadId, StringComparer.Ordinal);   // the item's own files first, its pieces last
        foreach (var g in groups)
        {
            var (uploadId, destPrefix) = g.Key;
            if (destPrefix != null && destPrefix.EndsWith("/pieces", StringComparison.Ordinal))
            {   // code pieces are D1 rows, not objects: PUT /pieces/<id>/<file name>; what the Worker already holds with the same size is skipped
                var held = (await client.PieceStatusAsync(id, ct)).ToDictionary(x => x.Type, x => x.Size, StringComparer.Ordinal);
                foreach (var x in g.Select(x => (Leaf: x.S.Leaf, x.F.Path, x.F.Size)))
                {
                    if (held.TryGetValue(x.Leaf, out var sz) && sz == x.Size) { skipped++; continue; }
                    await client.PutPieceAsync(id, x.Leaf, x.Path, ct); files++; bytes += x.Size;
                }
                continue;
            }
            var have = (await client.StatusAsync(uploadId, ct)).Where(f => f.Staged).ToDictionary(f => f.Name, f => f.Size, StringComparer.Ordinal);
            var todo = g.Select(x => (Leaf: x.S.Leaf, x.F.Path, x.F.Size)).Where(f => !(have.TryGetValue(f.Leaf, out var sz) && sz == f.Size)).ToList();
            skipped += g.Count() - todo.Count;
            if (todo.Count == 0) continue;
            var presigned = (await client.PresignAsync(uploadId, destPrefix, todo.Select(f => { var plan = opt.Plan(f.Size); return new StageClient.FileAsk(f.Leaf, f.Size, plan.Count, plan.Count > 1 ? opt.PartSize : 0); }), ct)).ToDictionary(p => p.Name, StringComparer.Ordinal);
            using var gate = new SemaphoreSlim(opt.PartsInFlight);
            var results = new List<StageClient.FileDone>(); var lk = new object();
            await Task.WhenAll(todo.Select(async f =>
            {
                if (!presigned.TryGetValue(f.Leaf, out var p)) throw new StageException($"presign: no answer for {f.Leaf}", 502);
                var md5 = StageClient.Md5Async(f.Path, ct);
                if (!p.Multipart)
                {
                    if (p.Url == null) throw new StageException($"presign: no url for {f.Leaf}", 502);
                    await gate.WaitAsync(ct); try { await client.PutRangeAsync(p.Url, f.Path, 0, f.Size, ct); } finally { gate.Release(); }
                    lock (lk) { results.Add(new StageClient.FileDone(f.Leaf, f.Size, md5.Result, null)); files++; bytes += f.Size; }
                    return;
                }
                if (p.Parts.Sum(x => x.Size) != f.Size) throw new StageException($"presign: the parts of {f.Leaf} add up to {p.Parts.Sum(x => x.Size)}, not {f.Size}", 502);
                var etags = new (int N, string Etag)[p.Parts.Count]; long off = 0; var offs = p.Parts.Select(x => { var o = off; off += x.Size; return o; }).ToList();
                await Task.WhenAll(p.Parts.Select(async (pt, i) =>
                {
                    await gate.WaitAsync(ct);
                    try { etags[i] = (pt.N, await client.PutRangeAsync(pt.Url, f.Path, offs[i], pt.Size, ct) ?? ""); }
                    finally { gate.Release(); }
                }));
                lock (lk) { results.Add(new StageClient.FileDone(f.Leaf, f.Size, md5.Result, etags)); files++; bytes += f.Size; }
            }));
            if (results.Count > 0) await client.CompleteAsync(uploadId, results.OrderBy(r => r.Name, StringComparer.Ordinal), ct);
        }
        return new IdSummary(id, files, skipped, bytes, sw.Elapsed.TotalSeconds);
    }

    /// <summary>released.json (a list of {id, reason}) written by compute: the items it did not start before the drain, or could not finish. The Worker has no release route: their reservations go back with `queue release --ids released.json` (the workflow's last step), so the file stays where it is.</summary>
    public static Task<int> ReleaseAsync(StageClient client, string dir, Action<string> say, CancellationToken ct)
    {
        _ = client; var f = Path.Combine(dir, ReleasedFile); if (!File.Exists(f)) return Task.FromResult(0);
        var list = JsonNode.Parse(File.ReadAllText(f))?.AsArray() ?? [];
        foreach (var x in list) say($"upload {(string)x!["id"]!}: not done ({(string?)x["reason"]}); in {ReleasedFile} for queue release");
        return Task.FromResult(list.Count);
    }
    public static List<string> ReleasedIds(string file) => (JsonNode.Parse(File.ReadAllText(file))?.AsArray() ?? []).Select(x => (string)x!["id"]!).ToList();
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
        var stage = new StageClient(http, url, key); Func<bool, Task>? hook = null;
        if (a.Has("consolidate"))
        {   // --consolidate [--threshold-mb 10 --segment-cap-mb 100]: after each item when the D1 tail passes the threshold, and at the end for whatever is left
            var co = Consolidate.FromArgs(a); var store = new R2SegmentStore(stage, http);
            hook = async last => { var r = await Consolidate.RunAsync(stage, store, last ? co with { ThresholdBytes = 1 } : co, Console.WriteLine, cts.Token); _ = r; };
        }
        try { await UploadAsync(stage, from, opt, Console.WriteLine, cts.Token, hook); return 0; }
        catch (StageException e) { Console.Error.WriteLine("node upload: " + e.Message); return 1; }
    }
}
