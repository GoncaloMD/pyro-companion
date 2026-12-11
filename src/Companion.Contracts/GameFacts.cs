namespace Companion.Contracts;

/// <summary>
/// A game's compact stats (masterplan E8, ledger docs/game-facts-plan.md): what was observed, never guessed. Kept by
/// the ledger after the game log itself is gone, so they travel in the record on their own (the log may be dropped
/// for size; these never are). Every field is unknown (null) when the source couldn't observe it.
/// </summary>
/// <param name="Version">The deriver's version (<see cref="GameFactsDeriver.Version"/>); the ledger replaces facts only with newer ones.</param>
/// <param name="Mulligans">How many times I mulliganed (London: 1 = kept 7 and put 1 on the bottom).</param>
/// <param name="OpeningKnown">Whether the kept opening hand was read.</param>
/// <param name="UnnamedDraws">My draws the source saw but couldn't name (MTGO: a draw no hand read covered); null: no game log.</param>
/// <param name="Hand">The cards in my hand: the kept opening hand and the cards I drew, one entry per card; null: no game log.</param>
public sealed record GameFacts(
    int Version,
    int? Mulligans,
    bool OpeningKnown,
    int? UnnamedDraws,
    IReadOnlyList<HandCard>? Hand);

/// <param name="Card">The card (its <see cref="CardRef.Qty"/> = <paramref name="Opening"/> + <paramref name="Drawn"/>).</param>
/// <param name="Opening">Copies in the kept opening hand.</param>
/// <param name="Drawn">Copies drawn after it. Draws only: a card put into or returned to my hand by an effect is not
/// counted where the source tells them apart (Arena); MTGO's hand reads can't, so there it may be one.</param>
public sealed record HandCard(CardRef Card, int Opening, int Drawn);

/// <summary>
/// The one derivation of <see cref="GameFacts"/> (docs/game-facts-plan.md §2), for every source: it reads only the
/// game's record and its <see cref="GameLog"/>, so a recording replays to the same facts.
/// </summary>
public static class GameFactsDeriver
{
    /// <summary>v1 (2026-12-06): mulligans, the opening hand, my draws.</summary>
    public const int Version = 1;

    /// <summary>The game with its facts; a game with nothing observed (no mulligan count, no log) gets none.</summary>
    public static GameRecord WithFacts(this GameRecord game) => game with { Facts = Derive(game) };

    public static GameFacts? Derive(GameRecord game)
    {
        var log = game.Log;
        if (game.Mulligans is null && log is null) return null;
        if (log is null) return new GameFacts(Version, game.Mulligans, OpeningKnown: false, UnnamedDraws: null, Hand: null);

        var opening = log.OpeningHand ?? [];
        var draws = log.Events.Where(e => e is { P: "me", K: "draw" }).ToList();
        var drawn = draws.Select(e => e.C).OfType<int>();

        // One entry per card: the log lists a card once, but two entries may still name the same card
        var hand = opening.Select(i => (Index: i, Opening: 1, Drawn: 0))
            .Concat(drawn.Select(i => (Index: i, Opening: 0, Drawn: 1)))
            .Where(x => x.Index >= 0 && x.Index < log.Cards.Count)
            .GroupBy(x => Identity(log.Cards[x.Index]))
            .Select(g =>
            {
                var (o, d) = (g.Sum(x => x.Opening), g.Sum(x => x.Drawn));
                return new HandCard(log.Cards[g.First().Index] with { Qty = o + d }, o, d);
            })
            .ToList();

        return new GameFacts(Version, game.Mulligans, log.OpeningHand is not null, draws.Count(e => e.C is null), hand);
    }

    /// <summary>What makes two card references the same card: the client's id, else the name.</summary>
    private static (int?, int?, string?) Identity(CardRef c) =>
        c.ArenaId is not null || c.MtgoId is not null ? (c.ArenaId, c.MtgoId, null) : (null, null, c.Name);
}
