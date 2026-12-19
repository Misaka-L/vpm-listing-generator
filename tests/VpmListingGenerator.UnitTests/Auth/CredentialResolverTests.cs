using Tomlyn;
using Tomlyn.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Auth;
using VpmListingGenerator.Configuration;
using Xunit;

namespace VpmListingGenerator.UnitTests.Auth;

public sealed class CredentialResolverTests
{
    private static Dictionary<string, TomlTable> ParseAuthTables(string toml)
    {
        var root = TomlSerializer.Deserialize<TomlTable>(toml)!;
        return root.GetNamedTables("auth", "root")
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
    }

    [Fact]
    public void ReusesSingletonInstance_AndIgnoresUnusedProfileWithMissingEnv()
    {
        var tables = ParseAuthTables("""
            [auth.gh]
            type = "github-token"
            token_env = "GH_TOK"

            [auth.unused]
            type = "github-token"
            token_env = "MISSING_UNUSED_TOK"
            """);

        var env = new Dictionary<string, string?> { ["GH_TOK"] = "tok-123" };
        using var resolver = new CredentialResolver(
            [new GitHubTokenCredentialFactory(k => env.GetValueOrDefault(k))],
            tables,
            new Dictionary<string, string> { ["github"] = "gh" },
            k => env.GetValueOrDefault(k));

        var first = resolver.Resolve<IGitHubCredential>(null, "github");
        var second = resolver.Resolve<IGitHubCredential>("gh", "github");
        var anon = resolver.Resolve<IGitHubCredential>("none", "github");

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Null(anon);
    }

    [Fact]
    public void ThrowsOnMissingEnvVar_NamingTheVariable()
    {
        var tables = ParseAuthTables("""
            [auth.gh]
            type = "github-token"
            token_env = "MY_CUSTOM_GH_TOKEN"
            """);

        using var resolver = new CredentialResolver(
            [new GitHubTokenCredentialFactory(_ => null)],
            tables,
            new Dictionary<string, string>());

        var ex = Assert.Throws<ConfigException>(() => resolver.Resolve<IGitHubCredential>("gh", "github"));
        Assert.Contains("MY_CUSTOM_GH_TOKEN", ex.Message);
    }

    [Fact]
    public void ThrowsOnCapabilityMismatch_S3AuthUsedForGitHub()
    {
        var tables = ParseAuthTables("""
            [auth.r2]
            type = "s3"
            access_key_id_env = "AK"
            secret_access_key_env = "SK"
            """);

        var env = new Dictionary<string, string?> { ["AK"] = "ak", ["SK"] = "sk" };
        using var resolver = new CredentialResolver(
            [new S3CredentialFactory(k => env.GetValueOrDefault(k))],
            tables,
            new Dictionary<string, string>());

        var ex = Assert.Throws<ConfigException>(() => resolver.Resolve<IGitHubCredential>("r2", "github"));
        Assert.Contains("IGitHubCredential", ex.Message);
    }

    [Fact]
    public void ThrowsOnUnknownProfile()
    {
        using var resolver = new CredentialResolver(
            [],
            new Dictionary<string, TomlTable>(),
            new Dictionary<string, string>());

        Assert.Throws<ConfigException>(() => resolver.Resolve<IGitHubCredential>("missing", "github"));
    }

    [Fact]
    public void ThrowsOnCircularFallbackAuth()
    {
        var tables = ParseAuthTables("""
            [auth.a]
            type = "github-app"
            app_id_env = "APP_ID"
            private_key_env = "APP_KEY"
            fallback_auth = "b"

            [auth.b]
            type = "github-app"
            app_id_env = "APP_ID"
            private_key_env = "APP_KEY"
            fallback_auth = "a"
            """);

        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var pem = rsa.ExportRSAPrivateKeyPem();
        var env = new Dictionary<string, string?> { ["APP_ID"] = "1", ["APP_KEY"] = pem };

        using var http = new HttpClient();
        using var resolver = new CredentialResolver(
            [new GitHubAppCredentialFactory(http, k => env.GetValueOrDefault(k))],
            tables,
            new Dictionary<string, string>());

        var ex = Assert.Throws<ConfigException>(() => resolver.Resolve<IGitHubCredential>("a", "github"));
        Assert.Contains("Circular", ex.Message);
    }
}
