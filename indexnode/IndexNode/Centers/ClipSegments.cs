using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

public enum ClipKind : byte { Codes = 1, Vectors = 2 }

/// <summary>One frame of a clip record: its ROW in the drama's frames file (the sscd/scene rows: same order, count and times), its video time and where its JPEG lies (frames.zip chunk number, byte offset and length in that chunk's mjpeg), as the frame reader needs.</summary>
public readonly record struct ClipFrame(float T, uint Chunk, uint Off, uint Len, uint Row = 0);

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
///   the frame table: frames x 20 bytes (f32 time, u32 chunk, u32 offset, u32 length, u32 frames-file row). A record's length is in its first 12 bytes, so a reader walks a segment from its block list or from the records themselves.
/// </summary>
public static class ClipRecord
{
    public const int HeaderBytes = 256, TableRowBytes = 20, Version = 1;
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
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 8), f.Off); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 12), f.Len); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 16), f.Row); o += TableRowBytes;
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
            { var ph = Parse(seg.Slice((int)off, n)); r.Add(new SegBlock(ph.Upload, off, n, ph.RecVersion)); } off += n;
        }
        return [.. r];
    }

    public static ClipFrame Frame(ReadOnlySpan<byte> rec, ClipHead h, int row)
    {
        var t = rec[(h.TableOff + row * TableRowBytes)..];
        return new ClipFrame(BinaryPrimitives.ReadSingleLittleEndian(t), BinaryPrimitives.ReadUInt32LittleEndian(t[4..]), BinaryPrimitives.ReadUInt32LittleEndian(t[8..]), BinaryPrimitives.ReadUInt32LittleEndian(t[12..]), BinaryPrimitives.ReadUInt32LittleEndian(t[16..]));
    }

    public static ClipFrame[] Table(ReadOnlySpan<byte> rec, ClipHead h) { var r = new ClipFrame[h.Frames]; for (int i = 0; i < r.Length; i++) r[i] = Frame(rec, h, i); return r; }
}

/// <summary>
/// Where the segments are (owner design 2026-12-10: open segments are per node). Every writing node has its own open segment of each kind and is the only writer that ADDS to it: seg-&lt;node&gt;-NNNN.bin. At the cap the node starts its next number;
/// it finds its own open segment from the store when it starts (the highest number of its own, listed), not from memory. There is no shared open-segment pointer and no segments.json: readers list the folders (the listing is the store-side list of all segments).
/// A re-code or removal changes the drama's block in the segment it already lives in, whoever owns it, with the ETag-conditional Put Block List. Old segments never change in a normal build, so the R2 mirror copies only the open ones.
/// The two kinds fill separately (a drama's vectors are ~13x its codes), so a codes record carries the number of its vectors segment in its header (<see cref="ClipHead.Link"/>; same node, vectors folder) and the drama's marker names both blobs.
/// </summary>
public sealed class ClipSegmentLayout(string prefix, long capBytes = ClipSegmentLayout.DefaultCapBytes, long? vectorsCapBytes = null, string node = "local")
{
    /// <summary>
    /// 256 MB a segment, both kinds (from the 10 sampled uploads, mean ~6,500 frames: ~6.7 MB of vectors and ~0.52 MB of codes + table a drama). At 10,000 dramas: ~67 GB of vectors in ~260 segments of ~38 dramas, ~5.2 GB of codes in ~21 segments of ~490 dramas,
    /// plus one part-filled open segment per writing node; the cap is soft by one record: a drama that does not fit starts the next segment.
    /// </summary>
    public const long DefaultCapBytes = 256L << 20;
    public string Prefix { get; } = prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/";
    public long CodesCap { get; } = capBytes;
    public long VectorsCap { get; } = vectorsCapBytes ?? capBytes;
    /// <summary>The writing node: the owner of the segments this layout adds to.</summary>
    public string Node { get; } = SafeNode(node);
    public long Cap(ClipKind kind) => kind == ClipKind.Codes ? CodesCap : VectorsCap;
    public ClipSegmentLayout WithNode(string n) => new(Prefix, CodesCap, VectorsCap, n);

