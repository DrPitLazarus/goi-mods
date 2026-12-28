using System.Text.Json;
using GoiModInstaller.Core.Models;

namespace GoiModInstaller.Core.Services;

public sealed class InstallerSettingsStore
{
    private readonly string _settingsFilePath;

    public InstallerSettingsStore(string? settingsFilePath = null)
    {
        _settingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? Path.Combine(GetDefaultConfigDirectory(), "settings.json")
            : settingsFilePath;
    }

    public static string GetDefaultConfigDirectory()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
            appData = Path.GetTempPath();
        return Path.Combine(appData, "GoiModInstaller");
    }

    public InstallerSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
                return new InstallerSettings();

            var json = File.ReadAllText(_settingsFilePath);
            return JsonSerializer.Deserialize(json, InstallerJsonContext.Default.InstallerSettings)
                ?? new InstallerSettings();
        }
        catch
        {
            return new InstallerSettings();
        }
    }

    public void Save(InstallerSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(settings, InstallerJsonContext.Default.InstallerSettings);
            File.WriteAllText(_settingsFilePath, json);
        }
        catch
        {
            // Persisting settings is best-effort; do not crash the installer.
        }
    }
}
