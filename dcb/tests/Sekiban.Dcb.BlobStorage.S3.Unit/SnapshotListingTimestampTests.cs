using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Xunit;

namespace Sekiban.Dcb.BlobStorage.S3.Unit;

public sealed class SnapshotListingTimestampTests
{
    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public async Task Listing_normalizes_sdk_timestamp_to_utc(DateTimeKind kind)
    {
        var timestamp = new DateTime(2026, 1, 2, 3, 4, 5, kind);
        using var client = new ListingClient(timestamp);
        var accessor = new S3BlobStorageSnapshotAccessor(client, "test-bucket");
        var entries = new List<Sekiban.Dcb.Snapshots.SnapshotBlobListing>();
        await foreach (var entry in accessor.ListAsync(null)) entries.Add(entry);
        var modified = Assert.Single(entries).LastModifiedUtc;
        var expected = kind == DateTimeKind.Local
            ? timestamp.ToUniversalTime()
            : DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
        Assert.Equal(new DateTimeOffset(expected), modified);
        Assert.Equal(TimeSpan.Zero, modified.Offset);
    }

    private sealed class ListingClient(DateTime timestamp)
        : AmazonS3Client(new AnonymousAWSCredentials(), new AmazonS3Config { RegionEndpoint = Amazon.RegionEndpoint.USEast1 })
    {
        public override Task<ListObjectsV2Response> ListObjectsV2Async(
            ListObjectsV2Request request, CancellationToken cancellationToken = default) => Task.FromResult(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "p/test.bin", LastModified = timestamp, ETag = "etag" }],
                IsTruncated = false
            });
    }
}
