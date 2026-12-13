using System.Text.RegularExpressions;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>How a history match sits in a ledger event (§7.3.1): its kind, name, external id and round.</summary>
public sealed record MtgoEventPlace(EventKind Kind, string? Name, string? ExternalId, int? Round);

/// <summary>
/// Turns MTGO's three files into match records (architecture §7.2–7.5): the history decides the result, the game log
/// adds the games (play / draw, mulligans, turns, cards seen, why it ended), the deck file the list.
/// </summary>
public static partial class MtgoMatchBuilder
{
    public const string Source = "mtgo";

    [GeneratedRegex(@"play up to \d+ (rounds|matches)|five matches|three matches|on your schedule", RegexOptions.IgnoreCase)]
    private static partial Regex LeagueText();

    /// <summary>
    /// A league's system text ("Play up to 5 rounds…", "…five matches…", "…three matches…", and every one says "…on
    /// your schedule!", e.g. the phantom cube league's "Draft and play matches with your phantom draft deck - on your
    /// schedule!", seen 2026-12-12), not a room's free text.
    /// </summary>
    public static bool IsLeague(HistoryMatch m) => m.Event.TournamentId is null && m.Event.OrganizationLevel == 1 && m.Event.Description is { } d && LeagueText().IsMatch(d);

    /// <summary>A league holds 5 matches, or 3 when its text says so or it's a phantom (cube) league.</summary>
    private static int LeagueSize(HistoryMatch m) => m.Event.Description is { } d
        && (d.Contains("three matches", StringComparison.OrdinalIgnoreCase) || d.Contains("phantom", StringComparison.OrdinalIgnoreCase)) ? 3 : 5;

    /// <summary>A league untouched this long is taken as finished (or dropped): the next match starts a new one.</summary>
    public static readonly TimeSpan LeagueGap = TimeSpan.FromDays(14);

    /// <summary>
    /// Where each match sits (§7.3.1). Tournaments: by their id. League matches have no id: per (format code, text), in
    /// play order, a league is a run of up to 5 (3) matches, keyed by its first match's id so later passes over the same
    /// history agree. Everything else is open play, named by its format, never by the room's text.
    /// A match the agent reported as a league (it's in <paramref name="courses"/>) is one whatever its text says.
    /// <paramref name="courses"/> (match id → the league's <c>CourseId</c>, from the agent) splits runs exactly: a match
    /// of another course starts a new league, whatever the count; so does a match with a course after a run with none
    /// (a league played before the add-on ran), unless MTGO's match number (<paramref name="rounds"/>, from the agent)
    /// says it's that run's next match. That number is the round when known (seen 2026-12-04: a new league's matches 1
    /// and 2 joined a 4-match run from before the add-on, as rounds 5 and 6, and the live record of "6" split it).
    /// </summary>
    public static IReadOnlyDictionary<int, MtgoEventPlace> Places(IEnumerable<HistoryMatch> history, IReadOnlyDictionary<int, int>? courses = null,
        IReadOnlyDictionary<int, int>? rounds = null)
    {
        var places = new Dictionary<int, MtgoEventPlace>();
        var leagues = new Dictionary<(string?, string?), (int FirstId, int Count, int Size, DateTime Last, int? Course)>();
        foreach (var m in history.OrderBy(m => m.StartTime).ThenBy(m => m.Id))
        {
            var e = m.Event;
            if (e.TournamentId is { } tid)
                places[m.Id] = new(EventKind.Tournament, e.Description, tid.ToString(), m.Round > 0 ? m.Round : null);
            else if (e.TournamentId is null && (IsLeague(m) || courses?.ContainsKey(m.Id) == true))
            {
                var key = (e.GameStructureCode, e.Description);
                int? course = courses is not null && courses.TryGetValue(m.Id, out var c) ? c : null;
                int? number = rounds is not null && rounds.TryGetValue(m.Id, out var n) && n > 0 ? n : null;
                var known = leagues.TryGetValue(key, out var run);
                var full = known && (run.Count >= run.Size || m.StartTime - run.Last > LeagueGap);
                var fresh = !known || (course, run.Course) switch
                {
                    (null, _) => full,                                     // no course: by count and time
                    ({ } mine, { } theirs) => mine != theirs,               // both known: the course decides
                    _ => number is { } k ? k != run.Count + 1 : full,       // a course after a run without one
                };
                if (fresh) run = (m.Id, 0, LeagueSize(m), m.StartTime, course);
                run = run with { Count = run.Count + 1, Last = m.StartTime, Course = run.Course ?? course };
                leagues[key] = run;
                places[m.Id] = new(EventKind.League, $"{(e.GameStructureName ?? e.GameStructureCode)?.Trim()} League".Trim(), $"league-{run.FirstId}",
                    number ?? run.Count);
            }
            else
                places[m.Id] = new(EventKind.Play, e.GameStructureName?.Trim(), null, null);
        }
        return places;
    }

