using System.Text.Json.Serialization;

namespace Companion.Contracts;

/// <summary>
/// One match, as every source reports it (architecture §4). This is the only thing that leaves the machine,
/// and the payload the server stores in <c>client_match_inbox.payload</c>. Serialized as snake_case JSON.
/// </summary>
/// <param name="InProgress">A live match (masterplan E6): sent at its start and after each game, with the finished
/// games so far; the server places it at once as an unfinished match. The last record of a match has it false.</param>
public sealed record ClientMatchRecord(
    int Schema,
    string Source,                    // "arena" | "mtgo": the dedupe family
    string SourceDetail,              // "arena-log" | "mtgo-sdk" | "mtgo-gamelog" | "mtgo-history"
    string ClientVersion,
    string ExternalMatchId,           // Arena matchId | MTGO numeric match id
    string? ExternalMatchToken,       // MTGO match GUID, when known
    string? ExternalEventId,          // Arena course / event id | MTGO tournament id
    EventKind EventKind,
    string? EventName,
    string? FormatHint,
    int? Round,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    DeckList? MyDeck,
    IReadOnlyList<GameRecord> Games,
    OpponentInfo Opponent,
    PodInfo? Pod,
    SpecialResult? Special,
    MatchOutcome? Outcome,
    Completeness Completeness,
    bool InProgress = false)
{
    public const int CurrentSchema = 1;

    /// <summary>
    /// How the sources read a game into a record. Raise it with every change worth applying to games already played
    /// (a reader fix, a new fact, a richer game log): the companion then reads its stored recordings again and the
    /// server applies the new records (<c>apply_rederived_match</c>, ledger docs/game-recording-plan.md §7), keeping
    /// whatever the user changed by hand.
    /// </summary>
    public const int ReaderVersion = 4;   // 2 (2026-12-10): resolve events (cast / resolution split, none across turns), tokens and combat life on their causes, foils named; 3 (2026-12-11): Arena abilities as stack objects with their resolve; 4 (2026-12-12): Arena prepared spells name their creature
}

/// <param name="Log">What happened in the game, play by play (masterplan E6), when the source can tell; dropped
/// before upload when the record would be too large.</param>
/// <param name="Facts">The game's compact stats (<see cref="GameFactsDeriver"/>): kept when the log is dropped.</param>
public sealed record GameRecord(
    int Number,
    GameResult Result,
    GameEndReason? EndReason,
    bool? OnPlay,
    int? Mulligans,
    int? Turns,
    IReadOnlyList<CardRef> OppCardsSeen,
    IReadOnlyList<CardRef>? MyDeckChanges,
    GameLog? Log = null,
    GameFacts? Facts = null);

/// <summary>
/// One game, play by play (masterplan E6): what each player did, turn by turn, and (v2, the replay viewer) the board
/// after each action. Players are <c>me</c> / <c>opp</c>, never names; only what the player could see (the opponent's
/// hidden cards stay unknown). Cards are listed once in <see cref="Cards"/> and named by their index there.
/// </summary>
/// <param name="OpeningHand">The hand kept (indexes into <see cref="Cards"/>), when known.</param>
/// <param name="Objects">v2: every object that was on the board (ledger docs/game-replay-viewer-proposal.md §2).</param>
/// <param name="Turns">v2: the exact board at each turn's start; empty when no board was recorded (MTGO without the
/// add-on): the events are then a timeline only. The board after an event = its turn's start + the
/// <see cref="GameEvent.Change"/> of that turn's events up to and including it.</param>
public sealed record GameLog(
    int Version,
    IReadOnlyList<CardRef> Cards,
    IReadOnlyList<int>? OpeningHand,
    IReadOnlyList<GameEvent> Events,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LogObject>? Objects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TurnStart>? Turns = null)
{
    public const int CurrentVersion = 2;
}

