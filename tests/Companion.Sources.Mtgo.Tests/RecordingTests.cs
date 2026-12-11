using Companion.Contracts;

namespace Companion.Sources.Mtgo.Tests;

/// <summary>MTGO game recordings (masterplan E8): built when a match's record is sent, replayed to the same record, names scrubbed.</summary>
public class RecordingTests
{
    private const string Token = "11111111-1111-4111-8111-111111111111";

    private const string DeckXml = """
        <CardGrouping Name="Izzet" NetDeckId="7" GroupingType="Deck" FormatCode="CSTANDARD" Timestamp="2026-11-01T00:00:00Z">
        <Item CatId="102392" Quantity="4" IsSideboard="false" /><Item CatId="1" Quantity="4" IsSideboard="false" /><Item CatId="2" Quantity="4" IsSideboard="false" />
        </CardGrouping>
        """;

    private static (SourceBatch Batch, FakeMtgo Mtgo) Played(string me = "Alice", string opp = "Bolt", bool record = true, string description = "Play up to 5 rounds")
    {
        var mtgo = new FakeMtgo();
        var start = mtgo.Local(TimeSpan.FromMinutes(30));
        mtgo.History(NrbfWriter.Match(2, start, 2, 0, 2, description));
        mtgo.Log(new LogBuilder(Token) { Clock = start.AddSeconds(19) }.Start(me, opp)
            .Game(me, true, $"@P{me} wins the game.", me, opp)
            // A player named like a word of a card: the card's name is never touched
            .Line($"@P{opp} casts @[Lightning Bolt@:102392,7:@] targeting {me}.")
            .Game(opp, true, $"@P{me} wins the game.", me, opp)
            .Line($"@P{me} wins the match 2-0"));
        mtgo.Deck(DeckXml);
        var source = mtgo.Source(me);
        source.Record = record;
        source.Restore(null);
        return (source.Poll(), mtgo);
    }

    [Fact]
    public void A_sent_match_is_recorded_and_its_recording_replays_to_the_same_record()
    {
        var (batch, mtgo) = Played();
        using (mtgo)
        {
            var record = Assert.Single(batch.Records);
            var stream = Assert.Single(batch.Streams!);
            Assert.Null(stream.Withheld);
            Assert.Equal((MtgoRecording.Format, "mtgo", "2", true), (stream.Header.Format, stream.Header.Source, stream.Header.ExternalMatchId, stream.Header.Complete));
            var replayed = MtgoRecording.Replay(GameStreamFile.Read(GameStreamFile.Write(stream)), "test");
            Assert.Equal(ContractJson.SerializeOne(record), ContractJson.SerializeOne(replayed));
        }
    }

    [Fact]
    public void Player_names_become_me_and_opp_and_card_names_stay_whole()
    {
        var (batch, mtgo) = Played();
        using (mtgo)
        {
            var text = string.Join("\n", Assert.Single(batch.Streams!).Entries);
            Assert.DoesNotContain("Alice", text);
            Assert.Contains("@[Lightning Bolt@:102392,7:@] targeting me.", text);
            Assert.Contains("\"text\":\"opp casts @[Lightning Bolt", text);
            Assert.Contains("me wins the match 2-0", text);
        }
    }

    [Fact]
    public void A_casual_rooms_typed_name_is_not_recorded()
    {
        var (batch, mtgo) = Played(description: "anyone up for a game with Carol?");
        using (mtgo)
        {
            var stream = Assert.Single(batch.Streams!);
            Assert.DoesNotContain("Carol", string.Join("\n", stream.Entries));
            Assert.Null(stream.Header.EventName);
        }
    }

    [Fact]
    public void Nothing_is_recorded_while_recording_is_off()
    {
        var (batch, mtgo) = Played(record: false);
        using (mtgo)
        {
            Assert.Single(batch.Records);
            Assert.Empty(batch.Streams!);
        }
    }

    [Fact]
    public void A_name_left_in_a_line_withholds_the_recording()
    {
        var names = new List<(string, string)> { ("Alice", "me"), ("Bolt", "opp") };
        Assert.Equal("opp casts @[Lightning Bolt@:1,2:@] on me", MtgoRecording.Scrub("Bolt casts @[Lightning Bolt@:1,2:@] on Alice", names));
        Assert.Null(MtgoRecording.Leak("opp casts @[Lightning Bolt@:1,2:@]", names));
        Assert.Equal("a player name", MtgoRecording.Leak("gg Alice", names));
        Assert.Equal("an e-mail address", MtgoRecording.Leak("write to alice@example.com", names));
    }
}
