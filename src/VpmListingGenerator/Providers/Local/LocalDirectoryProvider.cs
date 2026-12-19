using System.Runtime.CompilerServices;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;
using VpmListingGenerator.Zip;

namespace VpmListingGenerator.Providers.Local;

/// <summary>Discovers package ZIP files from a local directory.</summary>
public sealed class LocalDirectoryProvider : IPackageProvider
{
    private readonly string _directoryPath;
    private readonly string _pattern;
    private readonly bool _recursive;

    public LocalDirectoryProvider(
        string sourceId,
        string directoryPath,
        string storageName,
        string pattern = "*.zip",
        bool recursive = false,
        HashMismatchPolicy? hashMismatchPolicyOverride = null)
    {
        SourceId = sourceId;
        _directoryPath = Path.GetFullPath(directoryPath);
        StorageName = storageName;
        _pattern = pattern;
        _recursive = recursive;
        HashMismatchPolicyOverride = hashMismatchPolicyOverride;
        ConfigHash = ConfigHasher.Compute("local", _directoryPath, _pattern, _recursive.ToString());
    }

    public string SourceId { get; }
    public string Type => "local";
    public string ConfigHash { get; }
    public bool CanEverProvideOriginUrl => false;
    public string StorageName { get; }
    public HashMismatchPolicy? HashMismatchPolicyOverride { get; }

    public async IAsyncEnumerable<PackageArtifact> DiscoverAsync(
        PackageSourceDiscoveryContext context,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Directory.Exists(_directoryPath))
            throw new ConfigException($"Local source directory not found: '{_directoryPath}' (source '{SourceId}').");

        var searchOption = _recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.EnumerateFiles(_directoryPath, _pattern, searchOption)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            var relativePath = Path.GetRelativePath(_directoryPath, file).Replace('\\', '/');
            var fingerprint = $"{info.LastWriteTimeUtc.Ticks}|{info.Length}";

            yield return new PackageArtifact
            {
                SourceId = SourceId,
                ArtifactKey = relativePath,
                Fingerprint = fingerprint,
                FileName = info.Name,
                Size = info.Length,
                KnownSha256 = null,
                OriginUrl = null,
                OriginAccess = OriginUrlAccess.None,
                ReadPackageJsonAsync = async innerCt =>
                {
                    await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    return await RemoteZipPackageReader.ExtractRootPackageJsonAsync(fs, innerCt).ConfigureAwait(false);
                },
                OpenContentStreamAsync = _ =>
                {
                    Stream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                    return Task.FromResult(fs);
                }
            };
        }

        await Task.CompletedTask;
    }
}

public sealed class LocalDirectoryProviderFactory : IPackageProviderFactory
{
    public string Type => "local";

    public IPackageProvider Create(SourceCreationContext context)
    {
        var section = context.ExplicitId is not null ? $"sources:{context.ExplicitId}" : "sources";
        var rawPath = context.RawConfig.GetRequiredString("path", section);
        var fullPath = Path.IsPathRooted(rawPath)
            ? rawPath
            : Path.GetFullPath(Path.Combine(context.BaseDirectory, rawPath));

        var sourceId = context.ExplicitId ?? $"local:{rawPath.Replace('\\', '/')}";
        var pattern = context.RawConfig.GetOptionalString("pattern", section) ?? "*.zip";
        var recursive = context.RawConfig.GetOptionalBool("recursive", section) ?? false;

        return new LocalDirectoryProvider(
            sourceId,
            fullPath,
            context.StorageName,
            pattern,
            recursive,
            context.HashMismatchPolicyOverride);
    }
}
