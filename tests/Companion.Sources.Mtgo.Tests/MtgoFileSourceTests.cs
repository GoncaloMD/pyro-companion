using Companion.Contracts;

namespace Companion.Sources.Mtgo.Tests;

internal sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>An MTGO data folder in a temp directory, laid out like ClickOnce's (§7.2).</summary>
internal sealed class FakeMtgo : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "pyro-mtgo-" + Guid.NewGuid().ToString("N"));
    public string Folder { get; }
    public FakeTime Time { get; } = new(DateTimeOffset.UtcNow);
    public bool Running { get; set; } = true;

    public FakeMtgo()
    {
        Folder = Path.Combine(Root, "x1", "y2", "Data", "AppFiles", "abc");
        Directory.CreateDirectory(Folder);
    }

    /// <summary>The machine's clock as MTGO writes it (the tests run the source in UTC).</summary>
    public DateTime Local(TimeSpan ago) => (Time.Now - ago).UtcDateTime;

    public void History(params Obj[] items) => Write(MtgoPaths.HistoryFile, NrbfWriter.Write(items));
    public void Log(LogBuilder b) => Write($"Match_GameLog_{b.Token}.dat", b.Bytes());
    public void Deck(string xml) => Write($"grouping {Guid.NewGuid()}.xml", System.Text.Encoding.UTF8.GetBytes(xml));

    private void Write(string name, byte[] bytes)
    {
        var path = Path.Combine(Folder, name);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, (Time.Now - TimeSpan.FromMinutes(1)).UtcDateTime);   // settled
    }

    public MtgoFileSource Source(string? me = "Me") => new(Root, "test", me, Time, () => Running, TimeZoneInfo.Utc);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}

public class MtgoFileSourceTests
{
    private static LogBuilder MatchLog(DateTime start, string token) => new LogBuilder(token) { Clock = start.AddSeconds(19) }.Start()
        .Game("Me", true, "@PMe wins the game.")
        .Game("Opp", true, "@PMe wins the game.")
        .Line("@PMe wins the match 2-0");

    private const string DeckXml = """
        <CardGrouping Name="Izzet" NetDeckId="7" GroupingType="Deck" FormatCode="CSTANDARD" Timestamp="2026-11-01T00:00:00Z">
        <Item CatId="102392" Quantity="4" IsSideboard="false" /><Item CatId="1" Quantity="4" IsSideboard="false" /><Item CatId="2" Quantity="4" IsSideboard="false" />
        </CardGrouping>
        """;

    [Fact]
    public void A_closed_match_is_sent_once_with_its_log_and_deck_and_older_ones_are_left_to_the_backfill()
    {
        using var mtgo = new FakeMtgo();
        var recent = mtgo.Local(TimeSpan.FromMinutes(30));
        mtgo.History(NrbfWriter.Match(1, mtgo.Local(TimeSpan.FromHours(3)), 2, 0, 2), NrbfWriter.Match(2, recent, 2, 0, 2));
        mtgo.Log(MatchLog(recent, "11111111-1111-4111-8111-111111111111"));
        mtgo.Deck(DeckXml);

        using var source = mtgo.Source();
        source.Restore(null);
        var batch = source.Poll();

        var r = Assert.Single(batch.Records);
        Assert.Equal(("2", "11111111-1111-4111-8111-111111111111", "Izzet"), (r.ExternalMatchId, r.ExternalMatchToken, r.MyDeck?.Name));
        Assert.Equal(SourceState.Watching, batch.Status.State);
        Assert.DoesNotContain("Opp", batch.Cursor);                                  // only my own name is kept locally

        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        Assert.Empty(source.Poll().Records);

        using var again = mtgo.Source();
        again.Restore(batch.Cursor);
        Assert.Empty(again.Poll().Records);
    }

