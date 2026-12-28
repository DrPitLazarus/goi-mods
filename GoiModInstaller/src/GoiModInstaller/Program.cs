using Avalonia;

namespace GoiModInstaller;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                // Skip ANGLE/Direct3D11 GPU context init for instant cold startup on Windows.
                RenderingMode = [Win32RenderingMode.Software]
            });
}
