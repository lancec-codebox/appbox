using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

public sealed record PieceRow(long Id, string Upload, string Type, int Chunk, long Size);
public sealed record PiecesTail(List<PieceRow> Rows, long UncoveredBytes, long UncoveredRows, bool Complete);

/// <summary>What the consolidator needs of the stage Worker's /pieces routes (<see cref="StageClient"/> is the real one; tests use a fake).</summary>
public interface IPiecesApi
{
    Task<PiecesTail> TailAsync(int limit, CancellationToken ct);
    Task<byte[]> RowsAsync(IReadOnlyList<long> ids, CancellationToken ct);
    Task<bool> ClaimAsync(string holder, CancellationToken ct);
    Task ReleaseAsync(string holder, CancellationToken ct);
    Task<int> CoverAsync(string holder, string segment, IReadOnlyList<long> rows, JsonNode ranges, CancellationToken ct);
    Task<int> PruneAsync(string holder, string segment, CancellationToken ct);
}

/// <summary>The search bucket: whole-object reads and writes by key, a byte-range read and a size (HEAD). The real one goes through presigned URLs from the stage Worker.</summary>
public interface ISegmentStore
{
    Task<byte[]?> GetAsync(string key, CancellationToken ct);
    Task PutAsync(string key, byte[] bytes, CancellationToken ct);
    Task<byte[]?> GetRangeAsync(string key, long offset, long length, CancellationToken ct);
    Task<long?> HeadAsync(string key, CancellationToken ct);
}

/// <summary>Presigned R2 access to the search bucket: each call asks the stage Worker for a URL (POST /pieces/segment-url) and uses it; no URL or signature is ever printed.</summary>
public sealed class R2SegmentStore(StageClient stage, HttpClient http) : ISegmentStore
{
    async Task<HttpResponseMessage> Send(string key, string method, HttpContent? body, long? from, long? len, CancellationToken ct)
    {
        var url = await stage.SegmentUrlAsync(key, method, ct);
        var req = new HttpRequestMessage(new HttpMethod(method), url) { Content = body };
        if (from != null) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, from + len - 1);
        try { return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) { throw new StageException(e.Message, 502); }
    }
    public async Task<byte[]?> GetAsync(string key, CancellationToken ct)
    {
        using var r = await Send(key, "GET", null, null, null, ct); if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!r.IsSuccessStatusCode) throw new StageException($"GET {key}: HTTP {(int)r.StatusCode}", (int)r.StatusCode); return await r.Content.ReadAsByteArrayAsync(ct);
    }
    public async Task PutAsync(string key, byte[] bytes, CancellationToken ct)
    {
        using var r = await Send(key, "PUT", new ByteArrayContent(bytes), null, null, ct);
        if (!r.IsSuccessStatusCode) throw new StageException($"PUT {key}: HTTP {(int)r.StatusCode}", (int)r.StatusCode);
    }
    public async Task<byte[]?> GetRangeAsync(string key, long offset, long length, CancellationToken ct)
    {
        using var r = await Send(key, "GET", null, offset, length, ct); if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!r.IsSuccessStatusCode) throw new StageException($"GET {key} range: HTTP {(int)r.StatusCode}", (int)r.StatusCode); return await r.Content.ReadAsByteArrayAsync(ct);
    }
    public async Task<long?> HeadAsync(string key, CancellationToken ct)
    {
        using var r = await Send(key, "HEAD", null, null, null, ct); if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!r.IsSuccessStatusCode) throw new StageException($"HEAD {key}: HTTP {(int)r.StatusCode}", (int)r.StatusCode); return r.Content.Headers.ContentLength;
    }
}

public sealed record ConsolidateOptions(long ThresholdBytes = 10L << 20, long SegmentCapBytes = 100L << 20, bool DryRun = false, string Holder = "node", string Prefix = "segments/m1/");
public sealed record ConsolidateResult(string Outcome, int Appends, long Bytes, IReadOnlyList<string> Segments, int Pruned, long TailBytes);

