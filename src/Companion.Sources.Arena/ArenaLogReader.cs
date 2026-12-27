using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Companion.Sources.Arena;

/// <summary>Which way a match entry travels: server → client ("Match to &lt;id&gt;") or client → server ("&lt;id&gt; to Match").</summary>
public enum EntryDirection { ToClient, ToServer }

/// <summary>One match-related log entry: its header plus the parsed JSON body. Dispose it once handled.</summary>
/// <param name="raw">The body's text as Arena wrote it (line breaks as LF): what a recording keeps (masterplan E8).</param>
/// <param name="time">The header's time, as written (local, no zone); null for front-door responses, which have none.</param>
public sealed class ArenaLogEntry(EntryDirection direction, string userId, string kind, JsonDocument body, string raw = "", string? time = null) : IDisposable
{
    public EntryDirection Direction { get; } = direction;
    /// <summary>The local player's Arena user id, from the header. Used only to find "my" seat; never leaves the machine.</summary>
    public string UserId { get; } = userId;
    /// <summary>e.g. MatchGameRoomStateChangedEvent, GreToClientEvent, ClientToGremessage.</summary>
    public string Kind { get; } = kind;
    public JsonElement Body => body.RootElement;
    public string Raw { get; } = raw;
    public string? Time { get; } = time;
    public void Dispose() => body.Dispose();
}

/// <summary>
/// Splits Player.log into match entries (architecture §6.2, §12.3): a header line
/// <c>[UnityCrossThreadLogger]&lt;time&gt;: Match to &lt;userId&gt;: &lt;Kind&gt;</c> (or <c>&lt;userId&gt; to Match: &lt;Kind&gt;</c>)
/// followed by a JSON body that is one line for server messages and pretty-printed over many lines for client messages.
/// The draft messages (<see cref="ArenaDraft.Kinds"/>) are read too: requests carry their JSON on the header's own line.
/// Everything else in the log is skipped.
/// </summary>
public static partial class ArenaLogReader
{
    [GeneratedRegex(@"^\[UnityCrossThreadLogger\](?<t>[^:]*?\d+:\d+:\d+(?: [AP]M)?): (?:Match to (?<to>\w+): (?<k1>\w+)|(?<from>\w+) to Match: (?<k2>\w+))\s*$")]
    private static partial Regex Header();

    /// <summary>
    /// A front-door response, e.g. <c>&lt;== EventGetCoursesV2(&lt;request id&gt;)</c> followed by one JSON line: the
    /// client's event courses with each queue's deck (its name and list). Read for <see cref="CourseResponseKinds"/> only.
    /// </summary>
    [GeneratedRegex(@"^(?:\[UnityCrossThreadLogger\])?<== (?<k>\w+)\([^)]*\)\s*$")]
    private static partial Regex Response();

    /// <summary>
    /// A front-door request, <c>==&gt; BotDraftDraftPick {…}</c>, or a notice, <c>Draft.Notify {…}</c>: its JSON follows on
    /// the same line (or, for a notice, on the next). Read for <see cref="ArenaDraft.Kinds"/> only.
    /// </summary>
    [GeneratedRegex(@"^\[UnityCrossThreadLogger\](?:==> (?<k>\w+)|(?<n>Draft\.Notify))\s*(?<json>\{.*)?$")]
    private static partial Regex Sent();

    /// <summary>A time on a line of its own, written before each front-door response.</summary>
    [GeneratedRegex(@"^\[UnityCrossThreadLogger\](?<t>\d[^:{]*?\d+:\d+:\d+(?: ?[AP]M)?)\s*$")]
    private static partial Regex Stamp();

    /// <summary>The frame number Arena's own copies of its logs (<c>UTC_Log - …</c>) put before a header.</summary>
    [GeneratedRegex(@"^\[\d+\] (?=\[UnityCrossThreadLogger\])")]
    private static partial Regex Frame();

    /// <summary>A line of one of Arena's own copies, as Player.log has it.</summary>
    internal static string WithoutFrame(string line) => line.StartsWith('[') ? Frame().Replace(line, "") : line;

    /// <summary>The responses that carry course decks (the deck each queue plays: name, list).</summary>
    public static readonly IReadOnlySet<string> CourseResponseKinds = new HashSet<string>
    {
        "EventGetCoursesV2", "EventGetCourses", "EventSetDeckV2", "EventSetDeckV3", "EventJoin",
    };

    /// <summary>Counts of entries that had a header but no parseable JSON body (for the unknown-entry ratchet).</summary>
    public sealed class Stats { public int Entries; public int BadJson; }

    /// <summary>Reads a whole log (the CLI's one-shot parse and the tests). The live tailer pushes lines into an <see cref="ArenaEntrySplitter"/> itself.</summary>
    public static IEnumerable<ArenaLogEntry> Read(TextReader reader, Stats? stats = null)
    {
        var splitter = new ArenaEntrySplitter(stats);
        while (reader.ReadLine() is { } line)
            foreach (var (entry, _) in splitter.Push(WithoutFrame(line), 0))
                yield return entry;
    }

