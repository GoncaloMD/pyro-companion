// Pyro Companion's MTGO agent (architecture §7.1): a separate process the App starts and stops. It attaches to a
// running, signed-in MTGO (never launches it, never signs in) and SUBSCRIBES to two of the SDK's hooks (Harmony patches
// inside MTGO). MTGO's own signals drive its reads: when one of my games sends its first state it finds that game's
// match in my joined leagues, tournaments or open play and reads, once per match, its ids, the event, the round and
// the registered deck; when a game's status changes (MTGO's own event, no patch) it lets finished games go and asks
// the match whether it's over. Outside my matches it reads nothing from MTGO. Without the gameplay hook it POLLS
// instead: leagues and events every 5 seconds.
//
// Its patches (5 in all): the SDK's sideboarding hook (1 patch, 0.1.10, on MTGO's sideboarding screen's SubmitDeck:
// MTGO sends the deck I submit to its server and keeps no copy, recorded 2026-12-04), and the SDK's gameplay hook
// (4 patches, game log v2, ledger docs/game-replay-viewer-proposal.md §4: a postfix on HandleGamePlayStatus, the
// method that applies each server game-state message, and three prefixes on game creation). A guard checks the SDK's
// own patch counter (a local count) every 5 s and exits with code 3 if more patches appear than ours. It removes its patches when
// it stops. It stops reading while MTGO's window doesn't respond (the hang of §12.7), and exits with 0 when MTGO closes.
//
// During my games (E6, game log v2) it reads the board once per state message MTGO applies: the SDK hands each
// message's cards and players over in one captured batch (no reads of our own), and a "board" message goes out when
// something changed: the whole board on each new turn, otherwise the cards that changed. It subscribes only the
// game's zone, card and player events: the SDK's action and log-line events would each add a patch of their own
// (GameAction.Execute, LoggableChatChannel.SendMessage), and the game log file already has the lines. The opponent's
// hand and both libraries are counts only. If the gameplay hook can't be installed it falls back to a light poll: a
// fingerprint (life and zone counts) every second, and the board read only when it changed.
//
// Output: one JSON line per message (Companion.Contracts.AgentMessage) on standard output, read by the App. Results
// aren't read here: the history file decides them (§7.5).
//
// When one of my games starts it sends that game's deck (a "game_deck" message): the deck I submitted while
// sideboarding before it (held from the hook), else, for game 1, the match's deck for sideboarding (the joined deck).

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Companion.Contracts;
using MTGOSDK.API;
using MTGOSDK.API.Collection;
using MTGOSDK.API.Play;
using MTGOSDK.API.Play.Games;
using MTGOSDK.API.Play.Games.Processors;
using MTGOSDK.API.Play.Games.Processors.Events;
using MTGOSDK.API.Play.Games.Processors.Snapshots;
using MTGOSDK.API.Play.Leagues;
using MTGOSDK.API.Play.Tournaments;
using MTGOSDK.Core.Reflection;
using MTGOSDK.Core.Remoting;

const int GuardTripped = 3;
const int GameplayPatches = 4;        // HandleGamePlayStatus + CreateGameFromFlsMatchGameStartedMessage on 3 match states
var tick = TimeSpan.FromSeconds(1);   // the fallback board poll's pace
var passEvery = 5;                    // ticks: a full pass over leagues and events every 5 s
var refreshJoinedEvery = 12;   // passes: re-read the joined events' list (the SDK caches it, §12.7)
var version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "dev";
Console.OutputEncoding = System.Text.Encoding.UTF8;
var sent = new Dictionary<int, string>();
var decks = new Dictionary<int, AgentDeck?>();   // read once per match: deck reads are the heaviest (§12.7)
var known = new Dictionary<int, AgentMatch>();     // read once per match: its event, name, format, round and token don't change
var active = new Dictionary<int, Match>();         // the matches I'm in, from the last full pass
var watched = new Dictionary<int, Watched>();      // matches reported and not yet complete
var ended = new HashSet<int>();                    // matches announced complete (a league may list one a moment longer)
var games = new ConcurrentDictionary<Game, GameWatch>(ReferenceEqualityComparer.Instance);   // hooked games
var polled = new Dictionary<int, PollWatch>();     // by game id: the fallback poll's games
var reportedOnce = new HashSet<int>();             // matches whose first sighting was logged (diagnostics, 2026-12-04)
var playerMissing = new HashSet<int>();            // games where I wasn't found among the players (logged once)
var submitted = new ConcurrentDictionary<int, AgentDeck>();   // by match: the deck last submitted, for its next game
var allowedPatches = 0;                            // our patches, once installed
string? me = null;
var jobs = new ConcurrentQueue<(string What, Action Run)>();   // reads asked for by MTGO's own signals
var wake = new SemaphoreSlim(0);
var endChecks = new Dictionary<int, DateTime>();   // by match: until when to ask whether it's over (between its games)
var sweepAt = DateTime.MinValue;                    // the safety sweep's next time
string? shown = null;                                // the status last sent
var clockHook = 0;                                   // the round clock's hooks: 0 not tried, 1 installed, -1 not installed
var clockEvents = new Dictionary<int, Tournament>(); // tournaments whose round clock is followed (mine, until finished)
var clockPollAt = DateTime.MinValue;                 // during a round: the next look at its matches remaining
var clocks = new Dictionary<int, string>();          // by tournament: the clock last logged
var sentClocks = new Dictionary<int, AgentClock>();  // by tournament: the clock last sent (the count's updates reuse it)


Send(new AgentMessage(AgentMessage.Status, State: "waiting", Detail: "Waiting for MTGO."));
if (!await Client.WaitForMTGOProcess(TimeSpan.FromMinutes(2))) return 0;   // the App starts us only when MTGO runs
using var client = new Client(new ClientOptions());                         // attach; never launches or signs in
await client.WaitForUserLogin(TimeSpan.FromHours(12));
await client.WaitForClientReady();
me = Safe(() => client.CurrentUser.Name);
Send(new AgentMessage(AgentMessage.Hello, AgentVersion: version, MtgoVersion: Client.Version.ToString(), ScreenName: me));
HookSideboarding();
var gameplay = HookGameplay();
AppDomain.CurrentDomain.ProcessExit += (_, _) => Unhook();

