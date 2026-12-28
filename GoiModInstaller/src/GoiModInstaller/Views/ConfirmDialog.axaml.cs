using Avalonia.Controls;
using Avalonia.Interactivity;

namespace GoiModInstaller.Views;

public sealed record ConfirmDialogResult(bool Confirmed, bool OptionChecked);

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public ConfirmDialog(
        string title,
        string message,
        string? targetPath = null,
        string confirmButtonText = "Confirm",
        bool isDanger = false,
        string? optionCheckboxLabel = null,
        string? optionCheckboxWarning = null) : this()
    {
        Title = title;
        TitleHeader.Text = title;
        MessageText.Text = message;

        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            TargetPathText.Text = targetPath;
            PathBorder.IsVisible = true;
        }
        else
        {
            PathBorder.IsVisible = false;
        }

        if (!string.IsNullOrWhiteSpace(optionCheckboxLabel))
        {
            OptionPanel.IsVisible = true;
            OptionCheckBox.Content = optionCheckboxLabel;
            OptionCheckBox.IsChecked = false;

            if (!string.IsNullOrWhiteSpace(optionCheckboxWarning))
            {
                OptionWarningText.Text = optionCheckboxWarning;
                OptionWarningText.IsVisible = true;
            }
        }

        ConfirmButton.Content = confirmButtonText;
        if (!isDanger)
        {
            ConfirmButton.Classes.Remove("goi-danger");
            ConfirmButton.Classes.Add("goi-primary");
        }
    }

    private void ConfirmButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(new ConfirmDialogResult(true, OptionCheckBox.IsChecked == true));
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e)
    {
        Close(new ConfirmDialogResult(false, false));
    }
}
