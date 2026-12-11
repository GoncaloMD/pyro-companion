using Companion.Contracts;
using Companion.Core.Upload;

namespace Companion.Core.Tests;

public class LoggedMatchTests
{
    private static string Payload(EventKind kind, string? myColors, string? oppColors, GameResult[] games,
        SpecialResult? special = null, MatchOutcome? outcome = null, string eventName = "Competitive Draft") =>
        ContractJson.SerializeOne(Records.Match("m1", eventName: eventName) with
        {
            EventKind = kind,
            MyDeck = new DeckList(null, [], [], [], "fp", myColors),
            Opponent = new OpponentInfo(oppColors, []),
            Games = games.Select((r, i) => new GameRecord(i + 1, r, GameEndReason.Game, true, 0, 8, [], null)).ToList(),
            Special = special,
            Outcome = outcome,
        });

    [Theory]
    [InlineData("UR", "Izzet")]
    [InlineData("ru", "Izzet")]
    [InlineData("R", "Mono-Red")]
    [InlineData("GRB", "Jund")]
    [InlineData("WUBR", "4c")]
    [InlineData("WUBRG", "5c")]
    [InlineData("", "Colorless")]
    [InlineData(null, null)]
    public void Colours_are_named_as_the_ledger_names_them(string? letters, string? name) =>
        Assert.Equal(name, DeckColors.Name(letters));

    [Fact]
    public void A_single_match_is_its_matchup_and_score()
    {
        var match = LoggedMatch.FromPayload(7, true, Payload(EventKind.Ladder, "UR", "BR", [GameResult.Win, GameResult.Loss, GameResult.Win]));
        var notice = new LoggedFeed().Add(match);
        Assert.Equal(new LoggedNotice("Logged: Izzet vs Rakdos, 2-1", 7, true), notice);
    }

    [Fact]
    public void Unknown_colours_and_special_results_still_read()
    {
        var match = LoggedMatch.FromPayload(7, true, Payload(EventKind.Play, null, null, [], SpecialResult.ConcededBeforeGame1, MatchOutcome.Win));
        Assert.Equal("Logged: Your deck vs unknown, Opponent conceded", new LoggedFeed().Add(match).Text);
    }

    [Fact]
    public void A_league_stays_one_line_with_its_record_so_far()
    {
        var feed = new LoggedFeed();
        feed.Add(LoggedMatch.FromPayload(9, false, Payload(EventKind.League, "UR", "BR", [GameResult.Win, GameResult.Win])));
        feed.Add(LoggedMatch.FromPayload(9, false, Payload(EventKind.League, "UR", "G", [GameResult.Loss, GameResult.Win, GameResult.Loss])));
        var notice = feed.Add(LoggedMatch.FromPayload(9, false, Payload(EventKind.League, "UR", "WU", [], SpecialResult.Bye)));
        Assert.Equal(new LoggedNotice("Logged: Competitive Draft, 2-1", 9, false), notice);
        Assert.Equal(notice, feed.Latest);
    }

    [Fact]
    public void A_league_match_filed_as_open_play_is_a_single_match()
    {
        var match = LoggedMatch.FromPayload(3, true, Payload(EventKind.League, "UR", "BR", [GameResult.Win, GameResult.Win]));
        Assert.Null(match.RunKey);
    }
}
