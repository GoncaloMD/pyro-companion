using Companion.Contracts;

namespace Companion.Sources.Mtgo.Tests;

public class GameLogTests
{
    private static LogMatch Parse(LogBuilder b, int truncate = 0) => MtgoGameLog.Parse(MtgoGameLog.Read(b.Bytes(truncate)), "Me")!;

    [Fact]
    public void A_three_game_match_reads_from_my_side()
    {
        var b = new LogBuilder().Start()
            .Game("Me", play: true, "@PMe wins the game.", myHand: "six")
            .Game("Opp", play: true, "@POpp has conceded from the game.")
            .Game("Me", play: false, "@PMe has lost the game due to inaction.")
            .Line("@PMe wins the match 2-1");
        var m = Parse(b);

        Assert.Equal("Opp", m.Opponent);
        Assert.Equal(b.Token, m.Token);
        Assert.Equal([GameResult.Win, GameResult.Win, GameResult.Loss], m.Games.Select(g => g.Result));
        Assert.Equal([GameEndReason.Game, GameEndReason.Concede, GameEndReason.Timeout], m.Games.Select(g => g.EndReason));
        Assert.Equal([true, false, false], m.Games.Select(g => g.OnPlay));
        Assert.Equal(1, m.Games[0].Mulligans);
        Assert.Equal(3, m.Games[0].Turns);
        Assert.Equal((2, 1), m.MatchLine);
        Assert.False(m.OpponentLeft);
    }

    [Fact]
    public void Only_cards_a_player_plays_or_casts_are_theirs()
    {
        var m = Parse(new LogBuilder().Start().Game("Me", true, "@PMe wins the game."));
        Assert.Equal([204784], m.MyCardIds);                                   // not the attacker named in my line
        Assert.Equal([(194000, "Lightning Bolt")], m.Games[0].OppCards);       // once, though cast each turn
    }

    [Fact]
    public void A_reconnect_repeats_the_choice_inside_the_same_game()
    {
        var b = new LogBuilder().Start()
            .Line("@POpp chooses to play first.")
            .Line("@PMe begins the game with seven cards in hand.")
            .Line("Turn 1: Opp")
            .Line("@PMe has lost connection to the game.")
            .Line("@P@PMe joined the game.")
            .Line("@POpp chooses to play first.")                 // repeated by MTGO after the reconnect
            .Line("@PMe begins the game with seven cards in hand.")
            .Line("Turn 2: Me")
            .Line("@POpp wins the game.")
            .Game("Me", true, "@PMe wins the game.")
            .Game("Opp", false, "@POpp loses the game.");
        var m = Parse(b);
        Assert.Equal(3, m.Games.Count);
        Assert.Equal([GameResult.Loss, GameResult.Win, GameResult.Win], m.Games.Select(g => g.Result));
        Assert.False(m.ILostConnection);
    }

    [Fact]
    public void My_connection_loss_without_a_return_is_kept()
    {
        var m = Parse(new LogBuilder().Start().Game("Me", true, "@PMe wins the game.").Line("@POpp chooses to play first.").Line("@PMe has lost connection to the game."));
        Assert.True(m.ILostConnection);
        Assert.Equal(GameResult.Unknown, m.Games[1].Result);
    }

    [Fact]
    public void The_opponent_leaving_mid_game_counts_but_leaving_after_it_does_not()
    {
        var after = Parse(new LogBuilder().Start().Game("Me", true, "@PMe wins the game.").Line("@POpp has left the game."));
        Assert.False(after.OpponentLeft);
        var during = Parse(new LogBuilder().Start().Line("@PMe chooses to play first.").Line("@POpp has left the game.").Line("@POpp has lost the game due to disconnection time out."));
        Assert.True(during.OpponentLeft);
        Assert.Equal(GameEndReason.Disconnect, during.Games[0].EndReason);
        Assert.Equal(GameResult.Win, during.Games[0].Result);
    }

