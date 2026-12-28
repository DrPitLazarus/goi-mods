using System.Text.Json.Serialization;
using GoiModInstaller.Core.Models;

namespace GoiModInstaller.Core.Services;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ModManifestDto))]
[JsonSerializable(typeof(InstallerSettings))]
[JsonSerializable(typeof(List<GitHubReleaseDto>))]
public sealed partial class InstallerJsonContext : JsonSerializerContext;