var exit = gameplay ? await RunHooked() : await RunPolled();
Unhook();
if (exit == 0) Send(new AgentMessage(AgentMessage.Status, State: "stopped", Detail: "MTGO closed."));
return exit;

// With the gameplay hook installed, MTGO's own signals drive every read: a game's first state (the hook's new game)
// finds its match and reads the match's details and deck once; the game's status event (MTGO's own .NET event, no
// patch) says when it ends, and only then is the match asked whether it's over, every 5 s until its next game starts
// or for 3 min at most. A safety sweep (games' status, matches' end) runs once a minute, only while a match is in
// play. Outside matches nothing is read from MTGO. Each read job runs here, on this thread, never on the SDK's
// callback queue (one queue for every signal: a slow handler would hold up the game states behind it).
async Task<int> RunHooked()
{
    var sweepEvery = TimeSpan.FromMinutes(1);
    Show("watching");
    // A tournament of mine already running (the companion restarted mid-event): its clock is followed from now,
    // not from my next match
    Queue("round clock", FollowJoinedTournaments);
    while (!RemoteClient.IsDisposed)
    {
        await wake.WaitAsync(tick * passEvery);
        if (Tripped()) return GuardTripped;
        var sweep = DateTime.UtcNow >= sweepAt && (watched.Count > 0 || !games.IsEmpty);
        // A followed tournament's matches remaining: MTGO sends no signal as tables finish, so it's read every 30 s
        // while one of mine is in a round (a count of names, never sent; nothing outside a round). Only that list:
        // the rest of the clock comes with MTGO's own signals. Paused while I'm in a game (the count matters between
        // games; a game's end asks again at once)
        if (clockEvents.Count > 0 && DateTime.UtcNow >= clockPollAt && !games.Values.Any(g => g.Playing))
        {
            clockPollAt = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            foreach (var (id, t) in clockEvents.ToList())
                if (sentClocks.TryGetValue(id, out var last) && last.State == nameof(TournamentState.RoundInProgress))
                    Queue("round clock", () => ReadRemaining(t, id));
        }
        if (jobs.IsEmpty && endChecks.Count == 0 && !sweep) continue;
        if (!MtgoResponding())
        {
            Show("paused", "MTGO isn't responding: not reading it.");
            continue;
        }
        Show("watching");
        while (jobs.TryDequeue(out var job)) Try(job.What, job.Run);
        if (endChecks.Count > 0 || sweep)
        {
            Try("games", ForgetFinishedGames);
            Try("ended", CheckEnded);
        }
        if (sweep) sweepAt = DateTime.UtcNow + sweepEvery;
    }
    return 0;
}

// Without the hook: the pass over leagues and events every 5 s, the board polled every second during my games
async Task<int> RunPolled()
{
    var pass = 0;
    var ticks = 0;
    while (!RemoteClient.IsDisposed)
    {
        if (Tripped()) return GuardTripped;
        if (!MtgoResponding())
        {
            Show("paused", "MTGO isn't responding: not reading it.");
            await Task.Delay(tick * passEvery);
            continue;
        }
        if (ticks++ % passEvery != 0)
        {
            Try("board poll", PollBoards);
            await Task.Delay(tick);
            continue;
        }
        if (pass++ % refreshJoinedEvery == 0) ForgetJoinedEvents();
        Show("watching");
        active.Clear();
        Try("leagues", () =>
        {
            foreach (var league in LeagueManager.OpenLeagues)
                if (league.ActiveMatch is { } m) ReportLeague(m, league);
        });
        Try("events", () =>
        {
            foreach (var ev in EventManager.JoinedEvents)
            {
                switch ((object)ev)
                {
                    case Tournament t when t.ActiveMatch is { } m:
                        ReportTournament(m, t);
                        break;
                    // Every open-play match I've joined, until it's over. MTGO never sets GameStarted on one while its games
                    // run (recorded 2026-12-04: "Joined, EventUnderway, Connected"), so waiting for that flag missed them
                    case Match m when Safe(() => (m.State & MatchState.Joined) != 0 && !m.IsComplete):
                        ReportOpenPlay(m);
                        break;
                }
            }
        });
        Try("ended", ReadEnded);
        Try("board poll", PollBoards);
        await Task.Delay(tick);
    }
    return 0;
}

bool Tripped()
{
    if (HookCount() is not { } patches || patches <= allowedPatches) return false;
    Send(new AgentMessage(AgentMessage.Log, Detail: $"stopping: the SDK reports {patches} patches inside MTGO, {allowedPatches} expected"));
    return true;
}

void Show(string state, string? detail = null)
{
    if (shown == state) return;
    shown = state;
    Send(new AgentMessage(AgentMessage.Status, State: state, Detail: detail));
}

void Queue(string what, Action run)
{
    jobs.Enqueue((what, run));
    wake.Release();
}

// ---------------------------------------------------------------------------------------------------------------

// The one patch: the SDK's hook on MTGO's sideboarding screen's SubmitDeck. Installed only into an MTGO nobody else
// patched (the guard then stops us, as before). A failure leaves the add-on as it was: no sideboarding, nothing else lost.
void HookSideboarding()
{
    if (HookCount() is not 0) return;
    try
    {
        Match.DeckForSideboardingChanged += (Action<Match, Deck>)OnSideboardSubmitted;
        allowedPatches = Math.Max(1, HookCount() ?? 1);
        Send(new AgentMessage(AgentMessage.Log, Detail: $"sideboarding hook installed ({allowedPatches} patch)"));
    }
    catch (Exception e)
    {
        Send(new AgentMessage(AgentMessage.Log, Detail: $"sideboarding hook failed: {e.GetType().Name}"));
        Unhook();
    }
}