    public static string DefaultPrefix(Paths paths) => Environment.GetEnvironmentVariable("INDEXNODE_CLIP_PREFIX") is { Length: > 0 } p ? p : paths.Prefix + "search/clip/";
    /// <summary>A node name that can stand in a blob name: letters, digits, dot, underscore, hyphen.</summary>
    public static string SafeNode(string? n) { var s = System.Text.RegularExpressions.Regex.Replace(n ?? "", "[^A-Za-z0-9._-]", "-").Trim('-'); return s.Length == 0 ? "local" : s; }
    /// <summary>Which name a node's segments carry, and where it came from: the run's name (--node-name / --node, else the configured NodeName that RestStore.ClientName is built from), then INDEXNODE_NODE_NAME, then the machine name (a container replica's host name changes on every restart, so only the last resort).</summary>
    public static (string Node, string Source) ResolveNode(string? flag, string? configured, string? env, string machine)
        => !string.IsNullOrWhiteSpace(flag) ? (SafeNode(flag), "--node-name") : !string.IsNullOrWhiteSpace(configured) ? (SafeNode(configured), "node config NodeName")
         : !string.IsNullOrWhiteSpace(env) ? (SafeNode(env), "INDEXNODE_NODE_NAME") : (SafeNode(machine), "machine name");
    static string? loggedNode;
    /// <summary>The name given to this process's run (`indexnode run --node-name t4-3`), set once at startup; it comes ahead of the config, the environment and the machine name. Null outside a run.</summary>
    public static string? RunNode { get; set; }
    /// <summary>The node of this process (see <see cref="ResolveNode"/>); the source is logged once per name.</summary>
    public static string DefaultNode(string? name = null)
    {
        string? cfg = null; try { cfg = NodeConfig.Load().NodeName; } catch (Exception e) when (e is not OperationCanceledException) { }
        var (node, source) = ResolveNode(name ?? RunNode, cfg, Environment.GetEnvironmentVariable("INDEXNODE_NODE_NAME"), Environment.MachineName);
        if (loggedNode != node) { loggedNode = node; Log.Info($"clip segments: node name '{node}' from {source}"); }
        return node;
    }

    public string Dir(ClipKind kind, string scheme = ClipCodes.Scheme) => kind == ClipKind.Codes ? $"{Prefix}codes-{scheme}/" : $"{Prefix}vectors/";
    public string Blob(ClipKind kind, int segment, string scheme = ClipCodes.Scheme) => Blob(kind, Node, segment, scheme);
    public string Blob(ClipKind kind, string node, int segment, string scheme = ClipCodes.Scheme) => $"{Dir(kind, scheme)}seg-{node}-{segment:D4}.bin";
    /// <summary>Where the mirror job puts a segment's copied index (see <see cref="ClipSegIndex"/>).</summary>
    public static string IndexBlob(string segmentBlob) => segmentBlob + ".idx.json";
    static readonly System.Text.RegularExpressions.Regex SegName = new(@"seg-(.+)-(\d+)\.bin$");
    public static int? NumberOf(string blob) => SegName.Match(blob) is { Success: true } m ? int.Parse(m.Groups[2].Value) : null;
    public static string? NodeOf(string blob) => SegName.Match(blob) is { Success: true } m ? m.Groups[1].Value : null;
    /// <summary>The vectors segment a codes record's link names: same node, the vectors folder.</summary>
    public string VectorsOf(string codesBlob, int link) => Blob(ClipKind.Vectors, NodeOf(codesBlob) ?? Node, link);
}

/// <summary>The drama's segment marker, videos/&lt;id&gt;/clipseg.json: where its block of retained frames lies (written at the group step or when the clip output arrives, whichever is second). The clip step's own done marker is clip.json (<see cref="ClipOutput"/>).</summary>
public sealed record ClipMarker(string Model, string Scheme, int Dim, int Frames, string CodesBlob, string VectorsBlob, string BlockId, long Version, string Preprocessing)
{
    public const string File = "clipseg.json";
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

    /// <summary>The job's FULL clip output for the current model (every frame, row i = the frames file's row i), or null (no clip.json, another model).</summary>
    public static async Task<ClipVectors?> ReadVectorsAsync(IJobSource src, CancellationToken ct)
    {
        if (!ClipOutput.IsCurrent(await src.ReadAsync(ClipOutput.DoneFile, ct))) return null;
        var f16 = await src.ReadAsync(ClipOutput.VectorsFile, ct); var tb = await src.ReadAsync(ClipOutput.TableFile, ct); if (f16 == null || tb == null) return null;
        var table = ClipOutput.ParseTable(tb); if (f16.Length != table.Length * Clip.Dim * 2) return null;
        return new ClipVectors(new ClipHead(ClipKind.Vectors, ClipRecord.Version, 0, table.Length, Clip.Dim, Clip.Dim * 2, 0, 0, "", Clip.ModelId, ""), f16, table);
    }
}

