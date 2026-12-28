using System.Diagnostics;

namespace GoiModInstaller.Core.Services;

public static class PlatformLauncher
{
    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only http/https URLs can be opened.", nameof(url));
        }

        OpenTarget(uri.AbsoluteUri);
    }

    public static void OpenDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            throw new DirectoryNotFoundException($"Directory not found: {directoryPath}");

        OpenTarget(Path.GetFullPath(directoryPath));
    }

    private static void OpenTarget(string target)
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        else if (OperatingSystem.IsMacOS())
        {
            var psi = new ProcessStartInfo("open") { UseShellExecute = false };
            psi.ArgumentList.Add(target);
            Process.Start(psi);
        }
        else if (OperatingSystem.IsLinux())
        {
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(target);
            Process.Start(psi);
        }
        else
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
    }
}
