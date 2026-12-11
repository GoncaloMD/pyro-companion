using System.Text;
using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

public class ScrubAndCorpusTests
{
    private const string WithPlayerData = """
        Mono path[0] = 'C:/Users/RealName/Games/MTGA/MTGA_Data/Managed'
        DETAILED LOGS: ENABLED
        <== EventGetCoursesV2(abc)
        {"Courses":[{"CourseId":"9b2f6a3e-1c4d-4e5f-8a7b-1234567890ab","InternalEventName":"Traditional_Ladder","CourseDeckSummary":{"DeckId":"0d1e2f3a-4b5c-4d6e-8f70-abcdefabcdef","Name":"My Secret Brew"}}]}
        [UnityCrossThreadLogger]1/2/2026 9:00:00 PM: Match to REALUSERID123: MatchGameRoomStateChangedEvent
        { "timestamp": "1767387600000", "matchGameRoomStateChangedEvent": { "gameRoomInfo": { "gameRoomConfig": { "reservedPlayers": [ { "userId": "OPPONENTID456", "playerName": "OpponentName#12345", "systemSeatId": 1, "teamId": 1, "eventId": "Traditional_Ladder", "sessionId": "sess-1" }, { "userId": "REALUSERID123", "playerName": "MyName#67890", "systemSeatId": 2, "teamId": 2, "eventId": "Traditional_Ladder" } ], "matchId": "4c3b2a19-8f7e-4d6c-9b5a-0f1e2d3c4b5a" }, "stateType": "MatchGameRoomStateType_Playing" } } }
        """;

    [Fact]
    public void Scrubbing_removes_player_data_and_keeps_what_the_parser_reads()
    {
        var scrubbed = ArenaLogScrubber.Scrub(new StringReader(WithPlayerData));

        foreach (var secret in new[] { "RealName", "REALUSERID123", "OPPONENTID456", "OpponentName", "MyName", "My Secret Brew", "sess-1",
                                       "9b2f6a3e", "0d1e2f3a", "4c3b2a19" })
            Assert.DoesNotContain(secret, scrubbed);
        Assert.Contains("DETAILED LOGS: ENABLED", scrubbed);
        Assert.Contains("Match to U1: MatchGameRoomStateChangedEvent", scrubbed);
        Assert.Contains("\"Name\":\"Deck 1\"", scrubbed);
        // The header's user and my seat still agree, so the match still finds my seat
        Assert.Contains("\"userId\":\"U1\",\"playerName\":\"Player", scrubbed.Replace(" ", ""));
        var open = Assert.Single(ArenaLogParser.ParseText(new StringReader(scrubbed), null, "test", includeOpen: true).Matches);
        Assert.Equal("00000000-0000-4000-8000-000000000003", open.ExternalMatchId);
    }

    [Fact]
    public void Scrubbing_the_synthetic_log_keeps_its_match()
    {
        var scrubbed = ArenaLogScrubber.Scrub(new StringReader(SyntheticLog.Text));
        var before = Assert.Single(ArenaLogParser.ParseText(new StringReader(SyntheticLog.Text), null, "test").Matches);
        var after = Assert.Single(ArenaLogParser.ParseText(new StringReader(scrubbed), null, "test").Matches);
        Assert.Equal(before.Games, after.Games, (x, y) => x.Result == y.Result && x.OnPlay == y.OnPlay && x.Mulligans == y.Mulligans);
        Assert.Equal(before.Outcome, after.Outcome);
    }

    /// <summary>
    /// Scrubbed real logs (<c>companion scrub</c>), reviewed and committed under <c>tests/corpus/arena/*.log</c>. Each must
    /// parse cleanly into matches with every result known; a <c>.expected.json</c> beside it pins the exact records.
    /// No files yet: the test passes empty until the first ones are added.
    /// </summary>
    [Fact]
    public void Corpus_logs_parse_cleanly()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "corpus", "arena");
        if (!Directory.Exists(dir)) return;
        foreach (var log in Directory.GetFiles(dir, "*.log"))
        {
            var result = ArenaLogParser.ParseText(new StringReader(File.ReadAllText(log)), null, "corpus");
            Assert.True(result.Stats.BadJson == 0, $"{Path.GetFileName(log)}: {result.Stats.BadJson} entries with bad JSON");
            Assert.All(result.Matches, m => Assert.True(m.Completeness.ResultsCertain, $"{Path.GetFileName(log)}: {m.ExternalMatchId} has unknown results"));
            var expected = Path.ChangeExtension(log, ".expected.json");
            if (File.Exists(expected))
                Assert.Equal(File.ReadAllText(expected).ReplaceLineEndings("\n").Trim(), ContractJson.Serialize(result.Matches).ReplaceLineEndings("\n").Trim());
        }
    }
}
