using System.Diagnostics;
using System.Text;

namespace IndexNode;

/// <summary>
/// The frames of a clip search hit: one stored frame's JPEG, a ranged read of the drama's frames chunk (frames.zip's mjpeg entry). Reads only; a ghosted frames.zip may be hydrated in place (owner rule: reads may hydrate, the ghosting job re-ghosts).
/// </summary>
public sealed class ClipFrames(IStore store)
{
    /// <summary>One stored frame's JPEG bytes: a ranged read of the drama's frames chunk (a ghosted frames.zip is made readable the usual way).</summary>
    /// <summary>When set (the store's read SAS), frames are read with plain ranged GETs on frames.zip (its directory read once per drama and cached), not through the metered store:
    /// a page of 50 frames would otherwise spend the whole 200-ops-a-minute budget. Reads only.</summary>
    public string? RawSas { get; init; }
    /// <summary>When set, a frames.zip found ghosted (0 bytes) is hydrated in place first (Nexis: commit its blocks), as `dev hydrate` does. Owner rule: reads may hydrate; the ghosting job re-ghosts later.</summary>
    public RestStore? Hydrator { get; init; }
    static readonly HttpClient raw = new() { Timeout = TimeSpan.FromSeconds(60) };
    // Lazy: GetOrAdd may run its factory twice under a race; Lazy makes sure only one HEAD/hydrate/directory read runs per drama.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Dictionary<string, long>>>> zipDirs = new();

    /// <summary>2026-12-16: the zip directories kept (an estimate of 120 B an entry, about 300 entries a drama).</summary>
    public MemoryHolder MemoryHolder() => new("clip-frames.zip-directories", zipDirs.Count * 36_000L, zipDirs.Count, false);

    string RawUrl(string blob) { var i = RawSas!.IndexOf('?'); return RawSas[..i].TrimEnd('/') + "/" + blob + RawSas[i..]; }
    static async Task<byte[]> RangeAsync(string url, long off, long len, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url); req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(off, off + len - 1); req.Headers.Add("x-ms-version", "2021-12-02");
        using var r = await raw.SendAsync(req, ct);
        if ((int)r.StatusCode == 416) throw new GhostedRead();
        if (!r.IsSuccessStatusCode) throw new FileNotFoundException($"frames.zip read answered {(int)r.StatusCode}");
        return await r.Content.ReadAsByteArrayAsync(ct);
    }
    /// <summary>A ranged read answered 416: the blob shrank under us (the ghosting job re-ghosted it to 0 bytes).</summary>
    sealed class GhostedRead() : FileNotFoundException("frames.zip read answered 416");
    /// <summary>Entry name -> absolute offset of its (stored) data in frames.zip.</summary>
    async Task<Dictionary<string, long>> ZipDirAsync(string url, CancellationToken ct)
    {
        using var hreq = new HttpRequestMessage(HttpMethod.Head, url); hreq.Headers.Add("x-ms-version", "2021-12-02");
        using var h = await raw.SendAsync(hreq, ct); if (!h.IsSuccessStatusCode) throw new FileNotFoundException($"frames.zip answered {(int)h.StatusCode}");
        long size = h.Content.Headers.ContentLength ?? 0;
        if (size < 22 && Hydrator != null)
        {
            var blob = url[(url.IndexOf("/index/", StringComparison.Ordinal) + 1)..url.IndexOf('?')];
            var sw = Stopwatch.StartNew(); await NexisAccess.PrepareAsync(Hydrator, blob, ct); size = (await Hydrator.HeadAsync(blob, ct))?.Size ?? 0;
            Log.Info($"serve: clip: hydrated {blob} ({size / 1048576.0:0} MB) in {sw.ElapsedMilliseconds} ms");
        }
        if (size < 22) throw new FileNotFoundException("frames.zip is empty (ghosted)");
        int tailLen = (int)Math.Min(size, 65_557); var tail = await RangeAsync(url, size - tailLen, tailLen, ct);
        int e = -1; for (int i = tail.Length - 22; i >= 0; i--) if (BitConverter.ToUInt32(tail, i) == 0x06054b50) { e = i; break; }
        if (e < 0) throw new InvalidDataException("frames.zip: no end of central directory");
        long cdSize = BitConverter.ToUInt32(tail, e + 12), cdOff = BitConverter.ToUInt32(tail, e + 16);
        var cd = await RangeAsync(url, cdOff, cdSize, ct); var map = new Dictionary<string, (long Local, int Method)>();
        for (int p = 0; p + 46 <= cd.Length && BitConverter.ToUInt32(cd, p) == 0x02014b50;)
        {
            int method = BitConverter.ToUInt16(cd, p + 10), nl = BitConverter.ToUInt16(cd, p + 28), xl = BitConverter.ToUInt16(cd, p + 30), cl = BitConverter.ToUInt16(cd, p + 32);
            map[Encoding.UTF8.GetString(cd, p + 46, nl)] = (BitConverter.ToUInt32(cd, p + 42), method); p += 46 + nl + xl + cl;
        }
        var res = new Dictionary<string, long>();
        foreach (var (name, (local, method)) in map)
        {
            if (method != 0 || !name.EndsWith(".mjpeg")) continue;
            var lh = await RangeAsync(url, local, 30, ct);
            res[name] = local + 30 + BitConverter.ToUInt16(lh, 26) + BitConverter.ToUInt16(lh, 28);
        }
        return res;
    }

    public async Task<byte[]> FrameAsync(Paths paths, string upload, string chunk, long off, int len, CancellationToken ct)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(upload, "^[A-Za-z0-9_-]{6,40}$")) throw new ArgumentException("not a video id");
        if (!System.Text.RegularExpressions.Regex.IsMatch(chunk, "^[0-9]{1,6}$")) throw new ArgumentException("not a chunk");
        if (off < 0 || len is <= 0 or > 4 << 20) throw new ArgumentException("bad range");
        byte[]? data;
        if (RawSas != null)
        {
            var url = RawUrl(paths.Video(upload, "frames.zip"));
            for (int attempt = 0; ; attempt++)
            {
                // One directory Task per drama: concurrent requests share it, and so share one hydration.
                var lazy = zipDirs.GetOrAdd(upload, _ => new Lazy<Task<Dictionary<string, long>>>(() => ZipDirAsync(url, CancellationToken.None)));
                Dictionary<string, long> dir;
                try { dir = await lazy.Value; }
                catch { zipDirs.TryRemove(new KeyValuePair<string, Lazy<Task<Dictionary<string, long>>>>(upload, lazy)); throw; }
                if (!dir.TryGetValue($"frames/{chunk}.mjpeg", out var at)) throw new FileNotFoundException("no such frames chunk");
                try { data = await RangeAsync(url, at + off, len, ct); break; }
                catch (GhostedRead) when (attempt == 0)
                {
                    // Re-ghosted since we cached its directory: drop exactly that stale Task (not a newer one another request already started),
                    // so the next GetOrAdd re-HEADs, re-hydrates (once, shared) and rebuilds the directory; then retry the read once.
                    if (zipDirs.TryRemove(new KeyValuePair<string, Lazy<Task<Dictionary<string, long>>>>(upload, lazy)))
                        Log.Info($"serve: clip: {upload} frames.zip re-ghosted (416); re-hydrating");
                }
            }
        }
        else data = (await store.GetRangeAsync(paths.Video(upload, $"frames/{chunk}.mjpeg"), off, len, null, ct)).Data;
        if (data is not { Length: > 3 } b || b[0] != 0xFF || b[1] != 0xD8) throw new FileNotFoundException("that frame could not be read");
        return b;
    }

}
