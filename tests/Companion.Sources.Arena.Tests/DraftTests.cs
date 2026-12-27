using System.Globalization;
using System.Text;
using System.Text.Json;
using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

/// <summary>
/// Arena drafts (masterplan E7): a real Premier Draft (2026-12-26), and logs written in its shape for the rest. Quick
/// Draft's shapes are other trackers' (not seen in a real log yet). Card ids in the written logs are invented.
/// </summary>
public sealed class DraftTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("arena-draft-").FullName;
    private string Current => Path.Combine(_dir, "Player.log");
    private string Previous => Path.Combine(_dir, "Player-prev.log");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string BotEvent = "QuickDraft_FRA_20261215";
    private const string HumanEvent = "PremierDraft_FRA_20261210";
    private const string DraftId = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string CourseId = "cccccccc-0000-4000-8000-000000000001";

    /// <summary>The cards of a pack at a pick: pack 1 pick 1 of 3 cards is 111, 112, 113; the first one is taken.</summary>
    private static int[] Cards(int pack, int pick, int size, int perPick = 1) =>
        [.. Enumerable.Range(1, size - (pick - 1) * perPick).Select(n => pack * 1000 + pick * 100 + n)];

    private static string Quote(object o) => JsonSerializer.Serialize(JsonSerializer.Serialize(o));

    private static string Request(string kind, object request) => $"[UnityCrossThreadLogger]==> {kind} {{\"id\":\"1\",\"request\":{Quote(request)}}}\n";

    private static string Response(string kind, string json, string time = "12/20/2026 9:00:00 PM") =>
        $"[UnityCrossThreadLogger]{time}\n<== {kind}(1)\n{json}\n";

    private static string BotPack(int pack, int pick, int size, string kind = "BotDraftDraftPick", int shift = 0) => Response(kind,
        $"{{\"CurrentModule\":\"BotDraft\",\"Payload\":{Quote(new
        {
            EventName = BotEvent, DraftStatus = "PickNext", PackNumber = pack - 1, PickNumber = pick - 1,
            DraftPack = Cards(pack, pick, size).Select(c => (c + shift).ToString(CultureInfo.InvariantCulture)),
        })}}}");

    private static string BotPick(int pack, int pick, int size, int shift = 0) => Request("BotDraftDraftPick", new
    {
        EventName = BotEvent,
        PickInfo = new { EventName = BotEvent, CardIds = new[] { (Cards(pack, pick, size)[0] + shift).ToString(CultureInfo.InvariantCulture) }, PackNumber = pack - 1, PickNumber = pick - 1 },
    });

    private static string Complete(string eventName, bool bot) =>
        Request("DraftCompleteDraft", new { EventName = eventName, IsBotDraft = bot })
        + Response("DraftCompleteDraft", $"{{\"CourseId\":\"{CourseId}\",\"InternalEventName\":\"{eventName}\",\"CardPool\":[1101]}}");

    /// <summary>A Quick Draft of 3 packs of 3 cards, in the pieces between its picks.</summary>
    private static List<string> BotDraft(int shift = 0)
    {
        var parts = new List<string>();
        for (var pack = 1; pack <= 3; pack++)
            for (var pick = 1; pick <= 3; pick++)
                parts.Add(BotPack(pack, pick, 3, pack == 1 && pick == 1 ? "BotDraftDraftStatus" : "BotDraftDraftPick", shift) + BotPick(pack, pick, 3, shift));
        return parts;
    }

    private static string Notify(int pack, int pick, int size, int from, int perPick = 1) =>
        $"[UnityCrossThreadLogger]Draft.Notify {{\"draftId\":\"{DraftId}\",\"SelfPick\":{pick - 1 + from},\"SelfPack\":{pack - 1 + from},\"PackCards\":\"{string.Join(",", Cards(pack, pick, size, perPick))}\"}}\n";

    private static string MakePick(int pack, int pick, int size, int from, int perPick = 1) => Request("EventPlayerDraftMakePick",
        new { DraftId, GrpIds = Cards(pack, pick, size, perPick).Take(perPick), Pack = pack - 1 + from, Pick = pick - 1 + from });

    private static string Business(int pack, int pick, int size, string playerId = "REALPLAYERID42") => Request("LogBusinessEvents", new
    {
        PlayerId = playerId, DraftId, EventId = HumanEvent, PackNumber = pack, PickNumber = pick,
        PickGrpId = Cards(pack, pick, size)[0], CardsInPack = Cards(pack, pick, size), AutoPick = false, TimeRemainingOnPick = 12.5,
    });

    private static string HumanDraft(int from, int size = 3, int perPick = 1, bool firstShown = true)
    {
        var log = new StringBuilder("[UnityCrossThreadLogger]12/20/2026 9:00:00 PM\n");
        for (var pack = 1; pack <= 3; pack++)
            for (var pick = 1; pick <= size / perPick; pick++)
            {
                if (firstShown || pack > 1 || pick > 1) log.Append(Notify(pack, pick, size, from, perPick));
                log.Append(MakePick(pack, pick, size, from, perPick));
            }
        return log.ToString();
    }

    private static IReadOnlyList<GameStream> Record(string log, bool open = false) =>
        ArenaLogParser.ParseText(new StringReader(log), null, "test", includeOpen: open, record: true).Streams!;

    private static DraftRecord Read(GameStream s)
    {
        Assert.Null(s.Withheld);
        return ArenaDraft.Replay(GameStreamFile.Read(GameStreamFile.Write(s)));
    }

    private static string Card(int id) => $"Arena card {id}";

    [Fact]
    public void A_quick_draft_becomes_a_recording_with_every_pack_and_pick()
    {
        var stream = Assert.Single(Record(string.Concat(BotDraft()) + Complete(BotEvent, bot: true)));
        Assert.Equal((ArenaDraft.Format, "arena", BotEvent), (stream.Header.Format, stream.Header.Source, stream.Header.EventName));
        Assert.Equal($"draft-{CourseId}", stream.Header.ExternalMatchId);   // a bot draft goes by its course
        Assert.True(stream.Header.Complete);

        var draft = Read(stream);
        Assert.True(draft.Complete);
        Assert.Equal(CourseId, draft.EventNumber);   // the event's id in the ledger
        Assert.Equal(["FRA", "FRA", "FRA"], draft.SetCodes);
        Assert.Equal([(1, 1), (1, 2), (1, 3), (2, 1), (2, 2), (2, 3), (3, 1), (3, 2), (3, 3)], draft.Picks.Select(p => (p.Pack, p.Pick)));
        Assert.Equal([Card(1101), Card(1102), Card(1103)], draft.Picks[0].Options);
        Assert.Equal([Card(1101)], draft.Picks[0].Picked);
        Assert.Equal(9, draft.Pool.Count());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_draft_against_players_reads_the_same_whichever_number_arena_counts_from(int from)
    {
        var stream = Assert.Single(Record(HumanDraft(from) + Complete(HumanEvent, bot: false)));
        Assert.Equal(($"draft-{DraftId}", HumanEvent), (stream.Header.ExternalMatchId, stream.Header.EventName));
        var draft = Read(stream);
        Assert.True(draft.Complete);
        Assert.Equal((1, 1), (draft.Picks[0].Pack, draft.Picks[0].Pick));
        Assert.Equal((3, 3), (draft.Picks[^1].Pack, draft.Picks[^1].Pick));
        Assert.Equal(CourseId, draft.EventNumber);
    }

    [Fact]
    public void Two_cards_a_pick_are_both_kept()
    {
        var draft = Read(Assert.Single(Record(HumanDraft(1, size: 6, perPick: 2) + Complete(HumanEvent, bot: false))));
        Assert.True(draft.Complete);
        Assert.Equal([Card(1101), Card(1102)], draft.Picks[0].Picked);
        Assert.Equal(18, draft.Pool.Count());
    }

    [Fact]
    public void A_first_pack_never_shown_is_left_out_unless_the_business_event_has_it()
    {
        var without = Read(Assert.Single(Record(HumanDraft(1, firstShown: false) + Complete(HumanEvent, bot: false))));
        Assert.Equal(8, without.Picks.Count);
        Assert.Equal((1, 2), (without.Picks[0].Pack, without.Picks[0].Pick));
        Assert.False(without.Complete);

        // The two messages may count from different numbers
        var stream = Assert.Single(Record(Business(1, 1, 3) + HumanDraft(0, firstShown: false) + Complete(HumanEvent, bot: false)));
        var with = Read(stream);
        Assert.True(with.Complete);
        Assert.Equal([Card(1101)], with.Picks[0].Picked);
        Assert.DoesNotContain("REALPLAYERID42", string.Join("\n", stream.Entries));
    }

    [Fact]
    public void A_pick_not_logged_leaves_its_pack_and_the_draft_incomplete()
    {
        var log = HumanDraft(1).Replace(MakePick(2, 1, 3, 1), "", StringComparison.Ordinal);
        var draft = Read(Assert.Single(Record(log + Complete(HumanEvent, bot: false))));
        Assert.Equal(9, draft.Picks.Count);
        Assert.Empty(draft.Picks.Single(p => (p.Pack, p.Pick) == (2, 1)).Picked);
        Assert.False(draft.Complete);
    }

    [Fact]
    public void Submitting_the_deck_ends_a_draft_whose_end_was_missed()
    {
        var deck = Response("EventSetDeckV3", $"{{\"CourseId\":\"{CourseId}\",\"InternalEventName\":\"{BotEvent}\"}}");
        var stream = Assert.Single(Record(string.Concat(BotDraft()) + deck));
        Assert.Equal($"draft-{CourseId}", stream.Header.ExternalMatchId);
        Assert.True(Read(stream).Complete);
    }

    [Fact]
    public void The_same_quick_draft_entered_again_is_another_draft()
    {
        var streams = Record(string.Concat(BotDraft().Take(4)) + string.Concat(BotDraft(shift: 5000)) + Complete(BotEvent, bot: true));
        Assert.Equal(2, streams.Count);
        Assert.Equal((4, false), (Read(streams[0]).Picks.Count, Read(streams[0]).Complete));
        Assert.Equal((9, true), (Read(streams[1]).Picks.Count, Read(streams[1]).Complete));
    }

    [Fact]
    public void A_draft_message_never_changes_the_matches_around_it()
    {
        var plain = ArenaLogParser.ParseText(new StringReader(SyntheticLog.Text), null, "test", includeOpen: true, record: true);
        var mixed = ArenaLogParser.ParseText(new StringReader(string.Concat(BotDraft()) + Complete(BotEvent, bot: true) + SyntheticLog.Text), null, "test", includeOpen: true, record: true);
        Assert.Equal(plain.Matches.Select(ContractJson.SerializeOne), mixed.Matches.Select(ContractJson.SerializeOne));
        Assert.Equal(plain.IgnoredKinds, mixed.IgnoredKinds);
        Assert.Equal(plain.Streams!.SelectMany(s => s.Entries), mixed.Streams!.Where(s => s.Header.Format == ArenaRecording.Format).SelectMany(s => s.Entries));
    }

    [Fact]
    public void Arenas_own_log_copies_and_scrubbed_logs_read_the_same()
    {
        var log = Business(1, 1, 3) + HumanDraft(1, firstShown: false) + Complete(HumanEvent, bot: false);
        var picks = JsonSerializer.Serialize(Read(Assert.Single(Record(log))).Picks);
        var copy = log.Replace("[UnityCrossThreadLogger]", "[1234] [UnityCrossThreadLogger]", StringComparison.Ordinal);
        Assert.Equal(picks, JsonSerializer.Serialize(Read(Assert.Single(Record(copy))).Picks));

        var scrubbed = ArenaLogScrubber.Scrub(new StringReader(copy));
        foreach (var secret in new[] { "REALPLAYERID42", DraftId, CourseId }) Assert.DoesNotContain(secret, scrubbed);
        Assert.Equal(picks, JsonSerializer.Serialize(Read(Assert.Single(Record(scrubbed))).Picks));
    }

    /// <summary>A real Premier Draft (2026-12-26, scrubbed, its draft messages only): what was picked is the pool Arena reports at its end.</summary>
    [Fact]
    public void A_real_premier_draft_reads_whole_and_its_picks_are_arenas_pool()
    {
        var log = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "corpus", "arena", "premier-draft-trk.log"));
        var stream = Assert.Single(Record(log));
        Assert.Equal("PremierDraft_TRK_20261110", stream.Header.EventName);
        var draft = Read(stream);
        Assert.True(draft.Complete);
        Assert.Equal(Enumerable.Range(1, 3).SelectMany(pack => Enumerable.Range(1, 14).Select(pick => (pack, pick))), draft.Picks.Select(p => (p.Pack, p.Pick)));
        Assert.All(draft.Picks, p => { Assert.Equal(15 - p.Pick, p.Options.Count); Assert.Contains(Assert.Single(p.Picked), p.Options); });

        var last = log.TrimEnd().Split('\n')[^1];
        var pool = JsonDocument.Parse(last).RootElement.GetProperty("CardPool").EnumerateArray().Select(c => Card(c.GetInt32()));
        Assert.Equal(pool.Order(), draft.Pool.Order());
    }

    [Theory]
    [InlineData("12/20/2026 9:00:00 PM", 12, 20)]
    [InlineData("20/12/2026 21:00:00", 12, 20)]
    [InlineData("2026-12-20 21:00:00", 12, 20)]
    public void A_log_time_reads_whatever_the_pcs_format(string text, int month, int day)
    {
        var at = ArenaTime.Parse(text, new Clock(new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero)))!.Value;
        Assert.Equal(new DateTimeOffset(2026, month, day, 21, 0, 0, TimeSpan.Zero), at);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    // ---- the live source ------------------------------------------------------------------------------------

    private static string Session(string name, string body)
    {
        var start = new StringBuilder("Mono path[0] = 'C:/Games/MTGA/MTGA_Data/Managed'\nDETAILED LOGS: ENABLED\n");
        while (start.Length < ArenaLiveSource.SessionBytes) start.Append($"[Startup] session {name} noise line\n");
        return start + body;
    }

    private ArenaLiveSource Source(string? cursor = null, bool record = true)
    {
        var source = new ArenaLiveSource(_dir, "test", openCards: _ => null) { Record = record };
        source.Restore(cursor);
        return source;
    }

    [Fact]
    public void A_draft_left_and_taken_up_again_is_recorded_whole_though_its_first_logs_are_gone()
    {
        var parts = BotDraft();
        File.WriteAllText(Current, Session("A", string.Concat(parts.Take(4))));
        string? cursor;
        using (var first = Source()) { var batch = first.Poll(); Assert.Empty(batch.Streams!); cursor = batch.Cursor; }

        // Two Arena starts later: session A's log is no longer there. Arena shows the open pack again
        File.WriteAllText(Previous, Session("B", ""));
        File.WriteAllText(Current, Session("C", string.Concat(parts.Skip(3)) + Complete(BotEvent, bot: true)));
        using var later = Source(cursor);
        var done = later.Poll();
        var draft = Read(Assert.Single(done.Streams!));
        Assert.True(draft.Complete);
        Assert.Equal(9, draft.Picks.Count);
        Assert.DoesNotContain("\"entries\"", done.Cursor);   // nothing kept once it's recorded

        using var again = Source(done.Cursor);
        Assert.Empty(again.Poll().Streams!);
    }

    [Fact]
    public void Nothing_is_recorded_or_kept_while_recording_is_off()
    {
        File.WriteAllText(Current, Session("A", string.Concat(BotDraft().Take(4))));
        using var source = Source(record: false);
        var batch = source.Poll();
        Assert.Empty(batch.Streams!);
        Assert.DoesNotContain("PickNext", batch.Cursor);
    }
}

/// <summary>This machine's Arena logs, when they hold a draft (aggregates only; skipped elsewhere).</summary>
public class RealArenaDraftsProbe(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void Local_drafts_read()
    {
        var logs = new[] { "Player-prev.log", "Player.log" }.Select(f => Path.Combine(ArenaPaths.DefaultLogDirectory(), f)).Where(File.Exists).ToList();
        if (logs.Count == 0) return;
        var streams = ArenaLogParser.ParseFiles(logs, null, "probe", includeOpen: true, record: true).Streams!.Where(s => s.Header.Format == ArenaDraft.Format).ToList();
        output.WriteLine($"{streams.Count} drafts");
        foreach (var s in streams)
        {
            Assert.Null(s.Withheld);
            var d = ArenaDraft.Replay(s);
            output.WriteLine($"{d.Picks.Count} packs, {d.Pool.Count()} taken, complete {d.Complete}");
        }
    }
}
