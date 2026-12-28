using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GoiModInstaller.Core.Models;
using GoiModInstaller.Core.Services;

namespace GoiModInstaller.ViewModels;

public sealed partial class ModItemViewModel : ObservableObject
{
    private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#62B86A"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#E5A93B"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#9B8E71"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#D9534F"));

    private readonly MainWindowViewModel _parent;

    public ModDefinition Definition { get; }

    public string DisplayName => Definition.DisplayName;
    public string Description => Definition.Description;
    public string PluginDirectoryDisplay => PathSafety.ToDisplayPath(Definition.PluginDirectoryRelativePath);

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _installedVersionText = "N/A";

    [ObservableProperty]
    private string _latestVersionText = "Loading...";

    [ObservableProperty]
    private string _statusText = "Checking...";

    [ObservableProperty]
    private IBrush _statusBrush = MutedBrush;

    [ObservableProperty]
    private string _primaryActionText = "Install";

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private bool _hasModDirectory;

    [ObservableProperty]
    private bool _hasReleases;

    [ObservableProperty]
    private bool _canUpdate;

    [ObservableProperty]
    private IReadOnlyList<string> _presentExternalConfigs = [];

    [ObservableProperty]
    private string? _releaseError;

    public IReadOnlyList<ModRelease> Releases { get; private set; } = [];
    public ModRelease? LatestRelease => Releases.Count > 0 ? Releases[0] : null;

    public bool CanInstallLatest => !_parent.IsBusy && _parent.IsGameDirectoryValid && HasReleases;
    public bool CanChooseVersion => !_parent.IsBusy && _parent.IsGameDirectoryValid && HasReleases;
    public bool CanUninstallKeepSettings => !_parent.IsBusy && _parent.IsGameDirectoryValid && IsInstalled;
    public bool CanCleanUninstall => !_parent.IsBusy && _parent.IsGameDirectoryValid && (HasModDirectory || PresentExternalConfigs.Count > 0);
    public bool CanOpenModDirectory => _parent.IsGameDirectoryValid && HasModDirectory;

    public ModItemViewModel(ModDefinition definition, MainWindowViewModel parent)
    {
        Definition = definition;
        _parent = parent;
    }

    partial void OnIsSelectedChanged(bool value)
    {
        _parent.NotifySelectionChanged();
    }

    public void UpdateReleases(IReadOnlyList<ModRelease> releases, string? error)
    {
        Releases = releases;
        ReleaseError = error;
        HasReleases = releases.Count > 0;

        if (!string.IsNullOrWhiteSpace(error))
        {
            LatestVersionText = "Unavailable";
        }
        else if (releases.Count == 0)
        {
            LatestVersionText = "No releases yet";
        }
        else
        {
            LatestVersionText = releases[0].DisplayVersion;
        }

        RecomputeStatus();
    }

    public void UpdateLocalState(ModInstallState state)
    {
        IsInstalled = state.IsPluginFilePresent;
        HasModDirectory = state.IsPluginDirectoryPresent;
        PresentExternalConfigs = state.PresentExternalConfigPaths;
        InstalledVersionText = state.IsPluginFilePresent
            ? (state.InstalledVersion ?? "Unknown")
            : "N/A";

        RecomputeStatus();
    }

    public void NotifyParentStateChanged()
    {
        OnPropertyChanged(nameof(CanInstallLatest));
        OnPropertyChanged(nameof(CanChooseVersion));
        OnPropertyChanged(nameof(CanUninstallKeepSettings));
        OnPropertyChanged(nameof(CanCleanUninstall));
        OnPropertyChanged(nameof(CanOpenModDirectory));
    }

    private void RecomputeStatus()
    {
        CanUpdate = false;

        if (!string.IsNullOrWhiteSpace(ReleaseError))
        {
            StatusText = IsInstalled ? "Installed (offline)" : "Error loading releases";
            StatusBrush = IsInstalled ? WarningBrush : DangerBrush;
            PrimaryActionText = IsInstalled ? "Reinstall" : "Install";
        }
        else if (!IsInstalled)
        {
            StatusText = HasReleases ? "Not installed" : "No releases yet";
            StatusBrush = MutedBrush;
            PrimaryActionText = "Install";
        }
        else if (!HasReleases)
        {
            StatusText = "Installed (no releases)";
            StatusBrush = MutedBrush;
            PrimaryActionText = "Install";
        }
        else if (LatestRelease is not null && VersionHelper.IsOutdated(InstalledVersionText, LatestRelease.NormalizedVersion))
        {
            CanUpdate = true;
            StatusText = "Update available";
            StatusBrush = WarningBrush;
            PrimaryActionText = "Update";
        }
        else
        {
            StatusText = "Up to date";
            StatusBrush = SuccessBrush;
            PrimaryActionText = "Reinstall";
        }

        NotifyParentStateChanged();
    }

    [RelayCommand]
    private Task InstallLatestAsync() => _parent.InstallLatestModAsync(this);

    [RelayCommand]
    private Task SelectVersionAsync() => _parent.OpenVersionSelectorAsync(this);

    [RelayCommand]
    private Task UninstallKeepSettingsAsync() => _parent.UninstallKeepSettingsAsync(this);

    [RelayCommand]
    private Task CleanUninstallAsync() => _parent.CleanUninstallAsync(this);

    [RelayCommand]
    private void OpenModDirectory() => _parent.OpenModDirectory(this);

    [RelayCommand]
    private void OpenGitHub() => _parent.OpenUrlSafe(Definition.ProjectPageUrl);
}
