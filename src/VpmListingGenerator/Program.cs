using VpmListingGenerator.Cli;
using VpmListingGenerator.Pipeline;

var reporter = new ConsoleReporter();
var rootCommand = RootCommandFactory.Create(reporter);
return await rootCommand.Parse(args).InvokeAsync();
