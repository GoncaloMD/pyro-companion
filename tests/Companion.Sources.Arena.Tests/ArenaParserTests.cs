using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

public class ArenaParserTests
{
    private static ArenaLogParser.Result Parse(bool includeOpen = false) =>
        ArenaLogParser.ParseText(new StringReader(SyntheticLog.Text), cards: null, "test", includeOpen);

    [Fact]
    public void Reads_one_line_and_multi_line_entries_and_skips_noise()
    {
        var r = Parse();
        Assert.Equal(0, r.Stats.BadJson);
        Assert.Equal(12, r.Stats.Entries);
    }

    [Fact]
    public void Assembles_the_completed_match_with_final_results_per_game()
    {
        var m = Assert.Single(Parse().Matches);
        Assert.Equal("M-1", m.ExternalMatchId);
        Assert.Equal(EventKind.Ladder, m.EventKind);
        Assert.Equal(MatchOutcome.Win, m.Outcome);
        Assert.Equal([GameResult.Win, GameResult.Loss, GameResult.Win], m.Games.Select(g => g.Result));
        Assert.Equal([GameEndReason.Concede, GameEndReason.Game, GameEndReason.Game], m.Games.Select(g => g.EndReason));
        Assert.True(m.Completeness.ResultsCertain);
    }

    [Fact]
    public void Play_draw_comes_from_turn_one_against_my_seat()
    {
        var m = Assert.Single(Parse().Matches);
        Assert.Equal([false, true, true], m.Games.Select(g => g.OnPlay));
    }

    [Fact]
    public void Counts_mulligans_from_my_decisions()
    {
        var m = Assert.Single(Parse().Matches);
        Assert.Equal([1, 0, 0], m.Games.Select(g => g.Mulligans));
    }

    [Fact]
    public void Opponent_cards_are_public_cards_not_owned_by_me_per_game()
    {
        var m = Assert.Single(Parse().Matches);
        Assert.Equal([900], m.Games[0].OppCardsSeen.Select(c => c.ArenaId!.Value));
        Assert.Equal([902], m.Games[1].OppCardsSeen.Select(c => c.ArenaId!.Value));
    }

    [Fact]
    public void Deck_comes_from_connect_resp_with_a_fingerprint()
    {
        var deck = Assert.Single(Parse().Matches).MyDeck!;
        Assert.Equal(3, deck.Main.Sum(c => c.Qty));
        Assert.Equal(1, deck.Side.Sum(c => c.Qty));
        Assert.Equal(DeckFingerprint.Compute(deck.Main), deck.Fingerprint);
    }

    [Fact]
    public void The_deck_submitted_after_sideboarding_gives_the_next_games_changes()
    {
        var games = Assert.Single(Parse().Matches).Games;
        Assert.Null(games[0].MyDeckChanges);                                     // game 1: nothing to compare
        var changes = games[1].MyDeckChanges!.ToDictionary(c => c.ArenaId!.Value, c => c.Qty);
        Assert.Equal(new Dictionary<int, int> { [101] = -1, [102] = -1, [103] = 2 }, changes);
        Assert.Null(games[2].MyDeckChanges);                                     // no submission seen before game 3
    }

    [Fact]
    public void An_open_match_is_only_emitted_on_request_and_marked_uncertain()
    {
        Assert.Single(Parse(includeOpen: false).Matches);
        var all = Parse(includeOpen: true).Matches;
        var open = Assert.Single(all, m => m.ExternalMatchId == "M-2");
        Assert.Equal(EventKind.Draft, open.EventKind);
        Assert.False(open.Completeness.ResultsCertain);
    }

    [Theory]
    [InlineData("Traditional_Ladder", EventKind.Ladder)]
    [InlineData("Timeless_Ladder", EventKind.Ladder)]
    [InlineData("PremierDraft_MKM_20260201", EventKind.Draft)]
    [InlineData("QuickDraft_SOS_20260430", EventKind.Draft)]
    [InlineData("Play_Brawl", EventKind.Play)]
    [InlineData("Play", EventKind.Play)]
    [InlineData("Historic_Play", EventKind.Play)]
    [InlineData("Explorer_Play", EventKind.Play)]
    [InlineData("Timeless_Play", EventKind.Play)]
    [InlineData("Traditional_Explorer_Play", EventKind.Play)]
    [InlineData("Constructed_BestOf3", EventKind.Play)]
    [InlineData("DirectGame", EventKind.Play)]
    [InlineData("Traditional_Explorer_Ladder", EventKind.Ladder)]
    [InlineData("Brawl_Best3", EventKind.Unknown)]
    [InlineData(null, EventKind.Unknown)]
    public void Event_kind_from_event_id(string? eventId, EventKind expected) =>
        Assert.Equal(expected, ArenaMatchAssembler.KindOf(eventId));
}

public class ArenaDeckOrderTests
{
    /// <summary>Arena 2026-12 (seen in a real draft log): the GRE ConnectResp with my deck comes before the room's Playing state.</summary>
    [Fact]
    public void A_deck_sent_before_the_match_opens_belongs_to_that_match()
    {
        var lines = SyntheticLog.Text.Replace("\r\n", "\n").Split('\n').ToList();
        // Move the first GreToClientEvent (header + body: the ConnectResp) above the first room state entry
        var room = lines.FindIndex(l => l.Contains("MatchGameRoomStateChangedEvent", StringComparison.Ordinal));
        var gre = lines.FindIndex(l => l.Contains("GreToClientEvent", StringComparison.Ordinal));
        var moved = lines.GetRange(gre, 2);
        lines.RemoveRange(gre, 2);
        lines.InsertRange(room, moved);

        var match = Assert.Single(ArenaLogParser.ParseText(new StringReader(string.Join("\n", lines)), null, "test").Matches);
        Assert.Equal(3, match.MyDeck!.Main.Sum(c => c.Qty));
        Assert.True(match.Completeness.HasDeck);
    }
}
