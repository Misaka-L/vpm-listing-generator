using System.Net.Http.Headers;
using Tomlyn.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;

namespace VpmListingGenerator.Auth;

/// <summary>Static GitHub token credential (PAT or pre-minted installation token).</summary>
public sealed class GitHubTokenCredential : IGitHubCredential, IHttpRequestAuthenticator
{
    private readonly string _token;

    public GitHubTokenCredential(string name, string token)
    {
        Name = name;
        _token = token;
    }

    public string Name { get; }
    public string Type => "github-token";

    public ValueTask<string?> GetAccessTokenAsync(string owner, string repo, CancellationToken ct) =>
        ValueTask.FromResult<string?>(_token);

    public ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return ValueTask.CompletedTask;
    }
}

public sealed class GitHubTokenCredentialFactory : ICredentialFactory
{
    private readonly Func<string, string?> _getEnv;

    public GitHubTokenCredentialFactory(Func<string, string?>? getEnv = null)
    {
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
    }

    public string Type => "github-token";

    public ICredential Create(string name, TomlTable config, ICredentialResolver resolver)
    {
        var envName = config.GetOptionalString("token_env", $"auth.{name}") ?? "GITHUB_TOKEN";
        var token = _getEnv(envName);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ConfigException(
                $"Auth profile '{name}' requires environment variable '{envName}' to be set and non-empty.");
        }

        return new GitHubTokenCredential(name, token.Trim());
    }
}
