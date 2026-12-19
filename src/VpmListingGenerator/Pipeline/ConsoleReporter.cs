using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.Pipeline;

/// <summary>Reports progress, warnings, and errors to console (with GitHub Actions annotations when in CI).</summary>
public sealed class ConsoleReporter : IReporter
{
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly bool _isGitHubActions;
    private readonly object _lock = new();

    public ConsoleReporter(TextWriter? stdout = null, TextWriter? stderr = null, bool? isGitHubActions = null)
    {
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _isGitHubActions = isGitHubActions ??
            string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
    }

    public void Info(string message)
    {
        lock (_lock)
            _stdout.WriteLine(message);
    }

    public void Warning(string message)
    {
        lock (_lock)
        {
            if (_isGitHubActions)
                _stdout.WriteLine($"::warning::{EscapeAnnotation(message)}");
            else
                _stderr.WriteLine($"[WARN] {message}");
        }
    }

    public void Error(string message)
    {
        lock (_lock)
        {
            if (_isGitHubActions)
                _stdout.WriteLine($"::error::{EscapeAnnotation(message)}");
            else
                _stderr.WriteLine($"[ERROR] {message}");
        }
    }

    private static string EscapeAnnotation(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal)
             .Replace("\r", "%0D", StringComparison.Ordinal)
             .Replace("\n", "%0A", StringComparison.Ordinal);
}
