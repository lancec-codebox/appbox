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
public sealed record ClipHead(ClipKind Kind, int Version, int Total, int Frames, int Dim, int RowBytes, int TableOff, long RecVersion, string Upload, string Model, string Scheme, int Link = 0)
{
    public int PayloadOff => ClipRecord.HeaderBytes;
    public long RowAt(int row) => PayloadOff + (long)row * RowBytes;
}

/// <summary>
/// 2026-12-10: one drama's record in a clip segment (a block of a block blob), self-describing, little-endian:
///   0 "CLPS", 4 u16 format version (1), 6 u8 kind (1 codes, 2 vectors), 8 u32 total length, 12 u32 frames, 16 u16 dim, 18 u16 row bytes, 20 u32 table offset, 24 u32 record version (low 32 bits of the block id's version), 28 u32 link (a codes record: the number of the vectors segment holding the same drama; else 0),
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
        return new ClipHead(kind, ver, total, frames, dim, rb, tableOff, BinaryPrimitives.ReadUInt32LittleEndian(b[24..]), Str(b.Slice(32, 48)), Str(b.Slice(80, 96)), Str(b.Slice(176, 16)), (int)BinaryPrimitives.ReadUInt32LittleEndian(b[28..]));
    }

    /// <summary>Sets the link field (a codes record's vectors segment number) in a record built but not yet written.</summary>
    public static void SetLink(byte[] rec, int link) => BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(28), (uint)link);

    /// <summary>
    /// Walks a segment's raw bytes from offset 0, record by record, with only the records' own headers (no block list, no index): a record's length is in its first 12 bytes and its upload id in its header.
    /// What a reader of the R2 mirror can do without the per-segment index; throws <see cref="InvalidDataException"/> on bytes that are not a whole number of records.
    /// </summary>
    public static SegBlock[] Walk(ReadOnlySpan<byte> seg)
    {
        var r = new List<SegBlock>(); long off = 0;
        while (off < seg.Length)
        {
            int n = LengthAt(seg[(int)off..]);
            if (off + n > seg.Length) throw new InvalidDataException($"the record at {off} runs past the end of the segment ({off + n} > {seg.Length})");
            r.Add(new SegBlock(Parse(seg.Slice((int)off, n)).Upload, off, n)); off += n;
        }
        return [.. r];
    }

    public static ClipFrame Frame(ReadOnlySpan<byte> rec, ClipHead h, int row)
    {
        var t = rec[(h.TableOff + row * TableRowBytes)..];
        return new ClipFrame(BinaryPrimitives.ReadSingleLittleEndian(t), BinaryPrimitives.ReadUInt32LittleEndian(t[4..]), BinaryPrimitives.ReadUInt32LittleEndian(t[8..]), BinaryPrimitives.ReadUInt32LittleEndian(t[12..]));
    }

    public static ClipFrame[] Table(ReadOnlySpan<byte> rec, ClipHead h) { var r = new ClipFrame[h.Frames]; for (int i = 0; i < r.Length; i++) r[i] = Frame(rec, h, i); return r; }
}

/// <summary>
/// Where the segments are. Placement is by fill order (owner design 2026-12-10, replacing the hash): a new drama goes into the open segment of its kind until the segment would pass the cap, then the next number opens; old segments never change in a normal build,
/// so the R2 mirror copies only the open one. The two kinds fill separately (a drama's vectors are ~13x its codes), so a codes record carries the number of its vectors segment in its header (<see cref="ClipHead.Link"/>) and the drama's marker names both blobs.
/// </summary>
public sealed class ClipSegmentLayout(string prefix, long capBytes = ClipSegmentLayout.DefaultCapBytes, long? vectorsCapBytes = null)
{
    /// <summary>
    /// 256 MB a segment, both kinds (from the 10 sampled uploads, mean ~6,500 frames: ~6.7 MB of vectors and ~0.52 MB of codes + table a drama). At 10,000 dramas: ~67 GB of vectors in ~260 segments of ~38 dramas, ~5.2 GB of codes in ~21 segments of ~490 dramas
    /// (the check step's codes scan stays ~21 range reads, inside its 80 operations); a normal build makes the mirror re-copy one open segment of at most 256 MB per kind. Blocks a segment (~490 codes) are far from the 50,000 limit.
    /// The cap is soft by one record: a drama that does not fit starts the next segment, and two writers racing may each append one record past it.
    /// </summary>
    public const long DefaultCapBytes = 256L << 20;
    public string Prefix { get; } = prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/";
    public long CodesCap { get; } = capBytes;
    public long VectorsCap { get; } = vectorsCapBytes ?? capBytes;
    public long Cap(ClipKind kind) => kind == ClipKind.Codes ? CodesCap : VectorsCap;

