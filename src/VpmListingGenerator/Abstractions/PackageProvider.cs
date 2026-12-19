using System.Text.Json.Nodes;
using Tomlyn.Model;

namespace VpmListingGenerator.Abstractions;

/// <summary>Policy applied when a package's ZIP SHA-256 changes relative to the integrity ledger.</summary>
public enum HashMismatchPolicy
{
    Warn,
    Error,
    Ignore
}

/// <summary>Accessibility level of a package artifact's origin URL.</summary>
public enum OriginUrlAccess
{
    None,
    Public,
    Authenticated
}

/// <summary>Unified intermediate model for a discovered candidate package asset.</summary>
public sealed record PackageArtifact
{
    public required string SourceId { get; init; }
    public required string ArtifactKey { get; init; }
    public required string Fingerprint { get; init; }
    public required string FileName { get; init; }
    public required long Size { get; init; }
    public string? KnownSha256 { get; init; }

    public Uri? OriginUrl { get; init; }
    public OriginUrlAccess OriginAccess { get; init; }

    public required Func<CancellationToken, Task<JsonObject?>> ReadPackageJsonAsync { get; init; }
    public required Func<CancellationToken, Task<Stream>> OpenContentStreamAsync { get; init; }
}

/// <summary>Runtime context passed to <see cref="IPackageProvider.DiscoverAsync"/>.</summary>
public sealed record PackageSourceDiscoveryContext(
    string SourceId,
    IProviderStateAccessor ProviderState,
    IReporter Reporter);

/// <summary>Context passed to <see cref="IPackageProviderFactory.Create"/>.</summary>
public sealed record SourceCreationContext(
    string? ExplicitId,
    TomlTable RawConfig,
    string StorageName,
    bool DefaultIncludePrereleases,
    HashMismatchPolicy? HashMismatchPolicyOverride,
    string BaseDirectory,
    ICredentialResolver Credentials,
    Func<string, string?> GetEnvironmentVariable);

/// <summary>Discovers candidate package artifacts from a source.</summary>
public interface IPackageProvider
{
    string SourceId { get; }
    string Type { get; }
    string ConfigHash { get; }
    bool CanEverProvideOriginUrl { get; }
    string StorageName { get; }
    HashMismatchPolicy? HashMismatchPolicyOverride { get; }

    IAsyncEnumerable<PackageArtifact> DiscoverAsync(
        PackageSourceDiscoveryContext context,
        CancellationToken ct);
}

/// <summary>Factory that constructs an <see cref="IPackageProvider"/> from a TOML source table.</summary>
public interface IPackageProviderFactory
{
    string Type { get; }
    IPackageProvider Create(SourceCreationContext context);
}
