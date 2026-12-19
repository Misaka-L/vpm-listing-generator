using System.Text.Json;
using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.State;

/// <summary>Atomic local JSON file implementation of <see cref="IStateStore"/>.</summary>
public sealed class FileStateStore : IStateStore
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _path;
    private readonly IReporter _reporter;

    public FileStateStore(string path, IReporter reporter)
    {
        _path = Path.GetFullPath(path);
        _reporter = reporter;
    }

    public async Task<GeneratorState> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_path))
            return new GeneratorState();

        try
        {
            var json = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
            return DeserializeOrFallback(json, _path, _reporter);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _reporter.Warning($"Failed to read state file '{_path}' ({ex.Message}); starting with empty cache.");
            return new GeneratorState();
        }
    }

    public async Task SaveAsync(GeneratorState state, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(state, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
            File.Move(tempPath, _path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            throw;
        }
    }

    internal static GeneratorState DeserializeOrFallback(string json, string sourceLabel, IReporter reporter)
    {
        GeneratorState? state;
        try
        {
            state = JsonSerializer.Deserialize<GeneratorState>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            reporter.Warning($"State '{sourceLabel}' is corrupted ({ex.Message}); starting with empty cache.");
            return new GeneratorState();
        }

        if (state is null)
            return new GeneratorState();

        if (state.SchemaVersion != GeneratorState.CurrentSchemaVersion)
        {
            reporter.Warning(
                $"State '{sourceLabel}' has unsupported schemaVersion {state.SchemaVersion} " +
                $"(expected {GeneratorState.CurrentSchemaVersion}); starting with empty cache.");
            return new GeneratorState();
        }

        return state;
    }
}