/// <summary>
/// One thing that happened. <see cref="K"/> is the kind: <c>turn</c> (a turn began; <see cref="P"/> is the active
/// player), <c>draw</c>, <c>land</c>, <c>cast</c>, <c>resolve</c>, <c>countered</c>, <c>attack</c>, <c>block</c>
/// (<see cref="Tc"/>: the attacker blocked), <c>damage</c> (<see cref="C"/>: the source; <see cref="Tp"/> / <see cref="Tc"/>:
/// the player / card hit; <see cref="N"/>: how much), <c>life</c> (<see cref="N"/>: the change), <c>dies</c>, <c>sacrifice</c>,
/// <c>discard</c>, <c>exile</c>, <c>token</c>, <c>mill</c>, <c>return</c> / <c>put</c> / <c>move</c> (<see cref="To"/>: the zone),
/// <c>ability</c> (a triggered or activated ability; <see cref="C"/>: its source).
/// What each source can tell differs: MTGO's game log has no life, damage or deaths, names a token only by its
/// source (<c>token</c>: <see cref="C"/> = the card that made it, <see cref="N"/> = how many), and names my draws only
/// when the MTGO add-on read my hand.
/// </summary>
/// <param name="T">The turn (0: before the first).</param>
/// <param name="P">Whose: <c>me</c> / <c>opp</c> (null: neither, e.g. damage).</param>
/// <param name="C">The card (index into <see cref="GameLog.Cards"/>; null: hidden, e.g. the opponent's draw).</param>
/// <param name="O">v2: the object it's about (<see cref="LogObject.Id"/>; damage: the source), when it's on the board.</param>
/// <param name="ToObj">v2: the object it targets or hits (block: the attacker; damage: the creature hit).</param>
/// <param name="Change">v2: what it did to the board, in order.</param>
/// <param name="ToObjs">v2, <c>cast</c> / <c>ability</c> with two or more targeted objects: all of them, in order
/// (<paramref name="ToObj"/> is the first).</param>
/// <param name="Seen">v2, <c>look</c> only: the cards of my library I looked at (card indices; scry, surveil, "look at
/// the top N"), in the order shown.</param>
/// <param name="Top">v2, <c>look</c>: those I put back on top, when the log says (scry).</param>
/// <param name="Bottom">v2, <c>look</c>: those I put on the bottom, when the log says (scry).</param>
/// <param name="Gy">v2, <c>look</c>: those that went to my graveyard from the look (surveil, mill-like picks).</param>
/// <param name="Ab">v2, Arena <c>ability</c> only: the ability's own object on the stack (<see cref="LogObject.Ability"/>);
/// <paramref name="O"/> stays its source. Its <c>resolve</c> / <c>countered</c> event has that object as <paramref name="O"/>.</param>
/// <remarks>Unset fields are left out of the JSON (a game has hundreds of events).</remarks>
public sealed record GameEvent(
    int T,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? P,
    string K,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? C = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? N = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Tp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Tc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? To = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? O = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ToObj = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<BoardDelta>? Change = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? Seen = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? ToObjs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? Top = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? Bottom = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? Gy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Ab = null);

/// <summary>One object of a game log v2: its id (the log's own, 1, 2…), its card when it first appeared (null: face
/// down or hidden) and whose it is. <see cref="Ability"/> (Arena): an activated or triggered ability on the stack, its
/// card its source's, its owner its controller. <see cref="PreparedFor"/> (Arena): a prepared spell (a prepare
/// card's spell half, in exile), the creature it was prepared for, as Arena states it.</summary>
public sealed record LogObject(
    int Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? C,
    string Owner,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Ability = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreparedFor = null);

/// <summary>The board at a turn's start (its first event, normally <c>turn</c>). <see cref="Active"/>: whose turn.</summary>
public sealed record TurnStart(
    int T,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Active,
    Board Start);

/// <summary>
/// A whole board. Lists hold object ids in the order the objects entered that zone (oldest first; the stack's last is
/// its top). My hand is named; the opponent's is a count.
/// </summary>
public sealed record Board(BoardLife Life, IReadOnlyList<int> Stack, BoardSide Me, BoardSide Opp);

public sealed record BoardLife(int Me, int Opp);

/// <param name="Hand">Mine only (the opponent's: null).</param>
/// <param name="HandN">The opponent's only (mine: null).</param>
public sealed record BoardSide(
    IReadOnlyList<Perm> Battlefield,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? Hand,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HandN,
    int LibraryN,
    IReadOnlyList<int> Graveyard,
    IReadOnlyList<int> Exile);

/// <summary>A permanent: tapped, counters (kind → how many), power / toughness, the object it's attached to.</summary>
public sealed record Perm(
    int O,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Tapped = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, int>? Counters = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? Pt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AttachedTo = null);

