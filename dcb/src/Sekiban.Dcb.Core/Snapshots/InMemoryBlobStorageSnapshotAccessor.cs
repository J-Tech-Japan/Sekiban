using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;

namespace Sekiban.Dcb.Snapshots;

/// <summary>
///     In-memory implementation for concept verification and unit tests.
/// </summary>
[Obsolete(
    "Moved to Sekiban.Dcb.Core.Testing (namespace Sekiban.Dcb.Testing). This type is volatile/in-process and is for tests only; it lives in a production package for historical reasons, which is how it reached production once. Behaviour is unchanged and it will not be removed before the next major version.")]
public class InMemoryBlobStorageSnapshotAccessor : IBlobStorageSnapshotAccessor, IBlobStorageSnapshotMaintenance
{
    private readonly ConcurrentDictionary<string, byte[]> _store = new();

    private readonly object _maintenanceLock = new();
    private readonly Dictionary<string, SnapshotBlobListing> _listings = new(StringComparer.Ordinal);
    public string? KeyPrefix => null;

    public string ProviderName => "InMemoryBlobStorage";

    public async Task<string> WriteAsync(Stream data, string projectorName, CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        await data.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        var bytes = ms.ToArray();

        // Generate a deterministic-ish key based on projector and content hash
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var key = $"{Sanitize(projectorName)}/{hash}";
        lock (_maintenanceLock)
        {
            _store[key] = bytes;
            _listings[key] = new(key, DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"));
        }
        return key;
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        if (_store.TryGetValue(key, out var data))
        {
            return Task.FromResult<Stream>(new MemoryStream(data, writable: false));
        }
        throw new FileNotFoundException($"Snapshot not found for key: {key}");
    }

    public async IAsyncEnumerable<SnapshotBlobListing> ListAsync(string? keyPrefix,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        SnapshotBlobListing[] entries;
        lock (_maintenanceLock) entries = _listings.Values.ToArray();
        await Task.CompletedTask;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (keyPrefix is null || entry.Key.StartsWith(keyPrefix, StringComparison.Ordinal)) yield return entry;
        }
    }

    public Task<bool> DeleteAsync(string key, string? ifMatchETag, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_maintenanceLock)
        {
            if (!_listings.TryGetValue(key, out var entry)) return Task.FromResult(false);
            if (ifMatchETag is not null && entry.ETag != ifMatchETag)
                throw new InvalidOperationException("Snapshot ETag no longer matches.");
            _listings.Remove(key);
            return Task.FromResult(_store.TryRemove(key, out _));
        }
    }

    private static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.ToString();
    }
}
