using VpmListingGenerator.Abstractions;
using VpmListingGenerator.Cli;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.UnitTests.Fakes;
using Xunit;

namespace VpmListingGenerator.UnitTests.Configuration;

public sealed class ConfigLoaderTests
{
    [Fact]
    public void LoadsValidTomlWithImplicitPassthroughAndDefaults()
    {
        var toml = """
            [listing]
            id = "com.example.repo"
            name = "Example"
            author = "Tester"
            url = "https://example.com/index.json"

            [[sources]]
            type = "github"
            repo = "vrchat/packages"
            """;

        var cfg = ConfigLoader.LoadFromString(toml, Environment.CurrentDirectory);
        Assert.Equal("com.example.repo", cfg.Listing.Id);
        Assert.Equal("passthrough", cfg.Build.DefaultStorage);
        Assert.True(cfg.Build.IncludePrereleases);
        Assert.Equal(HashMismatchPolicy.Warn, cfg.Build.OnHashMismatch);
        Assert.True(cfg.StorageTables.ContainsKey("passthrough"));
        Assert.Single(cfg.SourceTables);
    }

    [Fact]
    public void LocalSourcePairedWithPassthrough_FailsFastDuringValidation()
    {
        var toml = """
            [listing]
            id = "com.example.repo"
            name = "Example"
            author = "Tester"
            url = "https://example.com/index.json"

            [[sources]]
            type = "local"
            path = "./pkgs"
            """;

        var cfg = ConfigLoader.LoadFromString(toml, Environment.CurrentDirectory);
        using var runtime = new RuntimeBuilder();
        var pipeline = runtime.CreatePipeline(cfg, new RecordingReporter(), disableState: true, getEnv: _ => null);

        var ex = Assert.Throws<ConfigException>(() => pipeline.ValidateConfiguration());
        Assert.Contains("cannot provide direct URLs", ex.Message);
    }
}
