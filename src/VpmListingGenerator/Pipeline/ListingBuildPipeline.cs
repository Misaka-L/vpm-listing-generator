using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.State;
using VpmListingGenerator.Vpm;
using VpmListingGenerator.Zip;

namespace VpmListingGenerator.Pipeline;

public sealed record BuildOptions(
    string OutputPath,
    bool ForceRefresh = false,
    HashMismatchPolicy? HashMismatchPolicyOverride = null,
    IReadOnlySet<string>? AllowedHashChanges = null,
    string? BaselineIndexPathOrUrl = null);

public sealed record BuildResult(
    int SourceCount,
    int ArtifactCount,
    int PackageCount,
    int CacheHits,
    int IgnoredArtifacts,
    int PublishedCount,
    int PublicationCacheHits);

/// <summary>
/// Orchestrates the 10-step VPM listing build pipeline:
/// static validation -> load state -> discover -> inspect/cache -> conflict check ->
/// integrity check -> publish -> assemble & atomic write -> mark-and-sweep state save.
/// </summary>
public sealed class ListingBuildPipeline
{
    private readonly ListingMetadata _listing;
    private readonly BuildSettings _build;
    private readonly IReadOnlyList<IPackageProvider> _providers;
    private readonly IReadOnlyDictionary<string, IStorageProvider> _storages;
    private readonly IStateStore _stateStore;
    private readonly IReporter _reporter;
    private readonly HttpClient _baselineHttpClient;
    private readonly TimeProvider _timeProvider;

    public ListingBuildPipeline(
        ListingMetadata listing,
        BuildSettings build,
        IReadOnlyList<IPackageProvider> providers,
        IReadOnlyDictionary<string, IStorageProvider> storages,
        IStateStore stateStore,
        IReporter reporter,
        HttpClient? baselineHttpClient = null,
        TimeProvider? timeProvider = null)
    {
        _listing = listing;
        _build = build;
        _providers = providers;
        _storages = storages;
        _stateStore = stateStore;
        _reporter = reporter;
        _baselineHttpClient = baselineHttpClient ?? new HttpClient();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Step 2: Fail-fast static capability validation (zero network IO).</summary>
    public void ValidateConfiguration()
    {
        var seenSourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in _providers)
        {
            if (!seenSourceIds.Add(provider.SourceId))
            {
                throw new ConfigException(
                    $"Duplicate source id '{provider.SourceId}'. Specify distinct 'id' values in [[sources]].");
            }

            if (!_storages.TryGetValue(provider.StorageName, out var storage))
            {
                throw new ConfigException(
                    $"Source '{provider.SourceId}' references unknown storage '{provider.StorageName}'.");
            }

            if (!provider.CanEverProvideOriginUrl && storage.RequiresOriginUrl)
            {
                throw new ConfigException(
                    $"Source '{provider.SourceId}' (type: '{provider.Type}') cannot provide direct URLs " +
                    $"and cannot be paired with storage '{storage.StorageId}' (type: '{storage.Type}'). " +
                    $"Assign a hosting storage such as 's3' or 'filesystem'.");
            }
        }
    }

    public async Task<BuildResult> RunAsync(BuildOptions options, CancellationToken ct = default)
    {
        // Step 2: Fail-fast static capability check.
        ValidateConfiguration();

        var now = _timeProvider.GetUtcNow();
        var allowedHashChanges = options.AllowedHashChanges is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(options.AllowedHashChanges, StringComparer.Ordinal);

        // Step 3: Load incremental state (+ optional baseline index.json).
        var previousState = options.ForceRefresh
            ? new GeneratorState()
            : await _stateStore.LoadAsync(ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.BaselineIndexPathOrUrl))
        {
            var seeded = await BaselineIndexLoader.MergeIntoIntegrityAsync(
                options.BaselineIndexPathOrUrl,
                previousState.Integrity,
                _baselineHttpClient,
                now,
                ct).ConfigureAwait(false);
            _reporter.Info($"Loaded {seeded} baseline integrity record(s) from '{options.BaselineIndexPathOrUrl}'.");
        }

        var nextSources = new ConcurrentDictionary<string, SourceState>(StringComparer.Ordinal);
        var inspectedPackages = new ConcurrentBag<InspectedPackage>();
        var tempFiles = new ConcurrentBag<string>();

