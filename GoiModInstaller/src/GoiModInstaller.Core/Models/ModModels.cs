using System.Text.Json.Serialization;

namespace GoiModInstaller.Core.Models;

public sealed record ModRelease(
    string TagName,
    string NormalizedVersion,
    string DisplayVersion,
    string DownloadUrl,
    string ReleasePageUrl,
    DateTimeOffset? PublishedAt,
    long AssetSizeBytes);

public sealed record InstallerUpdateInfo(
    string LatestVersion,
    string CurrentVersion,
    string ReleasePageUrl,
    bool IsUpdateAvailable);

public sealed record InstallProgress(
    string Phase,
    double? Percent,
    long? BytesDownloaded = null,
    long? TotalBytes = null);

public sealed record ModInstallState(
    bool IsPluginFilePresent,
    bool IsPluginDirectoryPresent,
    string? InstalledVersion,
    IReadOnlyList<string> PresentExternalConfigPaths);

public sealed class InstallerSettings
{
    [JsonPropertyName("lastGameDirectory")]
    public string? LastGameDirectory { get; set; }

    [JsonPropertyName("dismissedLinuxBanner")]
    public bool DismissedLinuxBanner { get; set; }
}

public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubAssetDto>? Assets { get; set; }
}

public sealed class GitHubAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }
}
