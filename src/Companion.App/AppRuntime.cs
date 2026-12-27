using System.Collections.Concurrent;
using Companion.Contracts;
using Companion.Core;
using Companion.Core.Api;
using Companion.Core.Auth;
using Companion.Core.Storage;
using Companion.Core.Upload;
using Companion.Sources.Arena;
using Companion.Sources.Mtgo;
using System.Text.Json.Nodes;

namespace Companion.App;

/// <summary>What the tray shows, refreshed by the runtime's loop (the tray only reads it).</summary>
public sealed record AppSnapshot(
    bool Linked,
    IReadOnlyDictionary<string, SourceStatus> Sources,
    AgentState Agent,
    string? AgentDetail,
    bool AddonOn,
    bool ServerAllowsAgent,
    int? AttentionCount,
    string? MtgoScreenName,
    bool MtgoNeedsName,
    string? UpdateNeeded,
    string? LastMessage,
    LoggedNotice? Logged,
    bool Recording,
    int Recordings,
    long RecordingBytes,
    int Queued,
    UploadCounts Uploads,
    bool LinkLost);

/// <summary>
/// The App's engine (architecture §5): the sources, the pipeline, the MTGO agent and the server switches, all on ONE
/// background loop that owns the SQLite store (one connection, never shared across threads). The tray posts commands
/// to it and reads <see cref="Snapshot"/>.
/// </summary>
public sealed class AppRuntime : IDisposable
{
    public const string AddonSetting = "mtgo_addon_enabled";
    public const string AddonNoticeSetting = "mtgo_addon_notice_seen";
    public const string ScreenNameSetting = "mtgo_screen_name";
    public const string TermsSetting = "terms_accepted";
    /// <summary>"Keep full game records" (masterplan E8): on unless set to "0" (the user's default, 2026-12-06).</summary>
    public const string RecordSetting = "record_games";
    private const string ArchiveCheckedSetting = "game_archive_checked_at";
    private static readonly TimeSpan ArchiveCheckEvery = TimeSpan.FromDays(7);
    private static readonly TimeSpan ArchiveTotalsEvery = TimeSpan.FromMinutes(1);
    /// <summary>Bump when the first-run terms change: everyone sees them again.</summary>
    public const string TermsVersion = "beta-2";
    private const string ServerAgentSetting = "server_mtgo_agent_enabled";
    private static readonly TimeSpan SwitchesEvery = TimeSpan.FromHours(3);
    private static readonly TimeSpan InboxEvery = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AgentEvery = TimeSpan.FromSeconds(2);

    private readonly CompanionServices _core;
    private readonly MtgoAgentHints _hints = new();
    private readonly MtgoFileSource _mtgo;
    private readonly ArenaLiveSource _arena;
    private readonly IReadOnlyList<IMatchSource> _sources;
    private readonly LivePipeline _pipeline;
    private readonly MtgoAgentLink _agent;
    private readonly LoggedFeed _logged = new();
    private readonly ConcurrentQueue<Func<Task>> _commands = new();
    private readonly ConcurrentDictionary<string, SourceStatus> _statuses = new();
    // Timed events' round clocks not sent yet, the latest per event (the agent's thread adds, the loop sends)
    private readonly ConcurrentDictionary<int, AgentClock> _clocks = new();
    private DateTimeOffset _nextClocks;
    private readonly string _logPath;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    private bool _addonOn = true, _serverAllowsAgent = true, _recording = true;
    private (int Count, long Bytes) _archive;
    private UploadCounts _uploads = UploadCounts.None;
    private int _queued;
    /// <summary>Linked once in this run or before, then cut off without the user unlinking (revoked, expired).</summary>
    private bool _wasLinked, _linkLost;
    private DateTimeOffset _nextArchiveTotals;
    private int? _inbox;
    private string? _updateNeeded, _lastMessage;
    private DateTimeOffset _nextSwitches, _nextInbox, _nextAgent;

    public string Version { get; }
    public CompanionOptions Options => _core.Options;
    public volatile AppSnapshot Snapshot;

