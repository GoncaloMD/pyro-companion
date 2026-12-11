using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Companion.Contracts;
using Companion.Sources.Arena;

namespace Companion.App;

/// <summary>What fixes an issue: the status window turns it into a button.</summary>
internal enum Fix { None, Link, ScreenName, Update }

/// <summary>
/// Something that stops matches being logged (or soon will). <see cref="Key"/> tells issues apart, so the tray opens the
/// status window once per new one. <see cref="Blocking"/>: opens it unasked (the update has its own offer windows).
/// </summary>
internal sealed record Issue(string Key, string Text, Fix Fix, string? FixLabel, bool Blocking = true)
{
    public static IReadOnlyList<Issue> From(AppSnapshot s, Updates updates)
    {
        var list = new List<Issue>();
        if (!s.Linked)
            list.Add(s.LinkLost
                ? new Issue("link-lost", "Pyro Ledger cut this computer off (unlinked from Settings, or the sign-in expired). Its matches wait here until you link it again.", Fix.Link, "Link again")
                : new Issue("not-linked", "This computer isn't linked to Pyro Ledger, so its matches wait here. Each computer logs only the matches played on it: link every one you play on.", Fix.Link, "Link…"));
        if (s.Sources.GetValueOrDefault(ArenaLiveSource.SourceId) is { State: SourceState.NeedsSetting } arena)
            list.Add(new Issue("arena-setting", "Arena: " + (arena.Detail ?? "needs a setting changed"), Fix.None, null));
        if (s.MtgoNeedsName)
            list.Add(new Issue("mtgo-name", "MTGO: set your screen name, so the companion knows which side of each game is you.", Fix.ScreenName, "Set screen name…"));
        if (s.UpdateNeeded is { } min)
            list.Add(new Issue("update", $"Pyro Ledger needs version {min} or later to keep logging your matches.", Fix.Update,
                updates.ReadyVersion is not null ? "Restart to update" : updates.AvailableVersion is not null ? "Download" : null, Blocking: false));
        return list;
    }
}

/// <summary>What the status window's buttons do (the tray owns the runtime and the other windows).</summary>
internal sealed record StatusActions(Action Link, Action SetScreenName, Action Update, Action OpenEvents, Action ReportProblem, Action OpenLogs);

/// <summary>
/// The companion's own window (the tray's "Pyro Companion…", or a click on the icon): what needs fixing first, then
/// the sources, the matches and the game records, with the logs folder and "Report a problem". Opened unasked when a
/// new blocking issue appears. Rebuilt only when what it shows changes.
/// </summary>
internal sealed class StatusWindow : Window
{
    private readonly Func<AppSnapshot> _snapshot;
    private readonly Updates _updates;
    private readonly string _title;
    private readonly StatusActions _actions;
    private readonly StackPanel _body = new() { Spacing = 8 };
    private string? _shown;

    public StatusWindow(Func<AppSnapshot> snapshot, Updates updates, string title, StatusActions actions)
    {
        (_snapshot, _updates, _title, _actions) = (snapshot, updates, title, actions);
        Title = "Pyro Companion";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = Ui.Icon();

        var logs = new Button { Content = "Open logs folder" };
        var report = new Button { Content = "Report a problem…" };
        var close = new Button { Content = "Close", IsCancel = true };
        logs.Click += (_, _) => _actions.OpenLogs();
        report.Click += (_, _) => _actions.ReportProblem();
        close.Click += (_, _) => Close();
        var root = new StackPanel { Spacing = 14 };
        root.Children.Add(_body);
        root.Children.Add(Ui.Buttons(logs, report, close));
        Content = new Border { Padding = new Thickness(20), Child = root };

        Refresh();
        var timer = DispatcherTimer.Run(() => { Refresh(); return true; }, TimeSpan.FromSeconds(1));
        Closed += (_, _) => timer.Dispose();
    }

    private void Refresh()
    {
        var s = _snapshot();
        var issues = Issue.From(s, _updates);
        var rows = Rows(s);
        // Rebuilt only when something shown changed: buttons don't move under the pointer every second
        var shown = string.Join('\n', issues.Select(i => $"{i.Key}|{i.Text}|{i.FixLabel}").Concat(rows.Select(r => $"{r.Section}|{r.Label}|{r.Value}|{r.Action}")));
        if (shown == _shown) return;
        _shown = shown;

        _body.Children.Clear();
        _body.Children.Add(Ui.Heading(_title));
        foreach (var issue in issues) _body.Children.Add(IssueBox(issue));
        foreach (var section in rows.GroupBy(r => r.Section))
        {
            _body.Children.Add(Ui.Section(section.Key));
            foreach (var row in section) _body.Children.Add(Row(row));
        }
    }

