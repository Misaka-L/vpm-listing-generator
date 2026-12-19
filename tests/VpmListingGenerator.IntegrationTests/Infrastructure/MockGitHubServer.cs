using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VpmListingGenerator.IntegrationTests.Infrastructure;

/// <summary>
/// Embedded localhost HTTP server faithfully simulating GitHub Releases API (ETag/304, pagination,
/// draft/prerelease, private repo auth, 302 redirect) and a presigned CDN that rejects Authorization
/// headers with 400 Bad Request and serves HTTP 206 Partial Content byte ranges.
/// </summary>
public sealed class MockGitHubServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    public MockGitHubServer()
    {
        var port = GetFreePort();
        BaseUrl = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(BaseUrl.AbsoluteUri);
        _listener.Start();
        _loopTask = Task.Run(ListenLoopAsync);
    }

    public Uri BaseUrl { get; }
    public string ExpectedToken { get; set; } = "ghp_integration_token";
    public bool IsPrivateRepo { get; set; } = true;
    public string CurrentETag { get; set; } = "\"etag-v1\"";
    public Dictionary<long, byte[]> AssetBytes { get; } = new();
    public List<MockRelease> Releases { get; set; } = [];

    public int ApiReleasesRequests { get; private set; }
    public int ApiNotModifiedResponses { get; private set; }
    public int CdnRequests { get; private set; }
    public int CdnAuthHeaderViolations { get; private set; }
    public long CdnBytesServed { get; private set; }

    public void ResetCounters()
    {
        ApiReleasesRequests = 0;
        ApiNotModifiedResponses = 0;
        CdnRequests = 0;
        CdnAuthHeaderViolations = 0;
        CdnBytesServed = 0;
    }

    private async Task ListenLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(context));
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        try
        {
            var path = req.Url!.AbsolutePath;

            // Simulated presigned CDN endpoint.
            if (path.StartsWith("/cdn/", StringComparison.Ordinal))
            {
                CdnRequests++;
                if (req.Headers["Authorization"] is not null)
                {
                    CdnAuthHeaderViolations++;
                    resp.StatusCode = (int)HttpStatusCode.BadRequest;
                    await WriteStringAsync(resp, "Authorization header must not be sent to presigned CDN URL.");
                    return;
                }

                var idStr = path["/cdn/".Length..];
                if (!long.TryParse(idStr, out var assetId) || !AssetBytes.TryGetValue(assetId, out var bytes))
                {
                    resp.StatusCode = (int)HttpStatusCode.NotFound;
                    return;
                }

                var rangeHeader = req.Headers["Range"];
                if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = rangeHeader["bytes=".Length..].Split('-');
                    var start = long.Parse(parts[0]);
                    var end = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])
                        ? Math.Min(bytes.Length - 1, long.Parse(parts[1]))
                        : bytes.Length - 1;
                    var len = (int)(end - start + 1);

                    resp.StatusCode = (int)HttpStatusCode.PartialContent;
                    resp.AddHeader("Accept-Ranges", "bytes");
                    resp.AddHeader("Content-Range", $"bytes {start}-{end}/{bytes.Length}");
                    resp.ContentLength64 = len;
                    CdnBytesServed += len;
                    await resp.OutputStream.WriteAsync(bytes.AsMemory((int)start, len));
                    return;
                }

                resp.StatusCode = (int)HttpStatusCode.OK;
                resp.ContentLength64 = bytes.Length;
                CdnBytesServed += bytes.Length;
                await resp.OutputStream.WriteAsync(bytes);
                return;
            }

            // GitHub API endpoints.
            if (IsPrivateRepo && !string.Equals(req.Headers["Authorization"], $"Bearer {ExpectedToken}", StringComparison.Ordinal))
            {
                resp.StatusCode = (int)HttpStatusCode.NotFound;
                await WriteStringAsync(resp, """{"message":"Not Found"}""");
                return;
            }

            if (path.StartsWith("/repos/", StringComparison.Ordinal) && path.EndsWith("/releases", StringComparison.Ordinal))
            {
                ApiReleasesRequests++;
                var ifNoneMatch = req.Headers["If-None-Match"];
                if (string.Equals(ifNoneMatch, CurrentETag, StringComparison.Ordinal))
                {
                    ApiNotModifiedResponses++;
                    resp.StatusCode = (int)HttpStatusCode.NotModified;
                    resp.AddHeader("ETag", CurrentETag);
                    return;
                }

                resp.StatusCode = (int)HttpStatusCode.OK;
                resp.ContentType = "application/json";
                resp.AddHeader("ETag", CurrentETag);

                var payload = Releases.Select(r => new
                {
                    id = r.Id,
                    tag_name = r.TagName,
                    draft = r.Draft,
                    prerelease = r.Prerelease,
                    assets = r.Assets.Select(a =>
                    {
                        var data = AssetBytes[a.Id];
                        var sha = Convert.ToHexStringLower(SHA256.HashData(data));
                        return new
                        {
                            id = a.Id,
                            name = a.Name,
                            size = data.LongLength,
                            updated_at = a.UpdatedAt,
                            digest = a.IncludeDigest ? $"sha256:{sha}" : null,
                            url = $"{BaseUrl}repos/org/pkg/releases/assets/{a.Id}",
                            browser_download_url = $"{BaseUrl}download/{a.Id}"
                        };
                    })
                });
                await WriteStringAsync(resp, JsonSerializer.Serialize(payload));
                return;
            }

            if (path.StartsWith("/repos/", StringComparison.Ordinal) && path.Contains("/releases/assets/", StringComparison.Ordinal))
            {
                var accept = req.Headers["Accept"];
                if (!string.Equals(accept, "application/octet-stream", StringComparison.Ordinal))
                {
                    resp.StatusCode = (int)HttpStatusCode.BadRequest;
                    return;
                }

                var idStr = path[(path.LastIndexOf('/') + 1)..];
                resp.StatusCode = (int)HttpStatusCode.Found;
                resp.RedirectLocation = $"{BaseUrl}cdn/{idStr}?sig=presigned";
                return;
            }

            if (path.StartsWith("/download/", StringComparison.Ordinal))
            {
                var idStr = path["/download/".Length..];
                resp.StatusCode = (int)HttpStatusCode.Found;
                resp.RedirectLocation = $"{BaseUrl}cdn/{idStr}?sig=public";
                return;
            }

            if (path.StartsWith("/repos/", StringComparison.Ordinal))
            {
                resp.StatusCode = (int)HttpStatusCode.OK;
                resp.ContentType = "application/json";
                await WriteStringAsync(resp, $$"""{"private":{{IsPrivateRepo.ToString().ToLowerInvariant()}}}""");
                return;
            }

            resp.StatusCode = (int)HttpStatusCode.NotFound;
        }
        finally
        {
            resp.Close();
        }
    }

    private static async Task WriteStringAsync(HttpListenerResponse resp, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
    }

    private static int GetFreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _listener.Close();
        try { await _loopTask.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    public sealed record MockRelease(long Id, string TagName, bool Draft, bool Prerelease, List<MockAsset> Assets);
    public sealed record MockAsset(long Id, string Name, DateTimeOffset UpdatedAt, bool IncludeDigest = true);
}
