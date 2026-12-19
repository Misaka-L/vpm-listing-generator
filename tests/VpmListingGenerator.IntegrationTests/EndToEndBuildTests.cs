using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Cli;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.IntegrationTests.Infrastructure;
using VpmListingGenerator.Pipeline;
using Xunit;

namespace VpmListingGenerator.IntegrationTests;

public sealed class EndToEndBuildTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"vpm-e2e-{Guid.NewGuid():N}");

    public EndToEndBuildTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task FullLifecycle_ColdRangeExtract_Warm304_TamperAbort_AndAllowHashChange()
    {
        await using var server = new MockGitHubServer();
        var ct = TestContext.Current.CancellationToken;

        var hugeZip = BuildZip("""{"name":"com.example.big","version":"1.0.0","displayName":"Big Pkg","custom":true}""", 2 * 1024 * 1024);
        var hugeSha = Convert.ToHexStringLower(SHA256.HashData(hugeZip));

        server.AssetBytes[101] = hugeZip;
        server.AssetBytes[102] = BuildZip("""{"name":"com.example.pre","version":"1.1.0-beta.1"}""", 4096);
        server.Releases =
        [
            new(1, "1.0.0", Draft: false, Prerelease: false, [new(101, "com.example.big-1.0.0.zip", DateTimeOffset.UtcNow)]),
            new(2, "1.1.0-beta.1", Draft: false, Prerelease: true, [new(102, "com.example.pre-1.1.0-beta.1.zip", DateTimeOffset.UtcNow)])
        ];

        var localDir = Path.Combine(_tempDir, "local-pkgs");
        Directory.CreateDirectory(localDir);
        await File.WriteAllBytesAsync(
            Path.Combine(localDir, "com.example.local-0.2.0.zip"),
            BuildZip("""{"name":"com.example.local","version":"0.2.0"}""", 2048),
            ct);

        var outDir = Path.Combine(_tempDir, "dist");
        var indexPath = Path.Combine(outDir, "index.json");
        var statePath = Path.Combine(_tempDir, "state.json");

        var toml = $$"""
            [listing]
            id = "com.example.e2e"
            name = "E2E Repo"
            author = "Tester"
            url = "https://vpm.example.com/index.json"

            [build]
            default_storage = "pages"
            include_prereleases = false
            on_hash_mismatch = "error"
            max_concurrency = 2

            [build.default_auth]
            github = "gh_priv"

            [state]
            type = "file"
            path = "{{statePath.Replace("\\", "\\\\")}}"

            [auth.gh_priv]
            type = "github-token"
            token_env = "TEST_GH_TOKEN"

            [storages.pages]
            type = "filesystem"
            output_dir = "{{Path.Combine(outDir, "packages").Replace("\\", "\\\\")}}"
            public_base_url = "https://vpm.example.com/packages"
            key_template = "{name}/{version}/{name}-{version}-{sha256:8}.zip"

            [[sources]]
            type = "github"
            repo = "org/pkg"
            api_base_url = "{{server.BaseUrl}}"

            [[sources]]
            type = "local"
            path = "{{localDir.Replace("\\", "\\\\")}}"
            """;

        var config = ConfigLoader.LoadFromString(toml, _tempDir);
        var env = new Dictionary<string, string?> { ["TEST_GH_TOKEN"] = server.ExpectedToken };
        var reporter = new NullReporter();

        // Run 1: Cold start (real HTTP Range + 302 auth strip + filesystem mirror).
        // Use a dedicated inspection check first by running with passthrough+allowAuth to confirm Range savings,
        // and full filesystem build right after.
        using (var runtime = new RuntimeBuilder())
        {
            var pipeline = runtime.CreatePipeline(config, reporter, getEnv: k => env.GetValueOrDefault(k));
            var r1 = await pipeline.RunAsync(new BuildOptions(indexPath), ct);

            Assert.Equal(2, r1.PackageCount); // big (stable) + local (prerelease excluded)
            Assert.Equal(0, server.CdnAuthHeaderViolations);
            Assert.True(server.CdnRequests >= 1);
            Assert.True(File.Exists(indexPath));
            Assert.True(File.Exists(statePath));

            var index1 = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, ct))!.AsObject();
            Assert.Equal(hugeSha, index1["packages"]!["com.example.big"]!["versions"]!["1.0.0"]!["zipSHA256"]!.GetValue<string>());
            Assert.True(index1["packages"]!["com.example.big"]!["versions"]!["1.0.0"]!["custom"]!.GetValue<bool>());
            Assert.Null(index1["packages"]!["com.example.pre"]);
        }

        // Run 2: Warm run -> hits real HTTP 304 Not Modified, zero CDN requests!
        server.ResetCounters();
        using (var runtime = new RuntimeBuilder())
        {
            var pipeline = runtime.CreatePipeline(config, reporter, getEnv: k => env.GetValueOrDefault(k));
            var r2 = await pipeline.RunAsync(new BuildOptions(indexPath), ct);

            Assert.Equal(1, server.ApiNotModifiedResponses);
            Assert.Equal(0, server.CdnRequests);
            Assert.Equal(2, r2.CacheHits);
            Assert.Equal(2, r2.PublicationCacheHits);
        }

        // Run 3: Tamper asset for same name@version -> error policy aborts and leaves index.json intact.
        var indexBeforeTamper = await File.ReadAllTextAsync(indexPath, ct);
        var tamperedZip = BuildZip("""{"name":"com.example.big","version":"1.0.0","displayName":"Big Pkg","custom":true}""", 2 * 1024 * 1024, seed: 99);
        var tamperedSha = Convert.ToHexStringLower(SHA256.HashData(tamperedZip));
        Assert.NotEqual(hugeSha, tamperedSha);

        server.AssetBytes[101] = tamperedZip;
        server.CurrentETag = "\"etag-v2\"";
        server.Releases =
        [
            new(1, "1.0.0", Draft: false, Prerelease: false, [new(101, "com.example.big-1.0.0.zip", DateTimeOffset.UtcNow.AddMinutes(5))])
        ];

        using (var runtime = new RuntimeBuilder())
        {
            var pipeline = runtime.CreatePipeline(config, reporter, getEnv: k => env.GetValueOrDefault(k));
            await Assert.ThrowsAsync<ConfigException>(() => pipeline.RunAsync(new BuildOptions(indexPath), ct));
            Assert.Equal(indexBeforeTamper, await File.ReadAllTextAsync(indexPath, ct));
            Assert.Equal(0, server.CdnAuthHeaderViolations);
        }

        // Run 4: Approve the exact package version -> succeeds and updates index.json.
        using (var runtime = new RuntimeBuilder())
        {
            var pipeline = runtime.CreatePipeline(config, reporter, getEnv: k => env.GetValueOrDefault(k));
            await pipeline.RunAsync(new BuildOptions(indexPath, AllowedHashChanges: new HashSet<string> { "com.example.big@1.0.0" }), ct);
            var indexAfter = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, ct))!.AsObject();
            Assert.Equal(tamperedSha, indexAfter["packages"]!["com.example.big"]!["versions"]!["1.0.0"]!["zipSHA256"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task RangeOnlyPassthrough_DownloadsLessThan100KbFrom2MbRelease()
    {
        await using var server = new MockGitHubServer { IsPrivateRepo = false };
        var ct = TestContext.Current.CancellationToken;

        server.AssetBytes[201] = BuildZip("""{"name":"com.example.pub","version":"3.0.0"}""", 2 * 1024 * 1024);
        server.Releases =
        [
            new(10, "3.0.0", Draft: false, Prerelease: false, [new(201, "com.example.pub-3.0.0.zip", DateTimeOffset.UtcNow)])
        ];

        var toml = $$"""
            [listing]
            id = "com.example.pub"
            name = "Public Repo"
            author = "Tester"
            url = "https://vpm.example.com/index.json"

            [state]
            type = "none"

            [[sources]]
            type = "github"
            repo = "org/pkg"
            auth = "none"
            api_base_url = "{{server.BaseUrl}}"
            """;

        var indexPath = Path.Combine(_tempDir, "pub-index.json");
        var config = ConfigLoader.LoadFromString(toml, _tempDir);
        using var runtime = new RuntimeBuilder();
        var pipeline = runtime.CreatePipeline(config, new NullReporter(), getEnv: _ => null);
        await pipeline.RunAsync(new BuildOptions(indexPath), ct);

        Assert.Equal(0, server.CdnAuthHeaderViolations);
        Assert.True(server.CdnBytesServed < 100_000, $"Expected < 100KB served over CDN, got {server.CdnBytesServed}");
    }

    private static byte[] BuildZip(string packageJson, int dummyBytes, int seed = 42)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var rng = new Random(seed);
            var payload = new byte[dummyBytes];
            rng.NextBytes(payload);
            using (var bin = archive.CreateEntry("Runtime/data.bin", CompressionLevel.NoCompression).Open())
                bin.Write(payload);

            using (var pkg = archive.CreateEntry("package.json", CompressionLevel.Optimal).Open())
                pkg.Write(Encoding.UTF8.GetBytes(packageJson));
        }
        return ms.ToArray();
    }

    private sealed class NullReporter : IReporter
    {
        public void Info(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
    }
}
