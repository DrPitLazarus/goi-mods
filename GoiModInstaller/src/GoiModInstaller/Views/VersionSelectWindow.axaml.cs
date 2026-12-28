using Avalonia.Controls;
using Avalonia.Interactivity;
using GoiModInstaller.Core.Models;
using GoiModInstaller.Core.Services;

namespace GoiModInstaller.Views;

public sealed record ReleaseOptionItem(ModRelease Release, string Label);

public partial class VersionSelectWindow : Window
{
    private readonly List<ReleaseOptionItem> _items = [];

    public VersionSelectWindow()
    {
        InitializeComponent();
    }

    public VersionSelectWindow(string modDisplayName, IReadOnlyList<ModRelease> releases) : this()
    {
        Title = $"Select {modDisplayName} Version";
        HeaderText.Text = $"Install {modDisplayName} Version";

        for (var i = 0; i < releases.Count; i++)
        {
            var rel = releases[i];
            var latestTag = i == 0 ? " (Latest)" : string.Empty;
            var dateStr = rel.PublishedAt.HasValue ? $" — {rel.PublishedAt.Value:yyyy-MM-dd}" : string.Empty;
            var label = $"v{rel.DisplayVersion}  [{rel.TagName}]{dateStr}{latestTag}";
            _items.Add(new ReleaseOptionItem(rel, label));
        }

        VersionsComboBox.ItemsSource = _items;
        if (_items.Count > 0)
            VersionsComboBox.SelectedIndex = 0;

        InstallButton.IsEnabled = _items.Count > 0;
        ReleasePageButton.IsEnabled = _items.Count > 0;
    }

    private ReleaseOptionItem? SelectedItem => VersionsComboBox.SelectedItem as ReleaseOptionItem;

    private void VersionsComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var hasSelection = SelectedItem is not null;
        InstallButton.IsEnabled = hasSelection;
        ReleasePageButton.IsEnabled = hasSelection;
    }

    private void ReleasePageButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedItem is null)
            return;

        try
        {
            PlatformLauncher.OpenUrl(SelectedItem.Release.ReleasePageUrl);
        }
        catch
        {
            // Ignore launcher error inside modal.
        }
    }

    private void InstallButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(SelectedItem?.Release);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
