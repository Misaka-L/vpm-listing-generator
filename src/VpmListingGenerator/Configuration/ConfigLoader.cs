using Tomlyn;
using Tomlyn.Model;
using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.Configuration;

/// <summary>Loads and validates vpm-listing.toml configuration files.</summary>
public static class ConfigLoader
{
    public const string DefaultConfigFileName = "vpm-listing.toml";
    public const string ConfigPathEnvVar = "VPM_LISTING_CONFIG";

    public static string ResolveConfigPath(string? cliPath, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        if (!string.IsNullOrWhiteSpace(cliPath))
            return Path.GetFullPath(cliPath);

        var envPath = getEnv(ConfigPathEnvVar);
        if (!string.IsNullOrWhiteSpace(envPath))
            return Path.GetFullPath(envPath);

        return Path.GetFullPath(DefaultConfigFileName);
    }

    public static LoadedConfig LoadFromFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new ConfigException($"Configuration file not found: '{fullPath}'.");

        var content = File.ReadAllText(fullPath);
        var baseDir = Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory;
        return LoadFromString(content, baseDir);
    }

    public static LoadedConfig LoadFromString(string tomlContent, string baseDirectory)
    {
        TomlTable root;
        try
        {
            root = TomlSerializer.Deserialize<TomlTable>(tomlContent)
                ?? throw new ConfigException("Configuration TOML document is empty.");
        }
        catch (ConfigException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ConfigException($"Failed to parse TOML configuration: {ex.Message}", ex);
        }

        var listingTable = root.GetOptionalTable("listing", "root")
            ?? throw new ConfigException("Missing required [listing] section.");

        var listing = new ListingMetadata(
            Id: listingTable.GetRequiredString("id", "listing"),
            Name: listingTable.GetRequiredString("name", "listing"),
            Author: listingTable.GetRequiredString("author", "listing"),
            Url: listingTable.GetRequiredString("url", "listing"));

        var buildTable = root.GetOptionalTable("build", "root");
        var defaultStorage = buildTable?.GetOptionalString("default_storage", "build") ?? "passthrough";
        var includePrereleases = buildTable?.GetOptionalBool("include_prereleases", "build") ?? true;
        var hashPolicyStr = buildTable?.GetOptionalString("on_hash_mismatch", "build");
        var onHashMismatch = ParseHashMismatchPolicy(hashPolicyStr, "build.on_hash_mismatch") ?? HashMismatchPolicy.Warn;
        var requireSha256 = buildTable?.GetOptionalBool("require_sha256", "build") ?? true;
        var maxConcurrency = buildTable?.GetOptionalInt("max_concurrency", "build") ?? 4;
        if (maxConcurrency < 1)
            throw new ConfigException($"'max_concurrency' in [build] must be >= 1, got {maxConcurrency}.");

        var defaultAuth = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var defaultAuthTable = buildTable?.GetOptionalTable("default_auth", "build");
        if (defaultAuthTable is not null)
        {
            foreach (var (component, value) in defaultAuthTable)
            {
                if (value is not string profileName || string.IsNullOrWhiteSpace(profileName))
                    throw new ConfigException($"Expected non-empty string for '{component}' in [build.default_auth].");
                defaultAuth[component] = profileName;
            }
        }

        var build = new BuildSettings(
            DefaultStorage: defaultStorage,
            IncludePrereleases: includePrereleases,
            OnHashMismatch: onHashMismatch,
            RequireSha256: requireSha256,
            MaxConcurrency: maxConcurrency,
            DefaultAuthByComponent: defaultAuth);

        var stateTable = root.GetOptionalTable("state", "root") ?? new TomlTable();
        var stateType = stateTable.GetOptionalString("type", "state") ?? "file";
        var state = new StateSettings(stateType, stateTable);

        var authTables = root.GetNamedTables("auth", "root");
        var storageTables = new Dictionary<string, TomlTable>(root.GetNamedTables("storages", "root"), StringComparer.Ordinal);
        if (!storageTables.ContainsKey("passthrough") && string.Equals(defaultStorage, "passthrough", StringComparison.Ordinal))
        {
            storageTables["passthrough"] = new TomlTable { ["type"] = "passthrough" };
        }

        var sourceTables = root.GetOptionalTableArray("sources", "root");

        return new LoadedConfig(
            Listing: listing,
            Build: build,
            State: state,
            AuthTables: authTables,
            StorageTables: storageTables,
            SourceTables: sourceTables,
            BaseDirectory: Path.GetFullPath(baseDirectory));
    }

    public static HashMismatchPolicy? ParseHashMismatchPolicy(string? value, string fieldName)
    {
        if (value is null)
            return null;

        return value.Trim().ToLowerInvariant() switch
        {
            "warn" => HashMismatchPolicy.Warn,
            "error" => HashMismatchPolicy.Error,
            "ignore" => HashMismatchPolicy.Ignore,
            _ => throw new ConfigException(
                $"Invalid value '{value}' for '{fieldName}'. Expected 'warn', 'error', or 'ignore'.")
        };
    }
}