    [Fact]
    public void A_match_is_sent_live_from_its_first_game_and_finished_once_over()
    {
        // MTGO writes the match to its history when it starts (0-0, no game), in an open-play room minutes before the
        // log's first line (2026-12-04: 3 min), and rewrites it as games end
        using var mtgo = new FakeMtgo();
        var start = mtgo.Local(TimeSpan.FromMinutes(20));
        mtgo.History(NrbfWriter.Match(7, start, 0, 0, 0, description: "room text", code: "CMODERN"));
        mtgo.Deck(DeckXml.Replace("CSTANDARD", "CMODERN"));
        using var source = mtgo.Source();
        source.Restore(null);
        Assert.Empty(source.Poll().Records);                                     // an open room, nobody playing yet

        var log = new LogBuilder("77777777-7777-4777-8777-777777777777") { Clock = start.AddMinutes(9) }.Start();
        mtgo.Log(log);
        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        var started = Assert.Single(source.Poll().Records);                      // game 1 began: on the webapp now
        Assert.Equal((true, 0, (MatchOutcome?)null, "7", "Izzet"), (started.InProgress, started.Games.Count, started.Outcome, started.ExternalMatchId, started.MyDeck?.Name));
        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        Assert.Empty(source.Poll().Records);                                     // nothing new

        log.Game("Me", true, "@PMe wins the game.");
        mtgo.Log(log);
        mtgo.History(NrbfWriter.Match(7, start, 1, 0, 1, description: "room text", code: "CMODERN"));
        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        var oneIn = Assert.Single(source.Poll().Records);                        // a game in, the match not over
        Assert.Equal((true, GameResult.Win), (oneIn.InProgress, Assert.Single(oneIn.Games).Result));

        mtgo.Log(log.Game("Opp", true, "@PMe wins the game.").Line("@PMe wins the match 2-0"));
        mtgo.History(NrbfWriter.Match(7, start, 2, 0, 2, description: "room text", code: "CMODERN"));
        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        var r = Assert.Single(source.Poll().Records);
        Assert.Equal((false, EventKind.Play, 2, "77777777-7777-4777-8777-777777777777"), (r.InProgress, r.EventKind, r.Games.Count, r.ExternalMatchToken));
        Assert.All(r.Games, g => Assert.NotNull(g.Log));

        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        Assert.Empty(source.Poll().Records);                                     // sent once
    }

    [Fact]
    public void An_event_match_is_sent_live_as_soon_as_MTGO_lists_it()
    {
        using var mtgo = new FakeMtgo();
        mtgo.History(NrbfWriter.Match(11, mtgo.Local(TimeSpan.FromMinutes(1)), 0, 0, 0));
        using var source = mtgo.Source();
        source.Restore(null);
        var r = Assert.Single(source.Poll().Records);
        Assert.True(r.InProgress);
        Assert.NotEqual(EventKind.Play, r.EventKind);
        Assert.Empty(r.Games);
    }

    [Fact]
    public void An_open_play_match_won_two_games_closes_at_once_without_a_match_line()
    {
        // Open play rooms never write "wins the match" (0 of 67 measured): two game wins settle a Bo3 anyway
        using var mtgo = new FakeMtgo();
        var start = mtgo.Local(TimeSpan.FromMinutes(20));
        mtgo.History(NrbfWriter.Match(9, start, 2, 0, 2, description: "room text", code: "CMODERN"));
        mtgo.Log(new LogBuilder("99999999-9999-4999-8999-999999999999") { Clock = start.AddMinutes(2) }.Start()
            .Game("Me", true, "@PMe wins the game.")
            .Game("Opp", true, "@PMe wins the game."));
        using var source = mtgo.Source();
        source.Restore(null);
        var r = Assert.Single(source.Poll().Records);                            // the log is quiet for 1 min only
        Assert.Equal((MatchOutcome.Win, 2), (r.Outcome, r.Games.Count));
    }

