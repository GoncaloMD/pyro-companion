using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Companion.Contracts;
using Companion.Sources.Arena;
using Companion.Sources.Mtgo;

namespace Companion.App;

/// <summary>The companion's window parts and status wording, shared by the tray menu and every window.</summary>
internal static class Ui
{
    public static WindowIcon Icon() => new(AssetLoader.Open(new Uri("avares://PyroCompanion/Assets/icon.png")));

    public static Window Dialog(string title, Control content) => new()
    {
        Title = title,
        Width = 460,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterScreen,
        Icon = Icon(),
        Content = new Border { Padding = new Thickness(20), Child = content },
    };

    public static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    public static TextBlock Heading(string text) => new() { Text = text, FontSize = 18, FontWeight = FontWeight.SemiBold };

    public static TextBlock Section(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) };

    public static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public static string Size(long bytes) =>
        bytes >= 1 << 30 ? $"{bytes / (double)(1 << 30):F1} GB" : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):F1} MB" : $"{Math.Max(1, bytes >> 10)} KB";

    // ---- status wording ---------------------------------------------------------------------------------------------

    public static string Arena(AppSnapshot s) => SourceLine(s.Sources.GetValueOrDefault(ArenaLiveSource.SourceId), "starting");

    public static string Mtgo(AppSnapshot s) =>
        s.MtgoNeedsName ? "set your screen name" : SourceLine(s.Sources.GetValueOrDefault(MtgoFileSource.SourceId), "starting");

    private static string SourceLine(SourceStatus? status, string none) => status switch
    {
        null => none,
        { State: SourceState.Watching } => "watching",
        { State: SourceState.NeedsSetting, Detail: { } d } => d,
        { Detail: { } d } => d,
        { State: var st } => st.ToString().ToLowerInvariant(),
    };

    public static string Addon(AppSnapshot s) => (s.AddonOn, s.ServerAllowsAgent, s.Agent) switch
    {
        (false, _, _) => "off",
        (_, false, _) => "switched off by Pyro Ledger",
        (_, _, AgentState.Watching) => "reading MTGO",
        (_, _, AgentState.Paused) => "paused (MTGO not responding)",
        (_, _, AgentState.Starting) => "starting",
        (_, _, AgentState.WaitingForMtgo) => "waiting for MTGO",
        (_, _, AgentState.Stopped) => s.AgentDetail ?? "stopped",
        _ => "off",
    };
}