    public AppRuntime(string version)
    {
        Version = version;
        _core = new CompanionServices(CompanionOptions.FromEnvironment() with { ClientVersion = version });
        _logPath = Path.Combine(_core.Options.DataDirectory, "companion.log");
        _mtgo = new MtgoFileSource(MtgoPaths.DefaultRoot(), version, _core.Db.GetSetting(ScreenNameSetting), hints: _hints);
        _recording = _core.Db.GetSetting(RecordSetting) != "0";
        _mtgo.Record = _recording;
        _arena = new ArenaLiveSource(ArenaPaths.DefaultLogDirectory(), version) { Record = _recording };
        _sources = [_arena, _mtgo];
        _pipeline = new LivePipeline(_core, _sources)
        {
            SendGameLogs = _recording,
            // Stored games read again when the readers improve (ledger docs/game-recording-plan.md §7)
            ReadRecording = stream => stream.Header.Format switch
            {
                ArenaRecording.Format => _arena.Replay(stream),
                MtgoRecording.Format => MtgoRecording.Replay(stream, version),
                _ => null,
            },
        };
        // Drafts send their packs and picks with their recording (ledger docs/draft-records-plan.md D2)
        _core.Streams.ReadDraft = stream => stream.Header.Format switch
        {
            MtgoDraft.Format => MtgoDraft.Replay(stream),
            ArenaDraft.Format => ArenaDraft.Replay(stream),
            _ => null,
        };
        _pipeline.SourceStatusChanged += (id, status) => _statuses[id] = status;
        _pipeline.Message += Log;
        _pipeline.Logged += match => Log(_logged.Add(match).Text);
        _agent = new MtgoAgentLink(AgentProcess.Launcher(AgentExe() ?? "Companion.MtgoAgent.exe"), _hints);
        _agent.Message += Log;
        _agent.Clock += clock =>
        {
            if (clock.LedgerState is null) return;
            _clocks[clock.EventId] = clock;
            _nextClocks = DateTimeOffset.MinValue;   // sent on the loop's next turn
        };
        _addonOn = _core.Db.GetSetting(AddonSetting) != "0" && AgentExe() is not null;
        _serverAllowsAgent = _core.Db.GetSetting(ServerAgentSetting) != "0";   // offline: the last known value
        Snapshot = Take();
    }

    /// <summary>True until the user has seen the first-run notice for the MTGO add-on (ToS, what it reads).</summary>
    public bool AddonNoticeDue { get; private set; }

    /// <summary>The first-run terms (M7) haven't been accepted in this version. Read before <see cref="Start"/>.</summary>
    public bool TermsDue => _core.Db.GetSetting(TermsSetting) != TermsVersion;

    /// <summary>Before <see cref="Start"/> only (the loop owns the store after).</summary>
    public void AcceptTerms() => _core.Db.SetSetting(TermsSetting, TermsVersion);

