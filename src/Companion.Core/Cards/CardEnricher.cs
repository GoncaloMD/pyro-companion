using Companion.Contracts;

namespace Companion.Core.Cards;

/// <summary>What one enrichment pass did.</summary>
/// <param name="Resolved">Distinct cards known (cache or Scryfall).</param>
/// <param name="Unknown">Distinct cards Scryfall doesn't know (e.g. Alchemy-only): they keep the client's name.</param>
/// <param name="LookupError">Set when Scryfall couldn't be asked: the records went through with what the cache knew.</param>
/// <param name="Unnamed">MTGO ids nobody could name (Scryfall nor MTGO's catalogue): their cards were left out.</param>
public sealed record EnrichPass(int Resolved, int Unknown, string? LookupError, IReadOnlyList<int>? Unnamed = null);

/// <summary>
/// The pipeline's Enricher (architecture §5, §9): turns the cards a source reported into the ledger's spelling.
/// <list type="bullet">
/// <item>Names become Scryfall's (multi-faced cards as <c>A // B</c>, as the ledger stores them); oracle ids, type
/// lines, mana values, layouts and colour identities are added (the ledger groups committed lists by them).</item>
/// <item>The deck's fingerprint is recomputed over oracle ids, so it survives renames and reprints.</item>
/// <item>Colours a source couldn't tell (MTGO) are filled in: the deck's from its non-land main-deck cards' colour
/// identity (the webapp's fallback reads the list the same way); the opponent's from the non-land cards seen, or, when
/// only lands were seen, their colour identity (§9 point 5).</item>
/// </list>
/// Best effort, never blocking: a card nobody knows keeps the client's name, and when Scryfall can't be reached the
/// records go through with what the cache knows (a later, richer pass may replace them through the outbox).
/// An MTGO id Scryfall doesn't know and that came without a name (the add-on's deck reads carry ids only) is named
/// from MTGO's own catalogue (<paramref name="mtgo"/>), then asked by that name.
/// </summary>
public sealed class CardEnricher(CardCache cache, ICardLookup lookup, IMtgoCatalog? mtgo = null)
{
    public async Task<(IReadOnlyList<ClientMatchRecord> Records, EnrichPass Pass)> EnrichAsync(
        IReadOnlyList<ClientMatchRecord> records, CancellationToken ct = default)
    {
        var cards = records.SelectMany(AllCards).ToList();
        var known = new Dictionary<string, ResolvedCard?>();
        var named = new Dictionary<int, string>();   // MTGO ids named by MTGO's catalogue
        // By MTGO id first; a foil whose id Scryfall doesn't know is asked again by its regular printing's id; a card
        // still unknown, by its name (MTGO's catalogue names the ones that came without)
        var error = await ResolveAsync(cards.Select(PrimaryKey).OfType<CardKey>(), known, ct);
        if (error is null)
            error = await ResolveAsync(cards
                .Where(c => known.GetValueOrDefault(PrimaryKey(c)?.Key ?? "") is null)
                .Select(Regular).OfType<CardKey>(), known, ct);
        if (mtgo is not null)   // local files: names the cards even when Scryfall can't be reached
        {
            var unnamed = cards.Where(c => c.MtgoId is not null && string.IsNullOrWhiteSpace(c.Name) && Find(c, known, named) is null)
                .Select(c => c.MtgoId!.Value).ToHashSet();
            if (unnamed.Count > 0)
                foreach (var (id, name) in await Task.Run(() => mtgo.NamesOf(unnamed), ct)) named[id] = name;
        }
        if (error is null)
            error = await ResolveAsync(cards
                .Where(c => c.MtgoId is not null && NameOf(c, named) is not null && Find(c, known, named) is null)
                .Select(c => new CardKey(NameOf(c, named), null)), known, ct);

        var enriched = records.Select(r => Enrich(r, known, named)).ToList();
        var dropped = cards.Where(c => c.MtgoId is not null && NameOf(c, named) is null && Find(c, known, named) is null)
            .Select(c => c.MtgoId!.Value).Distinct().Order().ToList();
        return (enriched, new EnrichPass(
            cards.Where(c => Find(c, known, named) is not null).DistinctBy(c => Find(c, known, named)!.Name).Count(),
            cards.Where(c => PrimaryKey(c) is not null && Find(c, known, named) is null).DistinctBy(c => PrimaryKey(c)!.Value.Key).Count(),
            error, dropped.Count > 0 ? dropped : null));
    }