    public static string DefaultPrefix(Paths paths) => Environment.GetEnvironmentVariable("INDEXNODE_CLIP_PREFIX") is { Length: > 0 } p ? p : paths.Prefix + "clip/";

    /// <summary>segments.json: which segment is open for each kind.</summary>
    public string StateBlob => Prefix + "segments.json";
    public string Dir(ClipKind kind, string scheme = ClipCodes.Scheme) => kind == ClipKind.Codes ? $"{Prefix}codes-{scheme}/" : $"{Prefix}vectors/";
    public string Blob(ClipKind kind, int segment, string scheme = ClipCodes.Scheme) => $"{Dir(kind, scheme)}seg-{segment:D3}.bin";
    /// <summary>Where the mirror job puts a segment's copied index (see <see cref="ClipSegIndex"/>).</summary>
    public static string IndexBlob(string segmentBlob) => segmentBlob + ".idx.json";
    static readonly System.Text.RegularExpressions.Regex SegName = new(@"seg-(\d+)\.bin$");
    public static int? NumberOf(string blob) => SegName.Match(blob) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
}

/// <summary>
/// segments.json: the open segment number of each kind (segments 0..open exist; the ones below are full and unchanged by a normal build). It is written only with If-Match (If-None-Match to create), so two writers cannot open two segments:
/// the commit that lands advances the number, the other gets 412, reads the state again and writes into the segment that is open now. Missing, it is derived from the highest-numbered segment present and created the same way.
/// </summary>
public sealed record ClipSegState(int Codes, int Vectors)
{
    public int Open(ClipKind kind) => kind == ClipKind.Codes ? Codes : Vectors;
    public ClipSegState With(ClipKind kind, int open) => kind == ClipKind.Codes ? this with { Codes = open } : this with { Vectors = open };
    public byte[] ToJson(ClipSegmentLayout l) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        v = 1, capBytes = new { codes = l.CodesCap, vectors = l.VectorsCap }, open = new { codes = Codes, vectors = Vectors },
        note = "the open segment of each kind: segments 0..open exist, the ones below open are full and never change in a normal build",
    }, new JsonSerializerOptions { WriteIndented = true });
    public static ClipSegState? TryParse(byte[]? json)
    {
        if (json == null) return null;
        try { var j = JsonNode.Parse(json)?.AsObject(); return j?["open"] is JsonObject o && o["codes"] != null && o["vectors"] != null ? new ClipSegState((int)o["codes"]!, (int)o["vectors"]!) : null; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
    }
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

/// <summary>Reads one drama's record (a Get Block List and one ranged read, conditional on the list's ETag), from the segment its marker names.</summary>
public static class ClipSegmentReader
{
    public static async Task<ClipVectors?> ReadVectorsAsync(IStore store, ClipMarker? marker, string upload, CancellationToken ct)
    {
        if (marker?.VectorsBlob is not { Length: > 0 } blob) return null;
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
    public static async Task<ClipVectors?> ReadVectorsAsync(IJobSource src, CancellationToken ct)
    {
        if (src is not StoreJob sj) return null;
        var marker = ClipMarker.TryParse(await sj.ReadAsync(ClipMarker.File, ct));
        return marker is { IsCurrent: true } ? await ReadVectorsAsync(sj.Store, marker, sj.JobId, ct) : null;
    }
}

/// <summary>What one write did (or, in a dry run, would do).</summary>
public sealed class ClipWriteStats
{
    public int BlockPuts, ListGets, ListPuts, StateGets, StatePuts, Conflicts, Reputs, Noops;
    public long BytesPut;
    public int Ops => BlockPuts + ListGets + ListPuts + StateGets + StatePuts;
    public override string ToString() => $"{BlockPuts} Put Block, {ListGets} Get Block List, {ListPuts} Put Block List, {StateGets} state read, {StatePuts} state write ({Conflicts} conflicts, {Reputs} re-puts, {Noops} unchanged), {BytesPut / 1048576.0:0.00} MB";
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

    async Task<(ClipSegState State, string? ETag)> ReadStateAsync(CancellationToken ct)
    {
        var c = await store.GetAsync(layout.StateBlob, ct); Stats.StateGets++;
        if (c != null && ClipSegState.TryParse(c.Data) is { } s) return (s, c.ETag);
        async Task<int> Top(ClipKind k) => (await store.ListAsync(layout.Dir(k), false, false, ct)).Select(e => ClipSegmentLayout.NumberOf(e.Name)).Where(n => n != null).Select(n => n!.Value).DefaultIfEmpty(0).Max();
        return (new ClipSegState(await Top(ClipKind.Codes), await Top(ClipKind.Vectors)), c?.ETag);   // no state file yet: from the segments present
    }

    /// <summary>
    /// The segment a new record of <paramref name="size"/> bytes goes into: the open one while it has room (its committed length + the record within the cap, or it is empty), else the next number. Opening the next one is a conditional write of segments.json
    /// (If-Match its ETag; If-None-Match when it does not exist), so only one writer opens it; the other reads the state again. <paramref name="commit"/> false (the dry run) writes nothing.
    /// </summary>
    public async Task<int> PlaceAsync(ClipKind kind, long size, bool commit, CancellationToken ct)
    {
        for (int attempt = 0; attempt < MaxTries; attempt++)
        {
            var (st, etag) = await ReadStateAsync(ct);
            int open = st.Open(kind);
            var bl = await store.GetBlockListAsync(layout.Blob(kind, open), ct); Stats.ListGets++;
            long len = bl?.Committed.Sum(c => c.Size) ?? 0; bool full = len > 0 && len + size > layout.Cap(kind);
            if (full) st = st.With(kind, ++open);
            if (!commit || (!full && etag != null)) return open;
            if (await store.PutIfMatchAsync(layout.StateBlob, st.ToJson(layout), etag, ct)) { Stats.StatePuts++; return open; }
            Stats.Conflicts++;
        }
        throw new IOException($"{layout.StateBlob}: the open segment kept changing ({MaxTries} tries)");
    }

    /// <summary>
    /// Writes the drama's two records, vectors first, codes second (a search that finds a drama's codes finds its vectors to rerank with), and answers its marker. A drama that has a marker (<paramref name="existing"/>) is replaced in the segments the marker names (in place:
    /// same position, new block); a new one goes where <see cref="PlaceAsync"/> says. The codes record is given the vectors segment's number.
    /// </summary>
    public async Task<ClipMarker> PutAsync(string upload, byte[] vectorsRecord, byte[] codesRecord, long version, ClipMarker? existing, CancellationToken ct)
    {
        if (!VideoAggregate.Supports(upload)) throw new ArgumentException($"'{upload}' is not an upload id a clip block can carry");
        var id = BlockIdFor(upload, version);
        string vb = existing?.VectorsBlob is { Length: > 0 } ev ? ev : layout.Blob(ClipKind.Vectors, await PlaceAsync(ClipKind.Vectors, vectorsRecord.Length, true, ct));
        string cb = existing?.CodesBlob is { Length: > 0 } ec ? ec : layout.Blob(ClipKind.Codes, await PlaceAsync(ClipKind.Codes, codesRecord.Length, true, ct));
        ClipRecord.SetLink(codesRecord, ClipSegmentLayout.NumberOf(vb) ?? 0);
        await UpsertAsync(vb, upload, id, vectorsRecord, ct);
        await UpsertAsync(cb, upload, id, codesRecord, ct);
        return new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, ClipRecord.Parse(vectorsRecord).Frames, cb, vb, id, version, Clip.Preprocessing);
    }

    /// <summary>Takes the drama out of the segments its marker names (commit without its block). Its clip.json is the caller's.</summary>
    public async Task RemoveAsync(string upload, ClipMarker marker, CancellationToken ct)
    {
        if (marker.CodesBlob.Length > 0) await UpsertAsync(marker.CodesBlob, upload, "", null, ct);
        if (marker.VectorsBlob.Length > 0) await UpsertAsync(marker.VectorsBlob, upload, "", null, ct);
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
    public sealed record Built(byte[] Vectors, byte[] Codes);

    /// <summary>The frame table of the stored frames: time, frames.zip chunk number, byte offset and length of each JPEG in that chunk's mjpeg (0, 0 for a chunk that is not mjpeg).</summary>
    public static List<ClipFrame> FrameTable(ChunkDir fs)
    {
        var t = new List<ClipFrame>(fs.Count);
        foreach (var c in fs.Chunks) foreach (var f in c.Frames) t.Add(new ClipFrame((float)f.T, uint.TryParse(c.Chunk, out var n) ? n : 0, f.Off < 0 ? 0 : (uint)f.Off, (uint)f.Len));
        return t;
    }

    public static Built Build(string upload, IReadOnlyList<ClipFrame> frames, byte[] f16, long version)
    {
        if (f16.Length != frames.Count * Clip.Dim * 2) throw new InvalidOperationException($"clip: {f16.Length / (Clip.Dim * 2)} vectors for {frames.Count} frames");
        var codes = ClipCodes.Encode(ClipCodes.Scheme, f16, frames.Count, Clip.Dim);
        return new Built(ClipRecord.Build(ClipKind.Vectors, upload, Clip.ModelId, "", Clip.Dim, frames, f16, version), ClipRecord.Build(ClipKind.Codes, upload, Clip.ModelId, ClipCodes.Scheme, Clip.Dim, frames, codes, version));
    }

    public static async Task<ClipMarker?> ReadMarkerAsync(IStore store, Paths paths, string upload, CancellationToken ct) => ClipMarker.TryParse((await store.GetAsync(paths.Video(upload, ClipMarker.File), ct))?.Data);

    /// <summary>Writes vectors segment, codes segment, then clip.json (the done marker last, so a drama with a marker always has both blocks). A re-run replaces the drama's blocks where the old marker says they are.</summary>
    public static async Task<(ClipWriteStats Stats, ClipMarker Marker)> WriteAsync(IStore store, Paths paths, string upload, ChunkDir fs, byte[] f16, CancellationToken ct, ClipSegmentLayout? layout = null, long? version = null)
    {
        layout ??= new ClipSegmentLayout(ClipSegmentLayout.DefaultPrefix(paths));
        var b = Build(upload, FrameTable(fs), f16, version ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var w = new ClipSegmentWriter(store, layout);
        var m = await w.PutAsync(upload, b.Vectors, b.Codes, version ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), await ReadMarkerAsync(store, paths, upload, ct), ct);
        await store.PutAsync(paths.Video(upload, ClipMarker.File), m.ToJson(), null, null, false, ct, "application/json");
        return (w.Stats, m);
    }

    /// <summary>The dry run (owner rule: show it before any writer runs): what a write would do and where, from segments.json and the open segments' block lists (reads only, nothing written, nothing opened).</summary>
    public static async Task<JsonObject> DryRunAsync(IStore store, Paths paths, string upload, IReadOnlyList<ClipFrame> frames, byte[] f16, ClipSegmentLayout layout, long version, CancellationToken ct)
    {
        var b = Build(upload, frames, f16, version); var w = new ClipSegmentWriter(store, layout); var old = await ReadMarkerAsync(store, paths, upload, ct);
        async Task<JsonObject> One(ClipKind kind, byte[] rec, string? existing)
        {
            int seg = existing is { Length: > 0 } ? ClipSegmentLayout.NumberOf(existing) ?? 0 : await w.PlaceAsync(kind, rec.Length, false, ct);
            var blob = existing is { Length: > 0 } ? existing : layout.Blob(kind, seg);
            var bl = await store.GetBlockListAsync(blob, ct); var info = SegInfo.From(blob, bl); var was = info.Find(upload);
            return new JsonObject
            {
                ["kind"] = kind.ToString().ToLowerInvariant(), ["blob"] = blob, ["segment"] = seg, ["bytes"] = rec.Length, ["segmentExists"] = bl != null, ["segmentBlocks"] = info.Blocks.Length, ["segmentBytes"] = info.Length, ["capBytes"] = layout.Cap(kind),
                ["action"] = was == null ? (existing is { Length: > 0 } ? "add to the segment the old marker names (its block is missing)" : "add (appended to the open segment, in fill order)") : $"replace the block of {upload} at offset {was.Off} ({was.Len} bytes) in place",
                ["ops"] = "Put Block, Get Block List, Put Block List (If-Match " + (bl?.ETag ?? "none: If-None-Match *") + ")" + (existing is { Length: > 0 } ? "" : "; Put segments.json (If-Match) only if the segment is full"),
            };
        }
        var vec = await One(ClipKind.Vectors, b.Vectors, old?.VectorsBlob); var cod = await One(ClipKind.Codes, b.Codes, old?.CodesBlob);
        var marker = new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, frames.Count, (string)cod["blob"]!, (string)vec["blob"]!, ClipSegmentWriter.BlockIdFor(upload, version), version, Clip.Preprocessing);
        return new JsonObject
        {
            ["upload"] = upload, ["frames"] = frames.Count, ["model"] = Clip.ModelId, ["placement"] = "fill order", ["writes"] = new JsonArray(vec, cod, new JsonObject { ["kind"] = "marker", ["blob"] = paths.Video(upload, ClipMarker.File), ["bytes"] = marker.ToJson().Length, ["ops"] = "Put Blob" }),
            ["opsPerDrama"] = old != null ? 7 : 11, ["bytesPerDrama"] = b.Vectors.Length + b.Codes.Length + marker.ToJson().Length, ["marker"] = JsonNode.Parse(marker.ToJson()),
        };
    }
}
