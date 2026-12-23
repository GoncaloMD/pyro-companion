using System.Text;
using System.Text.Json.Nodes;
using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

/// <summary>The live tailer against a fake log folder the test writes into, the way Arena does.</summary>
public sealed class ArenaLiveSourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("arena-live-").FullName;
    private string Current => Path.Combine(_dir, "Player.log");
    private string Previous => Path.Combine(_dir, "Player-prev.log");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>A session's log: Arena's start lines, padding that makes its first 4 KB unique, then the synthetic match log.</summary>
    private static string SessionLog(string session, bool detailedLogs = true, string? body = null)
    {
        var start = new StringBuilder();
        start.Append("Mono path[0] = 'C:/Games/MTGA/MTGA_Data/Managed'\n");
        start.Append(detailedLogs ? "DETAILED LOGS: ENABLED\n" : "DETAILED LOGS: DISABLED\n");
        while (start.Length < ArenaLiveSource.SessionBytes) start.Append($"[Startup] session {session} noise line\n");
        return start + (body ?? SyntheticLog.Text.Replace("\r\n", "\n")) + "\n";
    }

    private ArenaLiveSource Source(string? cursor = null)
    {
        var source = new ArenaLiveSource(_dir, "test", openCards: _ => null);
        source.Restore(cursor);
        return source;
    }

    private static void Append(string path, string text) => File.AppendAllText(path, text, new UTF8Encoding(false));

    private static ClientMatchRecord OneShot() =>
        Assert.Single(ArenaLogParser.ParseText(new StringReader(SyntheticLog.Text), null, "test").Matches);

    [Fact]
    public void Waits_while_there_is_no_log_or_it_is_just_starting()
    {
        using var source = Source();
        Assert.Equal(SourceState.Waiting, source.Poll().Status.State);
        File.WriteAllText(Current, "Mono path[0] = 'x'\n");
        Assert.Equal(SourceState.Waiting, source.Poll().Status.State);
    }

    [Fact]
    public void A_log_read_in_pieces_gives_the_same_match_as_reading_it_whole()
    {
        var log = Encoding.UTF8.GetBytes(SessionLog("A"));
        using var source = Source();
        var found = new List<ClientMatchRecord>();
        // Pieces cut anywhere, mid-line and mid-JSON included
        for (var at = 0; at < log.Length; at += 997)
        {
            using (var fs = new FileStream(Current, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                fs.Write(log, at, Math.Min(997, log.Length - at));
            found.AddRange(source.Poll().Records);
        }

        var match = Assert.Single(found);
        Assert.Equal(ContractJson.SerializeOne(OneShot()), ContractJson.SerializeOne(match));
    }

    [Fact]
    public void The_cursor_stays_at_the_open_match_so_a_restart_rebuilds_it()
    {
        var log = SessionLog("A");
        var cut = log.IndexOf("[UnityCrossThreadLogger]1/2/2026 9:20:00 PM", StringComparison.Ordinal);   // mid game 2
        File.WriteAllText(Current, log[..cut]);
        string? cursor;
        using (var first = Source())
        {
            var batch = first.Poll();
            Assert.Empty(batch.Records);
            cursor = batch.Cursor;
        }
        // The cursor points at M-1's opening entry, not at the end of what was read
        var offset = JsonNode.Parse(cursor!)!["offset"]!.GetValue<long>();
        Assert.StartsWith("[UnityCrossThreadLogger]1/2/2026 9:00:00 PM: Match to U1: MatchGameRoomStateChangedEvent",
            Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(log)[(int)offset..]));

        Append(Current, log[cut..]);
        using var restarted = Source(cursor);
        var match = Assert.Single(restarted.Poll().Records);
        Assert.Equal(ContractJson.SerializeOne(OneShot()), ContractJson.SerializeOne(match));   // mulligans, play / draw and all
    }

    [Fact]
    public void After_an_arena_restart_the_old_session_is_finished_from_the_previous_log()
    {
        var a = SessionLog("A");
        var cut = a.IndexOf("[UnityCrossThreadLogger]1/2/2026 9:20:00 PM", StringComparison.Ordinal);
        File.WriteAllText(Current, a[..cut]);
        using var source = Source();
        Assert.Empty(source.Poll().Records);

        // Arena finishes the match, quits, renames its log and starts a new one
        Append(Current, a[cut..]);
        File.Move(Current, Previous);
        File.WriteAllText(Current, SessionLog("B", body: ""));

        var batch = source.Poll();
        Assert.Equal("M-1", Assert.Single(batch.Records).ExternalMatchId);
        Assert.Equal(SourceState.Watching, batch.Status.State);
    }

    [Fact]
    public void A_cursor_from_the_previous_session_finishes_that_log_first()
    {
        var a = SessionLog("A");
        var cut = a.IndexOf("[UnityCrossThreadLogger]1/2/2026 9:20:00 PM", StringComparison.Ordinal);
        File.WriteAllText(Current, a[..cut]);
        string? cursor;
        using (var first = Source()) cursor = first.Poll().Cursor;

        // While the companion was off: the match finished and Arena restarted
        Append(Current, a[cut..]);
        File.Move(Current, Previous);
        File.WriteAllText(Current, SessionLog("B", body: ""));

        using var restarted = Source(cursor);
        Assert.Equal("M-1", Assert.Single(restarted.Poll().Records).ExternalMatchId);
    }

    [Fact]
    public void The_first_run_reads_both_logs()
    {
        File.WriteAllText(Previous, SessionLog("A"));
        File.WriteAllText(Current, SessionLog("B", body: ""));
        using var source = Source();
        Assert.Equal("M-1", Assert.Single(source.Poll().Records).ExternalMatchId);
    }

    [Fact]
    public void Matches_already_reported_stay_reported_after_a_restart_at_the_end()
    {
        File.WriteAllText(Current, SessionLog("A", body: SyntheticLog.Text[..SyntheticLog.Text.IndexOf("[UnityCrossThreadLogger]1/2/2026 9:35:00 PM", StringComparison.Ordinal)]));
        string? cursor;
        using (var first = Source())
        {
            Assert.Single(first.Poll().Records);
            cursor = first.Poll().Cursor;
        }
        using var restarted = Source(cursor);
        Assert.Empty(restarted.Poll().Records);
    }

    [Fact]
    public void Detailed_logs_off_is_a_blocking_status_kept_in_the_cursor()
    {
        File.WriteAllText(Current, SessionLog("A", detailedLogs: false, body: ""));
        string? cursor;
        using (var first = Source())
        {
            var batch = first.Poll();
            Assert.Equal(SourceState.NeedsSetting, batch.Status.State);
            Assert.Equal(ArenaLiveSource.DetailedLogsHelp, batch.Status.Detail);
            cursor = batch.Cursor;
        }
        using var restarted = Source(cursor);
        Assert.Equal(SourceState.NeedsSetting, restarted.Poll().Status.State);
    }

    [Fact]
    public void Deck_names_listed_at_login_survive_a_restart()
    {
        const string courses = """
            <== EventGetCoursesV2(abc)
            {"Courses":[{"InternalEventName":"Traditional_Ladder","CourseDeckSummary":{"DeckId":"d1","Name":"Izzet Prowess"}}]}

            """;
        File.WriteAllText(Current, SessionLog("A", body: courses));
        string? cursor;
        using (var first = Source()) cursor = first.Poll().Cursor;

        Append(Current, SyntheticLog.Text + "\n");
        using var restarted = Source(cursor);
        Assert.Equal("Izzet Prowess", Assert.Single(restarted.Poll().Records).MyDeck!.Name);
    }

    [Fact]
    public void An_events_course_gives_its_id_round_and_deck_and_survives_a_restart()
    {
        // Seen 2026-12-05 (Arena Direct sealed): the course listing before a match; the match's opening message
        // summarized by Arena (over 50 game objects), so no ConnectResp list
        const string evt = "ArenaDirect_TRK_Play_Sealed_20261204";
        const string courses = """
            <== EventGetCoursesV2(abc)
            {"Courses":[{"CourseId":"course-1","InternalEventName":"ArenaDirect_TRK_Play_Sealed_20261204","CurrentModule":"CreateMatch","CurrentWins":2,"CurrentLosses":1,"CourseDeckSummary":{"Name":"Sealed Deck"},"CourseDeck":{"MainDeck":[{"cardId":201,"quantity":17},{"cardId":202,"quantity":1}],"Sideboard":[{"cardId":203,"quantity":3}]}},{"CourseId":"ladder-course","InternalEventName":"Traditional_Ladder","CurrentWins":40}]}

            """;
        var match = SyntheticLog.Text.Replace("Traditional_Ladder", evt);
        var connect = match.IndexOf("{ \"type\": \"GREMessageType_ConnectResp\"", StringComparison.Ordinal);
        var next = match.IndexOf("{ \"type\": \"GREMessageType_GameStateMessage\"", connect, StringComparison.Ordinal);
        match = match.Remove(connect, next - connect);

        File.WriteAllText(Current, SessionLog("A", body: courses));
        string? cursor;
        using (var first = Source()) cursor = first.Poll().Cursor;
        Append(Current, match + "\n");
        using var restarted = Source(cursor);
        var r = Assert.Single(restarted.Poll().Records);

        Assert.Equal((EventKind.Sealed, "course-1", 4), (r.EventKind, r.ExternalEventId, r.Round));
        Assert.Equal("Sealed Deck", r.MyDeck!.Name);
        Assert.Equal([(201, 17), (202, 1)], r.MyDeck.Main.Select(c => (c.ArenaId!.Value, c.Qty)).OrderBy(x => x.Item1));
        Assert.Equal(3, Assert.Single(r.MyDeck.Side).Qty);

        // A queue keeps no event id or round, whatever its course says
        var ladder = OneShot();
        Assert.Equal((null, null), (ladder.ExternalEventId, ladder.Round));
    }

    [Fact]
    public void A_limited_entrys_sideboard_is_its_pool_minus_the_main_deck()
    {
        // Seen 2026-12-13 (Premier Draft): the course's CardPool holds every pick, its Sideboard missed one; the main
        // deck's basics (201) aren't pool cards. Sideboard = pool − main: 203 ×3 and the missing 204
        const string evt = "ArenaDirect_TRK_Play_Sealed_20261204";
        const string courses = """
            <== EventGetCoursesV2(abc)
            {"Courses":[{"CourseId":"course-1","InternalEventName":"ArenaDirect_TRK_Play_Sealed_20261204","CurrentModule":"CreateMatch","CurrentWins":0,"CurrentLosses":0,"CourseDeckSummary":{"Name":"Sealed Deck"},"CourseDeck":{"MainDeck":[{"cardId":201,"quantity":17},{"cardId":202,"quantity":1}],"Sideboard":[{"cardId":203,"quantity":3}]},"CardPool":[202,203,203,203,204]}]}

            """;
        var match = SyntheticLog.Text.Replace("Traditional_Ladder", evt);
        var connect = match.IndexOf("{ \"type\": \"GREMessageType_ConnectResp\"", StringComparison.Ordinal);
        var next = match.IndexOf("{ \"type\": \"GREMessageType_GameStateMessage\"", connect, StringComparison.Ordinal);
        match = match.Remove(connect, next - connect);

        File.WriteAllText(Current, SessionLog("A", body: courses));
        string? cursor;
        using (var first = Source()) cursor = first.Poll().Cursor;
        Append(Current, match + "\n");
        using var restarted = Source(cursor);
        var r = Assert.Single(restarted.Poll().Records);

        Assert.Equal([(201, 17), (202, 1)], r.MyDeck!.Main.Select(c => (c.ArenaId!.Value, c.Qty)).OrderBy(x => x.Item1));
        Assert.Equal([(203, 3), (204, 1)], r.MyDeck.Side.Select(c => (c.ArenaId!.Value, c.Qty)).OrderBy(x => x.Item1));
    }
}
