using System.Text.RegularExpressions;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>
/// One MTGO game, play by play (masterplan E6), from its game-log lines: the same <see cref="GameLog"/> Arena's games
/// give, as far as MTGO's text tells it. The log names what players cast, play, attack and block with, the abilities
/// they use and the cards they discard, mill, exile, counter or return; it has no life totals, damage or deaths, and
/// never names a card drawn. When the MTGO add-on ran, its board messages (<see cref="AgentBoard"/>, game log v2,
/// ledger docs/game-replay-viewer-proposal.md §4) give the board: each one is paired with the line it follows (by the
/// card that moved, else by time) and handed to <see cref="BoardRecorder"/>; they also name my opening hand and my
/// draws (older recordings: the add-on's hand reads, <see cref="AgentHand"/>).
/// </summary>
public static partial class MtgoGameLogBuilder
{
    /// <summary>A runaway game keeps its first events only (the record still has to fit the upload).</summary>
    public const int MaxEvents = 4000;

    /// <summary>A hand read this far around the game's lines belongs to it (the agent reads every second or so).</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    /// <summary>A board message and the line it goes with are at most this far apart (both are MTGO's receive times).</summary>
    private static readonly TimeSpan Near = TimeSpan.FromSeconds(3);

    /// <summary>A card reference: its name, its log id (2 × the catalog id) and its object id (the add-on's card id).</summary>
    [GeneratedRegex(@"@\[(?<name>.*?)@:(?<id>\d+),(?<obj>\d+):@\]")] private static partial Regex CardRef();
    [GeneratedRegex(@"^Turn (?<n>\d+): (?<x>.+?)(?: - Extra Turn)?$")] private static partial Regex Turn();
    [GeneratedRegex(@"^draws (?<n>\w+) cards")] private static partial Regex DrawsMany();
    [GeneratedRegex(@"^\u0001 creates (?<n>\w+) ")] private static partial Regex Creates();
    [GeneratedRegex(@"begins the game with (?<n>\w+) cards? in hand")] private static partial Regex Keeps();

    private const char C = '\u0001';   // a card reference, in a line's template

