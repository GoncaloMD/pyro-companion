namespace Companion.Contracts;

/// <summary>
/// Writes a game log v2 (ledger docs/game-replay-viewer-proposal.md §2) for every source: the source adds its events
/// and, after each state it reads, the whole board as it sees it (<see cref="View"/>); this keeps the board, gives
/// objects the log's own ids, snapshots each turn's start and turns each state into the changes of the events that
/// caused it.
/// <list type="bullet">
/// <item>Events are added before the state they led to (<see cref="AddEvent"/>, then <see cref="Apply"/>). A state's
/// changes go to the event that names the object (else the last event added since the previous state); a state with
/// no new event adds its changes to the last event (taps for mana, the untap step…).</item>
/// <item>A turn's snapshot is the board when its first event is added, so its start + its events' changes = the next
/// turn's start, exactly. A turn begun before the first state was read has no snapshot (no board for it).</item>
/// <item>Object ids live while the object is on the board (zone changes included); one that goes to a hidden zone
/// (library, the opponent's hand) and comes back is a new object, so nothing links it to what it was.</item>
/// </list>
/// </summary>
public sealed class BoardRecorder
{
    /// <summary>A runaway game keeps its first events only (the record still has to fit the upload).</summary>
    public const int MaxEvents = 4000;

    /// <summary>
    /// One object as the source sees it. <paramref name="Key"/>: the source's id for it, the same across its zone
    /// changes. <paramref name="Side"/>: battlefield and stack: its controller; elsewhere its owner. <paramref name="Zone"/>:
    /// battlefield, hand, library, graveyard, exile, stack, or any other zone name (off the board).
    /// <paramref name="AttachedTo"/>: the key of the object it's attached to. <paramref name="Ability"/>: an ability on
    /// the stack (Arena), its card its source's. <paramref name="PreparedFor"/>: a prepared spell's creature, by key.
    /// </summary>
    public sealed record Thing(int Key, string Owner, string Side, string Zone, int? Card, bool Tapped = false,
                               IReadOnlyDictionary<string, int>? Counters = null, int[]? Pt = null, int? AttachedTo = null,
                               bool Ability = false, int? PreparedFor = null);

    /// <summary>Everything the source sees at one moment.</summary>
    public sealed record View(IReadOnlyList<Thing> Things, int LifeMe, int LifeOpp, int HandOpp, int LibraryMe, int LibraryOpp);

    private sealed class Obj
    {
        public required int Id;
        public required string Side;
        public required string Zone;
        public int? Card;
        public bool Tapped;
        public Dictionary<string, int> Counters = [];
        public int[]? Pt;
        public int AttachedTo;     // log id, 0: none
        public long Entered;       // when it entered its zone (lists keep that order)
    }

    private sealed class Entry(GameEvent e, int? key, int? target, int? ability)
    {
        public GameEvent E = e;
        public readonly int? Key = key, Target = target, Ability = ability;
        public IReadOnlyList<int>? Targets;    // a spell's or ability's targets, by key (Target())
        public List<BoardDelta>? Change;
    }

    private readonly Dictionary<int, Obj> _on = [];                 // key → object on the board
    private readonly Dictionary<int, string> _zoneOf = [];         // key → its last zone (any), for `from`
    private readonly List<LogObject> _objects = [];
    private readonly List<Entry> _events = [];
    private readonly List<Entry> _pending = [];
    /// <summary>Applied events whose object or targets no state has shown yet (a later state may: the source's
    /// states can lag its events).</summary>
    private readonly List<Entry> _unresolved = [];
    private List<Entry> _lastBatch = [];
    private readonly List<TurnStart> _turns = [];
    private readonly HashSet<int> _turnsSeen = [], _started = [];    // turns with events / with a snapshot
    private int _lifeMe = 20, _lifeOpp = 20, _handOpp, _libraryMe, _libraryOpp;
    private long _entered;
    private bool _applied;

