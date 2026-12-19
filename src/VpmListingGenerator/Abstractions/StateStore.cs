using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace VpmListingGenerator.Abstractions;

/// <summary>Logging and CI-annotation reporter abstraction.</summary>
public interface IReporter
{
    void Info(string message);
    void Warning(string message);
    void Error(string message);
}

/// <summary>Persists and restores incremental generator state across runs.</summary>
public interface IStateStore
{
    Task<GeneratorState> LoadAsync(CancellationToken ct);
    Task SaveAsync(GeneratorState state, CancellationToken ct);
}

/// <summary>Strongly typed accessor for a single source's opaque provider state.</summary>
public interface IProviderStateAccessor
{
    TState? Get<TState>() where TState : class;
    void Set<TState>(TState? state) where TState : class;
}

/// <summary>Outcome of inspecting a candidate artifact.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArtifactCacheStatus>))]
public enum ArtifactCacheStatus
{
    Valid,
    Ignored
}

/// <summary>Root persisted state schema (state.json).</summary>
public sealed class GeneratorState
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Append/update-only ledger of seen package hashes (not subject to mark-and-sweep GC).</summary>
    public Dictionary<string, IntegrityEntry> Integrity { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Per-source discovery state and artifact inspection caches.</summary>
    public Dictionary<string, SourceState> Sources { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Per-storage publication caches.</summary>
    public Dictionary<string, StoragePublicationState> Publications { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Supply-chain integrity record for a single package name@version.</summary>
public sealed class IntegrityEntry
{
    public required string Sha256 { get; set; }
    public string? MetadataSha256 { get; set; }
    public string? SourceId { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastUpdatedAt { get; set; }
}

/// <summary>Cached discovery state and extracted artifact metadata for one source.</summary>
public sealed class SourceState
{
    public required string ProviderType { get; set; }
    public required string ConfigHash { get; set; }
    public JsonNode? ProviderState { get; set; }
    public Dictionary<string, ArtifactCacheEntry> Artifacts { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Cached inspection result for a single artifact (positive or negative).</summary>
public sealed class ArtifactCacheEntry
{
    public required string Fingerprint { get; set; }
    public required ArtifactCacheStatus Status { get; set; }
    public string? Sha256 { get; set; }
    public string? MetadataSha256 { get; set; }
    public JsonObject? PackageJson { get; set; }
}

/// <summary>Cached published URLs for one storage backend.</summary>
public sealed class StoragePublicationState
{
    public required string StorageType { get; set; }
    public required string ConfigHash { get; set; }
    public Dictionary<string, PublishedEntryState> Entries { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Cached publication entry for a single package version on a storage backend.</summary>
public sealed class PublishedEntryState
{
    public string? Sha256 { get; set; }
    public required string Url { get; set; }
    public JsonObject? Metadata { get; set; }
}
