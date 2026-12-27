using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Companion.App;

/// <summary>
/// The tray icon and its menu (M6): one status line per source, the add-on's state, the last match logged on its own
/// ("Logged: Izzet vs Rakdos, 2-1", with Name it… / Open; E3), "N need attention" (opens Events, where they're pinned), link / unlink,
/// the MTGO add-on toggle, the MTGO screen name, Start with Windows, Quit; "Open Pyro Companion…" (or a click on the
/// icon) opens the <see cref="StatusWindow"/>. The only windows it opens unasked are first-run ones, the status window
/// when a new blocking <see cref="Issue"/> appears (not linked, a setting a game needs), and the update offer
/// (found → Download?, downloaded → Restart?); an interrupted MTGO match is one quiet line (§7.5 point 8).
/// </summary>
internal sealed class TrayApp : Application
{
    private AppRuntime _runtime = null!;
    private TrayIcon _tray = null!;
    private readonly NativeMenuItem _title = new() { IsEnabled = false };
    private readonly NativeMenuItem _openStatus = new("Open Pyro Companion…");
    private readonly NativeMenuItem _arena = new() { IsEnabled = false };
    private readonly NativeMenuItem _mtgo = new() { IsEnabled = false };
    private readonly NativeMenuItem _addonLine = new() { IsEnabled = false };
    private readonly NativeMenuItem _update = new() { IsEnabled = false, IsVisible = false };
    private readonly NativeMenuItem _updateAction = new() { IsVisible = false };
    private Updates _updates = null!;
    private readonly NativeMenuItem _logged = new() { IsEnabled = false, IsVisible = false };
    private readonly NativeMenuItem _loggedName = new("Name it…") { IsVisible = false };
    private readonly NativeMenuItem _loggedOpen = new("Open") { IsVisible = false };
    private readonly NativeMenuItem _inbox = new();
    private readonly NativeMenuItem _link = new();
    private readonly NativeMenuItem _addon = new("MTGO add-on") { ToggleType = MenuItemToggleType.CheckBox };
    private readonly NativeMenuItem _name = new("Set MTGO screen name…");
    private readonly NativeMenuItem _record = new("Keep full game records") { ToggleType = MenuItemToggleType.CheckBox };
    private readonly NativeMenuItem _autostart = new("Start with Windows") { ToggleType = MenuItemToggleType.CheckBox };
    private readonly NativeMenuItem _report = new("Report a problem…");
    private readonly NativeMenuItem _quit = new("Quit");
    private Window? _open;

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var version = typeof(TrayApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "dev";
        _runtime = new AppRuntime(version);
        _updates = new Updates(_runtime.Options.UpdateUrl);
        // A dev build (build/DevSite.props) says where it signs in, so it's never mistaken for a release
        _title.Header = $"Pyro Companion {version}" + (_runtime.Options.IsDev ? $" (dev: {new Uri(_runtime.Options.SiteUrl).Authority})" : "");
        _openStatus.Click += (_, _) => OpenStatus();

        _inbox.Click += (_, _) => Ui.OpenUrl(_runtime.Options.EventsUrl);
        _loggedName.Click += (_, _) => { if (_runtime.Snapshot.Logged is { } l) Ui.OpenUrl(_runtime.Options.NameItUrl(l.EventId, l.OpenPlay)); };
        _loggedOpen.Click += (_, _) => { if (_runtime.Snapshot.Logged is { } l) Ui.OpenUrl(_runtime.Options.EventUrl(l.EventId)); };
        _link.Click += (_, _) => { if (_runtime.Snapshot.Linked) _runtime.Unlink(); else _runtime.Link(); };
        _addon.Click += (_, _) => _runtime.SetAddon(!_runtime.Snapshot.AddonOn);
        _name.Click += (_, _) => ShowChild(NameWindow());
        _record.Click += (_, _) => _runtime.SetRecording(!_runtime.Snapshot.Recording);
        _autostart.Click += (_, _) => { Autostart.Set(!Autostart.Enabled); _autostart.IsChecked = Autostart.Enabled; };
        _updateAction.Click += (_, _) => UpdateAction();
        _report.Click += (_, _) => ReportProblem();
        _quit.Click += (_, _) => Quit();

        _tray = new TrayIcon
        {
            Icon = Ui.Icon(),
            ToolTipText = "Pyro Companion",
            Menu =
            [
                _title, _openStatus, _update, _updateAction, new NativeMenuItemSeparator(),
                _arena, _mtgo, _addonLine, new NativeMenuItemSeparator(),
                _logged, _loggedName, _loggedOpen, _inbox, _link, new NativeMenuItemSeparator(),
                _addon, _name, _record, _autostart, new NativeMenuItemSeparator(),
                _report, _quit,
            ],
        };
        _tray.Clicked += (_, _) => OpenStatus();
        TrayIcon.SetIcons(this, [_tray]);

        // Toggles and the update line keep the menu open (their new state shows in place); items that open a window
        // or a link still close it. The tray's popup builds one MenuItem per NativeMenuItem, with it as DataContext.
        NativeMenuItem[] staysOpen = [_addon, _record, _autostart, _updateAction];
        Control.LoadedEvent.AddClassHandler<MenuItem>((item, _) =>
        {
            if (item.DataContext is NativeMenuItem native && staysOpen.Contains(native)) item.StaysOpenOnClick = true;
        });

        if (_runtime.TermsDue) Show(TermsWindow());
        else StartRuntime();
        DispatcherTimer.Run(() =>
        {
            Refresh();
            // The server needs a newer version: check at once (once), else on the usual schedule
            var forced = _runtime.Snapshot.UpdateNeeded is not null && !_forcedCheck;
            _forcedCheck |= forced;
            _ = _updates.TickAsync(now: forced);
            OfferUpdate();
            OfferStatus();
            return true;
        }, TimeSpan.FromSeconds(1));
        base.OnFrameworkInitializationCompleted();
    }

