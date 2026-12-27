using System.Text.Json;
using System.Text.Json.Nodes;
using Companion.Contracts;

namespace Companion.Sources.Arena;

/// <summary>
/// One event entry as Arena's course listings show it: the course id (the entry, the same on every device), the
/// record before the next match, and the deck it plays (name, list). Keyed by InternalEventName: Arena allows one
/// open entry per event. <paramref name="Pool"/>: a Limited entry's whole card pool (<c>CardPool</c>, grpId → qty;
/// sprint 2.6, 2026-12-13) — Arena's course <c>Sideboard</c> can miss pool cards, so the list's sideboard is the pool
/// minus the main deck.
/// </summary>
public sealed record ArenaCourse(
    string? Id, string? DeckName, int Wins, int Losses, Dictionary<int, int>? Main, Dictionary<int, int>? Side,
    Dictionary<int, int>? Pool = null);

/// <summary>
/// Turns Arena log entries into <see cref="ClientMatchRecord"/>s (architecture §6.4). One state machine per match id:
/// opened by the room's <c>Playing</c> state, filled from GRE game-state messages and the client's mulligan decisions,
/// closed by <c>MatchCompleted</c>, whose <c>finalMatchResult</c> is authoritative for results.
/// </summary>
public sealed class ArenaMatchAssembler(ArenaCardDatabase? cards, string clientVersion)
{
    private sealed class GameState
    {
        public int Number;
        public GameResult Result = GameResult.Unknown;
        public GameEndReason? EndReason;
        public bool? OnPlay;
        public int Mulligans;
        /// <summary>My main deck for this game, as submitted after sideboarding (games 2+); null: game 1, or not seen.</summary>
        public Dictionary<int, int>? Main;
        public int Turns;
        public readonly List<int> OppSeen = [];     // grpIds, first-seen order, deduped per game
        public readonly GameLogBuilder Log = new();
    }

    private sealed class MatchState
    {
        public required string MatchId;
        public required string? EventId;
        public required int Seat;
        public required int Team;
        public required DateTimeOffset StartedAt;
        /// <summary>Byte offset of the entry that opened it, in the current log; null when unknown or from an earlier session.</summary>
        public long? Offset;
        public DateTimeOffset? EndedAt;
        public Dictionary<int, int>? Main, Side;       // grpId → qty, from ConnectResp
        /// <summary>The event entry as listed just before the match opened: its id, record and deck (2026-12-05).</summary>
        public ArenaCourse? Course;
        /// <summary>The main deck I submitted after sideboarding, until the next game begins (it's that game's).</summary>
        public Dictionary<int, int>? NextMain;
        public readonly SortedDictionary<int, GameState> Games = [];
        public int CurrentGame = 1;
        public List<(int? WinningTeam, string? Reason, string? Result)>? FinalGames;
        public int? FinalMatchWinner;
        public bool Completed;
        /// <summary>Started, or a game ended, since the last live record (<see cref="TakeLive"/>).</summary>
        public bool Changed;

        // The recording (masterplan E8), while Record is on: entries in log order, what the allow-list left out,
        // the players to scrub, the courses known when it opened
        public Guid RecordingId;
        public List<ArenaRecording.Entry>? Entries;
        public Dictionary<string, int>? Excluded;
        public List<ArenaRecording.Player>? Players;
        public JsonObject? Context;

        public GameState Game(int n)
        {
            if (!Games.TryGetValue(n, out var g)) Games[n] = g = new GameState { Number = n };
            return g;
        }
    }

    /// <summary>Arena's card DB (names, colours); the live tailer swaps it when Arena restarts. Null: ids only.</summary>
    public ArenaCardDatabase? Cards { get; set; } = cards;

    private readonly Dictionary<string, MatchState> _open = [];
    /// <summary>Each event's entry (InternalEventName → course), from the course listings Arena logs at login and after every match.</summary>
    private readonly Dictionary<string, ArenaCourse> _courses = [];
    private MatchState? _current;
    private readonly List<ClientMatchRecord> _completed = [];

