using System.Diagnostics;

namespace GoiModInstaller.Core.Services;

public static class GameProcessDetector
{
    private const string GameProcessName = "GunsOfIcarusOnline";

    public static bool IsGameRunning()
    {
        var currentPid = Environment.ProcessId;

        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == currentPid)
                        continue;

                    var name = proc.ProcessName;
                    if (name.Equals(GameProcessName, StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(GameProcessName + ".exe", StringComparison.OrdinalIgnoreCase) ||
                        // Linux /proc/<pid>/comm truncates process names to 15 chars ("GunsOfIcarusOnl").
                        (OperatingSystem.IsLinux() && name.StartsWith("GunsOfIcarusOnl", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Process may have exited or denied access.
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore enumeration failure and try Linux /proc scan below.
        }

        if (OperatingSystem.IsLinux())
        {
            return IsRunningInLinuxProc(currentPid);
        }

        return false;
    }

    private static bool IsRunningInLinuxProc(int currentPid)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                var leaf = Path.GetFileName(dir);
                if (!int.TryParse(leaf, out var pid) || pid == currentPid)
                    continue;

                var cmdlinePath = Path.Combine(dir, "cmdline");
                try
                {
                    var cmdline = File.ReadAllText(cmdlinePath);
                    if (IsGameCmdline(cmdline))
                        return true;
                }
                catch
                {
                    // Process exited or permission denied.
                }
            }
        }
        catch
        {
            // Ignore /proc errors.
        }

        return false;
    }

    /// <summary>
    /// Checks whether a NUL-separated Linux /proc/&lt;pid&gt;/cmdline string references the actual
    /// GunsOfIcarusOnline executable (Windows .exe under Proton/Wine or native Linux binary)
    /// without false-triggering on arbitrary paths or arguments.
    /// </summary>
    public static bool IsGameCmdline(string? rawCmdline)
    {
        if (string.IsNullOrWhiteSpace(rawCmdline))
            return false;

        foreach (var rawToken in rawCmdline.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = rawToken.Trim().Trim('"', '\'');
            if (token.Length == 0)
                continue;

            var normalized = token.Replace('\\', '/');
            var lastSlash = normalized.LastIndexOf('/');
            var fileName = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;

            if (fileName.Equals(GameProcessName, StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals(GameProcessName + ".exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals(GameProcessName + ".x86", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals(GameProcessName + ".x86_64", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