void Unhook()
{
    try { if (RemoteClient.IsInitialized) Match.DeckForSideboardingChanged.Clear(); }
    catch (Exception) { }
    UnhookGameplay();
    UnhookClock();
}

// The SDK's gameplay hook (game log v2): installed only into an MTGO holding our patches alone. On failure the board
// is polled instead (PollBoards) and nothing else is lost.
bool HookGameplay()
{
    var before = HookCount();
    if (before != allowedPatches)
    {
        Send(new AgentMessage(AgentMessage.Log, Detail: $"gameplay hook not installed: {before?.ToString() ?? "unknown"} patches in MTGO, {allowedPatches} expected; polling the board instead"));
        return false;
    }
    try
    {
        GameProcessor.OnNewGame += OnNewGame;
        GameProcessor.EnsureHookInitialized();
        allowedPatches += GameplayPatches;
        Send(new AgentMessage(AgentMessage.Log, Detail: $"gameplay hook installed ({HookCount()?.ToString() ?? "unknown"} patches in MTGO, {allowedPatches} expected)"));
        return true;
    }
    catch (Exception e)
    {
        Send(new AgentMessage(AgentMessage.Log, Detail: $"gameplay hook failed: {e.GetType().Name}; polling the board instead"));
        UnhookGameplay();
        return false;
    }
}

// The SDK keeps the gameplay patches in private statics with no public way to remove them: cleared by name (best
// effort; MTGO drops them anyway when the SDK's connection closes)
void UnhookGameplay()
{
    try
    {
        GameProcessor.OnNewGame -= OnNewGame;
        foreach (var (game, watch) in games) { watch.Dispose(); Safe(() => { game.ClearEvents(); return 0; }); }
        games.Clear();
        if (!RemoteClient.IsInitialized) return;
        const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        var hooks = new List<object?> { typeof(GameProcessor).GetField("s_handleGamePlayStatus", Static)?.GetValue(null) };
        if (typeof(GameProcessor).GetField("s_gameOpeningHooks", Static)?.GetValue(null) is Array opening) hooks.AddRange(opening.Cast<object?>());
        foreach (var hook in hooks) hook?.GetType().GetMethod("Clear", Type.EmptyTypes)?.Invoke(hook, null);
    }
    catch (Exception) { }
}

// A game whose state MTGO started applying (the hook's thread: subscribe and return; the reads happen per message)
void OnNewGame(Game game)
{
    try
    {
        // My game's first read (on the SDK's side): its match, details, deck and end are read on the main loop
        var watch = new GameWatch(game, me, Send, (matchId, m, gameId) => Queue("game start", () => Started(game, matchId, m, gameId)));
        game.OnZoneChanged += e => watch.Saw(e, e.Moved);
        game.OnCardChanged += e => watch.Saw(e);
        game.OnPlayerChanged += e => watch.Saw(e);
        // Library cards shown to me (a look): read from the same captured state, no patch of its own (the SDK's
        // RevealedZoneProcessor works on the gameplay hook's snapshot)
        game.OnRevealedCards += e => watch.Saw(e);
        GameProcessor.ForGame(game).Ready();
        games[game] = watch;
    }
    catch (Exception e) when (e is not OutOfMemoryException)
    {
        Send(new AgentMessage(AgentMessage.Log, Detail: $"new game: {e.GetType().Name}"));
    }
}

// One of my games, first seen by its board: its match (found and read on its first game only), its deck
// (sideboarding), and its end (MTGO's own status event: a subscription, no patch)
void Started(Game game, int matchId, Match m, int gameId)
{
    endChecks.Remove(matchId);
    Try("match", () => Locate(m, matchId));
    Try("game deck", () => ReadGameDeck(matchId, m, gameId));
    Try("game status", () => game.GameStatusChanged += new MTGOSDK.API.Events.GameStatusEventCallback(_ => Queue("game end", ForgetFinishedGames)));
}


// The matches waiting for their end: asked whether they're over (ReadEnded), let go once over, once their next game
// started, or after their 3 min
void CheckEnded()
{
    var now = DateTime.UtcNow;
    foreach (var (id, until) in endChecks.ToList())
    {
        if (games.Values.Any(w => w.Playing && w.Ids?.MatchId == id)) endChecks.Remove(id);
        else if (now > until)
        {
            endChecks.Remove(id);
            // Not over after 3 min and no next game: its status, so a missed end can be explained (2026-12-19)
            if (watched.TryGetValue(id, out var w))
                Send(new AgentMessage(AgentMessage.Log, Detail: $"match {id}: no next game after 3 min, status {Safe(() => (MatchState?)w.Match.State)?.ToString() ?? "unreadable"}"));
        }
    }
    ReadEnded();
    foreach (var id in endChecks.Keys.ToList())
        if (!watched.ContainsKey(id)) endChecks.Remove(id);
}

// A match's event: its league or tournament (the one whose active match it is), else open play. The joined events'
// list is cached by the SDK (§12.7): read again once when the match isn't in it.
void Locate(Match m, int id)
{
    if (known.ContainsKey(id))
    {
        Report(m, "", () => default, () => null);
        return;
    }
    if (Find() || (Refresh() && Find())) return;
    ReportOpenPlay(m);

    bool Refresh() { ForgetJoinedEvents(); return true; }
    bool Find()
    {
        foreach (var league in LeagueManager.OpenLeagues)
            if (Safe(() => league.ActiveMatch?.Id) == id) { ReportLeague(m, league); return true; }
        foreach (var ev in EventManager.JoinedEvents)
        {
            switch ((object)ev)
            {
                case Tournament t when Safe(() => t.ActiveMatch?.Id) == id:
                    ReportTournament(m, t);
                    return true;
                case Match em when Safe(() => em.Id) == id:
                    ReportOpenPlay(m);
                    return true;
            }
        }
        return false;
    }
}