    /// <summary>Entries seen with a kind this assembler doesn't use (for the corpus ratchet).</summary>
    public Dictionary<string, int> IgnoredKinds { get; } = [];

    /// <summary>
    /// Keep each match's entries and give its recording when it ends (masterplan E8, <see cref="TakeStreams"/>). Off:
    /// nothing is held. Turning it on mid-match records the next match onwards.
    /// </summary>
    public bool Record
    {
        get => _record;
        set { _record = value; if (!value) { _preMatch.Clear(); _drafts?.Clear(); } }
    }
    private bool _record;

    /// <summary>The drafts (masterplan E7), recorded while <see cref="Record"/> is on.</summary>
    private ArenaDraftRecorder Drafts => _drafts ??= new ArenaDraftRecorder(
        draft => ArenaDraft.Build(draft, Cards, clientVersion), name => _courses.GetValueOrDefault(name)?.Id);
    private ArenaDraftRecorder? _drafts;

    /// <summary>The drafts still open, saved with the cursor (nothing re-reads them: a draft can outlive its logs).</summary>
    public IReadOnlyList<ArenaOpenDraft> OpenDrafts => _drafts?.Open ?? [];

    public void RestoreDrafts(IEnumerable<ArenaOpenDraft>? drafts) { if (_record) Drafts.Restore(drafts); }

    /// <summary>Entries before a match opens (its ConnectResp, the last course listings): the next match's first entries.</summary>
    private readonly List<ArenaRecording.Entry> _preMatch = [];
    private const int MaxPreMatch = 200;
    private readonly List<GameStream> _streams = [];

    /// <summary>Recordings of the matches still open, as incomplete ones (the one-shot parse; the live source waits for them to end).</summary>
    public IReadOnlyList<GameStream> OpenStreams() =>
        [.. _open.Values.Where(m => m.Entries is not null && !m.Completed).Select(m => Recording(m, complete: false)), .. _drafts?.OpenStreams() ?? []];

    /// <summary>Recordings of the matches and drafts that ended (or were dropped unfinished) since the last call.</summary>
    public IReadOnlyList<GameStream> TakeStreams()
    {
        List<GameStream> done = [.. _drafts?.Take() ?? [], .. _streams];
        _streams.Clear();
        return done;
    }

    private long? _entryOffset;

    /// <summary>
    /// The deck of the match being connected to: Arena (2026-12) sends the GRE ConnectResp before the room's Playing
    /// state, so it's held here and given to the match that opens next (with its offset, so a re-read starts there).
    /// </summary>
    private (Dictionary<int, int> Main, Dictionary<int, int> Side, long? Offset)? _pendingDeck;

    /// <summary>Feeds one entry; <paramref name="offset"/> is where it starts in the log (the live tailer's cursor).</summary>
    public void Accept(ArenaLogEntry e, long? offset = null)
    {
        _entryOffset = offset;
        if (ArenaDraft.Kinds.Contains(e.Kind))   // no part of any match
        {
            if (_record) Drafts.Accept(e);
            return;
        }
        if (_record && e.Kind != "MatchGameRoomStateChangedEvent") Keep(e);
        switch (e.Kind)
        {
            case "MatchGameRoomStateChangedEvent": OnRoomState(e); break;
            case "GreToClientEvent": if (_current is not null) OnGre(e.Body); else OnGreBeforeMatch(e.Body); break;
            case "ClientToGremessage": if (_current is not null) OnClient(e.Body); break;
            case var k when ArenaLogReader.CourseResponseKinds.Contains(k): OnCourses(e.Body, deckSet: k.StartsWith("EventSetDeck", StringComparison.Ordinal)); break;
            default: IgnoredKinds[e.Kind] = IgnoredKinds.GetValueOrDefault(e.Kind) + 1; break;
        }
    }

    /// <summary>Matches older than this are never reported live (a first run reading old logs).</summary>
    public static readonly TimeSpan LiveWindow = TimeSpan.FromHours(6);

