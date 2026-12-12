using Amazon.Runtime;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Sekiban.Dcb.BlobStorage.S3.Unit;

public sealed class LocalStackFixture : IAsyncLifetime
{
    private readonly IContainer _container = new ContainerBuilder("localstack/localstack:4.9")
        .WithEnvironment("SERVICES", "s3")
        .WithPortBinding(4566, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(4566).ForPath("/_localstack/health")))
        .Build();
    public AmazonS3Client Client { get; private set; } = null!;
    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Client = new AmazonS3Client(new BasicAWSCredentials("snapshot-test", "snapshot-test-secret"),
            new AmazonS3Config { ServiceURL = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(4566)}", ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
    }
    public async Task DisposeAsync() { Client?.Dispose(); await _container.DisposeAsync(); }
}

[CollectionDefinition("LocalStack")]
public sealed class LocalStackCollection : ICollectionFixture<LocalStackFixture>;
