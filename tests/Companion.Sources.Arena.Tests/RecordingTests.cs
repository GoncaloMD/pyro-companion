using System.Text;
using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

/// <summary>
/// Game recordings (masterplan E8): a recording replays to the live record (plan §5.4), keeps the entries as Arena
/// wrote them, and carries no player names or ids (the scrub, and the guard that withholds a recording if one leaks).
/// </summary>
public sealed class RecordingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("arena-rec-").FullName;
    private string Current => Path.Combine(_dir, "Player.log");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Json(ClientMatchRecord r) => ContractJson.SerializeOne(r);

    /// <summary>Written to bytes and read back, then replayed: what the archive and every later read go through.</summary>
    private static ClientMatchRecord? RoundTrip(GameStream s) =>
        ArenaRecording.Replay(GameStreamFile.Read(GameStreamFile.Write(s)), null, "test");

    [Fact]
    public void Every_match_replays_to_its_live_record_finished_or_not()
    {
        var parsed = ArenaLogParser.ParseText(new StringReader(SyntheticLog.Text), null, "test", includeOpen: true, record: true);
        Assert.Equal(2, parsed.Streams!.Count);   // M-1, and the draft match left open
        foreach (var stream in parsed.Streams)
        {
            Assert.Null(stream.Withheld);
            var live = parsed.Matches.Single(m => m.ExternalMatchId == stream.Header.ExternalMatchId);
            Assert.Equal(Json(live), Json(RoundTrip(stream)!));   // mulligans, sideboarding, game logs and all
        }
        var finished = parsed.Streams.Single(s => s.Header.ExternalMatchId == "M-1");
        Assert.True(finished.Header.Complete);
        Assert.Equal((ArenaRecording.Format, "arena", "Traditional_Ladder"), (finished.Header.Format, finished.Header.Source, finished.Header.EventName));
        Assert.False(parsed.Streams.Single(s => s.Header.ExternalMatchId != "M-1").Header.Complete);
    }

    [Fact]
    public void Entries_are_kept_as_arena_wrote_them()
    {
        var stream = Assert.Single(ArenaLogParser.ParseText(new StringReader(SyntheticLog.Text), null, "test", record: true).Streams!);
        var entries = GameStreamFile.Read(GameStreamFile.Write(stream)).Entries.Select(e => System.Text.Json.Nodes.JsonNode.Parse(e)!).ToList();
        // The multi-line client message, byte for byte (line breaks as LF), with its time and direction
        var mulligan = entries.First(e => e["kind"]!.GetValue<string>() == "ClientToGremessage");
        Assert.Equal("out", mulligan["dir"]!.GetValue<string>());
        Assert.Equal("1/2/2026 9:00:02 PM", mulligan["ts"]!.GetValue<string>());
        Assert.Contains("\"note\": \"a } brace and a \\\" quote inside a string {\",\n", mulligan["raw"]!.GetValue<string>());
        Assert.Equal(Enumerable.Range(0, entries.Count), entries.Select(e => e["o"]!.GetValue<int>()));
        Assert.Equal("MatchGameRoomStateChangedEvent", entries[0]["kind"]!.GetValue<string>());
        Assert.Contains(entries, e => e["raw"]!.GetValue<string>().Contains("GREMessageType_ConnectResp"));
    }

    private const string Room = """
        [UnityCrossThreadLogger]1/2/2026 9:00:00 PM: Match to REALUSERID123: MatchGameRoomStateChangedEvent
        { "timestamp": "1767387600000", "matchGameRoomStateChangedEvent": { "gameRoomInfo": { "gameRoomConfig": { "reservedPlayers": [ { "userId": "OPPONENTID456", "playerName": "OpponentName#12345", "systemSeatId": 1, "teamId": 1, "eventId": "Traditional_Ladder", "sessionId": "opp-session-77", "courseId": "opp-course-88" }, { "userId": "REALUSERID123", "playerName": "MyName#67890", "systemSeatId": 2, "teamId": 2, "eventId": "Traditional_Ladder", "sessionId": "my-session-99", "courseId": "my-course-11" } ], "matchId": "M-9" }, "players": [ { "userId": "OPPONENTID456", "playerName": "OpponentName#12345", "systemSeatId": 1, "teamId": 1 }, { "userId": "REALUSERID123", "playerName": "MyName#67890", "systemSeatId": 2, "teamId": 2 } ], "stateType": "MatchGameRoomStateType_Playing" } } }
        [UnityCrossThreadLogger]1/2/2026 9:01:00 PM: Match to REALUSERID123: GreToClientEvent
        { "greToClientEvent": { "greToClientMessages": [ { "type": "GREMessageType_GameStateMessage", "gameStateMessage": { "gameInfo": { "gameNumber": 1, "results": [ { "scope": "MatchScope_Game", "winningTeamId": 2, "reason": "ResultReason_Game" } ] }, "turnInfo": { "turnNumber": 1, "activePlayer": 2 }{{EXTRA}} } } ] } }
        [UnityCrossThreadLogger]1/2/2026 9:02:00 PM: REALUSERID123 to Match: ClientToGremessage
        { "payload": { "type": "ClientMessageType_MulliganResp", "mulliganResp": { "decision": "MulliganOption_AcceptHand" } } }
        [UnityCrossThreadLogger]1/2/2026 9:30:00 PM: Match to REALUSERID123: MatchGameRoomStateChangedEvent
        { "timestamp": "1767389400000", "matchGameRoomStateChangedEvent": { "gameRoomInfo": { "gameRoomConfig": { "matchId": "M-9" }, "stateType": "MatchGameRoomStateType_MatchCompleted", "finalMatchResult": { "resultList": [ { "scope": "MatchScope_Game", "winningTeamId": 2, "reason": "ResultReason_Game" }, { "scope": "MatchScope_Match", "winningTeamId": 2 } ] } } } }
        """;

    private static readonly string[] Private =
        ["REALUSERID123", "OPPONENTID456", "OpponentName", "MyName", "opp-session-77", "my-session-99", "opp-course-88"];

    [Fact]
    public void Names_and_ids_become_me_and_opp_and_the_record_is_unchanged()
    {
        var parsed = ArenaLogParser.ParseText(new StringReader(Room.Replace("{{EXTRA}}", "")), null, "test", record: true);
        var stream = Assert.Single(parsed.Streams!);
        Assert.Null(stream.Withheld);
        var entries = string.Join("\n", stream.Entries);
        foreach (var secret in Private) Assert.DoesNotContain(secret, entries);
        Assert.Contains("\\\"userId\\\": \\\"me\\\", \\\"playerName\\\": \\\"me\\\"", entries);
        Assert.Contains("\\\"playerName\\\": \\\"opp\\\"", entries);
        Assert.Contains("opp-course\\\"", entries);
        Assert.Contains("my-course-11", entries);   // my own course id is my event's id: kept
        Assert.Equal(Json(Assert.Single(parsed.Matches)), Json(RoundTrip(stream)!));
    }

    [Theory]
    [InlineData(", \"chat\": \"gg OpponentName#12345\"", "a player name")]
    [InlineData(", \"note\": \"REALUSERID123-x\"", "a user id")]
    [InlineData(", \"contact\": \"someone@example.com\"", "an e-mail address")]
    [InlineData(", \"auth\": \"eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.sig\"", "a token")]
    [InlineData(", \"access_token\": \"x\"", "a credential field")]
    public void A_private_value_the_scrub_misses_withholds_the_whole_recording(string extra, string kind)
    {
        var stream = Assert.Single(ArenaLogParser.ParseText(new StringReader(Room.Replace("{{EXTRA}}", extra)), null, "test", record: true).Streams!);
        Assert.Empty(stream.Entries);
        Assert.StartsWith(kind, stream.Withheld);
        foreach (var secret in Private) Assert.DoesNotContain(secret, stream.Withheld!);
    }

    [Fact]
    public void A_connect_response_before_the_room_opens_is_the_recordings_first_entry()
    {
        // Arena (2026-12) sends the GRE ConnectResp before the room's Playing state: it belongs to the match about to open
        const string connect = """
            [UnityCrossThreadLogger]1/2/2026 8:59:59 PM: Match to REALUSERID123: GreToClientEvent
            { "greToClientEvent": { "greToClientMessages": [ { "type": "GREMessageType_ConnectResp", "connectResp": { "deckMessage": { "deckCards": [101, 101], "sideboardCards": [] } } } ] } }
            """;
        var parsed = ArenaLogParser.ParseText(new StringReader(connect + Environment.NewLine + Room.Replace("{{EXTRA}}", "")), null, "test", record: true);
        var stream = Assert.Single(parsed.Streams!);
        Assert.Contains("GREMessageType_ConnectResp", stream.Entries[0]);
        Assert.Equal(2, RoundTrip(stream)!.MyDeck!.Main.Single().Qty);
        Assert.Equal(Json(Assert.Single(parsed.Matches)), Json(RoundTrip(stream)!));
    }

    [Fact]
    public void Nothing_is_held_while_recording_is_off()
    {
        var parsed = ArenaLogParser.ParseText(new StringReader(SyntheticLog.Text), null, "test", includeOpen: true);
        Assert.Null(parsed.Streams);
        var assembler = new ArenaMatchAssembler(null, "test");
        foreach (var e in ArenaLogReader.Read(new StringReader(SyntheticLog.Text))) using (e) assembler.Accept(e);
        Assert.Empty(assembler.TakeStreams());
        Assert.Empty(assembler.OpenStreams());
    }

    // ---- the live source ------------------------------------------------------------------------------------

    private static string SessionLog(string body)
    {
        var start = new StringBuilder("Mono path[0] = 'C:/Games/MTGA/MTGA_Data/Managed'\nDETAILED LOGS: ENABLED\n");
        while (start.Length < ArenaLiveSource.SessionBytes) start.Append("[Startup] noise line\n");
        return start + body.Replace("\r\n", "\n") + "\n";
    }

    private ArenaLiveSource Source(string? cursor = null, bool record = true)
    {
        var source = new ArenaLiveSource(_dir, "test", openCards: _ => null) { Record = record };
        source.Restore(cursor);
        return source;
    }

    [Fact]
    public void A_companion_restart_mid_match_still_records_the_whole_match()
    {
        var log = SessionLog(SyntheticLog.Text);
        var cut = log.IndexOf("[UnityCrossThreadLogger]1/2/2026 9:20:00 PM", StringComparison.Ordinal);
        File.WriteAllText(Current, log[..cut]);
        string? cursor;
        using (var first = Source())
        {
            var batch = first.Poll();
            Assert.Empty(batch.Streams!);
            cursor = batch.Cursor;
        }
        File.AppendAllText(Current, log[cut..]);
        using var restarted = Source(cursor);
        var done = restarted.Poll();
        var stream = Assert.Single(done.Streams!);
        Assert.Equal(Json(done.Records.Single(r => r.InProgress != true)), Json(RoundTrip(stream)!));
    }

    [Fact]
    public void The_live_source_gives_no_recordings_while_recording_is_off()
    {
        File.WriteAllText(Current, SessionLog(SyntheticLog.Text));
        using var source = Source(record: false);
        var batch = source.Poll();
        Assert.Single(batch.Records, r => r.InProgress != true);
        Assert.Empty(batch.Streams!);
    }

    [Fact]
    public void A_course_listed_before_a_restart_travels_in_the_recordings_context()
    {
        // As ArenaLiveSourceTests: the listing comes before the companion restarts, the match after, its deck summarized
        const string evt = "ArenaDirect_TRK_Play_Sealed_20261204";
        const string courses = """
            <== EventGetCoursesV2(abc)
            {"Courses":[{"CourseId":"course-1","InternalEventName":"ArenaDirect_TRK_Play_Sealed_20261204","CurrentModule":"CreateMatch","CurrentWins":2,"CurrentLosses":1,"CourseDeckSummary":{"Name":"Sealed Deck"},"CourseDeck":{"MainDeck":[{"cardId":201,"quantity":17}],"Sideboard":[{"cardId":203,"quantity":3}]}}]}
            """;
        var match = SyntheticLog.Text.Replace("Traditional_Ladder", evt);
        var connect = match.IndexOf("{ \"type\": \"GREMessageType_ConnectResp\"", StringComparison.Ordinal);
        var next = match.IndexOf("{ \"type\": \"GREMessageType_GameStateMessage\"", connect, StringComparison.Ordinal);
        match = match.Remove(connect, next - connect);

        File.WriteAllText(Current, SessionLog(courses));
        string? cursor;
        using (var first = Source()) cursor = first.Poll().Cursor;
        File.AppendAllText(Current, match.Replace("\r\n", "\n") + "\n");
        using var restarted = Source(cursor);
        var batch = restarted.Poll();
        var stream = Assert.Single(batch.Streams!);

        Assert.Equal("course-1", stream.Header.ExternalEventId);
        Assert.NotNull(stream.Header.Context?["courses"]?[evt]);
        var replayed = RoundTrip(stream)!;
        Assert.Equal((EventKind.Sealed, "course-1", 4, "Sealed Deck"), (replayed.EventKind, replayed.ExternalEventId, replayed.Round, replayed.MyDeck!.Name));
        Assert.Equal(Json(batch.Records.Single(r => r.InProgress != true)), Json(replayed));
    }
}
