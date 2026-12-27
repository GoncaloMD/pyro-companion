using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Companion.Contracts;

namespace Companion.Sources.Arena;

/// <summary>
/// Arena, live (architecture §6.2): tails <c>Player.log</c> while the game writes it and reports each match when it
/// completes. Polled (no file watcher: cheap, no edge cases).
/// <list type="bullet">
/// <item><b>Sessions:</b> a log is identified by a hash of its first 4 KB (Arena writes far more than that at start).
/// When Arena restarts it renames the log to <c>Player-prev.log</c> and starts a new one: the rest of the old session
/// is read from there, then the new log from its start.</item>
/// <item><b>Cursor:</b> the session and the byte offset to resume from: the oldest match still open, so a companion
/// restart rebuilds a half-seen match instead of losing it (matches read twice are deduped by the outbox / server).
/// It also keeps the queues' deck names (listed at login, long before a match), the drafts still open and whether Detailed Logs is on.</item>
/// <item><b>First run / a session never seen:</b> <c>Player-prev.log</c> and <c>Player.log</c> are read from the start.</item>
/// <item><b>Detailed Logs:</b> Arena prints <c>DETAILED LOGS: ENABLED|DISABLED</c> at start; off means no match data
/// at all, so it's a blocking status (§6.1).</item>
/// </list>
/// </summary>
public sealed class ArenaLiveSource : IMatchSource
{
    public const string SourceId = "arena-log";
    public const int SessionBytes = 4096;
    public const string DetailedLogsHelp =
        "Turn on Detailed Logs in Arena (Options › Account › Detailed Logs (Plugin Support)), then restart Arena.";

    private sealed record Cursor(
        [property: JsonPropertyName("session")] string Session,
        [property: JsonPropertyName("offset")] long Offset,
        [property: JsonPropertyName("deck_names")] Dictionary<string, string>? DeckNames,     // before 0.1.11: read, never written
        [property: JsonPropertyName("detailed_logs")] bool? DetailedLogs,
        [property: JsonPropertyName("courses")] Dictionary<string, ArenaCourse>? Courses = null,
        [property: JsonPropertyName("drafts")] IReadOnlyList<ArenaOpenDraft>? Drafts = null);

    private readonly string _logDir;
    private readonly Func<string, ArenaCardDatabase?> _openCards;
    private readonly ArenaMatchAssembler _assembler;
    private ArenaCardDatabase? _cards;
    private string? _cardsInstall;

    private Cursor? _saved;
    private bool _started;
    private string? _session;
    private long _readPos;
    private bool? _detailedLogs;
    private ArenaEntrySplitter _splitter = new();

    /// <param name="logDir">Arena's log folder (<see cref="ArenaPaths.DefaultLogDirectory"/>).</param>
    /// <param name="openCards">Opens the card DB of an install folder (default: <see cref="ArenaCardDatabase.OpenFromInstall"/>; tests: none).</param>
    public ArenaLiveSource(string logDir, string clientVersion, Func<string, ArenaCardDatabase?>? openCards = null)
    {
        _logDir = logDir;
        _openCards = openCards ?? ArenaCardDatabase.OpenFromInstall;
        _assembler = new ArenaMatchAssembler(null, clientVersion);
        _clientVersion = clientVersion;
    }

    private readonly string _clientVersion;

    /// <summary>
    /// A stored recording read again with this version's reader and the card DB of the install being watched; null
    /// until that DB is open (no Arena log seen yet, or no install found).
    /// </summary>
    public ClientMatchRecord? Replay(GameStream stream) =>
        _cards is null ? null : ArenaRecording.Replay(stream, _cards, _clientVersion);

    public string Id => SourceId;

    /// <summary>Record each match whole (masterplan E8): the batches carry their recordings. The setting "Keep full game records".</summary>
    public bool Record { get => _assembler.Record; set => _assembler.Record = value; }

    private string CurrentLog => Path.Combine(_logDir, "Player.log");
    private string PreviousLog => Path.Combine(_logDir, "Player-prev.log");

    public void Restore(string? cursor)
    {
        _saved = null;
        if (cursor is null) return;
        try { _saved = JsonSerializer.Deserialize<Cursor>(cursor); }
        catch (JsonException) { }   // unreadable: start over (the outbox dedupes what's read again)
    }