    private static readonly Dictionary<string, int> Numbers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = 1, ["an"] = 1, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6,
        ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10,
    };

    private static int? Count(string word) =>
        Numbers.TryGetValue(word, out var n) ? n : int.TryParse(word, out var d) && d is > 0 and < 100 ? d : null;

    private sealed class State(string me, string? opponent)
    {
        public readonly List<GameEvent> Events = [];
        public readonly List<DateTime> Times = [];
        public readonly List<CardRef> Cards = [];
        public readonly Dictionary<int, int> Index = [];      // mtgo id → index in Cards
        public readonly Dictionary<string, int> ByName = [];
        public readonly List<int?> Objs = [];                     // each event's card, as the object id MTGO gives it
        public readonly HashSet<int> Life = [];                   // events whose line speaks of life ("you gain 1 life")
        public string Text = "";                                  // the line being read
        public readonly Dictionary<int, List<int>> Targets = [];   // event index → the object ids it targets (block: the attacker)  // a card with no catalog id (a token) → index in Cards
        public readonly Dictionary<int, string> Owner = [];   // card index → me / opp, as first seen
        public int Turn;
        public string? Active;
        public (int N, string? Who)? LastTurnLine;              // a reconnect repeats it
        public DateTime? Kept;                                  // my "begins the game with N cards" line
        public int? KeptSize;                                   // …and N

        public string? Who(string name) => name == me ? "me" : name == opponent ? "opp" : null;

        /// <summary>The first player named in a line's text (its cards taken out).</summary>
        public string? Named(string text)
        {
            var at = new[] { (me, "me"), (opponent, "opp") }.Where(x => x.Item1 is { Length: > 0 })
                .Select(x => (Pos: text.IndexOf(x.Item1!, StringComparison.Ordinal), Who: x.Item2)).Where(x => x.Pos >= 0).ToList();
            return at.Count == 0 ? null : at.MinBy(x => x.Pos).Who;
        }

        /// <summary>The subject of a line (a player's name followed by <paramref name="after"/>) and the rest.</summary>
        public (string? Who, string After) Subject(string text, string after = " ")
        {
            foreach (var (name, who) in new[] { (me, "me"), (opponent, "opp") })
                if (name is not null && text.StartsWith(name + after, StringComparison.Ordinal)) return (who, text[(name.Length + after.Length)..]);
            return (null, text);
        }

        public static string? Other(string? who) => who switch { "me" => "opp", "opp" => "me", _ => null };

        public int Card(int mtgoId, string? name)
        {
            name = Plain(name);
            if (!Index.TryGetValue(mtgoId, out var i))
            {
                Index[mtgoId] = i = Cards.Count;
                Cards.Add(new CardRef(string.IsNullOrWhiteSpace(name) ? null : name.Trim(), 1, null, mtgoId, null));
            }
            else if (Cards[i].Name is null && !string.IsNullOrWhiteSpace(name))
                Cards[i] = Cards[i] with { Name = name.Trim() };
            return i;
        }

        /// <summary>MTGO names a token "Officer Token"; its card is "Officer" (as Scryfall names it).</summary>
        public static string? Plain(string? name) =>
            name?.Trim() is { } n && n.EndsWith(" Token", StringComparison.Ordinal) && n.Length > 6 ? n[..^6] : name;

        /// <summary>A card the add-on saw: by catalog id, else by name (null: face down).</summary>
        public int? Seen(int cat, string? name)
        {
            name = Plain(name);
            if (cat > 0) return Card(cat, name);
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (!ByName.TryGetValue(name, out var i))
            {
                ByName[name] = i = Cards.Count;
                Cards.Add(new CardRef(name.Trim(), 1, null, null, null));
            }
            return i;
        }

        public void Add(DateTime at, GameEvent e, int? obj = null, List<int>? targets = null)
        {
            if (Events.Count >= MaxEvents) return;
            if (targets is { Count: > 0 }) Targets[Events.Count] = targets;
            if (Text.Contains(" life", StringComparison.OrdinalIgnoreCase) || Text.Contains("damage", StringComparison.OrdinalIgnoreCase)) Life.Add(Events.Count);
            Events.Add(e);
            Times.Add(at);
            Objs.Add(obj);
            if (e is { C: { } c, P: { } p, K: "land" or "cast" or "put" or "discard" } && !Owner.ContainsKey(c)) Owner[c] = p;
        }
    }

    /// <summary>
    /// The game's log (null: nothing to tell). <paramref name="lines"/> are the game's own lines (from its "chooses to
    /// play first"); <paramref name="hands"/> and <paramref name="boards"/> the add-on's reads of the match, if any (each
    /// game takes those read during its lines).
    /// </summary>
    public static GameLog? Build(IReadOnlyList<LogLine> lines, string me, string? opponent, IReadOnlyList<AgentHand>? hands = null,
                                 IReadOnlyList<AgentBoard>? boards = null)
    {
        if (lines.Count == 0) return null;
        var s = new State(me, opponent);
        foreach (var (time, raw) in lines) Read(s, time, raw.Replace("@P", ""));
        if (s.Events.Count == 0) return null;

        var (from, to) = (lines[0].Time - Slack, lines[^1].Time + Slack);
        // The game's board messages: those of the game id read during its lines
        var game = boards?.Where(b => b.At >= from && b.At <= to).GroupBy(b => b.GameId).MaxBy(g => g.Count())?
            .OrderBy(b => b.Seq).ToList() ?? [];
        var states = Replay(game);
        var mine = (hands ?? []).Where(h => h.At >= from && h.At <= to)
            .Concat(states.Select(st => st.Hand())).OrderBy(h => h.At).ToList();
        var opening = mine.Count > 0 ? OpeningHand(s, mine) : null;
        if (mine.Count > 1) NameDraws(s, mine);
        if (states.Count == 0)
            return new GameLog(GameLog.CurrentVersion, [.. s.Cards], opening, [.. s.Events], [], []);

        var board = new BoardRecorder();
        var (anchors, keys) = Pair(s, states);
        var lifeAt = LifeLines(s, states, anchors);
        var next = 0;
        // A look (cards of my library shown to me) is told after the line it follows and that line's board changes, so
        // they stay on the line
        var looks = new List<GameEvent>();
        void Look(int turn, AgentBoard b)
        {
            var seen = (b.Seen ?? []).Select(c => s.Seen(c.Cat, c.Name)).OfType<int>().ToList();
            if (seen.Count > 0) looks.Add(new GameEvent(turn, "me", "look", N: seen.Count, Seen: seen));
        }
        void Tell()
        {
            foreach (var look in looks) board.AddEvent(look);
            looks.Clear();
        }
        while (next < states.Count && anchors[next] < 0)
        {
            Look(s.Events[0].T, states[next].Board);
            board.Apply(states[next++].View(s));
        }
        for (var i = 0; i < s.Events.Count; i++)
        {
            Tell();
            var (key, target, targets, made) = keys[i];
            if (made is { Count: > 0 })
            {
                // One event per token, each its own object (the line names the card that made them)
                foreach (var (k, card) in made)
                    board.AddEvent(s.Events[i] with { C = card ?? s.Events[i].C, N = null }, k);
            }
            else
            {
                var h = board.AddEvent(s.Events[i], key, target);
                if (targets is { Count: > 1 } && s.Events[i].K is "cast" or "ability") board.Target(h, targets, null);
            }
            while (next < states.Count && anchors[next] == i)
            {
                Look(s.Events[i].T, states[next].Board);
                board.Apply(states[next++].View(s));
            }
            // A later message's life change that this line caused: the board as it stood, with that life
            if (lifeAt.TryGetValue(i, out var b))
                board.Apply(states[b - 1].View(s) with { LifeMe = states[b].View(s).LifeMe, LifeOpp = states[b].View(s).LifeOpp });
        }
        Tell();
        var (events, objects, turns) = board.Build();
        return new GameLog(GameLog.CurrentVersion, [.. s.Cards], opening, events, objects, turns);
    }

    // ---- the board (game log v2) ----------------------------------------------------------------------------

    /// <summary>One board message, made whole (the cards it left out carried over), with its cards' lasting keys.</summary>
    private sealed class BoardState(AgentBoard board, Dictionary<int, AgentThing> cards, Dictionary<int, int> root, Dictionary<int, string> names)
    {
        public AgentBoard Board { get; } = board;
        public Dictionary<int, AgentThing> Cards { get; } = cards;
        /// <summary>The keys of the cards this message changed (came, left, moved, tapped…).</summary>
        public HashSet<int> Changed { get; } = [];
        /// <summary>The keys of the cards that came, went or changed zone in this message.</summary>
        public HashSet<int> Moved { get; } = [];
        /// <summary>It only taps permanents (paying for what comes next): the sides that tapped.</summary>
        public HashSet<string>? TapOnly { get; set; }
        /// <summary>Cards that appeared on the battlefield from nowhere (tokens).</summary>
        public List<AgentThing> New { get; } = [];
        /// <summary>When MTGO received it (its own clock when the add-on sent it, else the add-on's).</summary>
        public DateTime Time { get; set; }

        public int Key(int id) => root.TryGetValue(id, out var r) ? r : id;

        public string? Side(int idx) => Board.Players.FirstOrDefault(p => p.Idx == idx) is { } p ? p.Me ? "me" : "opp" : null;

        public AgentHand Hand()
        {
            var me = Board.Players.FirstOrDefault(p => p.Me)?.Idx;
            return new AgentHand(Board.MatchId, Board.Token, Board.GameId, Board.Turn, Board.At,
                [.. Cards.Values.Where(c => Zone(c.Zone) == "hand" && c.Owner == me).Select(c => c.Cat)]);
        }

        public BoardRecorder.View View(State s)
        {
            var things = new List<BoardRecorder.Thing>();
            foreach (var c in Cards.Values)
            {
                var zone = Zone(c.Zone);
                var owner = Side(c.Owner) ?? Side(c.Ctl) ?? "opp";
                var side = zone is "battlefield" or "stack" ? Side(c.Ctl) ?? owner : owner;
                var counters = c.Counters?.ToDictionary(kv => CounterName(kv.Key), kv => kv.Value);
                things.Add(new BoardRecorder.Thing(Key(c.Id), owner, side, zone, s.Seen(c.Cat, c.Name ?? names.GetValueOrDefault(c.Cat)),
                    c.Tapped == true, counters, c.Pt, c.Att is { } a ? Key(a) : null));
            }
            var me = Board.Players.FirstOrDefault(p => p.Me);
            var opp = Board.Players.FirstOrDefault(p => !p.Me);
            return new BoardRecorder.View(things, me?.Life ?? 20, opp?.Life ?? 20, opp?.Hand ?? 0, me?.Library ?? 0, opp?.Library ?? 0);
        }
    }

    /// <summary>The add-on's messages made whole, in order: a full one replaces the board, the others change it.</summary>
    private static List<BoardState> Replay(List<AgentBoard> boards)
    {
        var states = new List<BoardState>();
        var cards = new Dictionary<int, AgentThing>();
        var root = new Dictionary<int, int>();
        var names = new Dictionary<int, string>();
        foreach (var b in boards)
        {
            var before = cards;
            cards = b.Full ? [] : new Dictionary<int, AgentThing>(cards);
            foreach (var id in b.Gone ?? []) cards.Remove(id);
            foreach (var pair in b.Moved ?? [])
                if (pair is [var old, var now] && old != now) root[now] = root.GetValueOrDefault(old, old);
            foreach (var c in b.Cards)
            {
                cards[c.Id] = c;
                if (c.Src is { } src && src != c.Id && !root.ContainsKey(c.Id)) root[c.Id] = root.GetValueOrDefault(src, src);
                if (c.Name is { Length: > 0 } n && c.Cat > 0) names.TryAdd(c.Cat, n);
            }
            var state = new BoardState(b, cards, root, names) { Time = b.At };
            var was = new Dictionary<int, AgentThing>();
            foreach (var c in before.Values) was[state.Key(c.Id)] = c;
            foreach (var id in (b.Gone ?? []).Concat((b.Moved ?? []).SelectMany(m => m)))
            {
                state.Changed.Add(state.Key(id));
                if (b.Moved?.Any(m => m is [var o, var n] && o == n && n == id) != true) state.Moved.Add(state.Key(id));
            }
            var taps = new HashSet<string>();
            var tapOnly = !b.Full && (b.Gone ?? []).Count == 0 && b.Cards.Count > 0 && states.Count > 0
                          && states[^1].Board.Players.SequenceEqual(b.Players);
            foreach (var c in b.Cards)
            {
                var key = state.Key(c.Id);
                state.Changed.Add(key);
                if (!was.TryGetValue(key, out var old) || old.Zone != c.Zone) state.Moved.Add(key);
                if (old is null)
                {
                    tapOnly = false;
                    if (Zone(c.Zone) == "battlefield" && c.Src is null && !b.Full) state.New.Add(c);
                    continue;
                }
                if (old.Zone == c.Zone && old.Tapped != true && c.Tapped == true && old.Ctl == c.Ctl && old.Att == c.Att
                    && (old.Pt ?? []).SequenceEqual(c.Pt ?? []) && (old.Counters ?? new Dictionary<string, int>()).Count == (c.Counters ?? new Dictionary<string, int>()).Count)
                    taps.Add(state.Side(c.Ctl) ?? "");
                else tapOnly = false;
            }
            if (tapOnly) state.TapOnly = taps;
            states.Add(state);
        }
        // MTGO's receive time, on the log lines' clock (the add-on's own, At, is when it read the state: later, and
        // sometimes by seconds); its time zone is whatever puts it nearest At
        var recv = states.Where(st => st.Board.Recv is not null).ToList();
        if (recv.Count > 0)
        {
            var offset = recv.Select(st => (st.Board.At - st.Board.Recv!.Value).TotalMinutes).Order().ElementAt(recv.Count / 2);
            var zone = TimeSpan.FromMinutes(Math.Round(offset / 15) * 15);
            foreach (var st in recv) st.Time = st.Board.Recv!.Value + zone;
        }
        return states;
    }

    /// <summary>What pairing gives an event: its object, its targets, and the tokens it made (key and card).</summary>
    private readonly record struct Keys(int? Key, int? Target, List<int>? Targets, List<(int Key, int? Card)>? Tokens);

    /// <summary>A tap-only message goes with that player's next action this soon after it (mana paid for it).</summary>
    private static readonly TimeSpan PayAhead = TimeSpan.FromSeconds(10);
    /// <summary>… or with a cast or ability of that player's read this little before it (paid after the line).</summary>
    private static readonly TimeSpan PayBehind = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Which line each board message follows (its index in the events; -1: before them all), and the objects each event
    /// names. MTGO's lines name each card by its object id, the add-on's card id: a message that changed a card a line
    /// names goes with that line (the latest such line, up to <see cref="Near"/> after the message: the add-on can read
    /// a state seconds after the line). A message that only taps permanents goes with the tapping player's next cast,
    /// ability or discard (the mana it pays). One that brings cards from nowhere onto the battlefield goes with its
    /// "creates" line (tokens), before any line naming the token (its attack). Otherwise, the last line read by then.
    /// Never backwards.
    /// </summary>
    private static (int[] Anchors, Keys[] Keys) Pair(State s, List<BoardState> states)
    {
        var anchors = new int[states.Count];
        var keys = new Keys[s.Events.Count];
        var final = states[^1];
        int? Key(int? obj) => obj is { } o ? final.Key(o) : null;
        var tokens = new Dictionary<int, List<(int Key, int? Card)>>();
        var at = -1;
        for (var b = 0; b < states.Count; b++)
        {
            var st = states[b];
            var t = st.Time;
            var from = Math.Max(at, 0);
            var anchor = at;
            while (anchor + 1 < s.Events.Count && s.Times[anchor + 1] <= t) anchor++;    // the last line by then

            // Tokens first: a message bringing cards from nowhere onto the battlefield goes with its "creates" line, even
            // when a later line (the attack it makes) names the token
            int? made = null;
            if (st.New.Count > 0)
                for (var i = from; i < s.Events.Count && s.Times[i] <= t + Near; i++)
                    if (s.Events[i].K == "token" && s.Times[i] >= t - Slack)
                    {
                        made = i;
                        var list = tokens.TryGetValue(i, out var l) ? l : tokens[i] = [];
                        list.AddRange(st.New.Select(c => (st.Key(c.Id), s.Seen(c.Cat, c.Name ?? NameOf(states, c.Cat)))));
                        break;
                    }

            // Several lines can name a card (its land drop, then its trigger): a card that changed zone goes with a line
            // that moves cards; of those, the last read by then, else the first after
            int? exact = null;
            if (made is null && !st.Board.Full)
                foreach (var moves in new[] { true, false })
                {
                    for (var i = from; i < s.Events.Count && s.Times[i] <= t + Near; i++)
                        if (Key(s.Objs[i]) is { } k && (moves ? st.Moved.Contains(k) && Expected(s.Events[i]) is not null : st.Changed.Contains(k))
                            // (a tap goes with a line naming the tapped card only if read just then: an older line was
                            // its trigger, and the tap is mana for what comes next)
                            && (st.TapOnly is null || s.Times[i] >= t - PayBehind))
                        {
                            if (s.Times[i] > t && exact is not null) break;
                            exact = i;
                            if (s.Times[i] > t) break;
                        }
                    if (exact is not null) break;
                }
            if (made is { } m) anchor = m;
            else if (exact is { } x) anchor = x;
            else if (st.TapOnly is { } sides)
            {
                // The mana for a spell just cast (MTGO logs the cast, then its payment), else for the tapper's next one
                // (from the line the last message went with, if that line is still ahead: two taps for one spell)
                var paid = anchor >= 0 && anchor >= at && s.Times[anchor] >= t - PayBehind
                           && s.Events[anchor] is { K: "cast" or "ability" } last && sides.Contains(last.P ?? "");
                if (!paid)
                    for (var i = at >= 0 && s.Times[at] > t ? at : anchor + 1; i < s.Events.Count && s.Times[i] <= t + PayAhead; i++)
                        if (s.Events[i] is { K: "cast" or "ability" or "discard" } e && sides.Contains(e.P ?? ""))
                        {
                            anchor = i;
                            break;
                        }
            }
            anchors[b] = at = Math.Max(at, anchor);
        }

        for (var i = 0; i < s.Events.Count; i++)
        {
            var e = s.Events[i];
            var key = Key(s.Objs[i]);
            if (key is null && e.C is not null)
            {
                // A line naming no object (a draw named from my hand): the card in the boards paired with it
                var mine = Enumerable.Range(0, states.Count).Where(b => anchors[b] == i).Select(b => states[b]).ToList();
                if (Enumerable.Range(0, states.Count).LastOrDefault(b => anchors[b] < i, -1) is var before and >= 0) mine.Add(states[before]);
                key = mine.Select(st => Find(s, st, e.C, e.K == "draw" ? "hand" : Expected(e))).FirstOrDefault(k => k is not null);
            }
            var targets = s.Targets.TryGetValue(i, out var objs) ? objs.Select(o => final.Key(o)).ToList() : null;
            keys[i] = new Keys(key, targets?.FirstOrDefault(), targets, tokens.GetValueOrDefault(i));
        }
        return (anchors, keys);
    }

    /// <summary>
    /// MTGO can send a life change in the same state as a later action: Earth, Sector 001's "you gain 1 life" came with
    /// the opponent's next draw (2026-12-09); combat damage came with a trigger put on the stack after the attack
    /// (2026-12-10: MTGO writes no line for combat damage). A message changing life whose own line can't have (a turn,
    /// a draw, a land drop, a trigger whose text speaks of neither life nor damage…) gives it to the latest earlier line
    /// that speaks of life or damage, or to an attack or block of that turn when the defending player lost life, from
    /// the last message's line on: event index → that message.
    /// </summary>
    private static Dictionary<int, int> LifeLines(State s, List<BoardState> states, int[] anchors)
    {
        var at = new Dictionary<int, int>();
        for (var b = 1; b < states.Count; b++)
        {
            if (anchors[b] < 0 || anchors[b - 1] < 0 || states[b].Board.Full) continue;
            var (before, now) = (Life(states[b - 1]), Life(states[b]));
            if (now == before) continue;
            var own = s.Events[anchors[b]];
            if (s.Life.Contains(anchors[b]) || own.K is not ("turn" or "draw" or "land" or "discard" or "mill" or "ability")) continue;
            for (var i = anchors[b] - 1; i >= anchors[b - 1]; i--)
            {
                var e = s.Events[i];
                var combat = e is { K: "attack" or "block" } && e.T == own.T
                             && (e.K == "attack" ? State.Other(e.P) : e.P) is { } defender
                             && (defender == "me" ? now.Me < before.Me : now.Opp < before.Opp);
                if (s.Life.Contains(i) || combat)
                {
                    at.TryAdd(i, b);
                    break;
                }
            }
        }
        return at;

        static (int Me, int Opp) Life(BoardState st) => (st.Board.Players.Sum(p => p.Me ? p.Life : 0), st.Board.Players.Sum(p => p.Me ? 0 : p.Life));
    }

    private static string? NameOf(List<BoardState> states, int cat) =>
        states.Select(st => st.Cards.Values.FirstOrDefault(c => c.Cat == cat && c.Name is not null)?.Name).FirstOrDefault(n => n is not null);

    private static int? Find(State s, BoardState st, int? card, string? zone)
    {
        if (card is not { } c || s.Cards[c].MtgoId is not { } cat) return null;
        var found = st.Cards.Values.Where(x => x.Cat == cat && (zone is null || Zone(x.Zone) == zone)).ToList();
        return found.Count == 0 ? null : st.Key(found[^1].Id);
    }

    /// <summary>Where an event's card goes, as the board shows it.</summary>
    private static string? Expected(GameEvent e) => e.K switch
    {
        "land" => "battlefield",
        "cast" => "stack",
        "put" or "return" or "move" => e.To,
        "discard" or "mill" or "countered" => "graveyard",
        "exile" => "exile",
        _ => null,
    };

    /// <summary>MTGO's zone names, as the board names them.</summary>
    private static string Zone(string zone) => zone switch
    {
        "Battlefield" => "battlefield",
        "Hand" => "hand",
        "Library" => "library",
        "Graveyard" => "graveyard",
        "Stack" => "stack",
        _ when zone.Contains("Exile", StringComparison.OrdinalIgnoreCase) => "exile",
        _ => zone.ToLowerInvariant(),
    };

    [GeneratedRegex(@"^(?<a>Plus|Minus)(?<x>Zero|One|Two|Three|Four|Five)(?<b>Plus|Minus)(?<y>Zero|One|Two|Three|Four|Five)$")]
    private static partial Regex PtCounter();

    /// <summary>MTGO's counter names as people say them: PlusOnePlusOne → +1/+1, Loyalty → loyalty.</summary>
    public static string CounterName(string name)
    {
        if (PtCounter().Match(name) is not { Success: true } m) return name.ToLowerInvariant();
        static string N(string w) => w switch { "Zero" => "0", "One" => "1", "Two" => "2", "Three" => "3", "Four" => "4", _ => "5" };
        static string S(string w) => w == "Plus" ? "+" : "-";
        return $"{S(m.Groups["a"].Value)}{N(m.Groups["x"].Value)}/{S(m.Groups["b"].Value)}{N(m.Groups["y"].Value)}";
    }

    private static void Read(State s, DateTime at, string text)
    {
        s.Text = text;
        var cards = new List<int>();
        var objs = new List<int>();
        var t = CardRef().Replace(text, m =>
        {
            cards.Add(s.Card(int.Parse(m.Groups["id"].Value) / 2, m.Groups["name"].Value));
            objs.Add(int.Parse(m.Groups["obj"].Value));
            return C.ToString();
        });
        int? Card(int i) => i < cards.Count ? cards[i] : null;
        int? Obj(int i) => i < objs.Count ? objs[i] : null;

        // MTGO numbers each player's turns ("Turn 1: A", "Turn 1: B", "Turn 2: A"); the log counts them across both
        // players, as Arena does, so every turn line is the next turn (a reconnect's repeated line is skipped)
        if (Turn().Match(t) is { Success: true } turn)
        {
            var line = (int.Parse(turn.Groups["n"].Value), s.Who(turn.Groups["x"].Value));
            if (s.LastTurnLine == line) return;
            s.LastTurnLine = line;
            s.Turn++;
            s.Active = line.Item2;
            s.Add(at, new GameEvent(s.Turn, s.Active, "turn"));
            return;
        }
        if (t.Length > 2 && t[0] == C && t.Contains($"{C} blocks {C}", StringComparison.Ordinal))
        {
            var blocker = Card(0);
            var who = blocker is { } b && s.Owner.TryGetValue(b, out var o) ? o : State.Other(s.Active);
            s.Add(at, new GameEvent(s.Turn, who, "block", blocker, Tc: Card(1)), Obj(0), Obj(1) is { } attacker ? [attacker] : null);
            return;
        }

        var (owner, rest) = s.Subject(t, "'s ");
        if (owner is not null)
        {
            if (Creates().Match(rest) is { Success: true } cr)
                s.Add(at, new GameEvent(s.Turn, owner, "token", Card(0), Count(cr.Groups["n"].Value)));
            return;
        }

        var (p, r) = s.Subject(t);
        if (p is null) return;

        if (Keeps().Match(r) is { Success: true } k)
        {
            if (p == "me") (s.Kept, s.KeptSize) = (at, Count(k.Groups["n"].Value));
            return;
        }
        if (r.StartsWith("draws a card", StringComparison.Ordinal) || r.StartsWith("draws their next card", StringComparison.Ordinal))
            s.Add(at, new GameEvent(s.Turn, p, "draw"));
        else if (DrawsMany().Match(r) is { Success: true } dm && Count(dm.Groups["n"].Value) is { } n)
            for (var i = 0; i < n; i++) s.Add(at, new GameEvent(s.Turn, p, "draw"));
        else if (r.StartsWith($"plays {C}", StringComparison.Ordinal))
            s.Add(at, new GameEvent(s.Turn, p, "land", Card(0)), Obj(0));
        else if (r.StartsWith($"casts {C}", StringComparison.Ordinal))
            Targeted(s, at, new GameEvent(s.Turn, p, "cast", Card(0)), r, cards, objs);
        else if (r.StartsWith("is being attacked by ", StringComparison.Ordinal))
            for (var i = 0; i < cards.Count; i++) s.Add(at, new GameEvent(s.Turn, State.Other(p), "attack", cards[i]), Obj(i));
        else if (r.StartsWith("discards ", StringComparison.Ordinal) || r.StartsWith("cycles ", StringComparison.Ordinal))
        {
            // Cycling writes "discards X." then "cycles X.": one discard
            if (r.StartsWith("cycles ", StringComparison.Ordinal) && s.Events.Count > 0 && s.Events[^1].K == "discard" && s.Objs[^1] == Obj(0)) return;
            foreach (var c in cards.Take(1)) s.Add(at, new GameEvent(s.Turn, p, "discard", c), Obj(0));
        }
        else if (r.StartsWith("mills ", StringComparison.Ordinal))
            for (var i = 0; i < cards.Count; i++) s.Add(at, new GameEvent(s.Turn, p, "mill", cards[i]), Obj(i));
        else if (r.StartsWith($"puts {C} into their graveyard", StringComparison.Ordinal))
            s.Add(at, new GameEvent(s.Turn, p, "move", Card(0), To: "graveyard"), Obj(0));
        else if (r.StartsWith($"puts {C} onto the battlefield", StringComparison.Ordinal))
            s.Add(at, new GameEvent(s.Turn, p, "put", Card(0), To: "battlefield"), Obj(0));
        else if (r.StartsWith($"exiles {C}", StringComparison.Ordinal))
            s.Add(at, new GameEvent(s.Turn, OwnerOf(s, Card(0)), "exile", Card(0)), Obj(0));
        else if (r.StartsWith($"counters {C}", StringComparison.Ordinal))
            s.Add(at, new GameEvent(s.Turn, OwnerOf(s, Card(0)) ?? State.Other(p), "countered", Card(0)), Obj(0));
        else if (r.StartsWith($"returns {C} to its owner's hand", StringComparison.Ordinal))
            s.Add(at, new GameEvent(s.Turn, OwnerOf(s, Card(0)), "return", Card(0), To: "hand"), Obj(0));
        else if (r.StartsWith($"puts a triggered ability from {C}", StringComparison.Ordinal)
                 || r.StartsWith($"puts triggered ability from {C}", StringComparison.Ordinal)
                 || r.StartsWith($"activates an ability of {C}", StringComparison.Ordinal))
            Targeted(s, at, new GameEvent(s.Turn, p, "ability", Card(0)), r, cards, objs);
    }

    /// <summary>A cast or an ability with what its line says it targets ("… targeting X and Y"): the first card as
    /// <c>tc</c> (all of them kept when two or more), a player as <c>tp</c>.</summary>
    private static void Targeted(State s, DateTime at, GameEvent e, string r, List<int> cards, List<int> objs)
    {
        var obj = objs.Count > 0 ? objs[0] : (int?)null;
        var target = r.IndexOf(" targeting ", StringComparison.Ordinal);
        if (target < 0) { s.Add(at, e, obj); return; }
        var after = r[(target + 11)..];
        var first = r[..target].Count(ch => ch == C);
        var n = after.Count(ch => ch == C);
        var targets = cards.Skip(first).Take(n).ToList();
        s.Add(at, e with { Tc = targets.Count > 0 ? targets[0] : null, Tp = s.Named(after.Replace(C.ToString(), "")) },
            obj, [.. objs.Skip(first).Take(n)]);
    }

    private static string? OwnerOf(State s, int? card) => card is { } c && s.Owner.TryGetValue(c, out var o) ? o : null;

    /// <summary>
    /// The hand I kept: the last snapshot holding as many cards as I kept, read before I first drew or acted. With no
    /// mulligan the pre-game hand is the kept one; after one, the 7-card hands before it never match the count.
    /// </summary>
    private static List<int>? OpeningHand(State s, List<AgentHand> hands)
    {
        if (s.KeptSize is not { } size) return null;
        var firstAction = s.Events.Select((e, i) => (e, i))
            .FirstOrDefault(x => x.e.P == "me" && x.e.K is "draw" or "land" or "cast" or "discard");
        var before = firstAction.e is null ? DateTime.MaxValue : s.Times[firstAction.i];
        var kept = hands.LastOrDefault(h => h.At < before && h.Cards.Count == size && h.Cards.All(c => c > 0));
        return kept is null ? null : [.. kept.Cards.Select(c => s.Card(c, null))];
    }

    /// <summary>
    /// Names my draws from the hand snapshots around them: between two snapshots, the cards that came in (the later
    /// hand minus the earlier one minus what I played, cast or discarded meanwhile) are the draws there, when their
    /// count matches and nothing else came back to a hand. A draw played before the next read stays unnamed.
    /// </summary>
    private static void NameDraws(State s, List<AgentHand> hands)
    {
        for (var w = 0; w + 1 < hands.Count; w++)
        {
            var (from, to) = (hands[w].At, hands[w + 1].At);
            var inWindow = Enumerable.Range(0, s.Events.Count).Where(i => s.Times[i] > from && s.Times[i] <= to).ToList();
            var draws = inWindow.Where(i => s.Events[i] is { P: "me", K: "draw", C: null }).ToList();
            if (draws.Count == 0 || inWindow.Any(i => s.Events[i].K == "return")) continue;

            var expected = Bag(hands[w].Cards);
            foreach (var i in inWindow)
                if (s.Events[i] is { P: "me", K: "land" or "cast" or "discard", C: { } c } && s.Cards[c].MtgoId is { } id && expected.GetValueOrDefault(id) > 0)
                    expected[id]--;
            var added = new List<int>();
            foreach (var (id, n) in Bag(hands[w + 1].Cards))
                for (var k = n - expected.GetValueOrDefault(id); k > 0; k--) added.Add(id);
            if (added.Count != draws.Count || added.Contains(0)) continue;

            for (var k = 0; k < draws.Count; k++)
                s.Events[draws[k]] = s.Events[draws[k]] with { C = s.Card(added[k], null) };
        }
    }

    private static Dictionary<int, int> Bag(IEnumerable<int> cards) =>
        cards.GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
}
