using System.Text.Json;
using Companion.Contracts;
using Xunit.Abstractions;

namespace Companion.Sources.Mtgo.Tests;

/// <summary>Game log v2 from MTGO: the add-on's board messages paired with the game-log lines (ledger docs/game-replay-viewer-proposal.md).</summary>
public class MtgoBoardTests(ITestOutputHelper output)
{
    private static readonly DateTime T0 = new(2026, 12, 4, 20, 0, 0);
    private const int Mountain = 100, Swiftspear = 200, Island = 300, Bolt = 400, Shock = 500, Filler = 900;

    /// <summary>A card reference as MTGO writes it: the log id is 2 × the catalog id, then the object id (the add-on's card id).</summary>
    private static string Card(string name, int catId, int obj = 1) => $"@[{name}@:{catId * 2},{obj}:@]";

    private static List<LogLine> Lines() =>
    [
        new(T0, "@PAlice chooses to play first."),
        new(T0.AddSeconds(2), "@PAlice begins the game with seven cards in hand."),
        new(T0.AddSeconds(4), "@PBob begins the game with seven cards in hand."),
        new(T0.AddSeconds(6), "Turn 1: Alice"),
        new(T0.AddSeconds(8), $"@PAlice plays {Card("Mountain", Mountain, 21)}."),
        new(T0.AddSeconds(10), $"@PAlice casts {Card("Monastery Swiftspear", Swiftspear, 22)}."),
        new(T0.AddSeconds(12), "Turn 1: Bob"),
        new(T0.AddSeconds(14), "@PBob draws a card."),
        new(T0.AddSeconds(16), $"@PBob plays {Card("Island", Island, 31)}."),
        new(T0.AddSeconds(18), "Turn 2: Alice"),
        new(T0.AddSeconds(20), "@PAlice draws a card."),
        new(T0.AddSeconds(22), $"@PBob is being attacked by {Card("Monastery Swiftspear", Swiftspear, 23)}"),
        new(T0.AddSeconds(24), $"@PAlice casts {Card("Lightning Bolt", Bolt, 42)} targeting {Card("Island", Island, 31)} and {Card("Monastery Swiftspear", Swiftspear, 23)}."),
        new(T0.AddSeconds(26), $"@PBob activates an ability of {Card("Island", Island, 31)} targeting @PAlice."),
        new(T0.AddSeconds(30), "@PBob has conceded from the game."),
    ];

    /// <summary>What the add-on would send for <see cref="Lines"/> (I'm seat 0), each a fraction of a second after its line.</summary>
    private static List<AgentBoard> Boards()
    {
        var hand = new List<AgentThing>
        {
            new(11, Mountain, "Hand", 0, 0, "Mountain"),
            new(12, Swiftspear, "Hand", 0, 0, "Monastery Swiftspear"),
        };
        for (var i = 0; i < 5; i++) hand.Add(new(13 + i, Filler, "Hand", 0, 0, i == 0 ? "Plains" : null));
        var seq = 0;
        AgentBoard B(double s, int turn, bool full, IEnumerable<AgentThing> cards, (int Life, int Hand, int Lib) me, (int Life, int Hand, int Lib) opp,
                     int[]? gone = null, AgentThing[]? seen = null) =>
            new(5, "tok", 9, ++seq, T0.AddSeconds(s), turn, full, [.. cards],
                [new(0, true, me.Life, me.Hand, me.Lib), new(1, false, opp.Life, opp.Hand, opp.Lib)], gone, Seen: seen);

        var mountain = new AgentThing(21, Mountain, "Battlefield", 0, 0, Src: 11);
        var spearStack = new AgentThing(22, Swiftspear, "Stack", 0, 0, Src: 12);
        var spear = new AgentThing(23, Swiftspear, "Battlefield", 0, 0, Pt: [1, 2], Src: 22);
        var island = new AgentThing(31, Island, "Battlefield", 1, 1, "Island");
        var rest = hand.Skip(2).ToList();
        return
        [
            B(1, 0, true, hand, (20, 7, 53), (20, 7, 53)),
            B(6.2, 1, true, hand, (20, 7, 53), (20, 7, 53)),
            B(8.1, 1, false, [mountain], (20, 6, 53), (20, 7, 53), [11]),
            B(10.1, 1, false, [mountain with { Tapped = true }, spearStack], (20, 5, 53), (20, 7, 53), [12]),
            B(10.6, 1, false, [spear], (20, 5, 53), (20, 7, 53), [22]),
            B(12.1, 2, true, [mountain with { Tapped = true }, spear, .. rest], (20, 5, 53), (20, 7, 53)),
            B(14.1, 2, false, [], (20, 5, 53), (20, 8, 52)),
            B(16.1, 2, false, [island], (20, 5, 53), (20, 7, 52)),
            B(18.1, 3, true, [mountain, spear, island, .. rest], (20, 5, 53), (20, 7, 52)),
            B(20.1, 3, false, [new(18, Bolt, "Hand", 0, 0, "Lightning Bolt")], (20, 6, 52), (20, 7, 52)),
            B(21, 3, false, [], (20, 6, 52), (20, 7, 52), seen: [new(41, Shock, "Library", 0, 0, "Shock")]),   // a look at my top card
            B(22.1, 3, false, [spear with { Tapped = true }], (20, 6, 52), (20, 7, 52)),
            B(24.1, 3, false, [new(42, Bolt, "Stack", 0, 0, Src: 18)], (20, 5, 52), (20, 7, 52), [18]),
        ];
    }