    internal static bool TryHeader(string line, out EntryDirection direction, out string userId, out string kind, out string? time)
    {
        var m = Header().Match(line);
        if (m.Success)
        {
            direction = m.Groups["to"].Success ? EntryDirection.ToClient : EntryDirection.ToServer;
            userId = m.Groups["to"].Success ? m.Groups["to"].Value : m.Groups["from"].Value;
            kind = m.Groups["k1"].Success ? m.Groups["k1"].Value : m.Groups["k2"].Value;
            time = m.Groups["t"].Value.Trim();
            return true;
        }
        if (Response().Match(line) is { Success: true } r)
        {
            var name = r.Groups["k"].Value;
            if (!CourseResponseKinds.Contains(name)) name = DraftKind(name);
            if (name is not null)
            {
                (direction, userId, kind, time) = (EntryDirection.ToClient, "", name, null);
                return true;
            }
        }
        (direction, userId, kind, time) = (default, "", "", null);
        return false;
    }

    /// <summary>A draft request or notice: its kind, and its JSON when the line has it.</summary>
    internal static bool TrySent(string line, out EntryDirection direction, out string kind, out string? json)
    {
        (direction, kind, json) = (default, "", null);
        if (Sent().Match(line) is not { Success: true } m) return false;
        var notice = m.Groups["n"].Success;
        if (DraftKind(notice ? m.Groups["n"].Value : m.Groups["k"].Value) is not { } known) return false;
        // Business events tell of many things; only those with a draft pick are read
        if (known == ArenaDraft.BusinessEvents && !line.Contains("PickGrpId", StringComparison.Ordinal)) return false;
        (direction, kind, json) = (notice ? EntryDirection.ToClient : EntryDirection.ToServer, known, m.Groups["json"].Success ? m.Groups["json"].Value : null);
        return true;
    }

    internal static string? TimeOf(string line) => Stamp().Match(line) is { Success: true } m ? m.Groups["t"].Value : null;

    private static string? DraftKind(string name) =>
        name.Replace("_", "", StringComparison.Ordinal) is var plain && ArenaDraft.Kinds.Contains(plain) ? plain : null;
}

/// <summary>
/// Splits log lines into entries as they arrive (architecture §6.2), so a log still being written can be fed a line at
/// a time: a header line, then a JSON body that is one line (server messages) or pretty-printed over many (client
/// messages), balanced string- and escape-aware. A header not followed by JSON is dropped; every other line is noise.
/// Each entry comes with the byte offset of its header line, where a re-read must start to rebuild it.
/// </summary>
public sealed class ArenaEntrySplitter(ArenaLogReader.Stats? stats = null)
{
    private (EntryDirection Direction, string UserId, string Kind, string? Time, long Offset)? _header;
    private StringBuilder? _json;
    private int _depth;
    private bool _inString, _escaped;
    /// <summary>The last time the log showed: a draft message's own header has none.</summary>
    private string? _lastTime;

    /// <summary>Where the entry being read started (its header line), while one is half read; a cursor must not pass it.</summary>
    public long? PendingOffset => _header?.Offset;

    /// <summary>Feeds one line (without its line break) that starts at byte <paramref name="offset"/>.</summary>
    public IEnumerable<(ArenaLogEntry Entry, long Offset)> Push(string line, long offset)
    {
        if (_json is not null)
        {
            if (Accumulate(line) is { } done) yield return done;
            yield break;
        }
        if (_header is not null && line.TrimStart().StartsWith('{'))
        {
            if (Begin(line) is { } done) yield return done;
            yield break;
        }
        // Not a body: this line may itself be the next header
        _header = null;
        if (ArenaLogReader.TryHeader(line, out var direction, out var userId, out var kind, out var time))
        {
            _lastTime = time ?? _lastTime;
            _header = (direction, userId, kind, ArenaDraft.Kinds.Contains(kind) ? _lastTime : time, offset);
        }
        else if (ArenaLogReader.TrySent(line, out direction, out kind, out var json))
        {
            _header = (direction, "", kind, _lastTime, offset);
            if (json is not null && Begin(json) is { } done) yield return done;
        }
        else _lastTime = ArenaLogReader.TimeOf(line) ?? _lastTime;
    }

    private (ArenaLogEntry, long)? Begin(string line)
    {
        _json = new StringBuilder();
        _depth = 0; _inString = false; _escaped = false;
        return Accumulate(line);
    }

    private (ArenaLogEntry, long)? Accumulate(string line)
    {
        _json!.Append(line).Append('\n');
        foreach (var ch in line)
        {
            if (_escaped) { _escaped = false; continue; }
            if (_inString) { if (ch == '\\') _escaped = true; else if (ch == '"') _inString = false; continue; }
            if (ch == '"') _inString = true;
            else if (ch == '{') _depth++;
            else if (ch == '}') _depth--;
        }
        if (_depth > 0) return null;

        var (direction, userId, kind, time, offset) = _header!.Value;
        var json = _json.ToString(0, _json.Length - 1);   // without the last line break
        _json = null;
        _header = null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { if (stats is not null) stats.BadJson++; return null; }
        if (stats is not null) stats.Entries++;
        return (new ArenaLogEntry(direction, userId, kind, doc, json, time), offset);
    }
}
