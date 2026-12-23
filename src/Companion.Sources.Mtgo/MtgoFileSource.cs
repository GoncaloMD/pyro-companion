using System.Diagnostics;
using System.Text.Json;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>
/// MTGO from its files alone (architecture §7.2–7.5): the history closes matches, the game logs and deck files fill
/// them in. Polled by the pipeline; it does its work every <see cref="ScanInterval"/> and finds MTGO's folders again
/// every <see cref="DiscoverInterval"/> (ClickOnce moves them on each update).
/// </summary>
public sealed class MtgoFileSource : IMatchSource
{
    public const string SourceId = "mtgo-files";
    public static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DiscoverInterval = TimeSpan.FromMinutes(10);
    /// <summary>The first run reads back this far, no further: older matches are the backfill's (M9).</summary>
    public static readonly TimeSpan FirstRunLookback = TimeSpan.FromHours(2);
    /// <summary>A log the history hasn't closed after this long goes to the Inbox as incomplete (§7.5 point 4).</summary>
    public static readonly TimeSpan IncompleteAfter = TimeSpan.FromHours(24);
    /// <summary>A log written this recently may still be getting its last lines: its match waits one more scan.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Remember = TimeSpan.FromDays(30);
    /// <summary>How often the draft-log folder is looked at (MTGO writes a draft's log once, when it ends).</summary>
    public static readonly TimeSpan DraftScanInterval = TimeSpan.FromMinutes(1);

    public const string NameHelp = "Set your MTGO screen name: it couldn't be guessed from the game logs.";
    public const string InterruptedHelp = "MTGO closed during a match: waiting for it.";

    private readonly string _root;
    private readonly string _clientVersion;
    private readonly TimeProvider _time;
    private readonly Func<bool> _mtgoRunning;
    private readonly TimeZoneInfo _zone;
    private volatile string? _configuredName;
    private readonly MtgoAgentHints? _hints;
    private readonly string _draftFolder;
    private DateTimeOffset _nextDraftScan = DateTimeOffset.MinValue;
    private const int MaxAgentMatches = 200;

    private Cursor _cursor = new();
    private DateTimeOffset _nextScan = DateTimeOffset.MinValue, _nextDiscover = DateTimeOffset.MinValue;
    private List<string> _folders = [];
    private SourceStatus _status = new(SourceState.Waiting, "Waiting for MTGO.");

