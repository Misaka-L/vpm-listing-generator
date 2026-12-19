using System.Text.RegularExpressions;
using VpmListingGenerator.Abstractions;

namespace VpmListingGenerator.Storages;

/// <summary>Renders storage object keys from templates such as packages/{name}/{version}/{name}-{version}-{sha256:8}.zip.</summary>
public static partial class KeyTemplateRenderer
{
    public static string Render(string template, PackageIdentity identity)
    {
        var rendered = PlaceholderRegex().Replace(template, match =>
        {
            var token = match.Groups["name"].Value.ToLowerInvariant();
            var lenStr = match.Groups["len"].Value;

            return token switch
            {
                "name" => identity.Name,
                "version" => identity.Version,
                "filename" => identity.FileName,
                "sha256" => FormatSha(identity.Sha256, lenStr),
                _ => match.Value
            };
        });

        // Normalize separators and trim leading slash.
        return rendered.Replace('\\', '/').TrimStart('/');
    }

    public static Uri CombinePublicUrl(Uri publicBaseUrl, string objectKey)
    {
        var baseStr = publicBaseUrl.AbsoluteUri.TrimEnd('/');
        var segments = objectKey.TrimStart('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        return new Uri($"{baseStr}/{string.Join('/', segments)}");
    }

    private static string FormatSha(string? sha256, string lenStr)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            return "nosha";

        var lower = sha256.ToLowerInvariant();
        if (int.TryParse(lenStr, out var len) && len > 0 && len < lower.Length)
            return lower[..len];

        return lower;
    }

    [GeneratedRegex(@"\{(?<name>[a-zA-Z0-9_]+)(?::(?<len>\d+))?\}")]
    private static partial Regex PlaceholderRegex();
}