    /// <summary>The board was read at least once: the log has turns.</summary>
    public bool HasBoard => _applied;

    public int EventCount => _events.Count + _pending.Count;

    /// <summary>
    /// An event, naming its object and target by the source's keys (resolved when the next state is applied). Returns
    /// its handle, for <see cref="Target"/> (-1: past <see cref="MaxEvents"/>, dropped). <paramref name="ability"/>: an
    /// <c>ability</c> event's own object on the stack (<see cref="GameEvent.Ab"/>).
    /// </summary>
    public int AddEvent(GameEvent e, int? key = null, int? target = null, int? ability = null)
    {
        if (EventCount >= MaxEvents) return -1;
        if (_turnsSeen.Add(e.T) && _applied)
        {
            _started.Add(e.T);
            _turns.Add(new TurnStart(e.T, e.K == "turn" ? e.P : null, Snapshot()));
        }
        _pending.Add(new Entry(e, key, target, ability));
        return EventCount - 1;
    }

    /// <summary>
    /// A spell's or ability's targets, chosen with it or later (a new choice replaces the last): objects by the
    /// source's keys (<c>to_obj</c> the first, <c>to_objs</c> all when two or more), <paramref name="player"/> a targeted
    /// player (<c>tp</c>).
    /// </summary>
    public void Target(int handle, IReadOnlyList<int> keys, string? player)
    {
        if (handle < 0 || handle >= EventCount) return;
        var entry = handle < _events.Count ? _events[handle] : _pending[handle - _events.Count];
        entry.Targets = keys;
        entry.E = entry.E with { Tp = player ?? entry.E.Tp };
        if (handle < _events.Count) Resolve(entry, k => _on.TryGetValue(k, out var o) ? o.Id : null);
    }

    private static void Resolve(Entry entry, Func<int, int?> id)
    {
        if (entry.Targets is null) return;
        var ids = entry.Targets.Select(id).OfType<int>().Distinct().ToList();
        if (ids.Count == 0) return;
        entry.E = entry.E with { ToObj = ids[0], ToObjs = ids.Count > 1 ? ids : null };
    }

