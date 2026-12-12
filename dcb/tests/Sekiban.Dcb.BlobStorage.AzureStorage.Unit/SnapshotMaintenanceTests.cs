using System.Text.Json;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Testing;
using Xunit;
using Azure;
using Azure.Storage.Blobs;
namespace Sekiban.Dcb.BlobStorage.AzureStorage.Unit;

[Collection("AzuriteCollection")]
public sealed class SnapshotMaintenanceTests(AzuriteTestFixture fixture) : IAsyncLifetime
{
    private readonly string _name = $"maintenance-{Guid.NewGuid():N}";
    private readonly string _cache = Path.Combine(Path.GetTempPath(), $"snapshot-maintenance-{Guid.NewGuid():N}");
    private AzureBlobStorageSnapshotAccessor Accessor(string? prefix = "snap///") => new(fixture.ConnectionString, _name, prefix, _cache);
    public async Task InitializeAsync() { await Task.CompletedTask; }
    public async Task DisposeAsync()
    {
        await new BlobContainerClient(fixture.ConnectionString, _name).DeleteIfExistsAsync();
        if (Directory.Exists(_cache)) Directory.Delete(_cache, true);
    }

    [Fact]
    public async Task List_prefix_and_discover_prefixed_and_legacy_keys()
    {
        var accessor = Accessor(); Assert.Equal("snap", accessor.KeyPrefix);
        var key = await accessor.WriteAsync(new MemoryStream([1]), "p/1");
        var legacy = await Accessor(null).WriteAsync(new MemoryStream([2]), "p");
        var filtered = await List(accessor, "snap/"); Assert.Equal(key, Assert.Single(filtered).Key);
        Assert.NotEmpty(filtered[0].ETag); Assert.NotEqual(default, filtered[0].LastModifiedUtc);
        var all = await List(accessor, null); Assert.Equal(2, all.Count); Assert.Contains(all, b => b.Key == legacy);
    }

    [Fact]
    public async Task Delete_reports_existence_and_removes_node_cache()
    {
        var accessor = Accessor(); var key = await accessor.WriteAsync(new MemoryStream([1]), "p");
        await using (var read = await accessor.OpenReadAsync(key)) Assert.Equal(1, read.ReadByte());
        Assert.Single(Directory.GetFiles(_cache, "*.bin", SearchOption.AllDirectories));
        var entry = Assert.Single(await List(accessor, null));
        Assert.True(await accessor.DeleteAsync(key, entry.ETag)); Assert.False(await accessor.DeleteAsync(key, null));
        Assert.Empty(Directory.GetFiles(_cache, "*.bin", SearchOption.AllDirectories));
        Assert.Empty(await List(accessor, null));
    }

    [Fact]
    public async Task Stale_etag_has_documented_provider_behavior()
    {
        var accessor = Accessor(); var key = await accessor.WriteAsync(new MemoryStream([1]), "p");
        var stale = Assert.Single(await List(accessor, null)).ETag;
        await new BlobContainerClient(fixture.ConnectionString, _name).GetBlobClient(key).UploadAsync(new MemoryStream([2]), overwrite: true);
        var failure = await Assert.ThrowsAsync<RequestFailedException>(() => accessor.DeleteAsync(key, stale));
        Assert.Equal(412, failure.Status); Assert.Single(await List(accessor, null));
    }

    [Fact]
    public async Task Prune_keeps_real_envelope_reference_and_deletes_orphan_from_both_layouts()
    {
        var accessor = Accessor(); var store = new InMemoryMultiProjectionStateStore();
        var current = await accessor.WriteAsync(new MemoryStream([1]), "p/2");
        var old = await accessor.WriteAsync(new MemoryStream([2]), "p/2");
        var legacy = await Accessor(null).WriteAsync(new MemoryStream([3]), "p");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SerializableMultiProjectionStateEnvelope(true, null,
            new SerializableMultiProjectionStateOffloaded(current, accessor.ProviderName, "T", "p", "2", "s", Guid.Empty, 1, true, true, 1)));
        await store.UpsertFromStreamAsync(new("p", "2", "T", "s", 1, false, null, null, bytes.Length, bytes.Length, "w", DateTime.UtcNow, DateTime.UtcNow, "t", null), new MemoryStream(bytes), int.MaxValue);
        // Wait past the emulator's timestamps so host/emulator clock skew cannot keep orphans young.
        var latestModified = (await List(accessor, null)).Max(blob => blob.LastModifiedUtc);
        var wait = latestModified.AddSeconds(1) - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        var result = await SnapshotPruner.DeleteUnreferencedBlobsAsync(new()
        { Stores = [new(store)], Accessor = accessor, KnownProjectorNames = ["p"], GracePeriod = TimeSpan.FromTicks(1), WritersStopped = true });
        Assert.Equal(SnapshotBlobPruneOutcome.Completed, result.Outcome);
        Assert.Equal(new[] { old, legacy }.Order(), result.DeletedKeys.Order());
        Assert.Equal(current, Assert.Single(await List(accessor, null)).Key);
    }

    private static async Task<List<SnapshotBlobListing>> List(IBlobStorageSnapshotMaintenance accessor, string? prefix)
    { var entries = new List<SnapshotBlobListing>(); await foreach (var entry in accessor.ListAsync(prefix)) entries.Add(entry); return entries; }
}
