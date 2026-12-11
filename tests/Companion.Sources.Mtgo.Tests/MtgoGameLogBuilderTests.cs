using Companion.Contracts;
using Xunit.Abstractions;

namespace Companion.Sources.Mtgo.Tests;

public class MtgoGameLogBuilderTests
{
    private static readonly DateTime T0 = new(2026, 12, 4, 20, 0, 0);

    /// <summary>A card reference as MTGO writes it: the log id is 2 × the catalog id.</summary>
    private static string Card(string name, int catId, int instance = 1) => $"@[{name}@:{catId * 2},{instance}:@]";

    private sealed class Lines
    {
        public readonly List<LogLine> All = [];
        public DateTime Clock = T0;
        public Lines Add(string text, int seconds = 2)
        {
            All.Add(new LogLine(Clock, text));
            Clock = Clock.AddSeconds(seconds);
            return this;
        }
    }

    private static GameEvent[] Events(GameLog log, string kind) => [.. log.Events.Where(e => e.K == kind)];
    private static string? Name(GameLog log, int? c) => c is { } i ? log.Cards[i].Name : null;
    private static int? Id(GameLog log, int? c) => c is { } i ? log.Cards[i].MtgoId : null;

    [Fact]
    public void Lines_become_events_from_my_side_with_no_names()
    {
        var l = new Lines()
            .Add("@PAlice chooses to play first.")
            .Add("@PAlice begins the game with seven cards in hand.")
            .Add("@PBob begins the game with seven cards in hand.")
            .Add("Turn 1: Alice")
            .Add($"@PAlice plays {Card("Mountain", 100)}.")
            .Add($"@PAlice casts {Card("Monastery Swiftspear", 200)}.")
            .Add("Turn 1: Bob")
            .Add("@PBob draws a card.")
            .Add($"@PBob plays {Card("Island", 300)}.")
            .Add($"@PBob casts {Card("Spell Pierce", 400)} targeting {Card("Lightning Bolt", 500)}.")
            .Add($"@PAlice counters {Card("Lightning Bolt", 500)} with {Card("Spell Pierce", 400)}.")
            .Add("Turn 2: Alice")
            .Add("Turn 2: Alice")                                               // a reconnect repeats it
            .Add("@PAlice draws a card.")
            .Add($"@PAlice casts {Card("Lightning Bolt", 500, 2)} targeting @PBob.")
            .Add($"@PBob is being attacked by {Card("Monastery Swiftspear", 200)}")
            .Add($"{Card("Delver of Secrets", 600)} blocks {Card("Monastery Swiftspear", 200)}.")
            .Add($"@PAlice puts a triggered ability from {Card("Monastery Swiftspear", 200)} onto the stack (Prowess).")
            .Add($"@PBob's {Card("Kitesail Freebooter", 700)} creates two Otter Tokens.")
            .Add($"@PBob discards {Card("Island", 300, 3)}.")
            .Add($"@PAlice mills {Card("Mountain", 100, 4)}, {Card("Fable of the Mirror-Breaker", 800)}, and {Card("Shock", 900)}.")
            .Add($"@PAlice returns {Card("Delver of Secrets", 600)} to its owner's hand with {Card("Unsummon", 1000)}.")
            .Add("@PAlice draws two cards with " + Card("Expressive Iteration", 1100) + ".")
            .Add("@PBob has conceded from the game.");

        var log = MtgoGameLogBuilder.Build(l.All, "Alice", "Bob")!;

        Assert.Equal([1, 2, 3], Events(log, "turn").Select(e => e.T));
        Assert.Equal(["me", "opp", "me"], Events(log, "turn").Select(e => e.P));
        Assert.Equal([("me", "Mountain"), ("opp", "Island")], Events(log, "land").Select(e => (e.P!, Name(log, e.C)!)));
        var pierce = Events(log, "cast").Single(e => Name(log, e.C) == "Spell Pierce");
        Assert.Equal(("opp", "Lightning Bolt"), (pierce.P, Name(log, pierce.Tc)));
        var bolt = Events(log, "cast").Single(e => Name(log, e.C) == "Lightning Bolt");
        Assert.Equal(("me", "opp"), (bolt.P, bolt.Tp));
        Assert.Equal("Lightning Bolt", Name(log, Events(log, "countered").Single().C));
        Assert.Equal(("me", "Monastery Swiftspear"), (Events(log, "attack").Single().P, Name(log, Events(log, "attack").Single().C)));
        var block = Events(log, "block").Single();
        Assert.Equal(("opp", "Delver of Secrets", "Monastery Swiftspear"), (block.P, Name(log, block.C), Name(log, block.Tc)));   // the defender blocks
        Assert.Equal("Monastery Swiftspear", Name(log, Events(log, "ability").Single().C));
        Assert.Equal(("opp", 2), (Events(log, "token").Single().P, Events(log, "token").Single().N));
        Assert.Equal("opp", Events(log, "discard").Single().P);
        Assert.Equal(3, Events(log, "mill").Length);
        Assert.Equal(("hand", "Delver of Secrets"), (Events(log, "return").Single().To, Name(log, Events(log, "return").Single().C)));
        Assert.Equal(4, Events(log, "draw").Length);                                     // 1 + 1 + 2, none named
        Assert.All(Events(log, "draw"), e => Assert.Null(e.C));
        Assert.Equal(200, Id(log, Events(log, "attack").Single().C));                    // log id / 2 = catalog id
        Assert.Null(log.OpeningHand);
        Assert.All(log.Events, e => Assert.Contains(e.P, new string?[] { "me", "opp", null }));
        Assert.Single(log.Cards, c => c.Name == "Lightning Bolt");                       // each card listed once
    }