    /// <summary>The board after the events added since the last call.</summary>
    public void Apply(View view)
    {
        var first = !_applied;
        _applied = true;
        var before = _on.ToDictionary(kv => kv.Key, kv => kv.Value);
        var seen = new Dictionary<int, Thing>();
        foreach (var t in view.Things) seen[t.Key] = t;

        // Objects: who left, who came, what changed (deltas by key, ids given to newcomers)
        var deltas = new List<(int Key, BoardDelta D)>();
        var entering = new List<int>();
        foreach (var (key, obj) in before)
        {
            if (seen.TryGetValue(key, out var t) && OnBoard(t)) continue;
            deltas.Add((key, new BoardDelta(O: obj.Id, From: obj.Zone, To: t?.Zone ?? "gone",
                P: t is null ? null : t.Side)));
            _on.Remove(key);
        }
        foreach (var t in view.Things)
        {
            if (!OnBoard(t)) continue;
            if (!_on.TryGetValue(t.Key, out var obj))
            {
                var id = _objects.Count + 1;
                _objects.Add(new LogObject(id, t.Card, t.Owner, t.Ability ? true : null));
                _on[t.Key] = obj = new Obj { Id = id, Side = t.Side, Zone = t.Zone, Card = t.Card };
                entering.Add(t.Key);
            }
        }
        foreach (var t in view.Things)
        {
            if (!_on.TryGetValue(t.Key, out var obj)) continue;
            var isNew = entering.Contains(t.Key);
            var moved = isNew || obj.Zone != t.Zone;
            var bf = t.Zone == "battlefield";
            var attached = bf && t.AttachedTo is { } a && _on.TryGetValue(a, out var host) && host.Zone == "battlefield" ? host.Id : 0;
            var counters = bf ? (t.Counters ?? new Dictionary<string, int>()).Where(c => c.Value > 0).ToDictionary() : [];
            var pt = bf ? t.Pt ?? (moved ? null : obj.Pt) : null;
            var tapped = bf && t.Tapped;

            BoardDelta? d;
            if (moved)
            {
                d = new BoardDelta(O: obj.Id, P: t.Side, From: isNew ? _zoneOf.GetValueOrDefault(t.Key) : obj.Zone, To: t.Zone,
                    C: !isNew && t.Card != obj.Card ? t.Card : null,
                    Tapped: tapped ? true : null, Counters: counters.Count > 0 ? counters : null, Pt: pt,
                    AttachedTo: attached != 0 ? attached : null);
            }
            else
            {
                d = new BoardDelta(O: obj.Id,
                    P: obj.Side != t.Side ? t.Side : null,
                    C: t.Card != obj.Card ? t.Card : null,
                    Tapped: bf && obj.Tapped != tapped ? tapped : null,
                    Counters: bf && !SameCounters(obj.Counters, counters) ? counters : null,
                    Pt: bf && pt is not null && !(obj.Pt is not null && obj.Pt.SequenceEqual(pt)) ? pt : null,
                    AttachedTo: bf && obj.AttachedTo != attached ? attached : null);
                if (d == new BoardDelta(O: obj.Id)) d = null;
            }
            if (d is not null) deltas.Add((t.Key, d));
            (obj.Zone, obj.Side, obj.Card, obj.Tapped, obj.Counters, obj.Pt, obj.AttachedTo) = (t.Zone, t.Side, t.Card, tapped, counters, pt, attached);
        }

        // A prepared spell's creature, as the source states it (on the object: it holds for the object's life, and a
        // turn's snapshot carries no per-object links). The first link stated is kept.
        foreach (var t in view.Things)
            if (t.PreparedFor is { } host && _on.TryGetValue(t.Key, out var spell) && _on.TryGetValue(host, out var creature)
                && _objects[spell.Id - 1].PreparedFor is null)
                _objects[spell.Id - 1] = _objects[spell.Id - 1] with { PreparedFor = creature.Id };

        // Players
        var players = new List<BoardDelta>();
        if (view.LifeMe != _lifeMe) players.Add(new BoardDelta(Life: new PlayerValue("me", view.LifeMe)));
        if (view.LifeOpp != _lifeOpp) players.Add(new BoardDelta(Life: new PlayerValue("opp", view.LifeOpp)));
        if (view.HandOpp != _handOpp) players.Add(new BoardDelta(HandN: new PlayerValue("opp", view.HandOpp)));
        if (view.LibraryMe != _libraryMe) players.Add(new BoardDelta(LibraryN: new PlayerValue("me", view.LibraryMe)));
        if (view.LibraryOpp != _libraryOpp) players.Add(new BoardDelta(LibraryN: new PlayerValue("opp", view.LibraryOpp)));
        (_lifeMe, _lifeOpp, _handOpp, _libraryMe, _libraryOpp) = (view.LifeMe, view.LifeOpp, view.HandOpp, view.LibraryMe, view.LibraryOpp);

        // The events of this state learn their objects (on the board now, or just left it)
        int? Id(int? key) => key is { } k ? _on.TryGetValue(k, out var o) ? o.Id : before.TryGetValue(k, out var b) ? b.Id : null : null;
        foreach (var p in _pending.Concat(_unresolved))
        {
            if (p.Key is not null || p.Target is not null || p.Ability is not null)
                p.E = p.E with { O = Id(p.Key) ?? p.E.O, ToObj = Id(p.Target) ?? p.E.ToObj, Ab = Id(p.Ability) ?? p.E.Ab };
            Resolve(p, k => Id(k));
        }
        _unresolved.RemoveAll(p => !Unresolved(p));

        // Who gets the changes: this state's events of its latest turn, else the last event; none before the first
        // state, or for a turn with no snapshot (the board then only catches up)
        var latest = _pending.Count > 0 ? _pending.Max(p => p.E.T) : (int?)null;
        // (no new event: the last state's events, as the source can send one event's change in several states)
        var takers = latest is { } lt ? _pending.Where(p => p.E.T == lt).ToList() : _lastBatch.Count > 0 ? _lastBatch : _events.Count > 0 ? [_events[^1]] : [];
        if (first || takers.Count == 0 || !_started.Contains(takers[^1].E.T))
        {
            foreach (var key in entering) _on[key].Entered = ++_entered;
            foreach (var (key, d) in deltas)
                if (d.P is not null && d.To is null && _on.TryGetValue(key, out var o)) o.Entered = ++_entered;
            foreach (var (key, d) in deltas)
                if (d.To is not null && !entering.Contains(key) && _on.TryGetValue(key, out var o)) o.Entered = ++_entered;
        }
        else
        {
            foreach (var (_, d) in deltas)
            {
                // (a spell's targets aren't what it changes yet: that comes when it resolves)
                // (a tap goes to an ability naming the card only if that's the state's own event: a trigger earlier in
                // the batch, such as a land's, didn't tap it)
                // (an ability's own object goes to its event; a source's zone move to the event about the move, not to a
                // trigger it caused: an ETB trigger in the state its spell resolved in)
                var taker = (d.To == "stack" ? takers.LastOrDefault(p => p.E.Ab == d.O && d.O is not null) : null)
                            ?? (d.To is not null && d.O is not null ? takers.LastOrDefault(p => p.E.O == d.O && p.E.K != "ability") : null)
                            ?? takers.LastOrDefault(p => p.E.O == d.O && !(d is { Tapped: true, To: null } && p.E.K == "ability" && p != takers[^1])
                                                      || p.E.ToObj == d.O && p.E.K is not ("cast" or "ability"))
                            // the untap step belongs to its turn's start, though the state may come after the draw line
                            ?? (d is { Tapped: false, To: null, P: null } ? takers.FirstOrDefault(p => p.E.K == "turn") : null)
                            ?? takers[^1];
                (taker.Change ??= []).Add(d);
            }
            foreach (var d in players)
            {
                // A player's count goes to the event that changed it: life to life / damage, library to a draw or mill
                var (who, kinds) = d.Life is { } l ? (l.P, new[] { "life", "damage" })
                    : d.LibraryN is { } lib ? (lib.P, ["draw", "mill"])
                    : (d.HandN!.P, ["draw", "land", "cast", "discard", "return"]);
                var taker = takers.LastOrDefault(p => kinds.Contains(p.E.K) && (p.E.P == who || p.E.Tp == who)) ?? takers[^1];
                (taker.Change ??= []).Add(d);
            }
            // Zone order follows the order the changes will be replayed in
            var byId = _on.Values.ToDictionary(o => o.Id);
            foreach (var entry in takers)
                foreach (var d in entry.Change ?? [])
                    if (d.O is { } id && byId.TryGetValue(id, out var o) && (d.To is not null || d.P is not null))
                        o.Entered = ++_entered;
        }
        if (_pending.Count > 0) _lastBatch = latest is { } t2 ? [.. _pending.Where(p => p.E.T == t2)] : [.. _pending];
        _events.AddRange(_pending);
        // (not a card going somewhere hidden, a draw: naming it once played would show it from the draw on)
        _unresolved.AddRange(_pending.Where(p => Unresolved(p) && p.E is not ({ K: "draw" } or { To: "hand" or "library" })));
        if (_unresolved.Count > 16) _unresolved.RemoveRange(0, _unresolved.Count - 16);
        _pending.Clear();
        foreach (var t in view.Things) _zoneOf[t.Key] = t.Zone;
    }

