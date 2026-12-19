using System.Net;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;
using VpmListingGenerator.Zip;

namespace VpmListingGenerator.Storages;

/// <summary>Mirrors package archives to Cloudflare R2 or any S3-compatible object store.</summary>
public sealed class S3Storage : IStorageProvider, IDisposable
{
    private readonly IAmazonS3 _s3Client;
    private readonly bool _ownsClient;
    private readonly string _bucket;
    private readonly Uri _publicBaseUrl;
    private readonly string _keyTemplate;
    private readonly bool _disablePayloadSigning;

    public S3Storage(
        string storageId,
        string endpoint,
        string bucket,
        string region,
        bool forcePathStyle,
        Uri publicBaseUrl,
        string keyTemplate,
        IAmazonS3 s3Client,
        bool ownsClient = false)
    {
        StorageId = storageId;
        _bucket = bucket;
        _publicBaseUrl = publicBaseUrl;
        _keyTemplate = keyTemplate;
        _s3Client = s3Client;
        _ownsClient = ownsClient;
        _disablePayloadSigning = IsHttpsEndpoint(endpoint);

        // Auth credentials are intentionally excluded from ConfigHash.
        ConfigHash = ConfigHasher.Compute(
            "s3",
            endpoint.TrimEnd('/'),
            bucket,
            region,
            forcePathStyle.ToString(),
            publicBaseUrl.AbsoluteUri.TrimEnd('/'),
            keyTemplate);
    }

    public string StorageId { get; }
    public string Type => "s3";
    public string ConfigHash { get; }
    public bool RequiresOriginUrl => false;

    public async Task<PublishedAsset> PublishAsync(PublishContext context, CancellationToken ct)
    {
        var objectKey = KeyTemplateRenderer.Render(_keyTemplate, context.Identity);
        var publicUrl = KeyTemplateRenderer.CombinePublicUrl(_publicBaseUrl, objectKey);
        var metadata = new JsonObject { ["objectKey"] = objectKey };

        // Check if object already exists in the bucket (avoids re-upload if state cache was lost).
        if (await ObjectExistsAsync(objectKey, ct).ConfigureAwait(false))
        {
            context.Reporter.Info($"[{StorageId}] Object already exists, skipping upload: {objectKey}");
            return new PublishedAsset(publicUrl, context.Identity.Sha256, metadata);
        }

        context.Reporter.Info($"[{StorageId}] Uploading {context.Identity.Name}@{context.Identity.Version} -> {objectKey}");

        await using var sourceStream = await context.Artifact.OpenContentStreamAsync(ct).ConfigureAwait(false);
        var needHash = string.IsNullOrWhiteSpace(context.Identity.Sha256);

        string? computedSha = context.Identity.Sha256;
        Stream uploadStream = sourceStream;
        HashingStream? hashingStream = null;

        try
        {
            if (needHash)
            {
                hashingStream = new HashingStream(sourceStream, leaveOpen: true);
                uploadStream = hashingStream;
            }

            var putRequest = new PutObjectRequest
            {
                BucketName = _bucket,
                Key = objectKey,
                InputStream = uploadStream,
                ContentType = "application/zip",
                AutoCloseStream = false,
                // DisablePayloadSigning is required for Cloudflare R2 compatibility with AWSSDK.S3 v4+,
                // but AWSSDK requires HTTPS whenever DisablePayloadSigning is true.
                DisablePayloadSigning = _disablePayloadSigning,
                DisableDefaultChecksumValidation = true
            };

            if (context.Artifact.Size > 0)
                putRequest.Headers.ContentLength = context.Artifact.Size;

            await _s3Client.PutObjectAsync(putRequest, ct).ConfigureAwait(false);

            if (hashingStream is not null)
                computedSha = hashingStream.GetSha256Hex();
        }
        finally
        {
            if (hashingStream is not null)
                await hashingStream.DisposeAsync().ConfigureAwait(false);
        }

        return new PublishedAsset(publicUrl, computedSha, metadata);
    }

    private async Task<bool> ObjectExistsAsync(string key, CancellationToken ct)
    {
        try
        {
            await _s3Client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = _bucket,
                Key = key
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    internal static bool IsHttpsEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    public static AmazonS3Client CreateClient(string endpoint, string region, bool forcePathStyle, AWSCredentials credentials)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = endpoint,
            AuthenticationRegion = region,
            ForcePathStyle = forcePathStyle,
            // Required for Cloudflare R2 compatibility with AWSSDK.S3 v4+.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
        };

        return new AmazonS3Client(credentials, config);
    }

    public void Dispose()
    {
        if (_ownsClient)
            _s3Client.Dispose();
    }
}

public sealed class S3StorageFactory : IStorageProviderFactory
{
    public string Type => "s3";

    public IStorageProvider Create(StorageCreationContext context)
    {
        var section = $"storages.{context.StorageId}";
        var endpoint = context.RawConfig.GetRequiredString("endpoint", section);
        var bucket = context.RawConfig.GetRequiredString("bucket", section);
        var region = context.RawConfig.GetOptionalString("region", section) ?? "auto";
        var forcePathStyle = context.RawConfig.GetOptionalBool("force_path_style", section) ?? true;
        var publicBaseUrlStr = context.RawConfig.GetRequiredString("public_base_url", section);
        var keyTemplate = context.RawConfig.GetOptionalString("key_template", section) ?? "{name}/{version}/{filename}";
        var authName = context.RawConfig.GetOptionalString("auth", section);

        if (!Uri.TryCreate(publicBaseUrlStr, UriKind.Absolute, out var publicBaseUrl))
            throw new ConfigException($"Invalid 'public_base_url' in [{section}]: '{publicBaseUrlStr}'.");

        var s3Cred = context.Credentials.Resolve<IS3Credential>(authName, Type);
        AWSCredentials awsCreds;
        if (s3Cred is not null)
        {
            awsCreds = s3Cred.GetAwsCredentials();
        }
        else if (authName is null)
        {
            var accessKey = context.RawConfig.GetOptionalString("access_key_id_env", section) is { } akEnv
                ? context.GetEnvironmentVariable(akEnv)
                : context.GetEnvironmentVariable("S3_ACCESS_KEY_ID") ?? context.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");

            var secretKey = context.RawConfig.GetOptionalString("secret_access_key_env", section) is { } skEnv
                ? context.GetEnvironmentVariable(skEnv)
                : context.GetEnvironmentVariable("S3_SECRET_ACCESS_KEY") ?? context.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");

            if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
            {
                throw new ConfigException(
                    $"Storage '{context.StorageId}' requires an 'auth' profile of type 's3' or S3_ACCESS_KEY_ID/S3_SECRET_ACCESS_KEY environment variables.");
            }

            awsCreds = new BasicAWSCredentials(accessKey.Trim(), secretKey.Trim());
        }
        else
        {
            throw new ConfigException($"Storage '{context.StorageId}' cannot use anonymous auth ('none').");
        }

        var client = S3Storage.CreateClient(endpoint, region, forcePathStyle, awsCreds);
        return new S3Storage(
            context.StorageId,
            endpoint,
            bucket,
            region,
            forcePathStyle,
            publicBaseUrl,
            keyTemplate,
            client,
            ownsClient: true);
    }
}