/// <summary>What one write did (or, in a dry run, would do).</summary>
public sealed class ClipWriteStats
{
    public int BlockPuts, ListGets, ListPuts, StateGets, StatePuts, Conflicts, Reputs, Noops;
    /// <summary>Cache copies the writer made (a seal's, an open segment's refresh), the ones that failed (the source moved, or an error: the reader's fallback copies later), and the block lists read for them.</summary>
    public int SealCopies, OpenCopies, CopyFails, CopyListGets;
    public long BytesPut, BytesCopied;
    public int Ops => BlockPuts + ListGets + ListPuts + StateGets + StatePuts + SealCopies + OpenCopies + CopyFails + CopyListGets + (SealCopies + OpenCopies);   // a copy is one Put Blob From URL and one cache index put
    public override string ToString() => $"{BlockPuts} Put Block, {ListGets} Get Block List, {ListPuts} Put Block List, {StateGets} state read, {StatePuts} state write ({Conflicts} conflicts, {Reputs} re-puts, {Noops} unchanged), {BytesPut / 1048576.0:0.00} MB" + (SealCopies + OpenCopies + CopyFails > 0 ? $"; cache copies: {SealCopies} at a seal, {OpenCopies} of the open segment, {CopyFails} failed ({BytesCopied / 1048576.0:0} MB)" : "");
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
    /// <summary>
    /// Owner 2026-12-11: the writer makes the codes cache copies too. A sealed segment gets its final copy right away (as the node moves to the next number). The open segment is copied after EVERY codes commit (owner 8:25 AM PT: <see cref="OpenRefresh"/> default 0), in the background so the
    /// job does not wait the copy: one copy in flight per segment, and writes that land meanwhile cost exactly one more copy after it (on the then-latest ETag; a 412 just means a newer write came, and that follow-up covers it). <see cref="FlushAsync"/> (node stop) waits, bounded, for them.
    /// <see cref="OpenRefresh"/> above zero throttles it again (no copy sooner than that after the last; <see cref="FlushAsync"/> catches up). The reader's own copy stays as the fallback.
    /// </summary>
    public bool CacheCopies { get; init; } = true;
    public TimeSpan OpenRefresh { get; init; } = TimeSpan.Zero;
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;

    /// <summary>What a process knows of its open codes segments' caches (per store, as writers are made per drama): the copy in flight, whether a commit came while it ran or after the last copy.</summary>
    sealed class OpenCache { public DateTime LastCopy = DateTime.MinValue; public bool Dirty, Running, Pending; public Task Task = Task.CompletedTask; public readonly object Gate = new(); }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IStore, System.Collections.Concurrent.ConcurrentDictionary<string, OpenCache>> openCaches = new();
    System.Collections.Concurrent.ConcurrentDictionary<string, OpenCache> Opens => openCaches.GetOrCreateValue(store);

    /// <summary>One cache copy of this node's codes segment (a block list read first, for its ETag and offsets, unless one is at hand). Never throws: a failed copy is counted and left to the reader.</summary>
    async Task<bool> CopyCacheAsync(string blob, BlockList? known, bool seal, CancellationToken ct)
    {
        try
        {
            var bl = known; if (bl == null) { bl = await store.GetBlockListAsync(blob, ct); Interlocked.Increment(ref Stats.CopyListGets); }
            if (bl?.ETag == null || bl.Committed.Count == 0) return false;
            var info = SegInfo.From(blob, bl);
            var r = await ClipSegmentIndex.CopyNowAsync(store, info, ClipSegmentIndex.CacheBlob(blob), ClipSegmentIndex.CacheIndexBlob(blob), Clock(), cacheStats, ct);
            if (r.Outcome != CopyOutcome.Ok) { Interlocked.Increment(ref Stats.CopyFails); return false; }
            if (seal) Interlocked.Increment(ref Stats.SealCopies); else Interlocked.Increment(ref Stats.OpenCopies); Interlocked.Add(ref Stats.BytesCopied, info.Length); return true;
        }
        catch (Exception e) when (e is not OperationCanceledException) { Interlocked.Increment(ref Stats.CopyFails); Log.Info($"clip segments: cache copy of {blob} failed: {e.Message}; the reader will make it"); return false; }
    }
    readonly CacheStats cacheStats = new();

    /// <summary>Starts the segment's copy loop unless one runs (then it is told to go round once more). A copy that did not succeed leaves the segment dirty for the next write or the flush.</summary>
    void Kick(string blob, OpenCache st)
    {
        lock (st.Gate)
        {
            if (st.Running) { st.Pending = true; return; }
            st.Running = true; st.Pending = false; st.LastCopy = Clock();
            st.Task = Task.Run(async () =>
            {
                while (true)
                {
                    bool ok = await CopyCacheAsync(blob, null, false, CancellationToken.None);
                    lock (st.Gate) { if (ok && !st.Pending) st.Dirty = false; if (!st.Pending) { st.Running = false; return; } st.Pending = false; st.LastCopy = Clock(); }
                }
            });
        }
    }