    private static GameLog Log() => MtgoGameLogBuilder.Build(Lines(), "Alice", "Bob", null, Boards())!;
    private static string? Name(GameLog log, int? c) => c is { } i ? log.Cards[i].Name : null;
    private static GameEvent Event(GameLog log, string kind, string? card = null) =>
        log.Events.First(e => e.K == kind && (card is null || Name(log, e.C) == card));
    private static int? CardOf(GameLog log, int? o) => log.Objects!.Single(x => x.Id == o).C;

    [Fact]
    public void Boards_give_a_snapshot_per_turn_and_changes_that_chain()
    {
        var log = Log();
        Assert.Equal(2, log.Version);
        Assert.Null(BoardRecorder.Check(log));
        Assert.Equal([1, 2, 3], log.Turns!.Select(t => t.T));
        Assert.Equal(["me", "opp", "me"], log.Turns!.Select(t => t.Active));
        var first = log.Turns![0].Start;
        Assert.Equal(7, first.Me.Hand!.Count);
        Assert.Equal((7, 53, 53), (first.Opp.HandN, first.Me.LibraryN, first.Opp.LibraryN));
        Assert.Empty(first.Me.Battlefield);
        Assert.Equal(7, log.OpeningHand!.Count);
        output.WriteLine(JsonSerializer.Serialize(log, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
    }

    [Fact]
    public void A_card_keeps_its_object_as_it_moves_and_each_line_carries_its_change()
    {
        var log = Log();
        var land = Event(log, "land", "Mountain");
        Assert.Equal(Mountain, log.Cards[CardOf(log, land.O)!.Value].MtgoId);
        var moved = Assert.Single(land.Change!, d => d.O == land.O);
        Assert.Equal(("hand", "battlefield"), (moved.From, moved.To));
        Assert.Contains(log.Turns![0].Start.Me.Hand!, o => o == land.O);              // the same id it had in hand

        var cast = Event(log, "cast", "Monastery Swiftspear");
        Assert.Contains(cast.Change!, d => d.O == cast.O && d.To == "stack");
        Assert.Contains(cast.Change!, d => d.Tapped == true);                          // the Mountain paid for it
        // It resolved in the same state, before the next line: a resolve event of its own, right after the cast
        var resolve = log.Events[log.Events.ToList().IndexOf(cast) + 1];
        Assert.Equal(("resolve", cast.O, cast.C), (resolve.K, resolve.O, resolve.C));
        Assert.Contains(resolve.Change!, d => d.O == cast.O && d.From == "stack" && d.To == "battlefield");
        Assert.DoesNotContain(cast.Change!, d => d.From == "stack");

        var turn3 = log.Turns!.Single(t => t.T == 3).Start;
        var spear = turn3.Me.Battlefield.Single(p => p.O == cast.O);
        Assert.Equal([1, 2], spear.Pt);
        Assert.Contains(log.Events.First(e => e is { K: "turn", T: 3 }).Change!, x => x.Tapped == false);   // untapped as my turn starts

        var attack = Event(log, "attack");
        Assert.Equal(cast.O, attack.O);
        Assert.Contains(attack.Change!, d => d.O == cast.O && d.Tapped == true);
    }

    [Fact]
    public void Opponent_cards_show_once_public_and_player_counts_go_with_their_line()
    {
        var log = Log();
        var island = Event(log, "land", "Island");
        var d = Assert.Single(island.Change!, x => x.O == island.O);
        Assert.Equal(("opp", "battlefield"), (d.P, d.To));
        Assert.Equal(7, Assert.Single(island.Change!, x => x.HandN is not null).HandN!.N);
        var oppDraw = log.Events.First(e => e is { K: "draw", P: "opp" });
        Assert.Equal((8, 52), (oppDraw.Change!.Single(x => x.HandN is not null).HandN!.N, oppDraw.Change!.Single(x => x.LibraryN is not null).LibraryN!.N));
        Assert.All(log.Turns!, t => Assert.Null(t.Start.Opp.Hand));                    // never the opponent's hand

        var myDraw = log.Events.First(e => e is { K: "draw", P: "me", T: 3 });
        Assert.Equal("Lightning Bolt", Name(log, myDraw.C));                           // named from the board
        Assert.Contains(myDraw.Change!, x => x.To == "hand" && Name(log, CardOf(log, x.O)) == "Lightning Bolt");
    }

    [Fact]
    public void A_look_at_my_library_is_its_own_event_after_the_line_it_follows()
    {
        var log = Log();
        var i = log.Events.ToList().FindIndex(e => e.K == "look");
        var look = log.Events[i];
        Assert.Equal(("me", 3, 1), (look.P, look.T, look.N));
        Assert.Equal(["Shock"], look.Seen!.Select(c => log.Cards[c].Name));
        Assert.Null(look.Change);
        Assert.Equal(("draw", "attack"), (log.Events[i - 1].K, log.Events[i + 1].K));
        Assert.Null(BoardRecorder.Check(log));
    }

    [Fact]
    public void Spells_and_abilities_name_their_targets()
    {
        var log = Log();
        Assert.Null(BoardRecorder.Check(log));
        var island = Event(log, "land", "Island").O;
        var spear = Event(log, "cast", "Monastery Swiftspear").O;
        var bolt = Event(log, "cast", "Lightning Bolt");
        Assert.Equal(Bolt, log.Cards[CardOf(log, bolt.O)!.Value].MtgoId);              // the spell on the stack
        Assert.Equal(island, bolt.ToObj);
        Assert.Equal([island!.Value, spear!.Value], bolt.ToObjs);
        var ability = Event(log, "ability");
        Assert.Equal(("opp", island, "me"), (ability.P, ability.O, ability.Tp));
    }

    [Fact]
    public void Without_boards_the_log_is_v2_with_no_board()
    {
        var log = MtgoGameLogBuilder.Build(Lines(), "Alice", "Bob")!;
        Assert.Equal(2, log.Version);
        Assert.Empty(log.Turns!);
        Assert.Empty(log.Objects!);
        Assert.All(log.Events, e => Assert.Null(e.Change));
        Assert.Null(BoardRecorder.Check(log));
    }

    [Fact]
    public void Another_games_boards_are_left_out()
    {
        var other = Boards().Select(b => b with { GameId = 10, At = b.At.AddHours(1) });
        var log = MtgoGameLogBuilder.Build(Lines(), "Alice", "Bob", null, [.. Boards(), .. other])!;
        Assert.Equal(JsonSerializer.Serialize(Log().Turns), JsonSerializer.Serialize(log.Turns));
    }

    [Theory]
    [InlineData("PlusOnePlusOne", "+1/+1")]
    [InlineData("MinusOneMinusOne", "-1/-1")]
    [InlineData("PlusOnePlusZero", "+1/+0")]
    [InlineData("Loyalty", "loyalty")]
    public void Counter_names(string mtgo, string name) => Assert.Equal(name, MtgoGameLogBuilder.CounterName(mtgo));

    [Fact]
    public void Board_messages_go_through_the_agent_link_and_hints()
    {
        var board = Boards()[2];
        var line = new AgentMessage(AgentMessage.BoardKind, Board: board).ToLine();
        var back = AgentMessage.Parse(line)!;
        Assert.Equal(JsonSerializer.Serialize(board), JsonSerializer.Serialize(back.Board));
        var hints = new MtgoAgentHints();
        hints.PutBoard(back.Board!);
        Assert.Equal("tok", Assert.Single(hints.TakeBoards()).Key);
        Assert.Empty(hints.TakeBoards());
    }

    [Fact]
    public void A_recording_with_boards_replays_to_the_same_record()
    {
        using var mtgo = new FakeMtgo();
        var start = mtgo.Local(TimeSpan.FromMinutes(30));
        const string token = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        mtgo.History(NrbfWriter.Match(12, start, 1, 0, 1));
        var b = new LogBuilder(token) { Clock = start.AddSeconds(19) }.Start();
        var gameStart = b.Clock;
        mtgo.Log(b.Game("Me", true, "@POpp has conceded from the game.", turns: 1).Line("@PMe wins the match 1-0"));
        // Lines every 5 s: choose, keeps ×2, Turn 1: Me, Me plays Island (+20 s), Turn 1: Opp, Opp casts Bolt, attack, end
        AgentBoard B(int seq, double s, int turn, bool full, AgentThing[] cards, int myHand, int[]? gone = null) =>
            new(12, token, 1, seq, gameStart.AddSeconds(s), turn, full, cards,
                [new(0, true, 20, myHand, 53), new(1, false, 20, 7, 53)], gone);
        var hints = new MtgoAgentHints { ScreenName = "Me" };
        foreach (var x in new[]
                 {
                     B(1, 1, 0, true, [new(5, 102392, "Hand", 0, 0, "Island")], 1),
                     B(2, 15.2, 1, true, [new(5, 102392, "Hand", 0, 0)], 1),
                     B(3, 20.2, 1, false, [new(6, 102392, "Battlefield", 0, 0, Src: 5)], 0, [5]),
                 })
            hints.PutBoard(x);
        using var source = new MtgoFileSource(mtgo.Root, "test", null, mtgo.Time, () => true, TimeZoneInfo.Utc, hints) { Record = true };
        source.Restore(null);
        var batch = source.Poll();
        var record = Assert.Single(batch.Records);
        var log = Assert.Single(record.Games).Log!;
        Assert.Equal([1, 2], log.Turns!.Select(t => t.T));   // the opponent's turn starts from the board as it stood
        Assert.Null(BoardRecorder.Check(log));
        var replayed = MtgoRecording.Replay(GameStreamFile.Read(GameStreamFile.Write(Assert.Single(batch.Streams!))), "test");
        Assert.Equal(ContractJson.SerializeOne(record), ContractJson.SerializeOne(replayed));
    }

    /// <summary>
    /// What a real MTGO game showed (2026-12-09): the add-on's states come up to seconds after their line, mana taps come
    /// before or after the spell's line, a land's trigger names the land, cycling writes two lines, tokens appear from
    /// nowhere. Each change still goes with its own line.
    /// </summary>
    [Fact]
    public void Late_states_taps_cycling_and_tokens_go_with_their_own_line()
    {
        const int Forest = 600, Elf = 700, Cycler = 800, Soldier = 950;
        var lines = new List<LogLine>
        {
            new(T0, "@PAlice chooses to play first."),
            new(T0.AddSeconds(1), "Turn 1: Alice"),
            new(T0.AddSeconds(2), $"@PAlice plays {Card("Forest", Forest, 51)}."),
            new(T0.AddSeconds(2.2), $"@PAlice puts a triggered ability from {Card("Forest", Forest, 51)} onto the stack (Landfall)."),
            new(T0.AddSeconds(5), $"@PAlice casts {Card("Llanowar Elves", Elf, 52)}."),
            new(T0.AddSeconds(5.3), $"@PAlice puts a triggered ability from {Card("Llanowar Elves", Elf, 53)} onto the stack (When it enters…)."),
            new(T0.AddSeconds(8), $"@PAlice's {Card("Llanowar Elves", Elf, 53)} creates two Soldier Tokens."),
            new(T0.AddSeconds(12), $"@PAlice discards {Card("Cycler", Cycler, 54)}."),
            new(T0.AddSeconds(12.1), $"@PAlice cycles {Card("Cycler", Cycler, 54)}."),
            new(T0.AddSeconds(20), "@PBob has conceded from the game."),
        };
        var hand = new List<AgentThing>
        {
            new(51, Forest, "Hand", 0, 0, "Forest"), new(52, Elf, "Hand", 0, 0, "Llanowar Elves"), new(54, Cycler, "Hand", 0, 0, "Cycler"),
        };
        var seq = 0;
        AgentBoard B(double s, bool full, IEnumerable<AgentThing> cards, int myHand, int[]? gone = null, int[][]? moved = null) =>
            new(5, "tok", 9, ++seq, T0.AddSeconds(s), 1, full, [.. cards],
                [new(0, true, 20, myHand, 50), new(1, false, 20, 7, 50)], gone, moved);
        var forest = new AgentThing(51, Forest, "Battlefield", 0, 0);
        var boards = new List<AgentBoard>
        {
            B(0.5, true, hand, 3),
            B(4.8, false, [forest with { Tapped = true }], 2),                            // mana, before the cast line…
            B(5.4, false, [new(53, Elf, "Stack", 0, 0, Src: 52)], 2, [52]),               // …late: after the trigger's line
            B(5.5, false, [new(53, Elf, "Battlefield", 0, 0)], 2, moved: [[53, 53]]),
            B(8.4, false, [new(61, Soldier, "Battlefield", 0, 0, "Soldier Token"), new(62, Soldier, "Battlefield", 0, 0)], 2),
            B(12.5, false, [new(55, Cycler, "Graveyard", 0, 0, Src: 54)], 1, [54]),
        };
        // the land's state comes after the trigger's line (and the forest above taps the land it brings)
        boards.Insert(1, B(2.5, false, [forest], 2, [51]) with { Seq = 0 });
        for (var i = 0; i < boards.Count; i++) boards[i] = boards[i] with { Seq = i + 1 };

        var log = MtgoGameLogBuilder.Build(lines, "Alice", "Bob", null, boards)!;
        Assert.Null(BoardRecorder.Check(log));
        foreach (var e in log.Events) output.WriteLine(JsonSerializer.Serialize(e));
        GameEvent Of(string k, int skip = 0) => log.Events.Where(e => e.K == k).Skip(skip).First();
        int? Obj(int key) => log.Objects!.FirstOrDefault(o => Name(log, o.C) == key switch { 51 => "Forest", 52 => "Llanowar Elves", _ => "Cycler" })?.Id;

        var land = Of("land");
        Assert.Contains(land.Change!, d => d.O == land.O && d.To == "battlefield");
        Assert.Null(Of("ability").Change);                                    // the land's trigger: no change of its own
        var cast = Of("cast");
        Assert.Contains(cast.Change!, d => d.O == land.O && d.Tapped == true);  // its mana
        Assert.Contains(cast.Change!, d => d.O == cast.O && d.To == "stack");
        Assert.Contains(Of("resolve").Change!, d => d.O == cast.O && d.To == "battlefield");   // split off the cast
        Assert.Null(Of("ability", 1).Change);                                 // its trigger's line, read before the state

        var tokens = log.Events.Where(e => e.K == "token").ToList();
        Assert.Equal(2, tokens.Count);                                        // one event per token, each its own object
        Assert.All(tokens, t => Assert.Equal("Soldier", Name(log, t.C)));    // "Soldier Token" is the card "Soldier"
        Assert.Equal(2, tokens.Select(t => t.O).Distinct().Count());
        Assert.All(tokens, t => Assert.Contains(t.Change!, d => d.O == t.O && d.To == "battlefield"));

        var discard = Assert.Single(log.Events, e => e.K == "discard");       // cycling: one discard
        Assert.Contains(discard.Change!, d => d.O == discard.O && d.To == "graveyard");
        Assert.Equal(Obj(54), discard.O);
    }

    /// <summary>
    /// MTGO sent Earth, Sector 001's "you gain 1 life" in the same state as the opponent's next draw (2026-12-09): the
    /// life goes to the trigger's line, on my turn, and the opponent's turn starts at 21.
    /// </summary>
    [Fact]
    public void A_life_gain_sent_with_the_next_turns_draw_stays_on_its_trigger()
    {
        const int Earth = 650;
        var lines = new List<LogLine>
        {
            new(T0, "@PAlice chooses to play first."),
            new(T0.AddSeconds(1), "Turn 1: Alice"),
            new(T0.AddSeconds(2), $"@PAlice plays {Card("Earth, Sector 001", Earth, 51)}."),
            new(T0.AddSeconds(2.2), $"@PAlice puts a triggered ability from {Card("Earth, Sector 001", Earth, 51)} onto the stack (When this land enters, you gain 1 life.)."),
            new(T0.AddSeconds(6), "Turn 1: Bob"),
            new(T0.AddSeconds(6.2), "@PBob draws a card."),
            new(T0.AddSeconds(20), "@PBob has conceded from the game."),
        };
        var seq = 0;
        AgentBoard B(double s, bool full, IEnumerable<AgentThing> cards, int myLife, int myHand, int oppHand, int[]? gone = null) =>
            new(5, "tok", 9, ++seq, T0.AddSeconds(s), 1, full, [.. cards],
                [new(0, true, myLife, myHand, 50), new(1, false, 20, oppHand, 50)], gone);
        var boards = new List<AgentBoard>
        {
            B(0.5, true, [new(50, Earth, "Hand", 0, 0, "Earth, Sector 001")], 20, 1, 7),
            B(2.6, false, [new(51, Earth, "Battlefield", 0, 0, Tapped: true, Src: 50)], 20, 0, 7, [50]),
            B(6.6, false, [], 21, 0, 8),                                           // the life, with Bob's draw
        };
        var log = MtgoGameLogBuilder.Build(lines, "Alice", "Bob", null, boards)!;
        Assert.Null(BoardRecorder.Check(log));
        var trigger = Assert.Single(log.Events, e => e.K == "ability");
        Assert.Contains(trigger.Change!, d => d.Life == new PlayerValue("me", 21));
        Assert.DoesNotContain(log.Events.Single(e => e.K == "draw").Change ?? [], d => d.Life is not null);
        Assert.Equal(21, log.Turns!.Single(t => t.T == 2).Start.Life.Me);
    }

    [Fact]
    public void A_spell_resolving_with_the_next_turns_first_state_resolves_at_the_end_of_its_own_turn()
    {
        // 2026-12-10: Storied Veteran's move off the stack came with the opponent's turn start and draw (MTGO writes no
        // "resolves" line for a creature)
        const int Bears = 700;
        var lines = new List<LogLine>
        {
            new(T0, "@PAlice chooses to play first."),
            new(T0.AddSeconds(1), "Turn 1: Alice"),
            new(T0.AddSeconds(2), $"@PAlice casts {Card("Grizzly Bears", Bears, 60)}."),
            new(T0.AddSeconds(5), "Turn 1: Bob"),
            new(T0.AddSeconds(5.2), "@PBob draws a card."),
            new(T0.AddSeconds(20), "@PBob has conceded from the game."),
        };
        var seq = 0;
        AgentBoard B(double s, bool full, IEnumerable<AgentThing> cards, int oppHand) =>
            new(5, "tok", 9, ++seq, T0.AddSeconds(s), 1, full, [.. cards], [new(0, true, 20, 1, 50), new(1, false, 20, oppHand, 50)]);
        var boards = new List<AgentBoard>
        {
            B(0.5, true, [new(60, Bears, "Hand", 0, 0, "Grizzly Bears")], 7),
            B(2.4, false, [new(60, Bears, "Stack", 0, 0)], 7),
            B(5.5, false, [new(60, Bears, "Battlefield", 0, 0, Pt: [2, 2])], 8),   // resolved, with Bob's draw
        };
        var log = MtgoGameLogBuilder.Build(lines, "Alice", "Bob", null, boards)!;

        Assert.Null(BoardRecorder.Check(log));
        var cast = Assert.Single(log.Events, e => e.K == "cast");
        var resolve = Assert.Single(log.Events, e => e.K == "resolve");
        Assert.Equal((1, "me", cast.O, cast.C), (resolve.T, resolve.P, resolve.O, resolve.C));
        Assert.Contains(resolve.Change!, d => d.O == cast.O && d.From == "stack" && d.To == "battlefield");
        Assert.Equal(log.Events.Last(e => e.T == 1), resolve);                     // the end of its own turn
        Assert.DoesNotContain(log.Events.Single(e => e.K == "draw").Change ?? [], d => d.O == cast.O);
        var turn2 = log.Turns!.Single(t => t.T == 2).Start;
        Assert.Empty(turn2.Stack);
        Assert.Contains(turn2.Me.Battlefield, p => p.O == cast.O);
    }

    [Fact]
    public void A_token_goes_with_its_creates_line_and_combat_damage_with_the_attack()
    {
        // 2026-12-10: the token's state came before the attack line naming it; the damage came after a trigger put on
        // the stack after combat (MTGO writes no line for combat damage)
        const int Lrell = 710, Warrior = 712;
        var lines = new List<LogLine>
        {
            new(T0, "@PAlice chooses to play first."),
            new(T0.AddSeconds(1), "Turn 1: Alice"),
            new(T0.AddSeconds(2), $"@PAlice puts a triggered ability from {Card("L'Rell", Lrell, 70)} onto the stack (At the beginning of combat on your turn, create a 2/1 red Klingon Warrior creature token with haste.)."),
            new(T0.AddSeconds(3), $"@PAlice's {Card("L'Rell", Lrell, 70)} creates a Klingon Warrior Token."),
            new(T0.AddSeconds(6), $"@PBob is being attacked by {Card("Klingon Warrior Token", Warrior, 71)}"),
            new(T0.AddSeconds(9), $"@PAlice puts a triggered ability from {Card("L'Rell", Lrell, 70)} onto the stack (Sacrifice Klingon Warrior Token at the beginning of the next end step.)."),
            new(T0.AddSeconds(20), "@PBob has conceded from the game."),
        };
        var seq = 0;
        AgentBoard B(double s, bool full, IEnumerable<AgentThing> cards, int oppLife) =>
            new(5, "tok", 9, ++seq, T0.AddSeconds(s), 1, full, [.. cards], [new(0, true, 20, 0, 50), new(1, false, oppLife, 7, 50)]);
        var boards = new List<AgentBoard>
        {
            B(0.5, true, [new(70, Lrell, "Battlefield", 0, 0, "L'Rell", Pt: [3, 3])], 20),
            B(3.6, false, [new(71, Warrior, "Battlefield", 0, 0, "Klingon Warrior Token", Pt: [2, 1])], 20),
            B(6.4, false, [new(71, Warrior, "Battlefield", 0, 0, Tapped: true, Pt: [2, 1])], 20),
            B(9.5, false, [], 18),                                                 // the damage, after the trigger's line
        };
        var log = MtgoGameLogBuilder.Build(lines, "Alice", "Bob", null, boards)!;

        Assert.Null(BoardRecorder.Check(log));
        var token = Assert.Single(log.Events, e => e.K == "token");
        Assert.Contains(token.Change!, d => d.O == token.O && d.To == "battlefield");
        var attack = Assert.Single(log.Events, e => e.K == "attack");
        Assert.Equal(token.O, attack.O);
        Assert.Contains(attack.Change!, d => d.O == attack.O && d.Tapped == true);
        Assert.Contains(attack.Change!, d => d.Life == new PlayerValue("opp", 18));
        Assert.DoesNotContain(attack.Change!, d => d.To is not null);
        Assert.All(log.Events.Where(e => e.K == "ability"), e => Assert.Null(e.Change));
    }
}