    /// <summary>
    /// Live records (masterplan E6) of the matches still open that started, or finished a game, since the last call:
    /// their finished games so far, <see cref="ClientMatchRecord.InProgress"/> set. Matches that started more than
    /// <see cref="LiveWindow"/> before <paramref name="now"/> are left to their final record. Call it after
    /// <see cref="TakeCompleted"/>: a match completed meanwhile is reported once, finished.
    /// </summary>
    public IReadOnlyList<ClientMatchRecord> TakeLive(DateTimeOffset now)
    {
        var live = new List<ClientMatchRecord>();
        foreach (var m in _open.Values.Where(m => m.Changed && !m.Completed).OrderBy(m => m.StartedAt))
        {
            m.Changed = false;
            if (m.StartedAt < now - LiveWindow) continue;
            var record = Build(m);
            live.Add(record with { Games = [.. record.Games.Where(g => g.Result != GameResult.Unknown)], InProgress = true });
        }
        return live;
    }

    /// <summary>Completed matches since the last call, oldest first (the live tailer).</summary>
    public IReadOnlyList<ClientMatchRecord> TakeCompleted()
    {
        var done = _completed.ToList();
        _completed.Clear();
        return done;
    }

    /// <summary>
    /// Where a re-read must start to rebuild every match still open: the oldest one's opening entry (null: none open
    /// in this log). Matches carried over from an earlier session don't pin it.
    /// </summary>
    public long? OldestOpenOffset => _open.Values.Select(m => m.Offset).Append(_pendingDeck?.Offset).Min();

    /// <summary>Each event's entry (InternalEventName → course), saved with the cursor: a re-read may start after the listing.</summary>
    public IReadOnlyDictionary<string, ArenaCourse> Courses => _courses;

    /// <summary>The saved courses; <paramref name="deckNames"/>: a cursor from before 0.1.11, which kept the deck names only.</summary>
    public void RestoreCourses(IReadOnlyDictionary<string, ArenaCourse>? courses, IReadOnlyDictionary<string, string>? deckNames = null)
    {
        foreach (var (k, v) in deckNames ?? new Dictionary<string, string>()) _courses[k] = new ArenaCourse(null, v, 0, 0, null, null);
        foreach (var (k, v) in courses ?? new Dictionary<string, ArenaCourse>()) _courses[k] = v;
    }

    /// <summary>
    /// Arena restarted (a new log). A match open in the old log may still finish in the new one (Arena reconnects to
    /// it under the same match id), so it's kept for one session, without pinning the new log's cursor; one carried
    /// over before is dropped (it never finished, so it has no result to report).
    /// </summary>
    public void NewSession()
    {
        foreach (var id in _open.Where(kv => kv.Value.Offset is null).Select(kv => kv.Key).ToList())
        {
            if (_open[id].Entries is not null) _streams.Add(Recording(_open[id], complete: false));
            _open.Remove(id);
        }
        foreach (var m in _open.Values) m.Offset = null;
        _current = null;
        _drafts?.NewSession();
    }

    /// <summary>Completed matches, oldest first. With <paramref name="includeOpen"/>, matches still open are added as incomplete records.</summary>
    public IReadOnlyList<ClientMatchRecord> Results(bool includeOpen = false) =>
        includeOpen ? [.. _completed, .. _open.Values.Where(m => !m.Completed).Select(Build)] : _completed;