    /// <summary>How long after its start a match's log may begin (open play: the room waits for an opponent).</summary>
    public static readonly TimeSpan PairWindow = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Pairs history matches with game logs by time (§7.3): the log's first line comes ~19 s after the history's start
    /// in a queue, minutes later in an open-play room waiting for its opponent (seen 2026-12-04: 3 min). Taken from 1 min
    /// before the start until the next match's start (at most <see cref="PairWindow"/>), preferring a log with the
    /// history's game count, then the closest. Each log pairs once.
    /// <paramref name="tokens"/> (match id → the log's GUID, from the agent) pairs exactly first.
    /// </summary>
    public static IReadOnlyDictionary<int, LogMatch> Pair(IEnumerable<HistoryMatch> history, IEnumerable<LogMatch> logs, IReadOnlyDictionary<int, string>? tokens = null)
    {
        var free = logs.ToList();
        var pairs = new Dictionary<int, LogMatch>();
        var ordered = history.OrderBy(h => h.StartTime).ToList();
        foreach (var h in ordered)
        {
            if (tokens is null || !tokens.TryGetValue(h.Id, out var token)) continue;
            if (free.FirstOrDefault(l => string.Equals(l.Token, token, StringComparison.OrdinalIgnoreCase)) is not { } exact) continue;
            pairs[h.Id] = exact;
            free.Remove(exact);
        }
        for (var i = 0; i < ordered.Count; i++)
        {
            var h = ordered[i];
            if (pairs.ContainsKey(h.Id)) continue;
            var until = h.StartTime + PairWindow;
            if (i + 1 < ordered.Count && ordered[i + 1].StartTime > h.StartTime && ordered[i + 1].StartTime < until) until = ordered[i + 1].StartTime;
            var best = free
                .Where(l => l.FirstLine >= h.StartTime.AddMinutes(-1) && l.FirstLine <= until)
                .OrderBy(l => l.Games.Count == h.GameCount ? 0 : 1)
                .ThenBy(l => Math.Abs((l.FirstLine - h.StartTime.AddSeconds(19)).TotalSeconds))
                .FirstOrDefault();
            if (best is null) continue;
            pairs[h.Id] = best;
            free.Remove(best);
        }
        return pairs;
    }

