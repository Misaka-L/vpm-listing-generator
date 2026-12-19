using System.CommandLine;
using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Pipeline;

namespace VpmListingGenerator.Cli;

internal static class ValidateCommand
{
    public static Command Create(IReporter reporter)
    {
        var configOption = new Option<string?>("--config", "-c")
        {
            Description = "Path to vpm-listing.toml (defaults to $VPM_LISTING_CONFIG or ./vpm-listing.toml)."
        };

        var command = new Command("validate", "Validate configuration, credentials, and source/storage compatibility.");
        command.Options.Add(configOption);

        command.SetAction((parseResult, _) =>
        {
            try
            {
                var configPath = ConfigLoader.ResolveConfigPath(parseResult.GetValue(configOption));
                var config = ConfigLoader.LoadFromFile(configPath);
                using var runtime = new RuntimeBuilder();
                var pipeline = runtime.CreatePipeline(config, reporter, disableState: true);
                pipeline.ValidateConfiguration();

                reporter.Info(
                    $"Configuration valid: {config.Listing.Id} ({config.SourceTables.Count} source(s), " +
                    $"{config.StorageTables.Count} storage(s), {config.AuthTables.Count} auth profile(s)).");
                return Task.FromResult(0);
            }
            catch (ConfigException ex)
            {
                reporter.Error(ex.Message);
                return Task.FromResult(1);
            }
            catch (Exception ex)
            {
                reporter.Error($"Unexpected error: {ex.Message}");
                return Task.FromResult(1);
            }
        });

        return command;
    }
}
