using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Auth;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;
using VpmListingGenerator.Zip;

namespace VpmListingGenerator.Providers.GitHub;

/// <summary>Discovers VPM package ZIP assets from GitHub Releases using ETag caching and HTTP Range extraction.</summary>
public sealed class GitHubReleasesProvider : IPackageProvider
{
    private readonly string _owner;
    private readonly string _repo;
    private readonly bool _includePrereleases;
    private readonly string _assetPattern;
    private readonly Regex _assetRegex;
    private readonly IGitHubCredential? _credential;
    private readonly GitHubApiClient _apiClient;

    public GitHubReleasesProvider(
        string sourceId,
        string owner,
        string repo,
        string storageName,
        bool includePrereleases,
        string assetPattern,
        HashMismatchPolicy? hashMismatchPolicyOverride,
        IGitHubCredential? credential,
        GitHubApiClient apiClient,
        Uri? apiBaseUrl = null)
    {
        SourceId = sourceId;
        _owner = owner;
        _repo = repo;
        StorageName = storageName;
        _includePrereleases = includePrereleases;
        _assetPattern = assetPattern;
        _assetRegex = GlobToRegex(assetPattern);
        HashMismatchPolicyOverride = hashMismatchPolicyOverride;
        _credential = credential;
        _apiClient = apiClient;

        // Local filters (include_prereleases, asset_pattern) and auth secrets are intentionally
        // excluded so toggling them or rotating tokens never invalidates ETag release caches.
        var normalizedApi = (apiBaseUrl ?? new Uri("https://api.github.com")).AbsoluteUri.TrimEnd('/');
        ConfigHash = ConfigHasher.Compute("github", $"{_owner}/{_repo}".ToLowerInvariant(), normalizedApi);
    }

    public string SourceId { get; }
    public string Type => "github";
    public string ConfigHash { get; }
    public bool CanEverProvideOriginUrl => true;
    public string StorageName { get; }
    public HashMismatchPolicy? HashMismatchPolicyOverride { get; }

    public async IAsyncEnumerable<PackageArtifact> DiscoverAsync(
        PackageSourceDiscoveryContext context,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var token = _credential is not null
            ? await _credential.GetAccessTokenAsync(_owner, _repo, ct).ConfigureAwait(false)
            : null;

        var prevState = context.ProviderState.Get<GitHubSourceState>();
        var nextState = new GitHubSourceState();

        var repoInfo = await _apiClient.GetRepositoryInfoAsync(_owner, _repo, token, ct).ConfigureAwait(false);
        nextState.RepoPrivate = repoInfo.Private;

        var page = 1;
        while (true)
        {
            CachedReleasePage? prevPage = null;
            prevState?.Pages.TryGetValue(page, out prevPage);

            var result = await _apiClient.GetReleasesPageAsync(
                _owner, _repo, page, prevPage?.ETag, token, ct).ConfigureAwait(false);

            CachedReleasePage currentPage;
            if (result.NotModified && prevPage is not null)
            {
                context.Reporter.Info($"[{SourceId}] Releases page {page}: 304 Not Modified (reusing cached list).");
                currentPage = prevPage;
            }
            else if (result.NotModified)
            {
                // Defensive: server returned 304 without cached page, retry without ETag.
                var retry = await _apiClient.GetReleasesPageAsync(_owner, _repo, page, etag: null, token, ct)
                    .ConfigureAwait(false);
                currentPage = new CachedReleasePage
                {
                    ETag = retry.ETag,
                    HasNextPage = retry.HasNextPage,
                    Releases = retry.Releases ?? []
                };
            }
            else
            {
                currentPage = new CachedReleasePage
                {
                    ETag = result.ETag,
                    HasNextPage = result.HasNextPage,
                    Releases = result.Releases ?? []
                };
            }

            nextState.Pages[page] = currentPage;

            foreach (var release in currentPage.Releases)
            {
                if (release.Prerelease && !_includePrereleases)
                    continue;

                foreach (var asset in release.Assets)
                {
                    if (!_assetRegex.IsMatch(asset.Name))
                        continue;

                    yield return CreateArtifact(asset, repoInfo.Private, token);
                }
            }

            if (!currentPage.HasNextPage)
                break;

            page++;
        }

        context.ProviderState.Set(nextState);
    }

