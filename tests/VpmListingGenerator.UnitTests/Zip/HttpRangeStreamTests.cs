using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using VpmListingGenerator.Providers.GitHub;
using VpmListingGenerator.UnitTests.Fakes;
using VpmListingGenerator.Zip;
using Xunit;

namespace VpmListingGenerator.UnitTests.Zip;

public sealed class HttpRangeStreamTests
{
    [Fact]
    public async Task Large20MbZip_ExtractsPackageJsonWithMinimalRangeRequests()
    {
        var pkgJson = """{"name":"com.example.huge","version":"1.0.0","displayName":"Huge Package"}""";
        var zipBytes = TestZipBuilder.BuildPackageZip(pkgJson, CompressionLevel.Optimal, dummyBinaryBytes: 20 * 1024 * 1024);

        var handler = new MockHttpMessageHandler((req, _) =>
            Task.FromResult(MockHttpMessageHandler.ServeByteRange(req, zipBytes)));
        using var client = new HttpClient(handler);

        var stream = new HttpRangeStream(client, new Uri("https://cdn.test/huge.zip"), zipBytes.Length);
        await stream.PrefetchTailAsync(TestContext.Current.CancellationToken);
        var parsed = await RemoteZipPackageReader.ExtractRootPackageJsonAsync(stream, TestContext.Current.CancellationToken);

        Assert.NotNull(parsed);
        Assert.Equal("com.example.huge", parsed["name"]!.GetValue<string>());
        Assert.Equal("1.0.0", parsed["version"]!.GetValue<string>());
        Assert.True(stream.RequestCount <= 2, $"Expected <= 2 range requests, got {stream.RequestCount}");
        Assert.True(stream.TotalBytesDownloaded < 100_000, $"Expected < 100KB downloaded, got {stream.TotalBytesDownloaded}");
    }

    [Fact]
    public async Task CentralDirectoryOver64Kb_AutoFetchesAndExtracts()
    {
        var pkgJson = """{"name":"com.example.many","version":"2.3.4"}""";
        var zipBytes = TestZipBuilder.BuildPackageZip(pkgJson, CompressionLevel.Optimal, extraEntriesCount: 1500);

        var handler = new MockHttpMessageHandler((req, _) =>
            Task.FromResult(MockHttpMessageHandler.ServeByteRange(req, zipBytes)));
        using var client = new HttpClient(handler);

        var stream = new HttpRangeStream(client, new Uri("https://cdn.test/many.zip"), zipBytes.Length);
        await stream.PrefetchTailAsync(TestContext.Current.CancellationToken);
        var parsed = await RemoteZipPackageReader.ExtractRootPackageJsonAsync(stream, TestContext.Current.CancellationToken);

        Assert.NotNull(parsed);
        Assert.Equal("com.example.many", parsed["name"]!.GetValue<string>());
        Assert.Equal("2.3.4", parsed["version"]!.GetValue<string>());
        Assert.True(stream.RequestCount >= 2, "Expected additional range fetch when CD exceeds 64KB");
        Assert.True(stream.TotalBytesDownloaded < zipBytes.Length, "Should still avoid downloading full archive");
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public async Task SupportsStoreAndDeflateCompression(CompressionLevel level)
    {
        var pkgJson = """{"name":"com.example.comp","version":"0.1.0","customField":42}""";
        var zipBytes = TestZipBuilder.BuildPackageZip(pkgJson, level, dummyBinaryBytes: 128 * 1024);

        var handler = new MockHttpMessageHandler((req, _) =>
            Task.FromResult(MockHttpMessageHandler.ServeByteRange(req, zipBytes)));
        using var client = new HttpClient(handler);

        var stream = new HttpRangeStream(client, new Uri("https://cdn.test/pkg.zip"), zipBytes.Length);
        await stream.PrefetchTailAsync(TestContext.Current.CancellationToken);
        var parsed = await RemoteZipPackageReader.ExtractRootPackageJsonAsync(stream, TestContext.Current.CancellationToken);

        Assert.NotNull(parsed);
        Assert.Equal(42, parsed["customField"]!.GetValue<int>());
    }

    [Fact]
    public async Task NonVpmZipWithoutRootPackageJson_ReturnsNull()
    {
        var zipBytes = TestZipBuilder.BuildPackageZip("""{"name":"nested","version":"1.0.0"}""", packageJsonEntryName: "Subdir/package.json");
        using var ms = new MemoryStream(zipBytes);
        var parsed = await RemoteZipPackageReader.ExtractRootPackageJsonAsync(ms, TestContext.Current.CancellationToken);
        Assert.Null(parsed);
    }

    [Fact]
    public async Task ServerReturning200InsteadOf206_ThrowsRangeNotSupported()
    {
        var zipBytes = TestZipBuilder.BuildPackageZip("""{"name":"a","version":"1.0.0"}""");
        var handler = new MockHttpMessageHandler((req, _) =>
            Task.FromResult(MockHttpMessageHandler.ServeByteRange(req, zipBytes, honorRanges: false)));
        using var client = new HttpClient(handler);

        var stream = new HttpRangeStream(client, new Uri("https://cdn.test/no-range.zip"), zipBytes.Length);
        await Assert.ThrowsAsync<RangeNotSupportedException>(() =>
            stream.PrefetchTailAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GitHub302Redirect_NeverForwardsAuthorizationHeaderToCdn()
    {
        var zipBytes = TestZipBuilder.BuildPackageZip("""{"name":"com.example.priv","version":"1.0.0"}""");
        var sawAuthOnApi = false;
        var sawAuthOnCdn = false;

        var noRedirectHandler = new MockHttpMessageHandler((req, _) =>
        {
            Assert.Equal("api.github.com", req.RequestUri!.Host);
            sawAuthOnApi = req.Headers.Authorization?.Scheme == "Bearer" &&
                           req.Headers.Authorization.Parameter == "ghs_secret";

            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/signed-asset?sig=abc");
            return Task.FromResult(redirect);
        });

        var cdnHandler = new MockHttpMessageHandler((req, _) =>
        {
            if (req.Headers.Authorization is not null)
            {
                sawAuthOnCdn = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            }
            return Task.FromResult(MockHttpMessageHandler.ServeByteRange(req, zipBytes));
        });

        using var apiClient = new HttpClient();
        using var noRedirectClient = new HttpClient(noRedirectHandler);
        using var cdnClient = new HttpClient(cdnHandler);
        var gh = new GitHubApiClient(apiClient, noRedirectClient, cdnClient);

        var presigned = await gh.ResolvePresignedDownloadUrlAsync(
            new Uri("https://api.github.com/repos/org/priv/releases/assets/123"),
            isApiEndpoint: true,
            token: "ghs_secret",
            TestContext.Current.CancellationToken);

        var rangeStream = new HttpRangeStream(gh.CdnClient, presigned, zipBytes.Length);
        await rangeStream.PrefetchTailAsync(TestContext.Current.CancellationToken);
        var parsed = await RemoteZipPackageReader.ExtractRootPackageJsonAsync(rangeStream, TestContext.Current.CancellationToken);

        Assert.True(sawAuthOnApi);
        Assert.False(sawAuthOnCdn);
        Assert.NotNull(parsed);
        Assert.Equal("com.example.priv", parsed["name"]!.GetValue<string>());
    }
}
