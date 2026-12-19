using System.Text.Json.Nodes;
using VpmListingGenerator.Configuration;
using VpmListingGenerator.Vpm;
using Xunit;

namespace VpmListingGenerator.UnitTests.Vpm;

public sealed class SemVerAndAssemblerTests
{
    [Fact]
    public void SemVerDescendingComparer_OrdersPrereleaseAndStableCorrectly()
    {
        var input = new[] { "3.10.7", "3.11.0-beta.2", "3.11.0", "3.11.0-beta.10", "3.11.0-alpha.1", "3.11.0-beta.1" };
        var sorted = input.OrderBy(static v => v, SemVerDescendingComparer.Instance).ToArray();

        Assert.Equal(
            ["3.11.0", "3.11.0-beta.10", "3.11.0-beta.2", "3.11.0-beta.1", "3.11.0-alpha.1", "3.10.7"],
            sorted);
    }

    [Fact]
    public void Assembler_PreservesUnknownExtensionFieldsAndInjectsUrlAndSha256()
    {
        var raw = JsonNode.Parse("""
            {
              "name": "com.example.ext",
              "version": "1.2.3",
              "displayName": "Extension Test",
              "legacyFolders": { "Assets\\Old": "" },
              "samples": [{ "displayName": "Demo", "path": "Samples~/Demo" }],
              "customExtension": { "nested": [1, 2, 3] }
            }
            """)!.AsObject();

        Assert.True(PackageMetadata.TryParse(raw, out var meta));
        var listing = new ListingMetadata("com.example.list", "My List", "Author", "https://example.com/index.json");
        var index = VpmIndexAssembler.Assemble(listing, [
            new AssembledPackageEntry(meta!, new Uri("https://cdn.example.com/ext-1.2.3.zip"), "ABCDEF0123456789")
        ]);

        var ver = index["packages"]!["com.example.ext"]!["versions"]!["1.2.3"]!.AsObject();
        Assert.Equal("https://cdn.example.com/ext-1.2.3.zip", ver["url"]!.GetValue<string>());
        Assert.Equal("abcdef0123456789", ver["zipSHA256"]!.GetValue<string>());
        Assert.Equal("Extension Test", ver["displayName"]!.GetValue<string>());
        Assert.NotNull(ver["legacyFolders"]);
        Assert.NotNull(ver["samples"]);
        Assert.Equal(2, ver["customExtension"]!["nested"]![1]!.GetValue<int>());
    }
}
