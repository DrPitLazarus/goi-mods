using System.Text.RegularExpressions;

namespace GoiModInstaller.Core.Services;

public static partial class VersionHelper
{
    [GeneratedRegex(@"^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex NumericVersionRegex();

    /// <summary>
    /// Extracts and normalizes a numeric version string to 3 components (Major.Minor.Build).
    /// Examples: "700" -> "700.0.0", "521.1" -> "521.1.0", "v0.3.0-beta" -> "0.3.0".
    /// </summary>
    public static bool TryNormalize(string? rawVersion, out string normalized, out Version parsedVersion)
    {
        normalized = string.Empty;
        parsedVersion = new Version(0, 0, 0);

        if (string.IsNullOrWhiteSpace(rawVersion))
            return false;

        var match = NumericVersionRegex().Match(rawVersion.Trim());
        if (!match.Success)
            return false;

        if (!int.TryParse(match.Groups[1].Value, out var major))
            return false;

        var minor = match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out var m) ? m : 0;
        var build = match.Groups[3].Success && int.TryParse(match.Groups[3].Value, out var b) ? b : 0;

        parsedVersion = new Version(major, minor, build);
        normalized = $"{major}.{minor}.{build}";
        return true;
    }

    /// <summary>
    /// Attempts to parse a GitHub tag matching the given prefix (case-insensitive).
    /// </summary>
    public static bool TryParseTagVersion(
        string? tagName,
        string tagPrefix,
        int? minMajorVersion,
        out string normalized,
        out Version parsedVersion)
    {
        normalized = string.Empty;
        parsedVersion = new Version(0, 0, 0);

        if (string.IsNullOrWhiteSpace(tagName) || string.IsNullOrWhiteSpace(tagPrefix))
            return false;

        if (!tagName.StartsWith(tagPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var versionPart = tagName[tagPrefix.Length..].Trim();
        if (!TryNormalize(versionPart, out normalized, out parsedVersion))
            return false;

        if (minMajorVersion.HasValue && parsedVersion.Major < minMajorVersion.Value)
            return false;

        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="currentVersion"/> is strictly older than <paramref name="latestVersion"/>.
    /// </summary>
    public static bool IsOutdated(string? currentVersion, string? latestVersion)
    {
        if (!TryNormalize(currentVersion, out _, out var vCurrent))
            return false;
        if (!TryNormalize(latestVersion, out _, out var vLatest))
            return false;

        return vCurrent.CompareTo(vLatest) < 0;
    }

    public static int Compare(string? left, string? right)
    {
        var hasLeft = TryNormalize(left, out _, out var vLeft);
        var hasRight = TryNormalize(right, out _, out var vRight);

        if (!hasLeft && !hasRight) return 0;
        if (!hasLeft) return -1;
        if (!hasRight) return 1;

        return vLeft.CompareTo(vRight);
    }
}