    private void OnRoomState(ArenaLogEntry e)
    {
        var info = e.Body.GetProperty("matchGameRoomStateChangedEvent").GetProperty("gameRoomInfo");
        var state = info.GetProperty("stateType").GetString();
        if (!info.TryGetProperty("gameRoomConfig", out var cfg) || !cfg.TryGetProperty("matchId", out var idEl)) return;
        var matchId = idEl.GetString()!;

        if (state == "MatchGameRoomStateType_Playing")
        {
            if (_open.TryGetValue(matchId, out var existing))   // reconnect: merge, don't restart
            {
                _current = existing;
                _pendingDeck = null;
                Attach(existing, e, cfg);
                return;
            }
            var me = cfg.GetProperty("reservedPlayers").EnumerateArray()
                .FirstOrDefault(p => p.TryGetProperty("userId", out var u) && u.GetString() == e.UserId);
            if (me.ValueKind != JsonValueKind.Object) return;
            _current = _open[matchId] = new MatchState
            {
                MatchId = matchId,
                EventId = me.TryGetProperty("eventId", out var ev) ? ev.GetString() : null,
                Seat = me.GetProperty("systemSeatId").GetInt32(),
                Team = me.GetProperty("teamId").GetInt32(),
                StartedAt = Timestamp(e.Body) ?? DateTimeOffset.MinValue,
                Course = me.TryGetProperty("eventId", out var ce) && ce.GetString() is { } courseEvent ? _courses.GetValueOrDefault(courseEvent) : null,
                Offset = _pendingDeck is { Offset: { } deckAt } && _entryOffset is { } openAt ? Math.Min(deckAt, openAt) : _entryOffset,
                Main = _pendingDeck?.Main,
                Side = _pendingDeck?.Side,
                Changed = true,
            };
            _pendingDeck = null;
            if (_current.EventId is { } playing) _drafts?.Over(playing);
            if (_record)
            {
                var m0 = _current;
                m0.RecordingId = Guid.CreateVersion7(m0.StartedAt == DateTimeOffset.MinValue ? DateTimeOffset.UtcNow : m0.StartedAt);
                (m0.Entries, m0.Excluded, m0.Players) = ([], [], []);
                if (m0.EventId is { } recEvent && _courses.TryGetValue(recEvent, out var known))
                    m0.Context = new JsonObject { ["courses"] = new JsonObject { [recEvent] = JsonSerializer.SerializeToNode(known) } };
                Attach(m0, e, cfg);
            }
        }
        else if (state == "MatchGameRoomStateType_MatchCompleted" && _open.TryGetValue(matchId, out var m))
        {
            Attach(m, e, cfg);
            m.EndedAt = Timestamp(e.Body);
            if (info.TryGetProperty("finalMatchResult", out var fr) && fr.TryGetProperty("resultList", out var list))
            {
                m.FinalGames = [];
                foreach (var r in list.EnumerateArray())
                {
                    var scope = r.GetProperty("scope").GetString();
                    int? team = r.TryGetProperty("winningTeamId", out var t) ? t.GetInt32() : null;
                    if (scope == "MatchScope_Game")
                        m.FinalGames.Add((team, Str(r, "reason"), Str(r, "result")));
                    else if (scope == "MatchScope_Match") m.FinalMatchWinner = team;
                }
            }
            m.Completed = true;
            _completed.Add(Build(m));
            if (m.Entries is not null) _streams.Add(Recording(m, complete: true));
            _open.Remove(matchId);
            if (_current == m) _current = null;
        }
        else if (_open.TryGetValue(matchId, out var other)) Attach(other, e, cfg);
        else if (_record) PreMatch(e);
    }

    // ---- the recording (masterplan E8) ----------------------------------------------------------------------

    /// <summary>A non-room entry: the open match's when there is one, else held for the next match to open.</summary>
    private void Keep(ArenaLogEntry e)
    {
        if (!ArenaRecording.Allowed(e.Kind))
        {
            if (_current?.Excluded is { } excluded) excluded[e.Kind] = excluded.GetValueOrDefault(e.Kind) + 1;
            return;
        }
        if (_current?.Entries is { } entries) entries.Add(Entry(e));
        else PreMatch(e);
    }

    private void PreMatch(ArenaLogEntry e)
    {
        // A course listing replaces the one before it (the match opens with the last one Arena sent)
        if (ArenaLogReader.CourseResponseKinds.Contains(e.Kind)) _preMatch.RemoveAll(x => x.Kind == e.Kind);
        _preMatch.Add(Entry(e));
        if (_preMatch.Count > MaxPreMatch) _preMatch.RemoveAt(0);
    }

