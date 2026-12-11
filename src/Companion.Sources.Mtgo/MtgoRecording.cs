using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>
/// MTGO game recordings (masterplan E8, ledger docs/game-recording-plan.md §4.3): everything a match's record was built
/// from, so it can be built again. MTGO's files are binary (the game log's strings are length-prefixed, the history is
/// BinaryFormatter), so a recording holds them decoded: the game log's lines with their times (player names replaced by
/// <c>me</c> / <c>opp</c>, nothing else changed), the history's entry, and what the add-on reported (the match, my hand,
/// my deck between games). The deck the match was played with, its event place and the time zone are worked out from
/// other matches and files: the companion's context, in the header. <see cref="Replay"/> builds the record again; it
/// equals the live one (the replay test).
/// </summary>
public static partial class MtgoRecording
{
    public const string Format = "mtgo-entries";
    /// <summary>v1 (2026-12-06): entries <c>history</c>, <c>line</c>, <c>agent</c>, <c>hand</c>, <c>game_deck</c>; context zone / place / deck / token.</summary>
    /// <summary>v2 (2026-12-09): entries <c>board</c> (the add-on's board messages, game log v2).</summary>
    public const int FormatVersion = 2;
    public const int AllowListVersion = 1;
    /// <summary>v1: player names in game-log lines (outside card references); a casual room's typed name dropped.</summary>
    public const int ScrubVersion = 1;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>What a match's record was made from (the live source has all of it at hand when it sends the record).</summary>
    internal sealed record Inputs(
        HistoryMatch? History, MtgoEventPlace Place, GameLogFile? Log, string Me, MtgoDeck? Deck, TimeZoneInfo Zone,
        AgentMatch? Agent, IReadOnlyList<AgentHand>? Hands, IReadOnlyList<AgentGameDeck>? GameDecks, IReadOnlyList<AgentBoard>? Boards = null);