    /// <summary>A game log quiet this long has stopped: its match is over even without a "wins the match" line.</summary>
    public static readonly TimeSpan QuietAfter = TimeSpan.FromMinutes(10);
    /// <summary>A history entry still empty (0-0, no game) this long after its start is sent as it is.</summary>
    public static readonly TimeSpan EmptyAfter = TimeSpan.FromHours(3);
    /// <summary>A played match with no game log found is sent this long after its start.</summary>
    public static readonly TimeSpan NoLogAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Is the match over? MTGO writes a match to its history when it <b>starts</b> (0-0, no game: seen 2026-12-04) and
    /// rewrites it as games end, so an entry alone doesn't say a match is done. Done, at once, when any of these holds
    /// (measured on 921 real matches, 2026-12-04):
    /// <list type="bullet">
    /// <item>its log says "wins the match" (tournaments 134 / 136, leagues 640 / 718; open play never writes it);</item>
    /// <item>the history's score is decided: a player has 2 game wins (best of 3 ends there; covers most of the rest);</item>
    /// <item>the MTGO add-on saw the match complete (<paramref name="agentEnded"/>), once the history has its result.</item>
    /// </list>
    /// Otherwise (a concede or drop after one game, MTGO closed, the add-on off: ~2%) the log must be quiet for
    /// <see cref="QuietAfter"/>. An empty entry waits for that and <see cref="EmptyAfter"/>; a played match without a
    /// log waits <see cref="NoLogAfter"/>.
    /// </summary>
    public static bool IsClosed(HistoryMatch h, LogMatch? log, DateTime? logWriteUtc, DateTimeOffset startUtc, DateTimeOffset now, bool agentEnded = false)
    {
        var quiet = logWriteUtc is { } w && now.UtcDateTime - w >= QuietAfter;
        if (h.GameWins == 0 && h.GameLosses == 0 && h.GameCount == 0)
            return now - startUtc >= EmptyAfter && (log is null || quiet);
        if (log is null) return now - startUtc >= NoLogAfter;
        var decided = Math.Max(h.GameWins, h.GameLosses) >= 2;
        return log.MatchLine is not null || decided || agentEnded || quiet;
    }

    /// <summary>What a sent match looked like: when it changes (MTGO rewrote the result, its log turned up), it's sent again.</summary>
    public static string Shape(HistoryMatch h, LogMatch? log) =>
        $"{h.GameWins}-{h.GameLosses}-{h.GameCount}|{log?.Token}|{log?.Games.Count}|{log?.MatchLine is not null}";

