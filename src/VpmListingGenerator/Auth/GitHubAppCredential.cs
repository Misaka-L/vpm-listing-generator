using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tomlyn.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;

namespace VpmListingGenerator.Auth;

/// <summary>
/// GitHub App credential that mints short-lived JWTs, resolves repository installation IDs,
/// and caches installation access tokens with concurrency deduplication and automatic renewal.
/// </summary>
public sealed class GitHubAppCredential : IGitHubCredential, IDisposable
{
    private static readonly TimeSpan RefreshBuffer = TimeSpan.FromMinutes(5);
    private static readonly byte[] JwtHeaderBytes = Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}""");

    private readonly string _appId;
    private readonly RSA _rsa;
    private readonly HttpClient _httpClient;
    private readonly Uri _apiBaseUrl;
    private readonly IGitHubCredential? _fallbackAuth;
    private readonly TimeProvider _timeProvider;

    private readonly ConcurrentDictionary<string, long?> _repoInstallations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _repoLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, CachedToken> _installationTokens = new();
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _tokenLocks = new();

    public GitHubAppCredential(
        string name,
        string appId,
        string pemContent,
        HttpClient httpClient,
        Uri? apiBaseUrl = null,
        IGitHubCredential? fallbackAuth = null,
        TimeProvider? timeProvider = null)
    {
        Name = name;
        _appId = appId;
        _rsa = RSA.Create();
        try
        {
            _rsa.ImportFromPem(pemContent);
        }
        catch (Exception ex)
        {
            _rsa.Dispose();
            throw new ConfigException($"Auth profile '{name}' contains an invalid RSA PEM private key: {ex.Message}", ex);
        }

        _httpClient = httpClient;
        _apiBaseUrl = NormalizeBaseUrl(apiBaseUrl ?? new Uri("https://api.github.com"));
        _fallbackAuth = fallbackAuth;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Name { get; }
    public string Type => "github-app";

    public async ValueTask<string?> GetAccessTokenAsync(string owner, string repo, CancellationToken ct)
    {
        var installationId = await GetInstallationIdAsync(owner, repo, ct).ConfigureAwait(false);
        if (installationId is null)
        {
            if (_fallbackAuth is not null)
                return await _fallbackAuth.GetAccessTokenAsync(owner, repo, ct).ConfigureAwait(false);
            return null;
        }

        return await GetOrRefreshInstallationTokenAsync(installationId.Value, ct).ConfigureAwait(false);
    }

    internal string CreateAppJwt(DateTimeOffset now)
    {
        var iat = now.AddSeconds(-60).ToUnixTimeSeconds();
        var exp = now.AddMinutes(9).ToUnixTimeSeconds();
        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iat"] = iat,
            ["exp"] = exp,
            ["iss"] = _appId
        });

        var headerEncoded = Base64Url.EncodeToString(JwtHeaderBytes);
        var payloadEncoded = Base64Url.EncodeToString(payloadJson);
        var unsigned = $"{headerEncoded}.{payloadEncoded}";
        var signature = _rsa.SignData(
            Encoding.ASCII.GetBytes(unsigned),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        return $"{unsigned}.{Base64Url.EncodeToString(signature)}";
    }

    private async Task<long?> GetInstallationIdAsync(string owner, string repo, CancellationToken ct)
    {
        var repoKey = $"{owner}/{repo}";
        if (_repoInstallations.TryGetValue(repoKey, out var cached))
            return cached;

        var repoLock = _repoLocks.GetOrAdd(repoKey, static _ => new SemaphoreSlim(1, 1));
        await repoLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_repoInstallations.TryGetValue(repoKey, out cached))
                return cached;

            var jwt = CreateAppJwt(_timeProvider.GetUtcNow());
            var url = new Uri(_apiBaseUrl, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/installation");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _repoInstallations[repoKey] = null;
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Failed to resolve GitHub App installation for '{repoKey}' (HTTP {(int)response.StatusCode}): {body}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var id = doc.RootElement.GetProperty("id").GetInt64();
            _repoInstallations[repoKey] = id;
            return id;
        }
        finally
        {
            repoLock.Release();
        }
    }

    private async Task<string> GetOrRefreshInstallationTokenAsync(long installationId, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        if (_installationTokens.TryGetValue(installationId, out var cached) &&
            cached.ExpiresAt - now > RefreshBuffer)
        {
            return cached.Token;
        }

        var tokenLock = _tokenLocks.GetOrAdd(installationId, static _ => new SemaphoreSlim(1, 1));
        await tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            if (_installationTokens.TryGetValue(installationId, out cached) &&
                cached.ExpiresAt - now > RefreshBuffer)
            {
                return cached.Token;
            }

            var jwt = CreateAppJwt(now);
            var url = new Uri(_apiBaseUrl, $"app/installations/{installationId}/access_tokens");
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Failed to mint GitHub App installation token for installation {installationId} (HTTP {(int)response.StatusCode}): {body}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var token = doc.RootElement.GetProperty("token").GetString()
                ?? throw new InvalidOperationException("GitHub access_tokens response omitted 'token'.");
            var expiresAt = doc.RootElement.GetProperty("expires_at").GetDateTimeOffset();

            _installationTokens[installationId] = new CachedToken(token, expiresAt);
            return token;
        }
        finally
        {
            tokenLock.Release();
        }
    }

    private static Uri NormalizeBaseUrl(Uri baseUrl)
    {
        var raw = baseUrl.AbsoluteUri;
        return raw.EndsWith('/') ? baseUrl : new Uri(raw + "/");
    }

    public void Dispose()
    {
        _rsa.Dispose();
        foreach (var l in _repoLocks.Values) l.Dispose();
        foreach (var l in _tokenLocks.Values) l.Dispose();
    }

    private sealed record CachedToken(string Token, DateTimeOffset ExpiresAt);
}

public sealed class GitHubAppCredentialFactory : ICredentialFactory
{
    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _getEnv;
    private readonly TimeProvider? _timeProvider;

    public GitHubAppCredentialFactory(
        HttpClient httpClient,
        Func<string, string?>? getEnv = null,
        TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient;
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _timeProvider = timeProvider;
    }

    public string Type => "github-app";

    public ICredential Create(string name, TomlTable config, ICredentialResolver resolver)
    {
        var section = $"auth.{name}";
        var appIdEnv = config.GetOptionalString("app_id_env", section) ?? "GITHUB_APP_ID";
        var privateKeyEnv = config.GetOptionalString("private_key_env", section) ?? "GITHUB_APP_PRIVATE_KEY";
        var apiBaseUrlStr = config.GetOptionalString("api_base_url", section);
        var fallbackName = config.GetOptionalString("fallback_auth", section);

        var appId = _getEnv(appIdEnv);
        if (string.IsNullOrWhiteSpace(appId))
        {
            throw new ConfigException(
                $"Auth profile '{name}' requires environment variable '{appIdEnv}' to be set and non-empty.");
        }

        var keyRaw = _getEnv(privateKeyEnv);
        if (string.IsNullOrWhiteSpace(keyRaw))
        {
            throw new ConfigException(
                $"Auth profile '{name}' requires environment variable '{privateKeyEnv}' to be set and non-empty.");
        }

        var pemContent = LoadPemContent(name, keyRaw.Trim());

        Uri? apiBaseUrl = null;
        if (!string.IsNullOrWhiteSpace(apiBaseUrlStr))
        {
            if (!Uri.TryCreate(apiBaseUrlStr, UriKind.Absolute, out apiBaseUrl))
                throw new ConfigException($"Invalid 'api_base_url' in [{section}]: '{apiBaseUrlStr}'.");
        }

        IGitHubCredential? fallbackAuth = null;
        if (!string.IsNullOrWhiteSpace(fallbackName))
        {
            fallbackAuth = resolver.Resolve<IGitHubCredential>(fallbackName, "github");
        }

        return new GitHubAppCredential(
            name,
            appId.Trim(),
            pemContent,
            _httpClient,
            apiBaseUrl,
            fallbackAuth,
            _timeProvider);
    }

    private static string LoadPemContent(string profileName, string value)
    {
        if (value.Contains("-----BEGIN", StringComparison.Ordinal))
            return value.Replace("\\n", "\n", StringComparison.Ordinal);

        if (File.Exists(value))
            return File.ReadAllText(value);

        throw new ConfigException(
            $"Auth profile '{profileName}' private key must be PEM content or an existing file path (got '{value}').");
    }
}
