using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.State;

/// <summary>No-op state store used when caching is disabled (--no-state or type = "none").</summary>
public sealed class NullStateStore : IStateStore
{
    public static readonly NullStateStore Instance = new();

    public Task<GeneratorState> LoadAsync(CancellationToken ct) => Task.FromResult(new GeneratorState());
    public Task SaveAsync(GeneratorState state, CancellationToken ct) => Task.CompletedTask;
}