    private PackageArtifact CreateArtifact(CachedReleaseAsset asset, bool isPrivate, string? token)
    {
        var originUrl = isPrivate
            ? new Uri(asset.ApiUrl)
            : new Uri(asset.BrowserDownloadUrl);

        var knownSha256 = NormalizeDigest(asset.Digest);
        var fingerprint = $"{asset.UpdatedAt:O}|{asset.Size}|{asset.Digest ?? string.Empty}";

        // Cache resolved presigned URL per artifact instance so metadata read + stream open share one 302.
        Uri? cachedPresigned = null;
        async Task<Uri> GetPresignedAsync(CancellationToken ct)
        {
            if (cachedPresigned is not null)
                return cachedPresigned;

            cachedPresigned = await _apiClient.ResolvePresignedDownloadUrlAsync(
                originUrl, isApiEndpoint: isPrivate, token, ct).ConfigureAwait(false);
            return cachedPresigned;
        }

        return new PackageArtifact
        {
            SourceId = SourceId,
            ArtifactKey = $"asset:{asset.Id}",
            Fingerprint = fingerprint,
            FileName = asset.Name,
            Size = asset.Size,
            KnownSha256 = knownSha256,
            OriginUrl = originUrl,
            OriginAccess = isPrivate ? OriginUrlAccess.Authenticated : OriginUrlAccess.Public,
            ReadPackageJsonAsync = async ct =>
            {
                var presigned = await GetPresignedAsync(ct).ConfigureAwait(false);
                if (asset.Size <= 0)
                    return null;

                var rangeStream = new HttpRangeStream(_apiClient.CdnClient, presigned, asset.Size);
                try
                {
                    await rangeStream.PrefetchTailAsync(ct).ConfigureAwait(false);
                    return await RemoteZipPackageReader.ExtractRootPackageJsonAsync(rangeStream, ct)
                        .ConfigureAwait(false);
                }
                catch (RangeNotSupportedException)
                {
                    // Fallback: server didn't honor 206 Partial Content, extract from full stream.
                    using var response = await _apiClient.CdnClient.GetAsync(presigned, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    await using var fullStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    return await RemoteZipPackageReader.ExtractRootPackageJsonFromFullStreamAsync(fullStream, ct)
                        .ConfigureAwait(false);
                }
            },
            OpenContentStreamAsync = async ct =>
            {
                var presigned = await GetPresignedAsync(ct).ConfigureAwait(false);
                var response = await _apiClient.CdnClient.GetAsync(presigned, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    response.Dispose();
                    throw new HttpRequestException(
                        $"Failed to download asset '{asset.Name}' (HTTP {(int)response.StatusCode}).",
                        inner: null,
                        statusCode: response.StatusCode);
                }

                var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                return new ResponseOwningStream(stream, response);
            }
        };
    }

    internal static string? NormalizeDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return null;

        var trimmed = digest.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["sha256:".Length..];

        return trimmed.Length == 64 ? trimmed.ToLowerInvariant() : null;
    }

    private static Regex GlobToRegex(string pattern)
    {
        var escaped = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";
        return new Regex(escaped, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private sealed class ResponseOwningStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

public sealed class GitHubReleasesProviderFactory : IPackageProviderFactory
{
    private readonly HttpClient _apiClient;
    private readonly HttpClient _noRedirectClient;
    private readonly HttpClient _cdnClient;

    public GitHubReleasesProviderFactory(
        HttpClient apiClient,
        HttpClient noRedirectClient,
        HttpClient cdnClient)
    {
        _apiClient = apiClient;
        _noRedirectClient = noRedirectClient;
        _cdnClient = cdnClient;
    }

    public string Type => "github";

    public IPackageProvider Create(SourceCreationContext context)
    {
        var section = context.ExplicitId is not null ? $"sources:{context.ExplicitId}" : "sources";
        var repoFull = context.RawConfig.GetRequiredString("repo", section);
        var parts = repoFull.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
            throw new ConfigException($"Invalid GitHub repo '{repoFull}' in [{section}]. Expected 'owner/repo'.");

        var owner = parts[0];
        var repo = parts[1];
        var sourceId = context.ExplicitId ?? $"github:{owner}/{repo}";
        var includePrereleases = context.RawConfig.GetOptionalBool("include_prereleases", section)
            ?? context.DefaultIncludePrereleases;
        var assetPattern = context.RawConfig.GetOptionalString("asset_pattern", section) ?? "*.zip";
        var authName = context.RawConfig.GetOptionalString("auth", section);
        var apiBaseUrlStr = context.RawConfig.GetOptionalString("api_base_url", section);

        Uri? apiBaseUrl = null;
        if (!string.IsNullOrWhiteSpace(apiBaseUrlStr))
        {
            if (!Uri.TryCreate(apiBaseUrlStr, UriKind.Absolute, out apiBaseUrl))
                throw new ConfigException($"Invalid 'api_base_url' in [{section}]: '{apiBaseUrlStr}'.");
        }

        var credential = context.Credentials.Resolve<IGitHubCredential>(authName, Type);
        // Zero-config fallback: if neither explicit auth nor default_auth was specified, use GITHUB_TOKEN if present.
        if (credential is null && authName is null)
        {
            var envToken = context.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrWhiteSpace(envToken))
                credential = new GitHubTokenCredential("env:GITHUB_TOKEN", envToken.Trim());
        }

        var client = new GitHubApiClient(_apiClient, _noRedirectClient, _cdnClient, apiBaseUrl);

        return new GitHubReleasesProvider(
            sourceId,
            owner,
            repo,
            context.StorageName,
            includePrereleases,
            assetPattern,
            context.HashMismatchPolicyOverride,
            credential,
            client,
            apiBaseUrl);
    }
}
