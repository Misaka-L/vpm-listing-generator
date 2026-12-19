using System.Net;
using System.Security.Cryptography;
using System.Text;
using VpmListingGenerator.Auth;
using VpmListingGenerator.UnitTests.Fakes;
using Xunit;

namespace VpmListingGenerator.UnitTests.Auth;

public sealed class GitHubAppCredentialTests
{
    [Fact]
    public async Task ConcurrentRequestsAcross10Repos_MintOnlyOneInstallationToken()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportRSAPrivateKeyPem();

        var installationLookups = 0;
        var tokenMints = 0;
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);

        var handler = new MockHttpMessageHandler(async (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/installation", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref installationLookups);
                // Verify JWT structure (header.payload.signature).
                var jwt = req.Headers.Authorization!.Parameter!;
                Assert.Equal(3, jwt.Split('.').Length);
                await Task.Delay(10);
                return JsonOk("""{"id":777}""");
            }

            if (path == "/app/installations/777/access_tokens")
            {
                Interlocked.Increment(ref tokenMints);
                await Task.Delay(25);
                return JsonOk($$"""{"token":"ghs_shared_token","expires_at":"{{expiresAt:O}}"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var cred = new GitHubAppCredential("org-a", "12345", pem, http);

        var tasks = Enumerable.Range(0, 10)
            .Select(i => cred.GetAccessTokenAsync("org-a", $"repo-{i}", TestContext.Current.CancellationToken).AsTask());
        var tokens = await Task.WhenAll(tasks);

        Assert.All(tokens, t => Assert.Equal("ghs_shared_token", t));
        Assert.Equal(10, installationLookups);
        Assert.Equal(1, tokenMints);
    }

    [Fact]
    public async Task Installation404_DelegatesToFallbackAuth()
    {
        using var rsa = RSA.Create(2048);
        var pemFile = Path.Combine(Path.GetTempPath(), $"vpm-test-key-{Guid.NewGuid():N}.pem");
        await File.WriteAllTextAsync(pemFile, rsa.ExportRSAPrivateKeyPem(), TestContext.Current.CancellationToken);

        try
        {
            var handler = new MockHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));

            using var http = new HttpClient(handler);
            var fallback = new GitHubTokenCredential("public", "ghp_fallback");
            var pem = await File.ReadAllTextAsync(pemFile, TestContext.Current.CancellationToken);
            using var cred = new GitHubAppCredential("org-a", "12345", pem, http, fallbackAuth: fallback);

            var token = await cred.GetAccessTokenAsync("third-party", "public-repo", TestContext.Current.CancellationToken);
            Assert.Equal("ghp_fallback", token);
        }
        finally
        {
            if (File.Exists(pemFile))
                File.Delete(pemFile);
        }
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
