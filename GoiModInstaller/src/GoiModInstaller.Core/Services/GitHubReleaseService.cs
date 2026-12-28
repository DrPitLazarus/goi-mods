using System.Text.Json;
using GoiModInstaller.Core.Models;

namespace GoiModInstaller.Core.Services;

public sealed record RepositoryFetchResult(
    string RepoKey,
    IReadOnlyList<GitHubReleaseDto> Releases,
    string? ErrorMessage = null);

public sealed record AllReleasesResult(
    IReadOnlyDictionary<string, IReadOnlyList<ModRelease>> ReleasesByModId,
    IReadOnlyDictionary<string, string> ErrorsByModId,
    InstallerUpdateInfo? InstallerUpdate);

public sealed class GitHubReleaseService
{
    public const string InstallerRepoOwner = "DrPitLazarus";
    public const string InstallerRepoName = "goi-mods";
    public const string InstallerTagPrefix = "GoiModInstaller@";

    private readonly HttpClient _httpClient;

    public GitHubReleaseService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// Fetches GitHub releases for all mods and checks for installer updates while deduplicating
    /// HTTP requests per distinct GitHub repository.
    /// </summary>
    public async Task<AllReleasesResult> FetchAllAsync(
        IReadOnlyList<ModDefinition> mods,
        string currentInstallerVersion,
        CancellationToken cancellationToken = default)
    {
        var reposToFetch = new Dictionary<string, (string Owner, string Name)>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in mods)
        {
            reposToFetch.TryAdd(mod.RepoKey, (mod.RepoOwner, mod.RepoName));
        }

        var installerRepoKey = $"{InstallerRepoOwner}/{InstallerRepoName}".ToLowerInvariant();
        reposToFetch.TryAdd(installerRepoKey, (InstallerRepoOwner, InstallerRepoName));

        // Fetch every unique repository concurrently (usually only 2 calls total: buffkit + goi-mods).
        var fetchTasks = reposToFetch.Select(kvp =>
            FetchRepositoryReleasesAsync(kvp.Key, kvp.Value.Owner, kvp.Value.Name, cancellationToken));
        var repoResults = await Task.WhenAll(fetchTasks);
        var repoMap = repoResults.ToDictionary(r => r.RepoKey, StringComparer.OrdinalIgnoreCase);

        var releasesByModId = new Dictionary<string, IReadOnlyList<ModRelease>>(StringComparer.OrdinalIgnoreCase);
        var errorsByModId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in mods)
        {
            var repoResult = repoMap[mod.RepoKey];
            if (repoResult.ErrorMessage is not null)
            {
                releasesByModId[mod.Id] = [];
                errorsByModId[mod.Id] = repoResult.ErrorMessage;
                continue;
            }

            releasesByModId[mod.Id] = FilterModReleases(repoResult.Releases, mod);
        }

        InstallerUpdateInfo? updateInfo = null;
        if (repoMap.TryGetValue(installerRepoKey, out var installerRepoResult) &&
            installerRepoResult.ErrorMessage is null)
        {
            updateInfo = ParseInstallerUpdate(installerRepoResult.Releases, currentInstallerVersion);
        }

        return new AllReleasesResult(releasesByModId, errorsByModId, updateInfo);
    }

    private async Task<RepositoryFetchResult> FetchRepositoryReleasesAsync(
        string repoKey,
        string owner,
        string name,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{name}/releases?per_page=100";
        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var statusInfo = (int)response.StatusCode == 403
                    ? "GitHub API rate limit reached (403). Try again later."
                    : $"GitHub returned HTTP {(int)response.StatusCode}.";
                return new RepositoryFetchResult(repoKey, [], statusInfo);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var releases = JsonSerializer.Deserialize(json, InstallerJsonContext.Default.ListGitHubReleaseDto) ?? [];
            return new RepositoryFetchResult(repoKey, releases);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new RepositoryFetchResult(repoKey, [], $"Failed to reach GitHub: {ex.Message}");
        }
    }

    public static IReadOnlyList<ModRelease> FilterModReleases(
        IEnumerable<GitHubReleaseDto> rawReleases,
        ModDefinition mod)
    {
        var parsed = new List<(Version Version, ModRelease Release)>();

        foreach (var dto in rawReleases)
        {
            if (dto.Draft)
                continue;

            if (!VersionHelper.TryParseTagVersion(
                    dto.TagName,
                    mod.TagPrefix,
                    mod.MinMajorVersion,
                    out var normalizedVersion,
                    out var parsedVersion))
            {
                continue;
            }

            var asset = SelectZipAsset(dto.Assets);
            if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
                continue;

            var releasePageUrl = string.IsNullOrWhiteSpace(dto.HtmlUrl)
                ? $"{mod.GitHubUrl}/releases/tag/{Uri.EscapeDataString(dto.TagName!)}"
                : dto.HtmlUrl!;

            parsed.Add((parsedVersion, new ModRelease(
                TagName: dto.TagName!,
                NormalizedVersion: normalizedVersion,
                DisplayVersion: normalizedVersion,
                DownloadUrl: asset.BrowserDownloadUrl!,
                ReleasePageUrl: releasePageUrl,
                PublishedAt: dto.PublishedAt,
                AssetSizeBytes: asset.Size)));
        }

        return parsed
            .OrderByDescending(x => x.Version)
            .ThenByDescending(x => x.Release.PublishedAt)
            .Select(x => x.Release)
            .ToList();
    }

    public static InstallerUpdateInfo? ParseInstallerUpdate(
        IEnumerable<GitHubReleaseDto> rawReleases,
        string currentInstallerVersion)
    {
        if (!VersionHelper.TryNormalize(currentInstallerVersion, out var normalizedCurrent, out _))
            return null;

        (Version Version, string Normalized, string Url)? newest = null;

        foreach (var dto in rawReleases)
        {
            if (dto.Draft || dto.Prerelease)
                continue;

            if (!VersionHelper.TryParseTagVersion(
                    dto.TagName,
                    InstallerTagPrefix,
                    minMajorVersion: null,
                    out var normalized,
                    out var parsedVersion))
            {
                continue;
            }

            if (newest is null || parsedVersion.CompareTo(newest.Value.Version) > 0)
            {
                var url = string.IsNullOrWhiteSpace(dto.HtmlUrl)
                    ? $"https://github.com/{InstallerRepoOwner}/{InstallerRepoName}/releases/tag/{Uri.EscapeDataString(dto.TagName!)}"
                    : dto.HtmlUrl!;
                newest = (parsedVersion, normalized, url);
            }
        }

        if (newest is null)
            return null;

        var isOutdated = VersionHelper.IsOutdated(normalizedCurrent, newest.Value.Normalized);
        return new InstallerUpdateInfo(
            LatestVersion: newest.Value.Normalized,
            CurrentVersion: normalizedCurrent,
            ReleasePageUrl: newest.Value.Url,
            IsUpdateAvailable: isOutdated);
    }

    private static GitHubAssetDto? SelectZipAsset(List<GitHubAssetDto>? assets)
    {
        if (assets is null || assets.Count == 0)
            return null;

        // Prefer .zip archives over auxiliary files like checksums.
        var zip = assets.FirstOrDefault(a =>
            !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl) &&
            (a.Name?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true ||
             a.BrowserDownloadUrl!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)));

        return zip ?? assets.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.BrowserDownloadUrl));
    }
}