void ReportLeague(Match m, League league) =>
    Report(m, "League", () => (Safe(() => (int?)league.CourseId), Safe(() => league.Name), Safe(() => league.Format.Code),
           Safe(() => (int?)league.MatchNumber)), () => league.ActiveDeck);

void ReportTournament(Match m, Tournament t)
{
    Report(m, "Tournament", () => (Safe(() => (int?)t.Id), Safe(() => t.Description), Safe(() => t.Format.Code),
           Safe(() => (int?)t.RoundNumber)), () => t.RegisteredDeck);
    Try("round clock", () => WatchClock(t));
}

// ---- The round clock (docs/mtgo-round-clock-plan.md in the ledger: logged, and sent to the App for the ledger) ---------------------------
// A tournament of mine, once seen: its state and round are followed through MTGO's own signals (the SDK's hooks on
// the tournament model's OnTournamentStateChanged / OnCurrentRoundChanged), read once per change. No polling.
// Once, at start: the tournaments I'm in that haven't finished
void FollowJoinedTournaments()
{
    ForgetJoinedEvents();
    foreach (var ev in EventManager.JoinedEvents)
        if ((object)ev is Tournament t && Safe(() => (TournamentState?)t.State) is { } state
            && state is not (TournamentState.NotSet or TournamentState.Finished))
            Try("round clock", () => WatchClock(t));
}

void WatchClock(Tournament t)
{
    if (Safe(() => (int?)t.Id) is not { } id || !clockEvents.TryAdd(id, t)) return;
    HookClock();
    ReadClock(t, "found");
}

// The two hooks, installed once, only into an MTGO holding our patches alone (the guard counts them from then on)
void HookClock()
{
    if (clockHook != 0) return;
    var before = HookCount();
    if (before != allowedPatches)
    {
        clockHook = -1;
        Send(new AgentMessage(AgentMessage.Log, Detail: $"round clock hooks not installed: {before?.ToString() ?? "unknown"} patches in MTGO, {allowedPatches} expected"));
        return;
    }
    try
    {
        Tournament.StateChanged += (Action<Tournament, TournamentState>)OnTournamentChanged;
        Tournament.RoundChanged += (Action<Tournament, TournamentRound>)OnTournamentChanged;
        Tournament.StateChanged.EnsureInitialize();
        Tournament.RoundChanged.EnsureInitialize();
        var after = HookCount();
        allowedPatches = after ?? allowedPatches + 2;
        clockHook = 1;
        Send(new AgentMessage(AgentMessage.Log, Detail: $"round clock hooks installed ({after?.ToString() ?? "unknown"} patches in MTGO, {allowedPatches} expected)"));
    }
    catch (Exception e) when (e is not OutOfMemoryException)
    {
        clockHook = -1;
        Send(new AgentMessage(AgentMessage.Log, Detail: $"round clock hooks failed: {e.GetType().Name}"));
        UnhookClock();
    }
}

void UnhookClock()
{
    try
    {
        if (!RemoteClient.IsInitialized) return;
        Tournament.StateChanged.Clear();
        Tournament.RoundChanged.Clear();
    }
    catch (Exception) { }
}

// The SDK's callback thread: only the tournaments followed, read on the main loop
void OnTournamentChanged<T>(Tournament t, T change)
{
    try
    {
        if (Safe(() => (int?)t.Id) is { } id && clockEvents.ContainsKey(id))
            Queue("round clock", () => ReadClock(t, $"{typeof(T).Name}: {change}"));
    }
    catch (Exception e) when (e is not OutOfMemoryException) { }
}

// The clock now: logged when it changed. During a round RoundEndTime is the latest the next round starts; between
// rounds, the next round's start (MTGO's own time, converted to this machine's clock by the SDK)
void ReadClock(Tournament t, string why)
{
    if (Safe(() => (int?)t.Id) is not { } id) return;
    var state = Safe(() => (TournamentState?)t.State);
    var round = Safe(() => (int?)t.RoundNumber);
    var total = Safe(() => (int?)t.TotalRounds);
    var playoffs = Safe(() => (bool?)t.HasPlayoffs);
    var ends = Safe(() => (DateTime?)t.RoundEndTime);
    var left = Safe(() => (TimeSpan?)t.TimeRemaining);
    var endsUtc = ends is { } e ? (e.Kind == DateTimeKind.Utc ? e : e.ToUniversalTime()) : (DateTime?)null;
    // During a round: its start (the end MTGO computes is the start + the round's length) and the tables still playing
    DateTime? startedUtc = null;
    int? remaining = null;
    if (state == TournamentState.RoundInProgress)
    {
        if (endsUtc is { } end && Safe(() => (TimeSpan?)t.TotalRoundDuration) is { } length) startedUtc = end - length;
        remaining = MatchesRemaining(t, id, round);
    }
    var key = $"{state}|{round}|{endsUtc:yyyy-MM-ddTHH:mm:ss}|{remaining}";
    if (state == TournamentState.Finished) clockEvents.Remove(id);
    if (clocks.TryGetValue(id, out var last) && last == key) return;
    clocks[id] = key;
    var inMin = endsUtc is { } u ? $"{(u - DateTime.UtcNow).TotalMinutes:F1} min" : "?";
    Send(new AgentMessage(AgentMessage.Log, Detail:
        $"round clock: event {id} ({Safe(() => t.Description)}): {state}, round {round}/{total}{(playoffs == true ? " + playoffs" : "")}, " +
        $"ends {endsUtc:yyyy-MM-dd HH:mm:ss}Z (in {inMin}, kind {ends?.Kind}), started {startedUtc:HH:mm:ss}Z, matches remaining {remaining?.ToString() ?? "?"}, " +
        $"MTGO time remaining {left} [{why}]"));
    // To the App, which forwards it to the ledger (the event page's countdown)
    SendClock(new AgentClock(id, Safe(() => t.Description), round, total, playoffs == true, state?.ToString(), endsUtc,
        DateTime.UtcNow, startedUtc, remaining));
}

