using Amazon.Runtime;
using Tomlyn.Model;

namespace VpmListingGenerator.Abstractions;

/// <summary>Base interface for named credential instances reused across a build.</summary>
public interface ICredential
{
    string Name { get; }
    string Type { get; }
}

/// <summary>Creates credential instances for a specific TOML auth profile type.</summary>
public interface ICredentialFactory
{
    string Type { get; }
    ICredential Create(string name, TomlTable config, ICredentialResolver resolver);
}

/// <summary>Lazily resolves named credentials and enforces required capability interfaces.</summary>
public interface ICredentialResolver
{
    TCapability? Resolve<TCapability>(string? authName, string componentType)
        where TCapability : class, ICredential;
}

/// <summary>Generic HTTP request authentication capability (Bearer, API key, GitLab, etc.).</summary>
public interface IHttpRequestAuthenticator : ICredential
{
    ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken ct);
}

/// <summary>GitHub repository-scoped authentication capability (PAT or GitHub App).</summary>
public interface IGitHubCredential : ICredential
{
    ValueTask<string?> GetAccessTokenAsync(string owner, string repo, CancellationToken ct);
}

/// <summary>AWS SigV4 credential capability for S3/R2 compatible object storage.</summary>
public interface IS3Credential : ICredential
{
    AWSCredentials GetAwsCredentials();
}