    private static bool Unresolved(Entry p) =>
        p.Key is not null && p.E.O is null || p.Ability is not null && p.E.Ab is null || p.Target is not null && p.E.ToObj is null || p.Targets is not null && p.E.ToObj is null;

    /// <summary>The log's events, objects and turns (no board read: <see cref="GameLog.Turns"/> empty).</summary>
    public (List<GameEvent> Events, List<LogObject> Objects, List<TurnStart> Turns) Build()
    {
        foreach (var p in _pending)
        {
            if (p.Key is { } k && _on.TryGetValue(k, out var o)) p.E = p.E with { O = o.Id };
            if (p.Ability is { } ak && _on.TryGetValue(ak, out var ao)) p.E = p.E with { Ab = ao.Id };
            Resolve(p, k => _on.TryGetValue(k, out var t) ? t.Id : null);
        }
        var all = _events.Concat(_pending).Select(e => e.Change is null ? e.E : e.E with { Change = e.Change }).ToList();
        var turns = _turns.ToList();
        all = SplitResolves(all);
        LateResolves(all, turns);
        return (all, [.. _objects], turns);
    }

    private int? CardOf(int id) => id >= 1 && id <= _objects.Count ? _objects[id - 1].C : null;

    private GameEvent ResolveEvent(int turn, BoardDelta d, string? player, List<BoardDelta> change) =>
        new(turn, d.P ?? player, "resolve", CardOf(d.O!.Value), O: d.O, Change: change);

