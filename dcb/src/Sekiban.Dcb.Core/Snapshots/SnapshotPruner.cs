using System.Text.Json;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Storage.Checkpoints;

namespace Sekiban.Dcb.Snapshots;

/// <summary>Explicit snapshot maintenance. Call only in a maintenance window with a complete store inventory.</summary>
public static class SnapshotPruner
{
    public static async Task<IReadOnlyList<SnapshotInventoryEntry>> ListSnapshotsAsync(
        IMultiProjectionStateStore store, JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
    {
        var rows = await store.ListAllAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ProjectorStateInfo> observed = [];
        var references = new List<OffloadKeyReference>();
        await foreach (var reference in OffloadKeyEnumerator.EnumerateObservedAsync(
            store, jsonOptions, entries => observed = entries, cancellationToken).ConfigureAwait(false))
            references.Add(reference);
        var first = rows.ToDictionary(r => new SnapshotVersion(r.ProjectorName, r.ProjectorVersion));
        var second = observed.Select(r => new SnapshotVersion(r.ProjectorName, r.ProjectorVersion)).ToHashSet();
        return first.Keys.Union(second).Select(version =>
        {
            first.TryGetValue(version, out var row);
            var refs = references.Where(r => r.ProjectorName == version.ProjectorName &&
                r.ProjectorVersion == version.ProjectorVersion).ToArray();
            var inconsistent = row is null || !second.Contains(version);
            return new SnapshotInventoryEntry(version.ProjectorName, version.ProjectorVersion,
                row?.LastSortableUniqueId, row?.EventsProcessed,
                inconsistent ? [] : refs.Where(r => r.Kind != OffloadKeyReferenceKind.Undecodable).ToArray(),
                inconsistent || refs.Any(r => r.Kind == OffloadKeyReferenceKind.Undecodable),
                inconsistent ? "Inconsistent snapshot inventory: row seen by only one listing read." :
                    string.Join("; ", refs.Where(r => r.Kind == OffloadKeyReferenceKind.Undecodable).Select(r => r.Detail)));
        }).ToArray();
    }

    public static async Task<IReadOnlyList<SnapshotVersion>> DeleteRetiredProjectorVersionsAsync(
        IMultiProjectionStateStore store, IReadOnlyDictionary<string, string> currentVersions,
        CancellationToken cancellationToken = default)
    {
        var deleted = new List<SnapshotVersion>();
        var checkpoints = new CheckpointMutationCoordinator(store, static () => { });
        foreach (var row in await store.ListAllAsync(cancellationToken).ConfigureAwait(false))
            if (currentVersions.TryGetValue(row.ProjectorName, out var current) && current != row.ProjectorVersion &&
                await checkpoints.DeleteRetiredVersionAsync(row.ProjectorName, row.ProjectorVersion, cancellationToken).ConfigureAwait(false))
                deleted.Add(new(row.ProjectorName, row.ProjectorVersion));
        return deleted;
    }

    /// <summary>
    /// Deletes unreferenced snapshot blobs. Full keys containing a directory segment exactly equal to
    /// control or segments are always excluded, so projectors with either name are never pruned.
    /// </summary>
    public static async Task<SnapshotBlobPruneResult> DeleteUnreferencedBlobsAsync(
        SnapshotBlobPruneRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.WritersStopped) throw new InvalidOperationException("Stop writers, readers and builders before pruning.");
        if (request.GracePeriod <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(request.GracePeriod));
        if (request.Stores.Count == 0) throw new ArgumentException("Include at least one state store in the inventory.", nameof(request.Stores));
        var candidates = new List<SnapshotBlobListing>();
        var deleted = new List<string>();
        SnapshotBlobPruneResult Result(SnapshotBlobPruneOutcome outcome, string? reason = null,
            IReadOnlyList<string>? missing = null) => new(outcome, reason, candidates.ToArray(), deleted.ToArray(), missing ?? []);
        var verifying = false;
        string? deletionFailure = null;
        try
        {
            var references = await ReferencesAsync(request.Stores, cancellationToken).ConfigureAwait(false);
            var prefixes = (request.ListingPrefixes ?? [request.Accessor.KeyPrefix, null])
                .Select(p => p?.TrimEnd('/') ?? "").Distinct(StringComparer.Ordinal).ToArray();
            var listed = new Dictionary<string, SnapshotBlobListing>(StringComparer.Ordinal);
            foreach (var prefix in prefixes)
                await foreach (var blob in request.Accessor.ListAsync(prefix.Length == 0 ? null : prefix + "/", cancellationToken).ConfigureAwait(false))
                    listed.TryAdd(blob.Key, blob);
            // A complete listing also checks references outside the candidate prefixes before any deletion.
            var existing = await ExistingAsync(request.Accessor, cancellationToken).ConfigureAwait(false);
            var missing = Missing(references, request.Accessor.ProviderName, existing);
            if (missing.Length != 0) return Result(SnapshotBlobPruneOutcome.Aborted, "Referenced keys absent before deletion.", missing);
            var cutoff = DateTimeOffset.UtcNow - request.GracePeriod;
            var referencedKeys = references.Select(r => r.OffloadKey!).ToHashSet(StringComparer.Ordinal);
            foreach (var blob in listed.Values)
            {
                if (blob.Key.Split('/').SkipLast(1).Any(segment => segment is "control" or "segments")) continue;
                // Prefer a nonempty prefix even when the key is also returned by a root listing.
                var prefix = prefixes.Where(p => p.Length > 0 && blob.Key.StartsWith(p + "/", StringComparison.Ordinal))
                    .OrderByDescending(p => p.Length).FirstOrDefault();
                if (prefix is null && !prefixes.Contains("")) continue;
                var relative = prefix is null ? blob.Key : blob.Key[(prefix.Length + 1)..];
                if (Allowed(relative, request.KnownProjectorNames) && blob.LastModifiedUtc < cutoff &&
                    !referencedKeys.Contains(blob.Key)) candidates.Add(blob);
            }
            var latest = await ReferencesAsync(request.Stores, cancellationToken).ConfigureAwait(false);
            existing = await ExistingAsync(request.Accessor, cancellationToken).ConfigureAwait(false);
            missing = Missing(references.Concat(latest), request.Accessor.ProviderName, existing);
            if (missing.Length != 0) return Result(SnapshotBlobPruneOutcome.Aborted, "Referenced keys absent before deletion.", missing);
            referencedKeys.UnionWith(latest.Select(r => r.OffloadKey!));
            candidates.RemoveAll(b => referencedKeys.Contains(b.Key));
            if (!request.DryRun)
            {
                try
                {
                    foreach (var blob in candidates)
                        if (await request.Accessor.DeleteAsync(blob.Key, blob.ETag, cancellationToken).ConfigureAwait(false))
                            deleted.Add(blob.Key);
                }
                catch (Exception ex)
                {
                    deletionFailure = $"Deletion failed: {ex.Message}";
                }
            }
            verifying = true;
            var final = await ReferencesAsync(request.Stores, cancellationToken).ConfigureAwait(false);
            existing = await ExistingAsync(request.Accessor, cancellationToken).ConfigureAwait(false);
            missing = Missing(final, request.Accessor.ProviderName, existing);
            if (missing.Length != 0) return Result(SnapshotBlobPruneOutcome.VerificationFailed,
                deletionFailure is null ? "Restore missing keys before resuming applications." :
                    $"{deletionFailure} Restore missing keys before resuming applications.", missing);
            if (deletionFailure is not null) return Result(SnapshotBlobPruneOutcome.VerificationFailed,
                $"{deletionFailure} Verification completed: no referenced keys missing.");
            return Result(request.DryRun ? SnapshotBlobPruneOutcome.DryRun : SnapshotBlobPruneOutcome.Completed);
        }
        catch (Exception ex)
        {
            if (!verifying) cancellationToken.ThrowIfCancellationRequested();
            return Result(verifying ? SnapshotBlobPruneOutcome.VerificationFailed : SnapshotBlobPruneOutcome.Aborted,
                verifying ? $"{deletionFailure} Verification did not run: {ex.Message}".TrimStart() : ex.Message);
        }
    }