    private bool _started, _forcedCheck;
    private string? _offered, _offeredRestart;
    private readonly HashSet<string> _issuesShown = [];

    /// <summary>
    /// Opens the status window once per new blocking issue (the user sees each problem once a run, then it stays in
    /// the window and the menu). Issues shown while the window is open count as seen.
    /// </summary>
    private void OfferStatus()
    {
        if (!_started) return;
        var blocking = Issue.From(_runtime.Snapshot, _updates).Where(i => i.Blocking).Select(i => i.Key).ToList();
        if (_open is StatusWindow) { _issuesShown.UnionWith(blocking); return; }
        if (_open is not null || blocking.All(_issuesShown.Contains)) return;
        _issuesShown.UnionWith(blocking);
        OpenStatus();
    }

    private void OpenStatus()
    {
        if (_open is StatusWindow status) { status.Activate(); return; }
        if (_open is not null) { _open.Activate(); return; }   // a first-run window or an offer: answered first
        Show(new StatusWindow(() => _runtime.Snapshot, _updates, _title.Header ?? "Pyro Companion", new StatusActions(
            Link: _runtime.Link,
            SetScreenName: () => ShowChild(NameWindow()),
            Update: UpdateAction,
            OpenEvents: () => Ui.OpenUrl(_runtime.Options.EventsUrl),
            ReportProblem: ReportProblem,
            OpenLogs: OpenLogs)));
    }

    /// <summary>"Report a problem", from the status window or the tray menu.</summary>
    private void ReportProblem() => ShowChild(ReportWindow.Create(_runtime.ReportProblemAsync, OpenLogs));

    /// <summary>The data folder: companion.log, crash.log, the store and the game records.</summary>
    private void OpenLogs() => Ui.OpenUrl(_runtime.Options.DataDirectory);

    private void UpdateAction()
    {
        if (_updates.ReadyVersion is not null) RestartToUpdate();
        else if (_updates.AvailableVersion is not null) _ = _updates.DownloadAsync();
        else _ = _updates.TickAsync(now: true);
    }

    /// <summary>
    /// Asks once per version: a found update (Download?), then the downloaded one (Restart?). Waits until the terms
    /// are accepted and no other window is open (opening one closes the last, and closing the terms quits).
    /// </summary>
    private void OfferUpdate()
    {
        if (!_started || _open is not null) return;
        if (_updates.ReadyVersion is { } ready && ready != _offeredRestart)
        {
            _offeredRestart = _offered = ready;
            Show(RestartOffer(ready));
        }
        else if (_updates.AvailableVersion is { } found && found != _offered && !_updates.Downloading)
        {
            _offered = found;
            Show(DownloadOffer(found));
        }
    }