    /// <summary>MTGO's local clock (§12.7) to UTC; a time a DST change skipped or repeated takes the zone's standard offset.</summary>
    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(unspecified) || zone.IsAmbiguousTime(unspecified) ? zone.BaseUtcOffset : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset).ToUniversalTime();
    }

    /// <summary>
    /// A match the history closed (its result is MTGO's), with the log and deck when they were found.
    /// <paramref name="hands"/>, <paramref name="boards"/>: what the MTGO add-on read during the match, for the games' logs (E6).
    /// </summary>
    public static ClientMatchRecord FromHistory(HistoryMatch h, MtgoEventPlace place, LogMatch? log, MtgoDeck? deck, TimeZoneInfo zone, string clientVersion,
                                                IReadOnlyList<AgentHand>? hands = null, IReadOnlyList<AgentGameDeck>? gameDecks = null,
                                                IReadOnlyList<AgentBoard>? boards = null)
    {
        var games = Fill(Games(log, hands, boards, Sideboarding(log, deck, gameDecks)), h.GameWins, h.GameLosses);
        MatchOutcome? outcome = h.GameWins > h.GameLosses ? MatchOutcome.Win : h.GameWins < h.GameLosses ? MatchOutcome.Loss
            : h.GameCount > 0 || games.Count > 0 ? MatchOutcome.Draw : null;

        SpecialResult? special = null;
        // A match clock ran out: that player lost the match, whatever the games say (MTGO's history keeps them, 1-1
        // included: the game in progress already counts as a loss for whoever ran out)
        if (log?.ClockRanOut is { } mine)
        {
            (special, outcome) = mine ? (SpecialResult.SelfTimedOut, MatchOutcome.Loss) : (SpecialResult.OpponentTimedOut, MatchOutcome.Win);
        }
        else if (games.Count == 0 && h.GameCount == 0)
            special = outcome switch
            {
                MatchOutcome.Win => log is null && place.Kind == EventKind.Tournament ? SpecialResult.Bye : SpecialResult.NoShow,
                MatchOutcome.Loss => SpecialResult.ConcededBeforeGame1,
                _ => null,
            };
        else if (log is not null && outcome == MatchOutcome.Win && log.OpponentLeft && games.LastOrDefault() is { } last
                 && (last.Result == GameResult.Unknown || last.EndReason is GameEndReason.Timeout or GameEndReason.Disconnect))
            special = SpecialResult.OpponentLeft;
        else if (log is not null && outcome == MatchOutcome.Loss && log.ILostConnection)
            special = SpecialResult.SelfDisconnect;

        var wins = games.Count(g => g.Result == GameResult.Win);
        var losses = games.Count(g => g.Result == GameResult.Loss);
        return Record(
            log is null ? "mtgo-history" : "mtgo-gamelog", clientVersion, h.Id.ToString(), log?.Token, place, h.Event.GameStructureCode,
            ToUtc(h.StartTime, zone), log is null ? null : ToUtc(log.LastLine, zone), deck, games, special, outcome,
            hasEvent: true, certain: log is null || (wins == h.GameWins && losses == h.GameLosses));
    }

    /// <summary>Matches started longer ago than this are never sent live (a first run reading old files).</summary>
    public static readonly TimeSpan LiveWindow = TimeSpan.FromHours(6);

    /// <summary>
    /// A match still being played (masterplan E6, like Arena's): its finished games so far, no outcome, so the webapp
    /// shows it as an unfinished match from its start. The last record (<see cref="FromHistory"/>) finishes it.
    /// </summary>
    public static ClientMatchRecord Live(HistoryMatch h, MtgoEventPlace place, LogMatch? log, MtgoDeck? deck, TimeZoneInfo zone, string clientVersion,
                                         IReadOnlyList<AgentHand>? hands = null, IReadOnlyList<AgentGameDeck>? gameDecks = null,
                                         IReadOnlyList<AgentBoard>? boards = null)
    {
        var r = FromHistory(h, place, log, deck, zone, clientVersion, hands, gameDecks, boards);
        return r with
        {
            Games = [.. r.Games.Where(g => g.Result != GameResult.Unknown)],
            EndedAt = null, Special = null, Outcome = null, InProgress = true,
        };
    }

    /// <summary>
    /// A log the history never closed (§7.5 point 4: MTGO stayed away for 24 h): the games it saw, no outcome, keyed by
    /// the match GUID; the Inbox asks the rest, "self disconnect" suggested.
    /// </summary>
    public static ClientMatchRecord Incomplete(LogMatch log, MtgoDeck? deck, TimeZoneInfo zone, string clientVersion, IReadOnlyList<AgentHand>? hands = null,
                                                IReadOnlyList<AgentBoard>? boards = null) =>
        Record("mtgo-gamelog", clientVersion, log.Token!, log.Token, new MtgoEventPlace(EventKind.Unknown, null, null, null), null,
            ToUtc(log.FirstLine, zone), ToUtc(log.LastLine, zone), deck, Games(log, hands, boards, null),
            log.MatchLine is null ? SpecialResult.SelfDisconnect : null,
            log.MatchLine is var (w, l) ? (w > l ? MatchOutcome.Win : w < l ? MatchOutcome.Loss : MatchOutcome.Draw) : null,
            hasEvent: false, certain: false);

    /// <summary>
    /// A log that stops early (MTGO closed, a game it never finished writing: 39 of 914 real matches) leaves games
    /// unknown or missing. The history's tally fills them when only one answer fits: the games left are all wins or all
    /// losses, or a single game is left. Anything else stays as the log saw it.
    /// </summary>
    internal static List<GameRecord> Fill(List<GameRecord> games, int historyWins, int historyLosses)
    {
        int dw = historyWins - games.Count(g => g.Result == GameResult.Win);
        int dl = historyLosses - games.Count(g => g.Result == GameResult.Loss);
        var unknown = games.Count(g => g.Result == GameResult.Unknown);
        if (games.Count == 0 || dw < 0 || dl < 0 || dw + dl == 0 || dw + dl < unknown) return games;
        if (dw > 0 && dl > 0 && dw + dl > 1) return games;
        var result = dw > 0 ? GameResult.Win : GameResult.Loss;
        var filled = games.Select(g => g.Result == GameResult.Unknown ? g with { Result = result } : g).ToList();
        for (var n = dw + dl - unknown; n > 0; n--)
            filled.Add(new GameRecord(filled.Count + 1, result, null, null, null, null, [], null));
        return filled;
    }

    /// <summary>A game-deck read counts for the log's game that started nearest to it, within this.</summary>
    public static readonly TimeSpan GameDeckSlack = TimeSpan.FromMinutes(3);

    /// <summary>
    /// What I sided in and out for games 2+ (qty: + in, − out), from the add-on's game-deck reads: each read is the
    /// game that started nearest to it, compared with game 1's read (else the match's deck). From add-on 0.1.10 a game
    /// 2+ read is the deck I submitted while sideboarding (the sideboarding hook); a game with no read gets nothing.
    /// Nothing at all when no game's deck differs (an older add-on's reads never did), so a match never claims "no changes".
    /// </summary>
    internal static Dictionary<int, List<CardRef>> Sideboarding(LogMatch? log, MtgoDeck? deck, IReadOnlyList<AgentGameDeck>? reads)
    {
        var changes = new Dictionary<int, List<CardRef>>();
        if (log is null || reads is not { Count: > 0 }) return changes;
        var byGame = new Dictionary<int, Dictionary<int, int>>();
        foreach (var r in reads.OrderBy(r => r.At))
        {
            var game = log.Games.MinBy(g => Math.Abs((g.Start - r.At).Ticks));
            if (game is null || (game.Start - r.At).Duration() > GameDeckSlack) continue;
            byGame[game.Number] = r.Main.GroupBy(c => c.CatId).ToDictionary(g => g.Key, g => g.Sum(c => c.Qty));
        }
        var baseline = byGame.GetValueOrDefault(1) ?? deck?.Main.ToDictionary();
        if (baseline is null) return changes;
        foreach (var (number, main) in byGame.Where(kv => kv.Key >= 2))
            changes[number] = [.. baseline.Keys.Union(main.Keys).Order()
                .Select(id => (id, delta: main.GetValueOrDefault(id) - baseline.GetValueOrDefault(id)))
                .Where(x => x.delta != 0)
                .Select(x => new CardRef(null, x.delta, null, x.id, null))];
        return changes.Values.Any(c => c.Count > 0) ? changes : [];
    }

    private static List<GameRecord> Games(LogMatch? log, IReadOnlyList<AgentHand>? hands, IReadOnlyList<AgentBoard>? boards, Dictionary<int, List<CardRef>>? sideboarding) => log is null ? [] :
    [
        .. log.Games.Select(g => new GameRecord(
            g.Number, g.Result, g.EndReason, g.OnPlay, g.Mulligans, g.Turns == 0 ? null : g.Turns,
            [.. g.OppCards.Select(c => new CardRef(Clean(c.Name), 1, null, c.CatId / 2, null))], sideboarding?.GetValueOrDefault(g.Number),
            g.Lines is { Count: > 0 } lines && log.Me is { } me ? MtgoGameLogBuilder.Build(lines, me, log.Opponent, hands, boards) : null).WithFacts()),
    ];

    /// <summary>Log names are the card's (front) name; empty ones are left to the enricher's id lookup.</summary>
    private static string? Clean(string name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private static ClientMatchRecord Record(
        string detail, string clientVersion, string matchId, string? token, MtgoEventPlace place, string? formatHint,
        DateTimeOffset started, DateTimeOffset? ended, MtgoDeck? deck, List<GameRecord> games,
        SpecialResult? special, MatchOutcome? outcome, bool hasEvent, bool certain)
    {
        DeckList? myDeck = null;
        if (deck is not null)
        {
            var main = deck.Main.Select(kv => new CardRef(null, kv.Value, null, kv.Key, null)).ToList();
            var side = deck.Side.Select(kv => new CardRef(null, kv.Value, null, kv.Key, null)).ToList();
            myDeck = new DeckList(deck.Name, main, side, [], DeckFingerprint.Compute(main));
        }
        return new ClientMatchRecord(
            ClientMatchRecord.CurrentSchema, Source, detail, clientVersion,
            matchId, token, place.ExternalId, place.Kind, place.Name, formatHint, place.Round,
            started, ended, myDeck, games, new OpponentInfo(null, []), null, special, outcome,
            new Completeness(hasEvent, myDeck is not null, games.Count > 0 && games.All(g => g.OnPlay is not null),
                             games.Any(g => g.OppCardsSeen.Count > 0), certain));
    }
}
