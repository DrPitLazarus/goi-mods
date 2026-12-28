namespace GoiModInstaller.Core.Services;

public static class PathSafety
{
    /// <summary>
    /// Validates that a relative path from a manifest or zip archive cannot escape the target root directory.
    /// </summary>
    public static bool IsSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var normalized = relativePath.Replace('\\', '/').Trim();

        // Reject leading slashes, drive letters (e.g. C:), or UNC prefixes.
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            return false;

        if (Path.IsPathRooted(normalized))
            return false;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return false;

        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                return false;
        }

        return true;
    }

    /// <summary>
    /// Normalizes a forward- or backslash-separated relative path to the current OS path separators
    /// and resolves it safely inside <paramref name="rootDirectory"/>.
    /// Throws <see cref="InvalidOperationException"/> if the resolved path escapes the root.
    /// </summary>
    public static string CombineUnderRoot(string rootDirectory, string relativePath)
    {
        if (!IsSafeRelativePath(relativePath))
            throw new InvalidOperationException($"Unsafe relative path rejected: '{relativePath}'");

        var fullRoot = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootWithSep = fullRoot + Path.DirectorySeparatorChar;

        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var combined = Path.GetFullPath(Path.Combine([fullRoot, .. segments]));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!combined.StartsWith(rootWithSep, comparison))
            throw new InvalidOperationException($"Resolved path escapes root directory: '{relativePath}'");

        return combined;
    }

    /// <summary>
    /// Converts a slash-separated relative path to the current OS separator for display.
    /// </summary>
    public static string ToDisplayPath(string relativePath)
    {
        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return Path.Combine(segments);
    }
}