    /// <summary>A room state of a recorded match: what came before it first (a new match's opening, a reconnect's), then the state itself.</summary>
    private void Attach(MatchState m, ArenaLogEntry e, JsonElement roomConfig)
    {
        if (m.Entries is null) return;
        m.Entries.AddRange(_preMatch);
        _preMatch.Clear();
        m.Entries.Add(Entry(e));
        foreach (var p in ArenaRecording.Players(roomConfig, e.UserId))
            if (!m.Players!.Any(x => x.UserId == p.UserId)) m.Players!.Add(p);
    }

    private static ArenaRecording.Entry Entry(ArenaLogEntry e) => new(e.Direction, e.Kind, e.Time, e.Raw);

    private GameStream Recording(MatchState m, bool complete)
    {
        var kind = KindOf(m.EventId);
        var header = new GameStreamHeader
        {
            Format = ArenaRecording.Format,
            FormatVersion = ArenaRecording.FormatVersion,
            RecordingId = m.RecordingId,
            Source = "arena",
            ExternalMatchId = m.MatchId,
            ExternalEventId = kind is EventKind.Ladder or EventKind.Play ? null : m.Course?.Id,
            EventName = m.EventId,
            ClientVersion = clientVersion,
            StartedAt = m.StartedAt,
            EndedAt = m.EndedAt,
            Complete = complete,
            AllowListVersion = ArenaRecording.AllowListVersion,
            ScrubVersion = ArenaRecording.ScrubVersion,
            Excluded = m.Excluded ?? [],
            Context = m.Context,
        };
        return ArenaRecording.Build(header, m.Entries!, m.Players!);
    }

    /// <summary>GRE traffic with no match open: only a ConnectResp's deck is kept, for the match about to open.</summary>
    private void OnGreBeforeMatch(JsonElement body)
    {
        foreach (var msg in body.GetProperty("greToClientEvent").GetProperty("greToClientMessages").EnumerateArray())
            if (Str(msg, "type") == "GREMessageType_ConnectResp" &&
                msg.TryGetProperty("connectResp", out var cr) && cr.TryGetProperty("deckMessage", out var deck))
                _pendingDeck = (Count(deck, "deckCards"), Count(deck, "sideboardCards"), _entryOffset);
    }

    private void OnGre(JsonElement body)
    {
        var m = _current!;
        foreach (var msg in body.GetProperty("greToClientEvent").GetProperty("greToClientMessages").EnumerateArray())
        {
            var type = Str(msg, "type");
            if (type == "GREMessageType_ConnectResp" && m.Main is null &&
                msg.TryGetProperty("connectResp", out var cr) && cr.TryGetProperty("deckMessage", out var deck))
            {
                m.Main = Count(deck, "deckCards");
                m.Side = Count(deck, "sideboardCards");
            }
            if (!msg.TryGetProperty("gameStateMessage", out var gsm)) continue;

            if (gsm.TryGetProperty("gameInfo", out var gi))
            {
                if (gi.TryGetProperty("gameNumber", out var gn))
                {
                    var number = gn.GetInt32();
                    if (number != m.CurrentGame && m.NextMain is not null) { m.Game(number).Main = m.NextMain; m.NextMain = null; }
                    m.CurrentGame = number;
                }
                // gameInfo.results is cumulative over the match: game N's result is the Nth MatchScope_Game entry (§6.4)
                if (gi.TryGetProperty("results", out var results))
                {
                    var games = results.EnumerateArray().Where(r => Str(r, "scope") == "MatchScope_Game").ToList();
                    for (int i = 0; i < games.Count; i++)
                    {
                        var g = m.Game(i + 1);
                        if (g.Result != GameResult.Unknown) continue;
                        int? team = games[i].TryGetProperty("winningTeamId", out var t) ? t.GetInt32() : null;
                        (g.Result, g.EndReason) = Resolve(team, Str(games[i], "reason"), Str(games[i], "result"), m.Team);
                        if (g.Result != GameResult.Unknown) m.Changed = true;
                    }
                }
            }
            var game = m.Game(m.CurrentGame);
            game.Log.Accept(gsm, m.Seat);
            if (gsm.TryGetProperty("turnInfo", out var ti) && ti.TryGetProperty("turnNumber", out var tn))
            {
                var turn = tn.GetInt32();
                game.Turns = Math.Max(game.Turns, turn);
                if (turn == 1 && game.OnPlay is null && ti.TryGetProperty("activePlayer", out var ap)) game.OnPlay = ap.GetInt32() == m.Seat;
            }
            if (gsm.TryGetProperty("gameObjects", out var objs))
                foreach (var o in objs.EnumerateArray())
                {
                    if (Str(o, "type") != "GameObjectType_Card" || Str(o, "visibility") != "Visibility_Public") continue;
                    if (!o.TryGetProperty("ownerSeatId", out var owner) || owner.GetInt32() == m.Seat) continue;
                    var grp = o.GetProperty("grpId").GetInt32();
                    if (!game.OppSeen.Contains(grp)) game.OppSeen.Add(grp);
                }
        }
    }

