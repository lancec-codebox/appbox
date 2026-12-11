using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

public enum ClipKind : byte { Codes = 1, Vectors = 2 }

/// <summary>One frame of a clip record: its video time and where its JPEG lies (frames.zip chunk number, byte offset and length in that chunk's mjpeg), as the frame reader needs.</summary>
public readonly record struct ClipFrame(float T, uint Chunk, uint Off, uint Len);

/// <summary>What a record's first 256 bytes say.</summary>
public sealed record ClipHead(ClipKind Kind, int Version, int Total, int Frames, int Dim, int RowBytes, int TableOff, long RecVersion, string Upload, string Model, string Scheme)
{
    public int PayloadOff => ClipRecord.HeaderBytes;
    public long RowAt(int row) => PayloadOff + (long)row * RowBytes;
}

/// <summary>
/// 2026-12-10: one drama's record in a clip segment (a block of a block blob), self-describing, little-endian:
///   0 "CLPS", 4 u16 format version (1), 6 u8 kind (1 codes, 2 vectors), 8 u32 total length, 12 u32 frames, 16 u16 dim, 18 u16 row bytes, 20 u32 table offset, 24 u32 record version (low 32 bits of the block id's version),
///   32 upload id (48 bytes, zero padded), 80 model id (96 bytes), 176 code scheme (16 bytes), the rest of the 256 header bytes zero;
///   payload: frames x row bytes (codes: dim/8 bytes a frame, sign bits; vectors: dim float16, L2-normalised), then
///   the frame table: frames x 16 bytes (f32 time, u32 chunk, u32 offset, u32 length). A record's length is in its first 12 bytes, so a reader walks a segment from its block list or from the records themselves.
/// </summary>
public static class ClipRecord
{
    public const int HeaderBytes = 256, TableRowBytes = 16, Version = 1;
    static readonly byte[] Magic = "CLPS"u8.ToArray();

    public static byte[] Build(ClipKind kind, string upload, string model, string scheme, int dim, IReadOnlyList<ClipFrame> frames, ReadOnlySpan<byte> payload, long recVersion)
    {
        int rowBytes = kind == ClipKind.Codes ? (dim + 7) / 8 : dim * 2;
        if (payload.Length != (long)frames.Count * rowBytes) throw new ArgumentException($"{frames.Count} frames of {rowBytes} bytes want {(long)frames.Count * rowBytes} payload bytes, got {payload.Length}");
        var up = Encoding.UTF8.GetBytes(upload); var md = Encoding.UTF8.GetBytes(model); var sc = Encoding.UTF8.GetBytes(scheme);
        if (up.Length > 48 || md.Length > 96 || sc.Length > 16) throw new ArgumentException("upload id, model id or scheme too long for the record header");
        int tableOff = HeaderBytes + payload.Length; long total = tableOff + (long)frames.Count * TableRowBytes;
        if (total > int.MaxValue) throw new ArgumentException("record too large");
        var b = new byte[total];
        Magic.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), Version); b[6] = (byte)kind;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), (uint)total); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), (uint)frames.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(16), (ushort)dim); BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(18), (ushort)rowBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), (uint)tableOff); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), (uint)recVersion);
        up.CopyTo(b, 32); md.CopyTo(b, 80); sc.CopyTo(b, 176);
        payload.CopyTo(b.AsSpan(HeaderBytes));
        int o = tableOff;
        foreach (var f in frames)
        {
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), f.T); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 4), f.Chunk);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 8), f.Off); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 12), f.Len); o += TableRowBytes;
        }
        return b;
    }

    /// <summary>The record's length from its first 12 bytes; throws <see cref="InvalidDataException"/> when they are not a record.</summary>
    public static int LengthAt(ReadOnlySpan<byte> at)
    {
        if (at.Length < 12 || !at[..4].SequenceEqual(Magic)) throw new InvalidDataException("not a clip record");
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(at[8..]);
        if (n < HeaderBytes || n > int.MaxValue) throw new InvalidDataException("bad clip record length");
        return (int)n;
    }

    static string Str(ReadOnlySpan<byte> s) { int n = s.IndexOf((byte)0); return Encoding.UTF8.GetString(n < 0 ? s : s[..n]); }

    public static ClipHead Parse(ReadOnlySpan<byte> b)
    {
        int total = LengthAt(b);
        if (b.Length < HeaderBytes) throw new InvalidDataException("a clip record is cut short");
        int ver = BinaryPrimitives.ReadUInt16LittleEndian(b[4..]); if (ver != Version) throw new InvalidDataException($"unknown clip record version {ver}");
        var kind = (ClipKind)b[6]; if (kind is not (ClipKind.Codes or ClipKind.Vectors)) throw new InvalidDataException("unknown clip record kind");
        int frames = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[12..]), dim = BinaryPrimitives.ReadUInt16LittleEndian(b[16..]), rb = BinaryPrimitives.ReadUInt16LittleEndian(b[18..]), tableOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[20..]);
        if (tableOff != HeaderBytes + (long)frames * rb || total != tableOff + (long)frames * TableRowBytes) throw new InvalidDataException("a clip record's lengths do not agree");
        return new ClipHead(kind, ver, total, frames, dim, rb, tableOff, BinaryPrimitives.ReadUInt32LittleEndian(b[24..]), Str(b.Slice(32, 48)), Str(b.Slice(80, 96)), Str(b.Slice(176, 16)));
    }

    public static ClipFrame Frame(ReadOnlySpan<byte> rec, ClipHead h, int row)
    {
        var t = rec[(h.TableOff + row * TableRowBytes)..];
        return new ClipFrame(BinaryPrimitives.ReadSingleLittleEndian(t), BinaryPrimitives.ReadUInt32LittleEndian(t[4..]), BinaryPrimitives.ReadUInt32LittleEndian(t[8..]), BinaryPrimitives.ReadUInt32LittleEndian(t[12..]));
    }

    public static ClipFrame[] Table(ReadOnlySpan<byte> rec, ClipHead h) { var r = new ClipFrame[h.Frames]; for (int i = 0; i < r.Length; i++) r[i] = Frame(rec, h, i); return r; }
}

