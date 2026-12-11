using Microsoft.Win32;

namespace Companion.App;

/// <summary>"Start with Windows": the per-user Run key (no admin), off by default (spike 6).</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "PyroCompanion";

    public static bool Enabled
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
    }

    /// <summary>
    /// Points at Velopack's launcher (named after the pack title, one folder above <c>current\</c>) so it survives
    /// updates; a dev run points at this exe.
    /// </summary>
    public static void Set(bool on)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (!on) { key.DeleteValue(RunValue, throwOnMissingValue: false); return; }
        var current = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetDirectoryName(current);
        var launcher = Path.GetFileName(current) == "current" && root is not null
            ? Directory.EnumerateFiles(root, "*.exe").FirstOrDefault(f => !Path.GetFileName(f).Equals("Update.exe", StringComparison.OrdinalIgnoreCase))
            : null;
        key.SetValue(RunValue, $"\"{launcher ?? Environment.ProcessPath}\"");
    }
}