    /// <summary>
    /// A course listing (at login, after every match, when joining an event or setting its deck): remember each event's
    /// entry. The match carries only the event's name; the entry (its id, record and deck name) comes from here, and so
    /// does the deck when Arena summarizes the match's opening message (over 50 game objects: no ConnectResp list).
    /// </summary>
    private void OnCourses(JsonElement body, bool deckSet)
    {
        IEnumerable<JsonElement> courses = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("Courses", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
            : body.ValueKind == JsonValueKind.Object && body.TryGetProperty("InternalEventName", out _) ? [body]
            : body.ValueKind == JsonValueKind.Object && body.TryGetProperty("Course", out var one) ? [one] : [];
        foreach (var course in courses)
        {
            if (Str(course, "InternalEventName") is not { } eventName) continue;
            var known = _courses.GetValueOrDefault(eventName);
            var name = course.TryGetProperty("CourseDeckSummary", out var summary) && Str(summary, "Name") is { Length: > 0 } n ? n : null;
            var hasDeck = course.TryGetProperty("CourseDeck", out var deck) && deck.ValueKind == JsonValueKind.Object;
            var main = hasDeck ? CourseCards(deck, "MainDeck") : null;
            var pool = Count(course, "CardPool");
            _courses[eventName] = new ArenaCourse(
                Str(course, "CourseId") ?? known?.Id,
                name ?? known?.DeckName,
                Int(course, "CurrentWins"), Int(course, "CurrentLosses"),
                main is { Count: > 0 } ? main : null,
                main is { Count: > 0 } ? CourseCards(deck, "Sideboard") : null,
                pool.Count > 0 ? pool : known?.Pool);
            if (deckSet) _drafts?.Over(eventName);
        }
    }

    private void OnClient(JsonElement body)
    {
        if (!body.TryGetProperty("payload", out var p)) return;
        switch (Str(p, "type"))
        {
            case "ClientMessageType_MulliganResp":
                if (p.TryGetProperty("mulliganResp", out var r) && Str(r, "decision") == "MulliganOption_Mulligan")
                    _current!.Game(_current.CurrentGame).Mulligans++;
                break;
            // Between games of a Bo3 (§6.4): the deck I submit after sideboarding, the whole list, for the next game
            case "ClientMessageType_SubmitDeckResp":
                if (p.TryGetProperty("submitDeckResp", out var sd) && sd.TryGetProperty("deck", out var deck))
                    _current!.NextMain = Count(deck, "deckCards");
                break;
        }
    }

    /// <summary>What a game's submitted deck changed from game 1's (qty: + in, − out); null when unknown.</summary>
    private List<CardRef>? Changes(MatchState m, GameState g)
    {
        if (g.Number < 2 || g.Main is null || m.Main is null) return null;
        return [.. m.Main.Keys.Union(g.Main.Keys).Order()
            .Select(id => (id, delta: g.Main.GetValueOrDefault(id) - m.Main.GetValueOrDefault(id)))
            .Where(x => x.delta != 0)
            .Select(x => Ref(x.id, x.delta))];
    }

    private ClientMatchRecord Build(MatchState m)
    {
        if (m.FinalGames is not null)
            for (int i = 0; i < m.FinalGames.Count; i++)
            {
                var (team, reason, result) = m.FinalGames[i];
                var g = m.Game(i + 1);
                (g.Result, g.EndReason) = Resolve(team, reason, result, m.Team);
            }

        var games = m.Games.Values.Select(g => new GameRecord(
            g.Number, g.Result, g.EndReason, g.OnPlay, g.Mulligans, g.Turns == 0 ? null : g.Turns,
            [.. g.OppSeen.Select(id => Ref(id, 1)).Where(c => Cards?.Get(c.ArenaId!.Value) is not { IsToken: true })],
            Changes(m, g), g.Log.Build(id => Ref(id, 1))).WithFacts()).ToList();

        // The deck: the match's own (ConnectResp), else the course's (Arena summarized the opening message)
        var (deckMain, deckSide) = m.Main is not null ? (m.Main, m.Side) : (m.Course?.Main, m.Course?.Side);
        // Limited: the sideboard is the rest of the pool (Arena's own can miss cards); basics aren't pool cards
        var pool = m.Course?.Pool ?? (m.EventId is not null ? _courses.GetValueOrDefault(m.EventId)?.Pool : null);
        if (deckMain is not null && pool is { Count: > 0 } && KindOf(m.EventId) is EventKind.Draft or EventKind.Sealed)
            deckSide = PoolRest(pool, deckMain);
        DeckList? deck = null;
        if (deckMain is not null)
        {
            var main = deckMain.Select(kv => Ref(kv.Key, kv.Value)).ToList();
            var side = (deckSide ?? []).Select(kv => Ref(kv.Key, kv.Value)).ToList();
            // The deck's colours: its non-land main-deck cards' (WUBRG order)
            var colors = string.Concat("WUBRG".Where(letter => deckMain.Keys
                .Select(id => Cards?.Get(id))
                .Any(c => c is { IsLand: false } && c.Colors.Contains(letter))));
            var name = m.Course?.DeckName ?? (m.EventId is not null ? _courses.GetValueOrDefault(m.EventId)?.DeckName : null);
            deck = new DeckList(name, main, side, [], DeckFingerprint.Compute(main), Cards is null ? null : colors);
        }

        // An event (not a queue): the entry's course id groups its matches on every device; the round is its record + 1
        var kind = KindOf(m.EventId);
        var entry = kind is EventKind.Ladder or EventKind.Play ? null : m.Course;

        var oppColors = string.Concat("WUBRG".Where(letter => games
            .SelectMany(g => g.OppCardsSeen)
            .Select(c => Cards?.Get(c.ArenaId!.Value))
            .Any(c => c is { IsLand: false } && c.Colors.Contains(letter))));

        MatchOutcome? outcome = m.FinalMatchWinner switch
        {
            null => null,
            var t when t == m.Team => MatchOutcome.Win,
            _ => MatchOutcome.Loss,
        };
        bool certain = m.Completed && m.FinalGames is not null && games.All(g => g.Result != GameResult.Unknown);

        return new ClientMatchRecord(
            ClientMatchRecord.CurrentSchema, "arena", "arena-log", clientVersion,
            m.MatchId, null, entry?.Id, kind, m.EventId, null, entry?.Id is null ? null : entry.Wins + entry.Losses + 1,
            m.StartedAt, m.EndedAt, deck, games,
            new OpponentInfo(oppColors.Length > 0 ? oppColors : null, []),
            null, games.Count == 0 && m.Completed ? SpecialResult.ConcededBeforeGame1 : null, outcome,
            new Completeness(m.EventId is not null, deck is not null, games.Count > 0 && games.All(g => g.OnPlay is not null),
                             games.Any(g => g.OppCardsSeen.Count > 0), certain));
    }

    private CardRef Ref(int grpId, int qty) => new(Cards?.Get(grpId)?.Name, qty, grpId, null, null);

    private static (GameResult, GameEndReason?) Resolve(int? winningTeam, string? reason, string? result, int myTeam)
    {
        var end = reason switch
        {
            "ResultReason_Game" => GameEndReason.Game,
            "ResultReason_Concede" => GameEndReason.Concede,
            "ResultReason_Draw" => GameEndReason.Draw,
            null => (GameEndReason?)null,
            _ => GameEndReason.Unknown,       // not seen yet (timeouts, disconnects): counted, never guessed
        };
        if (result == "ResultType_Draw" || end == GameEndReason.Draw) return (GameResult.Draw, end);
        if (winningTeam is null) return (GameResult.Unknown, end);
        return (winningTeam == myTeam ? GameResult.Win : GameResult.Loss, end);
    }

    /// <summary>
    /// Event kind from Arena's event id (§12.5): <c>*_Ladder</c>, <c>*Draft_*</c>, <c>*Sealed*</c>, and the casual queues
    /// (Open Play): <c>Play</c> / <c>Play_*</c> (Standard, Brawl), <c>*_Play</c> (Historic, Explorer, Timeless,
    /// Traditional_Explorer…), <c>Constructed_BestOf*</c> (Traditional Play) and <c>DirectGame</c> (a challenge).
    /// </summary>
    public static EventKind KindOf(string? eventId) => eventId switch
    {
        null => EventKind.Unknown,
        _ when eventId.EndsWith("_Ladder", StringComparison.Ordinal) || eventId == "Ladder" => EventKind.Ladder,
        _ when eventId.Contains("Draft", StringComparison.Ordinal) => EventKind.Draft,
        _ when eventId.Contains("Sealed", StringComparison.Ordinal) => EventKind.Sealed,
        _ when eventId.StartsWith("Play", StringComparison.Ordinal) || eventId.EndsWith("_Play", StringComparison.Ordinal)
               || eventId.StartsWith("Constructed_BestOf", StringComparison.Ordinal) || eventId == "DirectGame" => EventKind.Play,
        _ => EventKind.Unknown,
    };

    private static Dictionary<int, int> Count(JsonElement deck, string prop)
    {
        var d = new Dictionary<int, int>();
        if (deck.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var x in arr.EnumerateArray())
                if (x.TryGetInt32(out var id)) d[id] = d.GetValueOrDefault(id) + 1;
        return d;
    }

    /// <summary>The pool's cards not in the main deck (grpId → qty); main cards outside the pool (basics) are ignored.</summary>
    internal static Dictionary<int, int> PoolRest(Dictionary<int, int> pool, Dictionary<int, int> main) =>
        pool.Select(kv => (kv.Key, Qty: kv.Value - main.GetValueOrDefault(kv.Key)))
            .Where(x => x.Qty > 0)
            .ToDictionary(x => x.Key, x => x.Qty);

    /// <summary>A course deck's cards (<c>[{cardId, quantity}]</c>) as grpId → qty.</summary>
    private static Dictionary<int, int> CourseCards(JsonElement deck, string prop)
    {
        var d = new Dictionary<int, int>();
        if (deck.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var x in arr.EnumerateArray())
                if (x.TryGetProperty("cardId", out var id) && id.TryGetInt32(out var grp))
                    d[grp] = d.GetValueOrDefault(grp) + (Int(x, "quantity") is > 0 and var q ? q : 1);
        return d;
    }

    private static int Int(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static DateTimeOffset? Timestamp(JsonElement body) =>
        body.TryGetProperty("timestamp", out var t) && long.TryParse(t.GetString(), out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
