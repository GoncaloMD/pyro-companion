using Companion.Contracts;

namespace Companion.Sources.Arena.Tests;

/// <summary>The scrubbed fixtures in contracts/fixtures must deserialize into the contract and keep their fingerprints.</summary>
public class ContractFixtureTests
{
    private static string FixturesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "contracts", "fixtures"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("contracts/fixtures"), "contracts", "fixtures");
    }

    public static TheoryData<string> Fixtures() => [.. Directory.GetFiles(FixturesDir(), "*.json").Select(f => Path.GetFileName(f))];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Fixture_matches_the_contract(string file)
    {
        var record = ContractJson.Deserialize(File.ReadAllText(Path.Combine(FixturesDir(), file)));
        Assert.NotNull(record);
        Assert.Equal(ClientMatchRecord.CurrentSchema, record.Schema);
        Assert.Contains(record.Source, new[] { "arena", "mtgo" });
        Assert.NotEmpty(record.ExternalMatchId);
        Assert.NotEmpty(record.Games);
        if (record.MyDeck is { } deck) Assert.Equal(DeckFingerprint.Compute(deck.Main), deck.Fingerprint);
    }

    [Fact]
    public void Opponent_left_fixture_carries_the_special_result()
    {
        var r = ContractJson.Deserialize(File.ReadAllText(Path.Combine(FixturesDir(), "mtgo-prelim-opponent-left.json")))!;
        Assert.Equal(SpecialResult.OpponentLeft, r.Special);
        Assert.Contains(r.Games, g => g.EndReason == GameEndReason.Timeout);
    }

    [Fact]
    public void Serializing_and_reading_back_is_lossless()
    {
        var original = ContractJson.Deserialize(File.ReadAllText(Path.Combine(FixturesDir(), "arena-ladder-bo3.json")))!;
        var again = ContractJson.Deserialize(ContractJson.Serialize([original])[1..^1].Trim())!;
        Assert.Equal(ContractJson.Serialize([original]), ContractJson.Serialize([again]));
    }
}
