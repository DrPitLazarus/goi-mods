using System.Diagnostics;

namespace GoiModInstaller.Core.Services;

public static class GameProcessDetector
{
    private const string GameProcessName = "GunsOfIcarusOnline";

    public static bool IsGameRunning()
    {
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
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
            return IsRunningInLinuxProc();
        }

        return false;
    }

    private static bool IsRunningInLinuxProc()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                var leaf = Path.GetFileName(dir);
                if (!int.TryParse(leaf, out _))
                    continue;

                var cmdlinePath = Path.Combine(dir, "cmdline");
                try
                {
                    var cmdline = File.ReadAllText(cmdlinePath);
                    if (cmdline.Contains("GunsOfIcarusOnline", StringComparison.OrdinalIgnoreCase))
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
}
