using Avalonia;
using Companion.Core;
using Velopack;

namespace Companion.App;

// Pyro Companion: the tray app (architecture §5, M6). No main window: a tray icon whose menu shows each source's
// status and the needs-attention count, plus small windows (the first-run terms, the MTGO add-on notice, the MTGO screen name).
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Must run first: Velopack's install / update hooks. Uninstalling removes our own "Start with Windows" value,
        // which Velopack doesn't know about (spike 6's leftover).
        var velopack = VelopackApp.Build();
        if (OperatingSystem.IsWindows()) velopack = velopack.OnBeforeUninstallFastCallback(_ => Autostart.Set(false));
        velopack.Run();
        CrashLog.Install();

        // One companion per data folder: two would share the store and run two MTGO agents
        var folder = CompanionOptions.FromEnvironment().DataDirectory.ToLowerInvariant();
        var name = "PyroCompanion-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder)))[..16];
        using var single = new Mutex(initiallyOwned: true, name, out var first);
        if (!first) return 0;

        AppBuilder.Configure<TrayApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        return 0;
    }
}
