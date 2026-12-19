using System.Text.Json.Nodes;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Vpm;

namespace VpmListingGenerator.State;

/// <summary>Seeds missing integrity ledger entries from a previously published VPM index.json.</summary>
public static class BaselineIndexLoader
{
    public static async Task<int> MergeIntoIntegrityAsync(
        string pathOrUrl,
        IDictionary<string, IntegrityEntry> integrity,
        HttpClient httpClient,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        string json;
        if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            json = await httpClient.GetStringAsync(uri, ct).ConfigureAwait(false);
        }
        else
        {
            json = await File.ReadAllTextAsync(pathOrUrl, ct).ConfigureAwait(false);
        }

        var root = JsonNode.Parse(json) as JsonObject;
        if (root?["packages"] is not JsonObject packages)
            return 0;

        var added = 0;
        foreach (var (pkgName, pkgNode) in packages)
        {
            if (pkgNode?["versions"] is not JsonObject versions)
                continue;

            foreach (var (version, versionNode) in versions)
            {
                if (versionNode is not JsonObject verObj)
                    continue;

                var key = $"{pkgName}@{version}";
                if (integrity.ContainsKey(key))
                    continue;

                var sha = verObj["zipSHA256"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(sha))
                    continue;

                integrity[key] = new IntegrityEntry
                {
                    Sha256 = sha.Trim().ToLowerInvariant(),
                    MetadataSha256 = PackageMetadata.ComputeMetadataSha256(verObj),
                    SourceId = "baseline-index",
                    FirstSeenAt = now,
                    LastUpdatedAt = now
                };
                added++;
            }
        }

        return added;
    }
}