    /// <summary>The open codes segment of this node was just committed to: start (or queue) its cache copy; with <see cref="OpenRefresh"/> above zero only when the last one is older than that.</summary>
    Task AfterOpenCommitAsync(string blob, CancellationToken ct)
    {
        if (!CacheCopies) return Task.CompletedTask;
        var st = Opens.GetOrAdd(blob, _ => new OpenCache());
        bool throttled; lock (st.Gate) { st.Dirty = true; throttled = OpenRefresh > TimeSpan.Zero && !st.Running && Clock() - st.LastCopy < OpenRefresh; }
        if (!throttled) Kick(blob, st);
        return Task.CompletedTask;
    }

    /// <summary>Waits for the copies in flight and for the ones queued behind them (tests, and a stop).</summary>
    public async Task DrainAsync()
    {
        foreach (var (_, st) in Opens.ToArray()) { Task tk; lock (st.Gate) tk = st.Task; await tk; }
    }

    /// <summary>Node stop or idle, best effort and bounded (<paramref name="wait"/>, default 60 s): the open segments that took commits since their last cache copy get one (a throttled one too), and the copies in flight are waited for.</summary>
    public async Task FlushAsync(CancellationToken ct, TimeSpan? wait = null)
    {
        if (!CacheCopies) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(wait ?? TimeSpan.FromSeconds(60));
        var work = Task.Run(async () =>
        {
            foreach (var (blob, st) in Opens.ToArray())
            {
                bool go; lock (st.Gate) go = st.Dirty && !st.Running;
                if (go) Kick(blob, st);
            }
            await DrainAsync();
        });
        try { await work.WaitAsync(cts.Token); } catch (OperationCanceledException) { }
    }

    /// <summary>The block id of a drama's record: its upload id and the record version (seconds since 1970 when written).</summary>
    public static string BlockIdFor(string upload, long version) => VideoAggregate.BlockId(upload, version);

    readonly int[] open = [-1, -1, -1];

    /// <summary>
    /// The segment of this node a new record of <paramref name="size"/> bytes goes into: the node's own open one while it has room (its committed length + the record within the cap, or it is empty), else the next number. Only this node adds to its segments,
    /// so there is nothing to win and nothing shared to write. The first time (a start), the node's open segment is found from the store: the highest number of its own in a listing of the kind's folder; after that it is kept. <paramref name="commit"/> false (the dry run) keeps nothing.
    /// </summary>
    public async Task<int> PlaceAsync(ClipKind kind, long size, bool commit, CancellationToken ct)
    {
        int k = (int)kind, n = open[k];   // Codes = 1, Vectors = 2
        if (n < 0)
        {
            Stats.StateGets++;
            n = (await store.ListAsync(layout.Dir(kind), false, false, ct)).Select(e => e.Name).Where(b => ClipSegmentLayout.NodeOf(b) == layout.Node).Select(b => ClipSegmentLayout.NumberOf(b)!.Value).DefaultIfEmpty(0).Max();
        }
        var bl = await store.GetBlockListAsync(layout.Blob(kind, n), ct); Stats.ListGets++;
        long len = bl?.Committed.Sum(c => c.Size) ?? 0; var sealedBlob = layout.Blob(kind, n); bool seals = len > 0 && len + size > layout.Cap(kind); if (seals) n++;
        if (commit) open[k] = n;
        // a sealed codes segment gets its cache copy now, conditional on the ETag just read (this node is its only writer): a reader never has to copy it
        if (seals && commit && kind == ClipKind.Codes && CacheCopies)
        {
            if (Opens.TryRemove(sealedBlob, out var was)) { Task tk; lock (was.Gate) tk = was.Task; await tk; }   // its copy in flight ends first; the final one follows
            await CopyCacheAsync(sealedBlob, bl, true, ct);
        }
        return n;
    }