/// <summary>Where the segments are and which one a drama lives in. A drama always maps to the same segment: the first 4 bytes of SHA-256 of its upload id, modulo the segment count.</summary>
public sealed class ClipSegmentLayout(string prefix, int segments = ClipSegmentLayout.DefaultSegments)
{
    /// <summary>
    /// N = 16 (owner decision 2026-12-10, sized here from the 10 sampled uploads: 4,000 to 8,600 frames, mean ~6,500, so ~6.7 MB of vectors and 0.52 MB of codes + table a drama). The index is aimed at 10,000 dramas:
    /// ~67 GB of vectors (4.2 GB and ~625 blocks a segment) and ~5.2 GB of codes (325 MB a segment); at 30,000 dramas 12.5 GB, 1,900 blocks and 1 GB. The limit is 50,000 blocks, so N is not set by blocks; it is set by
    /// the 80-operation check step: 16 codes block lists (cached 30 s) and 32 or so scan reads of up to 256 MB cover ~8 GB of codes (about 15,000 dramas) in one scan; a Put Block List carries ~200 KB of ids at 10,000 dramas.
    /// </summary>
    public const int DefaultSegments = 16;
    public string Prefix { get; } = prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/";
    public int Segments { get; } = segments;

    public static string DefaultPrefix(Paths paths) => Environment.GetEnvironmentVariable("INDEXNODE_CLIP_PREFIX") is { Length: > 0 } p ? p : paths.Prefix + "clip/";

    public int SegmentOf(string upload) => (int)(BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(upload))) % (uint)Segments);
    public string Blob(ClipKind kind, int segment, string scheme = ClipCodes.Scheme) => kind == ClipKind.Codes ? $"{Prefix}codes-{scheme}/seg-{segment:D3}.bin" : $"{Prefix}vectors/seg-{segment:D3}.bin";
    public string Blob(ClipKind kind, string upload, string scheme = ClipCodes.Scheme) => Blob(kind, SegmentOf(upload), scheme);
    public IEnumerable<string> All(ClipKind kind, string scheme = ClipCodes.Scheme) => Enumerable.Range(0, Segments).Select(i => Blob(kind, i, scheme));
}