// The 30 s look during a round: the matches remaining alone, sent with the rest of the clock as last sent
void ReadRemaining(Tournament t, int id)
{
    if (!sentClocks.TryGetValue(id, out var last) || last.State != nameof(TournamentState.RoundInProgress)) return;
    if (MatchesRemaining(t, id, last.Round) is not { } remaining || remaining == last.MatchesRemaining) return;
    var clock = last with { MatchesRemaining = remaining, At = DateTime.UtcNow };
    SendClock(clock);
}

void SendClock(AgentClock clock)
{
    sentClocks[clock.EventId] = clock;
    if (clock.State == nameof(TournamentState.Finished)) sentClocks.Remove(clock.EventId);
    Send(new AgentMessage(AgentMessage.ClockKind, Clock: clock));
}

// The round's matches still being played (mine included), from the names of the players in one: a count only.
// Also a timed event's own word that my match is over: I'm not among those players. Only for my match of this round
// with no game of it being played (a concede between games, 2026-12-19)
int? MatchesRemaining(Tournament t, int id, int? round)
{
    var playing = Safe(() => t.CurrentRound?.PlayerNamesWithMatchesInProgress.ToList());
    if (playing is null) return null;
    if (me is not null && playing.Count > 0 && !playing.Contains(me, StringComparer.OrdinalIgnoreCase))
        foreach (var (mid, w) in watched.ToList())
            if (w.Last.EventType == "Tournament" && w.Last.EventId == id && w.Last.Round == round
                && !games.Values.Any(g => g.Playing && g.Ids?.MatchId == mid))
            {
                Send(new AgentMessage(AgentMessage.Log, Detail: $"match {mid} over (round clock: no longer playing, status {Safe(() => (MatchState?)w.Match.State)})"));
                EndMatch(mid, w, true);
            }
    return (playing.Count + 1) / 2;
}

void ReportOpenPlay(Match m) => Report(m, "Match", () => (null, null, Safe(() => m.Format.Code), null), () => m.RegisteredDeck);

// Finished games let go (their hooks' work for them ends), with their reading times for the stress test; games not
// mine (ignored) too
void ForgetFinishedGames()
{
    foreach (var (game, watch) in games)
    {
        // Invalid: unreadable (MTGO dropped the game)
        if (!watch.Ignored && Safe(() => game.Status) is not (GameStatus.Finished or GameStatus.Invalid)) continue;
        games.TryRemove(game, out _);
        watch.Dispose();
        Safe(() => { game.ClearEvents(); return 0; });
        if (watch.Ignored) continue;
        Send(new AgentMessage(AgentMessage.Log, Detail: watch.Stats()));
        clockPollAt = DateTime.MinValue;   // the round's matches remaining, paused during the game, read again now
        // Its match is asked whether it's over, every 5 s until its next game starts (CheckEnded), 3 min at most
        if (watch.Ids is { } ids && watched.ContainsKey(ids.MatchId)) endChecks[ids.MatchId] = DateTime.UtcNow + TimeSpan.FromMinutes(3);
    }
}

// Called by the hook as I submit my deck while sideboarding (MTGO's thread waits: read it and go). Held for the
// match's next game; a later submit before that game replaces it.
void OnSideboardSubmitted(Match m, Deck deck)
{
    try
    {
        var id = m.Id;
        if (ReadDeck(() => deck) is not { } read) return;
        submitted[id] = read;
        Send(new AgentMessage(AgentMessage.Log, Detail: $"sideboarding: match {id}: submitted {read.Main.Sum(c => c.Qty)} main cards"));
    }
    catch (Exception e) when (e is not OutOfMemoryException)
    {
        Send(new AgentMessage(AgentMessage.Log, Detail: $"sideboarding: {e.GetType().Name}"));
    }
}

// A match's details are read on its first sighting only (later passes read just the event's active match)
void Report(Match m, string type, Func<(int? Event, string? Name, string? Format, int? Round)> info, Func<Deck?> deck)
{
    var id = m.Id;
    if (!active.ContainsKey(id) && !reportedOnce.Contains(id) && reportedOnce.Add(id))
        Send(new AgentMessage(AgentMessage.Log, Detail: $"match {id} ({type}) seen: {Safe(() => m.State.ToString())}"));
    active[id] = m;
    if (ended.Contains(id)) return;
    if (!known.TryGetValue(id, out var match))
    {
        if (!decks.TryGetValue(id, out var d)) decks[id] = d = ReadDeck(deck);
        var (eventId, name, format, round) = info();
        // Open play rooms are named by their creator: never sent (§7.3.1)
        match = new AgentMatch(id, Safe(() => m.Token.ToString()), type, eventId, type == "Match" ? null : name, format, round, d);
        if (match.Token is not null) known[id] = match;   // an unread token is read again next pass
    }
    watched[id] = new Watched(m, match);
    var line = new AgentMessage(AgentMessage.MatchKind, Match: match).ToLine();
    if (sent.TryGetValue(id, out var last) && last == line) return;
    sent[id] = line;
    Console.WriteLine(line);
}

// A match I'm in that MTGO now calls complete: one "ended" message, so the file source sends it at once instead of
// waiting for its log to go quiet. A match whose state can't be read three passes running is let go, unannounced.
// Complete = MTGO's MatchCompleted flag, alone: the SDK's IsComplete also wants GameClosed (the game window closed),
// so a match conceded between games read as not complete while its window stayed open (2026-12-19; the SDK's own
// standings count a result on MatchCompleted alone)
void ReadEnded()
{
    foreach (var (id, w) in watched.ToList())
    {
        var state = Safe(() => (MatchState?)w.Match.State);
        var complete = state is { } st && st != MatchState.Invalid
            ? st.HasFlag(MatchState.MatchCompleted) || Safe(() => (bool?)w.Match.IsComplete) == true
            : Safe(() => (bool?)w.Match.IsComplete);
        if (complete is null && ++w.Fails < 3) continue;
        if (complete == false) continue;
        if (complete == true) Send(new AgentMessage(AgentMessage.Log, Detail: $"match {id} over (status {state})"));
        EndMatch(id, w, complete == true);
    }
}