    /// <summary>
    /// Writes the drama's two records, vectors first, codes second (a search that finds a drama's codes finds its vectors to rerank with), and answers its marker. A drama that has a marker (<paramref name="existing"/>) is replaced in the segments the marker names (in place:
    /// same position, new block); a new one goes where <see cref="PlaceAsync"/> says. The codes record is given the vectors segment's number.
    /// </summary>
    public async Task<ClipMarker> PutAsync(string upload, byte[] vectorsRecord, byte[] codesRecord, long version, ClipMarker? existing, CancellationToken ct)
    {
        if (!VideoAggregate.Supports(upload)) throw new ArgumentException($"'{upload}' is not an upload id a clip block can carry");
        var id = BlockIdFor(upload, version);
        string vb = existing?.VectorsBlob is { Length: > 0 } ev && ev.StartsWith(layout.Dir(ClipKind.Vectors), StringComparison.Ordinal) ? ev : layout.Blob(ClipKind.Vectors, await PlaceAsync(ClipKind.Vectors, vectorsRecord.Length, true, ct));
        string cb = existing?.CodesBlob is { Length: > 0 } ec && ec.StartsWith(layout.Dir(ClipKind.Codes), StringComparison.Ordinal) ? ec : layout.Blob(ClipKind.Codes, await PlaceAsync(ClipKind.Codes, codesRecord.Length, true, ct));
        ClipRecord.SetLink(codesRecord, ClipSegmentLayout.NumberOf(vb) ?? 0);
        await UpsertAsync(vb, upload, id, vectorsRecord, ct);
        await UpsertAsync(cb, upload, id, codesRecord, ct);
        if (ClipSegmentLayout.NodeOf(cb) == layout.Node && ClipSegmentLayout.NumberOf(cb) == open[(int)ClipKind.Codes]) await AfterOpenCommitAsync(cb, ct);
        return new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, ClipRecord.Parse(vectorsRecord).Frames, cb, vb, id, version, Clip.Preprocessing);
    }

    /// <summary>Takes the drama out of the segments its marker names (commit without its block). Its clip.json is the caller's.</summary>
    public async Task RemoveAsync(string upload, ClipMarker marker, CancellationToken ct)
    {
        if (marker.CodesBlob.Length > 0) await UpsertAsync(marker.CodesBlob, upload, "", null, ct);
        if (marker.VectorsBlob.Length > 0) await UpsertAsync(marker.VectorsBlob, upload, "", null, ct);
    }

    /// <summary>Guard: every block id in the segment (committed or uncommitted) must be one this writer makes (VideoAggregate block id of the right length and format). A foreign id (a ghosted "gd+..." rewrite, another tool) stops the write with an error naming the blob, rather than being committed over.</summary>
    public static void CheckBlockIds(string blob, BlockList? bl)
    {
        if (bl == null) return;
        int len = BlockIdFor("dQw4w9WgXcQ", 1).Length;
        foreach (var b in bl.Committed.Concat(bl.Uncommitted))
            if (b.Id.Length != len || VideoAggregate.Decode(b.Id) == null)
                throw new InvalidDataException($"clip segment {blob}: block id '{b.Id}' was not made by the clip writer (expected a {len}-character upload block id); the segment was rewritten outside the writer (ghosting?). Stopping; nothing was written to it.");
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
            CheckBlockIds(blob, bl);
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
        foreach (var c in fs.Chunks) foreach (var f in c.Frames) t.Add(new ClipFrame((float)f.T, uint.TryParse(c.Chunk, out var n) ? n : 0, f.Off < 0 ? 0 : (uint)f.Off, (uint)f.Len, (uint)t.Count));
        return t;
    }

    public static Built Build(string upload, IReadOnlyList<ClipFrame> frames, byte[] f16, long version)
    {
        if (f16.Length != frames.Count * Clip.Dim * 2) throw new InvalidOperationException($"clip: {f16.Length / (Clip.Dim * 2)} vectors for {frames.Count} frames");
        var codes = ClipCodes.Encode(ClipCodes.Scheme, f16, frames.Count, Clip.Dim);
        return new Built(ClipRecord.Build(ClipKind.Vectors, upload, Clip.ModelId, "", Clip.Dim, frames, f16, version), ClipRecord.Build(ClipKind.Codes, upload, Clip.ModelId, ClipCodes.Scheme, Clip.Dim, frames, codes, version));
    }

    public static async Task<ClipMarker?> ReadMarkerAsync(IStore store, Paths paths, string upload, CancellationToken ct) => ClipMarker.TryParse((await store.GetAsync(paths.Video(upload, ClipMarker.File), ct))?.Data);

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
                ["action"] = was == null ? (existing is { Length: > 0 } ? "add to the segment the old marker names (its block is missing)" : "add (appended to this node's open segment)") : $"replace the block of {upload} at offset {was.Off} ({was.Len} bytes) in place",
                ["ops"] = "Put Block, Get Block List, Put Block List (If-Match " + (bl?.ETag ?? "none: If-None-Match *") + ")" + (existing is { Length: > 0 } ? "" : "; no other write: the node's own open segment"),
            };
        }
        var vec = await One(ClipKind.Vectors, b.Vectors, old?.VectorsBlob is { } ov && ov.StartsWith(layout.Dir(ClipKind.Vectors), StringComparison.Ordinal) ? ov : null); var cod = await One(ClipKind.Codes, b.Codes, old?.CodesBlob is { } oc && oc.StartsWith(layout.Dir(ClipKind.Codes), StringComparison.Ordinal) ? oc : null);   // a marker that names a blob of another layout (an earlier sample) counts as none
        var marker = new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, frames.Count, (string)cod["blob"]!, (string)vec["blob"]!, ClipSegmentWriter.BlockIdFor(upload, version), version, Clip.Preprocessing);
        return new JsonObject
        {
            ["upload"] = upload, ["frames"] = frames.Count, ["model"] = Clip.ModelId, ["placement"] = "node " + layout.Node, ["writes"] = new JsonArray(vec, cod, new JsonObject { ["kind"] = "marker", ["blob"] = paths.Video(upload, ClipMarker.File), ["bytes"] = marker.ToJson().Length, ["ops"] = "Put Blob" }),
            ["opsPerDrama"] = old != null ? 7 : 11, ["bytesPerDrama"] = b.Vectors.Length + b.Codes.Length + marker.ToJson().Length, ["marker"] = JsonNode.Parse(marker.ToJson()),
        };
    }
}

