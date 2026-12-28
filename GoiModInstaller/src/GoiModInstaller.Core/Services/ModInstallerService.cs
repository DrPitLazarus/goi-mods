using System.IO.Compression;
using GoiModInstaller.Core.Models;

namespace GoiModInstaller.Core.Services;

public sealed class ModInstallerService
{
    private static readonly string[] BepInExRootFiles =
    [
        "version.dll",
        "winhttp.dll",
        "doorstop_config.ini",
        "changelog.txt",
        ".doorstop_version"
    ];

    private readonly HttpClient _httpClient;

    public ModInstallerService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public static ModInstallState InspectModState(string gameDirectory, ModDefinition mod)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return new ModInstallState(false, false, null, []);
        }

        var pluginFullPath = PathSafety.CombineUnderRoot(gameDirectory, mod.PluginRelativePath);
        var pluginDirFullPath = PathSafety.CombineUnderRoot(gameDirectory, mod.PluginDirectoryRelativePath);

        var filePresent = File.Exists(pluginFullPath);
        var dirPresent = Directory.Exists(pluginDirFullPath);
        var installedVersion = filePresent ? AssemblyVersionReader.ReadNormalizedVersion(pluginFullPath) : null;

        var presentConfigs = new List<string>();
        foreach (var relConfig in mod.ExternalConfigRelativePaths)
        {
            var fullCfg = PathSafety.CombineUnderRoot(gameDirectory, relConfig);
            if (File.Exists(fullCfg))
                presentConfigs.Add(relConfig);
        }

        return new ModInstallState(filePresent, dirPresent, installedVersion, presentConfigs);
    }

    public static bool IsBepInExInstalled(string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            return false;

        if (Directory.Exists(Path.Combine(gameDirectory, "BepInEx")))
            return true;

        foreach (var rootFile in BepInExRootFiles)
        {
            if (File.Exists(Path.Combine(gameDirectory, rootFile)))
                return true;
        }

        return false;
    }

    public async Task InstallModAsync(
        string gameDirectory,
        ModDefinition mod,
        ModRelease release,
        IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory does not exist: {gameDirectory}");

        var tempZipPath = Path.Combine(Path.GetTempPath(), $"goimod_{mod.Id}_{Guid.NewGuid():N}.zip");
        try
        {
            progress?.Report(new InstallProgress($"Downloading {mod.DisplayName} {release.DisplayVersion}...", 0));

            using (var response = await _httpClient.GetAsync(
                       release.DownloadUrl,
                       HttpCompletionOption.ResponseHeadersRead,
                       cancellationToken))
            {
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? (release.AssetSizeBytes > 0 ? release.AssetSizeBytes : null);
                await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileStream = new FileStream(
                    tempZipPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true);

                var buffer = new byte[81920];
                long downloaded = 0;
                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    downloaded += bytesRead;

                    double? percent = totalBytes is > 0
                        ? Math.Clamp(downloaded * 100.0 / totalBytes.Value, 0, 100)
                        : null;

                    progress?.Report(new InstallProgress(
                        $"Downloading {mod.DisplayName} {release.DisplayVersion}...",
                        percent,
                        downloaded,
                        totalBytes));
                }
            }

            progress?.Report(new InstallProgress($"Extracting {mod.DisplayName} {release.DisplayVersion}...", null));
            ExtractZipSafely(tempZipPath, gameDirectory);
            progress?.Report(new InstallProgress($"Installed {mod.DisplayName} {release.DisplayVersion}.", 100));
        }
        finally
        {
            try
            {
                if (File.Exists(tempZipPath))
                    File.Delete(tempZipPath);
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    /// <summary>
    /// Extracts a zip archive to <paramref name="destinationDirectory"/> with cross-platform path
    /// normalization (Windows backslashes -> current OS separator) and Zip Slip protection.
    /// </summary>
    public static void ExtractZipSafely(string zipFilePath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);

        using var archive = ZipFile.OpenRead(zipFilePath);
        foreach (var entry in archive.Entries)
        {
            var normalizedEntryName = entry.FullName.Replace('\\', '/');

            // Skip explicit directory entries.
            if (string.IsNullOrWhiteSpace(normalizedEntryName) || normalizedEntryName.EndsWith('/'))
                continue;

            var destinationPath = PathSafety.CombineUnderRoot(destinationDirectory, normalizedEntryName);
            var parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    public static void UninstallKeepSettings(string gameDirectory, ModDefinition mod)
    {
        var pluginFullPath = PathSafety.CombineUnderRoot(gameDirectory, mod.PluginRelativePath);
        if (File.Exists(pluginFullPath))
            File.Delete(pluginFullPath);
    }

    public static void UninstallClean(string gameDirectory, ModDefinition mod, bool deleteExternalConfigs)
    {
        var pluginDirFullPath = PathSafety.CombineUnderRoot(gameDirectory, mod.PluginDirectoryRelativePath);
        if (Directory.Exists(pluginDirFullPath))
            Directory.Delete(pluginDirFullPath, recursive: true);

        if (deleteExternalConfigs)
        {
            foreach (var relConfig in mod.ExternalConfigRelativePaths)
            {
                var fullCfg = PathSafety.CombineUnderRoot(gameDirectory, relConfig);
                if (File.Exists(fullCfg))
                    File.Delete(fullCfg);
            }
        }
    }

    public static void UninstallBepInEx(string gameDirectory)
    {
        var bepInExDir = PathSafety.CombineUnderRoot(gameDirectory, "BepInEx");
        if (Directory.Exists(bepInExDir))
            Directory.Delete(bepInExDir, recursive: true);

        foreach (var rootFile in BepInExRootFiles)
        {
            var fullPath = PathSafety.CombineUnderRoot(gameDirectory, rootFile);
            if (File.Exists(fullPath))
                File.Delete(fullPath);
        }
    }
}
