using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sekiban.Dcb.ColdEvents;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Testing;
using Xunit;

namespace Sekiban.Dcb.BlobStorage.S3.Unit;

[Collection("LocalStack")]
public class ColdStorageTests(LocalStackFixture fixture)
{
    private async Task<S3ColdObjectStorage> CreateAsync()
    {
        var bucket = $"cold-{Guid.NewGuid():N}";
        await fixture.Client.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        return new S3ColdObjectStorage(fixture.Client, bucket);
    }

    private sealed class HotStore : InMemoryEventStore, IHotEventStore;
    public record Added(int Value) : IEventPayload;

    [Fact]
    public async Task ExportsAdvanceBothControlFiles()
    {
        var storage = await CreateAsync();
        var hot = new HotStore();
        var exporter = new ColdExporter(hot, storage, new JsonlColdSegmentFormatHandler(),
            new StorageBackedColdLeaseManager(storage), Options.Create(new ColdEventStoreOptions { Enabled = true }),
            NullLogger<ColdExporter>.Instance);
        var start = DateTime.UtcNow.AddDays(-1);
        for (var i = 0; i < 3; i++)
        {
            var position = SortableUniqueId.Generate(start.AddSeconds(i), Guid.NewGuid());
            await hot.WriteEventsAsync([new Event(new Added(i), position, nameof(Added), Guid.NewGuid(),
                new EventMetadata("c", "c", "test"), [])]);
            Assert.Equal(1, (await exporter.ExportIncrementalAsync("svc", default)).ExportedEventCount);
            Assert.Equal(position, (await ColdControlFileHelper.LoadManifestAsync(storage, "svc", default))?.LatestSafeSortableUniqueId);
            Assert.Equal(position, (await ColdControlFileHelper.LoadCheckpointAsync(storage, "svc", default))?.NextSinceSortableUniqueId);
        }
    }

    [Fact]
    public async Task LeaseRenews()
    {
        var leases = new StorageBackedColdLeaseManager(await CreateAsync());
        var lease = await leases.AcquireAsync("test", TimeSpan.FromMinutes(1), default);
        var renewed = await leases.RenewAsync(lease, TimeSpan.FromMinutes(2), default);
        Assert.True(renewed.ExpiresAt > lease.ExpiresAt);
    }

    [Fact]
    public async Task StaleETagFails()
    {
        var storage = await CreateAsync();
        await storage.PutAsync("key", [1], null, default);
        var stale = (await storage.GetAsync("key", default))!.ETag;
        await storage.PutAsync("key", [2], null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.PutAsync("key", [3], stale, default));
    }

    [Fact]
    public async Task DeleteOnlySucceedsOnce()
    {
        var storage = await CreateAsync();
        await storage.PutAsync("key", [1], null, default);
        Assert.True(await storage.DeleteAsync("key", default));
        Assert.False(await storage.DeleteAsync("key", default));
    }
}

public class ConditionalPutTests
{
    private sealed class Client(HttpStatusCode status, string? ifMatch = "\"old\"") : AmazonS3Client(new AnonymousAWSCredentials(), Amazon.RegionEndpoint.USEast1)
    {
        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken)
        {
            Assert.Equal(ifMatch, request.IfMatch);
            throw new AmazonS3Exception("conditional", ErrorType.Sender, "error", "request", status);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ConditionalFailureMapsToInvalidOperation(HttpStatusCode status)
    {
        using var client = new Client(status);
        var storage = new S3ColdObjectStorage(client, "bucket");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.PutAsync("key", [1], "\"old\"", default));
        Assert.IsType<AmazonS3Exception>(failure.InnerException);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.PreconditionFailed)]
    [InlineData(null, HttpStatusCode.Conflict)]
    [InlineData(null, HttpStatusCode.NotFound)]
    [InlineData(" ", HttpStatusCode.Conflict)]
    public async Task UnconditionalFailureKeepsTheS3Exception(string? expectedETag, HttpStatusCode status)
    {
        using var client = new Client(status, ifMatch: null);
        var storage = new S3ColdObjectStorage(client, "bucket");
        var failure = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            storage.PutAsync("key", [1], expectedETag, default));
        Assert.Equal(status, failure.StatusCode);
    }
}