/// <summary>
/// The clip step's own output (owner 2026-12-10): EVERY frame embedded, one-to-one with the drama's frames file (sscd/scene rows: same order, same count, same times). videos/&lt;id&gt;/clip.f16 = frames x dim float16, L2-normalised; clip.table = frames x 20 bytes
/// (f32 time, u32 chunk, u32 offset, u32 length, u32 row); clip.json = the done marker, written last. No segment is written here: segments hold the retained frames only and are written by <see cref="ClipSync"/>.
/// </summary>
public static class ClipOutput
{
    public const string DoneFile = "clip.json", VectorsFile = "clip.f16", TableFile = "clip.table";

    public static byte[] DoneJson(int frames) => JsonSerializer.SerializeToUtf8Bytes(new { v = 2, model = Clip.ModelId, dim = Clip.Dim, dtype = "float16", normalised = true, frames, vectors = VectorsFile, table = TableFile, preprocessing = Clip.Preprocessing,
        note = "every frame's clip vector, row i = row i of the frames file; the search segments hold only the retained rows and are written at the group step" }, new JsonSerializerOptions { WriteIndented = true });

    public static bool IsCurrent(byte[]? json)
    {
        if (json == null) return false;
        try { var j = JsonNode.Parse(json)?.AsObject(); return j != null && (string?)j["model"] == Clip.ModelId && (int?)j["dim"] == Clip.Dim && ((int?)j["frames"] ?? 0) > 0; }
        catch (JsonException) { return false; }
    }

    public static byte[] TableBytes(IReadOnlyList<ClipFrame> t)
    {
        var b = new byte[t.Count * ClipRecord.TableRowBytes]; int o = 0;
        foreach (var f in t)
        {
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), f.T); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 4), f.Chunk); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 8), f.Off);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 12), f.Len); BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o + 16), f.Row); o += ClipRecord.TableRowBytes;
        }
        return b;
    }

    public static ClipFrame[] ParseTable(byte[] b)
    {
        if (b.Length % ClipRecord.TableRowBytes != 0) throw new InvalidDataException("clip.table: not a whole number of rows");
        var r = new ClipFrame[b.Length / ClipRecord.TableRowBytes];
        for (int i = 0; i < r.Length; i++) { var t = b.AsSpan(i * ClipRecord.TableRowBytes); r[i] = new ClipFrame(BinaryPrimitives.ReadSingleLittleEndian(t), BinaryPrimitives.ReadUInt32LittleEndian(t[4..]), BinaryPrimitives.ReadUInt32LittleEndian(t[8..]), BinaryPrimitives.ReadUInt32LittleEndian(t[12..]), BinaryPrimitives.ReadUInt32LittleEndian(t[16..])); }
        return r;
    }

    /// <summary>The table of the stored frames with each row numbered: row i is the i-th frame of the frames file.</summary>
    public static List<ClipFrame> Table(ChunkDir fs) => ClipStep.FrameTable(fs);

    public static async Task WriteAsync(IStore store, Paths paths, string id, IReadOnlyList<ClipFrame> table, byte[] f16, CancellationToken ct)
    {
        if (f16.Length != table.Count * Clip.Dim * 2) throw new InvalidOperationException($"clip: {f16.Length / (Clip.Dim * 2)} vectors for {table.Count} frames");
        var rows = table.Select((f, i) => f with { Row = (uint)i }).ToList();
        await store.PutAsync(paths.Video(id, VectorsFile), f16, null, null, false, ct, "application/octet-stream");
        await store.PutAsync(paths.Video(id, TableFile), TableBytes(rows), null, null, false, ct, "application/octet-stream");
        await store.PutAsync(paths.Video(id, DoneFile), DoneJson(rows.Count), null, null, false, ct, "application/json");   // the done marker last
    }

    public static async Task<(byte[] F16, ClipFrame[] Table)?> ReadAsync(IStore store, Paths paths, string id, CancellationToken ct)
    {
        if (!IsCurrent((await store.GetAsync(paths.Video(id, DoneFile), ct))?.Data)) return null;
        var f = (await store.GetAsync(paths.Video(id, VectorsFile), ct))?.Data; var t = (await store.GetAsync(paths.Video(id, TableFile), ct))?.Data; if (f == null || t == null) return null;
        var table = ParseTable(t); return f.Length == table.Length * Clip.Dim * 2 ? (f, table) : null;
    }
}

