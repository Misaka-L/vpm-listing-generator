using System.Text.Json.Nodes;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;
using VpmListingGenerator.Zip;

namespace VpmListingGenerator.Storages;

/// <summary>Copies package archives into a local output directory served alongside index.json.</summary>
public sealed class FilesystemStorage : IStorageProvider
{
    private readonly string _outputDir;
    private readonly Uri _publicBaseUrl;
    private readonly string _keyTemplate;

    public FilesystemStorage(
        string storageId,
        string outputDir,
        Uri publicBaseUrl,
        string keyTemplate = "{name}/{version}/{filename}")
    {
        StorageId = storageId;
        _outputDir = Path.GetFullPath(outputDir);
        _publicBaseUrl = publicBaseUrl;
        _keyTemplate = keyTemplate;
        ConfigHash = ConfigHasher.Compute("filesystem", _outputDir, publicBaseUrl.AbsoluteUri.TrimEnd('/'), keyTemplate);
    }

    public string StorageId { get; }
    public string Type => "filesystem";
    public string ConfigHash { get; }
    public bool RequiresOriginUrl => false;

    public async Task<PublishedAsset> PublishAsync(PublishContext context, CancellationToken ct)
    {
        var relativeKey = KeyTemplateRenderer.Render(_keyTemplate, context.Identity);
        var targetPath = Path.GetFullPath(Path.Combine(_outputDir, relativeKey.Replace('/', Path.DirectorySeparatorChar)));

        // Prevent path traversal outside outputDir.
        if (!targetPath.StartsWith(_outputDir, StringComparison.OrdinalIgnoreCase))
            throw new ConfigException($"Rendered key '{relativeKey}' escapes storage directory '{_outputDir}'.");

        var targetDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetDir))
            Directory.CreateDirectory(targetDir);

        string? computedSha = context.Identity.Sha256;
        var shouldCopy = true;
        if (File.Exists(targetPath))
        {
            var info = new FileInfo(targetPath);
            if (info.Length == context.Artifact.Size)
            {
                if (string.IsNullOrWhiteSpace(computedSha))
                {
                    await using var existing = File.OpenRead(targetPath);
                    computedSha = await HashingStream.ComputeSha256HexAsync(existing, ct).ConfigureAwait(false);
                    shouldCopy = false;
                }
                else
                {
                    await using var existing = File.OpenRead(targetPath);
                    var existingSha = await HashingStream.ComputeSha256HexAsync(existing, ct).ConfigureAwait(false);
                    shouldCopy = !string.Equals(existingSha, computedSha, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        if (shouldCopy)
        {
            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using var source = await context.Artifact.OpenContentStreamAsync(ct).ConfigureAwait(false);
                await using var hashing = new HashingStream(source, leaveOpen: false);
                await using (var dest = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await hashing.CopyToAsync(dest, ct).ConfigureAwait(false);
                }
                computedSha = hashing.GetSha256Hex();
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
                throw;
            }
        }

        var url = KeyTemplateRenderer.CombinePublicUrl(_publicBaseUrl, relativeKey);
        return new PublishedAsset(url, computedSha, new JsonObject { ["relativePath"] = relativeKey });
    }
}

public sealed class FilesystemStorageFactory : IStorageProviderFactory
{
    public string Type => "filesystem";

    public IStorageProvider Create(StorageCreationContext context)
    {
        var section = $"storages.{context.StorageId}";
        var rawDir = context.RawConfig.GetRequiredString("output_dir", section);
        var fullDir = Path.IsPathRooted(rawDir)
            ? rawDir
            : Path.GetFullPath(Path.Combine(context.BaseDirectory, rawDir));
        var publicBaseUrlStr = context.RawConfig.GetRequiredString("public_base_url", section);
        var keyTemplate = context.RawConfig.GetOptionalString("key_template", section) ?? "{name}/{version}/{filename}";

        if (!Uri.TryCreate(publicBaseUrlStr, UriKind.Absolute, out var publicBaseUrl))
            throw new ConfigException($"Invalid 'public_base_url' in [{section}]: '{publicBaseUrlStr}'.");

        return new FilesystemStorage(context.StorageId, fullDir, publicBaseUrl, keyTemplate);
    }
}
