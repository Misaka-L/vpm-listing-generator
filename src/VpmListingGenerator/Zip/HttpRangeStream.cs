using System.Net;
using System.Net.Http.Headers;

namespace VpmListingGenerator.Zip;

/// <summary>Thrown when a remote HTTP server does not honor byte-range requests (206 Partial Content).</summary>
public sealed class RangeNotSupportedException : Exception
{
    public RangeNotSupportedException(string message) : base(message) { }
}

/// <summary>
/// Read-only, seekable stream backed by HTTP Range requests with tail prefetching
/// and an in-memory chunk cache so <see cref="System.IO.Compression.ZipArchive"/> can
/// inspect remote ZIP archives with minimal downloaded bytes.
/// </summary>
public sealed class HttpRangeStream : Stream
{
    private readonly HttpClient _httpClient;
    private readonly Uri _url;
    private readonly long _length;
    private readonly int _tailPrefetchSize;
    private readonly int _minChunkSize;
    private readonly List<CachedChunk> _chunks = [];

    private long _position;

    public HttpRangeStream(
        HttpClient httpClient,
        Uri url,
        long totalSize,
        int tailPrefetchSize = 65_536,
        int minChunkSize = 16_384)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(totalSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tailPrefetchSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minChunkSize);

        _httpClient = httpClient;
        _url = url;
        _length = totalSize;
        _tailPrefetchSize = tailPrefetchSize;
        _minChunkSize = minChunkSize;
    }

    /// <summary>Total number of HTTP Range requests issued.</summary>
    public int RequestCount { get; private set; }

    /// <summary>Total number of bytes downloaded from the remote server.</summary>
    public long TotalBytesDownloaded { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    /// <summary>Prefetches the trailing bytes (EOCD and usually the entire Central Directory).</summary>
    public async Task PrefetchTailAsync(CancellationToken ct = default)
    {
        if (_length == 0)
            return;

        var start = Math.Max(0, _length - _tailPrefetchSize);
        var end = _length - 1;
        await EnsureRangeCachedAsync(start, end, ct).ConfigureAwait(false);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0)
            throw new IOException("Attempted to seek before the beginning of the stream.");

        _position = target;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0 || _position >= _length)
            return 0;

        var toRead = (int)Math.Min(buffer.Length, _length - _position);
        var endNeeded = _position + toRead - 1;

        if (!IsFullyCached(_position, endNeeded))
        {
            var fetchStart = _position;
            var fetchEnd = Math.Min(_length - 1, Math.Max(endNeeded, fetchStart + _minChunkSize - 1));
            EnsureRangeCachedAsync(fetchStart, fetchEnd, CancellationToken.None).GetAwaiter().GetResult();
        }

        var copied = CopyFromCache(_position, buffer[..toRead]);
        _position += copied;
        return copied;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        await ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0 || _position >= _length)
            return 0;

        var toRead = (int)Math.Min(buffer.Length, _length - _position);
        var endNeeded = _position + toRead - 1;

        if (!IsFullyCached(_position, endNeeded))
        {
            var fetchStart = _position;
            var fetchEnd = Math.Min(_length - 1, Math.Max(endNeeded, fetchStart + _minChunkSize - 1));
            await EnsureRangeCachedAsync(fetchStart, fetchEnd, cancellationToken).ConfigureAwait(false);
        }

        var copied = CopyFromCache(_position, buffer.Span[..toRead]);
        _position += copied;
        return copied;
    }

    public override void Flush() { }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private async Task EnsureRangeCachedAsync(long start, long end, CancellationToken ct)
    {
        // Only download the uncovered sub-ranges within [start, end].
        var missing = GetMissingRanges(start, end);
        foreach (var (mStart, mEnd) in missing)
        {
            var data = await FetchRangeAsync(mStart, mEnd, ct).ConfigureAwait(false);
            AddChunk(mStart, data);
        }
    }

    private async Task<byte[]> FetchRangeAsync(long start, long end, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        request.Headers.Range = new RangeHeaderValue(start, end);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        RequestCount++;

        if (response.StatusCode == HttpStatusCode.OK)
        {
            throw new RangeNotSupportedException(
                $"Server for '{_url.Host}' returned HTTP 200 instead of 206 Partial Content for range {start}-{end}.");
        }

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new HttpRequestException(
                $"Range request {start}-{end} to '{_url.Host}' failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                inner: null,
                statusCode: response.StatusCode);
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        TotalBytesDownloaded += bytes.Length;

        var expected = end - start + 1;
        if (bytes.Length == 0)
            throw new IOException($"Server returned empty body for range {start}-{end}.");

        if (bytes.Length != expected && start + bytes.Length < _length)
            throw new IOException($"Server returned {bytes.Length} bytes for range {start}-{end} (expected {expected}).");

        return bytes;
    }

    private bool IsFullyCached(long start, long end)
    {
        var cursor = start;
        foreach (var chunk in _chunks)
        {
            if (chunk.End < cursor)
                continue;
            if (chunk.Start > cursor)
                return false;

            cursor = chunk.End + 1;
            if (cursor > end)
                return true;
        }
        return false;
    }

    private List<(long Start, long End)> GetMissingRanges(long start, long end)
    {
        var missing = new List<(long, long)>();
        var cursor = start;

        foreach (var chunk in _chunks)
        {
            if (chunk.End < cursor)
                continue;
            if (chunk.Start > end)
                break;

            if (chunk.Start > cursor)
                missing.Add((cursor, chunk.Start - 1));

            cursor = Math.Max(cursor, chunk.End + 1);
            if (cursor > end)
                break;
        }

        if (cursor <= end)
            missing.Add((cursor, end));

        return missing;
    }

    private void AddChunk(long start, byte[] data)
    {
        _chunks.Add(new CachedChunk(start, data));
        _chunks.Sort(static (a, b) => a.Start.CompareTo(b.Start));
    }

    private int CopyFromCache(long start, Span<byte> destination)
    {
        var written = 0;
        var cursor = start;

        foreach (var chunk in _chunks)
        {
            if (written >= destination.Length)
                break;
            if (chunk.End < cursor)
                continue;
            if (chunk.Start > cursor)
                break;

            var offsetInChunk = (int)(cursor - chunk.Start);
            var available = chunk.Data.Length - offsetInChunk;
            var copyLen = Math.Min(available, destination.Length - written);

            chunk.Data.AsSpan(offsetInChunk, copyLen).CopyTo(destination.Slice(written, copyLen));
            written += copyLen;
            cursor += copyLen;
        }

        return written;
    }

    private sealed record CachedChunk(long Start, byte[] Data)
    {
        public long End => Start + Data.Length - 1;
    }
}