    public SourceBatch Poll()
    {
        if (!File.Exists(CurrentLog) || SessionOf(CurrentLog) is not { } session)
            return new SourceBatch([], CursorJson(), new SourceStatus(SourceState.Waiting, "Waiting for Arena."));

        if (!_started)
        {
            Start(session);
            _started = true;
        }
        else if (session != _session || new FileInfo(CurrentLog).Length < _readPos)
        {
            // Arena restarted: the rest of the old session is in Player-prev.log now
            if (File.Exists(PreviousLog) && SessionOf(PreviousLog) == _session) Read(PreviousLog, final: true);
            NewSession(session);
        }

        Read(CurrentLog, final: false);
        var status = _detailedLogs == false
            ? new SourceStatus(SourceState.NeedsSetting, DetailedLogsHelp)
            : new SourceStatus(SourceState.Watching);
        // Finished matches, then the live ones (started, or a game ended, since the last poll)
        return new SourceBatch([.. _assembler.TakeCompleted(), .. _assembler.TakeLive(DateTimeOffset.UtcNow)], CursorJson(), status,
            _assembler.TakeStreams());
    }

    /// <summary>The first poll: resume where the cursor says, finishing the previous log first when that's where it points.</summary>
    private void Start(string session)
    {
        var c = _saved;
        _assembler.RestoreCourses(c?.Courses, c?.DeckNames);
        _assembler.RestoreDrafts(c?.Drafts);
        if (c is not null && c.Session == session)
        {
            (_session, _readPos, _detailedLogs) = (session, c.Offset, c.DetailedLogs);
            UseCards(CurrentLog);
            return;
        }
        // The cursor's session is now the previous log (finish it from the cursor), or one never seen (read it all)
        if (File.Exists(PreviousLog) && SessionOf(PreviousLog) is { } previous)
        {
            var resume = c is not null && c.Session == previous;
            (_session, _readPos, _detailedLogs) = (previous, resume ? c!.Offset : 0, resume ? c!.DetailedLogs : null);
            UseCards(PreviousLog);
            Read(PreviousLog, final: true);
        }
        NewSession(session);
    }

    private void NewSession(string session)
    {
        _assembler.NewSession();
        _splitter = new ArenaEntrySplitter();
        (_session, _readPos, _detailedLogs) = (session, 0, null);
        UseCards(CurrentLog);
    }

    /// <summary>
    /// Reads complete lines from <see cref="_readPos"/> to the end. A last line without its line break is left for the
    /// next poll (Arena is still writing it), unless <paramref name="final"/> (a log Arena no longer writes).
    /// </summary>
    private void Read(string path, bool final)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length <= _readPos) return;
        fs.Seek(_readPos, SeekOrigin.Begin);
        var buffer = new byte[1 << 16];
        var line = new MemoryStream();
        var lineStart = _readPos;
        int n;
        while ((n = fs.Read(buffer)) > 0)
        {
            var from = 0;
            for (var i = 0; i < n; i++)
            {
                if (buffer[i] != (byte)'\n') continue;
                line.Write(buffer, from, i - from);
                var length = line.Length;
                Line(line, lineStart);
                lineStart += length + 1;
                line.SetLength(0);
                from = i + 1;
            }
            line.Write(buffer, from, n - from);
        }
        if (final && line.Length > 0)
        {
            var length = line.Length;
            Line(line, lineStart);
            lineStart += length;
        }
        _readPos = lineStart;
    }

    private void Line(MemoryStream bytes, long offset)
    {
        var text = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimEnd('\r');
        if (text.StartsWith("DETAILED LOGS: ", StringComparison.Ordinal))
            _detailedLogs = text.EndsWith("ENABLED", StringComparison.Ordinal) ? true
                : text.EndsWith("DISABLED", StringComparison.Ordinal) ? false : _detailedLogs;
        foreach (var (entry, at) in _splitter.Push(text, offset))
            using (entry) _assembler.Accept(entry, at);
    }

    /// <summary>The card DB of the install this log comes from (reopened only when the install changes).</summary>
    private void UseCards(string logPath)
    {
        var install = ArenaPaths.FindInstallDirectory(logPath);
        if (install == _cardsInstall && _cards is not null) return;
        _cards?.Dispose();
        _cards = install is null ? null : _openCards(install);
        _cardsInstall = install;
        _assembler.Cards = _cards;
    }

    private string? CursorJson()
    {
        if (_session is null) return null;
        // The earliest of: the oldest open match, an entry half read, everything read
        var offset = new[] { _assembler.OldestOpenOffset, _splitter.PendingOffset, _readPos }.Where(o => o is not null).Min()!.Value;
        return JsonSerializer.Serialize(new Cursor(_session, offset, null, _detailedLogs, _assembler.Courses.ToDictionary(),
            _assembler.OpenDrafts is { Count: > 0 } drafts ? drafts : null));
    }

    /// <summary>A log's identity: a hash of its first 4 KB; null while it's shorter (Arena is just starting).</summary>
    internal static string? SessionOf(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < SessionBytes) return null;
        var head = new byte[SessionBytes];
        fs.ReadExactly(head);
        return Convert.ToHexStringLower(SHA256.HashData(head))[..16];
    }

    public void Dispose() => _cards?.Dispose();
}
