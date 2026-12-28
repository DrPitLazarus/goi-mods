using System.Collections.ObjectModel;
using System.Net.Http.Headers;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GoiModInstaller.Core.Models;
using GoiModInstaller.Core.Services;
using GoiModInstaller.Views;

namespace GoiModInstaller.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    public const string LinuxLaunchOptions = "WINEDLLOVERRIDES=\"version=n,b\" %command%";
    public const string RepoUrl = "https://github.com/DrPitLazarus/goi-mods";

    private readonly Window _ownerWindow;
    private readonly InstallerSettingsStore _settingsStore = new();
    private readonly Lazy<HttpClient> _httpClient;
    private readonly Lazy<ModCatalogService> _catalogService;
    private readonly Lazy<GitHubReleaseService> _releaseService;
    private readonly Lazy<ModInstallerService> _installerService;
    private InstallerSettings _settings = new();
    private SteamLaunchOptionStatus _linuxLaunchStatus = new(SteamLaunchOptionState.NotApplicable, [], [], [], [], [], null, []);
    private bool _userToggledLinuxBanner;
    private string? _detectedNativeLinuxDirectory;

    public string AppVersion { get; }
    public string WindowTitle => $"GoI Mod Installer v{AppVersion}";
    public string LinuxLaunchOptionsText => LinuxLaunchOptions;
    public bool IsLinux => OperatingSystem.IsLinux();

    public ObservableCollection<ModItemViewModel> Mods { get; } = [];

    [ObservableProperty]
    private string _gameDirectory = string.Empty;

    [ObservableProperty]
    private bool _isGameDirectoryValid;

    [ObservableProperty]
    private bool _isBepInExInstalled;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = "Initializing...";

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isProgressVisible;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private bool _showLinuxHelper;

    [ObservableProperty]
    private string _copyLaunchOptionsText = "Copy Launch Option";

    [ObservableProperty]
    private bool _isLinuxLaunchOptionConfigured;

    [ObservableProperty]
    private string _linuxLaunchOptionStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasInstallerUpdate;

    [ObservableProperty]
    private string _installerUpdateMessage = string.Empty;

    [ObservableProperty]
    private string? _installerUpdateUrl;

    [ObservableProperty]
    private bool _selectAllChecked;

    private bool _updatingSelectAll;

    public string GameDirectoryDisplay =>
        string.IsNullOrWhiteSpace(GameDirectory) ? "Not selected — click Browse..." : GameDirectory;

    public string BepInExStatusText
    {
        get
        {
            var bepText = !IsGameDirectoryValid
                ? (_detectedNativeLinuxDirectory is not null
                    ? "Native Linux build detected (switch to Proton in Steam to install mods)"
                    : "Game folder not found")
                : IsBepInExInstalled
                    ? "BepInEx: Installed"
                    : "BepInEx: Not installed (bundled automatically with mods)";

            if (IsLinux && !string.IsNullOrWhiteSpace(LinuxLaunchOptionStatusText))
                return $"{bepText}   •   {LinuxLaunchOptionStatusText}";

            return bepText;
        }
    }

    public bool CanApplyLinuxLaunchOption =>
        IsLinux && !IsBusy && !IsLinuxLaunchOptionConfigured && _linuxLaunchStatus.HasAnySteamFiles;

    public bool CanUninstallBepInEx => !IsBusy && IsGameDirectoryValid && IsBepInExInstalled;
    public bool CanOpenGameDirectory => IsGameDirectoryValid && Directory.Exists(GameDirectory);

    public int SelectedInstallableCount => Mods.Count(m => m.IsSelected && m.HasReleases);
    public int UpdatableCount => Mods.Count(m => m.CanUpdate);

    public string InstallSelectedButtonText =>
        SelectedInstallableCount > 0 ? $"Install / Update Selected ({SelectedInstallableCount})" : "Install / Update Selected";

    public string UpdateAllButtonText =>
        UpdatableCount > 0 ? $"Update All ({UpdatableCount})" : "Update All";

    public bool CanInstallSelected => !IsBusy && IsGameDirectoryValid && SelectedInstallableCount > 0;
    public bool CanUpdateAll => !IsBusy && IsGameDirectoryValid && UpdatableCount > 0;

    public MainWindowViewModel(Window ownerWindow)
    {
        _ownerWindow = ownerWindow;

        var asmVer = typeof(MainWindowViewModel).Assembly.GetName().Version;
        AppVersion = asmVer is not null
            ? $"{asmVer.Major}.{Math.Max(0, asmVer.Minor)}.{Math.Max(0, asmVer.Build)}"
            : "1.0.0";

        _httpClient = new Lazy<HttpClient>(() =>
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"GoiModInstaller/{AppVersion}");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        });

        _catalogService = new Lazy<ModCatalogService>(() => new ModCatalogService(_httpClient.Value));
        _releaseService = new Lazy<GitHubReleaseService>(() => new GitHubReleaseService(_httpClient.Value));
        _installerService = new Lazy<ModInstallerService>(() => new ModInstallerService(_httpClient.Value));
    }

    public async Task InitializeAsync()
    {
        // Yield once so Avalonia finishes painting the first window frame before doing any I/O.
        await Task.Yield();

        var (settings, detected, nativeLinuxDir, linuxStatus) = await Task.Run(() =>
        {
            var loaded = _settingsStore.Load();
            var found = GameDirectoryLocator.DetectGameDirectory(loaded.LastGameDirectory);
            var nativeDir = found is null && OperatingSystem.IsLinux()
                ? GameDirectoryLocator.DetectNativeLinuxGameDirectory(loaded.LastGameDirectory)
                : null;
            var steamStatus = SteamLaunchOptionsService.CheckStatus(found ?? nativeDir ?? loaded.LastGameDirectory);
            return (loaded, found, nativeDir, steamStatus);
        });

        _settings = settings;
        _detectedNativeLinuxDirectory = nativeLinuxDir;
        ApplyLinuxLaunchStatus(linuxStatus, isInitialLoad: true);

        if (!string.IsNullOrWhiteSpace(detected))
        {
            await SetGameDirectoryAsync(detected, persist: true);
        }
        else
        {
            await SetGameDirectoryAsync(nativeLinuxDir ?? _settings.LastGameDirectory ?? string.Empty, persist: false);
        }

        await RefreshAllAsync();
    }

    partial void OnIsBusyChanged(bool value) => NotifyAllCommandStates();
    partial void OnIsGameDirectoryValidChanged(bool value) => NotifyAllCommandStates();
    partial void OnIsBepInExInstalledChanged(bool value) => NotifyAllCommandStates();

    partial void OnSelectAllCheckedChanged(bool value)
    {
        if (_updatingSelectAll)
            return;

        foreach (var mod in Mods)
        {
            if (mod.HasReleases)
                mod.IsSelected = value;
        }
        NotifySelectionChanged();
    }

    public void NotifySelectionChanged()
    {
        _updatingSelectAll = true;
        var installable = Mods.Where(m => m.HasReleases).ToList();
        SelectAllChecked = installable.Count > 0 && installable.All(m => m.IsSelected);
        _updatingSelectAll = false;

        OnPropertyChanged(nameof(SelectedInstallableCount));
        OnPropertyChanged(nameof(InstallSelectedButtonText));
        OnPropertyChanged(nameof(CanInstallSelected));
    }

    private void NotifyAllCommandStates()
    {
        OnPropertyChanged(nameof(GameDirectoryDisplay));
        OnPropertyChanged(nameof(BepInExStatusText));
        OnPropertyChanged(nameof(CanApplyLinuxLaunchOption));
        OnPropertyChanged(nameof(CanUninstallBepInEx));
        OnPropertyChanged(nameof(CanOpenGameDirectory));
        OnPropertyChanged(nameof(UpdatableCount));
        OnPropertyChanged(nameof(UpdateAllButtonText));
        OnPropertyChanged(nameof(CanUpdateAll));
        OnPropertyChanged(nameof(SelectedInstallableCount));
        OnPropertyChanged(nameof(InstallSelectedButtonText));
        OnPropertyChanged(nameof(CanInstallSelected));

        foreach (var mod in Mods)
        {
            mod.NotifyParentStateChanged();
        }
    }

    private async Task SetGameDirectoryAsync(string path, bool persist)
    {
        var (valid, normalizedPath) = await Task.Run(() =>
        {
            var isValid = GameDirectoryLocator.IsValidGameDirectory(path);
            var resolved = isValid ? GameDirectoryLocator.GetExactPathCasing(path) : path;
            if (persist && isValid)
            {
                _settings.LastGameDirectory = resolved;
                _settingsStore.Save(_settings);
            }
            return (isValid, resolved);
        });

        GameDirectory = normalizedPath;
        IsGameDirectoryValid = valid;

        await RefreshLocalModStatesAsync();
    }

    private async Task RefreshLocalModStatesAsync()
    {
        var candidateDir = !string.IsNullOrWhiteSpace(GameDirectory) ? GameDirectory : _settings.LastGameDirectory;
        var modSnapshots = Mods.ToList();

        var (resolvedDir, dirValid, nativeLinuxDir, bepInExInstalled, states, linuxStatus) = await Task.Run(() =>
        {
            var validDir = GameDirectoryLocator.IsValidGameDirectory(candidateDir)
                ? GameDirectoryLocator.GetExactPathCasing(candidateDir!)
                : GameDirectoryLocator.DetectGameDirectory(candidateDir);

            var isValid = !string.IsNullOrWhiteSpace(validDir);
            var nativeDir = !isValid && OperatingSystem.IsLinux()
                ? GameDirectoryLocator.DetectNativeLinuxGameDirectory(candidateDir)
                : null;

            if (isValid && !string.Equals(_settings.LastGameDirectory, validDir, StringComparison.Ordinal))
            {
                _settings.LastGameDirectory = validDir;
                _settingsStore.Save(_settings);
            }

            var steamStatus = SteamLaunchOptionsService.CheckStatus(validDir ?? nativeDir ?? candidateDir);
            if (!isValid)
            {
                var empty = modSnapshots.ToDictionary(
                    m => m.Definition.Id,
                    _ => new ModInstallState(false, false, null, []),
                    StringComparer.OrdinalIgnoreCase);
                return (nativeDir ?? candidateDir ?? string.Empty, false, nativeDir, false, empty, steamStatus);
            }

            var hasBep = ModInstallerService.IsBepInExInstalled(validDir);
            var map = new Dictionary<string, ModInstallState>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in modSnapshots)
            {
                map[mod.Definition.Id] = ModInstallerService.InspectModState(validDir!, mod.Definition);
            }
            return (validDir!, true, (string?)null, hasBep, map, steamStatus);
        });

        GameDirectory = resolvedDir;
        IsGameDirectoryValid = dirValid;
        _detectedNativeLinuxDirectory = nativeLinuxDir;
        ApplyLinuxLaunchStatus(linuxStatus, isInitialLoad: false);

        IsBepInExInstalled = bepInExInstalled;
        foreach (var mod in modSnapshots)
        {
            if (states.TryGetValue(mod.Definition.Id, out var state))
                mod.UpdateLocalState(state);
        }

        NotifyAllCommandStates();
    }

    private void ApplyLinuxLaunchStatus(SteamLaunchOptionStatus status, bool isInitialLoad)
    {
        _linuxLaunchStatus = status;
        IsLinuxLaunchOptionConfigured = status.State == SteamLaunchOptionState.Configured;

        if (status.State == SteamLaunchOptionState.Configured)
        {
            var toolLabel = string.IsNullOrWhiteSpace(status.DetectedProtonTool) ? "Proton" : status.DetectedProtonTool;
            LinuxLaunchOptionStatusText = $"Proton Setup: Configured ✓ ({toolLabel} + WINEDLLOVERRIDES)";
        }
        else if (status.State == SteamLaunchOptionState.NotConfigured)
        {
            if (status.IsLaunchOptionConfigured && !status.IsProtonConfigured)
                LinuxLaunchOptionStatusText = "Proton Setup: Launch option set, Proton runtime not forced";
            else if (!status.IsLaunchOptionConfigured && status.IsProtonConfigured)
                LinuxLaunchOptionStatusText = $"Proton Setup: Proton set ({status.DetectedProtonTool}), launch option missing";
            else
                LinuxLaunchOptionStatusText = "Proton Setup: Launch option & Proton runtime not set";
        }
        else if (status.State == SteamLaunchOptionState.NotFound)
        {
            LinuxLaunchOptionStatusText = "Proton Setup: Steam config not found";
        }
        else
        {
            LinuxLaunchOptionStatusText = string.Empty;
        }

        if (IsLinux && (isInitialLoad || !_userToggledLinuxBanner))
        {
            ShowLinuxHelper = !IsLinuxLaunchOptionConfigured && !_settings.DismissedLinuxBanner;
        }
    }

    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        IsProgressVisible = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Fetching mod catalog and GitHub releases...";

        try
        {
            var previouslySelectedIds = Mods.Where(m => m.IsSelected).Select(m => m.Definition.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var catalogResult = await _catalogService.Value.LoadCatalogAsync();

            Mods.Clear();
            foreach (var modDef in catalogResult.Mods)
            {
                var item = new ModItemViewModel(modDef, this)
                {
                    IsSelected = previouslySelectedIds.Contains(modDef.Id)
                };
                Mods.Add(item);
            }

            await RefreshLocalModStatesAsync();

            var releasesResult = await _releaseService.Value.FetchAllAsync(catalogResult.Mods, AppVersion);

            foreach (var item in Mods)
            {
                releasesResult.ReleasesByModId.TryGetValue(item.Definition.Id, out var releases);
                releasesResult.ErrorsByModId.TryGetValue(item.Definition.Id, out var err);
                item.UpdateReleases(releases ?? [], err);
            }

            if (releasesResult.InstallerUpdate is { IsUpdateAvailable: true } update)
            {
                HasInstallerUpdate = true;
                InstallerUpdateMessage = $"A newer GoI Mod Installer (v{update.LatestVersion}) is available (you have v{update.CurrentVersion}).";
                InstallerUpdateUrl = update.ReleasePageUrl;
            }
            else
            {
                HasInstallerUpdate = false;
                InstallerUpdateMessage = string.Empty;
                InstallerUpdateUrl = null;
            }

            if (!IsGameDirectoryValid)
            {
                if (_detectedNativeLinuxDirectory is not null)
                {
                    StatusMessage = IsLinuxLaunchOptionConfigured
                        ? "Native Linux build detected — open Steam to let it download the Windows (Proton) files, then click Refresh."
                        : "Native Linux build detected — close Steam, click 'Set in Steam' above, open Steam to download the Windows (Proton) files, then click Refresh.";
                }
                else
                {
                    StatusMessage = "Game directory not found — click Browse... to select your Guns of Icarus Online folder (or click Refresh after Steam finishes downloading).";
                }
            }
            else if (releasesResult.ErrorsByModId.Count > 0)
            {
                StatusMessage = releasesResult.ErrorsByModId.Values.First();
            }
            else
            {
                var sourceLabel = catalogResult.Source switch
                {
                    CatalogSource.Remote => "Ready (mod list synced from GitHub).",
                    CatalogSource.LocalCache => "Ready (using cached mod list).",
                    _ => "Ready."
                };
                StatusMessage = sourceLabel;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error refreshing releases: {ex.Message}";
        }
        finally
        {
            IsProgressVisible = false;
            IsProgressIndeterminate = false;
            IsBusy = false;
            NotifySelectionChanged();
            NotifyAllCommandStates();
        }
    }

    [RelayCommand]
    private async Task BrowseGameDirectoryAsync()
    {
        var folders = await _ownerWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select your Guns of Icarus Online folder",
            AllowMultiple = false
        });

        if (folders.Count == 0)
            return;

        var selectedPath = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(selectedPath))
            return;

        if (!GameDirectoryLocator.IsValidGameDirectory(selectedPath))
        {
            if (OperatingSystem.IsLinux() && GameDirectoryLocator.IsNativeLinuxGameDirectory(selectedPath))
            {
                _detectedNativeLinuxDirectory = selectedPath;
                GameDirectory = selectedPath;
                IsGameDirectoryValid = false;
                await RefreshLocalModStatesAsync();
                StatusMessage = "Selected folder has the native Linux build — switch to Proton via 'Set in Steam', open Steam to download the Windows files, then click Refresh.";
                return;
            }

            StatusMessage = $"Could not find {GameDirectoryLocator.GameExecutableName} in '{selectedPath}'. Please pick the Guns of Icarus Online game folder.";
            return;
        }

        await SetGameDirectoryAsync(selectedPath, persist: true);
        StatusMessage = $"Game directory set to {GameDirectory}.";
    }

    [RelayCommand]
    private void OpenGameDirectory()
    {
        if (!CanOpenGameDirectory)
            return;

        try
        {
            PlatformLauncher.OpenDirectory(GameDirectory);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open folder: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleLinuxHelper()
    {
        _userToggledLinuxBanner = true;
        ShowLinuxHelper = !ShowLinuxHelper;
        if (OperatingSystem.IsLinux() && !IsLinuxLaunchOptionConfigured)
        {
            _settings.DismissedLinuxBanner = !ShowLinuxHelper;
            _settingsStore.Save(_settings);
        }
    }

    [RelayCommand]
    private async Task ApplyLinuxLaunchOptionsAsync()
    {
        if (!IsLinux || IsBusy)
            return;

        if (SteamLaunchOptionsService.IsSteamRunning())
        {
            StatusMessage = "ERROR: Steam is currently running — please exit Steam completely first (Steam overwrites launch options on exit), then click Set in Steam again.";
            return;
        }

        var localTargets = _linuxLaunchStatus.UnconfiguredFiles;
        var protonTargets = _linuxLaunchStatus.UnconfiguredProtonFiles;

        if (localTargets.Count == 0 && protonTargets.Count == 0)
        {
            StatusMessage = "Steam launch option and Proton compatibility are already configured.";
            return;
        }

        var allTargetPaths = localTargets.Concat(protonTargets).ToList();
        var appLabels = string.Join(" and ", _linuxLaunchStatus.TargetAppIds.Select(SteamLaunchOptionsService.FormatAppLabel));
        var actions = new List<string>();
        if (localTargets.Count > 0)
            actions.Add($"• Set Launch Options for {appLabels} to include WINEDLLOVERRIDES=\"version=n,b\" %command% (preserving existing options)");
        if (protonTargets.Count > 0)
            actions.Add($"• Enable Proton compatibility for {appLabels} in config.vdf (using your default Proton or proton_experimental)");

        var dialog = new ConfirmDialog(
            title: "Configure Steam for Proton Automatically",
            message:
                "This will update your Steam config file(s):\n" +
                string.Join("\n", actions) + "\n\n" +
                "Backups (.goimodinstaller.bak) will be saved automatically. Make sure Steam is completely closed first. " +
                "(If the game was on the native Linux build, Steam will download the Windows files when you next open Steam.)",
            targetPath: string.Join(Environment.NewLine, allTargetPaths),
            confirmButtonText: "Set in Steam",
            isDanger: false);

        var confirm = await dialog.ShowDialog<ConfirmDialogResult?>(_ownerWindow);
        if (confirm is not { Confirmed: true })
            return;

        IsBusy = true;
        StatusMessage = "Updating Steam Proton configuration...";

        try
        {
            var targetAppIds = _linuxLaunchStatus.TargetAppIds;
            var currentDir = IsGameDirectoryValid ? GameDirectory : _detectedNativeLinuxDirectory;
            var result = await Task.Run(() => SteamLaunchOptionsService.ApplyToSteamConfigs(localTargets, protonTargets, targetAppIds));

            await RefreshLocalModStatesAsync();
            _userToggledLinuxBanner = false;
            ApplyLinuxLaunchStatus(_linuxLaunchStatus, isInitialLoad: false);

            if (result.Success && !IsGameDirectoryValid)
            {
                StatusMessage = "SUCCESS: Steam Proton configured! Open Steam to let it download the Windows game files, then click Refresh.";
            }
            else
            {
                StatusMessage = result.Message;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"ERROR updating Steam config: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            NotifyAllCommandStates();
        }
    }

    [RelayCommand]
    private async Task CopyLinuxLaunchOptionsAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(_ownerWindow)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(LinuxLaunchOptions);
                CopyLaunchOptionsText = "Copied!";
                StatusMessage = "Copied Steam Proton launch option to clipboard.";
                await Task.Delay(2000);
                CopyLaunchOptionsText = "Copy Launch Option";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Clipboard error: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenInstallerUpdatePage()
    {
        if (!string.IsNullOrWhiteSpace(InstallerUpdateUrl))
            OpenUrlSafe(InstallerUpdateUrl);
    }

    [RelayCommand]
    private void DismissInstallerUpdate()
    {
        HasInstallerUpdate = false;
    }

    [RelayCommand]
    private void OpenRepo() => OpenUrlSafe(RepoUrl);

    [RelayCommand]
    private async Task InstallSelectedAsync()
    {
        var targets = Mods.Where(m => m.IsSelected && m.LatestRelease is not null).ToList();
        if (targets.Count == 0)
            return;

        await InstallBatchAsync(targets, "selected mods");
    }

    [RelayCommand]
    private async Task UpdateAllAsync()
    {
        var targets = Mods.Where(m => m.CanUpdate && m.LatestRelease is not null).ToList();
        if (targets.Count == 0)
            return;

        await InstallBatchAsync(targets, "outdated mods");
    }

    public async Task InstallLatestModAsync(ModItemViewModel mod)
    {
        if (mod.LatestRelease is null)
            return;

        await InstallSingleReleaseAsync(mod, mod.LatestRelease);
    }

    public async Task OpenVersionSelectorAsync(ModItemViewModel mod)
    {
        if (IsBusy || !mod.HasReleases)
            return;

        var dialog = new VersionSelectWindow(mod.Definition.DisplayName, mod.Releases);
        var chosen = await dialog.ShowDialog<ModRelease?>(_ownerWindow);
        if (chosen is not null)
        {
            await InstallSingleReleaseAsync(mod, chosen);
        }
    }

    private async Task InstallSingleReleaseAsync(ModItemViewModel mod, ModRelease release)
    {
        if (!EnsureReadyForFileModification())
            return;

        IsBusy = true;
        IsProgressVisible = true;
        IsProgressIndeterminate = false;
        ProgressValue = 0;

        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                StatusMessage = p.Phase;
                if (p.Percent.HasValue)
                {
                    IsProgressIndeterminate = false;
                    ProgressValue = p.Percent.Value;
                }
                else
                {
                    IsProgressIndeterminate = true;
                }
            });

            await _installerService.Value.InstallModAsync(GameDirectory, mod.Definition, release, progress);
            StatusMessage = $"SUCCESS: Installed {mod.DisplayName} v{release.DisplayVersion}!";
        }
        catch (Exception ex)
        {
            StatusMessage = $"ERROR installing {mod.DisplayName}: {ex.Message}";
        }
        finally
        {
            IsProgressVisible = false;
            IsProgressIndeterminate = false;
            IsBusy = false;
            await RefreshLocalModStatesAsync();
        }
    }

    private async Task InstallBatchAsync(List<ModItemViewModel> targets, string label)
    {
        if (!EnsureReadyForFileModification())
            return;

        IsBusy = true;
        IsProgressVisible = true;
        IsProgressIndeterminate = false;
        ProgressValue = 0;

        var succeeded = new List<string>();
        var failed = new List<string>();

        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                var mod = targets[i];
                var release = mod.LatestRelease!;
                var indexPrefix = $"[{i + 1}/{targets.Count}] ";

                try
                {
                    var progress = new Progress<InstallProgress>(p =>
                    {
                        StatusMessage = indexPrefix + p.Phase;
                        if (p.Percent.HasValue)
                        {
                            IsProgressIndeterminate = false;
                            ProgressValue = ((i + p.Percent.Value / 100.0) / targets.Count) * 100.0;
                        }
                        else
                        {
                            IsProgressIndeterminate = true;
                        }
                    });

                    await _installerService.Value.InstallModAsync(GameDirectory, mod.Definition, release, progress);
                    succeeded.Add($"{mod.DisplayName} v{release.DisplayVersion}");
                }
                catch (Exception ex)
                {
                    failed.Add($"{mod.DisplayName} ({ex.Message})");
                }
            }

            if (failed.Count == 0)
            {
                StatusMessage = $"SUCCESS: Installed {string.Join(", ", succeeded)}.";
            }
            else if (succeeded.Count == 0)
            {
                StatusMessage = $"ERROR installing {label}: {string.Join("; ", failed)}";
            }
            else
            {
                StatusMessage = $"Installed {string.Join(", ", succeeded)} — failed: {string.Join("; ", failed)}";
            }
        }
        finally
        {
            IsProgressVisible = false;
            IsProgressIndeterminate = false;
            IsBusy = false;
            await RefreshLocalModStatesAsync();
        }
    }

    public async Task UninstallKeepSettingsAsync(ModItemViewModel mod)
    {
        if (!EnsureReadyForFileModification())
            return;

        IsBusy = true;
        StatusMessage = $"Removing {mod.DisplayName} DLL (keeping settings)...";

        try
        {
            await Task.Run(() => ModInstallerService.UninstallKeepSettings(GameDirectory, mod.Definition));
            StatusMessage = $"SUCCESS: Uninstalled {mod.DisplayName} and kept settings.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"ERROR uninstalling {mod.DisplayName}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            await RefreshLocalModStatesAsync();
        }
    }

    public async Task CleanUninstallAsync(ModItemViewModel mod)
    {
        if (!EnsureReadyForFileModification())
            return;

        var modDir = PathSafety.CombineUnderRoot(GameDirectory, mod.Definition.PluginDirectoryRelativePath);
        var hasExternalConfig = mod.PresentExternalConfigs.Count > 0;

        var message =
            $"This will permanently delete the entire {mod.DisplayName} plugin directory and all files inside it (including any local settings or assets stored there).\n\n" +
            $"If you want a backup, copy this folder somewhere OUTSIDE the BepInEx plugins directory first.";

        string? checkboxLabel = null;
        string? checkboxNote = null;
        if (hasExternalConfig)
        {
            var cfgList = string.Join(", ", mod.PresentExternalConfigs.Select(PathSafety.ToDisplayPath));
            checkboxLabel = $"Also delete config file(s): {cfgList}";
            checkboxNote = mod.Definition.ConfigWarningNote;
        }

        var dialog = new ConfirmDialog(
            title: $"Clean Uninstall {mod.DisplayName}",
            message: message,
            targetPath: modDir,
            confirmButtonText: "Delete Permanently",
            isDanger: true,
            optionCheckboxLabel: checkboxLabel,
            optionCheckboxWarning: checkboxNote);

        var result = await dialog.ShowDialog<ConfirmDialogResult?>(_ownerWindow);
        if (result is not { Confirmed: true })
            return;

        IsBusy = true;
        StatusMessage = $"Deleting {mod.DisplayName} directory...";

        try
        {
            await Task.Run(() => ModInstallerService.UninstallClean(
                GameDirectory,
                mod.Definition,
                deleteExternalConfigs: result.OptionChecked));

            StatusMessage = result.OptionChecked
                ? $"SUCCESS: Cleanly uninstalled {mod.DisplayName} and its config file(s)."
                : $"SUCCESS: Cleanly uninstalled {mod.DisplayName}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"ERROR running Clean Uninstall on {mod.DisplayName}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            await RefreshLocalModStatesAsync();
        }
    }

    [RelayCommand]
    private async Task UninstallBepInExAsync()
    {
        if (!EnsureReadyForFileModification())
            return;

        var installedMods = Mods.Where(m => m.IsInstalled || m.HasModDirectory).Select(m => m.DisplayName).ToList();
        var modsSummary = installedMods.Count > 0
            ? $"Currently present mods that will also be deleted: {string.Join(", ", installedMods)}.\n\n"
            : string.Empty;

        var message =
            $"This will completely remove the BepInEx mod loader (BepInEx\\, version.dll, doorstop_config.ini, changelog.txt) from your game folder.\n\n" +
            modsSummary +
            $"ALL installed mods, settings, CustomKit models, and CustomKit ClientAuthToken inside BepInEx will be permanently deleted!";

        var dialog = new ConfirmDialog(
            title: "Uninstall BepInEx Mod Loader",
            message: message,
            targetPath: Path.Combine(GameDirectory, "BepInEx"),
            confirmButtonText: "Remove BepInEx Completely",
            isDanger: true);

        var result = await dialog.ShowDialog<ConfirmDialogResult?>(_ownerWindow);
        if (result is not { Confirmed: true })
            return;

        IsBusy = true;
        StatusMessage = "Removing BepInEx mod loader...";

        try
        {
            await Task.Run(() => ModInstallerService.UninstallBepInEx(GameDirectory));
            StatusMessage = "SUCCESS: Completely removed BepInEx mod loader.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"ERROR removing BepInEx: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            await RefreshLocalModStatesAsync();
        }
    }

    public void OpenModDirectory(ModItemViewModel mod)
    {
        if (!IsGameDirectoryValid)
            return;

        try
        {
            var modDir = PathSafety.CombineUnderRoot(GameDirectory, mod.Definition.PluginDirectoryRelativePath);
            PlatformLauncher.OpenDirectory(modDir);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open mod folder: {ex.Message}";
        }
    }

    public void OpenUrlSafe(string url)
    {
        try
        {
            PlatformLauncher.OpenUrl(url);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open browser: {ex.Message}";
        }
    }

    private bool EnsureReadyForFileModification()
    {
        if (IsBusy)
            return false;

        if (!IsGameDirectoryValid)
        {
            StatusMessage = "ERROR: Please select a valid Guns of Icarus Online game folder first.";
            return false;
        }

        if (GameProcessDetector.IsGameRunning())
        {
            StatusMessage = "ERROR: Guns of Icarus Online is currently running — please close the game first!";
            return false;
        }

        return true;
    }
}