    private readonly Dictionary<string, (DateTime Write, long Length, GameLogFile Log)> _logs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Write, MtgoDeck? Deck)> _decks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _historyWrites = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, HistoryMatch> _history = [];

    private sealed class Cursor
    {
        public DateTimeOffset? Since { get; set; }
        /// <summary>Match ids (history ids, or a log's GUID for an incomplete one) already sent, with their start.</summary>
        public Dictionary<string, DateTimeOffset> Emitted { get; set; } = [];
        /// <summary>What each sent history match looked like (<see cref="MtgoMatchBuilder.Shape"/>): a change sends it again.</summary>
        public Dictionary<string, string> Shapes { get; set; } = [];
        /// <summary>Matches being played, with what their last live record looked like (E6): a change sends another.</summary>
        public Dictionary<string, string> Live { get; set; } = [];
        /// <summary>The agent's game-deck reads (sideboarding), by match id, kept until the match is sent.</summary>
        public Dictionary<int, List<AgentGameDeck>> GameDecks { get; set; } = [];
        /// <summary>My screen name once guessed (local only: the cursor never leaves this machine).</summary>
        public string? Me { get; set; }
        /// <summary>What the agent saw of each match (§7.1), kept until its record is sent; league ids kept longer.</summary>
        public Dictionary<int, AgentMatch> Agent { get; set; } = [];
        /// <summary>The agent's reads of my hand (E6), by match token (or id), kept until the match is sent.</summary>
        public Dictionary<string, List<AgentHand>> Hands { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The agent's board messages (game log v2), by match token (or id), kept until the match is sent.</summary>
        public Dictionary<string, List<AgentBoard>> Boards { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Draft logs already recorded (or read and found not to be one), by draft id (E7).</summary>
        public HashSet<string> Drafts { get; set; } = [];
    }

    /// <param name="root">Where MTGO's ClickOnce data lives (<see cref="MtgoPaths.DefaultRoot"/>).</param>
    /// <param name="screenName">My MTGO screen name when the user set it; otherwise the agent's, else guessed from the logs.</param>
    /// <param name="hints">What the MTGO agent reports, when it runs (§7.1).</param>
    /// <param name="draftFolder">Where MTGO saves draft logs (its option; the Documents folder by default).</param>
    public MtgoFileSource(string root, string clientVersion, string? screenName = null, TimeProvider? time = null,
                          Func<bool>? mtgoRunning = null, TimeZoneInfo? zone = null, MtgoAgentHints? hints = null, string? draftFolder = null)
    {
        _hints = hints;
        _draftFolder = draftFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        _root = root;
        _clientVersion = clientVersion;
        _configuredName = string.IsNullOrWhiteSpace(screenName) ? null : screenName.Trim();
        _time = time ?? TimeProvider.System;
        _mtgoRunning = mtgoRunning ?? MtgoPaths.IsRunning;
        _zone = zone ?? TimeZoneInfo.Local;
    }

    public string Id => SourceId;

    /// <summary>Record each match whole (masterplan E8): the batches carry their recordings. The setting "Keep full game records".</summary>
    public bool Record { get; set; }
    private readonly List<GameStream> _streams = [];

    /// <summary>My screen name as the user set it (the tray's "Set MTGO screen name"); null: the agent's, else guessed.</summary>
    public string? ScreenName
    {
        get => _configuredName;
        set { _configuredName = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); _nextScan = DateTimeOffset.MinValue; }
    }

    /// <summary>The name in use: set, from the agent, or guessed (null until known).</summary>
    public string? EffectiveScreenName => _configuredName ?? _cursor.Me;

    public void Restore(string? cursor)
    {
        _cursor = new Cursor();
        if (cursor is null) return;
        try { _cursor = JsonSerializer.Deserialize<Cursor>(cursor) ?? new Cursor(); }
        catch (JsonException) { }
    }

    public SourceBatch Poll()
    {
        var now = _time.GetUtcNow();
        if (now < _nextScan) return new SourceBatch([], CursorJson(), _status);
        _nextScan = now + ScanInterval;
        _cursor.Since ??= now - FirstRunLookback;

        if (now >= _nextDiscover || _folders.Count == 0 || !_folders.All(Directory.Exists))
        {
            _folders = MtgoPaths.DataFolders(_root);
            _nextDiscover = now + DiscoverInterval;
        }
        if (_folders.Count == 0) return Done([], new SourceStatus(SourceState.Waiting, "Waiting for MTGO."));

        var files = Files();
        ReadHistory(files.Histories);
        if (_hints?.ScreenName is { } agentName) _cursor.Me = agentName;
        foreach (var m in _hints?.All() ?? []) _cursor.Agent[m.MatchId] = m;
        foreach (var (key, reads) in _hints?.TakeHands() ?? new Dictionary<string, List<AgentHand>>())
        {
            var kept = _cursor.Hands.TryGetValue(key, out var k) ? k : _cursor.Hands[key] = [];
            kept.AddRange(reads.Take(Math.Max(0, MtgoAgentHints.MaxHandsPerMatch - kept.Count)));
        }
        foreach (var (key, reads) in _hints?.TakeBoards() ?? new Dictionary<string, List<AgentBoard>>())
        {
            var kept = _cursor.Boards.TryGetValue(key, out var k) ? k : _cursor.Boards[key] = [];
            kept.AddRange(reads.Take(Math.Max(0, MtgoAgentHints.MaxBoardsPerMatch - kept.Count)));
        }
        foreach (var (id, reads) in _hints?.TakeGameDecks() ?? new Dictionary<int, List<AgentGameDeck>>())
        {
            var kept = _cursor.GameDecks.TryGetValue(id, out var k) ? k : _cursor.GameDecks[id] = [];
            foreach (var r in reads) { kept.RemoveAll(x => x.GameId == r.GameId); kept.Add(r); }
        }
        var me = _configuredName ?? _cursor.Me ?? (_cursor.Me = GuessMe(files.Logs));
        if (me is null) return Done([], new SourceStatus(SourceState.NeedsSetting, NameHelp));

        var since = _cursor.Since.Value;
        var logs = new List<(LogMatch Match, FileInfo File)>();
        foreach (var f in files.Logs.Where(f => f.LastWriteTimeUtc >= since.UtcDateTime))
            if (ReadLog(f) is { Legacy: false } log && MtgoGameLog.Parse(log, me) is { } m) logs.Add((m, f));

        var history = _history.Values.ToList();
        var agent = _cursor.Agent;
        var places = MtgoMatchBuilder.Places(history,
            agent.Values.Where(a => a is { EventType: "League", EventId: not null }).ToDictionary(a => a.MatchId, a => a.EventId!.Value),
            agent.Values.Where(a => a is { EventType: "League", Round: not null }).ToDictionary(a => a.MatchId, a => a.Round!.Value));
        var pairs = MtgoMatchBuilder.Pair(history, logs.Select(l => l.Match),
            agent.Values.Where(a => a.Token is not null).ToDictionary(a => a.MatchId, a => a.Token!));
        var paired = pairs.Values.Select(l => l.Token).ToHashSet();
        var decks = ReadDecks(files.Decks);
        var records = new List<ClientMatchRecord>();

        foreach (var h in history.OrderBy(h => h.StartTime))
        {
            var start = MtgoMatchBuilder.ToUtc(h.StartTime, _zone);
            var key = h.Id.ToString();
            if (start < since) continue;
            var log = pairs.GetValueOrDefault(h.Id);
            var shape = MtgoMatchBuilder.Shape(h, log);
            // Sent already, unchanged (a match sent before shapes were kept is checked once: the outbox ignores a same record)
            if (_cursor.Emitted.ContainsKey(key) && _cursor.Shapes.GetValueOrDefault(key) == shape) continue;
            var logWrite = log is null ? (DateTime?)null : logs.First(l => l.Match == log).File.LastWriteTimeUtc;
            if (logWrite > (now - SettleTime).UtcDateTime) continue;
            var ended = agent.TryGetValue(h.Id, out var seenByAgent) && seenByAgent.Ended;
            var deck = (agent.TryGetValue(h.Id, out var seen) ? MtgoAgentHints.ToDeck(seen) : null)
                ?? (log is null ? null : MtgoDeckFile.Pick(decks, h.Event.GameStructureCode, start, log.MyCardIds));
            if (!MtgoMatchBuilder.IsClosed(h, log, logWrite, start, now, ended))
            {
                // Still being played: on the webapp from its start, as an unfinished match (E6). An open-play room is
                // in the history from when it opened, and the add-on lists it from when I join (an opponent may never
                // come): it waits for its first game, the log
                if (_cursor.Emitted.ContainsKey(key) || now - start > MtgoMatchBuilder.LiveWindow) continue;
                if (places[h.Id].Kind == EventKind.Play && log is null) continue;
                // A league match waits for the add-on's course while it's watching: a live record places the match for
                // good (the server creates its event), and without the course the count may start a new league
                if (places[h.Id].Kind == EventKind.League && _hints is { Watching: true }
                    && !(agent.TryGetValue(h.Id, out var leagueSeen) && leagueSeen.EventId is not null)) continue;
                deck ??= MtgoDeckFile.Latest(decks, h.Event.GameStructureCode, start,
                    log is null ? now : MtgoMatchBuilder.ToUtc(log.FirstLine, _zone));
                var liveShape = $"{shape}|{deck?.Name ?? deck?.NetDeckId}";
                if (_cursor.Live.GetValueOrDefault(key) == liveShape) continue;
                records.Add(MtgoMatchBuilder.Live(h, places[h.Id], log, deck, _zone, _clientVersion, HandsOf(log?.Token, h.Id),
                    _cursor.GameDecks.GetValueOrDefault(h.Id), BoardsOf(log?.Token, h.Id)));
                _cursor.Live[key] = liveShape;
                continue;
            }
            records.Add(MtgoMatchBuilder.FromHistory(h, places[h.Id], log, deck, _zone, _clientVersion, HandsOf(log?.Token, h.Id),
                _cursor.GameDecks.GetValueOrDefault(h.Id), BoardsOf(log?.Token, h.Id)));
            if (Record)
                _streams.Add(MtgoRecording.Build(
                    new(h, places[h.Id], log is null ? null : ReadLog(logs.First(l => l.Match == log).File), me, deck, _zone,
                        agent.GetValueOrDefault(h.Id), HandsOf(log?.Token, h.Id), _cursor.GameDecks.GetValueOrDefault(h.Id),
                        BoardsOf(log?.Token, h.Id)),
                    key, start, log is null ? null : MtgoMatchBuilder.ToUtc(log.LastLine, _zone),
                    complete: log is not null || h.GameCount == 0, _clientVersion));
            _cursor.Emitted[key] = start;
            _cursor.Shapes[key] = shape;
            _cursor.Live.Remove(key);
            _cursor.GameDecks.Remove(h.Id);
            ForgetHands(log?.Token, h.Id);
            ForgetBoards(log?.Token, h.Id);
        }

        var interrupted = false;
        foreach (var (log, file) in logs)
        {
            if (log.Token is null || paired.Contains(log.Token) || _cursor.Emitted.ContainsKey(log.Token)) continue;
            var start = MtgoMatchBuilder.ToUtc(log.FirstLine, _zone);
            if (start < since) continue;
            if (now - file.LastWriteTimeUtc > IncompleteAfter)
            {
                var deck = MtgoDeckFile.Pick(decks, null, start, log.MyCardIds);
                records.Add(MtgoMatchBuilder.Incomplete(log, deck, _zone, _clientVersion, HandsOf(log.Token, null), BoardsOf(log.Token, null)));
                if (Record)
                    _streams.Add(MtgoRecording.Build(
                        new(null, new MtgoEventPlace(EventKind.Unknown, null, null, null), ReadLog(file), me, deck, _zone, null, HandsOf(log.Token, null), null, BoardsOf(log.Token, null)),
                        log.Token, start, MtgoMatchBuilder.ToUtc(log.LastLine, _zone), complete: false, _clientVersion));
                _cursor.Emitted[log.Token] = start;
                ForgetHands(log.Token, null);
                ForgetBoards(log.Token, null);
            }
            else if (log.MatchLine is null) interrupted = true;   // open: the history hasn't closed it yet
        }

        // Forget what's older than anything we'd still read
        foreach (var old in _cursor.Emitted.Where(kv => kv.Value < now - Remember).Select(kv => kv.Key).ToList()) _cursor.Emitted.Remove(old);
        foreach (var old in _cursor.Shapes.Keys.Where(k => !_cursor.Emitted.ContainsKey(k)).ToList()) _cursor.Shapes.Remove(old);
        foreach (var old in _cursor.Live.Keys.Where(k => !_history.TryGetValue(int.TryParse(k, out var id) ? id : 0, out var h)
                     || MtgoMatchBuilder.ToUtc(h.StartTime, _zone) < now - Remember).ToList()) _cursor.Live.Remove(old);
        if (_cursor.Since < now - Remember) _cursor.Since = now - Remember;
        // The agent's notes: decks dropped once sent (the league id stays for grouping), the oldest dropped past a cap
        foreach (var id in agent.Keys.Where(id => _cursor.Emitted.ContainsKey(id.ToString()) && agent[id].Deck is not null).ToList())
            agent[id] = agent[id] with { Deck = null };
        foreach (var id in agent.Keys.Order().Take(Math.Max(0, agent.Count - MaxAgentMatches)).ToList()) agent.Remove(id);
        foreach (var id in _cursor.GameDecks.Keys.Order().Take(Math.Max(0, _cursor.GameDecks.Count - MaxAgentMatches)).ToList())
            _cursor.GameDecks.Remove(id);
        // Hand reads of matches never sent (e.g. a match the files never saw): the oldest go past a cap
        foreach (var key in _cursor.Hands.OrderBy(kv => kv.Value.Count == 0 ? DateTime.MinValue : kv.Value[^1].At)
                     .Take(Math.Max(0, _cursor.Hands.Count - MaxAgentMatches)).Select(kv => kv.Key).ToList())
            _cursor.Hands.Remove(key);
        foreach (var key in _cursor.Boards.OrderBy(kv => kv.Value.Count == 0 ? DateTime.MinValue : kv.Value[^1].At)
                     .Take(Math.Max(0, _cursor.Boards.Count - MaxAgentMatches)).Select(kv => kv.Key).ToList())
            _cursor.Boards.Remove(key);

        if (Record && now >= _nextDraftScan)
        {
            _nextDraftScan = now + DraftScanInterval;
            RecordDrafts(me, now);
        }

        var status = interrupted && !_mtgoRunning()
            ? new SourceStatus(SourceState.Waiting, InterruptedHelp)
            : new SourceStatus(SourceState.Watching);
        return Done(records, status);
    }

    /// <summary>
    /// Drafts (E7): each draft log not recorded yet becomes a recording (the batch's streams, to the archive). Every log
    /// in the folder counts, old ones included (the archive is local; uploads wait for the server's draft support).
    /// </summary>
    private void RecordDrafts(string me, DateTimeOffset now)
    {
        foreach (var file in MtgoDraft.Find(_draftFolder, me))
        {
            if (_cursor.Drafts.Contains(file.DraftId)) continue;
            List<string> lines;
            try
            {
                if (File.GetLastWriteTimeUtc(file.Path) > (now - SettleTime).UtcDateTime) continue;   // still being written
                lines = [.. File.ReadAllLines(file.Path)];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (MtgoDraft.Build(file, lines, _zone, _clientVersion) is { } stream) _streams.Add(stream);
            _cursor.Drafts.Add(file.DraftId);
        }
    }

    /// <summary>The agent's hand reads of a match, by its token or else its id.</summary>
    private List<AgentHand>? HandsOf(string? token, int? matchId) =>
        token is not null && _cursor.Hands.TryGetValue(token, out var byToken) ? byToken
        : matchId is { } id && _cursor.Hands.TryGetValue(id.ToString(), out var byId) ? byId : null;

    /// <summary>The agent's board messages of a match, by its token or else its id.</summary>
    private List<AgentBoard>? BoardsOf(string? token, int? matchId) =>
        token is not null && _cursor.Boards.TryGetValue(token, out var byToken) ? byToken
        : matchId is { } id && _cursor.Boards.TryGetValue(id.ToString(), out var byId) ? byId : null;

    private void ForgetBoards(string? token, int? matchId)
    {
        if (token is not null) _cursor.Boards.Remove(token);
        if (matchId is { } id) _cursor.Boards.Remove(id.ToString());
    }

    private void ForgetHands(string? token, int? matchId)
    {
        if (token is not null) _cursor.Hands.Remove(token);
        if (matchId is { } id) _cursor.Hands.Remove(id.ToString());
    }

    private SourceBatch Done(IReadOnlyList<ClientMatchRecord> records, SourceStatus status)
    {
        _status = status;
        var streams = _streams.ToList();
        _streams.Clear();
        return new SourceBatch(records, CursorJson(), status, streams);
    }

    public string CursorJson() => JsonSerializer.Serialize(_cursor);

    // ---- files ----------------------------------------------------------------------------------------------

    private sealed record FileSet(List<FileInfo> Histories, List<FileInfo> Logs, List<FileInfo> Decks);

    /// <summary>Every folder's files; logs and decks copied across version folders count once, the newest copy (§7.2).</summary>
    private FileSet Files()
    {
        var histories = new List<FileInfo>();
        var logs = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var decks = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in _folders)
        {
            DirectoryInfo dir = new(folder);
            try
            {
                foreach (var f in dir.EnumerateFiles())
                {
                    if (f.Name == MtgoPaths.HistoryFile) histories.Add(f);
                    else if (f.Name.StartsWith("Match_GameLog_", StringComparison.Ordinal) && f.Extension == ".dat") Newest(logs, f);
                    else if (f.Name.StartsWith("grouping ", StringComparison.Ordinal) && f.Extension == ".xml") Newest(decks, f);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new FileSet(histories, [.. logs.Values], [.. decks.Values]);

        static void Newest(Dictionary<string, FileInfo> byName, FileInfo f)
        {
            if (!byName.TryGetValue(f.Name, out var seen) || f.LastWriteTimeUtc > seen.LastWriteTimeUtc) byName[f.Name] = f;
        }
    }

    /// <summary>Every copy of the history, merged by match id; one being rewritten keeps its last good read.</summary>
    private void ReadHistory(List<FileInfo> files)
    {
        if (files.All(f => _historyWrites.TryGetValue(f.FullName, out var w) && w == f.LastWriteTimeUtc)) return;
        var merged = new Dictionary<int, HistoryMatch>(_history);
        foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (_historyWrites.TryGetValue(f.FullName, out var w) && w == f.LastWriteTimeUtc) continue;
            try
            {
                foreach (var m in MtgoHistory.Read(ReadShared(f.FullName))) merged[m.Id] = m;
                _historyWrites[f.FullName] = f.LastWriteTimeUtc;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        _history = merged;
    }

    private GameLogFile? ReadLog(FileInfo f)
    {
        if (_logs.TryGetValue(f.FullName, out var c) && c.Write == f.LastWriteTimeUtc && c.Length == f.Length) return c.Log;
        try
        {
            var log = MtgoGameLog.Read(ReadShared(f.FullName));
            _logs[f.FullName] = (f.LastWriteTimeUtc, f.Length, log);
            return log;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private List<MtgoDeck> ReadDecks(List<FileInfo> files)
    {
        var decks = new Dictionary<string, MtgoDeck>();
        foreach (var f in files)
        {
            if (!_decks.TryGetValue(f.FullName, out var c) || c.Write != f.LastWriteTimeUtc)
            {
                try { c = (f.LastWriteTimeUtc, MtgoDeckFile.Read(File.ReadAllText(f.FullName))); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                _decks[f.FullName] = c;
            }
            if (c.Deck is not { } d) continue;
            var key = d.NetDeckId ?? f.Name;
            if (!decks.TryGetValue(key, out var seen) || d.SavedAt > seen.SavedAt) decks[key] = d;
        }
        return [.. decks.Values];
    }

    /// <summary>My screen name from the newest logs (§7.2): kept on this machine, set by hand when this fails.</summary>
    private string? GuessMe(List<FileInfo> logs) =>
        MtgoGameLog.GuessMe(logs.OrderByDescending(f => f.LastWriteTimeUtc).Take(60).Select(ReadLog).OfType<GameLogFile>());

    private static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[fs.Length];
        fs.ReadExactly(bytes);
        return bytes;
    }

    public void Dispose() { }
}

/// <summary>Where MTGO keeps its files (§7.2).</summary>
public static class MtgoPaths
{
    public const string HistoryFile = "mtgo_game_history";

    /// <summary>ClickOnce's data root: <c>%LOCALAPPDATA%\Apps\2.0\Data</c>.</summary>
    public static string DefaultRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apps", "2.0", "Data");

    /// <summary>The folders under <paramref name="root"/> holding a history file or game logs (one per MTGO version).</summary>
    public static List<string> DataFolders(string root)
    {
        if (!Directory.Exists(root)) return [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        try
        {
            return [.. Directory.EnumerateFiles(root, HistoryFile, options)
                .Concat(Directory.EnumerateFiles(root, "Match_GameLog_*.dat", options))
                .Select(Path.GetDirectoryName).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        catch (IOException) { return []; }
    }

    public static bool IsRunning()
    {
        var running = Process.GetProcessesByName("MTGO");
        foreach (var p in running) p.Dispose();
        return running.Length > 0;
    }
}
