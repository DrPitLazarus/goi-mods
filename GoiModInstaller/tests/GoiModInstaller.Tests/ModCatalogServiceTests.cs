using System.Net;
using System.Text;
using GoiModInstaller.Core.Services;
using Xunit;

namespace GoiModInstaller.Tests;

public class ModCatalogServiceTests
{
    [Fact]
    public async Task LoadCatalogAsync_LoadsRemoteManifestAndWritesCache()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"goi_cat_{Guid.NewGuid():N}");
        var cachePath = Path.Combine(tempDir, "mods.cache.json");
        try
        {
            const string remoteJson = """
            {
              "schemaVersion": 1,
              "mods": [
                {
                  "id": "buffkit",
                  "displayName": "BuffKit",
                  "description": "Main mod",
                  "repoOwner": "DrPitLazarus",
                  "repoName": "buffkit",
                  "tagPrefix": "SCS",
                  "pluginRelativePath": "BepInEx/plugins/BuffKit/BuffKit.dll",
                  "pluginDirectoryRelativePath": "BepInEx/plugins/BuffKit",
                  "minMajorVersion": 486
                },
                {
                  "id": "newmod",
                  "displayName": "NewMod",
                  "description": "Added dynamically",
                  "repoOwner": "DrPitLazarus",
                  "repoName": "goi-mods",
                  "tagPrefix": "NewMod@",
                  "pluginRelativePath": "BepInEx/plugins/NewMod/NewMod.dll",
                  "pluginDirectoryRelativePath": "BepInEx/plugins/NewMod"
                }
              ]
            }
            """;

            using var client = new HttpClient(new StubHttpHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(remoteJson, Encoding.UTF8, "application/json")
                }));

            var service = new ModCatalogService(client, "https://example.test/mods.json", cachePath);
            var result = await service.LoadCatalogAsync();

            Assert.Equal(CatalogSource.Remote, result.Source);
            Assert.Equal(2, result.Mods.Count);
            Assert.Equal("newmod", result.Mods[1].Id);
            Assert.True(File.Exists(cachePath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task LoadCatalogAsync_FallsBackToLocalCacheWhenRemoteFails()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"goi_cat_{Guid.NewGuid():N}");
        var cachePath = Path.Combine(tempDir, "mods.cache.json");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(cachePath, """
            {
              "schemaVersion": 1,
              "mods": [
                {
                  "id": "cachedmod",
                  "displayName": "CachedMod",
                  "description": "From cache",
                  "repoOwner": "DrPitLazarus",
                  "repoName": "goi-mods",
                  "tagPrefix": "Cached@",
                  "pluginRelativePath": "BepInEx/plugins/CachedMod/CachedMod.dll",
                  "pluginDirectoryRelativePath": "BepInEx/plugins/CachedMod"
                }
              ]
            }
            """);

            using var client = new HttpClient(new StubHttpHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.NotFound)));

            var service = new ModCatalogService(client, "https://example.test/mods.json", cachePath);
            var result = await service.LoadCatalogAsync();

            Assert.Equal(CatalogSource.LocalCache, result.Source);
            Assert.Single(result.Mods);
            Assert.Equal("cachedmod", result.Mods[0].Id);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task LoadCatalogAsync_FallsBackToBuiltInWhenOfflineAndNoCache()
    {
        var cachePath = Path.Combine(Path.GetTempPath(), $"goi_missing_{Guid.NewGuid():N}", "mods.cache.json");
        using var client = new HttpClient(new StubHttpHandler(_ => throw new HttpRequestException("offline")));

        var service = new ModCatalogService(client, "https://example.test/mods.json", cachePath);
        var result = await service.LoadCatalogAsync();

        Assert.Equal(CatalogSource.BuiltInFallback, result.Source);
        Assert.Equal(3, result.Mods.Count);
        Assert.Contains(result.Mods, m => m.Id == "buffkit");
        Assert.Contains(result.Mods, m => m.Id == "customkit");
        Assert.Contains(result.Mods, m => m.Id == "datakit");
    }

    [Fact]
    public void ParseAndValidateManifest_RejectsPathTraversalAndAbsolutePaths()
    {
        const string maliciousJson = """
        {
          "schemaVersion": 1,
          "mods": [
            {
              "id": "escape1",
              "displayName": "Escape1",
              "repoOwner": "x",
              "repoName": "y",
              "tagPrefix": "E@",
              "pluginRelativePath": "../outside.dll",
              "pluginDirectoryRelativePath": "BepInEx/plugins/Escape1"
            },
            {
              "id": "escape2",
              "displayName": "Escape2",
              "repoOwner": "x",
              "repoName": "y",
              "tagPrefix": "E2@",
              "pluginRelativePath": "BepInEx/plugins/Escape2/Escape2.dll",
              "pluginDirectoryRelativePath": "C:/Windows/System32"
            },
            {
              "id": "escape3",
              "displayName": "Escape3",
              "repoOwner": "x",
              "repoName": "y",
              "tagPrefix": "E3@",
              "pluginRelativePath": "BepInEx/plugins/Escape3/Escape3.dll",
              "pluginDirectoryRelativePath": "BepInEx/plugins/Escape3",
              "externalConfigRelativePaths": ["../../secrets.txt"]
            },
            {
              "id": "valid",
              "displayName": "ValidMod",
              "repoOwner": "DrPitLazarus",
              "repoName": "goi-mods",
              "tagPrefix": "Valid@",
              "pluginRelativePath": "BepInEx/plugins/ValidMod/ValidMod.dll",
              "pluginDirectoryRelativePath": "BepInEx/plugins/ValidMod"
            }
          ]
        }
        """;

        var mods = ModCatalogService.ParseAndValidateManifest(maliciousJson);

        Assert.Single(mods);
        Assert.Equal("valid", mods[0].Id);
    }

    [Fact]
    public void CheckedInModsJson_IsValidAndContainsAllThreeMods()
    {
        var repoModsJson = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "mods.json"));
        Assert.True(File.Exists(repoModsJson), $"Expected mods.json at {repoModsJson}");

        var content = File.ReadAllText(repoModsJson);
        var mods = ModCatalogService.ParseAndValidateManifest(content);

        Assert.Equal(3, mods.Count);
        Assert.Equal(["buffkit", "customkit", "datakit"], mods.Select(m => m.Id).ToArray());
        Assert.Equal("https://github.com/DrPitLazarus/buffkit#readme", mods[0].ProjectPageUrl);
        Assert.Equal("https://github.com/DrPitLazarus/goi-mods/blob/master/CustomKit/README.md", mods[1].ProjectPageUrl);
        Assert.Equal("https://github.com/DrPitLazarus/goi-mods/blob/master/DataKit/README.md", mods[2].ProjectPageUrl);
    }

    [Fact]
    public void ParseAndValidateManifest_IgnoresNonHttpReadmeUrl()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "mods": [
            {
              "id": "custom",
              "displayName": "Custom",
              "repoOwner": "DrPitLazarus",
              "repoName": "goi-mods",
              "tagPrefix": "Custom@",
              "pluginRelativePath": "BepInEx/plugins/Custom/Custom.dll",
              "pluginDirectoryRelativePath": "BepInEx/plugins/Custom",
              "readmeUrl": "file:///C:/Windows/win.ini"
            }
          ]
        }
        """;

        var mods = ModCatalogService.ParseAndValidateManifest(json);
        Assert.Single(mods);
        Assert.Null(mods[0].ReadmeUrl);
        Assert.Equal("https://github.com/DrPitLazarus/goi-mods", mods[0].ProjectPageUrl);
    }
}

internal sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
{
    public int RequestCount { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        return Task.FromResult(handler(request));
    }
}
