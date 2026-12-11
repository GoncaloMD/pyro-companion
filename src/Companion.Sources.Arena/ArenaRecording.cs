using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Companion.Contracts;

namespace Companion.Sources.Arena;

/// <summary>
/// Arena game recordings (masterplan E8, ledger docs/game-recording-plan.md §4.2): a match's entries as Arena wrote
/// them, chosen by an allow-list, with player names and ids replaced by <c>me</c> / <c>opp</c>, nothing else changed.
/// <see cref="Replay"/> feeds a recording back to the same assembler the live read uses: the record it gives is the
/// live record (the replay test), so anything the ledger shows can be derived again from the file.
/// </summary>
public static partial class ArenaRecording
{
    public const string Format = "arena-entries";
    /// <summary>v1 (2026-12-06): entries <c>{o, dir, kind, ts, raw}</c>; context = the event's course.</summary>
    public const int FormatVersion = 1;
    /// <summary>v1: <see cref="AllowedKinds"/> plus the course responses.</summary>
    public const int AllowListVersion = 1;
    /// <summary>v1: user ids, player names, session ids, the opponent's course id.</summary>
    public const int ScrubVersion = 1;

    /// <summary>The match entries a recording keeps; the course responses (<see cref="ArenaLogReader.CourseResponseKinds"/>) too.</summary>
    public static readonly IReadOnlySet<string> AllowedKinds = new HashSet<string>
    {
        "MatchGameRoomStateChangedEvent", "GreToClientEvent", "ClientToGremessage",
        // What I hover, and when (2026-12-06: 200-580 per match, ~+5 KB): kept, as everything the game sends is
        "ClientToGreuimessage",
    };

    public static bool Allowed(string kind) => AllowedKinds.Contains(kind) || ArenaLogReader.CourseResponseKinds.Contains(kind);

    /// <summary>One entry as recorded: the order in the match, direction, kind, the header's time, the body's text.</summary>
    internal sealed record Entry(EntryDirection Direction, string Kind, string? Time, string Raw);

    /// <summary>A player of the match, as the room lists them: what the scrub replaces (raw values never leave the assembler).</summary>
    internal sealed record Player(bool Me, string? UserId, string? Name, string? SessionId, string? CourseId);

    /// <summary>The players of a room state's <c>reservedPlayers</c> (and its <c>players</c>), mine marked by my user id.</summary>
    internal static IEnumerable<Player> Players(JsonElement roomConfig, string myUserId)
    {
        if (!roomConfig.TryGetProperty("reservedPlayers", out var list) || list.ValueKind != JsonValueKind.Array) yield break;
        foreach (var p in list.EnumerateArray())
        {
            var user = Str(p, "userId");
            yield return new Player(user == myUserId, user, Str(p, "playerName"), Str(p, "sessionId"), Str(p, "courseId"));
        }
    }

