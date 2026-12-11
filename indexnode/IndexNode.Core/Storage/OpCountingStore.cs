using System.Collections.Concurrent;

namespace IndexNode;

/// <summary>
/// 0.13.157: forwards to another store and counts the operations by kind (reads, writes), for a one-off command to report what it cost (`ai rule-holds`).
/// Read-only: every write throws (<see cref="ReadOnlyStoreException"/>), so a dry run cannot write to the store whatever the code under it does.
/// </summary>
public sealed class OpCountingStore(IStore inner, bool readOnly) : IStore
{
    readonly ConcurrentDictionary<string, int> ops = new(StringComparer.Ordinal);
    public IStore Inner => inner;
    public bool ReadOnly => readOnly;
    public IReadOnlyDictionary<string, int> Ops => new SortedDictionary<string, int>(ops, StringComparer.Ordinal);
    public int Reads => ops.Where(kv => !IsWrite(kv.Key)).Sum(kv => kv.Value);
    public int Writes => ops.Where(kv => IsWrite(kv.Key)).Sum(kv => kv.Value);
    public static bool IsWrite(string op) => op.StartsWith("Put", StringComparison.Ordinal) || op.StartsWith("Create", StringComparison.Ordinal) || op.StartsWith("Append", StringComparison.Ordinal) || op.StartsWith("Seal", StringComparison.Ordinal)
        || op.StartsWith("Set", StringComparison.Ordinal) || op.StartsWith("Delete", StringComparison.Ordinal) || op.StartsWith("Acquire", StringComparison.Ordinal) || op.StartsWith("Renew", StringComparison.Ordinal) || op.StartsWith("Release", StringComparison.Ordinal);
    void R(string op) => ops.AddOrUpdate(op, 1, (_, n) => n + 1);
    void W(string op) { if (readOnly) throw new ReadOnlyStoreException(op); ops.AddOrUpdate(op, 1, (_, n) => n + 1); }

