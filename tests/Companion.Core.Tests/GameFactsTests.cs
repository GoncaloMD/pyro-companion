using Companion.Contracts;

namespace Companion.Core.Tests;

/// <summary>The one derivation of a game's compact stats (ledger docs/game-facts-plan.md §2): observed, never guessed.</summary>
public class GameFactsTests
{
    private static readonly CardRef Bolt = new("Lightning Bolt", 1, 1001, null, null);
    private static readonly CardRef Island = new("Island", 1, 1002, null, null);
    private static readonly CardRef Counter = new("Counterspell", 1, 1003, null, null);

    private static GameRecord Game(int? mulligans, GameLog? log) =>
        new(1, GameResult.Win, GameEndReason.Game, true, mulligans, 8, [], null, log);

    private static GameLog Log(IReadOnlyList<int>? opening, params GameEvent[] events) =>
        new(GameLog.CurrentVersion, [Bolt, Island, Counter], opening, events);

    [Fact]
    public void The_hand_is_the_kept_opening_hand_plus_my_draws_one_entry_per_card()
    {
        var facts = GameFactsDeriver.Derive(Game(1, Log([1, 1, 0],
            new GameEvent(1, "me", "draw", 2),
            new GameEvent(1, "opp", "draw"),            // the opponent's draws are never mine
            new GameEvent(2, "me", "draw", 0),
            new GameEvent(2, "me", "cast", 0))))!;      // casting doesn't add to the hand

        Assert.Equal((GameFactsDeriver.Version, 1, true, 0), (facts.Version, facts.Mulligans, facts.OpeningKnown, facts.UnnamedDraws));
        var hand = facts.Hand!.ToDictionary(h => h.Card.Name!);
        Assert.Equal((1, 1, 2), (hand["Lightning Bolt"].Opening, hand["Lightning Bolt"].Drawn, hand["Lightning Bolt"].Card.Qty));
        Assert.Equal((2, 0), (hand["Island"].Opening, hand["Island"].Drawn));
        Assert.Equal((0, 1), (hand["Counterspell"].Opening, hand["Counterspell"].Drawn));
    }

    [Fact]
    public void Draws_the_source_could_not_name_are_counted_not_guessed()
    {
        var facts = GameFactsDeriver.Derive(Game(0, Log(null,
            new GameEvent(1, "me", "draw"),
            new GameEvent(2, "me", "draw", 1))))!;

        Assert.False(facts.OpeningKnown);
        Assert.Equal(1, facts.UnnamedDraws);
        var card = Assert.Single(facts.Hand!);
        Assert.Equal(("Island", 0, 1), (card.Card.Name, card.Opening, card.Drawn));
    }

    [Fact]
    public void Cards_put_or_returned_into_my_hand_are_not_draws()
    {
        var facts = GameFactsDeriver.Derive(Game(0, Log([],
            new GameEvent(3, "me", "return", 0, To: "hand"),
            new GameEvent(4, "me", "put", 2, To: "hand"))))!;
        Assert.Empty(facts.Hand!);
    }

    [Fact]
    public void Without_a_game_log_only_the_mulligans_are_known()
    {
        var facts = GameFactsDeriver.Derive(Game(2, null))!;
        Assert.Equal((2, false, (int?)null), (facts.Mulligans, facts.OpeningKnown, facts.UnnamedDraws));
        Assert.Null(facts.Hand);
    }

    [Fact]
    public void A_game_with_nothing_observed_has_no_facts()
    {
        Assert.Null(GameFactsDeriver.Derive(Game(null, null)));
        Assert.Null(Game(null, null).WithFacts().Facts);
    }

    [Fact]
    public void Facts_stay_when_the_game_log_is_dropped_for_size()
    {
        var game = Game(1, Log([0], new GameEvent(1, "me", "draw", 1))).WithFacts();
        var record = Records.Match("m1") with { Games = [game] };
        var json = ContractJson.SerializeWithin(record, maxBytes: 1);   // forces every log out
        var back = ContractJson.Deserialize(json)!.Games[0];
        Assert.Null(back.Log);
        Assert.Equal(2, back.Facts!.Hand!.Count);
        Assert.Contains("\"facts\":{\"version\":1,\"mulligans\":1,\"opening_known\":true,\"unnamed_draws\":0,\"hand\":[", json);
    }
}
