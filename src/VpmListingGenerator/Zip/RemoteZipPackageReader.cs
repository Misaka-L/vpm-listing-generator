using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VpmListingGenerator.Zip;

/// <summary>Extracts root package.json metadata from a ZIP archive using minimal reads.</summary>
public static class RemoteZipPackageReader
{
    public static async Task<JsonObject?> ExtractRootPackageJsonAsync(Stream seekableZipStream, CancellationToken ct = default)
    {
        try
        {
            using var archive = new ZipArchive(seekableZipStream, ZipArchiveMode.Read, leaveOpen: true);
            var entry = FindRootPackageJsonEntry(archive);
            if (entry is null)
                return null;

            await using var entryStream = await entry.OpenAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(entryStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static async Task<JsonObject?> ExtractRootPackageJsonFromFullStreamAsync(Stream stream, CancellationToken ct = default)
    {
        if (stream.CanSeek)
        {
            stream.Position = 0;
            return await ExtractRootPackageJsonAsync(stream, ct).ConfigureAwait(false);
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"vpm-listing-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            {
                await stream.CopyToAsync(fs, ct).ConfigureAwait(false);
                fs.Position = 0;
                return await ExtractRootPackageJsonAsync(fs, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static ZipArchiveEntry? FindRootPackageJsonEntry(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];

            if (string.Equals(normalized, "package.json", StringComparison.OrdinalIgnoreCase))
                return entry;
        }

        return null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