    [Fact]
    public void A_match_the_add_on_saw_end_closes_at_once()
    {
        // Conceded after game 1: 0-1, no match line, no second loss. The add-on reads Match.IsComplete
        using var mtgo = new FakeMtgo();
        var start = mtgo.Local(TimeSpan.FromMinutes(20));
        const string token = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        mtgo.History(NrbfWriter.Match(10, start, 0, 1, 1, description: "room text", code: "CMODERN"));
        mtgo.Log(new LogBuilder(token) { Clock = start.AddMinutes(2) }.Start().Game("Opp", true, "@PMe has conceded from the game."));
        var hints = new MtgoAgentHints { ScreenName = "Me" };
        hints.Put(new AgentMatch(10, token, "Match", null, null, "CMODERN", null, null));
        using var source = new MtgoFileSource(mtgo.Root, "t", null, mtgo.Time, () => true, TimeZoneInfo.Utc, hints);
        source.Restore(null);
        Assert.True(Assert.Single(source.Poll().Records).InProgress);            // still being played, as far as we know

        hints.Put(new AgentMatch(10, token, "Match", null, null, null, null, null, Ended: true));
        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        var r = Assert.Single(source.Poll().Records);
        Assert.Equal((MatchOutcome.Loss, "10"), (r.Outcome, r.ExternalMatchId));

        hints.Put(new AgentMatch(10, token, "Match", null, null, "CMODERN", null, null));   // a later report never reopens it
        Assert.True(Assert.Single(hints.All()).Ended);
    }

    [Fact]
    public void A_log_gone_quiet_closes_its_match_and_a_rewritten_result_is_sent_again()
    {
        using var mtgo = new FakeMtgo();
        var start = mtgo.Local(TimeSpan.FromMinutes(40));
        mtgo.History(NrbfWriter.Match(8, start, 0, 1, 1, description: "room text", code: "CMODERN"));
        mtgo.Log(new LogBuilder("88888888-8888-4888-8888-888888888888") { Clock = start.AddMinutes(3) }.Start()
            .Game("Opp", true, "@PMe has conceded from the game."));                  // conceded and left: no match line
        using var source = mtgo.Source();
        source.Restore(null);
        Assert.True(Assert.Single(source.Poll().Records).InProgress);            // quiet for 1 min only: live

        mtgo.Time.Now += MtgoMatchBuilder.QuietAfter;
        var first = Assert.Single(source.Poll().Records);
        Assert.Equal((false, MatchOutcome.Loss), (first.InProgress, first.Outcome));

        var cursor = source.CursorJson();
        mtgo.History(NrbfWriter.Match(8, start, 0, 2, 2, description: "room text", code: "CMODERN"));   // MTGO's later word
        mtgo.Time.Now += MtgoFileSource.ScanInterval;
        using var restarted = mtgo.Source();
        restarted.Restore(cursor);
        var again = Assert.Single(restarted.Poll().Records);
        Assert.Equal("8", again.ExternalMatchId);
    }

    [Fact]
    public void A_log_starting_well_after_the_room_opened_still_pairs_but_not_past_the_next_match()
    {
        var t = new DateTime(2026, 12, 4, 11, 51, 37);
        LogMatch Log(string token, DateTime first) => new(token, "Opp",
            [new LogGame(1, GameResult.Win, GameEndReason.Game, true, 0, 5, [], first, first)], (1, 0), first, first.AddMinutes(5), false, false, new HashSet<int>());
        var history = new[] { NrbfMatch(1, t), NrbfMatch(2, t.AddMinutes(12)) };
        var pairs = MtgoMatchBuilder.Pair(history, [Log("a", t.AddMinutes(9)), Log("b", t.AddMinutes(13))]);
        Assert.Equal("a", pairs[1].Token);
        Assert.Equal("b", pairs[2].Token);

        var lonely = MtgoMatchBuilder.Pair([NrbfMatch(1, t), NrbfMatch(2, t.AddMinutes(12))], [Log("b", t.AddMinutes(13))]);
        Assert.False(lonely.ContainsKey(1));                                     // not the next match's log
    }

