namespace Sekiban.Dcb.Snapshots;

/// <summary>Optional storage maintenance capability. All keys are provider keys, without normalization.</summary>
public interface IBlobStorageSnapshotMaintenance
{
    /// <summary>The provider identifier used in snapshot references.</summary>
    string ProviderName { get; }
    /// <summary>The write prefix, normalized with TrimEnd('/'); null or empty means no prefix.</summary>
    string? KeyPrefix { get; }
    /// <summary>Lists keys starting with the supplied prefix; null lists the whole container. Includes all pages.</summary>
    IAsyncEnumerable<SnapshotBlobListing> ListAsync(string? keyPrefix, CancellationToken cancellationToken = default);
    /// <summary>
    /// Deletes the active object and this node's cache file (best effort). Returns false when absent.
    /// Azure honors If-Match; S3 intentionally ignores it. A failed condition does not delete the object.
    /// Other nodes' cache directories and retained provider versions require operator cleanup.
    /// </summary>
    Task<bool> DeleteAsync(string key, string? ifMatchETag, CancellationToken cancellationToken = default);
}

/// <summary>Metadata read directly from storage, never from the node-local snapshot cache.</summary>
public sealed record SnapshotBlobListing(string Key, DateTimeOffset LastModifiedUtc, string ETag);