    [Fact]
    public void A_server_restart_draws_the_game_and_a_new_one_follows()
    {
        var m = Parse(new LogBuilder().Start()
            .Line("@PMe chooses to play first.")
            .Line("The server is restarting. Your current match game will draw.")
            .Game("Me", true, "@PMe wins the game."));
        Assert.Equal([GameResult.Draw, GameResult.Win], m.Games.Select(g => g.Result));
    }

    [Fact]
    public void A_half_written_last_record_is_left_for_the_next_read()
    {
        var b = new LogBuilder().Start().Game("Me", true, "@PMe wins the game.");
        var whole = MtgoGameLog.Read(b.Bytes());
        var cut = MtgoGameLog.Read(b.Bytes(truncate: 3));
        Assert.Equal(whole.Lines.Count - 1, cut.Lines.Count);
        Assert.Equal("Me wins the game.", whole.Lines[^1].Text);
    }

    [Fact]
    public void Logs_without_me_or_without_a_guid_header_are_skipped()
    {
        Assert.Null(MtgoGameLog.Parse(MtgoGameLog.Read(new LogBuilder().Start("A", "B").Bytes()), "Me"));
        Assert.True(MtgoGameLog.Read([1, 0, 3, (byte)'a', (byte)'b', (byte)'c']).Legacy);
    }

    [Fact]
    public void My_name_is_the_player_in_most_logs()
    {
        var logs = new[] { ("Me", "A"), ("Me", "B"), ("C", "Me"), ("D", "E") }
            .Select(p => MtgoGameLog.Read(new LogBuilder().Start(p.Item1, p.Item2).Bytes())).ToList();
        Assert.Equal("Me", MtgoGameLog.GuessMe(logs));
        Assert.Null(MtgoGameLog.GuessMe(logs.Take(2)));                       // too few to tell
    }

    [Fact]
    public void The_file_name_carries_the_token()
    {
        Assert.Equal("c47f489e-7e72-41ce-a0cd-f6af5aedd5bf", MtgoGameLog.TokenOf("Match_GameLog_c47f489e-7e72-41ce-a0cd-f6af5aedd5bf.dat"));
        Assert.Null(MtgoGameLog.TokenOf("grouping x.xml"));
    }
}

public class HistoryTests
{
    private static readonly DateTime T = new(2026, 11, 26, 15, 20, 0);

    [Fact]
    public void Tournaments_are_flattened_and_standalone_matches_kept()
    {
        var bytes = NrbfWriter.Write([
            NrbfWriter.Tournament(12859852, "Limited Preliminary", "S6TRK", T,
                NrbfWriter.Match(291260725, T, 2, 1, 3, "Limited Preliminary", "S6TRK", round: 1, level: 2),
                NrbfWriter.Match(291260800, T.AddHours(1), 0, 2, 2, "Limited Preliminary", "S6TRK", round: 2, level: 2)),
            NrbfWriter.Match(291270000, T.AddHours(3), 2, 0, 2),
        ]);
        var matches = MtgoHistory.Read(bytes);

        Assert.Equal([291260725, 291260800, 291270000], matches.Select(m => m.Id));
        var first = matches[0];
        Assert.Equal((1, 2, 1, 3), (first.Round, first.GameWins, first.GameLosses, first.GameCount));
        Assert.Equal(12859852, first.Event.TournamentId);
        Assert.Equal("Limited Preliminary", first.Event.Description);
        Assert.Equal("S6TRK", first.Event.GameStructureCode);
        Assert.Equal(T, first.StartTime);
        Assert.Null(matches[2].Event.TournamentId);
        Assert.Equal("Standard", matches[2].Event.GameStructureName);
    }

    [Fact]
    public void A_malformed_history_fails_cleanly()
    {
        var bytes = NrbfWriter.Write([NrbfWriter.Match(1, T, 2, 0, 2)]);
        Assert.Throws<InvalidDataException>(() => MtgoHistory.Read(bytes[..(bytes.Length / 2)]));
    }
}