    public Task<bool> CreateAppendBlobAsync(string name, bool onlyIfNew, CancellationToken ct) { W("CreateAppendBlobAsync"); return inner.CreateAppendBlobAsync(name, onlyIfNew, ct); }
    public Task<AppendResult> AppendBlockAsync(string name, byte[] data, long appendPos, CancellationToken ct) { W("AppendBlockAsync"); return inner.AppendBlockAsync(name, data, appendPos, ct); }
    public Task<AppendRead> ReadAppendAsync(string name, long offset, int maxLen, CancellationToken ct) { R("ReadAppendAsync"); return inner.ReadAppendAsync(name, offset, maxLen, ct); }
    public Task<bool?> SealAppendBlobAsync(string name, long appendPos, CancellationToken ct) { W("SealAppendBlobAsync"); return inner.SealAppendBlobAsync(name, appendPos, ct); }
    public Task<bool> PutIfMatchAsync(string name, byte[] data, string? etag, CancellationToken ct) { W("PutIfMatchAsync"); return inner.PutIfMatchAsync(name, data, etag, ct); }
    public Task<bool> PutIfMatchAsync(string name, byte[] data, string? etag, IReadOnlyDictionary<string, string> meta, CancellationToken ct) { W("PutIfMatchAsync"); return inner.PutIfMatchAsync(name, data, etag, meta, ct); }
    public Task<AppendInfo?> GetAppendInfoAsync(string name, CancellationToken ct) { R("GetAppendInfoAsync"); return inner.GetAppendInfoAsync(name, ct); }
    public Task PutBlockAsync(string name, string blockId, byte[] data, CancellationToken ct) { W("PutBlockAsync"); return inner.PutBlockAsync(name, blockId, data, ct); }
    public Task<BlockList?> GetBlockListAsync(string name, CancellationToken ct) { R("GetBlockListAsync"); return inner.GetBlockListAsync(name, ct); }
    public Task<CopyResult> CopyBlobAsync(string dest, string source, string sourceETag, IReadOnlyDictionary<string, string> meta, CancellationToken ct) { W("CopyBlobAsync"); return inner.CopyBlobAsync(dest, source, sourceETag, meta, ct); }
    public Task<bool> PutBlockListAsync(string name, IReadOnlyList<string> blockIds, string? etag, CancellationToken ct) { W("PutBlockListAsync"); return inner.PutBlockListAsync(name, blockIds, etag, ct); }
    public Task<(bool Ok, string? ETag)> PutIfMatchWithETagAsync(string name, byte[] data, string? etag, CancellationToken ct) { W("PutIfMatchWithETagAsync"); return inner.PutIfMatchWithETagAsync(name, data, etag, ct); }
    public Task<BlobProps?> HeadAsync(string name, CancellationToken ct) { R("HeadAsync"); return inner.HeadAsync(name, ct); }
    public Task<RangeRead> GetRangeAsync(string name, long off, int len, string? ifMatch, CancellationToken ct) { R("GetRangeAsync"); return inner.GetRangeAsync(name, off, len, ifMatch, ct); }
    public Task<bool> PutZipIfMatchAsync(string name, string path, IReadOnlyDictionary<string, string> metadata, IReadOnlyDictionary<string, string>? tags, string etag, CancellationToken ct) { W("PutZipIfMatchAsync"); return inner.PutZipIfMatchAsync(name, path, metadata, tags, etag, ct); }
    public Task<bool> PutZipAsync(string name, string path, IReadOnlyDictionary<string, string> metadata, IReadOnlyDictionary<string, string>? tags, bool onlyIfNew, CancellationToken ct) { W("PutZipAsync"); return inner.PutZipAsync(name, path, metadata, tags, onlyIfNew, ct); }
    public Task<IReadOnlyList<BlobEntry>> FindByTagsAsync(string where, CancellationToken ct) { R("FindByTagsAsync"); return inner.FindByTagsAsync(where, ct); }
    public Task<IReadOnlyList<BlobEntry>> ListAsync(string prefix, bool withTags, bool withMetadata, CancellationToken ct) { R("ListAsync"); return inner.ListAsync(prefix, withTags, withMetadata, ct); }
    public Task<BlobContent?> GetAsync(string name, CancellationToken ct) { R("GetAsync"); return inner.GetAsync(name, ct); }
    public Task<ConditionalResult> GetIfChangedAsync(string name, string? etag, CancellationToken ct) { R("GetIfChangedAsync"); return inner.GetIfChangedAsync(name, etag, ct); }
    public Task<IReadOnlyDictionary<string, string>?> GetTagsAsync(string name, CancellationToken ct) { R("GetTagsAsync"); return inner.GetTagsAsync(name, ct); }
    public Task DownloadToFileAsync(string name, string path, CancellationToken ct) { R("DownloadToFileAsync"); return inner.DownloadToFileAsync(name, path, ct); }
    public Task<BlobProps?> DownloadToFileWithPropsAsync(string name, string path, CancellationToken ct) { R("DownloadToFileWithPropsAsync"); return inner.DownloadToFileWithPropsAsync(name, path, ct); }
    public Task<string?> AcquireLeaseAsync(string name, int seconds, CancellationToken ct) { W("AcquireLeaseAsync"); return inner.AcquireLeaseAsync(name, seconds, ct); }
    public Task RenewLeaseAsync(string name, string leaseId, CancellationToken ct) { W("RenewLeaseAsync"); return inner.RenewLeaseAsync(name, leaseId, ct); }
    public Task ReleaseLeaseAsync(string name, string leaseId, CancellationToken ct) { W("ReleaseLeaseAsync"); return inner.ReleaseLeaseAsync(name, leaseId, ct); }
    public Task SetMetadataAsync(string name, IReadOnlyDictionary<string, string> metadata, string? leaseId, CancellationToken ct) { W("SetMetadataAsync"); return inner.SetMetadataAsync(name, metadata, leaseId, ct); }
    public Task SetTagsAsync(string name, IReadOnlyDictionary<string, string> tags, string? leaseId, CancellationToken ct) { W("SetTagsAsync"); return inner.SetTagsAsync(name, tags, leaseId, ct); }
    public Task DeleteAsync(string name, CancellationToken ct) { W("DeleteAsync"); return inner.DeleteAsync(name, ct); }
    public Task<bool> PutAsync(string name, byte[] data, IReadOnlyDictionary<string, string>? tags, string? leaseId, bool onlyIfNew, CancellationToken ct, string contentType = "application/json") { W("PutAsync"); return inner.PutAsync(name, data, tags, leaseId, onlyIfNew, ct, contentType); }
    public Task PutFileAsync(string name, string path, string contentType, IProgress<long>? progress, CancellationToken ct) { W("PutFileAsync"); return inner.PutFileAsync(name, path, contentType, progress, ct); }
}

/// <summary>A write was asked of a read-only <see cref="OpCountingStore"/> (a dry run).</summary>
public sealed class ReadOnlyStoreException(string op) : InvalidOperationException($"dry run: the store is read-only ({op} refused)");
