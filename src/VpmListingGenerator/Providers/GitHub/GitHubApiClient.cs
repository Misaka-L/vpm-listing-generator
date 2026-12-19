using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VpmListingGenerator.Providers.GitHub;

public sealed record GitHubRepoInfo(bool Private);

public sealed record GitHubReleasesPageResult(
    bool NotModified,
    string? ETag,
    bool HasNextPage,
    List<CachedRelease>? Releases);

/// <summary>Lightweight GitHub Releases REST client with ETag and 302 redirect handling.</summary>
public sealed partial class GitHubApiClient
{
    private readonly HttpClient _apiClient;
    private readonly HttpClient _noRedirectClient;
    private readonly HttpClient _cdnClient;
    private readonly Uri _apiBaseUrl;

    public GitHubApiClient(
        HttpClient apiClient,
        HttpClient noRedirectClient,
        HttpClient cdnClient,
        Uri? apiBaseUrl = null)
    {
        _apiClient = apiClient;
        _noRedirectClient = noRedirectClient;
        _cdnClient = cdnClient;
        var raw = (apiBaseUrl ?? new Uri("https://api.github.com")).AbsoluteUri;
        _apiBaseUrl = raw.EndsWith('/') ? new Uri(raw) : new Uri(raw + "/");
    }

    public HttpClient CdnClient => _cdnClient;

    public async Task<GitHubRepoInfo> GetRepositoryInfoAsync(
        string owner,
        string repo,
        string? token,
        CancellationToken ct)
    {
        var url = new Uri(_apiBaseUrl, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}");
        using var request = CreateApiRequest(HttpMethod.Get, url, token);

        using var response = await _apiClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException(
                $"GitHub repository query failed for '{owner}/{repo}' (HTTP {(int)response.StatusCode}): {body}",
                inner: null,
                statusCode: response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var isPrivate = doc.RootElement.TryGetProperty("private", out var prop) && prop.GetBoolean();
        return new GitHubRepoInfo(isPrivate);
    }

    public async Task<GitHubReleasesPageResult> GetReleasesPageAsync(
        string owner,
        string repo,
        int page,
        string? etag,
        string? token,
        CancellationToken ct)
    {
        var url = new Uri(_apiBaseUrl, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases?per_page=100&page={page}");
        using var request = CreateApiRequest(HttpMethod.Get, url, token);
        if (!string.IsNullOrWhiteSpace(etag))
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);

        using var response = await _apiClient.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified)
            return new GitHubReleasesPageResult(NotModified: true, ETag: etag, HasNextPage: false, Releases: null);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException(
                $"GitHub releases query failed for '{owner}/{repo}' page {page} (HTTP {(int)response.StatusCode}): {body}",
                inner: null,
                statusCode: response.StatusCode);
        }

        var responseETag = response.Headers.ETag?.ToString();
        var hasNext = HasNextPageLink(response.Headers);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var releases = new List<CachedRelease>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.TryGetProperty("draft", out var draftProp) && draftProp.GetBoolean())
                continue;

            var rel = new CachedRelease
            {
                Id = el.GetProperty("id").GetInt64(),
                TagName = el.GetProperty("tag_name").GetString() ?? string.Empty,
                Prerelease = el.TryGetProperty("prerelease", out var preProp) && preProp.GetBoolean(),
                Assets = []
            };

            if (el.TryGetProperty("assets", out var assetsEl))
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? string.Empty;
                    var apiUrl = a.GetProperty("url").GetString() ?? string.Empty;
                    var browserUrl = a.GetProperty("browser_download_url").GetString() ?? string.Empty;
                    var digest = a.TryGetProperty("digest", out var digestProp) && digestProp.ValueKind == JsonValueKind.String
                        ? digestProp.GetString()
                        : null;

                    rel.Assets.Add(new CachedReleaseAsset
                    {
                        Id = a.GetProperty("id").GetInt64(),
                        Name = name,
                        Size = a.GetProperty("size").GetInt64(),
                        UpdatedAt = a.TryGetProperty("updated_at", out var upd) ? upd.GetDateTimeOffset() : DateTimeOffset.MinValue,
                        Digest = digest,
                        ApiUrl = apiUrl,
                        BrowserDownloadUrl = browserUrl
                    });
                }
            }

            releases.Add(rel);
        }

        return new GitHubReleasesPageResult(NotModified: false, ETag: responseETag, HasNextPage: hasNext, Releases: releases);
    }

    /// <summary>
    /// Resolves a GitHub release asset download URL to its underlying presigned CDN URL
    /// so subsequent Range/download requests never carry an Authorization header.
    /// </summary>
    public async Task<Uri> ResolvePresignedDownloadUrlAsync(
        Uri downloadUrl,
        bool isApiEndpoint,
        string? token,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(
            isApiEndpoint ? "application/octet-stream" : "*/*"));
        if (isApiEndpoint)
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _noRedirectClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently
            or HttpStatusCode.RedirectKeepVerb or HttpStatusCode.PermanentRedirect)
        {
            var location = response.Headers.Location
                ?? throw new InvalidOperationException($"GitHub redirect response for '{downloadUrl}' omitted Location header.");

            return location.IsAbsoluteUri ? location : new Uri(downloadUrl, location);
        }

        if (response.StatusCode == HttpStatusCode.OK)
        {
            // Direct response without redirect (rare, e.g., some proxies/tests).
            return downloadUrl;
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new HttpRequestException(
            $"Failed to resolve download URL for '{downloadUrl}' (HTTP {(int)response.StatusCode}): {body}",
            inner: null,
            statusCode: response.StatusCode);
    }

    private static HttpRequestMessage CreateApiRequest(HttpMethod method, Uri url, string? token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static bool HasNextPageLink(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Link", out var values))
            return false;

        foreach (var value in values)
        {
            if (NextLinkRegex().IsMatch(value))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"rel\s*=\s*""next""", RegexOptions.IgnoreCase)]
    private static partial Regex NextLinkRegex();
}
