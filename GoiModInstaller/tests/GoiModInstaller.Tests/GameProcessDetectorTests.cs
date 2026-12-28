using GoiModInstaller.Core.Services;
using Xunit;

namespace GoiModInstaller.Tests;

public class GameProcessDetectorTests
{
    [Theory]
    [InlineData("/usr/bin/wine64-preloader\0Z:\\home\\user\\.local\\share\\Steam\\steamapps\\common\\Guns of Icarus Online\\GunsOfIcarusOnline.exe\0-fullscreen", true)]
    [InlineData("/home/user/.local/share/Steam/steamapps/common/Guns of Icarus Online/GunsOfIcarusOnline\0", true)]
    [InlineData("/home/user/Games/GunsOfIcarusOnline.x86_64\0", true)]
    [InlineData("/usr/bin/bash\0-c\0ls /tmp/GunsOfIcarusOnline_backup\0", false)]
    [InlineData("/usr/bin/vim\0GunsOfIcarusOnline_notes.txt\0", false)]
    [InlineData("/home/user/GunsOfIcarusOnline_mods/GoiModInstaller\0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsGameCmdline_MatchesOnlyActualGameExecutables(string? cmdline, bool expected)
    {
        Assert.Equal(expected, GameProcessDetector.IsGameCmdline(cmdline));
    }
}