    public void Start()
    {
        AddonNoticeDue = _core.Db.GetSetting(AddonNoticeSetting) is null && AgentExe() is not null;
        Post(CheckArchive);
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>
    /// The archive's index made again from its files (a lost store, files copied in), and once a week every file
    /// checked against its checksum. Only reported: the companion never deletes a recording.
    /// </summary>
    private Task CheckArchive()
    {
        var (added, dropped, unreadable) = _core.Archive.Rebuild();
        if (added + dropped + unreadable > 0)
            Log($"game records: index rebuilt ({added} added, {dropped} missing, {unreadable} unreadable)");
        var checkedAt = DateTimeOffset.TryParse(_core.Db.GetSetting(ArchiveCheckedSetting), out var at) ? at : DateTimeOffset.MinValue;
        if (DateTimeOffset.UtcNow - checkedAt >= ArchiveCheckEvery)
        {
            var damaged = _core.Archive.Damaged();
            if (damaged.Count > 0) Log($"game records: {damaged.Count} damaged or missing file(s)");
            _core.Db.SetSetting(ArchiveCheckedSetting, DateTimeOffset.UtcNow.ToString("O"));
        }
        return Task.CompletedTask;
    }

    public void SetRecording(bool on) => Post(() =>
    {
        _recording = _arena.Record = _mtgo.Record = _pipeline.SendGameLogs = on;
        _core.Db.SetSetting(RecordSetting, on ? "1" : "0");
        return Task.CompletedTask;
    });

    // ---- commands from the tray (run on the loop) -------------------------------------------------------------

    public void SetAddon(bool on) => Post(() =>
    {
        _addonOn = on && AgentExe() is not null;
        _core.Db.SetSetting(AddonSetting, on ? "1" : "0");
        _core.Db.SetSetting(AddonNoticeSetting, "1");
        AddonNoticeDue = false;
        return Task.CompletedTask;
    });

    public void SetScreenName(string? name) => Post(() =>
    {
        _mtgo.ScreenName = name;
        _core.Db.SetSetting(ScreenNameSetting, _mtgo.ScreenName);
        return Task.CompletedTask;
    });

    public void Unlink() => Post(() =>
    {
        _core.Unlink();
        _wasLinked = _linkLost = false;
        _inbox = null;
        Log("unlinked: matches stay queued on this computer");
        return Task.CompletedTask;
    });

    /// <summary>Sign in through the browser (off the loop: it waits up to 10 min), then register the device on the loop.</summary>
    public void Link() => _ = Task.Run(async () =>
    {
        try
        {
            var linked = await _core.Auth.LinkAsync(TimeSpan.FromMinutes(10), _stop.Token);
            Post(async () =>
            {
                await _core.Device.RegisterAsync(_stop.Token);
                _nextInbox = _nextArchiveTotals = DateTimeOffset.MinValue;
                _linkLost = false;
                Log("linked");
            });
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log($"link failed: {e.Message}"); }
    });

    private void Post(Func<Task> command) => _commands.Enqueue(command);

    // ---- the loop -----------------------------------------------------------------------------------------------

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                while (_commands.TryDequeue(out var command)) await command();
                await _pipeline.StepAsync(ct);
                var now = DateTimeOffset.UtcNow;
                if (now >= _nextArchiveTotals)
                {
                    _nextArchiveTotals = now + ArchiveTotalsEvery;
                    _archive = _core.Archive.Totals();
                    _uploads = _core.Archive.UploadCounts();
                    _queued = _core.Outbox.Counts().Pending;
                }
                if (now >= _nextSwitches) await SwitchesAsync(ct);
                if (now >= _nextInbox) await InboxAsync(ct);
                if (now >= _nextClocks && !_clocks.IsEmpty) await ClocksAsync(ct);
                if (now >= _nextAgent)
                {
                    _nextAgent = now + AgentEvery;
                    _agent.Enabled = _addonOn && _serverAllowsAgent;
                    _agent.Step();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { Log($"error: {e.Message}"); CrashLog.Write("loop", e); }
            Snapshot = Take();
            try { await Task.Delay(LivePipeline.PollInterval, ct); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>The server's switches (§7.1 kill switch, minimum version): at start and every few hours; offline keeps the last.</summary>
    private async Task SwitchesAsync(CancellationToken ct)
    {
        _nextSwitches = DateTimeOffset.UtcNow + SwitchesEvery;
        if (!_core.Auth.IsLinked) { _nextSwitches = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1); return; }
        try
        {
            var switches = await _core.Api.GetSwitchesAsync(await _core.Auth.GetAccessTokenAsync(ct: ct), ct);
            _serverAllowsAgent = switches.MtgoAgentEnabled;
            _core.Db.SetSetting(ServerAgentSetting, switches.MtgoAgentEnabled ? "1" : "0");
            _updateNeeded = switches.MinVersion is { } min && Older(Version, min) ? min : null;
        }
        catch (Exception e) when (e is HttpRequestException or LedgerApiException or CompanionUnlinkedException or TaskCanceledException)
        {
            _nextSwitches = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5);
        }
    }

    /// <summary>
    /// Timed events' round clocks to the ledger (the event page's countdown; a finished event closes its ledger event).
    /// Only the latest per event is kept; a failure waits a minute and sends the latest then.
    /// </summary>
    private async Task ClocksAsync(CancellationToken ct)
    {
        _nextClocks = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1);
        if (!_core.Auth.IsLinked) return;
        foreach (var (id, clock) in _clocks)
        {
            try
            {
                var closed = await _core.Api.ReportLiveClockAsync(await _core.Auth.GetAccessTokenAsync(ct: ct), clock, ct);
                // A newer clock read meanwhile stays to be sent
                _clocks.TryRemove(new KeyValuePair<int, AgentClock>(id, clock));
                if (closed) Log($"round clock: event {id} finished, its event closed");
            }
            catch (Exception e) when (e is HttpRequestException or LedgerApiException or CompanionUnlinkedException or TaskCanceledException)
            {
                Log($"round clock: not sent ({e.Message}), retrying in a minute");
                return;
            }
        }
    }

