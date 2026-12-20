#!/usr/bin/env dotnet
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

var command = args[0];
var options = ParseArgs(args.Skip(1).ToArray());

try
{
    return command switch
    {
        "prepare" => RunPrepare(options, utf8NoBom),
        "extract-notes" => RunExtractNotes(options, utf8NoBom),
        "-h" or "--help" or "help" => PrintUsageAndReturnZero(),
        _ => Fail($"Unknown command: '{command}'. Expected 'prepare' or 'extract-notes'.")
    };
}
catch (ReleaseException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

static int PrintUsageAndReturnZero()
{
    PrintUsage();
    return 0;
}

static void PrintUsage()
{
    Console.WriteLine(
        """
        Usage:
          dotnet scripts/release.cs prepare --version <ver> --csproj <path> --changelog <path> --repo <owner/repo> [--notes-out <path>] [--date <YYYY-MM-DD>] [--dry-run] [--github-output <path>]
          dotnet scripts/release.cs extract-notes --version <ver> --changelog <path> --notes-out <path>
        """);
}

static int Fail(string message)
{
    Console.Error.WriteLine($"Error: {message}");
    return 1;
}

static ParsedOptions ParseArgs(string[] rawArgs)
{
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    for (var i = 0; i < rawArgs.Length; i++)
    {
        var token = rawArgs[i];
        if (!token.StartsWith("--", StringComparison.Ordinal))
        {
            throw new ReleaseException($"Unexpected argument: '{token}'.");
        }

        if (token.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
        {
            flags.Add(token);
            continue;
        }

        if (i + 1 >= rawArgs.Length || rawArgs[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ReleaseException($"Option '{token}' requires a value.");
        }

        values[token] = rawArgs[++i];
    }

    return new ParsedOptions(values, flags);
}

static string RequireOption(ParsedOptions options, string name)
{
    if (!options.Values.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
    {
        throw new ReleaseException($"Missing required option '{name}'.");
    }

    return value.Trim();
}

static string NormalizeVersion(string rawVersion)
{
    var version = rawVersion.Trim();
    if (version.StartsWith('v') || version.StartsWith('V'))
    {
        version = version[1..];
    }

    if (!Patterns.SemVer().IsMatch(version))
    {
        throw new ReleaseException($"Invalid SemVer 2.0.0 version: '{rawVersion}'.");
    }

    return version;
}

static bool IsSemVerPrerelease(string version)
{
    // Strip build metadata (+...) before checking for prerelease (-...)
    var withoutBuild = version.Split('+', 2)[0];
    return withoutBuild.Contains('-', StringComparison.Ordinal);
}

static string NormalizeRepoSlug(string rawRepo)
{
    var repo = rawRepo.Trim();
    if (repo.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
    {
        repo = repo["https://github.com/".Length..];
    }
    if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
    {
        repo = repo[..^4];
    }
    repo = repo.Trim('/');

    if (!Patterns.RepoSlug().IsMatch(repo))
    {
        throw new ReleaseException($"Invalid GitHub repository slug: '{rawRepo}'. Expected 'owner/repo'.");
    }

    return repo;
}

static int RunPrepare(ParsedOptions options, Encoding utf8NoBom)
{
    var version = NormalizeVersion(RequireOption(options, "--version"));
    var tag = $"v{version}";
    var isPrerelease = IsSemVerPrerelease(version);
    var csprojPath = Path.GetFullPath(RequireOption(options, "--csproj"));
    var changelogPath = Path.GetFullPath(RequireOption(options, "--changelog"));
    var repo = NormalizeRepoSlug(RequireOption(options, "--repo"));
    var dryRun = options.Flags.Contains("--dry-run");

    var date = options.Values.TryGetValue("--date", out var dateRaw)
        ? DateOnly.ParseExact(dateRaw.Trim(), "yyyy-MM-dd")
        : DateOnly.FromDateTime(DateTime.UtcNow);
    var dateString = date.ToString("yyyy-MM-dd");

    if (!File.Exists(csprojPath))
    {
        throw new ReleaseException($"csproj file not found: '{csprojPath}'.");
    }
    if (!File.Exists(changelogPath))
    {
        throw new ReleaseException($"CHANGELOG file not found: '{changelogPath}'.");
    }

    var originalCsproj = File.ReadAllText(csprojPath, Encoding.UTF8);
    var updatedCsproj = UpdateCsprojVersion(originalCsproj, version);

    var originalChangelog = File.ReadAllText(changelogPath, Encoding.UTF8);
    var (updatedChangelog, releaseNotes, previousVersion) =
        UpdateChangelog(originalChangelog, version, dateString, repo);

    if (options.Values.TryGetValue("--notes-out", out var notesOutRaw) && !string.IsNullOrWhiteSpace(notesOutRaw))
    {
        var notesOutPath = Path.GetFullPath(notesOutRaw.Trim());
        var notesDir = Path.GetDirectoryName(notesOutPath);
        if (!string.IsNullOrEmpty(notesDir))
        {
            Directory.CreateDirectory(notesDir);
        }
        File.WriteAllText(notesOutPath, releaseNotes + "\n", utf8NoBom);
    }

    if (dryRun)
    {
        Console.WriteLine($"[dry-run] Version: {version} (tag: {tag}, prerelease: {isPrerelease})");
        Console.WriteLine($"[dry-run] Repository: {repo}");
        Console.WriteLine($"[dry-run] Previous version: {previousVersion ?? "<none>"}");
        Console.WriteLine($"[dry-run] Release date: {dateString}");
        Console.WriteLine($"[dry-run] Would update: {csprojPath}");
        Console.WriteLine($"[dry-run] Would update: {changelogPath}");
        Console.WriteLine("[dry-run] Extracted release notes:");
        Console.WriteLine(releaseNotes);
    }
    else
    {
        File.WriteAllText(csprojPath, updatedCsproj, utf8NoBom);
        File.WriteAllText(changelogPath, updatedChangelog, utf8NoBom);
        Console.WriteLine($"Prepared release {tag} (date: {dateString}, prerelease: {isPrerelease}, previous: {previousVersion ?? "<none>"}).");
    }

    if (options.Values.TryGetValue("--github-output", out var githubOutputRaw) && !string.IsNullOrWhiteSpace(githubOutputRaw))
    {
        var lines =
            $"version={version}\n" +
            $"tag={tag}\n" +
            $"is_prerelease={(isPrerelease ? "true" : "false")}\n";
        File.AppendAllText(githubOutputRaw.Trim(), lines, utf8NoBom);
    }

    return 0;
}

static int RunExtractNotes(ParsedOptions options, Encoding utf8NoBom)
{
    var version = NormalizeVersion(RequireOption(options, "--version"));
    var changelogPath = Path.GetFullPath(RequireOption(options, "--changelog"));
    var notesOutPath = Path.GetFullPath(RequireOption(options, "--notes-out"));

    if (!File.Exists(changelogPath))
    {
        throw new ReleaseException($"CHANGELOG file not found: '{changelogPath}'.");
    }

    var content = NormalizeNewlines(File.ReadAllText(changelogPath, Encoding.UTF8));
    var notes = ExtractVersionNotes(content, version);

    var notesDir = Path.GetDirectoryName(notesOutPath);
    if (!string.IsNullOrEmpty(notesDir))
    {
        Directory.CreateDirectory(notesDir);
    }
    File.WriteAllText(notesOutPath, notes + "\n", utf8NoBom);
    Console.WriteLine($"Extracted release notes for v{version} to '{notesOutPath}'.");
    return 0;
}

static string UpdateCsprojVersion(string content, string version)
{
    var normalized = NormalizeNewlines(content);
    string updated;

    var versionMatch = Patterns.VersionElement().Match(normalized);
    if (versionMatch.Success)
    {
        updated = Patterns.VersionElement().Replace(normalized, $"${{open}}{version}${{close}}", count: 1);
    }
    else
    {
        var packageIdMatch = Patterns.PackageIdElement().Match(normalized);
        if (packageIdMatch.Success)
        {
            updated = Patterns.PackageIdElement().Replace(
                normalized,
                $"${{full}}\n${{indent}}<Version>{version}</Version>",
                count: 1);
        }
        else
        {
            var propertyGroupMatch = Patterns.PropertyGroupOpen().Match(normalized);
            if (!propertyGroupMatch.Success)
            {
                throw new ReleaseException("Could not find a <PropertyGroup> element in csproj.");
            }

            updated = Patterns.PropertyGroupOpen().Replace(
                normalized,
                $"${{full}}\n    <Version>{version}</Version>",
                count: 1);
        }
    }

    // Sanity-check resulting XML
    var doc = XDocument.Parse(updated, LoadOptions.PreserveWhitespace);
    var parsedVersion = doc.Descendants("Version").FirstOrDefault()?.Value;
    if (!string.Equals(parsedVersion, version, StringComparison.Ordinal))
    {
        throw new ReleaseException($"Failed to verify updated <Version> in csproj (got '{parsedVersion}').");
    }

    return EnsureTrailingNewline(updated);
}

static (string UpdatedChangelog, string ReleaseNotes, string? PreviousVersion) UpdateChangelog(
    string content,
    string version,
    string dateString,
    string repo)
{
    var normalized = NormalizeNewlines(content);
    var lines = normalized.Split('\n').ToList();

    var unreleasedIdx = lines.FindIndex(l => Patterns.UnreleasedHeading().IsMatch(l));
    if (unreleasedIdx < 0)
    {
        throw new ReleaseException("CHANGELOG.md does not contain a '## [Unreleased]' section.");
    }

    var duplicateHeading = lines.FirstOrDefault(l =>
    {
        var m = Patterns.VersionHeading().Match(l);
        return m.Success && string.Equals(m.Groups["version"].Value, version, StringComparison.Ordinal);
    });
    if (duplicateHeading is not null)
    {
        throw new ReleaseException($"CHANGELOG.md already contains a section for version '{version}'.");
    }

    // Locate where the reference-link definitions start at the bottom (if any)
    var refLinksStartIdx = lines.FindIndex(unreleasedIdx + 1, l => Patterns.ReferenceLinkLine().IsMatch(l));
    var bodyEndIdx = refLinksStartIdx >= 0 ? refLinksStartIdx : lines.Count;

    // Locate the end of the [Unreleased] section (next ## [ heading or start of ref links)
    var nextHeadingIdx = -1;
    for (var i = unreleasedIdx + 1; i < bodyEndIdx; i++)
    {
        if (Patterns.VersionHeading().IsMatch(lines[i]))
        {
            nextHeadingIdx = i;
            break;
        }
    }

    var unreleasedEndIdx = nextHeadingIdx >= 0 ? nextHeadingIdx : bodyEndIdx;
    var unreleasedBodyLines = lines.Skip(unreleasedIdx + 1).Take(unreleasedEndIdx - (unreleasedIdx + 1)).ToList();
    var releaseNotes = TrimBlankLines(unreleasedBodyLines);

    if (string.IsNullOrWhiteSpace(releaseNotes))
    {
        throw new ReleaseException("The '## [Unreleased]' section in CHANGELOG.md is empty.");
    }

    string? previousVersion = null;
    if (nextHeadingIdx >= 0)
    {
        previousVersion = Patterns.VersionHeading().Match(lines[nextHeadingIdx]).Groups["version"].Value;
    }

    // Rebuild preamble (up to and including ## [Unreleased])
    var result = new List<string>();
    result.AddRange(lines.Take(unreleasedIdx + 1));
    result.Add(string.Empty);
    result.Add($"## [{version}] - {dateString}");
    result.Add(string.Empty);
    result.AddRange(releaseNotes.Split('\n'));

    // Append existing version sections
    if (nextHeadingIdx >= 0)
    {
        var existingReleases = TrimBlankLines(lines.Skip(nextHeadingIdx).Take(bodyEndIdx - nextHeadingIdx).ToList());
        if (!string.IsNullOrEmpty(existingReleases))
        {
            result.Add(string.Empty);
            result.AddRange(existingReleases.Split('\n'));
        }
    }

    // Rebuild reference links block
    var existingLinks = new List<string>();
    if (refLinksStartIdx >= 0)
    {
        foreach (var line in lines.Skip(refLinksStartIdx))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }
            if (trimmed.StartsWith("[Unreleased]:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (trimmed.StartsWith($"[{version}]:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            existingLinks.Add(trimmed);
        }
    }

    result.Add(string.Empty);
    result.Add($"[Unreleased]: https://github.com/{repo}/compare/v{version}...HEAD");
    if (previousVersion is not null)
    {
        result.Add($"[{version}]: https://github.com/{repo}/compare/v{previousVersion}...v{version}");
    }
    else
    {
        result.Add($"[{version}]: https://github.com/{repo}/releases/tag/v{version}");
    }
    result.AddRange(existingLinks);

    var updated = string.Join('\n', result) + "\n";
    return (updated, releaseNotes, previousVersion);
}

static string ExtractVersionNotes(string content, string version)
{
    var lines = content.Split('\n');
    var startIdx = -1;
    for (var i = 0; i < lines.Length; i++)
    {
        var m = Patterns.VersionHeading().Match(lines[i]);
        if (m.Success && string.Equals(m.Groups["version"].Value, version, StringComparison.Ordinal))
        {
            startIdx = i + 1;
            break;
        }
    }

    if (startIdx < 0)
    {
        throw new ReleaseException($"Could not find section '## [{version}]' in CHANGELOG.md.");
    }

    var body = new List<string>();
    for (var i = startIdx; i < lines.Length; i++)
    {
        if (Patterns.VersionHeading().IsMatch(lines[i]) ||
            Patterns.UnreleasedHeading().IsMatch(lines[i]) ||
            Patterns.ReferenceLinkLine().IsMatch(lines[i]))
        {
            break;
        }
        body.Add(lines[i]);
    }

    var notes = TrimBlankLines(body);
    if (string.IsNullOrWhiteSpace(notes))
    {
        throw new ReleaseException($"Section '## [{version}]' in CHANGELOG.md is empty.");
    }

    return notes;
}

static string TrimBlankLines(List<string> lines)
{
    var start = 0;
    while (start < lines.Count && string.IsNullOrWhiteSpace(lines[start]))
    {
        start++;
    }

    var end = lines.Count - 1;
    while (end >= start && string.IsNullOrWhiteSpace(lines[end]))
    {
        end--;
    }

    if (start > end)
    {
        return string.Empty;
    }

    return string.Join('\n', lines.Skip(start).Take(end - start + 1).Select(l => l.TrimEnd()));
}

static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n").Replace("\r", "\n");

static string EnsureTrailingNewline(string text) => text.EndsWith('\n') ? text : text + "\n";

sealed record ParsedOptions(Dictionary<string, string> Values, HashSet<string> Flags);

sealed class ReleaseException(string message) : Exception(message);

static partial class Patterns
{
    // Strict SemVer 2.0.0: https://semver.org/#is-there-a-suggested-regular-expression-regex-to-check-a-semver-string
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?(?:\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?$")]
    public static partial Regex SemVer();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    public static partial Regex RepoSlug();

    [GeneratedRegex(@"(?<open><Version>)(?<value>[^<]*)(?<close></Version>)")]
    public static partial Regex VersionElement();

    [GeneratedRegex(@"(?<full>(?<indent>[ \t]*)<PackageId>[^<]+</PackageId>)")]
    public static partial Regex PackageIdElement();

    [GeneratedRegex(@"(?<full><PropertyGroup(?:\s[^>]*)?>)")]
    public static partial Regex PropertyGroupOpen();

    [GeneratedRegex(@"^##\s+\[Unreleased\]\s*$", RegexOptions.IgnoreCase)]
    public static partial Regex UnreleasedHeading();

    [GeneratedRegex(@"^##\s+\[(?<version>[^\]]+)\](?:\s*-\s*(?<date>\d{4}-\d{2}-\d{2}))?\s*$")]
    public static partial Regex VersionHeading();

    [GeneratedRegex(@"^\[[^\]]+\]:\s+https?://")]
    public static partial Regex ReferenceLinkLine();
}