    private static bool Allowed(string relative, IReadOnlyCollection<string> names)
    {
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name) || name.Split('/').Any(string.IsNullOrEmpty) ||
                !relative.StartsWith(name + "/", StringComparison.Ordinal)) continue;
            var tail = relative[(name.Length + 1)..].Split('/');
            if (tail.Length is 1 or 2 && tail.All(s => s.Length > 0) && tail[^1].EndsWith(".bin", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static async Task<List<OffloadKeyReference>> ReferencesAsync(IReadOnlyList<SnapshotPruneStore> stores, CancellationToken ct)
    {
        var references = new List<OffloadKeyReference>();
        foreach (var source in stores)
            await foreach (var reference in OffloadKeyEnumerator.EnumerateAsync(source.Store, source.JsonOptions, ct).ConfigureAwait(false))
            {
                if (reference.Kind == OffloadKeyReferenceKind.Undecodable)
                    throw new InvalidOperationException($"Undecodable {reference.ProjectorName}/{reference.ProjectorVersion}: {reference.Detail}");
                references.Add(reference);
            }
        return references;
    }

    private static async Task<HashSet<string>> ExistingAsync(IBlobStorageSnapshotMaintenance accessor, CancellationToken ct)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var blob in accessor.ListAsync(null, ct).ConfigureAwait(false)) keys.Add(blob.Key);
        return keys;
    }

    private static string[] Missing(IEnumerable<OffloadKeyReference> references, string provider, HashSet<string> existing) =>
        references.Where(r => r.StorageProvider is null || r.StorageProvider == provider)
            .Select(r => r.OffloadKey!).Distinct(StringComparer.Ordinal).Where(k => !existing.Contains(k)).ToArray();
}
