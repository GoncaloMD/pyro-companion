using Companion.Core;

namespace Companion.App;

/// <summary>
/// Unhandled errors go to <c>crash.log</c> in the data folder (M7): the type, message and stack, never a user's data
/// (exceptions here carry paths and ids at most). The user attaches it to a bug report.
/// </summary>
internal static class CrashLog
{
    private static readonly string Path = System.IO.Path.Combine(CompanionOptions.FromEnvironment().DataDirectory, "crash.log");

    public static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("unhandled", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Write("unobserved task", e.Exception); e.SetObserved(); };
    }

    public static void Write(string where, Exception? e)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            if (File.Exists(Path) && new FileInfo(Path).Length > 1 << 20) File.Move(Path, Path + ".1", overwrite: true);
            File.AppendAllText(Path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} [{where}] {typeof(CrashLog).Assembly.GetName().Version} on {Environment.OSVersion}{Environment.NewLine}{e}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception) { }   // the crash log must never crash
    }
}
