using System.CommandLine;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;

namespace VpmListingGenerator.Cli;

internal static class BuildCommand
{
    public static Command Create(IReporter reporter)
    {
        var configOption = new Option<string?>("--config", "-c")
        {
            Description = "Path to vpm-listing.toml (defaults to $VPM_LISTING_CONFIG or ./vpm-listing.toml)."
        };

        var outputOption = new Option<string>("--output", "-o")
        {
            Description = "Output path for generated index.json.",
            DefaultValueFactory = _ => "./dist/index.json"
        };

        var stateFileOption = new Option<string?>("--state-file")
        {
            Description = "Override state cache backend to use this local JSON file."
        };

        var noStateOption = new Option<bool>("--no-state")
        {
            Description = "Disable loading and saving incremental state cache."
        };

        var forceRefreshOption = new Option<bool>("--force-refresh")
        {
            Description = "Ignore cached state and re-inspect all artifacts."
        };

        var onHashMismatchOption = new Option<string?>("--on-hash-mismatch")
        {
            Description = "Override hash mismatch policy: warn, error, or ignore."
        };

        var allowHashChangeOption = new Option<string[]?>("--allow-hash-change")
        {
            Description = "Allow SHA-256 change for a specific package version (name@version). Repeatable.",
            AllowMultipleArgumentsPerToken = false
        };

        var baselineIndexOption = new Option<string?>("--baseline-index")
        {
            Description = "Path or URL to a previous index.json used to seed missing integrity ledger entries."
        };

        var command = new Command("build", "Build a VPM repository index.json from configured package sources.");
        command.Options.Add(configOption);
        command.Options.Add(outputOption);
        command.Options.Add(stateFileOption);
        command.Options.Add(noStateOption);
        command.Options.Add(forceRefreshOption);
        command.Options.Add(onHashMismatchOption);
        command.Options.Add(allowHashChangeOption);
        command.Options.Add(baselineIndexOption);

        command.SetAction(async (parseResult, ct) =>
        {
            try
            {
                var configPath = ConfigLoader.ResolveConfigPath(parseResult.GetValue(configOption));
                var outputPath = parseResult.GetValue(outputOption) ?? "./dist/index.json";
                var stateFile = parseResult.GetValue(stateFileOption);
                var noState = parseResult.GetValue(noStateOption);
                var forceRefresh = parseResult.GetValue(forceRefreshOption);
                var hashPolicy = ConfigLoader.ParseHashMismatchPolicy(
                    parseResult.GetValue(onHashMismatchOption),
                    "--on-hash-mismatch");
                var allowList = parseResult.GetValue(allowHashChangeOption);
                var baselineIndex = parseResult.GetValue(baselineIndexOption);

                var config = ConfigLoader.LoadFromFile(configPath);
                using var runtime = new RuntimeBuilder();
                var pipeline = runtime.CreatePipeline(config, reporter, stateFile, noState);

                var allowedSet = allowList is { Length: > 0 }
                    ? new HashSet<string>(allowList, StringComparer.Ordinal)
                    : null;

                var result = await pipeline.RunAsync(new BuildOptions(
                    OutputPath: outputPath,
                    ForceRefresh: forceRefresh,
                    HashMismatchPolicyOverride: hashPolicy,
                    AllowedHashChanges: allowedSet,
                    BaselineIndexPathOrUrl: baselineIndex), ct).ConfigureAwait(false);

                reporter.Info(
                    $"Build complete: {result.PackageCount} package version(s) from {result.SourceCount} source(s) " +
                    $"({result.ArtifactCount} artifacts, {result.CacheHits} cache hit(s), {result.IgnoredArtifacts} ignored, " +
                    $"{result.PublishedCount} published, {result.PublicationCacheHits} publication cache hit(s)) -> {Path.GetFullPath(outputPath)}");
                return 0;
            }
            catch (ConfigException ex)
            {
                reporter.Error(ex.Message);
                return 1;
            }
            catch (OperationCanceledException)
            {
                reporter.Warning("Build cancelled.");
                return 130;
            }
            catch (Exception ex)
            {
                reporter.Error($"Unexpected error: {ex.Message}");
                return 1;
            }
        });

        return command;
    }
}
