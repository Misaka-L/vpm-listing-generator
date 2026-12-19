using Tomlyn.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Auth;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;
using VpmListingGenerator.Providers.GitHub;
using VpmListingGenerator.Providers.Local;
using VpmListingGenerator.State;
using VpmListingGenerator.Storages;

namespace VpmListingGenerator.Cli;

/// <summary>Composition root that builds providers, storages, credentials, and state stores from config.</summary>
public sealed class RuntimeBuilder : IDisposable
{
    private readonly HttpClient _apiClient;
    private readonly HttpClient _noRedirectClient;
    private readonly HttpClient _cdnClient;
    private readonly List<IDisposable> _disposables = [];

    public RuntimeBuilder()
    {
        _apiClient = new HttpClient();
        _apiClient.DefaultRequestHeaders.UserAgent.ParseAdd("VpmListingGenerator/1.0");

        _noRedirectClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        _noRedirectClient.DefaultRequestHeaders.UserAgent.ParseAdd("VpmListingGenerator/1.0");

        // Dedicated clean client for presigned CDN Range/download requests (never attaches Authorization).
        _cdnClient = new HttpClient();
        _cdnClient.DefaultRequestHeaders.UserAgent.ParseAdd("VpmListingGenerator/1.0");
    }

    public ListingBuildPipeline CreatePipeline(
        LoadedConfig config,
        IReporter reporter,
        string? stateFileOverride = null,
        bool disableState = false,
        Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        var credFactories = new ICredentialFactory[]
        {
            new GitHubTokenCredentialFactory(getEnv),
            new GitHubAppCredentialFactory(_apiClient, getEnv),
            new HttpHeaderCredentialFactory(getEnv),
            new S3CredentialFactory(getEnv)
        };

        var resolver = new CredentialResolver(
            credFactories,
            config.AuthTables,
            config.Build.DefaultAuthByComponent,
            getEnv);
        _disposables.Add(resolver);

        var storageFactories = new IStorageProviderFactory[]
        {
            new PassthroughStorageFactory(),
            new S3StorageFactory(),
            new FilesystemStorageFactory()
        }.ToDictionary(static f => f.Type, StringComparer.OrdinalIgnoreCase);

        var storages = new Dictionary<string, IStorageProvider>(StringComparer.Ordinal);
        foreach (var (storageId, table) in config.StorageTables)
        {
            var type = table.GetRequiredString("type", $"storages.{storageId}");
            if (!storageFactories.TryGetValue(type, out var factory))
                throw new ConfigException($"Unsupported storage type '{type}' in [storages.{storageId}].");

            var storage = factory.Create(new StorageCreationContext(
                storageId, table, config.BaseDirectory, resolver, getEnv));
            storages[storageId] = storage;
            if (storage is IDisposable disp)
                _disposables.Add(disp);
        }

        var providerFactories = new IPackageProviderFactory[]
        {
            new GitHubReleasesProviderFactory(_apiClient, _noRedirectClient, _cdnClient),
            new LocalDirectoryProviderFactory()
        }.ToDictionary(static f => f.Type, StringComparer.OrdinalIgnoreCase);

        var providers = new List<IPackageProvider>();
        for (var i = 0; i < config.SourceTables.Count; i++)
        {
            var table = config.SourceTables[i];
            var explicitId = table.GetOptionalString("id", $"sources[{i}]");
            var section = explicitId is not null ? $"sources:{explicitId}" : $"sources[{i}]";
            var type = table.GetRequiredString("type", section);
            if (!providerFactories.TryGetValue(type, out var factory))
                throw new ConfigException($"Unsupported source type '{type}' in [{section}].");

            var storageName = table.GetOptionalString("storage", section) ?? config.Build.DefaultStorage;
            var hashPolicyOverride = ConfigLoader.ParseHashMismatchPolicy(
                table.GetOptionalString("on_hash_mismatch", section),
                $"{section}.on_hash_mismatch");

            var provider = factory.Create(new SourceCreationContext(
                explicitId,
                table,
                storageName,
                config.Build.IncludePrereleases,
                hashPolicyOverride,
                config.BaseDirectory,
                resolver,
                getEnv));
            providers.Add(provider);
        }

        var stateStore = CreateStateStore(config, resolver, reporter, stateFileOverride, disableState, getEnv);

        return new ListingBuildPipeline(
            config.Listing,
            config.Build,
            providers,
            storages,
            stateStore,
            reporter,
            _apiClient);
    }

    private IStateStore CreateStateStore(
        LoadedConfig config,
        ICredentialResolver resolver,
        IReporter reporter,
        string? stateFileOverride,
        bool disableState,
        Func<string, string?> getEnv)
    {
        if (disableState)
            return NullStateStore.Instance;

        if (!string.IsNullOrWhiteSpace(stateFileOverride))
            return new FileStateStore(stateFileOverride, reporter);

        var stateType = config.State.Type.Trim().ToLowerInvariant();
        return stateType switch
        {
            "none" => NullStateStore.Instance,
            "file" => CreateFileStateStore(config, reporter),
            "s3" => CreateS3StateStore(config, resolver, reporter, getEnv),
            _ => throw new ConfigException($"Unsupported state type '{config.State.Type}' in [state].")
        };
    }

    private static FileStateStore CreateFileStateStore(LoadedConfig config, IReporter reporter)
    {
        var rawPath = config.State.RawConfig.GetOptionalString("path", "state") ?? ".vpm-state.json";
        var fullPath = Path.IsPathRooted(rawPath)
            ? rawPath
            : Path.GetFullPath(Path.Combine(config.BaseDirectory, rawPath));
        return new FileStateStore(fullPath, reporter);
    }

    private S3StateStore CreateS3StateStore(
        LoadedConfig config,
        ICredentialResolver resolver,
        IReporter reporter,
        Func<string, string?> getEnv)
    {
        var table = config.State.RawConfig;
        var endpoint = table.GetRequiredString("endpoint", "state");
        var bucket = table.GetRequiredString("bucket", "state");
        var region = table.GetOptionalString("region", "state") ?? "auto";
        var forcePathStyle = table.GetOptionalBool("force_path_style", "state") ?? true;
        var key = table.GetOptionalString("key", "state") ?? "state/vpm-state.json";
        var authName = table.GetOptionalString("auth", "state");

        var s3Cred = resolver.Resolve<IS3Credential>(authName, "s3");
        Amazon.Runtime.AWSCredentials creds;
        if (s3Cred is not null)
        {
            creds = s3Cred.GetAwsCredentials();
        }
        else
        {
            var ak = getEnv("S3_ACCESS_KEY_ID") ?? getEnv("AWS_ACCESS_KEY_ID");
            var sk = getEnv("S3_SECRET_ACCESS_KEY") ?? getEnv("AWS_SECRET_ACCESS_KEY");
            if (string.IsNullOrWhiteSpace(ak) || string.IsNullOrWhiteSpace(sk))
                throw new ConfigException("S3 state store requires 'auth' profile of type 's3' or S3_ACCESS_KEY_ID/S3_SECRET_ACCESS_KEY.");
            creds = new Amazon.Runtime.BasicAWSCredentials(ak.Trim(), sk.Trim());
        }

        var store = S3StateStore.Create(endpoint, bucket, region, forcePathStyle, key, creds, reporter);
        _disposables.Add(store);
        return store;
    }

    public void Dispose()
    {
        foreach (var d in _disposables)
            d.Dispose();
        _apiClient.Dispose();
        _noRedirectClient.Dispose();
        _cdnClient.Dispose();
    }
}
