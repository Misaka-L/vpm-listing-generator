using System.Security.Cryptography;
using Amazon.S3.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.IntegrationTests.Infrastructure;
using VpmListingGenerator.State;
using VpmListingGenerator.Storages;
using Xunit;

namespace VpmListingGenerator.IntegrationTests;

[Trait("Category", "Docker")]
public sealed class S3IntegrationTests : IClassFixture<S3ContainerFixture>
{
    private readonly S3ContainerFixture _s3;

    public S3IntegrationTests(S3ContainerFixture s3)
    {
        _s3 = s3;
    }

    [Fact]
    public async Task RustFs_UploadAndDownloadRoundTrip_HeadDeduplication_AndS3StateStore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _s3.CreateS3Client();
        var reporter = new TestReporter();

        var storage = new S3Storage(
            "rustfs",
            _s3.Endpoint,
            _s3.BucketName,
            "us-east-1",
            true,
            new Uri("https://cdn.example.com"),
            "packages/{name}/{version}/{name}-{version}-{sha256:8}.zip",
            client);

        var bytes = "hello-rustfs-vpm-zip-payload"u8.ToArray();
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var shortSha = expectedSha[..8];
        var uploadCalls = 0;

        var artifact = new PackageArtifact
        {
            SourceId = "src",
            ArtifactKey = "k",
            Fingerprint = "f",
            FileName = "pkg.zip",
            Size = bytes.Length,
            KnownSha256 = expectedSha,
            OriginAccess = OriginUrlAccess.None,
            ReadPackageJsonAsync = _ => Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null),
            OpenContentStreamAsync = _ =>
            {
                Interlocked.Increment(ref uploadCalls);
                return Task.FromResult<Stream>(new MemoryStream(bytes));
            }
        };

        var ctx = new PublishContext(
            artifact,
            new PackageIdentity("com.example.s3", "1.0.0", expectedSha, "pkg.zip"),
            null,
            RequireSha256: true,
            reporter);

        // First publish uploads the object.
        var published = await storage.PublishAsync(ctx, ct);
        var expectedUrl = $"https://cdn.example.com/packages/com.example.s3/1.0.0/com.example.s3-1.0.0-{shortSha}.zip";
        Assert.Equal(expectedUrl, published.Url.AbsoluteUri);
        Assert.Equal(1, uploadCalls);

        // Verify uploaded bytes can be downloaded back intact.
        var objectKey = $"packages/com.example.s3/1.0.0/com.example.s3-1.0.0-{shortSha}.zip";
        using (var getResp = await client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = _s3.BucketName,
            Key = objectKey
        }, ct))
        {
            using var ms = new MemoryStream();
            await getResp.ResponseStream.CopyToAsync(ms, ct);
            Assert.Equal(bytes, ms.ToArray());
        }

        // Second publish hits HeadObject and skips re-uploading.
        var publishedAgain = await storage.PublishAsync(ctx, ct);
        Assert.Equal(expectedUrl, publishedAgain.Url.AbsoluteUri);
        Assert.Equal(1, uploadCalls);

        // S3StateStore: missing key -> empty state -> save -> reload round-trip.
        using var stateStore = S3StateStore.Create(
            _s3.Endpoint,
            _s3.BucketName,
            "us-east-1",
            forcePathStyle: true,
            "state/vpm-state.json",
            _s3.Credentials,
            reporter);
        var emptyState = await stateStore.LoadAsync(ct);
        Assert.Equal(GeneratorState.CurrentSchemaVersion, emptyState.SchemaVersion);
        Assert.Empty(emptyState.Integrity);

        emptyState.Integrity["com.example.s3@1.0.0"] = new IntegrityEntry
        {
            Sha256 = expectedSha,
            FirstSeenAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow
        };
        await stateStore.SaveAsync(emptyState, ct);

        var reloaded = await stateStore.LoadAsync(ct);
        Assert.Equal(expectedSha, reloaded.Integrity["com.example.s3@1.0.0"].Sha256);
    }

    private sealed class TestReporter : IReporter
    {
        public void Info(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
    }
}
