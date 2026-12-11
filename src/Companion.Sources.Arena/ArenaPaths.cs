using System.Text.RegularExpressions;

namespace Companion.Sources.Arena;

/// <summary>Where Arena keeps its log and its install (architecture §6.1).</summary>
public static partial class ArenaPaths
{
    public static string DefaultLogDirectory() => OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "Wizards Of The Coast", "MTGA")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Wizards Of The Coast", "MTGA");

    [GeneratedRegex(@"'(?<dir>[^']+?)[/\\]MTGA_Data[/\\]")]
    private static partial Regex MtgaDataPath();

    /// <summary>The install directory, from the first lines of Player.log (e.g. <c>Mono path[0] = '…/MTGA/MTGA_Data/Managed'</c>).</summary>
    public static string? FindInstallDirectory(string logPath, int maxLines = 50)
    {
        using var reader = OpenShared(logPath);
        for (int i = 0; i < maxLines && reader.ReadLine() is { } line; i++)
        {
            var m = MtgaDataPath().Match(line);
            if (m.Success) return m.Groups["dir"].Value;
        }
        return null;
    }

    /// <summary>Opens a log Arena may still be writing to.</summary>
    public static StreamReader OpenShared(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
}
