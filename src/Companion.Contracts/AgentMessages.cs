using System.Text.Json;
using System.Text.Json.Serialization;

namespace Companion.Contracts;

/// <summary>
/// One line the MTGO agent writes to its standard output, read by the App (architecture §7.1). It never leaves this
/// machine: the screen name rides on it, and the App keeps it local.
/// </summary>
/// <param name="Kind"><see cref="AgentMessage.Hello"/>, <see cref="AgentMessage.Status"/>, <see cref="AgentMessage.MatchKind"/> or <see cref="AgentMessage.Log"/>.</param>
/// <param name="ScreenName">Hello: the signed-in MTGO user.</param>
/// <param name="State">Status: <c>waiting</c>, <c>watching</c>, <c>paused</c> (MTGO not responding) or <c>stopped</c>.</param>
public sealed record AgentMessage(
    string Kind,
    string? AgentVersion = null,
    string? MtgoVersion = null,
    string? ScreenName = null,
    string? State = null,
    string? Detail = null,
    AgentMatch? Match = null,
    AgentHand? Hand = null,
    AgentGameDeck? GameDeck = null,
    AgentBoard? Board = null,
    AgentClock? Clock = null)
{
    public const string Hello = "hello", Status = "status", MatchKind = "match", HandKind = "hand", GameDeckKind = "game_deck", Log = "log",
        BoardKind = "board", ClockKind = "clock";

    public string ToLine() => JsonSerializer.Serialize(this, AgentJson.Default.AgentMessage);

    /// <summary>A line read back, or null when it isn't a message (anything else the agent's libraries print).</summary>
    public static AgentMessage? Parse(string line)
    {
        if (!line.StartsWith('{')) return null;
        try { return JsonSerializer.Deserialize(line, AgentJson.Default.AgentMessage); }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// What the agent sees of a match I'm playing, by MTGO's ids (§12.7: <c>Match.Id</c> = the history's id, <c>Token</c> =
/// the game log's GUID). The file source uses it to pair exactly, group leagues by their real id and fill the deck.
/// </summary>
/// <param name="EventType"><c>League</c>, <c>Tournament</c> or <c>Match</c> (open play).</param>
/// <param name="EventId">The league's <c>CourseId</c> or the tournament's id.</param>
/// <param name="Round">The league's match number, or the tournament's round.</param>
/// <param name="Ended">MTGO says the match is complete (<c>Match.IsComplete</c>): the file source sends it without waiting.</param>
public sealed record AgentMatch(
    int MatchId,
    string? Token,
    string EventType,
    int? EventId,
    string? EventName,
    string? FormatCode,
    int? Round,
    AgentDeck? Deck,
    bool Ended = false);

/// <summary>My deck as MTGO registered it. Card ids are MTGO catalog ids (= Scryfall <c>mtgo_id</c>).</summary>
public sealed record AgentDeck(string? Name, IReadOnlyList<AgentCard> Main, IReadOnlyList<AgentCard> Side);

public sealed record AgentCard(int CatId, int Qty);

/// <summary>
/// My hand as the agent read it during a game (masterplan E6): the game log never names the cards I draw, so these
/// snapshots give the game's log its opening hand and name its draws. Sent when the hand changes.
/// </summary>
/// <param name="GameId">MTGO's game id (a match's games differ by it).</param>
/// <param name="Turn">MTGO's turn number when read (0: before the first turn).</param>
/// <param name="At">When read, on this machine's clock: the same local clock as the game log's lines (§12.7).</param>
/// <param name="Cards">The hand's cards by MTGO catalog id (= Scryfall <c>mtgo_id</c>); 0 for a card it couldn't read.</param>
public sealed record AgentHand(int MatchId, string? Token, int GameId, int Turn, DateTime At, IReadOnlyList<int> Cards);

/// <summary>
/// One state of one of my games, as MTGO applied it (game log v2, ledger docs/game-replay-viewer-proposal.md §4): the
/// add-on sends one per server state message that changed something, read through the SDK's gameplay hook. Replaced
/// the 1 s hand poll (<see cref="AgentHand"/>, still read from older recordings). The whole board when
/// <see cref="Full"/> (a game's first message and each new turn); otherwise only the cards that changed or came, and
/// the ids of those that left.
/// </summary>
/// <param name="GameId">MTGO's game id.</param>
/// <param name="Seq">The message's number in its game (1, 2…): a gap means one was lost.</param>
/// <param name="At">The state's receive time, on this machine's clock (the game log's lines use the same clock).</param>
/// <param name="Turn">MTGO's turn number.</param>
/// <param name="Cards">The visible cards (mine in hand included; never the opponent's hand or a library).</param>
/// <param name="Gone">Cards that left the visible set (a new id when they change zone: see <see cref="Moved"/>).</param>
/// <param name="Moved">[old id, new id] pairs: a card that changed zone and id, as the SDK paired them.</param>
/// <param name="Seen">Cards of my library shown to me since the last message (scry, surveil, "look at the top N"),
/// named: a look (game log v2 <c>look</c> event). Not part of the board.</param>
/// <param name="Recv">When MTGO received the state (the SDK's client timestamp: the game log lines' clock, possibly
/// another time zone). <paramref name="At"/> is when the add-on read it, which can be seconds later.</param>
public sealed record AgentBoard(
    int MatchId, string? Token, int GameId, int Seq, DateTime At, int Turn, bool Full,
    IReadOnlyList<AgentThing> Cards, IReadOnlyList<AgentSeat> Players,
    IReadOnlyList<int>? Gone = null, IReadOnlyList<int[]>? Moved = null, IReadOnlyList<AgentThing>? Seen = null,
    DateTime? Recv = null);

/// <summary>
/// A card as the add-on read it. <see cref="Zone"/>: MTGO's zone name (Battlefield, Hand, Graveyard, Exile, Stack…).
/// <see cref="Owner"/> / <see cref="Ctl"/>: player indexes (<see cref="AgentSeat.Idx"/>). <see cref="Cat"/>: the
/// catalog id (= Scryfall <c>mtgo_id</c>; 0: none, e.g. face down). <see cref="Name"/>: sent the first time a card is
/// seen. <see cref="Counters"/>: MTGO's counter names (PlusOnePlusOne, Loyalty…). <see cref="Att"/>: the card it's
/// attached to. <see cref="Src"/>: the id it had before its last zone change.
/// </summary>
public sealed record AgentThing(
    int Id, int Cat, string Zone, int Owner, int Ctl, string? Name = null, bool? Tapped = null,
    IReadOnlyDictionary<string, int>? Counters = null, int[]? Pt = null, int? Att = null, int? Src = null);

/// <summary>
/// A timed tournament's round clock as MTGO shows it (ledger docs/mtgo-round-clock-plan.md), sent when it changes.
/// </summary>
/// <param name="State">MTGO's <c>TournamentState</c> name (RoundInProgress, BetweenRounds, Finished…).</param>
/// <param name="EndsAt">UTC. During a round: the latest the next round starts; between rounds: the next round's start.</param>
/// <param name="At">When read (UTC): a report older than the server's is ignored.</param>
/// <param name="RoundStartedAt">UTC, during a round: when it started (MTGO's round timer counts from it).</param>
/// <param name="MatchesRemaining">During a round: the matches still being played, mine included (MTGO's "matches remaining").</param>
public sealed record AgentClock(int EventId, string? EventName, int? Round, int? TotalRounds, bool Playoffs, string? State, DateTime? EndsAt, DateTime At,
    DateTime? RoundStartedAt = null, int? MatchesRemaining = null)
{
    /// <summary>
    /// The ledger's state for MTGO's: <c>round</c>, <c>between</c> (waiting for round 1 counts), <c>finished</c>; null
    /// for the states with no round clock (drafting, deckbuilding…), which aren't sent on.
    /// </summary>
    public string? LedgerState => State switch
    {
        "RoundInProgress" => "round",
        "BetweenRounds" or "WaitingForFirstRoundToStart" => "between",
        "Finished" => "finished",
        _ => null,
    };
}

/// <summary>A player: <see cref="Me"/> (never the name), life and hidden-zone counts.</summary>
public sealed record AgentSeat(int Idx, bool Me, int Life, int Hand, int Library);

/// <summary>
/// My main deck for one game of a match (sideboarding, 2026-12-04): read from MTGO's match (its deck for sideboarding)
/// when the game starts. The file source turns games 2+ into what I sided in and out. Unproven until a live Bo3.
/// </summary>
/// <param name="Main">The main deck's cards by MTGO catalog id.</param>
public sealed record AgentGameDeck(int MatchId, string? Token, int GameId, DateTime At, IReadOnlyList<AgentCard> Main);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentMessage))]
[JsonSerializable(typeof(Dictionary<int, AgentMatch>))]
[JsonSerializable(typeof(Dictionary<string, List<AgentHand>>))]
[JsonSerializable(typeof(Dictionary<int, List<AgentGameDeck>>))]
[JsonSerializable(typeof(Dictionary<string, List<AgentBoard>>))]
public sealed partial class AgentJson : JsonSerializerContext;