/// <summary>
/// Writes a drama's record of RETAINED frames into the segments (owner 2026-12-10). Both the group step (right after it decides retention) and the clip step (when its output arrives) call <see cref="SyncAsync"/>; whichever comes second finds the other's
/// result and writes; the first finds nothing to do and returns. The block id is derived from the kept rows, the model and the scheme, so writing twice, in either order, leaves one block and the second write is a no-op; a re-group that changes the kept set
/// replaces the drama's block in place (the ETag-conditional commit). Every row carries its frames-file row.
/// </summary>
/// <summary>`clip segments drop --node N [--dry-run]`: retires a node's segments (codes and vectors, and their mirrored .idx.json) from the clip search index. This is search index data, not upload data: the dramas' own clip output and markers are untouched, and a backfill re-codes them into the running nodes' segments.</summary>
public static class ClipSegmentDrop
{
    public static async Task<List<string>> RunAsync(IStore store, ClipSegmentLayout layout, string node, bool dryRun, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(node) || node != ClipSegmentLayout.SafeNode(node)) throw new ArgumentException("--node must be a plain node name (letters, digits, . _ -)");
        var hit = new List<string>();
        foreach (var kind in new[] { ClipKind.Codes, ClipKind.Vectors })
            foreach (var e in await store.ListAsync(layout.Dir(kind), false, false, ct))
            {
                // the node's cache copies (<seg>.cache.bin, <seg>.cache.idx.json) go with its segments
                  var bin = e.Name.EndsWith(ClipSegmentIndex.CacheIndexSuffix, StringComparison.Ordinal) ? e.Name[..^ClipSegmentIndex.CacheIndexSuffix.Length] : e.Name.EndsWith(ClipSegmentIndex.CacheSuffix, StringComparison.Ordinal) ? e.Name[..^ClipSegmentIndex.CacheSuffix.Length] : e.Name.EndsWith(".idx.json", StringComparison.Ordinal) ? e.Name[..^".idx.json".Length] : e.Name;
                if (ClipSegmentLayout.NodeOf(bin) == node && bin.EndsWith(".bin", StringComparison.Ordinal)) hit.Add(e.Name);
            }
        hit.Sort(StringComparer.Ordinal);
        if (!dryRun) foreach (var n in hit) await store.DeleteAsync(n, ct);
        return hit;
    }
}

public static class ClipSync
{
    public sealed record Outcome(string State, int Kept, int Total, ClipMarker? Marker, ClipWriteStats? Stats);

    /// <summary>The block's version: a stable number from the model, scheme, frame count and kept rows (1..9,999,999,998, as the block id allows).</summary>
    public static long BlockVersion(IReadOnlyList<int> rows, int total)
    {
        var head = Encoding.UTF8.GetBytes($"{Clip.ModelId}|{ClipCodes.Scheme}|{Clip.Dim}|{total}|"); var all = new byte[head.Length + rows.Count * 4]; head.CopyTo(all, 0);
        for (int i = 0; i < rows.Count; i++) BinaryPrimitives.WriteInt32LittleEndian(all.AsSpan(head.Length + i * 4), rows[i]);
        return (long)(BinaryPrimitives.ReadUInt64LittleEndian(System.Security.Cryptography.SHA256.HashData(all)) % 9_999_999_998UL) + 1;
    }

