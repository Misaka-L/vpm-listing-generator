using System.Numerics;

namespace VpmListingGenerator.Vpm;

/// <summary>SemVer 2.0 descending comparer (newest version first).</summary>
public sealed class SemVerDescendingComparer : IComparer<string>
{
    public static readonly SemVerDescendingComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return 1;
        if (y is null) return -1;

        var parsedX = TryParse(x, out var vx);
        var parsedY = TryParse(y, out var vy);

        if (parsedX && parsedY)
        {
            // Descending order: negate ascending comparison.
            var cmp = -vx.CompareTo(vy);
            if (cmp != 0)
                return cmp;
        }
        else if (parsedX != parsedY)
        {
            return parsedX ? -1 : 1;
        }

        return -StringComparer.Ordinal.Compare(x, y);
    }

    internal static bool TryParse(string version, out SemVer parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(version))
            return false;

        var s = version.Trim();
        // Strip build metadata (+...)
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
            s = s[..plusIdx];

        string[]? prerelease = null;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            var prePart = s[(dashIdx + 1)..];
            if (prePart.Length == 0)
                return false;
            prerelease = prePart.Split('.');
            if (prerelease.Any(static p => p.Length == 0))
                return false;
            s = s[..dashIdx];
        }

        var coreParts = s.Split('.');
        if (coreParts.Length != 3)
            return false;

        if (!BigInteger.TryParse(coreParts[0], out var major) || major < 0 ||
            !BigInteger.TryParse(coreParts[1], out var minor) || minor < 0 ||
            !BigInteger.TryParse(coreParts[2], out var patch) || patch < 0)
        {
            return false;
        }

        parsed = new SemVer(major, minor, patch, prerelease);
        return true;
    }

    internal readonly struct SemVer : IComparable<SemVer>
    {
        public SemVer(BigInteger major, BigInteger minor, BigInteger patch, string[]? prerelease)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            Prerelease = prerelease;
        }

        public BigInteger Major { get; }
        public BigInteger Minor { get; }
        public BigInteger Patch { get; }
        public string[]? Prerelease { get; }

        public int CompareTo(SemVer other)
        {
            var cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;
            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;
            cmp = Patch.CompareTo(other.Patch);
            if (cmp != 0) return cmp;

            // Release > prerelease
            var thisHasPre = Prerelease is { Length: > 0 };
            var otherHasPre = other.Prerelease is { Length: > 0 };
            if (!thisHasPre && !otherHasPre) return 0;
            if (!thisHasPre) return 1;
            if (!otherHasPre) return -1;

            var minLen = Math.Min(Prerelease!.Length, other.Prerelease!.Length);
            for (var i = 0; i < minLen; i++)
            {
                var a = Prerelease[i];
                var b = other.Prerelease[i];
                if (string.Equals(a, b, StringComparison.Ordinal))
                    continue;

                BigInteger aNum = default;
                BigInteger bNum = default;
                var aIsNum = IsDigitsOnly(a) && BigInteger.TryParse(a, out aNum);
                var bIsNum = IsDigitsOnly(b) && BigInteger.TryParse(b, out bNum);

                if (aIsNum && bIsNum)
                    return aNum.CompareTo(bNum);

                // Numeric identifiers have lower precedence than non-numeric.
                if (aIsNum != bIsNum)
                    return aIsNum ? -1 : 1;

                return StringComparer.Ordinal.Compare(a, b);
            }

            return Prerelease.Length.CompareTo(other.Prerelease.Length);
        }

        private static bool IsDigitsOnly(string s)
        {
            foreach (var c in s)
            {
                if (c < '0' || c > '9')
                    return false;
            }
            return s.Length > 0;
        }
    }
}