    private void RestartToUpdate()
    {
        _runtime.Dispose();
        _updates.RestartNow();
    }

    /// <summary>Once the terms are accepted: the sources start, then the add-on notice (first run only).</summary>
    private void StartRuntime()
    {
        _runtime.Start();
        _started = true;
        Refresh();
        if (_runtime.AddonNoticeDue) Show(AddonNotice());
    }

    private void Quit()
    {
        _updates.ApplyOnExit();
        _tray.IsVisible = false;
        _runtime.Dispose();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    private void Refresh()
    {
        _updateAction.IsVisible = _updates.Installed;
        _updateAction.Header = _updates.ReadyVersion is { } ready ? $"Restart to update to {ready}"
            : _updates.Line ?? (_updates.AvailableVersion is { } found ? $"Download update {found}" : "Check for updates");
        if (!_started)
        {
            _arena.Header = _mtgo.Header = "Waiting for you to accept the terms";
            _openStatus.IsVisible = _addonLine.IsVisible = _inbox.IsVisible = _link.IsVisible = _addon.IsVisible = _name.IsVisible = _record.IsVisible = false;
            _logged.IsVisible = _loggedName.IsVisible = _loggedOpen.IsVisible = false;
            return;
        }
        _openStatus.IsVisible = _addonLine.IsVisible = _inbox.IsVisible = _link.IsVisible = _addon.IsVisible = _name.IsVisible = _record.IsVisible = true;
        var s = _runtime.Snapshot;
        _arena.Header = "Arena: " + Ui.Arena(s);
        _mtgo.Header = "MTGO: " + Ui.Mtgo(s);
        _addonLine.Header = "MTGO add-on: " + Ui.Addon(s);
        _update.IsVisible = s.UpdateNeeded is not null;
        _update.Header = $"Update needed (version {s.UpdateNeeded} or later)";
        // The last match logged on its own; Name it… only where it differs from Open (Open Play's form)
        _logged.IsVisible = _loggedOpen.IsVisible = s.Logged is not null;
        _loggedName.IsVisible = s.Logged is { OpenPlay: true };
        _logged.Header = s.Logged?.Text;
        _inbox.Header = s.Linked && s.AttentionCount is > 0 and var n ? $"{n} {(n == 1 ? "match needs" : "matches need")} attention" : "Open Pyro Ledger";
        _link.Header = s.Linked ? "Unlink this computer" : s.LinkLost ? "Link this computer again…" : "Link this computer…";
        _addon.IsChecked = s.AddonOn;
        _addon.IsEnabled = OperatingSystem.IsWindows();
        _autostart.IsChecked = Autostart.Enabled;
        // How many games this computer keeps, and their size
        _record.IsChecked = s.Recording;
        _record.Header = s.Recordings > 0 ? $"Keep full game records ({s.Recordings}, {Ui.Size(s.RecordingBytes)})" : "Keep full game records";
        var issues = Issue.From(s, _updates);
        _tray.ToolTipText = issues.Count > 0 ? $"Pyro Companion: {issues.Count} to fix (click to see)"
            : s.AttentionCount is > 0 ? $"Pyro Companion: {s.AttentionCount} need attention"
            : s.Logged is { } logged ? $"Pyro Companion: {logged.Text}" : "Pyro Companion";
    }

    // ---- windows ------------------------------------------------------------------------------------------------

    /// <summary>A window from the status window sits over it (modal); otherwise it's the one open window.</summary>
    private void ShowChild(Window window)
    {
        if (_open is StatusWindow status) _ = window.ShowDialog(status);
        else Show(window);
    }

    private void Show(Window window)
    {
        _open?.Close();
        _open = window;
        window.Closed += (_, _) => { if (_open == window) _open = null; };
        window.Show();
        window.Activate();
    }

    /// <summary>The first-run terms (text: <see cref="Terms"/>). Declining quits: nothing has been read yet.</summary>
    private Window TermsWindow()
    {
        var accept = new Button { Content = "Accept", IsDefault = true };
        var decline = new Button { Content = "Decline and quit" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Ui.Heading("Pyro Companion (beta)"));
        // The text scrolls, so the buttons stay on small screens
        var text = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 16, 0) };
        foreach (var paragraph in Terms.Paragraphs) text.Children.Add(Ui.Text(paragraph));
        panel.Children.Add(new ScrollViewer { MaxHeight = 460, Content = text });
        panel.Children.Add(Ui.Buttons(decline, accept));
        var window = Ui.Dialog("Pyro Companion: terms", panel);
        window.Width = 600;
        var accepted = false;
        accept.Click += (_, _) => { accepted = true; _runtime.AcceptTerms(); window.Close(); StartRuntime(); };
        decline.Click += (_, _) => window.Close();
        window.Closed += (_, _) => { if (!accepted) Quit(); };   // closing without an answer = decline
        return window;
    }

    /// <summary>The first-run notice for the MTGO add-on (§7.1: on by default, the user's toggle, the ToS).</summary>
    private Window AddonNotice()
    {
        var keep = new Button { Content = "Keep it on", IsDefault = true };
        var off = new Button { Content = "Turn it off" };
        var terms = new Button { Content = "Read MTGO's terms", Classes = { "link" } };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Ui.Heading("The MTGO add-on"));
        panel.Children.Add(Ui.Text(
            "Pyro Companion logs your MTGO matches from the files MTGO writes. The add-on also attaches to the running " +
            "client (it never plays, clicks or changes your games or decks) to get the exact league, round and the deck you registered."));
        panel.Children.Add(Ui.Text(
            "It's a third-party tool that attaches to MTGO, which Wizards of the Coast doesn't endorse. You can switch it " +
            "off here or from the tray menu at any time; your matches are still logged from the files."));
        panel.Children.Add(Ui.Buttons(terms, off, keep));
        var window = Ui.Dialog("Pyro Companion: MTGO add-on", panel);
        keep.Click += (_, _) => { _runtime.SetAddon(true); window.Close(); };
        off.Click += (_, _) => { _runtime.SetAddon(false); window.Close(); };
        terms.Click += (_, _) => Ui.OpenUrl("https://www.mtgo.com/en/mtgo/terms-of-service");
        return window;
    }

    /// <summary>A newer version was found: download it now, or later from the tray menu.</summary>
    private Window DownloadOffer(string version)
    {
        var download = new Button { Content = "Download", IsDefault = true };
        var later = new Button { Content = "Later", IsCancel = true };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Ui.Heading($"Pyro Companion {version} is available"));
        if (_runtime.Snapshot.UpdateNeeded is { } needed)
            panel.Children.Add(Ui.Text($"Pyro Ledger needs version {needed} or later to keep logging your matches."));
        panel.Children.Add(Ui.Buttons(later, download));
        var window = Ui.Dialog("Pyro Companion: update", panel);
        download.Click += (_, _) => { window.Close(); _ = _updates.DownloadAsync(); };
        later.Click += (_, _) => window.Close();
        return window;
    }

    /// <summary>The update is downloaded: restart now, or it goes in when the companion quits.</summary>
    private Window RestartOffer(string version)
    {
        var restart = new Button { Content = "Restart now", IsDefault = true };
        var later = new Button { Content = "Later", IsCancel = true };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Ui.Heading($"Pyro Companion {version} is ready"));
        panel.Children.Add(Ui.Text("Restart now to update, or it updates the next time the companion quits."));
        panel.Children.Add(Ui.Buttons(later, restart));
        var window = Ui.Dialog("Pyro Companion: update", panel);
        restart.Click += (_, _) => { window.Close(); RestartToUpdate(); };
        later.Click += (_, _) => window.Close();
        return window;
    }

    /// <summary>My MTGO screen name: when the logs can't tell (and the add-on is off). Kept on this computer only.</summary>
    private Window NameWindow()
    {
        var box = new TextBox { Text = _runtime.Snapshot.MtgoScreenName ?? "" };
        var save = new Button { Content = "Save", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Ui.Text("Your MTGO screen name, so the companion knows which side of each game log is you. It stays on this computer."));
        panel.Children.Add(box);
        panel.Children.Add(Ui.Buttons(cancel, save));
        var window = Ui.Dialog("Pyro Companion: MTGO screen name", panel);
        save.Click += (_, _) => { _runtime.SetScreenName(box.Text); window.Close(); };
        cancel.Click += (_, _) => window.Close();
        return window;
    }
}
