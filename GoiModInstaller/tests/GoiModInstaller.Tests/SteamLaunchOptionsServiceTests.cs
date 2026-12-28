using GoiModInstaller.Core.Services;
using Xunit;

namespace GoiModInstaller.Tests;

public class SteamLaunchOptionsServiceTests
{
    private const string SampleVdfWithoutLaunchOptions = """
    "UserLocalConfigStore"
    {
    	"Software"
    	{
    		"Valve"
    		{
    			"Steam"
    			{
    				"apps"
    				{
    					"209080"
    					{
    						"LastPlayed"		"1735000000"
    					}
    				}
    			}
    		}
    	}
    }
    """;

    [Theory]
    [InlineData("WINEDLLOVERRIDES=\"version=n,b\" %command%", true)]
    [InlineData("WINEDLLOVERRIDES=\"dinput8=n,b;version=n,b\" mangohud %command%", true)]
    [InlineData("WINEDLLOVERRIDES=version=n %command%", true)]
    [InlineData("mangohud %command%", false)]
    [InlineData("WINEDLLOVERRIDES=\"dinput8=n,b\" %command%", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void HasVersionDllOverride_DetectsCorrectly(string? input, bool expected)
    {
        Assert.Equal(expected, SteamLaunchOptionsService.HasVersionDllOverride(input));
    }

    [Theory]
    [InlineData(null, "WINEDLLOVERRIDES=\"version=n,b\" %command%")]
    [InlineData("", "WINEDLLOVERRIDES=\"version=n,b\" %command%")]
    [InlineData("mangohud %command%", "WINEDLLOVERRIDES=\"version=n,b\" mangohud %command%")]
    [InlineData("WINEDLLOVERRIDES=\"dinput8=n,b\" %command%", "WINEDLLOVERRIDES=\"dinput8=n,b;version=n,b\" %command%")]
    [InlineData("-popupwindow", "WINEDLLOVERRIDES=\"version=n,b\" %command% -popupwindow")]
    [InlineData("WINEDLLOVERRIDES=\"version=n,b\" %command%", "WINEDLLOVERRIDES=\"version=n,b\" %command%")]
    public void MergeVersionDllOverride_PreservesExistingUserOptions(string? existing, string expected)
    {
        Assert.Equal(expected, SteamLaunchOptionsService.MergeVersionDllOverride(existing));
    }

    [Fact]
    public void SetLaunchOptionsInVdf_InsertsKeyWhenAppExistsWithoutLaunchOptions()
    {
        var updated = SteamLaunchOptionsService.SetLaunchOptionsInVdf(
            SampleVdfWithoutLaunchOptions,
            SteamLaunchOptionsService.GoiOnlineAppId);

        var readBack = SteamLaunchOptionsService.ReadLaunchOptions(updated, SteamLaunchOptionsService.GoiOnlineAppId);
        Assert.Equal("WINEDLLOVERRIDES=\"version=n,b\" %command%", readBack);
        Assert.True(SteamLaunchOptionsService.HasVersionDllOverride(readBack));
        Assert.Contains("\"LastPlayed\"\t\t\"1735000000\"", updated);
    }

    [Fact]
    public void SetLaunchOptionsInVdf_MergesExistingLaunchOptionsInPlace()
    {
        const string vdfWithMangoHud = """
        "UserLocalConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"apps"
        				{
        					"209080"
        					{
        						"LaunchOptions"		"mangohud %command%"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        var updated = SteamLaunchOptionsService.SetLaunchOptionsInVdf(
            vdfWithMangoHud,
            SteamLaunchOptionsService.GoiOnlineAppId);

        var readBack = SteamLaunchOptionsService.ReadLaunchOptions(updated, SteamLaunchOptionsService.GoiOnlineAppId);
        Assert.Equal("WINEDLLOVERRIDES=\"version=n,b\" mangohud %command%", readBack);

        // Second call is idempotent.
        var updatedAgain = SteamLaunchOptionsService.SetLaunchOptionsInVdf(
            updated,
            SteamLaunchOptionsService.GoiOnlineAppId);
        Assert.Equal(updated, updatedAgain);
    }

    [Fact]
    public void SetLaunchOptionsInVdf_InsertsNewAppBlockWhenAppMissing()
    {
        const string vdfWithoutApp = """
        "UserLocalConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"apps"
        				{
        					"440"
        					{
        						"LastPlayed"		"1700000000"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        var updated = SteamLaunchOptionsService.SetLaunchOptionsInVdf(
            vdfWithoutApp,
            SteamLaunchOptionsService.GoiOnlineAppId);

        var readBack = SteamLaunchOptionsService.ReadLaunchOptions(updated, SteamLaunchOptionsService.GoiOnlineAppId);
        Assert.Equal("WINEDLLOVERRIDES=\"version=n,b\" %command%", readBack);
        Assert.Contains("\"440\"", updated);
    }

    [Fact]
    public void CheckStatusAndApplyToSteamConfigs_EndToEndWithBackup()
    {
        const string sampleConfigVdf = """
        "InstallConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"CompatToolMapping"
        				{
        					"0"
        					{
        						"name"		"proton_9"
        						"config"		""
        						"priority"		"75"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        var tempSteam = Path.Combine(Path.GetTempPath(), $"goi_steam_{Guid.NewGuid():N}");
        var userConfigDir = Path.Combine(tempSteam, "userdata", "12345678", "config");
        var steamConfigDir = Path.Combine(tempSteam, "config");
        Directory.CreateDirectory(userConfigDir);
        Directory.CreateDirectory(steamConfigDir);

        var localVdfPath = Path.Combine(userConfigDir, "localconfig.vdf");
        var globalVdfPath = Path.Combine(steamConfigDir, "config.vdf");
        File.WriteAllText(localVdfPath, SampleVdfWithoutLaunchOptions);
        File.WriteAllText(globalVdfPath, sampleConfigVdf);

        try
        {
            var before = SteamLaunchOptionsService.CheckStatus(steamRootsOverride: [tempSteam]);
            Assert.Equal(SteamLaunchOptionState.NotConfigured, before.State);
            Assert.False(before.IsLaunchOptionConfigured);
            Assert.False(before.IsProtonConfigured);
            Assert.Single(before.UnconfiguredFiles);
            Assert.Single(before.UnconfiguredProtonFiles);
            Assert.Equal([SteamLaunchOptionsService.GoiOnlineAppId], before.TargetAppIds);

            var apply = SteamLaunchOptionsService.ApplyToSteamConfigs(
                before.UnconfiguredFiles,
                before.UnconfiguredProtonFiles,
                before.TargetAppIds,
                skipSteamRunningCheck: true);
            Assert.True(apply.Success);
            Assert.Equal(2, apply.UpdatedFileCount);
            Assert.True(File.Exists(localVdfPath + ".goimodinstaller.bak"));
            Assert.True(File.Exists(globalVdfPath + ".goimodinstaller.bak"));

            var after = SteamLaunchOptionsService.CheckStatus(steamRootsOverride: [tempSteam]);
            Assert.Equal(SteamLaunchOptionState.Configured, after.State);
            Assert.True(after.IsLaunchOptionConfigured);
            Assert.True(after.IsProtonConfigured);
            Assert.Equal("proton_9", after.DetectedProtonTool);
        }
        finally
        {
            Directory.Delete(tempSteam, true);
        }
    }

    [Fact]
    public void SetProtonCompatToolInConfigVdf_CreatesCompatToolMappingAndFallsBackToExperimental()
    {
        const string minimalConfigVdf = """
        "InstallConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"AutoUpdateWindowEnabled"		"0"
        			}
        		}
        	}
        }
        """;

        var updated = SteamLaunchOptionsService.SetProtonCompatToolInConfigVdf(
            minimalConfigVdf,
            SteamLaunchOptionsService.GoiOnlineAppId);

        var tool = SteamLaunchOptionsService.ReadProtonCompatTool(updated, SteamLaunchOptionsService.GoiOnlineAppId);
        Assert.Equal(SteamLaunchOptionsService.DefaultProtonToolName, tool);
        Assert.Contains("\"AutoUpdateWindowEnabled\"\t\t\"0\"", updated);
    }

    [Fact]
    public void SetProtonCompatToolInConfigVdf_PreservesExistingCustomProtonVersion()
    {
        const string customProtonVdf = """
        "InstallConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"CompatToolMapping"
        				{
        					"209080"
        					{
        						"name"		"GE-Proton9-20"
        						"config"		""
        						"priority"		"250"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        var updated = SteamLaunchOptionsService.SetProtonCompatToolInConfigVdf(
            customProtonVdf,
            SteamLaunchOptionsService.GoiOnlineAppId);

        Assert.Equal(customProtonVdf, updated);
        Assert.Equal("GE-Proton9-20", SteamLaunchOptionsService.ReadProtonCompatTool(updated, SteamLaunchOptionsService.GoiOnlineAppId));
    }

    [Fact]
    public void SetProtonCompatToolInConfigVdf_ReplacesEmptyOrNativeRuntime()
    {
        const string nativeRuntimeVdf = """
        "InstallConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"CompatToolMapping"
        				{
        					"209080"
        					{
        						"name"		"SteamLinuxRuntime_sniper"
        						"config"		""
        						"priority"		"250"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        var updated = SteamLaunchOptionsService.SetProtonCompatToolInConfigVdf(
            nativeRuntimeVdf,
            SteamLaunchOptionsService.GoiOnlineAppId,
            "proton_9");

        Assert.Equal("proton_9", SteamLaunchOptionsService.ReadProtonCompatTool(updated, SteamLaunchOptionsService.GoiOnlineAppId));
    }

    [Fact]
    public void AllianceOnlyInstallation_DetectsAndConfiguresApp608800InBothVdfs()
    {
        const string allianceLocalVdf = """
        "UserLocalConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"apps"
        				{
        					"608800"
        					{
        						"LastPlayed"		"1735000000"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        const string globalConfigVdf = """
        "InstallConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"CompatToolMapping"
        				{
        					"0"
        					{
        						"name"		"proton_9"
        						"config"		""
        						"priority"		"75"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        var tempSteam = Path.Combine(Path.GetTempPath(), $"goi_alliance_{Guid.NewGuid():N}");
        var steamApps = Path.Combine(tempSteam, "steamapps");
        var gameDir = Path.Combine(steamApps, "common", "Guns of Icarus Online");
        var userConfigDir = Path.Combine(tempSteam, "userdata", "99999", "config");
        var steamConfigDir = Path.Combine(tempSteam, "config");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(userConfigDir);
        Directory.CreateDirectory(steamConfigDir);

        File.WriteAllText(Path.Combine(steamApps, "appmanifest_608800.acf"), "\"AppState\" {}");
        var localVdfPath = Path.Combine(userConfigDir, "localconfig.vdf");
        var globalVdfPath = Path.Combine(steamConfigDir, "config.vdf");
        File.WriteAllText(localVdfPath, allianceLocalVdf);
        File.WriteAllText(globalVdfPath, globalConfigVdf);

        try
        {
            var before = SteamLaunchOptionsService.CheckStatus(gameDir, [tempSteam]);
            Assert.Equal([SteamLaunchOptionsService.GoiAllianceAppId], before.TargetAppIds);
            Assert.Equal(SteamLaunchOptionState.NotConfigured, before.State);

            var apply = SteamLaunchOptionsService.ApplyToSteamConfigs(
                before.UnconfiguredFiles,
                before.UnconfiguredProtonFiles,
                before.TargetAppIds,
                skipSteamRunningCheck: true);
            Assert.True(apply.Success);
            Assert.Equal(2, apply.UpdatedFileCount);

            var after = SteamLaunchOptionsService.CheckStatus(gameDir, [tempSteam]);
            Assert.Equal(SteamLaunchOptionState.Configured, after.State);
            Assert.Equal("proton_9", after.DetectedProtonTool);

            // Verify 608800 was written to both files and 209080 was NOT needlessly added.
            var updatedLocal = File.ReadAllText(localVdfPath);
            var updatedGlobal = File.ReadAllText(globalVdfPath);
            Assert.True(SteamLaunchOptionsService.HasVersionDllOverride(
                SteamLaunchOptionsService.ReadLaunchOptions(updatedLocal, SteamLaunchOptionsService.GoiAllianceAppId)));
            Assert.Equal("proton_9",
                SteamLaunchOptionsService.ReadProtonCompatTool(updatedGlobal, SteamLaunchOptionsService.GoiAllianceAppId));
            Assert.False(SteamLaunchOptionsService.HasAppBlock(updatedLocal, SteamLaunchOptionsService.GoiOnlineAppId));
        }
        finally
        {
            Directory.Delete(tempSteam, true);
        }
    }

    [Fact]
    public void BothOnlineAndAllianceInstalled_DetectsAndConfiguresBothAppIds()
    {
        var tempSteam = Path.Combine(Path.GetTempPath(), $"goi_both_{Guid.NewGuid():N}");
        var steamApps = Path.Combine(tempSteam, "steamapps");
        var gameDir = Path.Combine(steamApps, "common", "Guns of Icarus Online");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_209080.acf"), "\"AppState\" {}");
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_608800.acf"), "\"AppState\" {}");

        try
        {
            var targets = SteamLaunchOptionsService.ResolveTargetAppIds(gameDir);
            Assert.Equal(
                [SteamLaunchOptionsService.GoiOnlineAppId, SteamLaunchOptionsService.GoiAllianceAppId],
                targets);
        }
        finally
        {
            Directory.Delete(tempSteam, true);
        }
    }

    [Fact]
    public void MultiAccountSteam_IgnoresAltAccountWithoutGoiAppWhenMainAccountIsConfigured()
    {
        const string configuredMainVdf = """
        "UserLocalConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"apps"
        				{
        					"209080"
        					{
        						"LaunchOptions"		"WINEDLLOVERRIDES=\"version=n,b\" %command%"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        const string altAccountWithoutGoiVdf = """
        "UserLocalConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"apps"
        				{
        					"440"
        					{
        						"LastPlayed"		"1700000000"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        const string configuredGlobalVdf = """
        "InstallConfigStore"
        {
        	"Software"
        	{
        		"Valve"
        		{
        			"Steam"
        			{
        				"CompatToolMapping"
        				{
        					"209080"
        					{
        						"name"		"proton_9"
        						"config"		""
        						"priority"		"250"
        					}
        				}
        			}
        		}
        	}
        }
        """;

        var tempSteam = Path.Combine(Path.GetTempPath(), $"goi_multi_{Guid.NewGuid():N}");
        var mainDir = Path.Combine(tempSteam, "userdata", "11111", "config");
        var altDir = Path.Combine(tempSteam, "userdata", "22222", "config");
        var steamConfigDir = Path.Combine(tempSteam, "config");
        Directory.CreateDirectory(mainDir);
        Directory.CreateDirectory(altDir);
        Directory.CreateDirectory(steamConfigDir);

        File.WriteAllText(Path.Combine(mainDir, "localconfig.vdf"), configuredMainVdf);
        File.WriteAllText(Path.Combine(altDir, "localconfig.vdf"), altAccountWithoutGoiVdf);
        File.WriteAllText(Path.Combine(steamConfigDir, "config.vdf"), configuredGlobalVdf);

        try
        {
            var status = SteamLaunchOptionsService.CheckStatus(steamRootsOverride: [tempSteam]);
            Assert.Equal(SteamLaunchOptionState.Configured, status.State);
            Assert.True(status.IsLaunchOptionConfigured);
            Assert.True(status.IsProtonConfigured);
            Assert.Empty(status.UnconfiguredFiles);
        }
        finally
        {
            Directory.Delete(tempSteam, true);
        }
    }
}
