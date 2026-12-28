using System.Net;
using System.Text;
using GoiModInstaller.Core.Services;
using Xunit;

namespace GoiModInstaller.Tests;

public class GitHubReleaseServiceTests
{
    [Fact]
    public async Task FetchAllAsync_DeduplicatesReposParsesTagsAndDetectsSelfUpdate()
    {
        const string buffkitReleases = """
        [
          {
            "tag_name": "SCS700",
            "html_url": "https://github.com/DrPitLazarus/buffkit/releases/tag/SCS700",
            "draft": false,
            "assets": [
              { "name": "checksums.txt", "browser_download_url": "https://example.test/checksums.txt", "size": 64 },
              { "name": "BuffKit_700.0.0.zip", "browser_download_url": "https://example.test/BuffKit_700.zip", "size": 5000 }
            ]
          },
          {
            "tag_name": "SCS400",
            "html_url": "https://github.com/DrPitLazarus/buffkit/releases/tag/SCS400",
            "draft": false,
            "assets": [
              { "name": "BuffKit_400.zip", "browser_download_url": "https://example.test/BuffKit_400.zip", "size": 4000 }
            ]
          },
          {
            "tag_name": "SCS701",
            "html_url": "https://github.com/DrPitLazarus/buffkit/releases/tag/SCS701",
            "draft": true,
            "assets": [
              { "name": "BuffKit_701.zip", "browser_download_url": "https://example.test/BuffKit_701.zip", "size": 5000 }
            ]
          }
        ]
        """;

        const string goiModsReleases = """
        [
          {
            "tag_name": "DataKit@0.3.0",
            "html_url": "https://github.com/DrPitLazarus/goi-mods/releases/tag/DataKit@0.3.0",
            "draft": false,
            "assets": [
              { "name": "DataKit_0.3.0.zip", "browser_download_url": "https://example.test/DataKit_0.3.0.zip", "size": 3000 }
            ]
          },
          {
            "tag_name": "GoiModInstaller@1.2.0",
            "html_url": "https://github.com/DrPitLazarus/goi-mods/releases/tag/GoiModInstaller@1.2.0",
            "draft": false,
            "prerelease": false,
            "assets": []
          }
        ]
        """;

        var stub = new StubHttpHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            var body = uri.Contains("/buffkit/", StringComparison.OrdinalIgnoreCase)
                ? buffkitReleases
                : goiModsReleases;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(stub);
        var service = new GitHubReleaseService(client);

        var result = await service.FetchAllAsync(ModCatalogService.BuiltInMods, "1.0.0");

        // BuffKit (buffkit repo) + CustomKit, DataKit, Installer (all share goi-mods repo) = 2 HTTP calls total!
        Assert.Equal(2, stub.RequestCount);

        // BuffKit: SCS700 included (prefers .zip over checksums.txt); SCS400 filtered (<486); SCS701 draft excluded.
        Assert.Single(result.ReleasesByModId["buffkit"]);
        Assert.Equal("700.0.0", result.ReleasesByModId["buffkit"][0].NormalizedVersion);
        Assert.Equal("https://example.test/BuffKit_700.zip", result.ReleasesByModId["buffkit"][0].DownloadUrl);

        // DataKit: parsed cleanly.
        Assert.Single(result.ReleasesByModId["datakit"]);
        Assert.Equal("0.3.0", result.ReleasesByModId["datakit"][0].NormalizedVersion);

        // CustomKit: gracefully empty when no CustomKit@ release exists yet.
        Assert.Empty(result.ReleasesByModId["customkit"]);
        Assert.DoesNotContain("customkit", result.ErrorsByModId.Keys);

        // Installer self-update detected.
        Assert.NotNull(result.InstallerUpdate);
        Assert.True(result.InstallerUpdate!.IsUpdateAvailable);
        Assert.Equal("1.2.0", result.InstallerUpdate.LatestVersion);
    }
}