/// <summary>The drama's own small marker, videos/&lt;id&gt;/clip.json: the step's done marker (a different model counts as not done) and where its blocks are.</summary>
public sealed record ClipMarker(string Model, string Scheme, int Dim, int Frames, string CodesBlob, string VectorsBlob, string BlockId, long Version, string Preprocessing)
{
    public const string File = "clip.json";
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        v = 1, model = Model, scheme = Scheme, dim = Dim, dtype = "float16", normalised = true, frames = Frames, segments = new { codes = CodesBlob, vectors = VectorsBlob }, blockId = BlockId, version = Version, preprocessing = Preprocessing,
        note = "the drama's clip vectors and codes are one block each in the named block blobs; this file is the clip step's done marker",
    }, new JsonSerializerOptions { WriteIndented = true });

    public static ClipMarker? TryParse(byte[]? json)
    {
        if (json == null) return null;
        try
        {
            var j = JsonNode.Parse(json)?.AsObject(); if (j == null) return null;
            return new ClipMarker((string?)j["model"] ?? "", (string?)j["scheme"] ?? "", (int?)j["dim"] ?? 0, (int?)j["frames"] ?? 0, (string?)j["segments"]?["codes"] ?? "", (string?)j["segments"]?["vectors"] ?? "", (string?)j["blockId"] ?? "", (long?)j["version"] ?? 0, (string?)j["preprocessing"] ?? "");
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Done for this model and scheme: a marker that names another model (or scheme, or dim) is not done, so a later model change is a re-run.</summary>
    public bool IsCurrent => Model == Clip.ModelId && Scheme == ClipCodes.Scheme && Dim == Clip.Dim && Frames > 0 && BlockId.Length > 0;
}

/// <summary>A drama's vectors read back from its block of the vectors segment.</summary>
public sealed record ClipVectors(ClipHead Head, byte[] F16, ClipFrame[] Frames);

/// <summary>Reads one drama's record (a Get Block List and one ranged read, conditional on the list's ETag).</summary>
public static class ClipSegmentReader
{
    public static async Task<ClipVectors?> ReadVectorsAsync(IStore store, ClipSegmentLayout layout, string upload, ClipMarker? marker, CancellationToken ct)
    {
        var blob = marker?.VectorsBlob is { Length: > 0 } b ? b : layout.Blob(ClipKind.Vectors, upload);
        for (int attempt = 0; ; attempt++)
        {
            var bl = await store.GetBlockListAsync(blob, ct); if (bl == null) return null;
            var blk = SegInfo.From(blob, bl).Find(upload); if (blk == null) return null;
            var rd = await store.GetRangeAsync(blob, blk.Off, blk.Len, bl.ETag, ct);
            if (rd.Mismatch && attempt == 0) continue;   // swapped under the read: list again
            if (rd.Mismatch || rd.Data == null || rd.Data.Length != blk.Len) throw new ScanStaleException($"{blob}: the block of {upload} changed under the read");
            var head = ClipRecord.Parse(rd.Data);
            if (head.Kind != ClipKind.Vectors || head.Upload != upload) throw new InvalidDataException($"{blob}: the block of {upload} holds a record for {head.Upload}");
            return new ClipVectors(head, rd.Data.AsSpan(ClipRecord.HeaderBytes, head.Frames * head.RowBytes).ToArray(), ClipRecord.Table(rd.Data, head));
        }
    }

    /// <summary>The job's clip vectors for the current model, or null (no clip.json, another model, no block). Only a store job has segments.</summary>
    public static async Task<ClipVectors?> ReadVectorsAsync(IJobSource src, ClipSegmentLayout? layout, CancellationToken ct)
    {
        if (src is not StoreJob sj) return null;
        var marker = ClipMarker.TryParse(await sj.ReadAsync(ClipMarker.File, ct));
        if (marker is not { IsCurrent: true }) return null;
        return await ReadVectorsAsync(sj.Store, layout ?? new ClipSegmentLayout(ClipSegmentLayout.DefaultPrefix(sj.Paths)), sj.JobId, marker, ct);
    }
}

/// <summary>What one write did (or, in a dry run, would do).</summary>
public sealed class ClipWriteStats
{
    public int BlockPuts, ListGets, ListPuts, Conflicts, Reputs, Noops;
    public long BytesPut;
    public int Ops => BlockPuts + ListGets + ListPuts;
    public override string ToString() => $"{BlockPuts} Put Block, {ListGets} Get Block List, {ListPuts} Put Block List ({Conflicts} conflicts, {Reputs} re-puts, {Noops} unchanged), {BytesPut / 1048576.0:0.00} MB";
}

/// <summary>
/// Add, replace or remove one drama's block in a block blob segment (owner design 2026-12-10): Put Block (id from the upload id and the record version), then Put Block List = the committed list with this drama's block added or swapped in place,
/// conditional on the blob's ETag; on 412 the list is read again and the commit retried. Remove: commit without the block. Nothing else is written; other dramas' blocks are never rewritten; uncommitted blocks expire by themselves.
/// </summary>
public sealed class ClipSegmentWriter(IStore store, ClipSegmentLayout layout)
{
    public ClipSegmentLayout Layout => layout;
    public int MaxTries { get; init; } = 12;
    public readonly ClipWriteStats Stats = new();

    /// <summary>The block id of a drama's record: its upload id and the record version (seconds since 1970 when written).</summary>
    public static string BlockIdFor(string upload, long version) => VideoAggregate.BlockId(upload, version);

    /// <summary>The marker a write of these records leaves.</summary>
    public ClipMarker MarkerFor(string upload, int frames, long version) => new(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, frames, layout.Blob(ClipKind.Codes, upload), layout.Blob(ClipKind.Vectors, upload), BlockIdFor(upload, version), version, Clip.Preprocessing);

    /// <summary>The drama's two records are written vectors first, codes second: a search that finds a drama's codes always finds its vectors to rerank with.</summary>
    public async Task PutAsync(string upload, byte[] vectorsRecord, byte[] codesRecord, long version, CancellationToken ct)
    {
        if (!VideoAggregate.Supports(upload)) throw new ArgumentException($"'{upload}' is not an upload id a clip block can carry");
        var id = BlockIdFor(upload, version);
        await UpsertAsync(layout.Blob(ClipKind.Vectors, upload), upload, id, vectorsRecord, ct);
        await UpsertAsync(layout.Blob(ClipKind.Codes, upload), upload, id, codesRecord, ct);
    }

    /// <summary>Takes the drama out of both segments (commit without its block). Its clip.json is the caller's.</summary>
    public async Task RemoveAsync(string upload, CancellationToken ct)
    {
        await UpsertAsync(layout.Blob(ClipKind.Codes, upload), upload, "", null, ct);
        await UpsertAsync(layout.Blob(ClipKind.Vectors, upload), upload, "", null, ct);
    }

    /// <summary>The upload ids in the committed list, in order (blocks that are not clip blocks are skipped).</summary>
    public static List<string> UploadsOf(BlockList? bl) => (bl?.Committed ?? []).Select(b => VideoAggregate.Decode(b.Id)?.Id).Where(x => x != null).Select(x => x!).ToList();

    async Task UpsertAsync(string blob, string upload, string blockId, byte[]? bytes, CancellationToken ct)
    {
        bool staged = false;
        for (int attempt = 0; attempt < MaxTries; attempt++)
        {
            if (bytes != null && !staged) { await store.PutBlockAsync(blob, blockId, bytes, ct); Stats.BlockPuts++; Stats.BytesPut += bytes.Length; staged = true; if (attempt > 0) Stats.Reputs++; }
            var bl = await store.GetBlockListAsync(blob, ct); Stats.ListGets++;
            // another writer's commit that did not name my block discards it: put it again (a blob with no committed block answers "not found": that case is told by the commit failing)
            if (bytes != null && bl != null && !bl.Uncommitted.Any(u => u.Id == blockId) && !bl.Committed.Any(c => c.Id == blockId)) { staged = false; continue; }
            var committed = bl?.Committed ?? [];
            var ids = new List<string>(committed.Count + 1); int at = -1;
            foreach (var c in committed)
            {
                if (VideoAggregate.Decode(c.Id) is { } d && d.Id == upload) { if (at < 0) at = ids.Count; continue; }   // an older block of this drama: swapped out
                ids.Add(c.Id);
            }
            if (bytes != null) ids.Insert(at < 0 ? ids.Count : at, blockId);
            if (ids.SequenceEqual(committed.Select(c => c.Id))) { Stats.Noops++; return; }   // already there (a retry of a write that landed) or nothing to remove
            bool ok;
            try { ok = await store.PutBlockListAsync(blob, ids, bl?.ETag, ct); Stats.ListPuts++; }
            catch (StorageException e) when (e.Message.Contains("InvalidBlockList", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("is neither committed nor uncommitted"))
            { Stats.ListPuts++; staged = false; Stats.Conflicts++; continue; }
            if (ok) return;
            Stats.Conflicts++;
        }
        throw new IOException($"{blob}: the block list kept changing under {upload}'s commit ({MaxTries} tries)");
    }
}

/// <summary>The clip step's output: the drama's two records and its marker, written (or, as a dry run, only described).</summary>
public static class ClipStep
{
    public sealed record Built(byte[] Vectors, byte[] Codes, ClipMarker Marker);

    /// <summary>The frame table of the stored frames: time, frames.zip chunk number, byte offset and length of each JPEG in that chunk's mjpeg (0, 0 for a chunk that is not mjpeg).</summary>
    public static List<ClipFrame> FrameTable(ChunkDir fs)
    {
        var t = new List<ClipFrame>(fs.Count);
        foreach (var c in fs.Chunks) foreach (var f in c.Frames) t.Add(new ClipFrame((float)f.T, uint.TryParse(c.Chunk, out var n) ? n : 0, f.Off < 0 ? 0 : (uint)f.Off, (uint)f.Len));
        return t;
    }

    public static Built Build(string upload, IReadOnlyList<ClipFrame> frames, byte[] f16, long version, ClipSegmentLayout layout)
    {
        if (f16.Length != frames.Count * Clip.Dim * 2) throw new InvalidOperationException($"clip: {f16.Length / (Clip.Dim * 2)} vectors for {frames.Count} frames");
        var codes = ClipCodes.Encode(ClipCodes.Scheme, f16, frames.Count, Clip.Dim);
        var vec = ClipRecord.Build(ClipKind.Vectors, upload, Clip.ModelId, "", Clip.Dim, frames, f16, version);
        var cod = ClipRecord.Build(ClipKind.Codes, upload, Clip.ModelId, ClipCodes.Scheme, Clip.Dim, frames, codes, version);
        return new Built(vec, cod, new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, frames.Count, layout.Blob(ClipKind.Codes, upload), layout.Blob(ClipKind.Vectors, upload), ClipSegmentWriter.BlockIdFor(upload, version), version, Clip.Preprocessing));
    }

    /// <summary>Writes vectors segment, codes segment, then clip.json (the done marker last, so a drama with a marker always has both blocks).</summary>
    public static async Task<ClipWriteStats> WriteAsync(IStore store, Paths paths, string upload, ChunkDir fs, byte[] f16, CancellationToken ct, ClipSegmentLayout? layout = null, long? version = null)
    {
        layout ??= new ClipSegmentLayout(ClipSegmentLayout.DefaultPrefix(paths));
        var b = Build(upload, FrameTable(fs), f16, version ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), layout);
        var w = new ClipSegmentWriter(store, layout);
        await w.PutAsync(upload, b.Vectors, b.Codes, b.Marker.Version, ct);
        await store.PutAsync(paths.Video(upload, ClipMarker.File), b.Marker.ToJson(), null, null, false, ct, "application/json");
        return w.Stats;
    }

    /// <summary>The dry run (owner rule: show it before any writer runs): what a write would do and where, from the current block lists (two reads, nothing written).</summary>
    public static async Task<JsonObject> DryRunAsync(IStore store, Paths paths, string upload, IReadOnlyList<ClipFrame> frames, byte[] f16, ClipSegmentLayout layout, long version, CancellationToken ct)
    {
        var b = Build(upload, frames, f16, version, layout);
        async Task<JsonObject> One(string blob, byte[] rec, string kind)
        {
            var bl = await store.GetBlockListAsync(blob, ct); var seg = SegInfo.From(blob, bl); var old = seg.Find(upload);
            return new JsonObject
            {
                ["kind"] = kind, ["blob"] = blob, ["blockId"] = b.Marker.BlockId, ["bytes"] = rec.Length, ["segmentExists"] = bl != null, ["segmentBlocks"] = seg.Blocks.Length, ["segmentBytes"] = seg.Length,
                ["action"] = old == null ? "add (appended to the committed list)" : $"replace the block of {upload} at offset {old.Off} ({old.Len} bytes) in place",
                ["ops"] = "Put Block, Get Block List, Put Block List (If-Match " + (bl?.ETag ?? "none: If-None-Match *") + ")",
            };
        }
        return new JsonObject
        {
            ["upload"] = upload, ["frames"] = frames.Count, ["model"] = Clip.ModelId, ["segment"] = layout.SegmentOf(upload), ["segments"] = layout.Segments,
            ["writes"] = new JsonArray(await One(layout.Blob(ClipKind.Vectors, upload), b.Vectors, "vectors"), await One(layout.Blob(ClipKind.Codes, upload), b.Codes, "codes"),
                new JsonObject { ["kind"] = "marker", ["blob"] = paths.Video(upload, ClipMarker.File), ["bytes"] = b.Marker.ToJson().Length, ["ops"] = "Put Blob" }),
            ["opsPerDrama"] = 7, ["bytesPerDrama"] = b.Vectors.Length + b.Codes.Length + b.Marker.ToJson().Length, ["marker"] = JsonNode.Parse(b.Marker.ToJson()),
        };
    }
}
