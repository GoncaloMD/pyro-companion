using Velopack;
using Velopack.Sources;

namespace Companion.App;

/// <summary>
/// Velopack updates (M7): checked at start, every 6 h, and at once when the server's minimum version is above ours.
/// A found update is only offered (the tray asks the user); it downloads when they say so, and applies when they pick
/// "Restart to update" or quit.
/// The source: GitHub releases of the companion repo, stable ones only (a pre-release tag, v0.2.1-rc1, reaches only
/// testers who install it by hand; they move on with the next stable release), or
/// <see cref="Companion.Core.CompanionOptions.UpdateUrl"/> (a folder or URL holding <c>vpk pack</c> output) for local trials.
/// </summary>
internal sealed class Updates
{
    public const string Repository = "https://github.com/GoncaloMD/pyro-companion";
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);

    private readonly UpdateManager _manager;
    private UpdateInfo? _available;
    private UpdateInfo? _ready;
    private bool _busy;
    private DateTimeOffset _next = DateTimeOffset.UtcNow;   // the first check runs at start

    public Updates(string? url)
    {
        _manager = string.IsNullOrWhiteSpace(url)
            ? new UpdateManager(new GithubSource(Repository, null, prerelease: false))
            : new UpdateManager(url);
    }

    /// <summary>False when running from build output: there's nothing to update.</summary>
    public bool Installed => _manager.IsInstalled;

    /// <summary>A newer version found and not downloaded yet, if any.</summary>
    public string? AvailableVersion => _ready is null ? _available?.TargetFullRelease.Version.ToString() : null;

    /// <summary>The downloaded version waiting for a restart, if any.</summary>
    public string? ReadyVersion => _ready?.TargetFullRelease.Version.ToString();

    /// <summary>A download is running.</summary>
    public bool Downloading { get; private set; }

    /// <summary>What the menu's update line says while checking / downloading, or after a manual check (null: nothing).</summary>
    public string? Line { get; private set; }

    /// <summary>Called every second by the tray; checks when due (or <paramref name="now"/>: the user asked, or the server needs it).</summary>
    public async Task TickAsync(bool now = false)
    {
        if (!Installed || _busy || _ready is not null || (!now && DateTimeOffset.UtcNow < _next)) return;
        _busy = true;
        _next = DateTimeOffset.UtcNow + Every;
        try
        {
            if (now) Line = "Checking for updates…";
            var info = await _manager.CheckForUpdatesAsync();
            // A newer find replaces an older one not downloaded yet
            if (info is not null) _available = info;
            Line = info is null && now ? "Up to date" : null;
        }
        catch (Exception e)
        {
            Line = now ? $"Update check failed: {e.Message}" : null;
            _next = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30);
        }
        finally { _busy = false; }
    }

    /// <summary>Downloads the update found (the user said yes); <see cref="ReadyVersion"/> is set once it's in.</summary>
    public async Task DownloadAsync()
    {
        if (_available is not { } info || _busy || _ready is not null) return;
        _busy = Downloading = true;
        try
        {
            Line = $"Downloading {info.TargetFullRelease.Version}…";
            await _manager.DownloadUpdatesAsync(info);
            _ready = info;
            Line = null;
        }
        catch (Exception e)
        {
            Line = $"Download failed: {e.Message}";
        }
        finally { _busy = Downloading = false; }
    }

    public void RestartNow()
    {
        if (_ready is not null) _manager.ApplyUpdatesAndRestart(_ready.TargetFullRelease);
    }

    /// <summary>On quit: a downloaded update applies once we've exited (no restart).</summary>
    public void ApplyOnExit()
    {
        if (_ready is not null) _manager.WaitExitThenApplyUpdates(_ready.TargetFullRelease, silent: true, restart: false);
    }
}
