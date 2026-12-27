using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Companion.Sources.Arena;

/// <summary>
/// Turns a real Player.log into a corpus file the parser tests can keep (architecture §11): only the entries the parser
/// reads survive (match messages, course listings), plus the Detailed Logs line. What could identify the player goes:
/// <list type="bullet">
/// <item>user ids (headers and JSON), player / screen names, session / account / persona ids → stable pseudonyms
/// (<c>U1</c>, <c>Player1</c>, …), the same value always mapping to the same one;</item>
/// <item>every UUID (match ids, course ids, deck ids) → a stable fake UUID;</item>
/// <item>deck names → <c>Deck 1</c>, …; the install path → a fixed one; header times → a fixed time.</item>
/// </list>
/// The JSON is written on one line per entry (the multi-line client format is covered by the synthetic log). Review a
/// scrubbed file before committing it; raw logs are never committed.
/// </summary>
public static partial class ArenaLogScrubber
{
    private static readonly Dictionary<string, string> PseudonymPrefix = new(StringComparer.OrdinalIgnoreCase)
    {
        ["userId"] = "U", ["playerName"] = "Player", ["screenName"] = "Player", ["displayName"] = "Player",
        ["sessionId"] = "S", ["accountId"] = "A", ["personaId"] = "P", ["playerId"] = "U", ["clientId"] = "C",
    };

    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex Uuid();

    public static string Scrub(TextReader input)
    {
        var state = new State();
        var output = new StringBuilder();
        output.Append("Mono path[0] = 'C:/Games/MTGA/MTGA_Data/Managed'\n");
        var splitter = new ArenaEntrySplitter();
        while (input.ReadLine() is { } line)
        {
            if (line.StartsWith("DETAILED LOGS: ", StringComparison.Ordinal)) output.Append(line.TrimEnd('\r')).Append('\n');
            foreach (var (entry, _) in splitter.Push(ArenaLogReader.WithoutFrame(line), 0))
                using (entry)
                {
                    var header = Header(entry, state);   // first: it numbers me before the body's players
                    var body = Clean(JsonNode.Parse(entry.Body.GetRawText())!, null, state)!.ToJsonString();
                    // A request or a notice has its JSON on its own line
                    var sent = entry.UserId.Length == 0 && (entry.Direction == EntryDirection.ToServer || entry.Kind == ArenaDraft.Notify);
                    output.Append(header).Append(sent ? ' ' : '\n').Append(body).Append('\n');
                }
        }
        return output.ToString();
    }

    private static string Header(ArenaLogEntry e, State state)
    {
        if (e.UserId.Length == 0)
            return e.Direction == EntryDirection.ToServer ? $"[UnityCrossThreadLogger]==> {e.Kind}"
                : e.Kind == ArenaDraft.Notify ? $"[UnityCrossThreadLogger]{e.Kind}" : $"<== {e.Kind}(1)";
        var user = state.Pseudonym("userId", e.UserId);
        return e.Direction == EntryDirection.ToClient
            ? $"[UnityCrossThreadLogger]1/1/2026 12:00:00 PM: Match to {user}: {e.Kind}"
            : $"[UnityCrossThreadLogger]1/1/2026 12:00:00 PM: {user} to Match: {e.Kind}";
    }

    private static JsonNode? Clean(JsonNode? node, string? key, State state)
    {
        switch (node)
        {
            case JsonObject obj:
                var isDeck = obj.ContainsKey("DeckId") || obj.ContainsKey("deckId");
                foreach (var (k, v) in obj.ToList())
                {
                    if (isDeck && k is "Name" or "name" && v?.GetValueKind() == JsonValueKind.String)
                        obj[k] = state.Pseudonym("deckName", v.GetValue<string>(), "Deck ");
                    else
                        obj[k] = Clean(v?.DeepClone(), k, state);
                }
                return obj;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++) arr[i] = Clean(arr[i]?.DeepClone(), key, state);
                return arr;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                if (key is not null && PseudonymPrefix.TryGetValue(key, out var prefix)) return state.Pseudonym(key, text, prefix);
                if (Uuid().IsMatch(text)) return state.FakeUuid(text);
                if (text.StartsWith('{'))   // a request's or a payload's JSON, written as text
                {
                    try { return Clean(JsonNode.Parse(text), null, state)!.ToJsonString(); }
                    catch (JsonException) { }
                }
                return value;
            default:
                return node;
        }
    }

    private sealed class State
    {
        private readonly Dictionary<string, string> _names = [];
        private readonly Dictionary<string, int> _counters = [];
        private readonly Dictionary<string, string> _uuids = [];

        public string Pseudonym(string family, string value, string? prefix = null)
        {
            prefix ??= PseudonymPrefix.GetValueOrDefault(family, "X");
            // user ids share one map, whichever key they came under, so a seat and a header still agree
            var mapKey = $"{prefix}\u0000{value}";
            if (_names.TryGetValue(mapKey, out var known)) return known;
            var n = _counters[prefix] = _counters.GetValueOrDefault(prefix) + 1;
            return _names[mapKey] = $"{prefix}{n}";
        }

        public string FakeUuid(string value)
        {
            if (_uuids.TryGetValue(value.ToLowerInvariant(), out var known)) return known;
            return _uuids[value.ToLowerInvariant()] = $"00000000-0000-4000-8000-{_uuids.Count + 1:D12}";
        }
    }
}
