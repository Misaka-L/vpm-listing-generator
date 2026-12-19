using Tomlyn.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;

namespace VpmListingGenerator.Auth;

/// <summary>Generic HTTP header credential (Bearer tokens, GitLab PRIVATE-TOKEN, API keys, etc.).</summary>
public sealed class HttpHeaderCredential : IHttpRequestAuthenticator
{
    private readonly string _headerName;
    private readonly string _headerValue;

    public HttpHeaderCredential(string name, string headerName, string secret, string? valuePrefix = null)
    {
        Name = name;
        _headerName = headerName;
        _headerValue = string.IsNullOrEmpty(valuePrefix) ? secret : $"{valuePrefix}{secret}";
    }

    public string Name { get; }
    public string Type => "http-header";

    public ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Remove(_headerName);
        request.Headers.TryAddWithoutValidation(_headerName, _headerValue);
        return ValueTask.CompletedTask;
    }
}

public sealed class HttpHeaderCredentialFactory : ICredentialFactory
{
    private readonly Func<string, string?> _getEnv;

    public HttpHeaderCredentialFactory(Func<string, string?>? getEnv = null)
    {
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
    }

    public string Type => "http-header";

    public ICredential Create(string name, TomlTable config, ICredentialResolver resolver)
    {
        var section = $"auth.{name}";
        var header = config.GetRequiredString("header", section);
        var secretEnv = config.GetRequiredString("secret_env", section);
        var valuePrefix = config.GetOptionalString("value_prefix", section);

        var secret = _getEnv(secretEnv);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new ConfigException(
                $"Auth profile '{name}' requires environment variable '{secretEnv}' to be set and non-empty.");
        }

        return new HttpHeaderCredential(name, header, secret.Trim(), valuePrefix);
    }
}