/// <summary>
/// `indexnode consolidate` (design: serverless-processing-flow.md section 6). When the uncovered D1 tail passes the threshold: claim the lock, read the tail rows in insert order, append them to the open segment
/// (download it, concatenate, upload it whole; a segment that would pass the cap is closed and the next one opened), write the segment's manifest entry, cover the rows, read the appended range back,
/// and only then prune the covered rows; release the lock. Segment names follow the search Worker: segments/m1/seg-NNNN.bin with seg-NNNN.json {name, bytes, frames, uploads:[{id, offset, bytes, frames}]}
/// (here each entry also has the piece `type`, and the manifest has `lastRow`: the highest row id inside it, which makes a crash between the manifest and the cover redo as a cover only).
/// </summary>
public static class Consolidate
{
    const int RowsPerRead = 64, TailLimit = 10000;
    const string StateName = "pieces-state.json";
    static string SegName(int n) => "seg-" + n.ToString("D4");

    sealed class Manifest
    {
        public string Name = ""; public long Bytes, LastRow; public long Frames; public List<JsonNode> Uploads = [];
        public JsonObject ToJson() => new() { ["name"] = Name, ["bytes"] = Bytes, ["frames"] = Frames, ["lastRow"] = LastRow, ["uploads"] = new JsonArray(Uploads.Select(u => u.DeepClone()).ToArray()) };
        public static Manifest From(JsonNode j) => new() { Name = (string)j["name"]!, Bytes = (long)j["bytes"]!, Frames = (long)(j["frames"] ?? 0), LastRow = (long)(j["lastRow"] ?? 0), Uploads = (j["uploads"]?.AsArray() ?? []).Select(x => x!.DeepClone()).ToList() };
    }

