using Microsoft.Extensions.Configuration;
using Sekiban.Dcb.DynamoDB;
using Sekiban.Dcb.Sqlite;
using Xunit;

namespace Sekiban.Dcb.Tests;

public sealed class DynamoDbEndpointTests
{
    [Theory]
    [InlineData("us-east-1")]
    [InlineData(null)]
    public void CustomEndpoint_UsesOnlyConfiguredAuthenticationRegion(string? region)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        if (region != null) configuration["AWS:Region"] = region;
        var options = new DynamoDbEventStoreOptions { ServiceUrl = new Uri("http://localhost:4566") };

        var config = SekibanDcbDynamoDbExtensions.CreateEndpointConfig(configuration, options);

        Assert.NotNull(config);
        Assert.Equal(options.ServiceUrl.ToString(), config.ServiceURL);
        Assert.Equal(region, config.AuthenticationRegion);
    }

    [Fact]
    public void DefaultEndpoint_LeavesClientCreationToAwsOptions()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        configuration["AWS:Region"] = "us-east-1";
        Assert.Null(SekibanDcbDynamoDbExtensions.CreateEndpointConfig(configuration, new DynamoDbEventStoreOptions()));
    }
}

public sealed class SqliteStatusProvisioningTests
{
    [Fact]
    public async Task File_ProvisionsOncePerInstanceIncludingConstruction()
    {
        var path = Path.GetTempFileName();
        try
        {
            var store = new SqliteMultiProjectionStateStore(path);
            Assert.Equal(1, store.StatusProvisionCount);
            await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => store.ListAsync())));
            Assert.Equal(1, store.StatusProvisionCount);
            Assert.Equal(1, new SqliteMultiProjectionStateStore(path).StatusProvisionCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(":memory:")]
    [InlineData("status;Mode = Memory;Pooling=False")]
    [InlineData("file:status?mode=memory&cache=shared")]
    [InlineData("")]
    public async Task TransientDatabase_ProvisionsOnEveryCall(string path)
    {
        var store = new SqliteMultiProjectionStateStore(path);
        Assert.Empty(await store.ListAsync());
        Assert.Empty(await store.ListAsync());
        Assert.Equal(3, store.StatusProvisionCount);
    }
}