    /// <summary>
    /// A spell put on the stack and moved off it in one event's changes (its cast and resolution came in one state):
    /// split at the move off into a following <c>resolve</c> event. Taps stay on the cast (mana paid for it).
    /// </summary>
    private List<GameEvent> SplitResolves(List<GameEvent> events)
    {
        var result = new List<GameEvent>(events.Count);
        foreach (var e in events)
        {
            var rest = e;
            while (rest.Change is { } ch && OffStack(ch) is { } j)
            {
                var kept = ch.Take(j).Concat(ch.Skip(j + 1).Where(IsTap)).ToList();
                var moved = new[] { ch[j] }.Concat(ch.Skip(j + 1).Where(d => !IsTap(d))).ToList();
                result.Add(rest with { Change = kept.Count > 0 ? kept : null });
                rest = ResolveEvent(rest.T, ch[j], rest.P, moved);
            }
            result.Add(rest);
        }
        return result;

        // The first move off the stack of an object this list put on it
        static int? OffStack(IReadOnlyList<BoardDelta> ch)
        {
            for (var j = 1; j < ch.Count; j++)
                if (ch[j] is { From: "stack", To: not null and not "stack", O: { } o } && ch.Take(j).Any(d => d.O == o && d.To == "stack"))
                    return j;
            return null;
        }
        static bool IsTap(BoardDelta d) => d is { Tapped: not null, To: null, P: null, C: null, Counters: null, Pt: null, AttachedTo: null, O: not null };
    }

