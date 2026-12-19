namespace VpmListingGenerator.Providers.GitHub;

/// <summary>Private serializable discovery cache stored inside IProviderStateAccessor.</summary>
public sealed class GitHubSourceState
{
    public bool RepoPrivate { get; set; }
    public Dictionary<int, CachedReleasePage> Pages { get; set; } = new();
}

public sealed class CachedReleasePage
{
    public string? ETag { get; set; }
    public bool HasNextPage { get; set; }
    public List<CachedRelease> Releases { get; set; } = [];
}

public sealed class CachedRelease
{
    public long Id { get; set; }
    public required string TagName { get; set; }
    public bool Prerelease { get; set; }
    public List<CachedReleaseAsset> Assets { get; set; } = [];
}

public sealed class CachedReleaseAsset
{
    public long Id { get; set; }
    public required string Name { get; set; }
    public long Size { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? Digest { get; set; }
    public required string ApiUrl { get; set; }
    public required string BrowserDownloadUrl { get; set; }
}
