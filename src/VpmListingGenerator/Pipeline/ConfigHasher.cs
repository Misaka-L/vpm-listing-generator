using System.Security.Cryptography;
using System.Text;

namespace VpmListingGenerator.Pipeline;

/// <summary>Deterministic SHA-256 hash helpers for config cache invalidation.</summary>
public static class ConfigHasher
{
    public static string Compute(params string?[] parts)
    {
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            sb.Append(part ?? "<null>");
            sb.Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
