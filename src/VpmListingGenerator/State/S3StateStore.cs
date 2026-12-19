using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Storages;

namespace VpmListingGenerator.State;

/// <summary>S3 / Cloudflare R2 implementation of <see cref="IStateStore"/>.</summary>
public sealed class S3StateStore : IStateStore, IDisposable
{
    private readonly IAmazonS3 _s3Client;
    private readonly bool _ownsClient;
    private readonly string _bucket;
    private readonly string _key;
    private readonly IReporter _reporter;
    private readonly bool _disablePayloadSigning;

    public S3StateStore(
        string bucket,
        string key,
        IAmazonS3 s3Client,
        IReporter reporter,
        bool ownsClient = false,
        bool disablePayloadSigning = true)
    {
        _bucket = bucket;
        _key = key.TrimStart('/');
        _s3Client = s3Client;
        _reporter = reporter;
        _ownsClient = ownsClient;
        _disablePayloadSigning = disablePayloadSigning;
    }

    public async Task<GeneratorState> LoadAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _s3Client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucket,
                Key = _key
            }, ct).ConfigureAwait(false);

            using var reader = new StreamReader(response.ResponseStream, Encoding.UTF8);
            var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            return FileStateStore.DeserializeOrFallback(json, $"s3://{_bucket}/{_key}", _reporter);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                                           string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase))
        {
            return new GeneratorState();
        }
    }

    public async Task SaveAsync(GeneratorState state, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, FileStateStore.JsonOptions);
        using var stream = new MemoryStream(bytes);
        await _s3Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = _key,
            InputStream = stream,
            ContentType = "application/json",
            AutoCloseStream = false,
            DisablePayloadSigning = _disablePayloadSigning,
            DisableDefaultChecksumValidation = true
        }, ct).ConfigureAwait(false);
    }

    public static S3StateStore Create(
        string endpoint,
        string bucket,
        string region,
        bool forcePathStyle,
        string key,
        AWSCredentials credentials,
        IReporter reporter)
    {
        var client = S3Storage.CreateClient(endpoint, region, forcePathStyle, credentials);
        return new S3StateStore(
            bucket,
            key,
            client,
            reporter,
            ownsClient: true,
            disablePayloadSigning: S3Storage.IsHttpsEndpoint(endpoint));
    }

    public void Dispose()
    {
        if (_ownsClient)
            _s3Client.Dispose();
    }
}
