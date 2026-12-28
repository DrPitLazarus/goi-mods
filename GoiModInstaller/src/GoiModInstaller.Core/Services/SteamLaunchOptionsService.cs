using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace GoiModInstaller.Core.Services;

public enum SteamLaunchOptionState
{
    NotApplicable,
    NotFound,
    NotConfigured,
    Configured
}

public sealed record SteamLaunchOptionStatus(
    SteamLaunchOptionState State,
    IReadOnlyList<string> ConfigFilesFound,
    IReadOnlyList<string> ConfiguredFiles,
    IReadOnlyList<string> UnconfiguredFiles,
    IReadOnlyList<string> SteamConfigVdfFiles,
    IReadOnlyList<string> UnconfiguredProtonFiles,
    string? DetectedProtonTool,
    IReadOnlyList<string> TargetAppIds)
{
    public bool IsLaunchOptionConfigured => ConfigFilesFound.Count > 0 && UnconfiguredFiles.Count == 0;
    public bool IsProtonConfigured => SteamConfigVdfFiles.Count > 0 && UnconfiguredProtonFiles.Count == 0;
    public bool HasAnySteamFiles => ConfigFilesFound.Count > 0 || SteamConfigVdfFiles.Count > 0;
}

public sealed record SteamLaunchOptionApplyResult(
    bool Success,
    string Message,
    int UpdatedFileCount);

public static partial class SteamLaunchOptionsService
{
    public const string GoiOnlineAppId = "209080";
    public const string GoiAllianceAppId = "608800";
    public const string RequiredLaunchOption = "WINEDLLOVERRIDES=\"version=n,b\" %command%";
    public const string DefaultProtonToolName = "proton_experimental";

    [GeneratedRegex(@"WINEDLLOVERRIDES\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s]+))", RegexOptions.IgnoreCase)]
    private static partial Regex WineDllOverridesRegex();

    [GeneratedRegex(@"(?:^|;)\s*version\s*=\s*n(?:,b)?\s*(?:$|;)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionNativeOverrideRegex();

    /// <summary>
    /// Checks whether Steam is currently running (important on Linux because Steam caches
    /// localconfig.vdf and config.vdf in memory and overwrites them on exit).
    /// </summary>
    public static bool IsSteamRunning()
    {
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    var name = proc.ProcessName;
                    if (name.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Process exited or denied access.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore enumeration failure.
        }

        return false;
    }

    /// <summary>
    /// Discovers Steam user localconfig.vdf files, resolving symlinks so ~/.steam/steam and
    /// ~/.local/share/Steam are not double-counted.
    /// </summary>
    public static IReadOnlyList<string> FindLocalConfigFiles(IEnumerable<string>? steamRootsOverride = null)
    {
        var roots = steamRootsOverride ?? GameDirectoryLocator.GetPlatformSteamRoots();
        var results = new List<string>();
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var rawRoot in roots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot) || !Directory.Exists(rawRoot))
                continue;

            var canonicalRoot = ResolveCanonicalDirectory(rawRoot);
            var userdataDir = Path.Combine(canonicalRoot, "userdata");
            if (!Directory.Exists(userdataDir))
                continue;

            IEnumerable<string> accountDirs;
            try
            {
                accountDirs = Directory.EnumerateDirectories(userdataDir);
            }
            catch
            {
                continue;
            }

            foreach (var accountDir in accountDirs)
            {
                var leaf = Path.GetFileName(accountDir);
                if (!long.TryParse(leaf, out var accountId) || accountId <= 0)
                    continue;

                var vdfPath = Path.Combine(accountDir, "config", "localconfig.vdf");
                if (!File.Exists(vdfPath))
                    continue;

                var fullPath = Path.GetFullPath(vdfPath);
                if (seen.Add(fullPath))
                    results.Add(fullPath);
            }
        }