    /// <summary>The card's name: the source's, else MTGO's catalogue's for its id.</summary>
    private static string? NameOf(CardRef c, IReadOnlyDictionary<int, string> named) =>
        !string.IsNullOrWhiteSpace(c.Name) ? c.Name
        : c.MtgoId is { } id && named.TryGetValue(id, out var name) ? name
        : null;

    /// <summary>Fills <paramref name="known"/> from the cache, then Scryfall; returns the lookup's error, if any.</summary>
    private async Task<string?> ResolveAsync(IEnumerable<CardKey> keys, Dictionary<string, ResolvedCard?> known, CancellationToken ct)
    {
        var ask = new List<CardKey>();
        foreach (var k in keys.DistinctBy(k => k.Key))
        {
            if (known.ContainsKey(k.Key)) continue;
            var (isKnown, card) = cache.Get(k.Key);
            if (isKnown) known[k.Key] = card; else ask.Add(k);
        }
        if (ask.Count == 0) return null;
        try
        {
            var found = await lookup.LookupAsync(ask, ct);
            foreach (var k in ask)
            {
                var card = found.GetValueOrDefault(k.Key);
                cache.Put(k.Key, card);
                known[k.Key] = card;
            }
            return null;
        }
        catch (CardLookupUnavailableException e)
        {
            return e.Message;   // nothing cached: asked again next pass
        }
    }

    /// <summary>A card's answer: by its MTGO id, else its regular printing's id (a foil), else by its name (the source's or MTGO's catalogue's).</summary>
    private static ResolvedCard? Find(CardRef c, IReadOnlyDictionary<string, ResolvedCard?> known, IReadOnlyDictionary<int, string> named) =>
        (PrimaryKey(c) is { } k ? known.GetValueOrDefault(k.Key) : null)
        ?? (Regular(c) is { } r ? known.GetValueOrDefault(r.Key) : null)
        ?? (c.MtgoId is not null && NameOf(c, named) is { } name ? known.GetValueOrDefault(new CardKey(name, null).Key) : null);

    private static ClientMatchRecord Enrich(ClientMatchRecord r, IReadOnlyDictionary<string, ResolvedCard?> known, IReadOnlyDictionary<int, string> named)
    {
        ResolvedCard? Lookup(CardRef c) => Find(c, known, named);
        CardRef Fix(CardRef c) => Lookup(c) is { } card
            ? c with
            {
                Name = card.Name, OracleId = card.OracleId ?? c.OracleId,
                TypeLine = card.TypeLine ?? c.TypeLine, Cmc = card.Cmc ?? c.Cmc,
                Layout = card.Layout ?? c.Layout, ColorIdentity = card.ColorIdentity,
            }
            : c with { Name = NameOf(c, named) };   // unknown to Scryfall: MTGO's catalogue's name, if it had one
        // A card with no name (an MTGO id neither Scryfall nor MTGO's catalogue knows) is left out of the list
        List<CardRef> FixAll(IEnumerable<CardRef> cards) => [.. cards.Select(Fix).Where(c => !string.IsNullOrWhiteSpace(c.Name))];

        var deck = r.MyDeck;
        if (deck is not null)
        {
            var main = MergeByName(FixAll(deck.Main));
            deck = deck with
            {
                Main = main,
                Side = MergeByName(FixAll(deck.Side)),
                Commander = FixAll(deck.Commander),
                Fingerprint = DeckFingerprint.Compute(main),
                Colors = deck.Colors ?? DeckColors(deck.Main.Select(Lookup)),
            };
        }

        var games = r.Games.Select(g => g with
        {
            OppCardsSeen = FixAll(g.OppCardsSeen),
            MyDeckChanges = g.MyDeckChanges is null ? null : FixAll(g.MyDeckChanges),
            Log = g.Log is null ? null : g.Log with { Cards = FixAll(g.Log.Cards) },
            Facts = g.Facts?.Hand is null ? g.Facts : g.Facts with { Hand = [.. g.Facts.Hand.Select(h => h with { Card = Fix(h.Card) })] },
        }).ToList();

        var opponent = r.Opponent with
        {
            Commander = FixAll(r.Opponent.Commander),
            ColorsSeen = r.Opponent.ColorsSeen ?? SeenColors(r.Games.SelectMany(g => g.OppCardsSeen).Concat(r.Opponent.Commander).Select(Lookup)),
        };

        return r with { MyDeck = deck, Games = games, Opponent = opponent };
    }

