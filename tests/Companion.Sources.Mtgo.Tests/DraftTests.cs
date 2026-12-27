using Xunit.Abstractions;
using Companion.Contracts;

namespace Companion.Sources.Mtgo.Tests;

public class DraftTests
{
    /// <summary>A draft log as MTGO writes it (2026-12 layout, its wrong pick numbers included): 3 packs of 3 cards, a table of 4. Names are invented.</summary>
    private static string[] Log(bool complete = true)
    {
        var lines = new List<string>
        {
            "Event #: 11209", "Time:    29/09/2026 21:37:50", "Players:",
            "    AliceDrafts", "--> TestPilot", "    Carol_99", "    Dave", "",
        };
        string[][] packs =
        [
            ["Lightning Bolt", "Counterspell", "Giant Growth"], ["Shock", "Opt"], ["Divination"],
            ["Llanowar Elves", "Duress", "Negate"], ["Swords to Plowshares", "Ponder"], ["Brainstorm"],
            ["Dark Ritual", "Island", "Thoughtseize"], ["Mountain", "Plains"], ["Forest"],
        ];
        var n = 0;
        for (var pack = 1; pack <= 3; pack++)
            for (var pick = 1; pick <= 3; pick++, n++)
            {
                if (!complete && pack == 2 && pick == 2) continue;
                lines.Add($"------ Pack {pack}: Reality Fracture ------ ");
                lines.Add("");
                lines.Add($"Pack {pack} pick {(pick == 1 ? 1 : 2)}:");   // MTGO's own (wrong) numbering
                var cards = packs[n];
                for (var i = 0; i < cards.Length; i++) lines.Add((i == cards.Length - 1 ? "--> " : "    ") + cards[i]);
                lines.Add("");
                lines.Add($"Picked: {cards[^1]}");
                lines.Add("");
            }
        return [.. lines];
    }

    private static readonly MtgoDraft.DraftFile File =
        MtgoDraft.ReadName(@"C:\Docs\TestPilot-2026.9.29-11209-36005923-FRAFRAFRA.txt")!;

    [Fact]
    public void The_file_name_gives_the_draft_id_event_number_date_and_set_codes()
    {
        Assert.Equal("TestPilot", File.ScreenName);
        Assert.Equal(new DateOnly(2026, 9, 29), File.Date);
        Assert.Equal("36005923", File.DraftId);
        Assert.Equal("11209", File.EventNumber);
        Assert.Equal(["FRA", "FRA", "FRA"], File.SetCodes);

        var older = MtgoDraft.ReadName(@"C:\Docs\Test Pilot-2026.7.23-12848539-C03C03C03.txt")!;
        Assert.Equal("12848539", older.DraftId);
        Assert.Null(older.EventNumber);
        Assert.Null(MtgoDraft.ReadName(@"C:\Docs\notes.txt"));
    }

    [Fact]
    public void A_draft_log_becomes_a_recording_with_every_pack_and_pick_and_no_names()
    {
        var stream = MtgoDraft.Build(File, Log(), TimeZoneInfo.Utc, "t")!;
        Assert.Null(stream.Withheld);
        Assert.Equal(MtgoDraft.Format, stream.Header.Format);
        Assert.Equal("draft-36005923", stream.Header.ExternalMatchId);
        Assert.Equal(new DateTimeOffset(2026, 9, 29, 21, 37, 50, TimeSpan.Zero), stream.Header.StartedAt);
        Assert.True(stream.Header.Complete);
        Assert.Equal("Reality Fracture", stream.Header.EventName);
        var text = string.Join("\n", stream.Entries);
        foreach (var name in new[] { "AliceDrafts", "TestPilot", "Carol_99", "Dave" }) Assert.DoesNotContain(name, text);

        var draft = MtgoDraft.Replay(stream);
        Assert.Equal(9, draft.Picks.Count);
        Assert.Equal((2, 4), (draft.Seat, draft.Seats));
        Assert.True(draft.Complete);
        var first = draft.Picks[0];
        Assert.Equal((1, 1, "Reality Fracture"), (first.Pack, first.Pick, first.PackName));
        Assert.Equal(["Lightning Bolt", "Counterspell", "Giant Growth"], first.Options);
        Assert.Equal(["Giant Growth"], first.Picked);
        Assert.Equal([1, 2, 3, 1, 2, 3, 1, 2, 3], draft.Picks.Select(p => p.Pick));
        Assert.Equal(["Giant Growth", "Opt", "Divination", "Negate", "Ponder", "Brainstorm", "Thoughtseize", "Plains", "Forest"], draft.Pool);
    }