        return results;
    }

    /// <summary>
    /// Discovers Steam global config/config.vdf files (where CompatToolMapping / Proton selection lives).
    /// </summary>
    public static IReadOnlyList<string> FindSteamConfigFiles(IEnumerable<string>? steamRootsOverride = null)
    {
        var roots = steamRootsOverride ?? GameDirectoryLocator.GetPlatformSteamRoots();
        var results = new List<string>();
        var seen = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var rawRoot in roots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot) || !Directory.Exists(rawRoot))
                continue;

            var canonicalRoot = ResolveCanonicalDirectory(rawRoot);
            var configVdf = Path.Combine(canonicalRoot, "config", "config.vdf");
            if (!File.Exists(configVdf))
                continue;

            var fullPath = Path.GetFullPath(configVdf);
            if (seen.Add(fullPath))
                results.Add(fullPath);
        }

        return results;
    }

    /// <summary>
    /// Determines which Guns of Icarus Steam App ID(s) are installed by checking Steam's
    /// appmanifest_209080.acf (Online) and appmanifest_608800.acf (Alliance) files, falling back
    /// to localconfig.vdf app blocks, and finally both App IDs if neither can be detected.
    /// </summary>
    public static IReadOnlyList<string> ResolveTargetAppIds(
        string? gameDirectory,
        IReadOnlyList<string>? localConfigFiles = null)
    {
        var detected = new List<string>();

        // 1. Check steamapps/appmanifest_*.acf two levels up from steamapps/common/Guns of Icarus Online.
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            try
            {
                var commonDir = Directory.GetParent(Path.GetFullPath(gameDirectory));
                var steamAppsDir = commonDir?.Parent;
                if (steamAppsDir is not null && steamAppsDir.Exists)
                {
                    if (File.Exists(Path.Combine(steamAppsDir.FullName, $"appmanifest_{GoiOnlineAppId}.acf")))
                        detected.Add(GoiOnlineAppId);
                    if (File.Exists(Path.Combine(steamAppsDir.FullName, $"appmanifest_{GoiAllianceAppId}.acf")))
                        detected.Add(GoiAllianceAppId);
                }
            }
            catch
            {
                // Ignore path resolution errors and fall through.
            }
        }

        if (detected.Count > 0)
            return detected;

        // 2. Fall back to whichever App ID(s) exist in Steam's localconfig.vdf.
        if (localConfigFiles is not null)
        {
            var hasOnline = false;
            var hasAlliance = false;
            foreach (var file in localConfigFiles)
            {
                try
                {
                    var content = File.ReadAllText(file);
                    if (HasAppBlock(content, GoiOnlineAppId))
                        hasOnline = true;
                    if (HasAppBlock(content, GoiAllianceAppId))
                        hasAlliance = true;
                }
                catch
                {
                    // Ignore unreadable config.
                }
            }

            if (hasOnline) detected.Add(GoiOnlineAppId);
            if (hasAlliance) detected.Add(GoiAllianceAppId);
        }

        if (detected.Count > 0)
            return detected;

        // 3. Default to both so Online and Alliance users are both covered.
        return [GoiOnlineAppId, GoiAllianceAppId];
    }

    public static string FormatAppLabel(string appId) => appId switch
    {
        GoiOnlineAppId => $"Guns of Icarus Online ({GoiOnlineAppId})",
        GoiAllianceAppId => $"Guns of Icarus Alliance ({GoiAllianceAppId})",
        _ => $"App {appId}"
    };

    public static SteamLaunchOptionStatus CheckStatus(
        string? gameDirectory = null,
        IEnumerable<string>? steamRootsOverride = null)
    {
        if (steamRootsOverride is null && !OperatingSystem.IsLinux())
        {
            return new SteamLaunchOptionStatus(SteamLaunchOptionState.NotApplicable, [], [], [], [], [], null, []);
        }

        var localConfigFiles = FindLocalConfigFiles(steamRootsOverride);
        var steamConfigFiles = FindSteamConfigFiles(steamRootsOverride);
        var targetAppIds = ResolveTargetAppIds(gameDirectory, localConfigFiles);

        if (localConfigFiles.Count == 0 && steamConfigFiles.Count == 0)
        {
            return new SteamLaunchOptionStatus(SteamLaunchOptionState.NotFound, [], [], [], [], [], null, targetAppIds);
        }

        var configuredLocal = new List<string>();
        var unconfiguredWithApp = new List<string>();
        var unconfiguredWithoutApp = new List<string>();

        foreach (var file in localConfigFiles)
        {
            try
            {
                var content = File.ReadAllText(file);
                var allConfigured = targetAppIds.All(appId =>
                    HasVersionDllOverride(ReadLaunchOptions(content, appId)));
                if (allConfigured)
                {
                    configuredLocal.Add(file);
                }
                else if (targetAppIds.Any(appId => HasAppBlock(content, appId)))
                {
                    unconfiguredWithApp.Add(file);
                }
                else
                {
                    unconfiguredWithoutApp.Add(file);
                }
            }
            catch
            {
                unconfiguredWithApp.Add(file);
            }
        }

        // If at least one Steam account already has GoI configured and no other account with a GoI
        // app entry is missing it, ignore unrelated alt accounts that have never played GoI.
        var unconfiguredLocal = configuredLocal.Count > 0 && unconfiguredWithApp.Count == 0
            ? new List<string>()
            : unconfiguredWithApp.Concat(unconfiguredWithoutApp).ToList();

        var unconfiguredProton = new List<string>();
        string? detectedProtonTool = null;

        foreach (var file in steamConfigFiles)
        {
            try
            {
                var content = File.ReadAllText(file);
                var allConfigured = true;
                foreach (var appId in targetAppIds)
                {
                    var toolName = ReadProtonCompatTool(content, appId);
                    if (IsProtonToolName(toolName))
                        detectedProtonTool ??= toolName;
                    else
                        allConfigured = false;
                }

                if (!allConfigured)
                    unconfiguredProton.Add(file);
            }
            catch
            {
                unconfiguredProton.Add(file);
            }
        }

        var launchOk = localConfigFiles.Count > 0 && unconfiguredLocal.Count == 0;
        var protonOk = steamConfigFiles.Count > 0 && unconfiguredProton.Count == 0;

        var state = launchOk && protonOk
            ? SteamLaunchOptionState.Configured
            : SteamLaunchOptionState.NotConfigured;

        return new SteamLaunchOptionStatus(
            state,
            localConfigFiles,
            configuredLocal,
            unconfiguredLocal,
            steamConfigFiles,
            unconfiguredProton,
            detectedProtonTool,
            targetAppIds);
    }

    /// <summary>
    /// Updates Steam localconfig.vdf (launch options) and config.vdf (Proton CompatToolMapping)
    /// for the detected Guns of Icarus App ID(s) (Online 209080, Alliance 608800, or both),
    /// creating .goimodinstaller.bak backups first.
    /// </summary>
    public static SteamLaunchOptionApplyResult ApplyToSteamConfigs(
        IReadOnlyList<string> localConfigVdfFiles,
        IReadOnlyList<string>? steamConfigVdfFiles = null,
        IReadOnlyList<string>? targetAppIds = null,
        bool skipSteamRunningCheck = false)
    {
        if (!skipSteamRunningCheck && IsSteamRunning())
        {
            return new SteamLaunchOptionApplyResult(
                false,
                "Steam is currently running. Please exit Steam completely first (Steam overwrites config files on exit), then click Set in Steam again.",
                0);
        }

        var configVdfs = steamConfigVdfFiles ?? [];
        if (localConfigVdfFiles.Count == 0 && configVdfs.Count == 0)
        {
            return new SteamLaunchOptionApplyResult(
                false,
                "Could not find any Steam config files (localconfig.vdf / config.vdf). Please configure Steam manually.",
                0);
        }

        var appIds = targetAppIds is { Count: > 0 }
            ? targetAppIds
            : [GoiOnlineAppId, GoiAllianceAppId];

        var updatedCount = 0;
        var errors = new List<string>();
        var protonConfigured = false;
        string? appliedProtonName = null;

        // 1. Update localconfig.vdf files (WINEDLLOVERRIDES launch option).
        foreach (var file in localConfigVdfFiles)
        {
            try
            {
                var original = File.ReadAllText(file, Encoding.UTF8);
                var updated = original;
                foreach (var appId in appIds)
                {
                    updated = SetLaunchOptionsInVdf(updated, appId);
                }

                if (WriteWithBackupIfChanged(file, original, updated))
                    updatedCount++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        // 2. Update config.vdf files (CompatToolMapping -> Proton runtime).
        foreach (var file in configVdfs)
        {
            try
            {
                var original = File.ReadAllText(file, Encoding.UTF8);
                var preferredTool = ResolvePreferredProtonToolName(original);
                var updated = original;
                foreach (var appId in appIds)
                {
                    updated = SetProtonCompatToolInConfigVdf(updated, appId, preferredTool);
                }

                if (WriteWithBackupIfChanged(file, original, updated))
                {
                    updatedCount++;
                    protonConfigured = true;
                    appliedProtonName ??= preferredTool;
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        if (errors.Count > 0 && updatedCount == 0)
        {
            return new SteamLaunchOptionApplyResult(
                false,
                $"Failed to update Steam config: {string.Join("; ", errors)}",
                0);
        }

        if (updatedCount == 0)
        {
            return new SteamLaunchOptionApplyResult(
                true,
                "Steam launch option and Proton compatibility were already configured.",
                0);
        }

        var protonNote = protonConfigured
            ? $" (Proton set to {appliedProtonName}; Steam will download Windows game files if previously on native Linux)"
            : string.Empty;

        var msg = errors.Count == 0
            ? $"SUCCESS: Updated {updatedCount} Steam config file(s){protonNote}. Backups saved as .goimodinstaller.bak — you can now open Steam!"
            : $"Updated {updatedCount} Steam config file(s) with warnings: {string.Join("; ", errors)}";

        return new SteamLaunchOptionApplyResult(true, msg, updatedCount);
    }

    private static bool WriteWithBackupIfChanged(string filePath, string original, string updated)
    {
        if (string.Equals(original, updated, StringComparison.Ordinal))
            return false;

        var backupPath = filePath + ".goimodinstaller.bak";
        File.Copy(filePath, backupPath, overwrite: true);

        var tempPath = filePath + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tempPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempPath, filePath, overwrite: true);
        return true;
    }

    public static bool HasVersionDllOverride(string? launchOptions)
    {
        if (string.IsNullOrWhiteSpace(launchOptions))
            return false;

        foreach (Match match in WineDllOverridesRegex().Matches(launchOptions))
        {
            var value = match.Groups[1].Success ? match.Groups[1].Value
                : match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Value;

            if (VersionNativeOverrideRegex().IsMatch(value))
                return true;
        }

        return false;
    }

    public static bool IsProtonToolName(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) &&
        toolName.Contains("proton", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the best Proton tool name from config.vdf: reuses Steam's global default Proton
    /// mapping ("0") if present, otherwise falls back to "proton_experimental".
    /// </summary>
    public static string ResolvePreferredProtonToolName(string configVdfContent)
    {
        var globalDefault = ReadProtonCompatTool(configVdfContent, "0");
        if (IsProtonToolName(globalDefault))
            return globalDefault!;

        return DefaultProtonToolName;
    }

    /// <summary>
    /// Merges WINEDLLOVERRIDES="version=n,b" into any existing Steam launch options without
    /// clobbering user options like mangohud, gamemoderun, or other DLL overrides.
    /// </summary>
    public static string MergeVersionDllOverride(string? existingLaunchOptions)
    {
        if (string.IsNullOrWhiteSpace(existingLaunchOptions))
            return RequiredLaunchOption;

        var trimmed = existingLaunchOptions.Trim();
        if (HasVersionDllOverride(trimmed))
            return trimmed;

        var existingOverride = WineDllOverridesRegex().Match(trimmed);
        if (existingOverride.Success)
        {
            var inner = existingOverride.Groups[1].Success ? existingOverride.Groups[1].Value
                : existingOverride.Groups[2].Success ? existingOverride.Groups[2].Value
                : existingOverride.Groups[3].Value;

            var mergedValue = string.IsNullOrWhiteSpace(inner)
                ? "version=n,b"
                : $"{inner.TrimEnd(';')};version=n,b";

            var replaced = trimmed[..existingOverride.Index]
                + $"WINEDLLOVERRIDES=\"{mergedValue}\""
                + trimmed[(existingOverride.Index + existingOverride.Length)..];

            return replaced.Contains("%command%", StringComparison.Ordinal)
                ? replaced
                : $"{replaced} %command%";
        }

        if (trimmed.Contains("%command%", StringComparison.Ordinal))
        {
            return $"WINEDLLOVERRIDES=\"version=n,b\" {trimmed}";
        }

        return $"WINEDLLOVERRIDES=\"version=n,b\" %command% {trimmed}";
    }

    public static string? ReadLaunchOptions(string vdfContent, string appId) =>
        LocateLaunchOptions(vdfContent, appId).ExistingValue;

    public static bool HasAppBlock(string vdfContent, string appId) =>
        LocateLaunchOptions(vdfContent, appId).AppBlockCloseBraceIndex >= 0;

    public static string? ReadProtonCompatTool(string configVdfContent, string appId) =>
        LocateCompatToolName(configVdfContent, appId).ExistingNameValue;

    public static bool HasCompatMappingApp(string configVdfContent, string appId) =>
        LocateCompatToolName(configVdfContent, appId).AppBlockCloseBraceIndex >= 0;

    /// <summary>
    /// Surgically sets or inserts "LaunchOptions" inside UserLocalConfigStore -> Software -> Valve -> Steam -> apps -> {appId}
    /// while preserving the rest of localconfig.vdf byte-for-byte.
    /// </summary>
    public static string SetLaunchOptionsInVdf(string vdfContent, string appId)
    {
        var loc = LocateLaunchOptions(vdfContent, appId);
        var merged = MergeVersionDllOverride(loc.ExistingValue);
        var escapedValue = EscapeVdfString(merged);
        var newline = vdfContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        if (loc.ValueTokenStart >= 0 && loc.ValueTokenEnd > loc.ValueTokenStart)
        {
            return vdfContent[..loc.ValueTokenStart]
                + $"\"{escapedValue}\""
                + vdfContent[loc.ValueTokenEnd..];
        }

        if (loc.AppBlockCloseBraceIndex >= 0)
        {
            var indent = GetLineIndent(vdfContent, loc.AppBlockCloseBraceIndex);
            var innerIndent = indent + "\t";
            var insertPos = GetLineStart(vdfContent, loc.AppBlockCloseBraceIndex);
            var insertion = $"{innerIndent}\"LaunchOptions\"\t\t\"{escapedValue}\"{newline}";
            return vdfContent.Insert(insertPos, insertion);
        }

        if (loc.AppsBlockCloseBraceIndex >= 0)
        {
            var indent = GetLineIndent(vdfContent, loc.AppsBlockCloseBraceIndex);
            var appIndent = indent + "\t";
            var innerIndent = appIndent + "\t";
            var insertPos = GetLineStart(vdfContent, loc.AppsBlockCloseBraceIndex);
            var insertion =
                $"{appIndent}\"{appId}\"{newline}" +
                $"{appIndent}{{{newline}" +
                $"{innerIndent}\"LaunchOptions\"\t\t\"{escapedValue}\"{newline}" +
                $"{appIndent}}}{newline}";
            return vdfContent.Insert(insertPos, insertion);
        }

        throw new InvalidOperationException("Could not locate 'Software -> Valve -> Steam -> apps' section in localconfig.vdf.");
    }

    /// <summary>
    /// Surgically sets or inserts a Proton compatibility tool mapping inside
    /// InstallConfigStore -> Software -> Valve -> Steam -> CompatToolMapping -> {appId}.
    /// Does not overwrite if a Proton tool is already configured for that app.
    /// </summary>
    public static string SetProtonCompatToolInConfigVdf(string configVdfContent, string appId, string? protonToolName = null)
    {
        var loc = LocateCompatToolName(configVdfContent, appId);

        // Preserve any existing Proton / GE-Proton version the user already chose.
        if (IsProtonToolName(loc.ExistingNameValue))
            return configVdfContent;

        var toolName = string.IsNullOrWhiteSpace(protonToolName)
            ? ResolvePreferredProtonToolName(configVdfContent)
            : protonToolName.Trim();
        var escapedTool = EscapeVdfString(toolName);
        var newline = configVdfContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        // Case 1: App entry exists and has a "name" key (e.g. "" or native runtime) -> replace only its value token.
        if (loc.NameValueStart >= 0 && loc.NameValueEnd > loc.NameValueStart)
        {
            return configVdfContent[..loc.NameValueStart]
                + $"\"{escapedTool}\""
                + configVdfContent[loc.NameValueEnd..];
        }

        // Case 2: App entry exists without "name" -> insert "name" inside the app block.
        if (loc.AppBlockCloseBraceIndex >= 0)
        {
            var indent = GetLineIndent(configVdfContent, loc.AppBlockCloseBraceIndex);
            var innerIndent = indent + "\t";
            var insertPos = GetLineStart(configVdfContent, loc.AppBlockCloseBraceIndex);
            var insertion = $"{innerIndent}\"name\"\t\t\"{escapedTool}\"{newline}";
            return configVdfContent.Insert(insertPos, insertion);
        }

        // Case 3: CompatToolMapping exists without appId -> insert full app block.
        if (loc.CompatMappingCloseBraceIndex >= 0)
        {
            var indent = GetLineIndent(configVdfContent, loc.CompatMappingCloseBraceIndex);
            var appIndent = indent + "\t";
            var innerIndent = appIndent + "\t";
            var insertPos = GetLineStart(configVdfContent, loc.CompatMappingCloseBraceIndex);
            var insertion =
                $"{appIndent}\"{appId}\"{newline}" +
                $"{appIndent}{{{newline}" +
                $"{innerIndent}\"name\"\t\t\"{escapedTool}\"{newline}" +
                $"{innerIndent}\"config\"\t\t\"\"{newline}" +
                $"{innerIndent}\"priority\"\t\t\"250\"{newline}" +
                $"{appIndent}}}{newline}";
            return configVdfContent.Insert(insertPos, insertion);
        }

        // Case 4: Steam block exists without CompatToolMapping -> insert CompatToolMapping + app block.
        if (loc.SteamBlockCloseBraceIndex >= 0)
        {
            var indent = GetLineIndent(configVdfContent, loc.SteamBlockCloseBraceIndex);
            var mappingIndent = indent + "\t";
            var appIndent = mappingIndent + "\t";
            var innerIndent = appIndent + "\t";
            var insertPos = GetLineStart(configVdfContent, loc.SteamBlockCloseBraceIndex);
            var insertion =
                $"{mappingIndent}\"CompatToolMapping\"{newline}" +
                $"{mappingIndent}{{{newline}" +
                $"{appIndent}\"{appId}\"{newline}" +
                $"{appIndent}{{{newline}" +
                $"{innerIndent}\"name\"\t\t\"{escapedTool}\"{newline}" +
                $"{innerIndent}\"config\"\t\t\"\"{newline}" +
                $"{innerIndent}\"priority\"\t\t\"250\"{newline}" +
                $"{appIndent}}}{newline}" +
                $"{mappingIndent}}}{newline}";
            return configVdfContent.Insert(insertPos, insertion);
        }

        throw new InvalidOperationException("Could not locate 'Software -> Valve -> Steam' section in config.vdf.");
    }

    private sealed record VdfLocation(
        int AppsBlockCloseBraceIndex,
        int AppBlockCloseBraceIndex,
        int ValueTokenStart,
        int ValueTokenEnd,
        string? ExistingValue);

    private sealed record CompatToolLocation(
        int SteamBlockCloseBraceIndex,
        int CompatMappingCloseBraceIndex,
        int AppBlockCloseBraceIndex,
        int NameValueStart,
        int NameValueEnd,
        string? ExistingNameValue);

    private static VdfLocation LocateLaunchOptions(string content, string appId)
    {
        var tokens = TokenizeVdf(content);
        var path = new Stack<string>();
        string? pendingKey = null;

        var appsCloseIdx = -1;
        var appCloseIdx = -1;
        var valueStart = -1;
        var valueEnd = -1;
        string? existingValue = null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind == VdfTokenKind.OpenBrace)
            {
                path.Push(pendingKey ?? string.Empty);
                pendingKey = null;
                continue;
            }

            if (tok.Kind == VdfTokenKind.CloseBrace)
            {
                if (path.Count > 0)
                {
                    if (IsPathEndingWith(path, "Software", "Valve", "Steam", "apps", appId))
                        appCloseIdx = tok.Start;
                    else if (IsPathEndingWith(path, "Software", "Valve", "Steam", "apps"))
                        appsCloseIdx = tok.Start;

                    path.Pop();
                }
                pendingKey = null;
                continue;
            }

            if (pendingKey is null)
            {
                pendingKey = tok.UnescapedValue;
            }
            else
            {
                if (IsPathEndingWith(path, "Software", "Valve", "Steam", "apps", appId) &&
                    pendingKey.Equals("LaunchOptions", StringComparison.OrdinalIgnoreCase))
                {
                    valueStart = tok.Start;
                    valueEnd = tok.End;
                    existingValue = tok.UnescapedValue;
                }
                pendingKey = null;
            }
        }

        return new VdfLocation(appsCloseIdx, appCloseIdx, valueStart, valueEnd, existingValue);
    }

    private static CompatToolLocation LocateCompatToolName(string content, string appId)
    {
        var tokens = TokenizeVdf(content);
        var path = new Stack<string>();
        string? pendingKey = null;

        var steamCloseIdx = -1;
        var mappingCloseIdx = -1;
        var appCloseIdx = -1;
        var nameStart = -1;
        var nameEnd = -1;
        string? existingName = null;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind == VdfTokenKind.OpenBrace)
            {
                path.Push(pendingKey ?? string.Empty);
                pendingKey = null;
                continue;
            }

            if (tok.Kind == VdfTokenKind.CloseBrace)
            {
                if (path.Count > 0)
                {
                    if (IsPathEndingWith(path, "Software", "Valve", "Steam", "CompatToolMapping", appId))
                        appCloseIdx = tok.Start;
                    else if (IsPathEndingWith(path, "Software", "Valve", "Steam", "CompatToolMapping"))
                        mappingCloseIdx = tok.Start;
                    else if (IsPathEndingWith(path, "Software", "Valve", "Steam"))
                        steamCloseIdx = tok.Start;

                    path.Pop();
                }
                pendingKey = null;
                continue;
            }

            if (pendingKey is null)
            {
                pendingKey = tok.UnescapedValue;
            }
            else
            {
                if (IsPathEndingWith(path, "Software", "Valve", "Steam", "CompatToolMapping", appId) &&
                    pendingKey.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    nameStart = tok.Start;
                    nameEnd = tok.End;
                    existingName = tok.UnescapedValue;
                }
                pendingKey = null;
            }
        }

        return new CompatToolLocation(steamCloseIdx, mappingCloseIdx, appCloseIdx, nameStart, nameEnd, existingName);
    }

    private static bool IsPathEndingWith(Stack<string> path, params string[] expectedFromOuterToInner)
    {
        if (path.Count < expectedFromOuterToInner.Length)
            return false;

        // Stack.ToArray() returns elements from innermost (index 0) to outermost.
        var segments = path.ToArray();
        var count = expectedFromOuterToInner.Length;
        for (var i = 0; i < count; i++)
        {
            var expected = expectedFromOuterToInner[count - 1 - i];
            if (!segments[i].Equals(expected, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private enum VdfTokenKind
    {
        String,
        OpenBrace,
        CloseBrace
    }

    private readonly record struct VdfToken(VdfTokenKind Kind, int Start, int End, string UnescapedValue);

    private static List<VdfToken> TokenizeVdf(string content)
    {
        var tokens = new List<VdfToken>(1024);
        var i = 0;
        var len = content.Length;

        while (i < len)
        {
            var c = content[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < len && content[i + 1] == '/')
            {
                i += 2;
                while (i < len && content[i] != '\n')
                    i++;
                continue;
            }

            if (c == '{')
            {
                tokens.Add(new VdfToken(VdfTokenKind.OpenBrace, i, i + 1, "{"));
                i++;
                continue;
            }

            if (c == '}')
            {
                tokens.Add(new VdfToken(VdfTokenKind.CloseBrace, i, i + 1, "}"));
                i++;
                continue;
            }

            if (c == '"')
            {
                var start = i;
                i++;
                var sb = new StringBuilder();
                while (i < len)
                {
                    var ch = content[i];
                    if (ch == '\\' && i + 1 < len)
                    {
                        var next = content[i + 1];
                        sb.Append(next switch
                        {
                            'n' => '\n',
                            't' => '\t',
                            '\\' => '\\',
                            '"' => '"',
                            _ => next
                        });
                        i += 2;
                        continue;
                    }

                    if (ch == '"')
                    {
                        i++;
                        break;
                    }

                    sb.Append(ch);
                    i++;
                }
                tokens.Add(new VdfToken(VdfTokenKind.String, start, i, sb.ToString()));
                continue;
            }

            var uStart = i;
            while (i < len && !char.IsWhiteSpace(content[i]) && content[i] is not '{' and not '}' and not '"')
                i++;
            tokens.Add(new VdfToken(VdfTokenKind.String, uStart, i, content[uStart..i]));
        }

        return tokens;
    }

    private static string EscapeVdfString(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static int GetLineStart(string content, int index)
    {
        var pos = index;
        while (pos > 0 && content[pos - 1] != '\n')
            pos--;
        return pos;
    }

    private static string GetLineIndent(string content, int index)
    {
        var lineStart = GetLineStart(content, index);
        var sb = new StringBuilder();
        for (var i = lineStart; i < index; i++)
        {
            if (content[i] is '\t' or ' ')
                sb.Append(content[i]);
            else
                break;
        }
        return sb.ToString();
    }

    private static string ResolveCanonicalDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
                return Path.GetFullPath(target.FullName);
        }
        catch
        {
            // Fall back to GetFullPath.
        }
        return Path.GetFullPath(path);
    }
}
