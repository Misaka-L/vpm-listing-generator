using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;

namespace VpmListingGenerator.Storages;

/// <summary>Passes through the source's origin URL without mirroring the archive.</summary>
public sealed class PassthroughStorage : IStorageProvider
{
    private readonly bool _allowAuthenticatedOrigin;

    public PassthroughStorage(string storageId, bool allowAuthenticatedOrigin = false)
    {
        StorageId = storageId;
        _allowAuthenticatedOrigin = allowAuthenticatedOrigin;
        ConfigHash = ConfigHasher.Compute("passthrough", _allowAuthenticatedOrigin.ToString());
    }

    public string StorageId { get; }
    public string Type => "passthrough";
    public string ConfigHash { get; }
    public bool RequiresOriginUrl => true;

    public Task<PublishedAsset> PublishAsync(PublishContext context, CancellationToken ct)
    {
        var artifact = context.Artifact;
        if (artifact.OriginUrl is null || artifact.OriginAccess == OriginUrlAccess.None)
        {
            throw new ConfigException(
                $"Package '{context.Identity.Name}@{context.Identity.Version}' from source '{artifact.SourceId}' " +
                $"does not have a direct origin URL and cannot use passthrough storage '{StorageId}'.");
        }

        if (artifact.OriginAccess == OriginUrlAccess.Authenticated && !_allowAuthenticatedOrigin)
        {
            throw new ConfigException(
                $"Package '{context.Identity.Name}@{context.Identity.Version}' from source '{artifact.SourceId}' " +
                $"requires authentication at its origin URL. Assign a hosting storage (e.g. 's3') or set " +
                $"'allow_authenticated_origin = true' on [storages.{StorageId}].");
        }

        return Task.FromResult(new PublishedAsset(artifact.OriginUrl, context.Identity.Sha256));
    }
}

public sealed class PassthroughStorageFactory : IStorageProviderFactory
{
    public string Type => "passthrough";

    public IStorageProvider Create(StorageCreationContext context)
    {
        var allowAuth = context.RawConfig.GetOptionalBool("allow_authenticated_origin", $"storages.{context.StorageId}") ?? false;
        return new PassthroughStorage(context.StorageId, allowAuth);
    }
}
