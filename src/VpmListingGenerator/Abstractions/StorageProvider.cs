using System.Text.Json.Nodes;
using Tomlyn.Model;

namespace VpmListingGenerator.Abstractions;

/// <summary>Normalized identity of a validated VPM package version.</summary>
public sealed record PackageIdentity(
    string Name,
    string Version,
    string? Sha256,
    string FileName);

/// <summary>Result of publishing a package artifact to a storage backend.</summary>
public sealed record PublishedAsset(
    Uri Url,
    string? Sha256,
    JsonObject? Metadata = null);

/// <summary>Context passed to <see cref="IStorageProvider.PublishAsync"/>.</summary>
public sealed record PublishContext(
    PackageArtifact Artifact,
    PackageIdentity Identity,
    PublishedEntryState? PreviousPublication,
    bool RequireSha256,
    IReporter Reporter);

/// <summary>Context passed to <see cref="IStorageProviderFactory.Create"/>.</summary>
public sealed record StorageCreationContext(
    string StorageId,
    TomlTable RawConfig,
    string BaseDirectory,
    ICredentialResolver Credentials,
    Func<string, string?> GetEnvironmentVariable);

/// <summary>Resolves the final public download URL for a package artifact, uploading if needed.</summary>
public interface IStorageProvider
{
    string StorageId { get; }
    string Type { get; }
    string ConfigHash { get; }
    bool RequiresOriginUrl { get; }

    Task<PublishedAsset> PublishAsync(PublishContext context, CancellationToken ct);
}

/// <summary>Factory that constructs an <see cref="IStorageProvider"/> from a TOML storage table.</summary>
public interface IStorageProviderFactory
{
    string Type { get; }
    IStorageProvider Create(StorageCreationContext context);
}