    private async Task InboxAsync(CancellationToken ct)
    {
        _nextInbox = DateTimeOffset.UtcNow + InboxEvery;
        if (!_core.Auth.IsLinked) { _inbox = null; return; }
        try { _inbox = await _core.Api.NeedsAttentionCountAsync(await _core.Auth.GetAccessTokenAsync(ct: ct), ct); }
        catch (Exception e) when (e is HttpRequestException or LedgerApiException or CompanionUnlinkedException or TaskCanceledException) { }
    }

    private AppSnapshot Take()
    {
        var linked = _core.Auth.IsLinked;
        if (_wasLinked && !linked) _linkLost = true;
        _wasLinked = linked;
        return new(
            linked, new Dictionary<string, SourceStatus>(_statuses), _agent.State, _agent.Detail,
            _addonOn, _serverAllowsAgent, _inbox, _mtgo.EffectiveScreenName,
            _statuses.TryGetValue(MtgoFileSource.SourceId, out var m) && m.State == SourceState.NeedsSetting,
            _updateNeeded, _lastMessage, _logged.Latest, _recording, _archive.Count, _archive.Bytes,
            _queued, _uploads, _linkLost && !linked);
    }

    /// <summary>
    /// "Report a problem": the user's words plus the companion's state (versions, source states, counts; never names,
    /// logs or matches) into the webapp's feedback inbox. Off the loop (HTTP only). Null when sent, else why not.
    /// </summary>
    public async Task<string?> ReportProblemAsync(string title, string description)
    {
        var s = Snapshot;
        if (!s.Linked) return "Link this computer first: reports are sent as your Pyro Ledger account.";
        var sources = new JsonObject();
        foreach (var (id, status) in s.Sources) sources[id] = status.Detail is { } d ? $"{status.State}: {d}" : status.State.ToString();
        var metadata = new JsonObject
        {
            ["client"] = "companion", ["os"] = Environment.OSVersion.ToString(), ["dev_build"] = Options.IsDev,
            ["sources"] = sources, ["addon_on"] = s.AddonOn, ["addon_allowed"] = s.ServerAllowsAgent,
            ["agent"] = s.Agent.ToString(), ["queued_records"] = s.Queued, ["recording"] = s.Recording,
            ["recordings"] = s.Recordings,
            ["uploads"] = new JsonObject
            {
                ["waiting"] = s.Uploads.Waiting, ["failing"] = s.Uploads.Failing, ["paused"] = s.Uploads.Paused,
                ["on_server"] = s.Uploads.OnServer, ["local_only"] = s.Uploads.LocalOnly,
            },
        };
        try
        {
            await _core.Api.SendFeedbackAsync(await _core.Auth.GetAccessTokenAsync(ct: _stop.Token), title, description,
                $"companion {Version}", metadata, _stop.Token);
            Log("problem report sent");
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or LedgerApiException or CompanionUnlinkedException or TaskCanceledException)
        {
            return $"Not sent: {e.Message}";
        }
    }

    /// <summary>A line in <c>companion.log</c> (kept under 1 MB); never a notification.</summary>
    private void Log(string message)
    {
        _lastMessage = message;
        try
        {
            if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 1 << 20) File.Move(_logPath, _logPath + ".1", overwrite: true);
            File.AppendAllText(_logPath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (IOException) { }
    }

    /// <summary>The agent in the App's <c>agent</c> folder (installed), or in its build output (a dev run). Windows only.</summary>
    private static string? AgentExe()
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Installed: in its own folder (self-contained, its libraries apart from the App's)
        var here = Path.Combine(AppContext.BaseDirectory, "agent", "Companion.MtgoAgent.exe");
        if (File.Exists(here)) return here;
        var dev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Companion.MtgoAgent", "bin"));
        return Directory.Exists(dev)
            ? Directory.EnumerateFiles(dev, "Companion.MtgoAgent.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    private static bool Older(string version, string min) =>
        System.Version.TryParse(version.Split('-', '+')[0], out var v) && System.Version.TryParse(min.Split('-', '+')[0], out var m) && v < m;

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        _agent.Dispose();
        foreach (var s in _sources) s.Dispose();
        _core.Dispose();
    }
}
