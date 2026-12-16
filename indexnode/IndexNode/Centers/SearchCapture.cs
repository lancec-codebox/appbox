using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.150 (owner, 2026-12-05; `serve --capture-searches`, off): the service keeps every picture it is asked to search with (scene search and actor search) and what it answered, so a later version can be run
/// on the same pictures and its answers compared with these before it is released. Two blobs per search under <c>captures/&lt;day&gt;/</c> of the index: the picture as it was sent, and a .json with the route,
/// the request's fields, the service version and the answer (without the answer's own pictures, the "jpeg" values: they are cut from the picture that is kept). Written after the answer is made, in the
/// background: a capture never delays or fails a search; a fault is counted and logged. Nothing is kept for a search without a picture (a vector) or for one that failed.
/// </summary>
public sealed class SearchCapture(IStore store, Paths paths, string version)
{
    long saved, failed, pendingBytes, pending;
    /// <summary>2026-12-16: the pictures whose two writes have not finished (exact: their lengths). Nothing else is kept in memory.</summary>
    public MemoryHolder MemoryHolder() => new("search-capture.pending-images", Interlocked.Read(ref pendingBytes), Interlocked.Read(ref pending));
    public JsonObject Counters() => new() { ["saved"] = Interlocked.Read(ref saved), ["failed"] = Interlocked.Read(ref failed) };
    public static string Dir(Paths p) => p.Prefix + "captures/";
    /// <summary>The write of the last capture (tests wait for it).</summary>
    public Task Last { get; private set; } = Task.CompletedTask;

    /// <summary>Keeps one search. Returns at once; the two writes run in the background. The answer is copied here, so the caller's object can go to the response.</summary>
    public void Save(string route, byte[] image, string? fileName, JsonObject fields, JsonObject answer)
    {
        var at = DateTimeOffset.UtcNow; var copy = Strip(answer);
        Interlocked.Add(ref pendingBytes, image.Length); Interlocked.Increment(ref pending);
        Last = Task.Run(async () =>
        {
            try { await SaveAsync(route, image, fileName, fields, copy, at, CancellationToken.None); Interlocked.Increment(ref saved); }
            catch (Exception e) { Interlocked.Increment(ref failed); Log.Info("serve: capture not saved: " + Redact.Sas(e.Message)); }
            finally { Interlocked.Add(ref pendingBytes, -image.Length); Interlocked.Decrement(ref pending); }
        });
    }

    /// <summary>Writes the picture and the record; returns their common name without the extension. The time is the service's own clock (a label, compared with nothing).</summary>
    public async Task<string> SaveAsync(string route, byte[] image, string? fileName, JsonObject fields, JsonObject answer, DateTimeOffset at, CancellationToken ct)
    {
        string sha = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant(); var (ext, type) = Kind(image);
        string stem = $"{Dir(paths)}{at:yyyy-MM-dd}/{at:HHmmss}-{route}-{sha[..12]}";
        await store.PutAsync(stem + "." + ext, image, null, null, false, ct, type);
        var doc = new JsonObject
        {
            ["at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), ["route"] = route, ["service"] = version,
            ["image"] = new JsonObject { ["blob"] = stem + "." + ext, ["bytes"] = image.Length, ["sha256"] = sha, ["fileName"] = string.IsNullOrEmpty(fileName) ? null : fileName },
            ["fields"] = fields, ["answer"] = answer,
        };
        await store.PutAsync(stem + ".json", Encoding.UTF8.GetBytes(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true })), null, null, false, ct);
        return stem;
    }

    static (string Ext, string Type) Kind(byte[] b) =>
        b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 ? ("jpg", "image/jpeg")
        : b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? ("png", "image/png")
        : b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P' ? ("webp", "image/webp")
        : ("bin", "application/octet-stream");

    /// <summary>A copy of the answer without its "jpeg" values (base64 pictures the service made from the picture it was sent).</summary>
    public static JsonObject Strip(JsonObject answer)
    {
        static JsonNode? Copy(JsonNode? n) => n switch
        {
            JsonObject o => new JsonObject(o.Where(kv => kv.Key != "jpeg").Select(kv => KeyValuePair.Create(kv.Key, Copy(kv.Value)))),
            JsonArray a => new JsonArray(a.Select(Copy).ToArray()),
            null => null,
            _ => n.DeepClone(),
        };
        return (JsonObject)Copy(answer)!;
    }
}