    [Fact]
    public void A_missing_pick_leaves_the_draft_incomplete()
    {
        var draft = MtgoDraft.Replay(MtgoDraft.Build(File, Log(complete: false), TimeZoneInfo.Utc, "t")!);
        Assert.Equal(8, draft.Picks.Count);
        Assert.False(draft.Complete);
    }

    [Fact]
    public void A_text_file_that_isnt_a_draft_log_is_no_recording() =>
        Assert.Null(MtgoDraft.Build(File, ["Dear diary", "Pack 1 pick 1:"], TimeZoneInfo.Utc, "t"));

    [Fact]
    public void My_name_outside_a_card_line_withholds_the_recording()
    {
        var log = Log().ToList();
        log.Insert(2, "Host: TestPilot");
        var stream = MtgoDraft.Build(File, log, TimeZoneInfo.Utc, "t")!;
        Assert.Equal("a player name in a line entry", stream.Withheld);
        Assert.Empty(stream.Entries);
    }

    [Fact]
    public void The_source_records_each_of_my_draft_logs_once_and_only_when_recording_is_on()
    {
        using var mtgo = new FakeMtgo();
        mtgo.History();
        var folder = Directory.CreateTempSubdirectory("pyro-drafts-").FullName;
        try
        {
            var settled = (mtgo.Time.Now - TimeSpan.FromMinutes(5)).UtcDateTime;
            foreach (var name in new[] { "TestPilot-2026.9.29-11209-36005923-FRAFRAFRA.txt", "Someone Else-2026.9.29-11209-36005999-FRAFRAFRA.txt" })
            {
                var path = Path.Combine(folder, name);
                System.IO.File.WriteAllLines(path, Log());
                System.IO.File.SetLastWriteTimeUtc(path, settled);
            }
            using var source = new MtgoFileSource(mtgo.Root, "t", "TestPilot", mtgo.Time, () => true, TimeZoneInfo.Utc, null, folder);

            Assert.Empty(source.Poll().Streams ?? []);   // recording off: nothing, and nothing marked as done

            source.Record = true;
            mtgo.Time.Now += MtgoFileSource.DraftScanInterval;
            var stream = Assert.Single(source.Poll().Streams ?? []);
            Assert.Equal("draft-36005923", stream.Header.ExternalMatchId);

            var cursor = source.CursorJson();
            using var again = new MtgoFileSource(mtgo.Root, "t", "TestPilot", mtgo.Time, () => true, TimeZoneInfo.Utc, null, folder) { Record = true };
            again.Restore(cursor);
            mtgo.Time.Now += MtgoFileSource.DraftScanInterval;
            Assert.Empty(again.Poll().Streams ?? []);   // recorded already (the cursor remembers it)
        }
        finally { Directory.Delete(folder, true); }
    }
}

/// <summary>This machine's MTGO draft logs, when there are any (aggregates only; skipped elsewhere).</summary>
public class RealDraftsProbe(ITestOutputHelper output)
{
    [Fact]
    public void Local_draft_logs_read()
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var files = MtgoDraft.Find(folder, null).ToList();
        if (files.Count == 0) return;
        foreach (var f in files)
        {
            var stream = MtgoDraft.Build(f, System.IO.File.ReadAllLines(f.Path), TimeZoneInfo.Local, "probe");
            Assert.NotNull(stream);
            Assert.Null(stream!.Withheld);
            var draft = MtgoDraft.Replay(stream);
            var packSizes = string.Join("/", draft.Picks.Where(p => p.Pick == 1).Select(p => p.Options.Count));
            output.WriteLine($"{draft.StartedAt:yyyy-MM-dd} {string.Join("", draft.SetCodes)} picks {draft.Picks.Count} packs {packSizes} " +
                             $"seat {draft.Seat}/{draft.Seats} complete {draft.Complete} size {GameStreamFile.Write(stream).Length} B");
            Assert.True(draft.Complete);
            Assert.All(draft.Picks, p => Assert.Single(p.Picked));
        }
    }
}
