using System.CommandLine;
using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.Cli;

internal static class RootCommandFactory
{
    public static RootCommand Create(IReporter reporter)
    {
        var root = new RootCommand("Aggregates VPM/UPM package releases into a deterministic index.json repository.");
        root.Subcommands.Add(BuildCommand.Create(reporter));
        root.Subcommands.Add(ValidateCommand.Create(reporter));
        return root;
    }
}
