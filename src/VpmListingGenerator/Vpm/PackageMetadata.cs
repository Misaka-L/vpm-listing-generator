using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VpmListingGenerator.Vpm;

/// <summary>Validated VPM/UPM package metadata backed by a raw <see cref="JsonObject"/>.</summary>
public sealed record PackageMetadata(
    string Name,
    string Version,
    string MetadataSha256,
    JsonObject Raw)
{
    public string PackageVersionKey => $"{Name}@{Version}";

    public static bool TryParse(JsonObject? raw, out PackageMetadata? metadata)
    {
        metadata = null;
        if (raw is null)
            return false;

        if (!TryGetNonEmptyString(raw, "name", out var name) ||
            !TryGetNonEmptyString(raw, "version", out var version))
        {
            return false;
        }

        var canonicalSha = ComputeMetadataSha256(raw);
        metadata = new PackageMetadata(name, version, canonicalSha, (JsonObject)raw.DeepClone());
        return true;
    }

    /// <summary>
    /// Computes a canonical SHA-256 hash of package metadata with sorted property keys
    /// and excluding generated distribution fields (url, zipSHA256).
    /// </summary>
    public static string ComputeMetadataSha256(JsonObject raw)
    {
        var canonical = CanonicalizeNode(raw, isRoot: true);
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(canonical, new JsonSerializerOptions { WriteIndented = false });
        return Convert.ToHexStringLower(SHA256.HashData(utf8));
    }

    private static JsonNode? CanonicalizeNode(JsonNode? node, bool isRoot = false)
    {
        switch (node)
        {
            case JsonObject obj:
                var sorted = new JsonObject();
                foreach (var key in obj.Select(kv => kv.Key).Order(StringComparer.Ordinal))
                {
                    if (isRoot && (string.Equals(key, "url", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(key, "zipSHA256", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    sorted[key] = CanonicalizeNode(obj[key]);
                }
                return sorted;

            case JsonArray arr:
                var cloneArr = new JsonArray();
                foreach (var item in arr)
                    cloneArr.Add(CanonicalizeNode(item));
                return cloneArr;

            default:
                return node?.DeepClone();
        }
    }

    private static bool TryGetNonEmptyString(JsonObject obj, string key, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jsonValue)
            return false;

        if (!jsonValue.TryGetValue<string>(out var str) || string.IsNullOrWhiteSpace(str))
            return false;

        value = str.Trim();
        return true;
    }
}
