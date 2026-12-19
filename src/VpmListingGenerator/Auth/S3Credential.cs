using Amazon.Runtime;
using Tomlyn.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;

namespace VpmListingGenerator.Auth;

/// <summary>AWS SigV4 credential for S3 and Cloudflare R2 storage backends.</summary>
public sealed class S3Credential : IS3Credential
{
    private readonly AWSCredentials _credentials;

    public S3Credential(string name, string accessKeyId, string secretAccessKey, string? sessionToken = null)
    {
        Name = name;
        _credentials = string.IsNullOrWhiteSpace(sessionToken)
            ? new BasicAWSCredentials(accessKeyId, secretAccessKey)
            : new SessionAWSCredentials(accessKeyId, secretAccessKey, sessionToken);
    }

    public string Name { get; }
    public string Type => "s3";

    public AWSCredentials GetAwsCredentials() => _credentials;
}

public sealed class S3CredentialFactory : ICredentialFactory
{
    private readonly Func<string, string?> _getEnv;

    public S3CredentialFactory(Func<string, string?>? getEnv = null)
    {
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
    }

    public string Type => "s3";

    public ICredential Create(string name, TomlTable config, ICredentialResolver resolver)
    {
        var section = $"auth.{name}";
        var accessKeyEnv = config.GetOptionalString("access_key_id_env", section) ?? "S3_ACCESS_KEY_ID";
        var secretKeyEnv = config.GetOptionalString("secret_access_key_env", section) ?? "S3_SECRET_ACCESS_KEY";
        var sessionTokenEnv = config.GetOptionalString("session_token_env", section);

        var accessKey = _getEnv(accessKeyEnv);
        if (string.IsNullOrWhiteSpace(accessKey))
        {
            throw new ConfigException(
                $"Auth profile '{name}' requires environment variable '{accessKeyEnv}' to be set and non-empty.");
        }

        var secretKey = _getEnv(secretKeyEnv);
        if (string.IsNullOrWhiteSpace(secretKey))
        {
            throw new ConfigException(
                $"Auth profile '{name}' requires environment variable '{secretKeyEnv}' to be set and non-empty.");
        }

        string? sessionToken = null;
        if (!string.IsNullOrWhiteSpace(sessionTokenEnv))
        {
            sessionToken = _getEnv(sessionTokenEnv);
            if (string.IsNullOrWhiteSpace(sessionToken))
            {
                throw new ConfigException(
                    $"Auth profile '{name}' requires environment variable '{sessionTokenEnv}' to be set and non-empty.");
            }
        }

        return new S3Credential(name, accessKey.Trim(), secretKey.Trim(), sessionToken?.Trim());
    }
}