        var totalArtifacts = 0;
        var cacheHits = 0;
        var ignoredCount = 0;

        try
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = _build.MaxConcurrency,
                CancellationToken = ct
            };

            // Steps 4 & 5: Concurrent discovery & metadata inspection per source.
            await Parallel.ForEachAsync(_providers, parallelOptions, async (provider, innerCt) =>
            {
                previousState.Sources.TryGetValue(provider.SourceId, out var prevSourceState);
                var configMatched = prevSourceState is not null &&
                                    string.Equals(prevSourceState.ProviderType, provider.Type, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(prevSourceState.ConfigHash, provider.ConfigHash, StringComparison.Ordinal);

                var stateAccessor = new ProviderStateAccessor(configMatched ? prevSourceState!.ProviderState : null);
                var discoveryContext = new PackageSourceDiscoveryContext(provider.SourceId, stateAccessor, _reporter);

                var discovered = new List<PackageArtifact>();
                await foreach (var artifact in provider.DiscoverAsync(discoveryContext, innerCt).ConfigureAwait(false))
                {
                    discovered.Add(artifact);
                }

                Interlocked.Add(ref totalArtifacts, discovered.Count);

                var nextArtifacts = new ConcurrentDictionary<string, ArtifactCacheEntry>(StringComparer.Ordinal);
                var prevArtifacts = configMatched ? prevSourceState!.Artifacts : null;
                var storage = _storages[provider.StorageName];

                var effectivePolicy = options.HashMismatchPolicyOverride
                    ?? provider.HashMismatchPolicyOverride
                    ?? _build.OnHashMismatch;

                await Parallel.ForEachAsync(discovered, parallelOptions, async (artifact, artCt) =>
                {
                    // Core-managed positive & negative cache check.
                    if (prevArtifacts is not null &&
                        prevArtifacts.TryGetValue(artifact.ArtifactKey, out var cached) &&
                        string.Equals(cached.Fingerprint, artifact.Fingerprint, StringComparison.Ordinal))
                    {
                        if (cached.Status == ArtifactCacheStatus.Ignored)
                        {
                            Interlocked.Increment(ref cacheHits);
                            Interlocked.Increment(ref ignoredCount);
                            nextArtifacts[artifact.ArtifactKey] = cached;
                            return;
                        }

                        if (cached.Status == ArtifactCacheStatus.Valid &&
                            PackageMetadata.TryParse(cached.PackageJson, out var cachedMeta) &&
                            (!_build.RequireSha256 || !string.IsNullOrWhiteSpace(cached.Sha256)))
                        {
                            Interlocked.Increment(ref cacheHits);
                            nextArtifacts[artifact.ArtifactKey] = cached;
                            inspectedPackages.Add(new InspectedPackage(
                                provider, storage, artifact, cachedMeta!, cached.Sha256, effectivePolicy));
                            return;
                        }
                    }

                    // Cache miss: extract root package.json.
                    var rawJson = await artifact.ReadPackageJsonAsync(artCt).ConfigureAwait(false);
                    if (!PackageMetadata.TryParse(rawJson, out var metadata))
                    {
                        Interlocked.Increment(ref ignoredCount);
                        nextArtifacts[artifact.ArtifactKey] = new ArtifactCacheEntry
                        {
                            Fingerprint = artifact.Fingerprint,
                            Status = ArtifactCacheStatus.Ignored
                        };
                        return;
                    }

                    var sha256 = artifact.KnownSha256?.ToLowerInvariant();
                    var effectiveArtifact = artifact;

                    if (string.IsNullOrWhiteSpace(sha256) && _build.RequireSha256)
                    {
                        // If publishing to a hosting storage, spool to a temp file so we never download twice.
                        if (!storage.RequiresOriginUrl && artifact.OriginUrl is not null)
                        {
                            var tempPath = Path.Combine(Path.GetTempPath(), $"vpm-pkg-{Guid.NewGuid():N}.zip");
                            tempFiles.Add(tempPath);
                            await using var remote = await artifact.OpenContentStreamAsync(artCt).ConfigureAwait(false);
                            await using var hashing = new HashingStream(remote, leaveOpen: false);
                            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                            {
                                await hashing.CopyToAsync(fs, artCt).ConfigureAwait(false);
                            }
                            sha256 = hashing.GetSha256Hex();
                            effectiveArtifact = artifact with
                            {
                                OpenContentStreamAsync = _ =>
                                    Task.FromResult<Stream>(new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                            };
                        }
                        else
                        {
                            await using var stream = await artifact.OpenContentStreamAsync(artCt).ConfigureAwait(false);
                            sha256 = await HashingStream.ComputeSha256HexAsync(stream, artCt).ConfigureAwait(false);
                        }
                    }

                    nextArtifacts[artifact.ArtifactKey] = new ArtifactCacheEntry
                    {
                        Fingerprint = artifact.Fingerprint,
                        Status = ArtifactCacheStatus.Valid,
                        Sha256 = sha256,
                        MetadataSha256 = metadata!.MetadataSha256,
                        PackageJson = (JsonObject)metadata.Raw.DeepClone()
                    };

                    inspectedPackages.Add(new InspectedPackage(
                        provider, storage, effectiveArtifact, metadata, sha256, effectivePolicy));
                }).ConfigureAwait(false);

                nextSources[provider.SourceId] = new SourceState
                {
                    ProviderType = provider.Type,
                    ConfigHash = provider.ConfigHash,
                    ProviderState = stateAccessor.RawNode,
                    Artifacts = nextArtifacts.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
                };
            }).ConfigureAwait(false);

            var allPackages = inspectedPackages
                .OrderBy(static p => p.Metadata.PackageVersionKey, StringComparer.Ordinal)
                .ThenBy(static p => p.Provider.SourceId, StringComparer.Ordinal)
                .ToList();

            // Step 6: Global duplicate name@version conflict check (before any publishing).
            var seenVersions = new Dictionary<string, InspectedPackage>(StringComparer.Ordinal);
            foreach (var pkg in allPackages)
            {
                if (seenVersions.TryGetValue(pkg.Metadata.PackageVersionKey, out var existing))
                {
                    throw new ConfigException(
                        $"Duplicate package version '{pkg.Metadata.PackageVersionKey}' found in both " +
                        $"'{existing.Provider.SourceId}' ({existing.Artifact.ArtifactKey}) and " +
                        $"'{pkg.Provider.SourceId}' ({pkg.Artifact.ArtifactKey}).");
                }
                seenVersions[pkg.Metadata.PackageVersionKey] = pkg;
            }

            // Step 7: Supply-chain integrity ledger verification (before any publishing).
            var checkItems = allPackages.Select(static p => new IntegrityCheckItem(
                p.Metadata.PackageVersionKey,
                p.Provider.SourceId,
                p.Sha256,
                p.Metadata.MetadataSha256,
                p.EffectiveHashPolicy)).ToList();

            var nextIntegrity = IntegrityChecker.VerifyAndComputeNextLedger(
                previousState.Integrity,
                checkItems,
                allowedHashChanges,
                now,
                _reporter);

            // Step 8: Publish assets through assigned IStorageProvider (with publication cache).
            var nextPublications = new ConcurrentDictionary<string, ConcurrentDictionary<string, PublishedEntryState>>(StringComparer.Ordinal);
            var assembled = new ConcurrentBag<AssembledPackageEntry>();
            var publishedCount = 0;
            var publicationCacheHits = 0;

            await Parallel.ForEachAsync(allPackages, parallelOptions, async (pkg, pubCt) =>
            {
                var storage = pkg.Storage;
                var pkgKey = pkg.Metadata.PackageVersionKey;
                PublishedEntryState? prevPub = null;

                if (previousState.Publications.TryGetValue(storage.StorageId, out var prevStorageState) &&
                    string.Equals(prevStorageState.StorageType, storage.Type, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(prevStorageState.ConfigHash, storage.ConfigHash, StringComparison.Ordinal))
                {
                    prevStorageState.Entries.TryGetValue(pkgKey, out prevPub);
                }

                var storageEntries = nextPublications.GetOrAdd(
                    storage.StorageId,
                    static _ => new ConcurrentDictionary<string, PublishedEntryState>(StringComparer.Ordinal));

                if (prevPub is not null &&
                    !string.IsNullOrWhiteSpace(pkg.Sha256) &&
                    string.Equals(prevPub.Sha256, pkg.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(prevPub.Url, UriKind.Absolute, out var cachedUrl))
                {
                    Interlocked.Increment(ref publicationCacheHits);
                    storageEntries[pkgKey] = prevPub;
                    assembled.Add(new AssembledPackageEntry(pkg.Metadata, cachedUrl, pkg.Sha256));
                    return;
                }

                var identity = new PackageIdentity(pkg.Metadata.Name, pkg.Metadata.Version, pkg.Sha256, pkg.Artifact.FileName);
                var publishContext = new PublishContext(pkg.Artifact, identity, prevPub, _build.RequireSha256, _reporter);
                var result = await storage.PublishAsync(publishContext, pubCt).ConfigureAwait(false);
                Interlocked.Increment(ref publishedCount);

                var finalSha = result.Sha256 ?? pkg.Sha256;
                storageEntries[pkgKey] = new PublishedEntryState
                {
                    Sha256 = finalSha,
                    Url = result.Url.AbsoluteUri,
                    Metadata = result.Metadata
                };

                // If SHA-256 was only computed during upload, record it back into artifact cache & integrity ledger.
                if (string.IsNullOrWhiteSpace(pkg.Sha256) && !string.IsNullOrWhiteSpace(finalSha))
                {
                    if (nextSources.TryGetValue(pkg.Provider.SourceId, out var srcState) &&
                        srcState.Artifacts.TryGetValue(pkg.Artifact.ArtifactKey, out var artCache))
                    {
                        artCache.Sha256 = finalSha;
                    }

                    lock (nextIntegrity)
                    {
                        if (!nextIntegrity.ContainsKey(pkgKey))
                        {
                            nextIntegrity[pkgKey] = new IntegrityEntry
                            {
                                Sha256 = finalSha.ToLowerInvariant(),
                                MetadataSha256 = pkg.Metadata.MetadataSha256,
                                SourceId = pkg.Provider.SourceId,
                                FirstSeenAt = now,
                                LastUpdatedAt = now
                            };
                        }
                    }
                }

                assembled.Add(new AssembledPackageEntry(pkg.Metadata, result.Url, finalSha));
            }).ConfigureAwait(false);

            // Step 9: Assemble and atomically write index.json.
            var indexJson = VpmIndexAssembler.Assemble(_listing, assembled);
            await VpmIndexAssembler.WriteAtomicallyAsync(options.OutputPath, indexJson, ct).ConfigureAwait(false);

            // Step 10: Build new state (mark-and-sweep GC for sources/artifacts/publications; integrity retained).
            var finalPublications = new Dictionary<string, StoragePublicationState>(StringComparer.Ordinal);
            foreach (var (storageId, entries) in nextPublications)
            {
                var storage = _storages[storageId];
                finalPublications[storageId] = new StoragePublicationState
                {
                    StorageType = storage.Type,
                    ConfigHash = storage.ConfigHash,
                    Entries = entries.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
                };
            }

            var nextState = new GeneratorState
            {
                SchemaVersion = GeneratorState.CurrentSchemaVersion,
                Integrity = nextIntegrity,
                Sources = nextSources.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                Publications = finalPublications
            };

            await _stateStore.SaveAsync(nextState, ct).ConfigureAwait(false);

            return new BuildResult(
                SourceCount: _providers.Count,
                ArtifactCount: totalArtifacts,
                PackageCount: assembled.Count,
                CacheHits: cacheHits,
                IgnoredArtifacts: ignoredCount,
                PublishedCount: publishedCount,
                PublicationCacheHits: publicationCacheHits);
        }
        finally
        {
            foreach (var tempFile in tempFiles)
            {
                try
                {
                    if (File.Exists(tempFile))
                        File.Delete(tempFile);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    private sealed record InspectedPackage(
        IPackageProvider Provider,
        IStorageProvider Storage,
        PackageArtifact Artifact,
        PackageMetadata Metadata,
        string? Sha256,
        HashMismatchPolicy EffectiveHashPolicy);

    private sealed class ProviderStateAccessor : IProviderStateAccessor
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public ProviderStateAccessor(JsonNode? initial)
        {
            RawNode = initial?.DeepClone();
        }

        public JsonNode? RawNode { get; private set; }

        public TState? Get<TState>() where TState : class
        {
            if (RawNode is null)
                return null;

            try
            {
                return RawNode.Deserialize<TState>(Options);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public void Set<TState>(TState? state) where TState : class
        {
            RawNode = state is null ? null : JsonSerializer.SerializeToNode(state, Options);
        }
    }
}