    internal static GameStream Build(Inputs x, string externalMatchId, DateTimeOffset startedAt, DateTimeOffset? endedAt, bool complete, string clientVersion)
    {
        var players = x.Log is null ? [] : MtgoGameLog.Players(x.Log);
        var names = StandIns(x.Me, players);
        var entries = new List<JsonObject>();
        if (x.History is { } h)
        {
            // A casual room's name is text its creator typed (never uploaded): dropped. Leagues and tournaments keep theirs
            var kept = x.Place.Kind == EventKind.Play ? h with { Event = h.Event with { Description = null } } : h;
            entries.Add(new JsonObject { ["kind"] = "history", ["match"] = JsonSerializer.SerializeToNode(kept, Json) });
        }
        foreach (var line in x.Log?.Lines ?? [])
            entries.Add(new JsonObject { ["kind"] = "line", ["at"] = line.Time.Ticks, ["text"] = Scrub(line.Text, names) });
        if (x.Agent is { } a) entries.Add(new JsonObject { ["kind"] = "agent", ["match"] = JsonSerializer.SerializeToNode(a, Json) });
        foreach (var hand in x.Hands ?? []) entries.Add(new JsonObject { ["kind"] = "hand", ["read"] = JsonSerializer.SerializeToNode(hand, Json) });
        foreach (var board in x.Boards ?? []) entries.Add(new JsonObject { ["kind"] = "board", ["read"] = JsonSerializer.SerializeToNode(board, Json) });
        foreach (var deck in x.GameDecks ?? []) entries.Add(new JsonObject { ["kind"] = "game_deck", ["read"] = JsonSerializer.SerializeToNode(deck, Json) });

        var context = new JsonObject
        {
            ["zone"] = x.Zone.ToSerializedString(),
            ["place"] = JsonSerializer.SerializeToNode(x.Place, Json),
            ["deck"] = x.Deck is null ? null : JsonSerializer.SerializeToNode(x.Deck, Json),
            ["log_token"] = x.Log?.Token,
        };
        var header = new GameStreamHeader
        {
            Format = Format,
            FormatVersion = FormatVersion,
            RecordingId = Guid.CreateVersion7(startedAt),
            Source = "mtgo",
            ExternalMatchId = externalMatchId,
            ExternalEventId = x.Place.ExternalId,
            EventName = x.Place.Kind == EventKind.Play ? null : x.Place.Name,
            ClientVersion = clientVersion,
            StartedAt = startedAt,
            EndedAt = endedAt,
            Complete = complete,
            AllowListVersion = AllowListVersion,
            ScrubVersion = ScrubVersion,
            Context = context,
        };

        var lines = new List<string>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = new JsonObject { ["o"] = i };
            foreach (var (k, v) in entries[i]) e[k] = v?.DeepClone();
            var text = e.ToJsonString();
            if (Leak(text, names) is { } leak) return new GameStream(header, [], $"{leak} in a {entries[i]["kind"]} entry");
            lines.Add(text);
        }
        if (Leak(context.ToJsonString(), names) is { } inContext) return new GameStream(header, [], $"{inContext} in the context");
        return new GameStream(header, lines);
    }

    // ---- the scrub (plan §4.4) ------------------------------------------------------------------------------

    /// <summary>Me → <c>me</c>, the first other player → <c>opp</c>, any more → <c>p3</c>, <c>p4</c>…</summary>
    private static List<(string Name, string With)> StandIns(string me, IReadOnlyList<string> players)
    {
        var list = new List<(string, string)> { (me, "me") };
        var n = 1;
        foreach (var p in players.Where(p => p != me)) list.Add((p, n++ == 1 ? "opp" : $"p{n}"));
        return [.. list.Where(x => x.Item1.Length > 0).DistinctBy(x => x.Item1)];
    }

    [GeneratedRegex(@"@\[.*?@\]")] private static partial Regex CardMarker();

    /// <summary>Every whole-word name outside card references (a card may share a word with a player's name).</summary>
    private static Regex Names(IEnumerable<(string Name, string With)> names) =>
        new($@"(?<![\w]){string.Join("|", names.OrderByDescending(x => x.Name.Length).Select(x => $"(?:{Regex.Escape(x.Name)})"))}(?![\w])");

    internal static string Scrub(string text, IReadOnlyList<(string Name, string With)> names)
    {
        if (names.Count == 0) return text;
        var rx = Names(names);
        var map = names.ToDictionary(x => x.Name, x => x.With);
        return OutsideCards(text, part => rx.Replace(part, m => map[m.Value]));
    }

    private static string OutsideCards(string text, Func<string, string> change)
    {
        var result = new System.Text.StringBuilder();
        var at = 0;
        foreach (Match card in CardMarker().Matches(text))
        {
            result.Append(change(text[at..card.Index])).Append(card.Value);
            at = card.Index + card.Length;
        }
        return result.Append(change(text[at..])).ToString();
    }

    /// <summary>The guard (fail closed): a player's name left outside a card reference, a credential or an e-mail address.</summary>
    internal static string? Leak(string text, IReadOnlyList<(string Name, string With)> names)
    {
        foreach (var (name, _) in names)
        {
            if (name is "me" or "opp" || name.Length < 2) continue;
            var rx = new Regex($@"(?<![\w]){Regex.Escape(name)}(?![\w])");
            var found = false;
            OutsideCards(text, part => { found |= rx.IsMatch(part); return part; });
            if (found) return "a player name";
        }
        if (Jwt().IsMatch(text)) return "a token";
        if (Email().IsMatch(text)) return "an e-mail address";
        return null;
    }

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    // ---- the replay (plan §5.4) -----------------------------------------------------------------------------

    /// <summary>The match's record, built again from its recording by the builder the live source uses.</summary>
    public static ClientMatchRecord Replay(GameStream stream, string clientVersion)
    {
        if (stream.Header.Format != Format || stream.Header.FormatVersion > FormatVersion)
            throw new NotSupportedException($"{stream.Header.Format} v{stream.Header.FormatVersion} isn't an MTGO recording this version reads");
        var c = stream.Header.Context!;
        var zone = TimeZoneInfo.FromSerializedString(c["zone"]!.GetValue<string>());
        var place = c["place"].Deserialize<MtgoEventPlace>(Json)!;
        var deck = c["deck"]?.Deserialize<MtgoDeck>(Json);
        HistoryMatch? history = null;
        AgentMatch? agent = null;
        var lines = new List<LogLine>();
        var hands = new List<AgentHand>();
        var gameDecks = new List<AgentGameDeck>();
        var boards = new List<AgentBoard>();
        foreach (var text in stream.Entries)
        {
            var e = JsonNode.Parse(text)!;
            switch (e["kind"]!.GetValue<string>())
            {
                case "history": history = e["match"].Deserialize<HistoryMatch>(Json); break;
                case "line": lines.Add(new LogLine(new DateTime(e["at"]!.GetValue<long>(), DateTimeKind.Unspecified), e["text"]!.GetValue<string>())); break;
                case "agent": agent = e["match"].Deserialize<AgentMatch>(Json); break;
                case "hand": hands.Add(e["read"].Deserialize<AgentHand>(Json)!); break;
                case "board": boards.Add(e["read"].Deserialize<AgentBoard>(Json)!); break;
                case "game_deck": gameDecks.Add(e["read"].Deserialize<AgentGameDeck>(Json)!); break;
            }
        }
        _ = agent;   // kept for later readers: the live record took what it needed from it through the place and deck
        var log = lines.Count == 0 ? null : MtgoGameLog.Parse(new GameLogFile(c["log_token"]?.GetValue<string>(), lines, Legacy: false), "me");
        return history is not null
            ? MtgoMatchBuilder.FromHistory(history, place, log, deck, zone, clientVersion, hands.Count == 0 ? null : hands, gameDecks.Count == 0 ? null : gameDecks,
                boards.Count == 0 ? null : boards)
            : MtgoMatchBuilder.Incomplete(log!, deck, zone, clientVersion, hands.Count == 0 ? null : hands, boards.Count == 0 ? null : boards);
    }
}
