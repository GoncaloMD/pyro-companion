using Companion.Contracts;

namespace Companion.Sources.Mtgo.Tests;

internal sealed class FakeAgent : IAgentProcess
{
    public Action<string> Write { get; init; } = _ => { };
    public bool HasExited { get; set; }
    public int ExitCode { get; set; }
    public bool Killed { get; private set; }
    public void Kill() { Killed = true; HasExited = true; }
    public void Dispose() { }
}

public class AgentLinkTests
{
    private sealed class Rig
    {
        public readonly List<FakeAgent> Started = [];
        public readonly MtgoAgentHints Hints = new();
        public bool MtgoUp = true;
        public readonly FakeTime Time = new(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        public readonly MtgoAgentLink Link;

        public Rig() => Link = new MtgoAgentLink(onLine =>
        {
            var agent = new FakeAgent { Write = onLine };
            Started.Add(agent);
            return agent;
        }, Hints, () => MtgoUp, Time) { Enabled = true };

        public FakeAgent Last => Started[^1];
    }

    [Fact]
    public void It_starts_only_when_enabled_and_MTGO_runs_and_stops_when_switched_off()
    {
        var rig = new Rig { MtgoUp = false };
        rig.Link.Step();
        Assert.Empty(rig.Started);
        Assert.Equal(AgentState.WaitingForMtgo, rig.Link.State);

        rig.MtgoUp = true;
        rig.Link.Step();
        Assert.Single(rig.Started);

        rig.Link.Enabled = false;                       // the user's toggle, or the server's kill switch
        rig.Link.Step();
        Assert.True(rig.Last.Killed);
        Assert.Equal(AgentState.Off, rig.Link.State);
    }

    [Fact]
    public void Its_lines_fill_the_hints()
    {
        var rig = new Rig();
        rig.Link.Step();
        rig.Last.Write(new AgentMessage(AgentMessage.Hello, ScreenName: "Me").ToLine());
        rig.Last.Write("some library chatter");
        var deck = new AgentDeck("Izzet", [new AgentCard(102392, 4)], []);
        rig.Last.Write(new AgentMessage(AgentMessage.MatchKind, Match: new AgentMatch(7, "tok", "League", 36336693, "Standard League", "CSTANDARD", 2, deck)).ToLine());
        rig.Last.Write(new AgentMessage(AgentMessage.MatchKind, Match: new AgentMatch(7, "tok", "League", 36336693, "Standard League", "CSTANDARD", null, null)).ToLine());

        Assert.Equal("Me", rig.Hints.ScreenName);
        Assert.Equal(AgentState.Watching, rig.Link.State);
        var seen = Assert.Single(rig.Hints.All());
        Assert.Equal((2, "Izzet"), (seen.Round, seen.Deck?.Name));           // a later snapshot doesn't lose them
        Assert.Equal(4, MtgoAgentHints.ToDeck(seen)!.Main[102392]);
    }

    [Fact]
    public void Crashes_back_off_and_stop_after_three()
    {
        var rig = new Rig();
        rig.Link.Step();
        for (var crash = 1; crash <= MtgoAgentLink.MaxCrashes; crash++)
        {
            rig.Last.HasExited = true;
            rig.Last.ExitCode = -1;
            rig.Link.Step();
            if (crash == MtgoAgentLink.MaxCrashes) break;
            Assert.Equal(crash, rig.Started.Count);         // not yet: backing off
            rig.Time.Now += MtgoAgentLink.FirstBackoff * Math.Pow(3, crash - 1);
            rig.Link.Step();
            Assert.Equal(crash + 1, rig.Started.Count);
        }
        Assert.Equal(AgentState.Stopped, rig.Link.State);
        rig.Time.Now += TimeSpan.FromHours(1);
        rig.Link.Step();
        Assert.Equal(MtgoAgentLink.MaxCrashes, rig.Started.Count);
    }

    [Fact]
    public void The_guard_stops_it_for_good_and_a_clean_exit_waits_for_MTGO()
    {
        var clean = new Rig();
        clean.Link.Step();
        clean.Last.HasExited = true;                       // exit 0: MTGO closed
        clean.MtgoUp = false;
        clean.Link.Step();
        Assert.Equal(AgentState.WaitingForMtgo, clean.Link.State);
        clean.MtgoUp = true;
        clean.Time.Now += MtgoAgentLink.RestartAfterExit;
        clean.Link.Step();
        Assert.Equal(2, clean.Started.Count);

        var guarded = new Rig();
        guarded.Link.Step();
        guarded.Last.HasExited = true;
        guarded.Last.ExitCode = MtgoAgentLink.GuardExitCode;
        guarded.Link.Step();
        guarded.Time.Now += TimeSpan.FromHours(1);
        guarded.Link.Step();
        Assert.Single(guarded.Started);
        Assert.Equal(AgentState.Stopped, guarded.Link.State);
    }
}

public class AgentHintTests
{
    private static readonly DateTime T = new(2026, 11, 26, 15, 20, 0);

    private static HistoryMatch League(int id, DateTime start) =>
        new(id, 0, start, 2, 0, 2, new HistoryEventInfo(null, "Play up to 5 rounds", "CSTANDARD", "Standard", 1, 0, start, null, null));

