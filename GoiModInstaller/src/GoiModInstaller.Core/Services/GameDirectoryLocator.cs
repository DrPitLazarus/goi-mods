using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace GoiModInstaller.Core.Services;

public static partial class GameDirectoryLocator
{
    public const string GameExecutableName = "GunsOfIcarusOnline.exe";
    public const string NativeLinuxExecutable = "GunsOfIcarusOnline";
    public const string NativeLinuxExecutable32 = "GunsOfIcarusOnline.x86";
    public const string NativeLinuxExecutable64 = "GunsOfIcarusOnline.x86_64";
    public const string GameFolderName = "Guns of Icarus Online";

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex VdfPathRegex();

    [GeneratedRegex("\"\\d+\"\\s+\"([^\"]+)\"")]
    private static partial Regex LegacyVdfLibraryRegex();

    public static bool IsValidGameDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return false;

        return File.Exists(Path.Combine(directoryPath, GameExecutableName));
    }

    /// <summary>
    /// Returns true if the directory contains the native Linux build (without GunsOfIcarusOnline.exe),
    /// indicating Steam has not switched the game to the Windows/Proton depot yet.
    /// </summary>
    public static bool IsNativeLinuxGameDirectory(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return false;

        if (File.Exists(Path.Combine(directoryPath, GameExecutableName)))
            return false;

        return File.Exists(Path.Combine(directoryPath, NativeLinuxExecutable)) ||
               File.Exists(Path.Combine(directoryPath, NativeLinuxExecutable32)) ||
               File.Exists(Path.Combine(directoryPath, NativeLinuxExecutable64));
    }

    public static string? DetectNativeLinuxGameDirectory(string? savedDirectory = null)
    {
        if (IsNativeLinuxGameDirectory(savedDirectory))
            return Path.GetFullPath(savedDirectory!);

        foreach (var candidate in EnumerateCandidateGameDirectories())
        {
            if (IsNativeLinuxGameDirectory(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary>
    /// Attempts to find a valid Guns of Icarus Online installation directory by checking
    /// a saved path first, then scanning Steam roots and Steam libraryfolders.vdf files.
    /// </summary>
    public static string? DetectGameDirectory(string? savedDirectory = null)
    {
        if (IsValidGameDirectory(savedDirectory))
            return GetExactPathCasing(savedDirectory!);

        foreach (var candidate in EnumerateCandidateGameDirectories())
        {
            if (IsValidGameDirectory(candidate))
                return GetExactPathCasing(candidate);
        }

        return null;
    }

    /// <summary>
    /// Resolves the true on-disk casing of an existing path (helpful on Windows where Steam's
    /// registry SteamPath is stored in lowercase, e.g. "c:\program files (x86)\steam").
    /// </summary>
    public static string GetExactPathCasing(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        var fullPath = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
            return fullPath;

        if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
            return fullPath;

        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                return fullPath;

            // Uppercase drive letter (e.g. "c:\" -> "C:\").
            var current = root.Length >= 2 && root[1] == ':'
                ? char.ToUpperInvariant(root[0]) + root[1..]
                : root;

            var remainder = fullPath[root.Length..];
            var segments = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            foreach (var segment in segments)
            {
                var match = Directory.EnumerateFileSystemEntries(current, segment).FirstOrDefault();
                current = match ?? Path.Combine(current, segment);
            }

            return current;
        }
        catch
        {
            return fullPath;
        }
    }

    public static IEnumerable<string> EnumerateCandidateGameDirectories()
    {
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var steamRoot in GetPlatformSteamRoots())
        {
            if (string.IsNullOrWhiteSpace(steamRoot))
                continue;

            var directGameDir = Path.Combine(steamRoot, "steamapps", "common", GameFolderName);
            if (seen.Add(directGameDir))
                yield return directGameDir;

            var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdfPath))
                continue;

            string vdfContent;
            try
            {
                vdfContent = File.ReadAllText(vdfPath);
            }
            catch
            {
                continue;
            }

            foreach (var libraryRoot in ParseLibraryFoldersVdf(vdfContent))
            {
                var libGameDir = Path.Combine(libraryRoot, "steamapps", "common", GameFolderName);
                if (seen.Add(libGameDir))
                    yield return libGameDir;
            }
        }
    }

    /// <summary>
    /// Parses Steam's libraryfolders.vdf (both modern "path" entries and legacy numeric key entries).
    /// </summary>
    public static IReadOnlyList<string> ParseLibraryFoldersVdf(string vdfContent)
    {
        if (string.IsNullOrWhiteSpace(vdfContent))
            return [];

        var results = new List<string>();
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (Match match in VdfPathRegex().Matches(vdfContent))
        {
            var raw = UnescapeVdfPath(match.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(raw) && seen.Add(raw))
                results.Add(raw);
        }

        // Legacy Steam VDF format: "1" "D:\\SteamLibrary"
        if (results.Count == 0)
        {
            foreach (Match match in LegacyVdfLibraryRegex().Matches(vdfContent))
            {
                var raw = UnescapeVdfPath(match.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(raw) && (raw.Contains('/') || raw.Contains('\\')) && seen.Add(raw))
                    results.Add(raw);
            }
        }

        return results;
    }

    private static string UnescapeVdfPath(string raw) => raw.Replace(@"\\", @"\").Trim();

    public static IEnumerable<string> GetPlatformSteamRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            var hkcuPath = TryReadWindowsRegistryString(HKEY_CURRENT_USER, @"Software\Valve\Steam", "SteamPath");
            if (!string.IsNullOrWhiteSpace(hkcuPath))
                yield return hkcuPath.Replace('/', '\\');

            var hklmPath = TryReadWindowsRegistryString(HKEY_LOCAL_MACHINE, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            if (!string.IsNullOrWhiteSpace(hklmPath))
                yield return hklmPath;

            yield return @"C:\Program Files (x86)\Steam";
            yield return @"C:\Program Files\Steam";
            yield break;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            yield break;

        if (OperatingSystem.IsLinux())
        {
            yield return Path.Combine(home, ".local", "share", "Steam");
            yield return Path.Combine(home, ".steam", "steam");
            yield return Path.Combine(home, ".steam", "debian-installation");
            yield return Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam");
            yield break;
        }

        if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(home, "Library", "Application Support", "Steam");
        }
    }

    private static readonly nint HKEY_CURRENT_USER = unchecked((nint)0x80000001);
    private static readonly nint HKEY_LOCAL_MACHINE = unchecked((nint)0x80000002);
    private const uint RRF_RT_REG_SZ = 0x00000002;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegGetValueW")]
    private static extern int RegGetValueW(
        nint hkey,
        string lpSubKey,
        string lpValue,
        uint dwFlags,
        out uint pdwType,
        char[]? pvData,
        ref uint pcbData);

    private static string? TryReadWindowsRegistryString(nint rootKey, string subKey, string valueName)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            uint sizeBytes = 0;
            var status = RegGetValueW(rootKey, subKey, valueName, RRF_RT_REG_SZ, out _, null, ref sizeBytes);
            if (status != 0 || sizeBytes == 0)
                return null;

            var buffer = new char[sizeBytes / 2];
            status = RegGetValueW(rootKey, subKey, valueName, RRF_RT_REG_SZ, out _, buffer, ref sizeBytes);
            if (status != 0)
                return null;

            return new string(buffer).TrimEnd('\0');
        }
        catch
        {
            return null;
        }
    }
}
