using System.Text.Json;
using GoiModInstaller.Core.Models;

namespace GoiModInstaller.Core.Services;

public enum CatalogSource
{
    Remote,
    LocalCache,
    BuiltInFallback
}

public sealed record CatalogLoadResult(
    IReadOnlyList<ModDefinition> Mods,
    CatalogSource Source,
    string? Warning = null);

public sealed class ModCatalogService
{
    public const string DefaultManifestUrl =
        "https://raw.githubusercontent.com/DrPitLazarus/goi-mods/master/GoiModInstaller/mods.json";

    private readonly HttpClient _httpClient;
    private readonly string _manifestUrl;
    private readonly string _cacheFilePath;

    public ModCatalogService(
        HttpClient httpClient,
        string? manifestUrl = null,
        string? cacheFilePath = null)
    {
        _httpClient = httpClient;
        _manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl;
        _cacheFilePath = string.IsNullOrWhiteSpace(cacheFilePath)
            ? Path.Combine(InstallerSettingsStore.GetDefaultConfigDirectory(), "mods.cache.json")
            : cacheFilePath;
    }

    public static IReadOnlyList<ModDefinition> BuiltInMods { get; } =
    [
        new ModDefinition(
            Id: "buffkit",
            DisplayName: "BuffKit",
            Description: "Main GoI mod: QoL enhancements, loadout tools, gun/ship tooltips, and referee tools.",
            RepoOwner: "DrPitLazarus",
            RepoName: "buffkit",
            TagPrefix: "SCS",
            PluginRelativePath: "BepInEx/plugins/BuffKit/BuffKit.dll",
            PluginDirectoryRelativePath: "BepInEx/plugins/BuffKit",
            ExternalConfigRelativePaths: [],
            ConfigWarningNote: null,
            MinMajorVersion: 486,
            ReadmeUrl: "https://github.com/DrPitLazarus/buffkit#readme"),
        new ModDefinition(
            Id: "customkit",
            DisplayName: "CustomKit",
            Description: "Custom player models with automatic multiplayer sync.",
            RepoOwner: "DrPitLazarus",
            RepoName: "goi-mods",
            TagPrefix: "CustomKit@",
            PluginRelativePath: "BepInEx/plugins/CustomKit/CustomKit.dll",
            PluginDirectoryRelativePath: "BepInEx/plugins/CustomKit",
            ExternalConfigRelativePaths: ["BepInEx/config/CustomKit.cfg"],
            ConfigWarningNote: "CustomKit.cfg stores your ClientAuthToken for multiplayer model sync. Deleting it will require a token reset request to Pit to sync again.",
            ReadmeUrl: "https://github.com/DrPitLazarus/goi-mods/blob/master/CustomKit/README.md"),
        new ModDefinition(
            Id: "datakit",
            DisplayName: "DataKit",
            Description: "Collects and uploads world map, territory, and battle data in the background.",
            RepoOwner: "DrPitLazarus",
            RepoName: "goi-mods",
            TagPrefix: "DataKit@",
            PluginRelativePath: "BepInEx/plugins/DataKit/DataKit.dll",
            PluginDirectoryRelativePath: "BepInEx/plugins/DataKit",
            ExternalConfigRelativePaths: [],
            ReadmeUrl: "https://github.com/DrPitLazarus/goi-mods/blob/master/DataKit/README.md")
    ];

    public async Task<CatalogLoadResult> LoadCatalogAsync(CancellationToken cancellationToken = default)
    {
        // 1. Try remote mods.json first.
        try
        {
            using var response = await _httpClient.GetAsync(_manifestUrl, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var parsed = ParseAndValidateManifest(json);
                if (parsed.Count > 0)
                {
                    TryWriteCache(json);
                    return new CatalogLoadResult(parsed, CatalogSource.Remote);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to local cache / built-in defaults.
        }

        // 2. Try locally cached manifest.
        try
        {
            if (File.Exists(_cacheFilePath))
            {
                var cachedJson = await File.ReadAllTextAsync(_cacheFilePath, cancellationToken);
                var parsed = ParseAndValidateManifest(cachedJson);
                if (parsed.Count > 0)
                {
                    return new CatalogLoadResult(
                        parsed,
                        CatalogSource.LocalCache,
                        "Using cached mod list (could not fetch remote mods.json).");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to built-in defaults.
        }

        // 3. Built-in fallback.
        return new CatalogLoadResult(
            BuiltInMods,
            CatalogSource.BuiltInFallback);
    }

    public static IReadOnlyList<ModDefinition> ParseAndValidateManifest(string json)
    {
        var manifest = JsonSerializer.Deserialize(json, InstallerJsonContext.Default.ModManifestDto);
        if (manifest?.Mods is null || manifest.Mods.Count == 0)
            return [];

        var validMods = new List<ModDefinition>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.Mods)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) ||
                string.IsNullOrWhiteSpace(entry.DisplayName) ||
                string.IsNullOrWhiteSpace(entry.RepoOwner) ||
                string.IsNullOrWhiteSpace(entry.RepoName) ||
                string.IsNullOrWhiteSpace(entry.TagPrefix))
            {
                continue;
            }

            if (!seenIds.Add(entry.Id.Trim()))
                continue;

            if (!PathSafety.IsSafeRelativePath(entry.PluginRelativePath) ||
                !PathSafety.IsSafeRelativePath(entry.PluginDirectoryRelativePath))
            {
                continue;
            }

            var safeConfigs = new List<string>();
            var hasUnsafeConfig = false;
            if (entry.ExternalConfigRelativePaths is not null)
            {
                foreach (var cfgPath in entry.ExternalConfigRelativePaths)
                {
                    if (!PathSafety.IsSafeRelativePath(cfgPath))
                    {
                        hasUnsafeConfig = true;
                        break;
                    }
                    safeConfigs.Add(cfgPath.Replace('\\', '/'));
                }
            }

            if (hasUnsafeConfig)
                continue;

            string? safeReadmeUrl = null;
            if (!string.IsNullOrWhiteSpace(entry.ReadmeUrl) &&
                Uri.TryCreate(entry.ReadmeUrl.Trim(), UriKind.Absolute, out var readmeUri) &&
                (readmeUri.Scheme == Uri.UriSchemeHttp || readmeUri.Scheme == Uri.UriSchemeHttps))
            {
                safeReadmeUrl = readmeUri.AbsoluteUri;
            }

            validMods.Add(new ModDefinition(
                Id: entry.Id.Trim(),
                DisplayName: entry.DisplayName.Trim(),
                Description: entry.Description?.Trim() ?? string.Empty,
                RepoOwner: entry.RepoOwner.Trim(),
                RepoName: entry.RepoName.Trim(),
                TagPrefix: entry.TagPrefix,
                PluginRelativePath: entry.PluginRelativePath.Replace('\\', '/'),
                PluginDirectoryRelativePath: entry.PluginDirectoryRelativePath.Replace('\\', '/'),
                ExternalConfigRelativePaths: safeConfigs,
                ConfigWarningNote: string.IsNullOrWhiteSpace(entry.ConfigWarningNote) ? null : entry.ConfigWarningNote.Trim(),
                MinMajorVersion: entry.MinMajorVersion,
                ReadmeUrl: safeReadmeUrl));
        }

        return validMods;
    }

    private void TryWriteCache(string json)
    {
        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_cacheFilePath, json);
        }
        catch
        {
            // Cache persistence is best-effort.
        }
    }
}
