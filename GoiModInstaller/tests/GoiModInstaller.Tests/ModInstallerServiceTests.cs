using System.IO.Compression;
using GoiModInstaller.Core.Services;
using Xunit;

namespace GoiModInstaller.Tests;

public class ModInstallerServiceTests
{
    [Fact]
    public void ExtractZipSafely_NormalizesWindowsBackslashesAndOverwrites()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"goi_zip_{Guid.NewGuid():N}");
        var gameDir = Path.Combine(tempRoot, "game");
        var zipPath = Path.Combine(tempRoot, "mod.zip");
        Directory.CreateDirectory(gameDir);

        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                // Simulate a Windows MSBuild-created zip with backslash separators.
                var entry1 = zip.CreateEntry(@"BepInEx\plugins\BuffKit\BuffKit.dll");
                using (var writer = new StreamWriter(entry1.Open()))
                    writer.Write("new-dll-bytes");

                var entry2 = zip.CreateEntry("version.dll");
                using (var writer = new StreamWriter(entry2.Open()))
                    writer.Write("doorstop");
            }

            ModInstallerService.ExtractZipSafely(zipPath, gameDir);

            var extractedDll = Path.Combine(gameDir, "BepInEx", "plugins", "BuffKit", "BuffKit.dll");
            Assert.True(File.Exists(extractedDll));
            Assert.Equal("new-dll-bytes", File.ReadAllText(extractedDll));
            Assert.True(File.Exists(Path.Combine(gameDir, "version.dll")));
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void ExtractZipSafely_RejectsZipSlipTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"goi_slip_{Guid.NewGuid():N}");
        var gameDir = Path.Combine(tempRoot, "game");
        var zipPath = Path.Combine(tempRoot, "evil.zip");
        Directory.CreateDirectory(gameDir);

        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../../escaped.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("pwn");
            }

            Assert.Throws<InvalidOperationException>(() =>
                ModInstallerService.ExtractZipSafely(zipPath, gameDir));
            Assert.False(File.Exists(Path.Combine(tempRoot, "escaped.txt")));
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void UninstallFlows_KeepSettingsCleanAndBepInExWorkCorrectly()
    {
        var gameDir = Path.Combine(Path.GetTempPath(), $"goi_uninst_{Guid.NewGuid():N}");
        var customKit = ModCatalogService.BuiltInMods.First(m => m.Id == "customkit");

        try
        {
            var pluginDir = Path.Combine(gameDir, "BepInEx", "plugins", "CustomKit");
            var modelsDir = Path.Combine(pluginDir, "Models");
            var configDir = Path.Combine(gameDir, "BepInEx", "config");
            Directory.CreateDirectory(modelsDir);
            Directory.CreateDirectory(configDir);

            var dllPath = Path.Combine(pluginDir, "CustomKit.dll");
            var modelPath = Path.Combine(modelsDir, "avatar.glb");
            var cfgPath = Path.Combine(configDir, "CustomKit.cfg");
            var versionDll = Path.Combine(gameDir, "version.dll");
            var doorstopIni = Path.Combine(gameDir, "doorstop_config.ini");

            File.WriteAllText(dllPath, "dll");
            File.WriteAllText(modelPath, "glb");
            File.WriteAllText(cfgPath, "ClientAuthToken=secret");
            File.WriteAllText(versionDll, "loader");
            File.WriteAllText(doorstopIni, "[UnityDoorstop]");

            // 1. Uninstall Keep Settings -> removes DLL only, keeps Models + CustomKit.cfg.
            ModInstallerService.UninstallKeepSettings(gameDir, customKit);
            Assert.False(File.Exists(dllPath));
            Assert.True(File.Exists(modelPath));
            Assert.True(File.Exists(cfgPath));

            // 2. Clean Uninstall WITHOUT deleting external configs -> deletes plugin dir, keeps CustomKit.cfg.
            ModInstallerService.UninstallClean(gameDir, customKit, deleteExternalConfigs: false);
            Assert.False(Directory.Exists(pluginDir));
            Assert.True(File.Exists(cfgPath));

            // 3. Clean Uninstall WITH deleting external configs -> deletes CustomKit.cfg too.
            ModInstallerService.UninstallClean(gameDir, customKit, deleteExternalConfigs: true);
            Assert.False(File.Exists(cfgPath));

            // 4. Uninstall BepInEx -> removes BepInEx folder and root loader files.
            Assert.True(ModInstallerService.IsBepInExInstalled(gameDir));
            ModInstallerService.UninstallBepInEx(gameDir);
            Assert.False(ModInstallerService.IsBepInExInstalled(gameDir));
            Assert.False(Directory.Exists(Path.Combine(gameDir, "BepInEx")));
            Assert.False(File.Exists(versionDll));
            Assert.False(File.Exists(doorstopIni));
        }
        finally
        {
            if (Directory.Exists(gameDir))
                Directory.Delete(gameDir, true);
        }
    }

    [Fact]
    public void AssemblyVersionReader_ReadsRealManagedDllVersion()
    {
        // Read version from our own compiled GoiModInstaller.Core.dll via PEReader/MetadataReader.
        var coreDll = typeof(ModInstallerService).Assembly.Location;
        var version = AssemblyVersionReader.ReadNormalizedVersion(coreDll);

        Assert.NotNull(version);
        Assert.Matches(@"^\d+\.\d+\.\d+$", version);
    }
}