// A match let go: announced as ended when it is (the file source closes it at once)
void EndMatch(int id, Watched w, bool over)
{
    watched.Remove(id);
    known.Remove(id);
    submitted.TryRemove(id, out _);
    endChecks.Remove(id);
    if (!over) return;
    ended.Add(id);
    var line = new AgentMessage(AgentMessage.MatchKind, Match: w.Last with { Ended = true }).ToLine();
    sent[id] = line;
    Console.WriteLine(line);
}

// The fallback when the gameplay hook isn't installed: each of my current games' fingerprint (life and zone counts,
// the turn) every second, and the whole board read only when it changed. Polling reads: heavier per read than the
// hook's batch, so as few as possible.
void PollBoards()
{
    if (me is null) return;
    foreach (var (matchId, m) in active)
    {
        if (Safe(() => m.CurrentGame) is not { } game || Safe(() => game.Status) != GameStatus.Started) continue;
        var gameId = Safe(() => game.Id);
        if (gameId == 0) continue;
        if (!polled.TryGetValue(gameId, out var watch))
        {
            var players = Safe(() => game.Players.ToList()) ?? [];
            if (players.FindIndex(p => Safe(() => p.Name) == me) < 0)
            {
                if (playerMissing.Add(gameId))
                    Send(new AgentMessage(AgentMessage.Log, Detail: $"game {gameId}: not found among {players.Count} players"));
                continue;
            }
            polled[gameId] = watch = new PollWatch(game, players, Safe(() => m.Token.ToString()), matchId);
            Send(new AgentMessage(AgentMessage.Log, Detail: $"game {gameId} of match {matchId}: polling the board"));
            if (polled.Count > 20) polled.Remove(polled.Keys.Min());
            Try("game deck", () => ReadGameDeck(matchId, m, gameId));
        }
        var seats = watch.Players.Select((p, i) => new AgentSeat(i, Safe(() => p.Name) == me,
            Safe(() => p.Life), Safe(() => p.HandCount), Safe(() => p.LibraryCount))).ToList();
        var turn = Safe(() => game.CurrentTurn);
        var print = $"{turn}|{string.Join(';', seats.Select(x => $"{x.Life},{x.Hand},{x.Library}"))}|" +
                    string.Join(';', watch.Players.Select(p => Safe(() => p.GraveyardCount)));
        if (print == watch.Fingerprint) continue;
        watch.Fingerprint = print;

        var cards = new List<AgentThing>();
        void Zone(GameZone? zone, int? owner)
        {
            foreach (var card in zone?.Cards ?? [])
            {
                var side = owner ?? Safe(() => card.ControllerIndex);
                var cat = Safe(() => card.Definition?.Id) ?? 0;
                var creature = Safe(() => card.TypeLine)?.Contains("Creature", StringComparison.Ordinal) == true;
                cards.Add(new AgentThing(card.Id, cat, Safe(() => zone!.Name) ?? "", side, side,
                    watch.Named.Add(cat) ? Safe(() => card.Name) : null, Safe(() => card.IsTapped) ? true : null,
                    Pt: creature ? [Safe(() => card.Power), Safe(() => card.Toughness)] : null));
            }
        }
        for (var i = 0; i < watch.Players.Count; i++)
        {
            var p = watch.Players[i];
            foreach (var z in seats[i].Me ? new[] { CardZone.Hand, CardZone.Battlefield, CardZone.Graveyard, CardZone.Exile }
                                          : [CardZone.Battlefield, CardZone.Graveyard, CardZone.Exile])
                Zone(Safe(() => game.GetGameZone(p, z)), i);
        }
        Zone(Safe(() => game.GetGameZone(CardZone.Stack)), null);
        Send(new AgentMessage(AgentMessage.BoardKind, Board: new AgentBoard(matchId, watch.Token, gameId, ++watch.Seq, DateTime.Now, turn,
            Full: true, cards, seats)));
    }
}

// A game's deck, as the game starts: the deck I submitted while sideboarding before it, else the match's deck for
// sideboarding. MTGO holds that one only until game 1 starts (the joined deck) and between games (the PREVIOUS game's
// deck, from its server): null from each game's start (recorded 2026-12-04), so it serves game 1 only. A log line
// with counts only says whether it differs from the registered deck.
void ReadGameDeck(int matchId, Match m, int gameId)
{
    AgentDeck? read;
    string source;
    if (submitted.TryRemove(matchId, out var sided)) (read, source) = (sided, "submitted");
    else
    {
        var raw = (object?)DLRWrapper.Unbind(m).DeckForSideboarding;
        if (raw is null)
        {
            Send(new AgentMessage(AgentMessage.Log, Detail: $"game deck: match {matchId} game {gameId}: none held"));
            return;
        }
        (read, source) = (ReadDeck(() => new Deck(raw)), "held");
    }
    if (read is null) return;
    var registered = decks.GetValueOrDefault(matchId);
    var same = registered is not null && Key(registered.Main) == Key(read.Main);
    Send(new AgentMessage(AgentMessage.Log, Detail: $"game deck: match {matchId} game {gameId}: {source}, {read.Main.Sum(c => c.Qty)} main cards, " +
                                                   (registered is null ? "no registered deck" : same ? "same as registered" : "differs from registered")));
    Send(new AgentMessage(AgentMessage.GameDeckKind, GameDeck: new AgentGameDeck(matchId, Safe(() => m.Token.ToString()), gameId, DateTime.Now, read.Main)));

    static string Key(IReadOnlyList<AgentCard> cards) => string.Join(',', cards.Where(c => c.Qty > 0).OrderBy(c => c.CatId).Select(c => $"{c.CatId}x{c.Qty}"));
}

