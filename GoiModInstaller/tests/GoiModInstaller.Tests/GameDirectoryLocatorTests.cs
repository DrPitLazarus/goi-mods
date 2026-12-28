using GoiModInstaller.Core.Services;
using Xunit;

namespace GoiModInstaller.Tests;

public class GameDirectoryLocatorTests
{
    [Fact]
    public void ParseLibraryFoldersVdf_ParsesModernWindowsAndLinuxPaths()
    {
        const string vdf = """
        "libraryfolders"
        {
            "0"
            {
                "path"      "C:\\Program Files (x86)\\Steam"
                "label"     ""
            }
            "1"
            {
                "path"      "D:\\Games\\SteamLibrary"
                "label"     "Games"
            }
            "2"
            {
                "path"      "/run/media/mmcblk0p1"
                "label"     "SD Card"
            }
        }
        """;

        var paths = GameDirectoryLocator.ParseLibraryFoldersVdf(vdf);

        Assert.Equal(3, paths.Count);
        Assert.Equal(@"C:\Program Files (x86)\Steam", paths[0]);
        Assert.Equal(@"D:\Games\SteamLibrary", paths[1]);
        Assert.Equal("/run/media/mmcblk0p1", paths[2]);
    }

    [Fact]
    public void IsValidGameDirectory_ChecksForGameExecutable()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"goi_dir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.False(GameDirectoryLocator.IsValidGameDirectory(tempDir));

            File.WriteAllText(Path.Combine(tempDir, GameDirectoryLocator.GameExecutableName), "mock");
            Assert.True(GameDirectoryLocator.IsValidGameDirectory(tempDir));
            Assert.False(GameDirectoryLocator.IsNativeLinuxGameDirectory(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void IsNativeLinuxGameDirectory_DetectsLinuxBuildWithoutWindowsExe()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"goi_linux_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.False(GameDirectoryLocator.IsNativeLinuxGameDirectory(tempDir));

            File.WriteAllText(Path.Combine(tempDir, GameDirectoryLocator.NativeLinuxExecutable), "elf");
            Assert.True(GameDirectoryLocator.IsNativeLinuxGameDirectory(tempDir));
            Assert.False(GameDirectoryLocator.IsValidGameDirectory(tempDir));

            // Once Steam downloads the Windows Proton build, it becomes a valid game dir (no longer native-only).
            File.WriteAllText(Path.Combine(tempDir, GameDirectoryLocator.GameExecutableName), "pe");
            Assert.True(GameDirectoryLocator.IsValidGameDirectory(tempDir));
            Assert.False(GameDirectoryLocator.IsNativeLinuxGameDirectory(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void GetExactPathCasing_RestoresOnDiskCasingOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"GoiCaseTest_{Guid.NewGuid():N}");
        var nestedDir = Path.Combine(tempRoot, "SteamApps", "Common", "Guns of Icarus Online");
        Directory.CreateDirectory(nestedDir);

        try
        {
            var lowerInput = nestedDir.ToLowerInvariant();
            var resolved = GameDirectoryLocator.GetExactPathCasing(lowerInput);

            Assert.EndsWith(
                Path.Combine("SteamApps", "Common", "Guns of Icarus Online"),
                resolved,
                StringComparison.Ordinal);
            Assert.True(char.IsUpper(resolved[0]));
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }
}