    /// <summary>
    /// Nothing stays on the stack across turns: a spell put on it in one turn and moved off it in a later turn's event
    /// (MTGO sent its resolution with the next turn's first state: a creature has no "resolves" line) resolved at the
    /// end of its own turn. The move becomes a <c>resolve</c> event there, and the turn starts between carry it. Kept
    /// only if every turn still chains.
    /// </summary>
    private void LateResolves(List<GameEvent> events, List<TurnStart> turns)
    {
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e.Change is not { } ch) continue;
            for (var j = 0; j < ch.Count; j++)
            {
                if (ch[j] is not { From: "stack", To: not null and not "stack", O: { } o } d) continue;
                // Its last change before: onto the stack, in an earlier turn
                var put = Enumerable.Range(0, i).Reverse().Select(k => (k, events[k].Change?.LastOrDefault(x => x.O == o)))
                    .FirstOrDefault(x => x.Item2 is not null);
                if (put.Item2 is not { To: "stack" } || events[put.k].T >= e.T || ch.Take(j).Any(x => x.O == o)) continue;
                var t1 = events[put.k].T;
                var starts = turns.Select((ts, n) => (ts, n)).Where(x => x.ts.T > t1 && x.ts.T <= e.T).ToList();
                var newStarts = starts.Select(x => (x.n, Start: Replay(x.ts.Start, [d]))).ToList();
                var without = ch.Where((_, n) => n != j).ToList();
                var after = e with { Change = without.Count > 0 ? without : null };
                // The turn the change left must still lead to the next turn's start
                var t2 = turns.FindIndex(ts => ts.T == e.T);
                if (t2 >= 0 && t2 + 1 < turns.Count)
                {
                    var start = newStarts.FirstOrDefault(x => x.n == t2).Start ?? turns[t2].Start;
                    var changes = events.Select((x, n) => n == i ? after : x).Where(x => x.T == e.T).SelectMany(x => x.Change ?? []);
                    if (Json(Replay(start, changes)) != Json(turns[t2 + 1].Start)) continue;
                }
                events[i] = after;
                foreach (var (n, start) in newStarts) turns[n] = turns[n] with { Start = start };
                var end = events.FindLastIndex(x => x.T == t1);
                events.Insert(end + 1, ResolveEvent(t1, d, events[put.k].P, [d]));
                i++;
                break;
            }
        }
    }

    /// <summary>The board now.</summary>
    public Board Snapshot()
    {
        List<int> Ids(string side, string zone) =>
            [.. _on.Values.Where(o => o.Zone == zone && (side == "" || o.Side == side)).OrderBy(o => o.Entered).Select(o => o.Id)];
        List<Perm> Field(string side) =>
            [.. _on.Values.Where(o => o.Zone == "battlefield" && o.Side == side).OrderBy(o => o.Entered).Select(o =>
                new Perm(o.Id, o.Tapped ? true : null, o.Counters.Count > 0 ? o.Counters : null, o.Pt, o.AttachedTo != 0 ? o.AttachedTo : null))];
        return new Board(new BoardLife(_lifeMe, _lifeOpp), Ids("", "stack"),
            new BoardSide(Field("me"), Ids("me", "hand"), null, _libraryMe, Ids("me", "graveyard"), Ids("me", "exile")),
            new BoardSide(Field("opp"), null, _handOpp, _libraryOpp, Ids("opp", "graveyard"), Ids("opp", "exile")));
    }

    /// <summary>On the board: battlefield, stack, graveyards, exile, and my hand (the opponent's is a count).</summary>
    public static bool OnBoard(Thing t) => t.Zone switch
    {
        "battlefield" or "stack" or "graveyard" or "exile" => true,
        "hand" => t.Side == "me",
        _ => false,
    };

    private static bool SameCounters(Dictionary<string, int> a, Dictionary<string, int> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var n) && n == kv.Value);

    // ---- the reader's side: what a viewer does ------------------------------------------------------------------

    /// <summary>
    /// What's wrong with a log's board, or null: every turn's start + its events' changes must be the next turn's
    /// start (written independently, so this checks both), and every object named must be listed.
    /// </summary>
    public static string? Check(GameLog log)
    {
        var ids = (log.Objects ?? []).Select(o => o.Id).ToHashSet();
        if ((log.Objects ?? []).FirstOrDefault(o => o.PreparedFor is { } p && !ids.Contains(p)) is { } orphan)
            return $"object {orphan.Id}: prepared for {orphan.PreparedFor}, which isn't listed";
        foreach (var e in log.Events)
        {
            var named = new[] { e.O, e.ToObj, e.Ab }.Concat((e.ToObjs ?? []).Select(i => (int?)i)).Concat((e.Change ?? []).SelectMany(d => new[] { d.O, d.AttachedTo is 0 ? null : d.AttachedTo }));
            if (named.OfType<int>().FirstOrDefault(i => !ids.Contains(i)) is var missing and not 0)
                return $"turn {e.T} {e.K}: object {missing} isn't listed";
        }
        var turns = log.Turns ?? [];
        for (var i = 0; i + 1 < turns.Count; i++)
        {
            var (t, next) = (turns[i], turns[i + 1]);
            var replayed = Json(Replay(t.Start, log.Events.Where(e => e.T == t.T).SelectMany(e => e.Change ?? [])));
            if (replayed != Json(next.Start)) return $"turn {t.T} → {next.T}: {replayed} ≠ {Json(next.Start)}";
        }
        return null;
    }

    private static readonly System.Text.Json.JsonSerializerOptions CheckJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string Json(Board b) => System.Text.Json.JsonSerializer.Serialize(b, CheckJson);

    /// <summary>A board with changes applied, as a viewer applies them (§2): used to check what's written.</summary>
    public static Board Replay(Board board, IEnumerable<BoardDelta> changes)
    {
        var stack = board.Stack.ToList();
        var field = new Dictionary<string, List<Perm>> { ["me"] = [.. board.Me.Battlefield], ["opp"] = [.. board.Opp.Battlefield] };
        var hand = (board.Me.Hand ?? []).ToList();
        var grave = new Dictionary<string, List<int>> { ["me"] = [.. board.Me.Graveyard], ["opp"] = [.. board.Opp.Graveyard] };
        var exile = new Dictionary<string, List<int>> { ["me"] = [.. board.Me.Exile], ["opp"] = [.. board.Opp.Exile] };
        var (lifeMe, lifeOpp, handOpp, libMe, libOpp) = (board.Life.Me, board.Life.Opp, board.Opp.HandN ?? 0, board.Me.LibraryN, board.Opp.LibraryN);

        foreach (var d in changes)
        {
            if (d.Life is { } l) { if (l.P == "me") lifeMe = l.N; else lifeOpp = l.N; }
            if (d.HandN is { P: "opp" } h) handOpp = h.N;
            if (d.LibraryN is { } lib) { if (lib.P == "me") libMe = lib.N; else libOpp = lib.N; }
            if (d.O is not { } o) continue;

            Perm? perm = null;
            foreach (var side in field.Values)
                if (side.FindIndex(p => p.O == o) is var i and >= 0) { perm = side[i]; if (d.To is not null || d.P is not null) side.RemoveAt(i); }
            if (d.To is not null)
            {
                perm = null;
                stack.Remove(o); hand.Remove(o);
                foreach (var g in grave.Values) g.Remove(o);
                foreach (var x in exile.Values) x.Remove(o);
                var p = d.P ?? "me";
                switch (d.To)
                {
                    case "battlefield": field[p].Add(perm = new Perm(o)); break;
                    case "stack": stack.Add(o); break;
                    case "graveyard": grave[p].Add(o); break;
                    case "exile": exile[p].Add(o); break;
                    case "hand" when p == "me": hand.Add(o); break;
                }
            }
            else if (d.P is not null && perm is not null) field[d.P].Add(perm);
            if (perm is null) continue;
            var next = perm with
            {
                Tapped = d.Tapped is { } t ? (t ? true : null) : perm.Tapped,
                Counters = d.Counters is { } c ? (c.Count > 0 ? c : null) : perm.Counters,
                Pt = d.Pt ?? perm.Pt,
                AttachedTo = d.AttachedTo is { } a ? (a != 0 ? a : null) : perm.AttachedTo,
            };
            foreach (var side in field.Values)
                if (side.FindIndex(x => x.O == o) is var i and >= 0) side[i] = next;
        }
        return new Board(new BoardLife(lifeMe, lifeOpp), stack,
            new BoardSide(field["me"], hand, null, libMe, grave["me"], exile["me"]),
            new BoardSide(field["opp"], null, handOpp, libOpp, grave["opp"], exile["opp"]));
    }
}