AgentDeck? ReadDeck(Func<Deck?> get)
{
    try
    {
        if (get() is not { } deck) return null;
        // `.Id` / `.Quantity`: `CardQuantityPair.Name` threw in spike 1
        List<AgentCard> Cards(DeckRegion region) => [.. deck.GetCards(region).Select(c => new AgentCard(c.Id, c.Quantity))];
        return new AgentDeck(Safe(() => deck.Name), Cards(DeckRegion.MainDeck), Cards(DeckRegion.Sideboard));
    }
    catch (Exception e)
    {
        // The member the binder missed (never a name: RuntimeBinder messages name the type and member only)
        var member = e is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException ? $" ({e.Message.Split('\'').Skip(3).FirstOrDefault()})" : "";
        Send(new AgentMessage(AgentMessage.Log, Detail: $"deck read failed: {e.GetType().Name}{member}"));
        return null;
    }
}

static void Send(AgentMessage m) => Console.WriteLine(m.ToLine());

static void Try(string what, Action action)
{
    try { action(); }
    catch (Exception e) when (e is not OutOfMemoryException) { Send(new AgentMessage(AgentMessage.Log, Detail: $"{what}: {e.GetType().Name}")); }
}

static T? Safe<T>(Func<T> get)
{
    try { return get(); }
    catch (Exception) { return default; }
}

static bool MtgoResponding()
{
    var processes = Process.GetProcessesByName("MTGO");
    try { return processes.Length == 0 || processes.All(p => { try { return p.Responding; } catch (InvalidOperationException) { return true; } }); }
    finally { foreach (var p in processes) p.Dispose(); }
}