    private static AgentHand Hand(DateTime at, params int[] cards) => new(1, "tok", 9, 0, at, cards);

    [Fact]
    public void The_add_on_gives_the_kept_hand_and_names_my_draws()
    {
        var l = new Lines()
            .Add("@PBob chooses to play first.")
            .Add("@PAlice mulligans to six cards.")
            .Add("@PAlice puts a card on the bottom of their library and begins the game with six cards in hand.")
            .Add("@PBob begins the game with seven cards in hand.")
            .Add("Turn 1: Bob", 10)
            .Add("Turn 2: Alice")
            .Add("@PAlice draws a card.", 3)
            .Add($"@PAlice plays {Card("Mountain", 100)}.", 10)
            .Add("Turn 3: Bob", 10)
            .Add("Turn 4: Alice")
            .Add("@PAlice draws a card.", 3)
            .Add($"@PAlice returns {Card("Swiftspear", 200)} to its owner's hand with {Card("Unsummon", 300)}.", 3)
            .Add("@PBob wins the game.");
        var t = l.All.GroupBy(x => x.Text).ToDictionary(g => g.Key, g => g.First().Time);
        var kept = t["@PAlice puts a card on the bottom of their library and begins the game with six cards in hand."];
        var draw1 = t["@PAlice draws a card."];
        var hands = new[]
        {
            Hand(T0.AddSeconds(-1), 1, 2, 3, 4, 5, 6, 7),                  // the first seven
            Hand(T0.AddSeconds(2), 11, 12, 13, 14, 15, 16, 100),            // the second seven (mulligan)
            Hand(kept.AddSeconds(1), 11, 12, 13, 14, 15, 100),              // the six kept
            Hand(draw1.AddSeconds(4), 11, 12, 13, 14, 15, 42),              // drew 42, played the Mountain
            Hand(draw1.AddSeconds(29), 11, 12, 13, 14, 15, 42, 77, 200),    // drew 77, but a card came back too
            Hand(T0.AddHours(3), 1),                                        // another game's: ignored
        };

        var log = MtgoGameLogBuilder.Build(l.All, "Alice", "Bob", hands)!;

        Assert.Equal([11, 12, 13, 14, 15, 100], log.OpeningHand!.Select(i => log.Cards[i].MtgoId!.Value));
        var draws = Events(log, "draw");
        Assert.Equal(42, Id(log, draws[0].C));
        Assert.Null(draws[1].C);                                           // the return makes that window unsure
    }

    [Fact]
    public void Without_the_add_on_or_a_matching_hand_nothing_is_guessed()
    {
        var l = new Lines()
            .Add("@PAlice chooses to play first.")
            .Add("@PAlice begins the game with seven cards in hand.")
            .Add("Turn 1: Alice")
            .Add("@PAlice wins the game.");
        Assert.Null(MtgoGameLogBuilder.Build(l.All, "Alice", "Bob")!.OpeningHand);
        Assert.Null(MtgoGameLogBuilder.Build(l.All, "Alice", "Bob", [Hand(T0, 1, 2, 3)])!.OpeningHand);   // 3 cards ≠ 7 kept
        Assert.Null(MtgoGameLogBuilder.Build([], "Alice", "Bob"));
    }

