using System.Text.Json.Nodes;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;
using VpmListingGenerator.UnitTests.Fakes;
using Xunit;

namespace VpmListingGenerator.UnitTests.Pipeline;

public sealed class ListingBuildPipelineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"vpm-pipeline-tests-{Guid.NewGuid():N}");

    public ListingBuildPipelineTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static ListingMetadata DefaultListing =>
        new("com.test.listing", "Test Listing", "Test", "https://example.com/index.json");

    private static BuildSettings DefaultBuild(HashMismatchPolicy policy = HashMismatchPolicy.Warn) =>
        new("s1", true, policy, true, 2, new Dictionary<string, string>());

    private static PackageArtifact MakeArtifact(
        string sourceId,
        string key,
        string fingerprint,
        string? sha256,
        JsonObject? pkgJson,
        Action? onRead = null) => new()
        {
            SourceId = sourceId,
            ArtifactKey = key,
            Fingerprint = fingerprint,
            FileName = $"{key}.zip",
            Size = 100,
            KnownSha256 = sha256,
            OriginUrl = new Uri($"https://origin.test/{key}.zip"),
            OriginAccess = OriginUrlAccess.Public,
            ReadPackageJsonAsync = _ =>
            {
                onRead?.Invoke();
                return Task.FromResult(pkgJson);
            },
            OpenContentStreamAsync = _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3]))
        };

    [Fact]
    public async Task WarmCache_SkipsReadPackageJson_AndHonorsNegativeCache()
    {
        var readValidCount = 0;
        var readInvalidCount = 0;
        var stateStore = new InMemoryStateStore();
        var storage = new FakeStorageProvider { StorageId = "s1" };
        var provider = new FakePackageProvider
        {
            SourceId = "src1",
            StorageName = "s1",
            Artifacts =
            [
                MakeArtifact("src1", "good", "fp-1", "1111", TestZipBuilder.MakePackageJson("com.test.a", "1.0.0"), () => readValidCount++),
                MakeArtifact("src1", "docs", "fp-d1", "2222", null, () => readInvalidCount++)
            ]
        };

        var outPath = Path.Combine(_tempDir, "index.json");
        var pipeline = new ListingBuildPipeline(DefaultListing, DefaultBuild(), [provider], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, stateStore, new RecordingReporter());

        var r1 = await pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);
        var r2 = await pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        Assert.Equal(1, readValidCount);
        Assert.Equal(1, readInvalidCount);
        Assert.Equal(0, r1.CacheHits);
        Assert.Equal(2, r2.CacheHits);
        Assert.Equal(1, r2.IgnoredArtifacts);
        Assert.Equal(1, storage.PublishCallCount);
        Assert.Equal(1, r2.PublicationCacheHits);
    }

    [Fact]
    public async Task MarkAndSweepGC_RemovesDeletedSourcesAndArtifacts_ButRetainsIntegrityLedger()
    {
        var stateStore = new InMemoryStateStore();
        var storage = new FakeStorageProvider { StorageId = "s1" };
        var provider = new FakePackageProvider
        {
            SourceId = "src1",
            StorageName = "s1",
            Artifacts = [MakeArtifact("src1", "a1", "fp-1", "aaaa", TestZipBuilder.MakePackageJson("com.test.a", "1.0.0"))]
        };

        var outPath = Path.Combine(_tempDir, "index.json");
        var p1 = new ListingBuildPipeline(DefaultListing, DefaultBuild(), [provider], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, stateStore, new RecordingReporter());
        await p1.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        // Delete release and run again.
        provider.Artifacts = [];
        await p1.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        Assert.Empty(stateStore.Stored!.Sources["src1"].Artifacts);
        Assert.Empty(stateStore.Stored.Publications);
        Assert.True(stateStore.Stored.Integrity.ContainsKey("com.test.a@1.0.0"));

        // Re-upload SAME version with a new asset id and tampered hash -> MUST be caught!
        provider.Artifacts = [MakeArtifact("src1", "a2-new-id", "fp-2", "bbbb", TestZipBuilder.MakePackageJson("com.test.a", "1.0.0"))];
        var strictPipeline = new ListingBuildPipeline(DefaultListing, DefaultBuild(HashMismatchPolicy.Error), [provider], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, stateStore, new RecordingReporter());

        var ex = await Assert.ThrowsAsync<ConfigException>(() =>
            strictPipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken));
        Assert.Contains("Integrity check failed", ex.Message);
    }

    [Fact]
    public async Task DuplicatePackageVersion_FailsBeforeAnyPublishing()
    {
        var storage = new FakeStorageProvider { StorageId = "s1" };
        var pA = new FakePackageProvider
        {
            SourceId = "srcA",
            StorageName = "s1",
            Artifacts = [MakeArtifact("srcA", "a1", "fp-1", "aaaa", TestZipBuilder.MakePackageJson("com.test.dup", "1.0.0"))]
        };
        var pB = new FakePackageProvider
        {
            SourceId = "srcB",
            StorageName = "s1",
            Artifacts = [MakeArtifact("srcB", "b1", "fp-2", "bbbb", TestZipBuilder.MakePackageJson("com.test.dup", "1.0.0"))]
        };

        var outPath = Path.Combine(_tempDir, "index.json");
        var pipeline = new ListingBuildPipeline(DefaultListing, DefaultBuild(), [pA, pB], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, new InMemoryStateStore(), new RecordingReporter());

        var ex = await Assert.ThrowsAsync<ConfigException>(() =>
            pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken));
        Assert.Contains("Duplicate package version", ex.Message);
        Assert.Equal(0, storage.PublishCallCount);
    }

    [Fact]
    public async Task HashMismatchError_AbortsBeforePublishAndPreservesIndex_AndAllowHashChangeUnlocksSingleVersion()
    {
        var stateStore = new InMemoryStateStore();
        var storage = new FakeStorageProvider { StorageId = "s1" };
        var reporter = new RecordingReporter();
        var provider = new FakePackageProvider
        {
            SourceId = "src1",
            StorageName = "s1",
            Artifacts =
            [
                MakeArtifact("src1", "a", "fp-1", "aaaa", TestZipBuilder.MakePackageJson("com.test.a", "1.0.0")),
                MakeArtifact("src1", "b", "fp-1", "bbbb", TestZipBuilder.MakePackageJson("com.test.b", "1.0.0"))
            ]
        };

        var outPath = Path.Combine(_tempDir, "index.json");
        var pipeline = new ListingBuildPipeline(DefaultListing, DefaultBuild(HashMismatchPolicy.Error), [provider], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, stateStore, reporter);
        await pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        var originalIndex = await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken);
        var publishesBefore = storage.PublishCallCount;

        // Tamper both a and b.
        provider.Artifacts =
        [
            MakeArtifact("src1", "a", "fp-2", "aaaa_tampered", TestZipBuilder.MakePackageJson("com.test.a", "1.0.0")),
            MakeArtifact("src1", "b", "fp-2", "bbbb_tampered", TestZipBuilder.MakePackageJson("com.test.b", "1.0.0"))
        ];

        // Allow only com.test.a@1.0.0 -> com.test.b@1.0.0 must still block!
        await Assert.ThrowsAsync<ConfigException>(() =>
            pipeline.RunAsync(new BuildOptions(outPath, AllowedHashChanges: new HashSet<string> { "com.test.a@1.0.0" }), TestContext.Current.CancellationToken));

        Assert.Equal(publishesBefore, storage.PublishCallCount);
        Assert.Equal(originalIndex, await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken));

        // Now allow both -> succeeds and updates index.json.
        await pipeline.RunAsync(new BuildOptions(outPath, AllowedHashChanges: new HashSet<string> { "com.test.a@1.0.0", "com.test.b@1.0.0" }), TestContext.Current.CancellationToken);
        var updatedIndex = await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken);
        Assert.Contains("aaaa_tampered", updatedIndex);
    }

    [Fact]
    public async Task BaselineIndex_DetectsTamperingWhenStateCacheLost()
    {
        var baselinePath = Path.Combine(_tempDir, "prev-index.json");
        await File.WriteAllTextAsync(baselinePath, """
            {
              "name": "Prev",
              "packages": {
                "com.test.base": {
                  "versions": {
                    "1.0.0": { "name": "com.test.base", "version": "1.0.0", "zipSHA256": "deadbeef" }
                  }
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var storage = new FakeStorageProvider { StorageId = "s1" };
        var provider = new FakePackageProvider
        {
            SourceId = "src1",
            StorageName = "s1",
            Artifacts = [MakeArtifact("src1", "k", "fp-1", "cafebabe", TestZipBuilder.MakePackageJson("com.test.base", "1.0.0"))]
        };

        var pipeline = new ListingBuildPipeline(DefaultListing, DefaultBuild(HashMismatchPolicy.Error), [provider], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, new InMemoryStateStore(), new RecordingReporter());
        await Assert.ThrowsAsync<ConfigException>(() =>
            pipeline.RunAsync(new BuildOptions(Path.Combine(_tempDir, "out.json"), BaselineIndexPathOrUrl: baselinePath), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HashMismatchPolicy.Warn, true)]
    [InlineData(HashMismatchPolicy.Ignore, false)]
    public async Task HashMismatch_WarnAndIgnorePolicies_ContinueAndUpdateIndex(HashMismatchPolicy policy, bool expectWarning)
    {
        var stateStore = new InMemoryStateStore();
        var storage = new FakeStorageProvider { StorageId = "s1" };
        var reporter = new RecordingReporter();
        var provider = new FakePackageProvider
        {
            SourceId = "src1",
            StorageName = "s1",
            Artifacts = [MakeArtifact("src1", "a", "fp-1", "1111", TestZipBuilder.MakePackageJson("com.test.p", "1.0.0"))]
        };

        var outPath = Path.Combine(_tempDir, $"index-{policy}.json");
        var pipeline = new ListingBuildPipeline(DefaultListing, DefaultBuild(policy), [provider], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, stateStore, reporter);
        await pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        provider.Artifacts = [MakeArtifact("src1", "a", "fp-2", "2222", TestZipBuilder.MakePackageJson("com.test.p", "1.0.0"))];
        await pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        Assert.Contains("2222", await File.ReadAllTextAsync(outPath, TestContext.Current.CancellationToken));
        Assert.Equal(expectWarning, !reporter.Warnings.IsEmpty);
    }

    [Fact]
    public async Task ConfigHashChange_InvalidatesProviderStateAndArtifactCache()
    {
        var stateStore = new InMemoryStateStore();
        var storage = new FakeStorageProvider { StorageId = "s1" };
        var readCount = 0;
        var provider = new FakePackageProvider
        {
            SourceId = "src1",
            StorageName = "s1",
            ConfigHash = "hash-v1",
            OnDiscover = accessor => accessor.Set(new TestProviderState("cached-token")),
            Artifacts = [MakeArtifact("src1", "a", "fp-1", "1111", TestZipBuilder.MakePackageJson("com.test.c", "1.0.0"), () => readCount++)]
        };

        var outPath = Path.Combine(_tempDir, "cfg-index.json");
        var pipeline = new ListingBuildPipeline(DefaultListing, DefaultBuild(), [provider], new Dictionary<string, IStorageProvider> { ["s1"] = storage }, stateStore, new RecordingReporter());
        await pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        TestProviderState? seenOnV2 = new("sentinel");
        provider.ConfigHash = "hash-v2";
        provider.OnDiscover = accessor => seenOnV2 = accessor.Get<TestProviderState>();

        await pipeline.RunAsync(new BuildOptions(outPath), TestContext.Current.CancellationToken);

        Assert.Null(seenOnV2);
        Assert.Equal(2, readCount);
    }

    [Fact]
    public async Task CorruptAndMismatchedSchemaStateFile_GracefullyRebuilds()
    {
        var statePath = Path.Combine(_tempDir, "state.json");
        var reporter = new RecordingReporter();
        var fileStore = new VpmListingGenerator.State.FileStateStore(statePath, reporter);

        await File.WriteAllTextAsync(statePath, "{not valid json", TestContext.Current.CancellationToken);
        var fromCorrupt = await fileStore.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(GeneratorState.CurrentSchemaVersion, fromCorrupt.SchemaVersion);
        Assert.NotEmpty(reporter.Warnings);

        await File.WriteAllTextAsync(statePath, """{"schemaVersion": 999}""", TestContext.Current.CancellationToken);
        var fromFuture = await fileStore.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(GeneratorState.CurrentSchemaVersion, fromFuture.SchemaVersion);
    }

    private sealed record TestProviderState(string Value);
}
