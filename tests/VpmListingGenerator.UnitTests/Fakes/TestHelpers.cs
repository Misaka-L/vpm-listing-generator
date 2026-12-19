using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.S3;
using Amazon.S3.Model;
using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.UnitTests.Fakes;

public sealed class RecordingReporter : IReporter
{
    public ConcurrentQueue<string> Infos { get; } = new();
    public ConcurrentQueue<string> Warnings { get; } = new();
    public ConcurrentQueue<string> Errors { get; } = new();

    public void Info(string message) => Infos.Enqueue(message);
    public void Warning(string message) => Warnings.Enqueue(message);
    public void Error(string message) => Errors.Enqueue(message);
}

public sealed class MockHttpMessageHandler(
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    public int RequestCount { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        return handler(request, cancellationToken);
    }

    public static HttpResponseMessage ServeByteRange(HttpRequestMessage request, byte[] fullBytes, bool honorRanges = true)
    {
        if (!honorRanges || request.Headers.Range is null)
        {
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fullBytes)
            };
            ok.Content.Headers.ContentLength = fullBytes.Length;
            return ok;
        }

        var range = request.Headers.Range.Ranges.First();
        var start = range.From ?? 0;
        var end = Math.Min(fullBytes.Length - 1, range.To ?? (fullBytes.Length - 1));
        var len = (int)(end - start + 1);
        var slice = new byte[len];
        Buffer.BlockCopy(fullBytes, (int)start, slice, 0, len);

        var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(slice)
        };
        partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, fullBytes.Length);
        partial.Content.Headers.ContentLength = len;
        return partial;
    }
}

public sealed class InMemoryStateStore : IStateStore
{
    public GeneratorState? Stored { get; private set; }
    public int LoadCount { get; private set; }
    public int SaveCount { get; private set; }

    public InMemoryStateStore(GeneratorState? initial = null)
    {
        Stored = initial;
    }

    public Task<GeneratorState> LoadAsync(CancellationToken ct)
    {
        LoadCount++;
        return Task.FromResult(Stored ?? new GeneratorState());
    }

    public Task SaveAsync(GeneratorState state, CancellationToken ct)
    {
        SaveCount++;
        Stored = state;
        return Task.CompletedTask;
    }
}

public sealed class FakePackageProvider : IPackageProvider
{
    public required string SourceId { get; init; }
    public string Type { get; init; } = "fake";
    public string ConfigHash { get; set; } = "cfg-1";
    public bool CanEverProvideOriginUrl { get; init; } = true;
    public string StorageName { get; init; } = "passthrough";
    public HashMismatchPolicy? HashMismatchPolicyOverride { get; init; }
    public List<PackageArtifact> Artifacts { get; set; } = [];
    public Action<IProviderStateAccessor>? OnDiscover { get; set; }

    public async IAsyncEnumerable<PackageArtifact> DiscoverAsync(
        PackageSourceDiscoveryContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        OnDiscover?.Invoke(context.ProviderState);
        foreach (var artifact in Artifacts)
        {
            ct.ThrowIfCancellationRequested();
            yield return artifact;
        }
        await Task.CompletedTask;
    }
}

public sealed class FakeStorageProvider : IStorageProvider
{
    public required string StorageId { get; init; }
    public string Type { get; init; } = "fake-storage";
    public string ConfigHash { get; set; } = "st-1";
    public bool RequiresOriginUrl { get; init; }
    public int PublishCallCount;
    public Func<PublishContext, PublishedAsset>? OnPublish { get; init; }

    public Task<PublishedAsset> PublishAsync(PublishContext context, CancellationToken ct)
    {
        Interlocked.Increment(ref PublishCallCount);
        var asset = OnPublish?.Invoke(context)
            ?? new PublishedAsset(
                context.Artifact.OriginUrl ?? new Uri($"https://cdn.test/{context.Identity.Name}/{context.Identity.Version}.zip"),
                context.Identity.Sha256);
        return Task.FromResult(asset);
    }
}

