using VpmListingGenerator.Abstractions;
using VpmListingGenerator.State;
using VpmListingGenerator.Storages;
using VpmListingGenerator.UnitTests.Fakes;
using Xunit;

namespace VpmListingGenerator.UnitTests.Storages;

public sealed class S3StorageTests
{
    [Fact]
    public void KeyTemplateRenderer_FormatsPlaceholdersAndTruncatedSha()
    {
        var identity = new PackageIdentity("com.example.pkg", "1.2.3", "0123456789abcdef", "pkg.zip");
        var key = KeyTemplateRenderer.Render("packages/{name}/{version}/{name}-{version}-{sha256:8}.zip", identity);
        Assert.Equal("packages/com.example.pkg/1.2.3/com.example.pkg-1.2.3-01234567.zip", key);
    }

    [Fact]
    public async Task S3Storage_UploadsWithR2CompatFlags_AndSkipsWhenHeadExists()
    {
        var (client, fake) = FakeS3Proxy.Create();
        var storage = new S3Storage(
            "r2",
            "https://acct.r2.cloudflarestorage.com",
            "vpm-bucket",
            "auto",
            true,
            new Uri("https://cdn.example.com"),
            "packages/{name}/{version}/{name}-{version}-{sha256:8}.zip",
            client);

        var bytes = "fake-zip-payload"u8.ToArray();
        var artifact = new PackageArtifact
        {
            SourceId = "src",
            ArtifactKey = "k1",
            Fingerprint = "f1",
            FileName = "pkg.zip",
            Size = bytes.Length,
            KnownSha256 = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789",
            OriginAccess = OriginUrlAccess.None,
            ReadPackageJsonAsync = _ => Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null),
            OpenContentStreamAsync = _ => Task.FromResult<Stream>(new MemoryStream(bytes))
        };

        var identity = new PackageIdentity("com.example.pkg", "1.0.0", artifact.KnownSha256, "pkg.zip");
        var ctx = new PublishContext(artifact, identity, null, RequireSha256: true, new RecordingReporter());

        var first = await storage.PublishAsync(ctx, TestContext.Current.CancellationToken);
        var second = await storage.PublishAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal("https://cdn.example.com/packages/com.example.pkg/1.0.0/com.example.pkg-1.0.0-abcdef01.zip", first.Url.AbsoluteUri);
        Assert.Equal(first.Url, second.Url);
        Assert.Equal(1, fake.PutRequestCount);
        Assert.Equal(2, fake.HeadRequestCount);

        Assert.True(fake.PutRequests.TryDequeue(out var putReq));
        Assert.True(putReq.DisablePayloadSigning);
        Assert.True(putReq.DisableDefaultChecksumValidation);
    }

    [Fact]
    public async Task S3StateStore_Handles404AndRoundTripsState()
    {
        var (client, _) = FakeS3Proxy.Create();
        var store = new S3StateStore("state-bucket", "state/vpm-state.json", client, new RecordingReporter());

        var empty = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(GeneratorState.CurrentSchemaVersion, empty.SchemaVersion);
        Assert.Empty(empty.Integrity);

        empty.Integrity["com.example.a@1.0.0"] = new IntegrityEntry
        {
            Sha256 = "aaaa",
            FirstSeenAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow
        };
        await store.SaveAsync(empty, TestContext.Current.CancellationToken);

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(loaded.Integrity.ContainsKey("com.example.a@1.0.0"));
        Assert.Equal("aaaa", loaded.Integrity["com.example.a@1.0.0"].Sha256);
    }
}
