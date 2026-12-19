using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using VpmListingGenerator.Storages;
using Xunit;

namespace VpmListingGenerator.IntegrationTests.Infrastructure;

public sealed class S3ContainerFixture : IAsyncLifetime
{
    private const string AccessKey = "vpmtestadmin";
    private const string SecretKey = "vpmtestsecret123";

    private readonly IContainer _container = new ContainerBuilder("rustfs/rustfs:latest")
        .WithPortBinding(9000, assignRandomHostPort: true)
        .WithEnvironment("RUSTFS_ACCESS_KEY", AccessKey)
        .WithEnvironment("RUSTFS_SECRET_KEY", SecretKey)
        .WithEnvironment("RUSTFS_ADDRESS", ":9000")
        .WithEnvironment("RUSTFS_CONSOLE_ENABLE", "false")
        .WithCommand("/data")
        .WithWaitStrategy(Wait.ForUnixContainer()
            .UntilHttpRequestIsSucceeded(r => r
                .ForPort(9000)
                .ForStatusCodeMatching(code => (int)code is >= 200 and < 500)))
        .Build();

    public string Endpoint => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(9000)}";
    public string BucketName { get; } = "vpm-test-bucket";
    public AWSCredentials Credentials { get; } = new BasicAWSCredentials(AccessKey, SecretKey);

    public AmazonS3Client CreateS3Client() =>
        S3Storage.CreateClient(Endpoint, "us-east-1", forcePathStyle: true, Credentials);

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync().ConfigureAwait(false);
        using var client = CreateS3Client();

        Exception? lastError = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await client.PutBucketAsync(new PutBucketRequest { BucketName = BucketName }).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < 4)
            {
                lastError = ex;
                await Task.Delay(500).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"Failed to initialize S3 bucket '{BucketName}' on RustFS.", lastError);
    }

    public async ValueTask DisposeAsync()
    {
        await _container.DisposeAsync().ConfigureAwait(false);
    }
}