    [Fact]
    public void The_add_ons_game_decks_give_what_I_sided_in_and_out()
    {
        var t = new DateTime(2026, 12, 4, 20, 0, 0);
        LogGame Game(int n, DateTime start) => new(n, GameResult.Win, GameEndReason.Game, true, 0, 5, [], start, start.AddMinutes(9));
        var log = new LogMatch("tok", "Opp", [Game(1, t), Game(2, t.AddMinutes(10)), Game(3, t.AddMinutes(20))], (2, 1),
                               t, t.AddMinutes(29), false, false, new HashSet<int>());
        AgentGameDeck Read(int gameId, DateTime at, params (int Id, int Qty)[] main) =>
            new(5, "tok", gameId, at, [.. main.Select(c => new AgentCard(c.Id, c.Qty))]);

        var reads = new[]
        {
            Read(101, t.AddSeconds(4), (1, 4), (2, 4)),                          // game 1: the baseline
            Read(102, t.AddMinutes(10).AddSeconds(3), (1, 2), (2, 4), (3, 2)),   // −2 of 1, +2 of 3
            Read(103, t.AddMinutes(20).AddSeconds(-2), (1, 4), (2, 4)),          // back to game 1's
        };
        var changes = MtgoMatchBuilder.Sideboarding(log, null, reads);
        Assert.Equal(new Dictionary<int, int> { [1] = -2, [3] = 2 }, changes[2].ToDictionary(c => c.MtgoId!.Value, c => c.Qty));
        Assert.Empty(changes[3]);
        Assert.False(changes.ContainsKey(1));

        // Every game's read the same as game 1's: maybe MTGO never updated it, so nothing is claimed
        Assert.Empty(MtgoMatchBuilder.Sideboarding(log, null, [reads[0], reads[2] with { GameId = 102, At = t.AddMinutes(10) }]));
    }

    private static HistoryMatch NrbfMatch(int id, DateTime start) =>
        new(id, 0, start, 1, 0, 1, new HistoryEventInfo(null, "room text", "CMODERN", "Modern", 1, 0, start, null, null));

    [Fact]
    public void A_log_written_a_moment_ago_waits_for_its_last_lines()
    {
        using var mtgo = new FakeMtgo();
        var recent = mtgo.Local(TimeSpan.FromMinutes(20));
        mtgo.History(NrbfWriter.Match(2, recent, 2, 0, 2));
        mtgo.Log(MatchLog(recent, "22222222-2222-4222-8222-222222222222"));
        File.SetLastWriteTimeUtc(Directory.GetFiles(mtgo.Folder, "Match_GameLog_*").Single(), mtgo.Time.Now.UtcDateTime);

        using var source = mtgo.Source();
        source.Restore(null);
        Assert.Empty(source.Poll().Records);
        mtgo.Time.Now += MtgoFileSource.ScanInterval + MtgoFileSource.SettleTime;
        Assert.Single(source.Poll().Records);
    }

    [Fact]
    public void A_match_MTGO_never_closes_waits_then_goes_to_the_inbox_as_incomplete()
    {
        using var mtgo = new FakeMtgo();
        var start = mtgo.Local(TimeSpan.FromMinutes(10));
        mtgo.History(NrbfWriter.Match(1, mtgo.Local(TimeSpan.FromDays(3)), 2, 0, 2));
        mtgo.Log(new LogBuilder("33333333-3333-4333-8333-333333333333") { Clock = start }.Start().Game("Me", true, "@PMe wins the game.").Line("@POpp chooses to play first."));
        mtgo.Running = false;

        using var source = mtgo.Source();
        source.Restore(null);
        var waiting = source.Poll();
        Assert.Empty(waiting.Records);
        Assert.Equal(new SourceStatus(SourceState.Waiting, MtgoFileSource.InterruptedHelp), waiting.Status);

        mtgo.Time.Now += MtgoFileSource.IncompleteAfter + TimeSpan.FromMinutes(5);
        var later = source.Poll();
        var r = Assert.Single(later.Records);
        Assert.Equal(("33333333-3333-4333-8333-333333333333", (MatchOutcome?)null), (r.ExternalMatchId, r.Outcome));
        Assert.Equal(SourceState.Watching, later.Status.State);
    }

    [Fact]
    public void Without_a_name_or_enough_logs_to_guess_it_the_source_asks_for_one()
    {
        using var mtgo = new FakeMtgo();
        mtgo.Log(MatchLog(mtgo.Local(TimeSpan.FromMinutes(10)), "44444444-4444-4444-8444-444444444444"));
        using var source = mtgo.Source(me: null);
        source.Restore(null);
        Assert.Equal(new SourceStatus(SourceState.NeedsSetting, MtgoFileSource.NameHelp), source.Poll().Status);
    }

    [Fact]
    public void Without_MTGO_the_source_waits()
    {
        using var source = new MtgoFileSource(Path.Combine(Path.GetTempPath(), "no-such-mtgo-" + Guid.NewGuid()), "t");
        source.Restore(null);
        Assert.Equal(SourceState.Waiting, source.Poll().Status.State);
    }
}