/// <summary>
/// One change to the board. Either an object's (<see cref="O"/> set) or a player's (<see cref="Life"/>,
/// <see cref="HandN"/> or <see cref="LibraryN"/>: the new value).
/// <list type="bullet">
/// <item><see cref="To"/>: it's now in that zone, on side <see cref="P"/> (battlefield and stack: its controller;
/// otherwise its owner). The board's zones are battlefield, hand (mine), graveyard, exile and stack; any other
/// (library, the opponent's hand, command…) means it left the board. <see cref="From"/>: where it was (null: unknown).
/// An object coming onto the board carries its whole state.</item>
/// <item><see cref="P"/> without <see cref="To"/>: a permanent changed control (it moves to that side).</item>
/// <item><see cref="C"/>: its card is now this one (turned face up, transformed).</item>
/// <item><see cref="Tapped"/>: true / false. <see cref="Counters"/>: all its counters after the change (empty: none).
/// <see cref="Pt"/>: [power, toughness]. <see cref="AttachedTo"/>: the object it's attached to (0: no longer attached).</item>
/// </list>
/// </summary>
public sealed record BoardDelta(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? O = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? P = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? From = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? To = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? C = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Tapped = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, int>? Counters = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? Pt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AttachedTo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlayerValue? Life = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlayerValue? HandN = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlayerValue? LibraryN = null);

/// <summary>A player's new value (<c>me</c> / <c>opp</c>).</summary>
public sealed record PlayerValue(string P, int N);

/// <param name="TypeLine">Scryfall's type line (multi-faced: both faces, "A // B"), added by the enricher; the ledger
/// groups lists by it.</param>
/// <param name="Cmc">Scryfall's mana value, added by the enricher.</param>
/// <param name="Layout">Scryfall's layout (e.g. "adventure", "modal_dfc"), added by the enricher.</param>
/// <param name="ColorIdentity">Scryfall's colour identity as WUBRG letters ("" = colourless), added by the enricher.</param>
public sealed record CardRef(
    string? Name, int Qty, int? ArenaId, int? MtgoId, string? OracleId,
    string? TypeLine = null, double? Cmc = null, string? Layout = null, string? ColorIdentity = null);

/// <param name="Name">The deck's name in the client (Arena: as the player named it), when the log carries it.</param>
/// <param name="Colors">The deck's colours as WUBRG letters, from its non-land main-deck cards (null: unknown).</param>
public sealed record DeckList(
    string? Name,
    IReadOnlyList<CardRef> Main,
    IReadOnlyList<CardRef> Side,
    IReadOnlyList<CardRef> Commander,
    string Fingerprint,
    string? Colors = null);

public sealed record OpponentInfo(string? ColorsSeen, IReadOnlyList<CardRef> Commander);

public sealed record PodInfo(int PodSize, int? Placement, IReadOnlyList<int>? SeatOrder);

public sealed record Completeness(bool HasEvent, bool HasDeck, bool HasPlayDraw, bool HasOppCards, bool ResultsCertain);

[JsonConverter(typeof(JsonStringEnumConverter<EventKind>))]
public enum EventKind { Unknown, Ladder, Play, League, Tournament, Draft, Sealed }

[JsonConverter(typeof(JsonStringEnumConverter<GameResult>))]
public enum GameResult { Unknown, Win, Loss, Draw }

[JsonConverter(typeof(JsonStringEnumConverter<GameEndReason>))]
public enum GameEndReason { Unknown, Game, Concede, Timeout, Disconnect, Left, Draw }

[JsonConverter(typeof(JsonStringEnumConverter<SpecialResult>))]
/// <summary>
/// A match that ended without being played out (ledger plan §9.6). The server maps it: Bye → bye, NoShow →
/// opponent_no_show, ConcededBeforeGame1 → opponent_conceded / self_conceded by <see cref="MatchOutcome"/>,
/// OpponentLeft → opponent_left, SelfDisconnect → self_disconnect, IntentionalDraw → intentional_draw,
/// OpponentTimedOut → opponent_timed_out, SelfTimedOut → self_timed_out (a match clock ran out: a real match win / loss,
/// the game in progress a loss for whoever ran out; server migration companion-21).
/// </summary>
public enum SpecialResult { Bye, NoShow, ConcededBeforeGame1, OpponentLeft, SelfDisconnect, IntentionalDraw, OpponentTimedOut, SelfTimedOut }

[JsonConverter(typeof(JsonStringEnumConverter<MatchOutcome>))]
public enum MatchOutcome { Win, Loss, Draw }
