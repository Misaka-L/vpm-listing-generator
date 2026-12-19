using Tomlyn.Model;
using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.Configuration;

/// <summary>Top-level VPM repository metadata written into index.json.</summary>
public sealed record ListingMetadata(
    string Id,
    string Name,
    string Author,
    string Url);

/// <summary>Global build and safety settings from [build].</summary>
public sealed record BuildSettings(
    string DefaultStorage,
    bool IncludePrereleases,
    HashMismatchPolicy OnHashMismatch,
    bool RequireSha256,
    int MaxConcurrency,
    IReadOnlyDictionary<string, string> DefaultAuthByComponent);

/// <summary>State store settings from [state].</summary>
public sealed record StateSettings(
    string Type,
    TomlTable RawConfig);

/// <summary>Fully parsed TOML configuration with raw polymorphic tables preserved.</summary>
public sealed record LoadedConfig(
    ListingMetadata Listing,
    BuildSettings Build,
    StateSettings State,
    IReadOnlyDictionary<string, TomlTable> AuthTables,
    IReadOnlyDictionary<string, TomlTable> StorageTables,
    IReadOnlyList<TomlTable> SourceTables,
    string BaseDirectory);