    /// <summary>
    /// The recording of a match: its entries scrubbed (<see cref="Scrub"/>), checked (<see cref="Leak"/>), and its header.
    /// A leak withholds the whole recording (nothing is written) and says which kind of value leaked.
    /// </summary>
    internal static GameStream Build(GameStreamHeader header, IReadOnlyList<Entry> entries, IReadOnlyCollection<Player> players)
    {
        var replacements = Replacements(players);
        var lines = new List<string>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var raw = Scrub(e.Raw, replacements);
            if (Leak(raw, players) is { } leak) return new GameStream(header, [], $"{leak} in a {e.Kind} entry");
            lines.Add(Line(i, e with { Raw = raw }));
        }
        if (header.Context is { } context && Leak(context.ToJsonString(), players) is { } inContext)
            return new GameStream(header, [], $"{inContext} in the context");
        return new GameStream(header, lines);
    }

    private static string Line(int order, Entry e)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("o", order);
            w.WriteString("dir", e.Direction == EntryDirection.ToClient ? "in" : "out");
            w.WriteString("kind", e.Kind);
            if (e.Time is null) w.WriteNull("ts"); else w.WriteString("ts", e.Time);
            w.WriteString("raw", e.Raw);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ---- the scrub (plan §4.4) ------------------------------------------------------------------------------

    /// <summary>
    /// Each private value → its stand-in: user ids and player names → <c>me</c> / <c>opp</c>, session ids →
    /// <c>me-session</c> / <c>opp-session</c>, the opponent's course id → <c>opp-course</c> (mine is my event's id: kept).
    /// </summary>
    private static List<(string Value, string With)> Replacements(IEnumerable<Player> players)
    {
        var list = new List<(string, string)>();
        foreach (var p in players)
        {
            var who = p.Me ? "me" : "opp";
            if (p.UserId is { Length: > 0 } u) list.Add((u, who));
            if (p.Name is { Length: > 0 } n) list.Add((n, who));
            if (p.SessionId is { Length: > 0 } s) list.Add((s, who + "-session"));
            if (!p.Me && p.CourseId is { Length: > 0 } c) list.Add((c, "opp-course"));
        }
        // Longest first: a value inside another is replaced after it
        return [.. list.DistinctBy(x => x.Item1).OrderByDescending(x => x.Item1.Length)];
    }

    /// <summary>Replaces whole JSON strings only (<c>"value"</c>, as written or JSON-escaped): nothing else in the text changes.</summary>
    internal static string Scrub(string raw, IReadOnlyList<(string Value, string With)> replacements)
    {
        foreach (var (value, with) in replacements)
        {
            var quoted = "\"" + with + "\"";
            raw = raw.Replace("\"" + value + "\"", quoted, StringComparison.Ordinal);
            var escaped = JsonEncodedText.Encode(value).ToString();
            if (escaped != value) raw = raw.Replace("\"" + escaped + "\"", quoted, StringComparison.Ordinal);
        }
        return raw;
    }

    internal static string Scrub(string raw, IEnumerable<Player> players) => Scrub(raw, Replacements(players));

    /// <summary>
    /// The guard (fail closed): any private value left anywhere in the text (not just as a whole string), or anything
    /// shaped like a credential or an e-mail address. Returns what kind leaked, never the value.
    /// </summary>
    internal static string? Leak(string text, IEnumerable<Player> players)
    {
        foreach (var p in players)
        {
            if (Has(text, p.UserId)) return "a user id";
            if (Has(text, p.Name)) return "a player name";
            if (Has(text, p.SessionId)) return "a session id";
            if (!p.Me && Has(text, p.CourseId)) return "the opponent's course id";
        }
        if (Jwt().IsMatch(text)) return "a token";
        if (Bearer().IsMatch(text)) return "a bearer token";
        if (CredentialKey().IsMatch(text)) return "a credential field";
        if (Email().IsMatch(text)) return "an e-mail address";
        return null;

        static bool Has(string text, string? value) =>
            value is { Length: >= 5 } && (text.Contains(value, StringComparison.Ordinal)
                || text.Contains(JsonEncodedText.Encode(value).ToString(), StringComparison.Ordinal));
    }

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"(?i)\bbearer\s+[A-Za-z0-9._~+/-]{10,}")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?i)""(access_?token|refresh_?token|id_?token|auth_?token|password|authorization|client_?secret)""\s*:")]
    private static partial Regex CredentialKey();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    // ---- the replay (plan §5.4) -----------------------------------------------------------------------------

    /// <summary>
    /// Reads a recording the way the live source read the log: the context first (the courses known then), then each
    /// entry into a fresh assembler. Gives the match's record (incomplete when the recording is), or null.
    /// </summary>
    public static ClientMatchRecord? Replay(GameStream stream, ArenaCardDatabase? cards, string clientVersion)
    {
        if (stream.Header.Format != Format || stream.Header.FormatVersion > FormatVersion)
            throw new NotSupportedException($"{stream.Header.Format} v{stream.Header.FormatVersion} isn't an Arena recording this version reads");
        var assembler = new ArenaMatchAssembler(cards, clientVersion);
        if (stream.Header.Context?["courses"] is JsonObject courses)
            assembler.RestoreCourses(courses.Deserialize<Dictionary<string, ArenaCourse>>());
        foreach (var line in stream.Entries)
        {
            var e = JsonNode.Parse(line)!.AsObject();
            var kind = e["kind"]!.GetValue<string>();
            var raw = e["raw"]!.GetValue<string>();
            var direction = e["dir"]!.GetValue<string>() == "in" ? EntryDirection.ToClient : EntryDirection.ToServer;
            // Every match entry's header names me (the scrub made my id "me"); front-door responses name no one
            var user = ArenaLogReader.CourseResponseKinds.Contains(kind) ? "" : "me";
            using var entry = new ArenaLogEntry(direction, user, kind, JsonDocument.Parse(raw), raw, e["ts"]?.GetValue<string>());
            assembler.Accept(entry);
        }
        return assembler.Results(includeOpen: true).FirstOrDefault(r => r.ExternalMatchId == stream.Header.ExternalMatchId);
    }

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