    [Fact]
    public void Course_ids_split_leagues_the_count_would_join()
    {
        // Two matches of a league, then a new league joined (dropped the first after 2)
        var history = new[] { League(1, T), League(2, T.AddHours(1)), League(3, T.AddHours(2)), League(4, T.AddHours(3)) };
        var places = MtgoMatchBuilder.Places(history, new Dictionary<int, int> { [1] = 100, [3] = 200 });
        Assert.Equal(["league-1", "league-1", "league-3", "league-3"], history.Select(h => places[h.Id].ExternalId));
        Assert.Equal([1, 2, 1, 2], history.Select(h => places[h.Id].Round!.Value));

        var unknown = MtgoMatchBuilder.Places(history);
        Assert.All(history, h => Assert.Equal("league-1", unknown[h.Id].ExternalId));
    }

    [Fact]
    public void A_league_with_a_course_never_joins_a_run_from_before_the_add_on()
    {
        // Seen 2026-12-04: four matches of an older league (no add-on, no course), then a new league's matches 1 and 2
        var history = new[] { League(1, T), League(2, T.AddHours(1)), League(3, T.AddHours(2)), League(4, T.AddHours(3)),
                              League(5, T.AddDays(3)), League(6, T.AddDays(3).AddMinutes(15)) };
        var courses = new Dictionary<int, int> { [5] = 300, [6] = 300 };
        var places = MtgoMatchBuilder.Places(history, courses, new Dictionary<int, int> { [5] = 1, [6] = 2 });
        Assert.Equal(["league-1", "league-1", "league-1", "league-1", "league-5", "league-5"], history.Select(h => places[h.Id].ExternalId));
        Assert.Equal([1, 2, 3, 4, 1, 2], history.Select(h => places[h.Id].Round!.Value));

        // Match 6 before the add-on reported it (its live record): still the league of match 5
        var early = MtgoMatchBuilder.Places(history, new Dictionary<int, int> { [5] = 300 }, new Dictionary<int, int> { [5] = 1 });
        Assert.Equal("league-5", early[6].ExternalId);
        Assert.Equal(2, early[6].Round);

        // The add-on started mid-league: its match number says the course-less run goes on
        var mid = MtgoMatchBuilder.Places(history.Take(5), new Dictionary<int, int> { [5] = 300 }, new Dictionary<int, int> { [5] = 5 });
        Assert.Equal("league-1", mid[5].ExternalId);
        Assert.Equal(5, mid[5].Round);
    }

    [Fact]
    public void A_phantom_cube_league_is_a_three_match_league()
    {
        // Seen 2026-12-12: the Vintage Cube league's history entry (no tournament id, level 1, no match count in its text)
        static HistoryMatch Cube(int id, DateTime start) => new(id, 0, start, 0, 2, 2, new HistoryEventInfo(null,
            "Draft and play matches with your phantom draft deck - on your schedule! \t\n", "DC03C03C03", " Vintage Cube x3", 1, 0, start, null, null));
        var history = Enumerable.Range(1, 4).Select(i => Cube(i, T.AddHours(i))).ToArray();

        var places = MtgoMatchBuilder.Places(history);
        Assert.All(history, h => Assert.Equal(EventKind.League, places[h.Id].Kind));
        Assert.Equal("Vintage Cube x3 League", places[1].Name);
        Assert.Equal(["league-1", "league-1", "league-1", "league-4"], history.Select(h => places[h.Id].ExternalId));

        // The agent's word is enough, whatever the text says
        var odd = history[0] with { Event = history[0].Event with { Description = "Some new league text" } };
        Assert.Equal(EventKind.Play, MtgoMatchBuilder.Places([odd])[1].Kind);
        Assert.Equal(EventKind.League, MtgoMatchBuilder.Places([odd], new Dictionary<int, int> { [1] = 500 })[1].Kind);
    }

    [Fact]
    public void A_token_pairs_exactly_whatever_the_times_say()
    {
        LogMatch Log(string token, DateTime first) => new(token, "Opp", [], null, first, first, false, false, new HashSet<int>());
        var h = League(1, T);
        var pairs = MtgoMatchBuilder.Pair([h], [Log("close", T.AddSeconds(19)), Log("exact", T.AddMinutes(2))], new Dictionary<int, string> { [1] = "exact" });
        Assert.Equal("exact", pairs[1].Token);
    }

    [Fact]
    public void The_source_uses_the_agents_deck_and_name()
    {
        using var mtgo = new FakeMtgo();
        var recent = mtgo.Local(TimeSpan.FromMinutes(30));
        mtgo.History(NrbfWriter.Match(2, recent, 2, 0, 2, code: "S6TRK"));
        mtgo.Log(new LogBuilder("55555555-5555-4555-8555-555555555555") { Clock = recent.AddSeconds(19) }.Start("Agent Name", "Opp")
            .Game("Agent Name", true, "@PAgent Name wins the game.", me: "Agent Name")
            .Game("Opp", true, "@PAgent Name wins the game.", me: "Agent Name")
            .Line("@PAgent Name wins the match 2-0"));
        var hints = new MtgoAgentHints { ScreenName = "Agent Name" };
        hints.Put(new AgentMatch(2, "55555555-5555-4555-8555-555555555555", "League", 36336693, "Sealed League", "S6TRK", 1,
            new AgentDeck("Sealed", [new AgentCard(102392, 17)], [new AgentCard(5, 1)])));

        using var source = new MtgoFileSource(mtgo.Root, "t", null, mtgo.Time, () => true, TimeZoneInfo.Utc, hints);
        source.Restore(null);
        var r = Assert.Single(source.Poll().Records);
        Assert.Equal(("Sealed", 17), (r.MyDeck!.Name, r.MyDeck.Main.Single().Qty));
        Assert.Equal("league-2", r.ExternalEventId);
        Assert.Equal("Agent Name", source.EffectiveScreenName);
    }
}