public class DeckFileTests
{
    private static string Xml(string name, string type, string format, string time, params (int Id, int Qty, bool Side)[] items) =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <CardGrouping Name="{name}" NetDeckId="{name.Length}" GroupingType="{type}" FormatCode="{format}" Timestamp="{time}">
        {string.Concat(items.Select(i => $"<Item CatId=\"{i.Id}\" Quantity=\"{i.Qty}\" IsSideboard=\"{(i.Side ? "true" : "false")}\" Annotation=\"0\" />"))}
        </CardGrouping>
        """;

    [Fact]
    public void Decks_are_read_and_binders_skipped()
    {
        var d = MtgoDeckFile.Read(Xml("Izzet", "Deck", "CSTANDARD", "2026-11-27T01:09:57.145Z", (102392, 4, false), (97000, 2, true)))!;
        Assert.Equal(("Izzet", "CSTANDARD", false), (d.Name, d.FormatCode, d.IsLimited));
        Assert.Equal(4, d.Main[102392]);
        Assert.Equal(2, d.Side[97000]);
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 1, 9, 57, 145, TimeSpan.Zero), d.SavedAt);
        Assert.Null(MtgoDeckFile.Read(Xml("New Binder", "Binder", "", "2026-12-03T00:13:27Z", (1, 1, false))));
        Assert.Null(MtgoDeckFile.Read("<not xml"));
    }

    [Fact]
    public void The_deck_holding_most_of_my_cards_in_the_format_is_picked()
    {
        var start = new DateTimeOffset(2026, 11, 26, 15, 20, 0, TimeSpan.Zero);
        var mono = MtgoDeckFile.Read(Xml("Mono", "Deck", "CSTANDARD", "2026-11-01T00:00:00Z", (1, 4, false), (2, 4, false), (3, 4, false)))!;
        var other = MtgoDeckFile.Read(Xml("Other", "Deck", "CSTANDARD", "2026-11-02T00:00:00Z", (1, 4, false), (9, 4, false)))!;
        var modern = MtgoDeckFile.Read(Xml("Modern", "Deck", "CMODERN", "2026-11-03T00:00:00Z", (1, 4, false), (2, 4, false), (3, 4, false), (4, 4, false)))!;
        var sealedDeck = MtgoDeckFile.Read(Xml("2026.11.26-TRKx6-S-02", "Deck", "CFREEFORM", "2026-11-26T15:15:00Z", (1, 1, false), (2, 1, false), (3, 1, false)))!;
        var oldSealed = MtgoDeckFile.Read(Xml("old", "Deck", "", "2026-11-20T15:15:00Z", (1, 1, false), (2, 1, false), (3, 1, false), (4, 1, false)))!;
        HashSet<int> seen = [2, 4, 6, 8];   // log ids: 2 × MTGO's

        var decks = new[] { mono, other, modern, sealedDeck, oldSealed };
        Assert.Same(mono, MtgoDeckFile.Pick(decks, "CSTANDARD", start, seen));
        Assert.Same(modern, MtgoDeckFile.Pick(decks, "CMODERN", start, seen));
        Assert.Same(sealedDeck, MtgoDeckFile.Pick(decks, "S6TRK", start, seen));
        Assert.Null(MtgoDeckFile.Pick(decks, "CPIONEER", start, seen));
        Assert.Null(MtgoDeckFile.Pick(decks, "CSTANDARD", start, new HashSet<int> { 20 }));
    }

    [Fact]
    public void The_guess_at_the_start_takes_the_deck_saved_as_I_joined_not_one_from_before_the_room_opened()
    {
        // Recorded 2026-12-04: the room opened 14:47 (the history's start), I joined with my clipboard deck and MTGO
        // saved it at 14:56:58, game 1 began 14:57:05. A start + 5 min bound picked an older deck instead
        MtgoDeck Deck(string name, string saved) => new(name, name, "CSTANDARD", DateTimeOffset.Parse(saved),
            new Dictionary<int, int> { [1] = 4 }, new Dictionary<int, int>());
        var older = Deck("Mission", "2026-11-27T01:09:57Z");
        var joined = Deck("Clipboard", "2026-12-04T14:56:58Z");
        var later = Deck("Edited mid-match", "2026-12-04T15:10:00Z");
        var start = DateTimeOffset.Parse("2026-12-04T14:47:21Z");
        var firstGame = DateTimeOffset.Parse("2026-12-04T14:57:05Z");

        Assert.Same(joined, MtgoDeckFile.Latest([older, joined, later], "CSTANDARD", start, firstGame));
        Assert.Same(older, MtgoDeckFile.Latest([older, later], "CSTANDARD", start, firstGame));   // never one saved after the game began
    }
}

public class MatchBuilderTests
{
    private static readonly DateTime T = new(2026, 11, 26, 15, 20, 0);

    private static HistoryMatch H(int id, DateTime start, int w, int l, int games, string description = "Play up to 5 rounds", string code = "CSTANDARD", int? tournament = null, int round = 0, int level = 1) =>
        new(id, round, start, w, l, games, new HistoryEventInfo(tournament, description, code, code == "CSTANDARD" ? "Standard" : code, level, 0, start, null, null));

    [Fact]
    public void Leagues_are_runs_of_five_keyed_by_their_first_match()
    {
        var history = Enumerable.Range(0, 7).Select(i => H(100 + i, T.AddHours(i), 2, 0, 2))
            .Append(H(200, T.AddHours(2.5), 2, 0, 2, "waiting for a friend"))
            .Append(H(300, T.AddHours(1.5), 2, 1, 3, "Limited Preliminary", "S6TRK", tournament: 12859852, round: 2, level: 2))
            .Append(H(400, T.AddHours(4.5), 2, 0, 2, "This league has three matches", "CMODERN"))
            .Append(H(500, T.AddDays(30), 2, 0, 2))
            .ToList();
        var places = MtgoMatchBuilder.Places(history);

        Assert.Equal(new MtgoEventPlace(EventKind.League, "Standard League", "league-100", 1), places[100]);
        Assert.Equal(new MtgoEventPlace(EventKind.League, "Standard League", "league-100", 5), places[104]);
        Assert.Equal(new MtgoEventPlace(EventKind.League, "Standard League", "league-105", 1), places[105]);
        Assert.Equal("league-105", places[106].ExternalId);
        Assert.Equal("league-500", places[500].ExternalId);                        // after the gap: a new league
        Assert.Equal(new MtgoEventPlace(EventKind.Play, "Standard", null, null), places[200]);   // never the room's text
        Assert.Equal(new MtgoEventPlace(EventKind.Tournament, "Limited Preliminary", "12859852", 2), places[300]);
        Assert.Equal("league-400", places[400].ExternalId);
    }

    [Fact]
    public void Logs_pair_with_history_by_time_and_game_count()
    {
        LogMatch Log(string token, DateTime first, int games) => new(token, "Opp",
            [.. Enumerable.Range(1, games).Select(n => new LogGame(n, GameResult.Win, GameEndReason.Game, true, 0, 5, [], first, first))],
            null, first, first.AddMinutes(20), false, false, new HashSet<int>());
        var history = new[] { H(1, T, 2, 0, 2), H(2, T.AddMinutes(30), 2, 1, 3) };
        var logs = new[] { Log("a", T.AddSeconds(19), 2), Log("b", T.AddMinutes(30).AddSeconds(25), 3), Log("c", T.AddMinutes(30).AddSeconds(20), 2), Log("d", T.AddHours(5), 2) };

        var pairs = MtgoMatchBuilder.Pair(history, logs);
        Assert.Equal("a", pairs[1].Token);
        Assert.Equal("b", pairs[2].Token);                                          // the game count beats the closer time
    }

    [Fact]
    public void A_history_match_with_its_log_and_deck_becomes_a_record()
    {
        var b = new LogBuilder().Start()
            .Game("Me", true, "@PMe wins the game.")
            .Game("Opp", true, "@PMe has conceded from the game.")
            .Game("Me", false, "@POpp loses the game.")
            .Line("@PMe wins the match 2-1");
        var log = MtgoGameLog.Parse(MtgoGameLog.Read(b.Bytes()), "Me")!;
        var deck = new MtgoDeck("Izzet", "1", "CSTANDARD", DateTimeOffset.MinValue, new Dictionary<int, int> { [102392] = 4 }, new Dictionary<int, int> { [97000] = 2 });
        var h = H(291260725, T, 2, 1, 3, "Limited Preliminary", "CSTANDARD", tournament: 12859852, round: 3, level: 2);
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+1", TimeSpan.FromHours(1), "UTC+1", "UTC+1");

        var r = MtgoMatchBuilder.FromHistory(h, MtgoMatchBuilder.Places([h])[h.Id], log, deck, zone, "test");

        Assert.Equal(("mtgo", "mtgo-gamelog", "291260725", b.Token, "12859852"), (r.Source, r.SourceDetail, r.ExternalMatchId, r.ExternalMatchToken, r.ExternalEventId));
        Assert.Equal((EventKind.Tournament, "Limited Preliminary", "CSTANDARD", (int?)3), (r.EventKind, r.EventName, r.FormatHint, r.Round));
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 14, 20, 0, TimeSpan.Zero), r.StartedAt);   // local → UTC
        Assert.Equal(MatchOutcome.Win, r.Outcome);
        Assert.Null(r.Special);
        Assert.Equal([GameResult.Win, GameResult.Loss, GameResult.Win], r.Games.Select(g => g.Result));
        Assert.Equal(97000, r.Games[0].OppCardsSeen.Single().MtgoId);
        Assert.Equal(("Izzet", 102392, 97000), (r.MyDeck!.Name, r.MyDeck.Main.Single().MtgoId, r.MyDeck.Side.Single().MtgoId));
        Assert.Equal(new Completeness(true, true, true, true, true), r.Completeness);
    }

    [Fact]
    public void The_history_fills_games_a_log_cut_short()
    {
        GameRecord G(int n, GameResult r) => new(n, r, null, true, 0, 5, [], null);
        Assert.Equal([GameResult.Win, GameResult.Loss, GameResult.Win],
            MtgoMatchBuilder.Fill([G(1, GameResult.Win), G(2, GameResult.Loss), G(3, GameResult.Unknown)], 2, 1).Select(g => g.Result));
        Assert.Equal([GameResult.Loss, GameResult.Win, GameResult.Win],
            MtgoMatchBuilder.Fill([G(1, GameResult.Loss), G(2, GameResult.Win)], 2, 1).Select(g => g.Result));
        var mixed = MtgoMatchBuilder.Fill([G(1, GameResult.Unknown)], 1, 1);                 // two answers fit: left alone
        Assert.Equal([GameResult.Unknown], mixed.Select(g => g.Result));
    }

    [Fact]
    public void Matches_without_games_become_special_results()
    {
        var zone = TimeZoneInfo.Utc;
        var tournament = H(1, T, 2, 0, 0, "Challenge", tournament: 5, round: 1, level: 2);
        var bye = MtgoMatchBuilder.FromHistory(tournament, MtgoMatchBuilder.Places([tournament])[1], null, null, zone, "t");
        Assert.Equal((SpecialResult.Bye, MatchOutcome.Win, "mtgo-history"), (bye.Special!.Value, bye.Outcome!.Value, bye.SourceDetail));

        var league = H(2, T, 0, 1, 0);
        var conceded = MtgoMatchBuilder.FromHistory(league, MtgoMatchBuilder.Places([league])[2], null, null, zone, "t");
        Assert.Equal((SpecialResult.ConcededBeforeGame1, MatchOutcome.Loss), (conceded.Special!.Value, conceded.Outcome!.Value));
    }

    [Fact]
    public void An_opponent_timing_out_on_a_game_I_won_is_opponent_left()
    {
        var log = MtgoGameLog.Parse(MtgoGameLog.Read(new LogBuilder().Start()
            .Game("Me", true, "@PMe wins the game.")
            .Line("@POpp chooses to play first.")
            .Line("@POpp has lost connection to the game.")
            .Line("@POpp has lost the game due to disconnection time out.").Bytes()), "Me")!;
        var h = H(3, T, 2, 0, 2);
        var r = MtgoMatchBuilder.FromHistory(h, MtgoMatchBuilder.Places([h])[3], log, null, TimeZoneInfo.Utc, "t");
        Assert.Equal(SpecialResult.OpponentLeft, r.Special);
    }

    /// <summary>
    /// A match clock running out (match 291488155, 2026-12-09): MTGO scores the game in progress for the other player,
    /// writes "Match Tied 1-1" and keeps the history at 1-1, but the player out of time lost the match.
    /// </summary>
    [Fact]
    public void The_opponents_clock_running_out_wins_me_the_match_at_one_all()
    {
        var log = MtgoGameLog.Parse(MtgoGameLog.Read(new LogBuilder().Start()
            .Game("Me", true, "@PMe has conceded from the game.")
            .Line("@PMe chooses to play first.")
            .Line("Turn 1: Me")
            .Line("@POpp has run out of time and has lost the match.")
            .Line("@PMe wins the game.")
            .Line("Match Tied 1-1").Bytes()), "Me")!;
        Assert.False(log.ClockRanOut);
        var h = H(4, T, 1, 1, 2);
        var r = MtgoMatchBuilder.FromHistory(h, MtgoMatchBuilder.Places([h])[4], log, null, TimeZoneInfo.Utc, "t");
        Assert.Equal((SpecialResult.OpponentTimedOut, MatchOutcome.Win), (r.Special!.Value, r.Outcome!.Value));
        Assert.Equal([GameResult.Loss, GameResult.Win], r.Games.Select(g => g.Result));
        Assert.Equal(GameEndReason.Timeout, r.Games[^1].EndReason);
    }

    [Fact]
    public void My_clock_running_out_loses_me_the_match_and_the_game_in_progress()
    {
        var log = MtgoGameLog.Parse(MtgoGameLog.Read(new LogBuilder().Start()
            .Game("Me", true, "@PMe wins the game.")
            .Line("@POpp chooses to play first.")
            .Line("@PMe has run out of time and has lost the match.")
            .Line("@POpp wins the game.").Bytes()), "Me")!;
        Assert.True(log.ClockRanOut);
        var h = H(5, T, 1, 1, 2);
        var r = MtgoMatchBuilder.FromHistory(h, MtgoMatchBuilder.Places([h])[5], log, null, TimeZoneInfo.Utc, "t");
        Assert.Equal((SpecialResult.SelfTimedOut, MatchOutcome.Loss), (r.Special!.Value, r.Outcome!.Value));
        Assert.Equal([GameResult.Win, GameResult.Loss], r.Games.Select(g => g.Result));
    }

    [Fact]
    public void A_log_never_closed_is_an_incomplete_record_keyed_by_its_guid()
    {
        var b = new LogBuilder().Start().Game("Me", true, "@PMe wins the game.").Line("@POpp chooses to play first.");
        var log = MtgoGameLog.Parse(MtgoGameLog.Read(b.Bytes()), "Me")!;
        var r = MtgoMatchBuilder.Incomplete(log, null, TimeZoneInfo.Utc, "t");
        Assert.Equal((b.Token, b.Token, EventKind.Unknown, (MatchOutcome?)null, (SpecialResult?)SpecialResult.SelfDisconnect),
                     (r.ExternalMatchId, r.ExternalMatchToken, r.EventKind, r.Outcome, r.Special));
        Assert.False(r.Completeness.ResultsCertain);
    }
}