    public static async Task<Outcome> WriteRowsAsync(IStore store, Paths paths, ClipSegmentLayout layout, string id, byte[] f16, IReadOnlyList<ClipFrame> table, IReadOnlyList<int> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return new("empty", 0, table.Count, null, null);
        var existing = await ClipStep.ReadMarkerAsync(store, paths, id, ct); long version = BlockVersion(rows, table.Count);
        if (existing is { IsCurrent: true } && existing.BlockId == ClipSegmentWriter.BlockIdFor(id, version) && existing.Frames == rows.Count) return new("unchanged", rows.Count, table.Count, existing, null);
        var sub = new byte[rows.Count * Clip.Dim * 2]; var fr = new ClipFrame[rows.Count];
        for (int k = 0; k < rows.Count; k++) { int r = rows[k]; Buffer.BlockCopy(f16, r * Clip.Dim * 2, sub, k * Clip.Dim * 2, Clip.Dim * 2); fr[k] = table[r] with { Row = (uint)r }; }
        var b = ClipStep.Build(id, fr, sub, version); var w = new ClipSegmentWriter(store, layout);
        var m = await w.PutAsync(id, b.Vectors, b.Codes, version, existing, ct);
        await store.PutAsync(paths.Video(id, ClipMarker.File), m.ToJson(), null, null, false, ct, "application/json");
        return new(existing == null ? "written" : "replaced", rows.Count, table.Count, m, w.Stats);
    }

    /// <summary>The frames-file rows a retained file holds: its times matched, in order, against the clip output's times (which are the frames file's).</summary>
    public static async Task<int[]> RowsOfRetainedAsync(IStore store, string retainedFile, IReadOnlyList<ClipFrame> table, CancellationToken ct)
    {
        var z = await FramesReader.OpenAsync(store, retainedFile, ct) ?? throw new FileNotFoundException(retainedFile); var h = await z.ReadHeaderAsync(ct);
        var blocks = await z.ReadBlocksAsync(Enumerable.Range(0, h.K).ToList(), CenterSearch.MergeGap, CenterSearch.MaxMerged, ct);
        var times = new List<float>(); foreach (var (_, m) in blocks) times.AddRange(m.Times); times.Sort();
        var rows = new List<int>(times.Count); int at = 0;
        foreach (var t in times)
        {
            while (at < table.Count && table[at].T != t) at++;
            if (at >= table.Count) throw new InvalidDataException($"{retainedFile}: a retained frame at {t} s is not in the clip output");
            rows.Add(at++);
        }
        return [.. rows];
    }

    /// <summary>
    /// Writes the drama's record if both halves are there. <paramref name="keepRows"/> (the group step knows them) else the grouping record's retained file decides: its frames when it has one, all rows otherwise.
    /// <paramref name="frameTimes"/> (the group step's own frames) must equal the clip output's times row for row: the 1:1 rule.
    /// </summary>
    public static async Task<Outcome> SyncAsync(IStore store, Paths paths, string id, CancellationToken ct, ClipSegmentLayout? layout = null, IReadOnlyList<int>? keepRows = null, IReadOnlyList<float>? frameTimes = null, string? node = null)
    {
        var rec = (await VideoJson.ReadAsync(store, paths, id, ct))?.Root["grouping"] as JsonObject; if (rec == null) return new("waiting for the group step", 0, 0, null, null);
        if (await ClipOutput.ReadAsync(store, paths, id, ct) is not { } o) return new("waiting for the clip step", 0, 0, null, null);
        var (f16, table) = o; int total = (int?)rec["frames"] ?? 0;
        if (total > 0 && total != table.Length) throw new InvalidDataException($"{id}: the clip output has {table.Length} frames, the frames file {total}");
        if (frameTimes != null)
        {
            if (frameTimes.Count != table.Length) throw new InvalidDataException($"{id}: the clip output has {table.Length} frames, the frames file {frameTimes.Count}");
            for (int i = 0; i < table.Length; i++) if (table[i].T != frameTimes[i]) throw new InvalidDataException($"{id}: clip row {i} is at {table[i].T} s, the frames file row at {frameTimes[i]} s");
        }
        IReadOnlyList<int> rows = keepRows ?? ((string?)rec["retainedFile"] is { Length: > 0 } rf ? await RowsOfRetainedAsync(store, rf, table, ct) : Enumerable.Range(0, table.Length).ToArray());
        layout ??= new ClipSegmentLayout(ClipSegmentLayout.DefaultPrefix(paths), node: ClipSegmentLayout.DefaultNode(node));
        return await WriteRowsAsync(store, paths, layout, id, f16, table, rows, ct);
    }
}
