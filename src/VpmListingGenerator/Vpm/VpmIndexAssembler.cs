using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using VpmListingGenerator.Configuration;

namespace VpmListingGenerator.Vpm;

/// <summary>Represents a finalized package version ready for assembly into index.json.</summary>
public sealed record AssembledPackageEntry(
    PackageMetadata Metadata,
    Uri Url,
    string? Sha256);

/// <summary>Assembles a deterministic VPM repository index.json and writes it atomically.</summary>
public static class VpmIndexAssembler
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static JsonObject Assemble(ListingMetadata listing, IEnumerable<AssembledPackageEntry> entries)
    {
        var packagesObj = new JsonObject();

        var grouped = entries
            .GroupBy(static e => e.Metadata.Name, StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal);

        foreach (var group in grouped)
        {
            var versionsObj = new JsonObject();
            foreach (var entry in group.OrderBy(static e => e.Metadata.Version, SemVerDescendingComparer.Instance))
            {
                var pkgJson = (JsonObject)entry.Metadata.Raw.DeepClone();
                pkgJson["url"] = entry.Url.AbsoluteUri;

                if (!string.IsNullOrWhiteSpace(entry.Sha256))
                    pkgJson["zipSHA256"] = entry.Sha256.ToLowerInvariant();
                else
                    pkgJson.Remove("zipSHA256");

                versionsObj[entry.Metadata.Version] = pkgJson;
            }

            packagesObj[group.Key] = new JsonObject
            {
                ["versions"] = versionsObj
            };
        }

        return new JsonObject
        {
            ["name"] = listing.Name,
            ["author"] = listing.Author,
            ["url"] = listing.Url,
            ["id"] = listing.Id,
            ["packages"] = packagesObj
        };
    }

    public static string Serialize(JsonObject indexJson) =>
        indexJson.ToJsonString(SerializerOptions);

    public static async Task WriteAtomicallyAsync(string outputPath, JsonObject indexJson, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = Serialize(indexJson);
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            throw;
        }
    }
}
