using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Storage;
using Store = Sekiban.Dcb.Testing.InMemoryMultiProjectionStateStore;

namespace Sekiban.Dcb.WithResult.Tests;

public class SnapshotPrunerTests
{
    private static async Task Save(Store store, string key, string version = "1", string name = "p", string? provider = "test", bool row = false)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new SerializableMultiProjectionStateEnvelope(!row, null,
            row ? null : new SerializableMultiProjectionStateOffloaded(key, provider!, "T", name, version,
                "position-100000", Guid.Empty, 123, true, true, 12)));
        using var stream = new MemoryStream(payload);
        var request = new MultiProjectionStateWriteRequest(name, version, "T", "position-100000", 123,
            row, row ? key : null, row ? provider : null, payload.Length, payload.Length, "writer",
            DateTime.UtcNow, DateTime.UtcNow, "test", null);
        Assert.True(await store.UpsertFromStreamAsync(request, stream, int.MaxValue));
    }

    private static SnapshotBlobPruneRequest Request(Blob blob, params IMultiProjectionStateStore[] stores) => new()
    {
        Stores = stores.Select(s => new SnapshotPruneStore(s)).ToArray(), Accessor = blob,
        KnownProjectorNames = ["p"], GracePeriod = TimeSpan.FromHours(1), WritersStopped = true
    };

    [Fact]
    public async Task Retires_only_selected_versions_then_deletes_their_blobs_and_same_version_orphans()
    {
        var store = new Store(); var blob = new Blob();
        var old = await blob.WriteAsync(new MemoryStream([1]), "p/1");
        var current = await blob.WriteAsync(new MemoryStream([2]), "p/2");
        var orphan = await blob.WriteAsync(new MemoryStream([3]), "p/2");
        await Save(store, old); await Save(store, current, "2"); await Save(store, current, "1", "other");
        var removed = await SnapshotPruner.DeleteRetiredProjectorVersionsAsync(store, new Dictionary<string, string> { ["p"] = "2" });
        Assert.Equal(new SnapshotVersion("p", "1"), Assert.Single(removed));
        Assert.NotNull(await store.GetLatestForVersionAsync("other", "1"));
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, store));
        Assert.Equal(SnapshotBlobPruneOutcome.Completed, result.Outcome);
        Assert.Equal(new[] { old, orphan }.Order(), result.DeletedKeys.Order());
        Assert.Contains(current, blob.Objects.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Union_keeps_row_and_envelope_references_in_other_service_store(bool row)
    {
        var a = new Store(new ServiceScope("service-a")); var b = new Store(new ServiceScope("service-b")); var blob = new Blob();
        blob.Add("p/kept.bin"); await Save(b, "p/kept.bin", row: row);
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, a, b));
        Assert.Equal(SnapshotBlobPruneOutcome.Completed, result.Outcome); Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task Undecodable_and_failed_enumeration_abort_before_deletion()
    {
        var store = new Store(); var blob = new Blob(); blob.Add("p/old.bin");
        await Save(store, "p/old.bin");
        using var invalid = new MemoryStream("{}"u8.ToArray());
        await store.UpsertFromStreamAsync(new("p", "1", "T", "s", 1, false, null, null, 2, 2, "w", DateTime.UtcNow, DateTime.UtcNow, "t", null), invalid, int.MaxValue);
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, store));
        Assert.Equal(SnapshotBlobPruneOutcome.Aborted, result.Outcome); Assert.Empty(blob.Deletes);
        Assert.Contains("Undecodable", result.Reason);
        var failed = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, new ChangingStore(store) { FailAt = 1 }));
        Assert.Equal(SnapshotBlobPruneOutcome.Aborted, failed.Outcome); Assert.Empty(blob.Deletes);
    }

    [Fact]
    public async Task Allow_list_age_and_prefix_boundaries_and_deduplication()
    {
        var blob = new Blob();
        foreach (var key in new[] { "p/a.bin", "snap/p/a.bin", "snap/p/1/a.bin", "snap/p/nested/extra/a.bin",
            "p/a.json", "pq/a.bin", "unknown/a.bin", "control/p/a.bin", "segments/p/a.bin", "snapExtra/p/a.bin", "snap/control/a.bin" }) blob.Add(key);
        blob.Add("snap/p/young.bin", DateTimeOffset.UtcNow);
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, new Store()));
        Assert.Equal(new[] { "p/a.bin", "snap/p/1/a.bin", "snap/p/a.bin" }, result.DeletedKeys.Order());
        Assert.Equal(result.DeletedKeys.Count, blob.Deletes.Distinct().Count());
    }

    [Theory]
    [InlineData("segments", "segments/p/0001_0002.bin")]
    [InlineData("control", "control/p/0001_0002.bin")]
    [InlineData("archive/control", "archive/control/p/0001_0002.bin")]
    [InlineData("archive/segments", "archive/segments/p/0001_0002.bin")]
    public async Task Reserved_directories_in_full_key_are_never_candidates(string prefix, string key)
    {
        var blob = new Blob(); blob.Add(key); blob.Add("p/safe.bin");
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Accessor = blob, Stores = [new(new Store())], KnownProjectorNames = ["p", "control", "segments"],
            ListingPrefixes = [prefix, null], GracePeriod = TimeSpan.FromHours(1), WritersStopped = true });
        Assert.Equal(SnapshotBlobPruneOutcome.Completed, result.Outcome);
        Assert.Equal("p/safe.bin", Assert.Single(result.Candidates).Key);
        Assert.Equal("p/safe.bin", Assert.Single(result.DeletedKeys));
        Assert.Contains(key, blob.Objects.Keys);
    }

    [Fact]
    public async Task Empty_store_inventory_is_rejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Accessor = new Blob(), Stores = [], KnownProjectorNames = ["p"],
            GracePeriod = TimeSpan.FromHours(1), WritersStopped = true }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Delete_failure_preserves_deleted_keys_and_still_verifies(bool missing, bool verificationFails)
    {
        var blob = new Blob { FailDeleteAt = 2 };
        blob.Add("p/first.bin"); blob.Add("p/second.bin"); blob.Add("outside/current.bin");
        var store = new Store(); await Save(store, "outside/current.bin");
        var wrapper = new ChangingStore(store)
        {
            FailAt = verificationFails ? 3 : 0,
            BeforeList = n => { if (n == 3 && missing) blob.Objects.Remove("outside/current.bin"); return Task.CompletedTask; }
        };
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, wrapper));
        Assert.Equal(SnapshotBlobPruneOutcome.VerificationFailed, result.Outcome);
        Assert.Equal("p/first.bin", Assert.Single(result.DeletedKeys));
        Assert.Contains("p/second.bin", blob.Objects.Keys);
        Assert.Contains("Deletion failed: Delete failed", result.Reason);
        if (verificationFails) Assert.Contains("Verification did not run: Enumeration failed", result.Reason);
        else if (missing) Assert.Equal("outside/current.bin", Assert.Single(result.MissingKeys));
        else Assert.Contains("Verification completed: no referenced keys missing", result.Reason);
    }

    [Fact]
    public async Task Reference_added_before_second_scan_saves_candidate()
    {
        var store = new Store(); var blob = new Blob(); blob.Add("p/late.bin");
        var wrapper = new ChangingStore(store) { BeforeList = async n => { if (n == 2) await Save(store, "p/late.bin"); } };
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, wrapper));
        Assert.Equal(SnapshotBlobPruneOutcome.Completed, result.Outcome); Assert.Empty(result.Candidates); Assert.Empty(blob.Deletes);
    }

    [Fact]
    public async Task Dry_run_reports_candidates_without_deleting()
    {
        var blob = new Blob(); blob.Add("p/old.bin");
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Accessor = blob, Stores = [new(new Store())], KnownProjectorNames = ["p"], GracePeriod = TimeSpan.FromHours(1), WritersStopped = true, DryRun = true });
        Assert.Equal(SnapshotBlobPruneOutcome.DryRun, result.Outcome); Assert.Single(result.Candidates); Assert.Empty(blob.Deletes);
    }

    [Fact]
    public async Task Requires_stopped_writers_and_positive_grace()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Accessor = new Blob(), Stores = [], KnownProjectorNames = [], GracePeriod = TimeSpan.FromHours(1) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Accessor = new Blob(), Stores = [new(new Store())], KnownProjectorNames = [], GracePeriod = TimeSpan.Zero, WritersStopped = true }));
    }

    [Fact]
    public async Task Inventory_reports_positions_versions_keys_and_undecodable_details()
    {
        var store = new Store(); await Save(store, "p/a.bin"); await Save(store, "p/b.bin", "2");
        using var bad = new MemoryStream("{}"u8.ToArray());
        await store.UpsertFromStreamAsync(new("p", "3", "T", "bad-position", 3, false, null, null, 2, 2, "w", DateTime.UtcNow, DateTime.UtcNow, "t", null), bad, int.MaxValue);
        var entries = await SnapshotPruner.ListSnapshotsAsync(store);
        Assert.Equal(3, entries.Count);
        var good = entries.Single(e => e.ProjectorVersion == "2");
        Assert.Equal("position-100000", good.LastSortableUniqueId); Assert.Equal(123, good.EventsProcessed);
        Assert.Equal("p/b.bin", Assert.Single(good.References).OffloadKey);
        var invalid = entries.Single(e => e.ProjectorVersion == "3");
        Assert.True(invalid.Undecodable); Assert.Empty(invalid.References); Assert.Contains("IsOffloaded", invalid.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Inventory_preserves_rows_seen_by_only_one_read(bool added)
    {
        var store = new Store(); if (!added) await Save(store, "p/a.bin");
        var wrapper = new ChangingStore(store) { BeforeList = async n =>
        { if (n == 2) { if (added) await Save(store, "p/a.bin"); else await store.DeleteAsync("p", "1"); } } };
        var entry = Assert.Single(await SnapshotPruner.ListSnapshotsAsync(wrapper));
        Assert.True(entry.Undecodable); Assert.Empty(entry.References); Assert.Contains("only one", entry.Detail);
    }

    [Fact]
    public async Task Missing_reference_aborts_before_deleting_even_outside_candidate_prefix()
    {
        var store = new Store(); await Save(store, "outside/p/missing.bin"); var blob = new Blob(); blob.Add("p/old.bin");
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, store));
        Assert.Equal(SnapshotBlobPruneOutcome.Aborted, result.Outcome); Assert.Contains("outside/p/missing.bin", result.MissingKeys); Assert.Empty(blob.Deletes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verification_uses_fresh_whole_container_listing_and_provider_filter(bool dryRun)
    {
        var store = new Store(); var blob = new Blob(); blob.Add("p/old.bin"); blob.Add("outside/p/current.bin");
        await Save(store, "outside/p/current.bin", provider: null); await Save(store, "foreign/missing.bin", "2", provider: "foreign");
        var wrapper = new ChangingStore(store) { BeforeList = n => { if (n == 3) blob.Objects.Remove("outside/p/current.bin"); return Task.CompletedTask; } };
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Accessor = blob, Stores = [new(wrapper)], KnownProjectorNames = ["p"], ListingPrefixes = ["snap"], GracePeriod = TimeSpan.FromHours(1), WritersStopped = true, DryRun = dryRun });
        Assert.Equal(SnapshotBlobPruneOutcome.VerificationFailed, result.Outcome); Assert.Equal("outside/p/current.bin", Assert.Single(result.MissingKeys));
    }

    [Fact]
    public async Task Verification_enumeration_failure_is_reported()
    {
        var blob = new Blob(); blob.Add("p/old.bin");
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, new ChangingStore(new Store()) { FailAt = 3 }));
        Assert.Equal(SnapshotBlobPruneOutcome.VerificationFailed, result.Outcome); Assert.Single(result.DeletedKeys);
    }

    [Fact]
    public async Task Existing_memory_accessor_lists_conditions_and_deletes_without_changing_key_shape()
    {
        var blob = new Sekiban.Dcb.Testing.InMemoryBlobStorageSnapshotAccessor(); Assert.Null(blob.KeyPrefix);
        var key = await blob.WriteAsync(new MemoryStream([1, 2]), "p/1"); Assert.StartsWith("p_1/", key); Assert.False(key.EndsWith(".bin"));
        var listed = new List<SnapshotBlobListing>(); await foreach (var item in blob.ListAsync("p_1/")) listed.Add(item);
        var entry = Assert.Single(listed); Assert.Equal(key, entry.Key); Assert.NotEmpty(entry.ETag);
        await Assert.ThrowsAsync<InvalidOperationException>(() => blob.DeleteAsync(key, "stale"));
        Assert.True(await blob.DeleteAsync(key, entry.ETag)); Assert.False(await blob.DeleteAsync(key, null));
        await Assert.ThrowsAsync<FileNotFoundException>(() => blob.OpenReadAsync(key));
    }

    [Fact]
    public async Task Explicit_listing_prefix_matches_whole_segments_and_does_not_reinterpret_prefixed_keys()
    {
        var blob = new Blob();
        blob.Add("snap/p/a.bin"); blob.Add("snapExtra/p/a.bin"); blob.Add("snap/unknown.bin");
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Accessor = blob, Stores = [new(new Store())], KnownProjectorNames = ["p", "snap"],
            ListingPrefixes = ["snap", "snap/", null], GracePeriod = TimeSpan.FromHours(1), WritersStopped = true });
        Assert.Equal("snap/p/a.bin", Assert.Single(result.DeletedKeys));
        Assert.Single(blob.Deletes);
    }

    [Fact]
    public async Task Second_enumeration_failure_aborts_and_verification_undecodable_fails()
    {
        var blob = new Blob(); blob.Add("p/old.bin");
        var failed = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, new ChangingStore(new Store()) { FailAt = 2 }));
        Assert.Equal(SnapshotBlobPruneOutcome.Aborted, failed.Outcome); Assert.Empty(blob.Deletes);
        var store = new Store();
        var wrapper = new ChangingStore(store) { BeforeList = async n =>
        {
            if (n != 3) return;
            using var bytes = new MemoryStream("{}"u8.ToArray());
            await store.UpsertFromStreamAsync(new("p", "1", "T", "s", 1, false, null, null, 2, 2, "w",
                DateTime.UtcNow, DateTime.UtcNow, "t", null), bytes, int.MaxValue);
        } };
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(Request(blob, wrapper));
        Assert.Equal(SnapshotBlobPruneOutcome.VerificationFailed, result.Outcome); Assert.Contains("Undecodable", result.Reason);
    }

    private sealed class ServiceScope(string id) : Sekiban.Dcb.ServiceId.IServiceIdProvider
    { public string GetCurrentServiceId() => id; }

    private sealed class Blob : IBlobStorageSnapshotAccessor, IBlobStorageSnapshotMaintenance
    {
        public string ProviderName => "test";
        public string? KeyPrefix => "snap";
        public Dictionary<string, SnapshotBlobListing> Objects { get; } = new(StringComparer.Ordinal);
        public List<string> Deletes { get; } = [];
        public int FailDeleteAt { get; init; }
        public void Add(string key, DateTimeOffset? time = null) => Objects[key] = new(key, time ?? DateTimeOffset.UtcNow.AddDays(-2), Guid.NewGuid().ToString());
        public async Task<string> WriteAsync(Stream data, string projectorName, CancellationToken cancellationToken = default)
        { var hash = Convert.ToHexString(await SHA256.HashDataAsync(data, cancellationToken)).ToLowerInvariant(); var key = $"{KeyPrefix}/{projectorName}/{hash}.bin"; Add(key); return key; }
        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<SnapshotBlobListing> ListAsync(string? keyPrefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; foreach (var entry in Objects.Values.ToArray()) { cancellationToken.ThrowIfCancellationRequested(); if (keyPrefix is null || entry.Key.StartsWith(keyPrefix, StringComparison.Ordinal)) yield return entry; } }
        public Task<bool> DeleteAsync(string key, string? ifMatchETag, CancellationToken cancellationToken = default)
        { if (Deletes.Count + 1 == FailDeleteAt) throw new IOException("Delete failed"); Assert.Equal(Objects[key].ETag, ifMatchETag); Deletes.Add(key); return Task.FromResult(Objects.Remove(key)); }
    }

    private sealed class ChangingStore(Store inner) : IMultiProjectionStateStore
    {
        private int _lists;
        public Func<int, Task>? BeforeList { get; init; }
        public int FailAt { get; init; }
        public async Task<IReadOnlyList<ProjectorStateInfo>> ListAllAsync(CancellationToken cancellationToken = default)
        { var n = ++_lists; if (n == FailAt) throw new IOException("Enumeration failed"); if (BeforeList is not null) await BeforeList(n); return await inner.ListAllAsync(cancellationToken); }
        public Task<MultiProjectionStateRecord?> GetLatestForVersionAsync(string p, string v, CancellationToken ct = default) => inner.GetLatestForVersionAsync(p, v, ct);
        public Task<MultiProjectionStateRecord?> GetLatestAnyVersionAsync(string p, CancellationToken ct = default) => inner.GetLatestAnyVersionAsync(p, ct);
        public Task<bool> UpsertAsync(MultiProjectionStateRecord r, int threshold = 1_000_000, CancellationToken ct = default) => inner.UpsertAsync(r, threshold, ct);
        public Task<bool> DeleteAsync(string p, string v, CancellationToken ct = default) => inner.DeleteAsync(p, v, ct);
        public Task<int> DeleteAllAsync(string? p = null, CancellationToken ct = default) => inner.DeleteAllAsync(p, ct);
        public Task<Stream> OpenStateDataReadStreamAsync(MultiProjectionStateRecord r, CancellationToken ct = default) => inner.OpenStateDataReadStreamAsync(r, ct);
    }
}