    /// <summary>
    /// One line per card in a zone: the client lists each printing on its own (MTGO gives a foil, or another printing,
    /// its own catalogue id: "Dahar Master" 1 + 2 in one main deck, 2026-12-19), so named copies are summed, the first
    /// line's ids and data kept.
    /// </summary>
    internal static List<CardRef> MergeByName(List<CardRef> cards)
    {
        var merged = new List<CardRef>(cards.Count);
        var at = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            if (at.TryGetValue(card.Name!, out var i)) merged[i] = merged[i] with { Qty = merged[i].Qty + card.Qty };
            else { at[card.Name!] = merged.Count; merged.Add(card); }
        }
        return merged;
    }

    /// <summary>The deck's colours: its non-land cards' colour identity; null when no card is known (unknown, never guessed).</summary>
    private static string? DeckColors(IEnumerable<ResolvedCard?> cards)
    {
        var spells = cards.OfType<ResolvedCard>().Where(c => !c.IsLand).ToList();
        return spells.Count == 0 ? null : Union(spells.Select(c => c.ColorIdentity));
    }

    /// <summary>The opponent's colours from what was seen: non-land cards' colours, else the lands' colour identity.</summary>
    private static string? SeenColors(IEnumerable<ResolvedCard?> cards)
    {
        var seen = cards.OfType<ResolvedCard>().ToList();
        var fromSpells = Union(seen.Where(c => !c.IsLand).Select(c => c.Colors));
        if (fromSpells.Length > 0) return fromSpells;
        var fromLands = Union(seen.Where(c => c.IsLand).Select(c => c.ColorIdentity));
        return fromLands.Length > 0 ? fromLands : null;
    }

    private static string Union(IEnumerable<string> colors)
    {
        var all = string.Concat(colors);
        return string.Concat("WUBRG".Where(all.Contains));
    }

    private static IEnumerable<CardRef> AllCards(ClientMatchRecord r) =>
        (r.MyDeck is { } d ? d.Main.Concat(d.Side).Concat(d.Commander) : [])
        .Concat(r.Games.SelectMany(g => g.OppCardsSeen.Concat(g.MyDeckChanges ?? []).Concat(g.Log?.Cards ?? [])
            .Concat(g.Facts?.Hand?.Select(h => h.Card) ?? [])))
        .Concat(r.Opponent.Commander);

    /// <summary>By MTGO id when the source has one, else by name; a card with neither can't be looked up.</summary>
    /// <summary>
    /// A foil's regular printing: MTGO gives a foil (premium) copy its own catalog id, the regular one's + 1, and
    /// Scryfall knows only the regular one for recent sets (no <c>mtgo_foil_id</c>: TRK pools, 2026-12-10).
    /// </summary>
    private static CardKey? Regular(CardRef c) => c.MtgoId is { } id && id % 2 == 1 ? new CardKey(null, id - 1) : null;

    private static CardKey? PrimaryKey(CardRef c) =>
        c.MtgoId is { } id ? new CardKey(null, id)
        : !string.IsNullOrWhiteSpace(c.Name) ? new CardKey(c.Name, null)
        : null;
}