public static class TestZipBuilder
{
    public static byte[] BuildPackageZip(
        string? packageJsonContent,
        CompressionLevel compressionLevel = CompressionLevel.Optimal,
        int dummyBinaryBytes = 0,
        int extraEntriesCount = 0,
        string packageJsonEntryName = "package.json")
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (dummyBinaryBytes > 0)
            {
                // Uncompressible pseudo-random payload so the ZIP stays large.
                var rng = new Random(42);
                var dummy = new byte[dummyBinaryBytes];
                rng.NextBytes(dummy);
                var binEntry = archive.CreateEntry("Runtime/Textures/big_asset.bin", CompressionLevel.NoCompression);
                using var binStream = binEntry.Open();
                binStream.Write(dummy);
            }

            for (var i = 0; i < extraEntriesCount; i++)
            {
                var entry = archive.CreateEntry($"Runtime/Generated/VeryLongDirectoryNameForCentralDirectoryTesting/File_{i:D5}.cs.meta", CompressionLevel.NoCompression);
                using var s = entry.Open();
                s.Write("guid: 00000000"u8);
            }

            if (packageJsonContent is not null)
            {
                var pkgEntry = archive.CreateEntry(packageJsonEntryName, compressionLevel);
                using var pkgStream = pkgEntry.Open();
                var bytes = Encoding.UTF8.GetBytes(packageJsonContent);
                pkgStream.Write(bytes);
            }
        }
        return ms.ToArray();
    }

    public static JsonObject MakePackageJson(string name, string version, string? description = null)
    {
        var obj = new JsonObject
        {
            ["name"] = name,
            ["version"] = version
        };
        if (description is not null)
            obj["description"] = description;
        return obj;
    }
}

/// <summary>Lightweight DispatchProxy-based in-memory IAmazonS3 fake.</summary>
public class FakeS3Proxy : DispatchProxy
{
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<PutObjectRequest> PutRequests { get; } = new();
    public int HeadRequestCount;
    public int PutRequestCount;
    public int GetRequestCount;

    public static (IAmazonS3 Client, FakeS3Proxy State) Create()
    {
        var proxy = Create<IAmazonS3, FakeS3Proxy>();
        return (proxy, (FakeS3Proxy)(object)proxy);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
            return null;

        if (targetMethod.Name == nameof(IDisposable.Dispose))
            return null;

        if (targetMethod.Name == nameof(IAmazonS3.GetObjectMetadataAsync) && args is [GetObjectMetadataRequest headReq, ..])
        {
            Interlocked.Increment(ref HeadRequestCount);
            var key = $"{headReq.BucketName}/{headReq.Key}";
            if (!Objects.TryGetValue(key, out var bytes))
            {
                return Task.FromException<GetObjectMetadataResponse>(new AmazonS3Exception("Not found")
                {
                    StatusCode = HttpStatusCode.NotFound,
                    ErrorCode = "NotFound"
                });
            }

            var resp = new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK };
            resp.Headers.ContentLength = bytes.Length;
            return Task.FromResult(resp);
        }

        if (targetMethod.Name == nameof(IAmazonS3.PutObjectAsync) && args is [PutObjectRequest putReq, ..])
        {
            Interlocked.Increment(ref PutRequestCount);
            PutRequests.Enqueue(putReq);
            using var ms = new MemoryStream();
            putReq.InputStream.CopyTo(ms);
            Objects[$"{putReq.BucketName}/{putReq.Key}"] = ms.ToArray();
            return Task.FromResult(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });
        }

        if (targetMethod.Name == nameof(IAmazonS3.GetObjectAsync) && args is [GetObjectRequest getReq, ..])
        {
            Interlocked.Increment(ref GetRequestCount);
            var key = $"{getReq.BucketName}/{getReq.Key}";
            if (!Objects.TryGetValue(key, out var bytes))
            {
                return Task.FromException<GetObjectResponse>(new AmazonS3Exception("NoSuchKey")
                {
                    StatusCode = HttpStatusCode.NotFound,
                    ErrorCode = "NoSuchKey"
                });
            }

            return Task.FromResult(new GetObjectResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                ResponseStream = new MemoryStream(bytes)
            });
        }

        throw new NotSupportedException($"Unexpected IAmazonS3 call: {targetMethod.Name}");
    }
}