    private Control IssueBox(Issue issue)
    {
        var panel = new DockPanel();
        if (issue.FixLabel is { } label && issue.Fix != Fix.None)
        {
            var button = new Button { Content = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            button.Click += (_, _) => (issue.Fix switch
            {
                Fix.Link => _actions.Link,
                Fix.ScreenName => _actions.SetScreenName,
                _ => _actions.Update,
            })();
            DockPanel.SetDock(button, Dock.Right);
            panel.Children.Add(button);
        }
        panel.Children.Add(Ui.Text(issue.Text));
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xB7, 0x4D)),   // the ledger's amber, faint
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xB7, 0x4D)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8),
            Child = panel,
        };
    }

    private Control Row(StatusRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*,Auto") };
        var label = new TextBlock { Text = row.Label, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
        var value = Ui.Text(row.Value);
        value.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(value, 1);
        grid.Children.Add(label);
        grid.Children.Add(value);
        if (row.Action is { } action)
        {
            var button = new Button { Content = action, Margin = new Thickness(8, 0, 0, 0) };
            button.Click += (_, _) => _actions.OpenEvents();
            Grid.SetColumn(button, 2);
            grid.Children.Add(button);
        }
        return grid;
    }

    /// <summary>One line of the window. <see cref="Action"/>: a button's label (only Needs attention has one).</summary>
    private sealed record StatusRow(string Section, string Label, string Value, string? Action = null);

    private static List<StatusRow> Rows(AppSnapshot s)
    {
        const string sources = "Logging", matches = "Matches", records = "Game records";
        var rows = new List<StatusRow>
        {
            new(sources, "Arena", Ui.Arena(s)),
            new(sources, "MTGO", Ui.Mtgo(s)),
            new(sources, "MTGO add-on", Ui.Addon(s)),
            new(sources, "Pyro Ledger", s.Linked ? "linked" : "not linked"),
            new(matches, "To send", s.Queued > 0 ? $"{s.Queued} waiting on this computer" : "all sent"),
        };
        if (s.Linked) rows.Add(new(matches, "Needs attention", s.AttentionCount is { } n ? n == 0 ? "nothing" : $"{n} {(n == 1 ? "match" : "matches")}" : "…", "Open Events"));
        if (s.Logged is { } logged) rows.Add(new(matches, "Last logged", logged.Text));

        var u = s.Uploads;
        rows.Add(new(records, "On this computer", s.Recordings > 0 ? $"{s.Recordings} ({Ui.Size(s.RecordingBytes)})" : "none yet"));
        if (!s.Recording) rows.Add(new(records, "Recording", "off"));
        if (u.OnServer > 0) rows.Add(new(records, "On Pyro Ledger", $"{u.OnServer}"));
        if (u.Waiting > 0)
            rows.Add(new(records, "To upload", u.Failing > 0 ? $"{u.Waiting} waiting, {u.Failing} failing ({u.LastError ?? "no answer"})" : $"{u.Waiting} waiting"));
        if (u.Paused > 0) rows.Add(new(records, "Paused", $"{u.Paused} (paused by Pyro Ledger)"));
        if (u.LocalOnly > 0) rows.Add(new(records, "Kept here only", $"{u.LocalOnly}"));
        return rows;
    }
}

/// <summary>"Report a problem": a title and what happened, sent with the companion's state (never its logs).</summary>
internal static class ReportWindow
{
    public static Window Create(Func<string, string, Task<string?>> send, Action openLogs)
    {
        var title = new TextBox { PlaceholderText = "What went wrong, in a few words" };
        var text = new TextBox { PlaceholderText = "What happened, and when", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 140 };
        var result = Ui.Text("");
        result.IsVisible = false;
        var logs = new Button { Content = "Open logs folder" };
        var sendButton = new Button { Content = "Send", IsDefault = true };
        var close = new Button { Content = "Close", IsCancel = true };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Ui.Heading("Report a problem"));
        panel.Children.Add(Ui.Text("Sent with the companion's state (versions, sources, counts), never your logs."));
        panel.Children.Add(title);
        panel.Children.Add(text);
        panel.Children.Add(result);
        panel.Children.Add(Ui.Buttons(logs, close, sendButton));
        var window = Ui.Dialog("Pyro Companion: report a problem", panel);
        logs.Click += (_, _) => openLogs();
        close.Click += (_, _) => window.Close();
        sendButton.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(title.Text) || string.IsNullOrWhiteSpace(text.Text))
            {
                (result.Text, result.IsVisible) = ("Add a title and what happened.", true);
                return;
            }
            sendButton.IsEnabled = false;
            (result.Text, result.IsVisible) = ("Sending…", true);
            var error = await send(title.Text.Trim(), text.Text.Trim());
            if (error is null)
            {
                result.Text = "Sent. Thank you!";
                sendButton.IsVisible = false;
                title.IsEnabled = text.IsEnabled = false;
            }
            else
            {
                result.Text = error;
                sendButton.IsEnabled = true;
            }
        };
        return window;
    }
}
