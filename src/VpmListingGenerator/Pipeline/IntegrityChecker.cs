using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;

namespace VpmListingGenerator.Pipeline;

public sealed record IntegrityCheckItem(
    string PackageVersionKey,
    string SourceId,
    string? Sha256,
    string MetadataSha256,
    HashMismatchPolicy EffectivePolicy);

/// <summary>
/// Validates candidate package SHA-256 values against the append/update-only integrity ledger
/// before any artifact is uploaded or index.json is overwritten.
/// </summary>
public static class IntegrityChecker
{
    public static Dictionary<string, IntegrityEntry> VerifyAndComputeNextLedger(
        IReadOnlyDictionary<string, IntegrityEntry> existingLedger,
        IReadOnlyList<IntegrityCheckItem> items,
        IReadOnlySet<string> allowedHashChanges,
        DateTimeOffset now,
        IReporter reporter)
    {
        // Copy all existing records verbatim (never delete removed releases from the ledger).
        var nextLedger = new Dictionary<string, IntegrityEntry>(StringComparer.Ordinal);
        foreach (var (key, entry) in existingLedger)
        {
            nextLedger[key] = new IntegrityEntry
            {
                Sha256 = entry.Sha256,
                MetadataSha256 = entry.MetadataSha256,
                SourceId = entry.SourceId,
                FirstSeenAt = entry.FirstSeenAt,
                LastUpdatedAt = entry.LastUpdatedAt
            };
        }

        var errors = new List<string>();

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Sha256))
                continue;

            var currentSha = item.Sha256.ToLowerInvariant();
            if (!nextLedger.TryGetValue(item.PackageVersionKey, out var previous))
            {
                nextLedger[item.PackageVersionKey] = new IntegrityEntry
                {
                    Sha256 = currentSha,
                    MetadataSha256 = item.MetadataSha256,
                    SourceId = item.SourceId,
                    FirstSeenAt = now,
                    LastUpdatedAt = now
                };
                continue;
            }

            if (string.Equals(previous.Sha256, currentSha, StringComparison.OrdinalIgnoreCase))
            {
                // Update missing metadata hash if record originated from a baseline index.
                previous.MetadataSha256 ??= item.MetadataSha256;
                continue;
            }

            var metadataUnchanged = string.Equals(
                previous.MetadataSha256,
                item.MetadataSha256,
                StringComparison.OrdinalIgnoreCase);

            var detail = metadataUnchanged
                ? $"Package '{item.PackageVersionKey}' (source '{item.SourceId}') has UNCHANGED package.json metadata " +
                  $"but its ZIP SHA-256 changed from '{previous.Sha256}' to '{currentSha}' (possible silent asset replacement)."
                : $"Package '{item.PackageVersionKey}' (source '{item.SourceId}') changed both metadata and ZIP SHA-256 " +
                  $"from '{previous.Sha256}' to '{currentSha}'.";

            if (allowedHashChanges.Contains(item.PackageVersionKey))
            {
                reporter.Warning($"[allow-hash-change] Accepting updated hash for {detail}");
                previous.Sha256 = currentSha;
                previous.MetadataSha256 = item.MetadataSha256;
                previous.SourceId = item.SourceId;
                previous.LastUpdatedAt = now;
                continue;
            }

            switch (item.EffectivePolicy)
            {
                case HashMismatchPolicy.Ignore:
                    previous.Sha256 = currentSha;
                    previous.MetadataSha256 = item.MetadataSha256;
                    previous.SourceId = item.SourceId;
                    previous.LastUpdatedAt = now;
                    break;

                case HashMismatchPolicy.Warn:
                    reporter.Warning(detail);
                    previous.Sha256 = currentSha;
                    previous.MetadataSha256 = item.MetadataSha256;
                    previous.SourceId = item.SourceId;
                    previous.LastUpdatedAt = now;
                    break;

                case HashMismatchPolicy.Error:
                    reporter.Error(detail);
                    errors.Add(detail);
                    break;
            }
        }

        if (errors.Count > 0)
        {
            throw new ConfigException(
                $"Integrity check failed for {errors.Count} package(s). " +
                $"Use --allow-hash-change <name@version> to explicitly approve a legitimate repackage.");
        }

        return nextLedger;
    }
}