    public static async Task<ConsolidateResult> RunAsync(IPiecesApi api, ISegmentStore store, ConsolidateOptions o, Action<string> say, CancellationToken ct)
    {
        var tail = await api.TailAsync(TailLimit, ct);
        if (tail.UncoveredRows == 0 || tail.UncoveredBytes < Math.Max(1, o.ThresholdBytes)) { say($"consolidate: tail {tail.UncoveredBytes} bytes in {tail.UncoveredRows} row(s), below the {o.ThresholdBytes} threshold"); return new("below-threshold", 0, 0, [], 0, tail.UncoveredBytes); }
        var state = await LoadStateAsync(store, o, ct);
        if (o.DryRun)
        {
            var m = await LoadManifestAsync(store, o, state, ct);
            say($"consolidate (dry run): would append {tail.UncoveredRows} row(s), {tail.UncoveredBytes} bytes to {o.Prefix}{state}.bin (now {m.Bytes} bytes, cap {o.SegmentCapBytes})"); return new("dry-run", 0, 0, [], 0, tail.UncoveredBytes);
        }
        if (!await api.ClaimAsync(o.Holder, ct)) { say("consolidate: another node holds the lock"); return new("held", 0, 0, [], 0, tail.UncoveredBytes); }
        int appends = 0, pruned = 0; long bytes = 0; var segs = new List<string>();
        try
        {
            state = await LoadStateAsync(store, o, ct);   // under the lock
            for (;;)
            {
                tail = await api.TailAsync(TailLimit, ct); if (tail.Rows.Count == 0) break;
                var man = await LoadManifestAsync(store, o, state, ct);
                // rows already inside the segment (a crash after its manifest, before the cover): cover only
                var inside = tail.Rows.Where(r => r.Id <= man.LastRow).ToList();
                if (inside.Count > 0)
                {
                    await api.CoverAsync(o.Holder, man.Name, inside.Select(r => r.Id).ToList(), new JsonArray(), ct);
                    if (await store.HeadAsync(o.Prefix + man.Name + ".bin", ct) != man.Bytes) throw new InvalidOperationException($"segment {man.Name} is not {man.Bytes} bytes: not pruned");
                    pruned += await api.PruneAsync(o.Holder, man.Name, ct); say($"consolidate: {inside.Count} row(s) were already in {man.Name}: covered and pruned"); continue;
                }
                // the next batch: whole (upload, type) groups in insert order while they fit the cap
                var groups = tail.Rows.GroupBy(r => (r.Upload, r.Type)).Select(g => g.OrderBy(r => r.Id).ToList()).OrderBy(g => g[0].Id).ToList();
                var batch = new List<List<PieceRow>>(); long size = 0;
                foreach (var g in groups) { var gs = g.Sum(r => r.Size); if (man.Bytes + size + gs > o.SegmentCapBytes && (batch.Count > 0 || man.Bytes > 0)) break; batch.Add(g); size += gs; }
                if (batch.Count == 0)   // the open segment is full: close it, open the next
                {
                    var next = int.Parse(man.Name[4..]) + 1; state = SegName(next); await SaveStateAsync(store, o, state, ct); say($"consolidate: {man.Name} is full ({man.Bytes} bytes), opened {state}"); continue;
                }
                var rows = batch.SelectMany(g => g).ToList(); var data = new byte[size]; int at = 0;
                foreach (var chunk in rows.Chunk(RowsPerRead))
                {
                    var got = await api.RowsAsync(chunk.Select(r => r.Id).ToList(), ct);
                    if (got.Length != chunk.Sum(r => r.Size)) throw new InvalidOperationException($"rows {chunk[0].Id}..{chunk[^1].Id}: got {got.Length} bytes, the tail said {chunk.Sum(r => r.Size)}");
                    got.CopyTo(data, at); at += got.Length;
                }
                var key = o.Prefix + man.Name + ".bin"; var baseOff = man.Bytes; byte[] whole;
                var have = man.Bytes > 0 ? await store.GetAsync(key, ct) ?? throw new InvalidOperationException($"{key} is missing but its manifest says {man.Bytes} bytes") : [];
                if (have.Length < man.Bytes) throw new InvalidOperationException($"{key} has {have.Length} bytes, its manifest says {man.Bytes}");
                bool already = have.Length == man.Bytes + size && have.AsSpan((int)man.Bytes).SequenceEqual(data);   // crash after the segment put, before the manifest: the append is there
                if (have.Length > man.Bytes && !already) throw new InvalidOperationException($"{key} has {have.Length} bytes, its manifest says {man.Bytes}: not appending on top of unknown bytes");
                if (already) whole = have; else { whole = new byte[man.Bytes + size]; Buffer.BlockCopy(have, 0, whole, 0, (int)man.Bytes); Buffer.BlockCopy(data, 0, whole, (int)man.Bytes, (int)size); await store.PutAsync(key, whole, ct); }
                var ranges = new JsonArray(); long off = baseOff;
                foreach (var g in batch)
                {
                    var len = g.Sum(r => r.Size); long frames = 0;
                    if (len >= 28 && data[(int)(off - baseOff)] == 0x49 && data[(int)(off - baseOff) + 1] == 0x58 && data[(int)(off - baseOff) + 2] == 0x46 && data[(int)(off - baseOff) + 3] == 0x43) frames = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)(off - baseOff) + 24));
                    var e = new JsonObject { ["id"] = g[0].Upload, ["type"] = g[0].Type, ["offset"] = off, ["bytes"] = len, ["frames"] = frames };
                    man.Uploads.Add(e); ranges.Add(e.DeepClone()); man.Frames += frames; off += len;
                }
                man.Bytes = whole.Length; man.LastRow = rows.Max(r => r.Id);
                await store.PutAsync(o.Prefix + man.Name + ".json", System.Text.Encoding.UTF8.GetBytes(man.ToJson().ToJsonString()), ct);
                await SaveStateAsync(store, o, man.Name, ct);
                await api.CoverAsync(o.Holder, man.Name, rows.Select(r => r.Id).ToList(), ranges, ct);
                // read the appended range back before anything is deleted
                if (await store.HeadAsync(key, ct) != whole.Length) throw new InvalidOperationException($"read-back: {key} is not {whole.Length} bytes: rows stay covered, not pruned");
                var back = await store.GetRangeAsync(key, baseOff, size, ct);
                if (back == null || !back.AsSpan().SequenceEqual(data)) throw new InvalidOperationException($"read-back: the bytes of {key} at {baseOff}..{baseOff + size} differ from what was appended: rows stay covered, not pruned");
                pruned += await api.PruneAsync(o.Holder, man.Name, ct);
                appends++; bytes += size; if (!segs.Contains(man.Name)) segs.Add(man.Name);
                say($"consolidate: appended {rows.Count} row(s), {size} bytes to {man.Name} (now {man.Bytes} bytes)");
            }
        }
        finally { try { await api.ReleaseAsync(o.Holder, ct); } catch (StageException) { } }
        return new("done", appends, bytes, segs, pruned, 0);
    }

    // the open segment's name lives in pieces-state.json; first run: the next number after the segments index/m1.json lists
    static async Task<string> LoadStateAsync(ISegmentStore store, ConsolidateOptions o, CancellationToken ct)
    {
        var s = await store.GetAsync(o.Prefix + StateName, ct);
        if (s != null) return (string)JsonNode.Parse(s)!["open"]!;
        int n = 0; var idx = await store.GetAsync("index/m1.json", ct);
        if (idx != null) n = (JsonNode.Parse(idx)?["segments"]?.AsArray() ?? []).Count;
        return SegName(n);
    }
    static Task SaveStateAsync(ISegmentStore store, ConsolidateOptions o, string open, CancellationToken ct) =>
        store.PutAsync(o.Prefix + StateName, System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["open"] = open }.ToJsonString()), ct);
    static async Task<Manifest> LoadManifestAsync(ISegmentStore store, ConsolidateOptions o, string name, CancellationToken ct)
    {
        var b = await store.GetAsync(o.Prefix + name + ".json", ct);
        return b == null ? new Manifest { Name = name } : Manifest.From(JsonNode.Parse(b)!);
    }

    public static async Task<int> RunAsync(Args a)
    {
        var url = a.Get("stage-url") ?? throw new ArgumentException("consolidate --stage-url <dh-stage base> [--threshold-mb 10] [--segment-cap-mb 100] [--dry-run] [--node-key-env NODE_KEY]");
        var keyEnv = a.Get("node-key-env") ?? "NODE_KEY"; var key = Environment.GetEnvironmentVariable(keyEnv);
        if (string.IsNullOrEmpty(key)) throw new ArgumentException($"consolidate: environment variable {keyEnv} is empty");
        Redact.Register(key);
        using var http = Commands.NewHttp(); var client = new StageClient(http, url, key);
        var o = FromArgs(a);
        try { var r = await RunAsync(client, new R2SegmentStore(client, http), o, Console.WriteLine, default); Console.WriteLine($"consolidate: {r.Outcome}, {r.Appends} append(s), {r.Bytes} bytes, {r.Pruned} row(s) pruned"); return 0; }
        catch (Exception e) when (e is StageException or InvalidOperationException) { Console.Error.WriteLine("consolidate: " + e.Message); return 1; }
    }
    public static ConsolidateOptions FromArgs(Args a) => new(
        (long)(double.Parse(a.Get("threshold-mb") ?? "10", System.Globalization.CultureInfo.InvariantCulture) * (1 << 20)),
        (long)(double.Parse(a.Get("segment-cap-mb") ?? "100", System.Globalization.CultureInfo.InvariantCulture) * (1 << 20)),
        a.Has("dry-run"), a.Get("holder") ?? ("node-" + Environment.MachineName.ToLowerInvariant()));
}
