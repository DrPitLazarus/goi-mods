using System.Text.Json.Serialization;

namespace GoiModInstaller.Core.Models;

public sealed record ModDefinition(
    string Id,
    string DisplayName,
    string Description,
    string RepoOwner,
    string RepoName,
    string TagPrefix,
    string PluginRelativePath,
    string PluginDirectoryRelativePath,
    IReadOnlyList<string> ExternalConfigRelativePaths,
    string? ConfigWarningNote = null,
    int? MinMajorVersion = null,
    string? ReadmeUrl = null)
{
    public string RepoKey => $"{RepoOwner}/{RepoName}".ToLowerInvariant();
    public string GitHubUrl => $"https://github.com/{RepoOwner}/{RepoName}";
    public string ProjectPageUrl => !string.IsNullOrWhiteSpace(ReadmeUrl) ? ReadmeUrl : GitHubUrl;
    public string ReleasesApiUrl => $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases?per_page=100";
}

public sealed class ModManifestDto
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("mods")]
    public List<ModManifestEntryDto> Mods { get; set; } = [];
}

public sealed class ModManifestEntryDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("repoOwner")]
    public string RepoOwner { get; set; } = string.Empty;

    [JsonPropertyName("repoName")]
    public string RepoName { get; set; } = string.Empty;

    [JsonPropertyName("tagPrefix")]
    public string TagPrefix { get; set; } = string.Empty;

    [JsonPropertyName("pluginRelativePath")]
    public string PluginRelativePath { get; set; } = string.Empty;

    [JsonPropertyName("pluginDirectoryRelativePath")]
    public string PluginDirectoryRelativePath { get; set; } = string.Empty;

    [JsonPropertyName("externalConfigRelativePaths")]
    public List<string>? ExternalConfigRelativePaths { get; set; }

    [JsonPropertyName("configWarningNote")]
    public string? ConfigWarningNote { get; set; }

    [JsonPropertyName("minMajorVersion")]
    public int? MinMajorVersion { get; set; }

    [JsonPropertyName("readmeUrl")]
    public string? ReadmeUrl { get; set; }
}