    [Fact]
    public void A_match_record_carries_each_games_log_without_player_names()
    {
        var b = new LogBuilder().Start()
            .Game("Me", true, "@PMe wins the game.")
            .Game("Opp", true, "@PMe has conceded from the game.")
            .Line("@POpp wins the match 2-0");
        var log = MtgoGameLog.Parse(MtgoGameLog.Read(b.Bytes()), "Me")!;
        var h = new HistoryMatch(5, 0, b.Clock.AddMinutes(-30), 0, 2, 2, new HistoryEventInfo(null, "Play up to 5 rounds", "CSTANDARD", "Standard", 1, 0, b.Clock, null, null));

        var r = MtgoMatchBuilder.FromHistory(h, MtgoMatchBuilder.Places([h])[5], log, null, TimeZoneInfo.Utc, "t");

        Assert.All(r.Games, g => Assert.NotNull(g.Log));
        Assert.Equal([3, 3], r.Games.Select(g => g.Log!.Events.Count(e => e.K == "turn") / 2));
        Assert.Equal(GameEndReason.Concede, r.Games[1].EndReason);
        var json = ContractJson.SerializeOne(r);
        Assert.DoesNotContain("\"Opp\"", json);
        Assert.DoesNotContain("\"Me\"", json);
    }

    [Fact]
    public void Hand_lines_reach_the_hints_and_are_taken_once()
    {
        var hints = new MtgoAgentHints();
        var line = new AgentMessage(AgentMessage.HandKind, Hand: new AgentHand(7, "abc", 1, 2, T0, [1, 2])).ToLine();
        hints.PutHand(AgentMessage.Parse(line)!.Hand!);
        hints.PutHand(new AgentHand(8, null, 1, 2, T0, [3]));

        var taken = hints.TakeHands();
        Assert.Equal([1, 2], taken["abc"].Single().Cards);
        Assert.Single(taken["8"]);
        Assert.Empty(hints.TakeHands());
    }
}

/// <summary>Builds every local MTGO game's log (aggregates only; skipped where MTGO isn't installed).</summary>
public class RealGameLogsProbe(ITestOutputHelper output)
{
    [Fact]
    public void Local_games_build_logs()
    {
        var folders = MtgoPaths.DataFolders(MtgoPaths.DefaultRoot());
        if (folders.Count == 0) return;
        var files = folders.SelectMany(f => new DirectoryInfo(f).EnumerateFiles("Match_GameLog_*.dat"))
            .GroupBy(f => f.Name).Select(g => g.MaxBy(f => f.LastWriteTimeUtc)!).ToList();
        var logs = files.Select(f => MtgoGameLog.Read(File.ReadAllBytes(f.FullName))).Where(l => !l.Legacy).ToList();
        var me = MtgoGameLog.GuessMe(logs.Take(200));
        Assert.NotNull(me);
        var games = logs.Select(l => MtgoGameLog.Parse(l, me!)).OfType<LogMatch>()
            .SelectMany(m => m.Games.Select(g => MtgoGameLogBuilder.Build(g.Lines ?? [], me!, m.Opponent))).ToList();
        var built = games.OfType<GameLog>().ToList();
        var sizes = built.Select(g => System.Text.Json.JsonSerializer.Serialize(g).Length).Order().ToList();
        output.WriteLine($"games {games.Count}, with a log {built.Count}, events {built.Sum(g => g.Events.Count)}, " +
                         $"size median {sizes[sizes.Count / 2] / 1024.0:F1} KB, max {sizes[^1] / 1024.0:F1} KB");
        output.WriteLine("kinds " + string.Join(" ", built.SelectMany(g => g.Events).GroupBy(e => e.K).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}={g.Count()}")));
        output.WriteLine($"unnamed cards {built.Sum(g => g.Cards.Count(c => c.Name is null))} of {built.Sum(g => g.Cards.Count)}; events without a player {built.Sum(g => g.Events.Count(e => e.P is null))}");
        Assert.True(built.Count >= games.Count * 0.95);
        Assert.All(built, g => Assert.DoesNotContain(g.Events, e => e.P is not (null or "me" or "opp")));
    }
}
