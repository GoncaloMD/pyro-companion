using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

/// <summary>Live records (masterplan E6): a match is reported at its start and after each game, then once finished.</summary>
public class LiveMatchTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(1767387600000);

    /// <summary>The synthetic log fed line by line, as the tailer reads it, polling after every line.</summary>
    private static (List<ClientMatchRecord> Live, List<ClientMatchRecord> Done) Tail(DateTimeOffset now)
    {
        var assembler = new ArenaMatchAssembler(null, "test");
        var splitter = new ArenaEntrySplitter();
        List<ClientMatchRecord> live = [], done = [];
        long offset = 0;
        foreach (var raw in SyntheticLog.Text.Split('\n'))
        {
            foreach (var (entry, at) in splitter.Push(raw.TrimEnd('\r'), offset))
                using (entry) assembler.Accept(entry, at);
            offset += raw.Length + 1;
            done.AddRange(assembler.TakeCompleted());
            live.AddRange(assembler.TakeLive(now));
        }
        return (live, done);
    }

    [Fact]
    public void A_match_is_reported_at_its_start_and_after_each_game_then_finished()
    {
        var (live, done) = Tail(Start.AddMinutes(30));
        var m1 = live.Where(r => r.ExternalMatchId == "M-1").ToList();

        Assert.All(m1, r => Assert.True(r.InProgress));
        Assert.Empty(m1[0].Games);                                                    // at the start: no games yet
        Assert.All(m1, r => Assert.All(r.Games, g => Assert.NotEqual(GameResult.Unknown, g.Result)));
        Assert.Equal(m1.Select(r => r.Games.Count).Order(), m1.Select(r => r.Games.Count));   // one more game each time
        Assert.True(m1.Count >= 2);

        var final = Assert.Single(done, r => r.ExternalMatchId == "M-1");
        Assert.False(final.InProgress);
        Assert.Equal(3, final.Games.Count);
    }

    [Fact]
    public void A_match_left_open_is_reported_live_only()
    {
        var (live, done) = Tail(Start.AddMinutes(30));
        var open = live.Where(r => r.ExternalMatchId != "M-1").ToList();
        Assert.NotEmpty(open);
        Assert.DoesNotContain(done, r => open.Any(o => o.ExternalMatchId == r.ExternalMatchId));
    }

    [Fact]
    public void Old_matches_are_never_reported_live()
    {
        var (live, done) = Tail(Start.AddDays(2));
        Assert.Empty(live);
        Assert.Single(done);
    }
}