/// <summary>Drops the SDK's cached joined-events list so the next read sees events joined since (§12.7).</summary>
static void ForgetJoinedEvents()
{
    try
    {
        typeof(EventManager).GetProperty("m_joinedEvents", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
    }
    catch (Exception) { }
}

static int? HookCount()
{
    // The SDK's own diagnostics: Harmony method entries registered in the MTGO process (0 = nothing patched)
    try
    {
        var snapshot = RemoteClient.GetSdkDiagnostics();
        var harmony = snapshot.GetType().GetProperty("Harmony")?.GetValue(snapshot);
        return harmony?.GetType().GetProperty("MethodEntries")?.GetValue(harmony) as int? ?? 0;
    }
    catch { return null; }
}

/// <summary>A game the fallback poll reads.</summary>
sealed class PollWatch(Game game, List<GamePlayer> players, string? token, int matchId)
{
    public Game Game { get; } = game;
    public List<GamePlayer> Players { get; } = players;
    public string? Token { get; } = token;
    public int MatchId { get; } = matchId;
    public string? Fingerprint { get; set; }
    public int Seq { get; set; }
    public HashSet<int> Named { get; } = [];
}

/// <summary>
/// One hooked game: its events arrive per state message, on the SDK's thread, all of one message carrying the same
/// snapshot. A message is read once its events are in (the next message's first event, or a quiet 250 ms): the
/// snapshot's cards and players are captured values, so the read costs no calls into MTGO. Its first read checks I'm
/// playing (else the game is ignored) and learns its match.
/// </summary>
sealed class GameWatch : IDisposable
{
    private readonly Game _game;
    private readonly string? _me;
    private readonly Action<AgentMessage> _send;
    private readonly Action<int, Match, int> _started;
    private readonly object _lock = new();
    private readonly Timer _timer;
    private readonly List<int[]> _moved = [];
    private readonly HashSet<int> _named = [];                 // catalog ids sent with their name
    private readonly HashSet<string> _zones = [];              // zone names seen (logged once each)
    private readonly HashSet<int> _known = [];                 // card ids sent as board rows or looks: no look of them again
    private HashSet<int> _shown = [];                          // my library's cards shown to me in the last state read
    private Dictionary<int, string> _sent = [];                // card id → what was sent of it
    private GameStateSnapshot? _pending;
    private DateTime _pendingAt;
    private string? _seats;
    private int _turn = -1, _seq;
    private long _reads, _readTicks, _maxTicks;
    private bool _disposed;

    public GameWatch(Game game, string? me, Action<AgentMessage> send, Action<int, Match, int> started)
    {
        (_game, _me, _send, _started) = (game, me, send, started);
        _timer = new Timer(_ => { lock (_lock) Flush(); });
    }

    public (int MatchId, string? Token, int GameId)? Ids { get; private set; }
    public bool Ignored { get; private set; }
    /// <summary>One of my games, still being watched (until the pass sees it finished).</summary>
    public bool Playing => Ids is not null && !Ignored && !_disposed;

    public void Saw(GameEventArgs e, List<(GameCard From, GameCard To)>? moved = null)
    {
        lock (_lock)
        {
            if (Ignored || _disposed) return;
            var snapshot = e.Snapshot;
            if (_pending is not null && !ReferenceEquals(snapshot, _pending)) Flush();
            if (_pending is null) (_pending, _pendingAt) = (snapshot, DateTime.Now);
            foreach (var (from, to) in moved ?? [])
                if (Read(() => from.Id) is var f and > 0 && Read(() => to.Id) is var t and > 0) _moved.Add([f, t]);
            _timer.Change(250, Timeout.Infinite);
        }
    }

    public string Stats() =>
        $"game {Ids?.GameId}: {_seq} board messages, {_reads} states read, " +
        $"{(_reads == 0 ? 0 : _readTicks * 1000.0 / Stopwatch.Frequency / _reads):F2} ms average, {_maxTicks * 1000.0 / Stopwatch.Frequency:F1} ms max";

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer.Dispose();
        }
    }

    // Under the lock
    private void Flush()
    {
        if (_pending is not { } snapshot || _disposed) return;
        _pending = null;
        var started = Stopwatch.GetTimestamp();
        try { Read(snapshot); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _send(new AgentMessage(AgentMessage.Log, Detail: $"board read: {e.GetType().Name}"));
        }
        finally
        {
            _moved.Clear();
            var spent = Stopwatch.GetTimestamp() - started;
            (_reads, _readTicks, _maxTicks) = (_reads + 1, _readTicks + spent, Math.Max(_maxTicks, spent));
        }
    }

    private void Read(GameStateSnapshot snapshot)
    {
        if (Ids is null)
        {
            if (_me is null || !snapshot.Players.Values.Any(p => Read(() => p.Name) == _me))
            {
                Ignored = true;
                return;
            }
            var match = _game.Match;
            Ids = (match.Id, Read(() => match.Token.ToString()), _game.Id);
            _send(new AgentMessage(AgentMessage.Log, Detail: $"game {Ids.Value.GameId} of match {Ids.Value.MatchId}: watching the board"));
            _started(Ids.Value.MatchId, match, Ids.Value.GameId);
        }

        var full = snapshot.TurnNumber != _turn;
        _turn = snapshot.TurnNumber;
        var rows = new List<AgentThing>();
        var now = new Dictionary<int, string>();
        foreach (var (id, card) in snapshot.Cards)
        {
            var zone = Read(() => card.Zone?.Name);
            if (zone is null || Read(() => card.IsActivatedAbility || card.IsTriggeredAbility || card.IsDelayedTrigger
                                          || card.IsReplacementEffect || card.IsEmblem)) continue;
            if (_zones.Add(zone)) _send(new AgentMessage(AgentMessage.Log, Detail: $"board: zone {zone}"));
            var cat = Read(() => card.Definition?.Id) ?? 0;
            var counters = Read(() => card.Counters.GroupBy(c => c.ToString()).ToDictionary(g => g.Key, g => g.Count()));
            var creature = Read(() => card.TypeLine)?.Contains("Creature", StringComparison.Ordinal) == true;
            var row = new AgentThing(id, cat, zone, Read(() => card.OwnerIndex), Read(() => card.ControllerIndex), null,
                Read(() => card.IsTapped) ? true : null, counters is { Count: > 0 } ? counters : null,
                creature ? [Read(() => card.Power), Read(() => card.Toughness)] : null,
                Read(() => card.AttachedToId) is var att and > 0 ? att : null,
                Read(() => card.SourceId) is var src and > 0 && src != id ? src : null);
            var key = $"{row.Cat}|{row.Zone}|{row.Owner}|{row.Ctl}|{row.Tapped}|{(counters is null ? "" : string.Join(',', counters.OrderBy(c => c.Key)))}|" +
                      $"{(row.Pt is null ? "" : $"{row.Pt[0]}/{row.Pt[1]}")}|{row.Att}|{row.Src}";
            now[id] = key;
            if (full || !_sent.TryGetValue(id, out var last) || last != key)
                rows.Add(_named.Add(cat) || cat == 0 ? row with { Name = Read(() => card.Name) } : row);
        }
        List<int> gone = full ? [] : [.. _sent.Keys.Where(k => !now.ContainsKey(k))];
        List<AgentSeat> seats = [.. snapshot.Players.OrderBy(p => p.Key).Select(p => new AgentSeat(p.Key, Read(() => p.Value.Name) == _me,
            Read(() => p.Value.Life), Read(() => p.Value.HandCount), Read(() => p.Value.LibraryCount)))];
        var seatsKey = string.Join(';', seats);

        // A look: cards of my library newly shown to me (the SDK marks an exposed library card with SourceId -1), not
        // ones I knew from elsewhere (a card I put back on top)
        var mine = seats.FirstOrDefault(s => s.Me)?.Idx;
        var shown = new HashSet<int>();
        var seen = new List<AgentThing>();
        foreach (var (id, card) in snapshot.HiddenCards)
        {
            if (id <= 0 || Read(() => card.Zone?.Name) != "Library" || Read(() => card.SourceId) != -1 || Read(() => card.OwnerIndex) != mine) continue;
            shown.Add(id);
            if (_shown.Contains(id) || _known.Contains(id)) continue;
            var cat = Read(() => card.Definition?.Id) ?? 0;
            seen.Add(new AgentThing(id, cat, "Library", mine ?? 0, mine ?? 0, Read(() => card.Name)));
        }
        _shown = shown;
        foreach (var id in now.Keys) _known.Add(id);
        foreach (var s in seen) _known.Add(s.Id);
        if (seen.Count > GameWatchLimits.MaxLook) seen.Clear();   // a search shows the whole library: no look

        if (!full && rows.Count == 0 && gone.Count == 0 && seatsKey == _seats && seen.Count == 0) return;
        (_sent, _seats) = (now, seatsKey);
        var (matchId, token, gameId) = Ids.Value;
        _send(new AgentMessage(AgentMessage.BoardKind, Board: new AgentBoard(matchId, token, gameId, ++_seq, _pendingAt, _turn, full,
            rows, seats, gone.Count > 0 ? gone : null, _moved.Count > 0 ? [.. _moved] : null, seen.Count > 0 ? seen : null,
            Read(() => snapshot.ClientTimestamp) is var recv && recv != default ? DateTime.SpecifyKind(recv, DateTimeKind.Unspecified) : null)));
    }

    private static T? Read<T>(Func<T> get)
    {
        try { return get(); }
        catch (Exception) { return default; }
    }
}

static class GameWatchLimits
{
    /// <summary>More library cards shown at once than this is a search, not a look.</summary>
    public const int MaxLook = 10;
}

/// <summary>A match reported to the App, watched until MTGO calls it complete.</summary>
sealed class Watched(Match match, AgentMatch last)
{
    public Match Match { get; } = match;
    public AgentMatch Last { get; } = last;
    public int Fails { get; set; }
}
