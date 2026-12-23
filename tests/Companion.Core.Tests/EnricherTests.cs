using System.Net;
using System.Text.Json.Nodes;
using Companion.Contracts;
using Companion.Core.Cards;
using Companion.Core.Storage;

namespace Companion.Core.Tests;

/// <summary>A card lookup answering from a fixed list, counting what it was asked.</summary>
internal sealed class FakeLookup(params (CardKey Key, ResolvedCard Card)[] cards) : ICardLookup
{
    public List<string> Asked { get; } = [];
    public bool Down { get; set; }

    public Task<IReadOnlyDictionary<string, ResolvedCard>> LookupAsync(IReadOnlyList<CardKey> keys, CancellationToken ct = default)
    {
        if (Down) throw new CardLookupUnavailableException("offline");
        Asked.AddRange(keys.Select(k => k.Key));
        var known = cards.ToDictionary(c => c.Key.Key, c => c.Card);
        IReadOnlyDictionary<string, ResolvedCard> found = keys.Where(k => known.ContainsKey(k.Key)).ToDictionary(k => k.Key, k => known[k.Key]);
        return Task.FromResult(found);
    }
}

public class EnricherTests
{
    private static readonly ResolvedCard Giant = new("Bonecrusher Giant // Stomp", "oracle-giant", "R", "R", "adventure", false,
        "Creature â€” Giant // Instant â€” Adventure", 3);
    private static readonly ResolvedCard Bolt = new("Lightning Bolt", "oracle-bolt", "R", "R", "normal", false);
    private static readonly ResolvedCard Hydra = new("Hydroid Krasis", "oracle-krasis", "UG", "UG", "normal", false);
    private static readonly ResolvedCard Mountain = new("Mountain", "oracle-mountain", "", "R", "normal", true);
    private static readonly ResolvedCard Swamp = new("Swamp", "oracle-swamp", "", "B", "normal", true);

    private static FakeLookup Lookup() => new(
        (new CardKey("Bonecrusher Giant", null), Giant), (new CardKey("Lightning Bolt", null), Bolt),
        (new CardKey("Hydroid Krasis", null), Hydra), (new CardKey("Mountain", null), Mountain),
        (new CardKey("Swamp", null), Swamp), (new CardKey(null, 4242), Bolt));

    private static CardRef Card(string? name, int qty = 1, int? mtgoId = null) => new(name, qty, null, mtgoId, null);

    private static ClientMatchRecord WithCards(IReadOnlyList<CardRef> main, IReadOnlyList<CardRef> seen, string? deckColors = null, string? oppColors = null) =>
        Records.Match("m1") with
        {
            MyDeck = new DeckList("Red", main, [Card("Hydroid Krasis")], [], DeckFingerprint.Compute(main), deckColors),
            Games = [new GameRecord(1, GameResult.Win, GameEndReason.Game, true, 0, 8, seen, null)],
            Opponent = new OpponentInfo(oppColors, []),
        };

    [Fact]
    public void A_cards_printings_in_one_zone_become_one_line()
    {
        // MTGO lists a foil apart from its plain copies (its own catalogue id)
        var merged = CardEnricher.MergeByName([
            new CardRef("Dahar Master", 1, null, 101, null),
            new CardRef("Mountain", 8, null, 5, null),
            new CardRef("dahar master", 2, null, 102, null),
        ]);

        Assert.Equal(2, merged.Count);
        Assert.Equal(("Dahar Master", 3, (int?)101), (merged[0].Name, merged[0].Qty, merged[0].MtgoId));
        Assert.Equal(("Mountain", 8), (merged[1].Name, merged[1].Qty));
    }

    [Fact]
    public async Task Names_become_scryfalls_and_get_oracle_ids()
    {
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), Lookup());
        var record = WithCards([Card("Bonecrusher Giant", 4), Card("Mountain", 20)], [Card("Swamp")]);

        var (records, pass) = await enricher.EnrichAsync([record]);

        var deck = records[0].MyDeck!;
        Assert.Equal("Bonecrusher Giant // Stomp", deck.Main[0].Name);
        Assert.Equal("oracle-giant", deck.Main[0].OracleId);
        Assert.Equal("Hydroid Krasis", deck.Side[0].Name);
        // The fingerprint now keys on oracle ids
        Assert.Equal(DeckFingerprint.Compute(deck.Main), deck.Fingerprint);
        Assert.NotEqual(record.MyDeck!.Fingerprint, deck.Fingerprint);
        Assert.Equal(new EnrichPass(4, 0, null), pass);
    }

    [Fact]
    public async Task Cards_get_the_type_line_mana_value_layout_and_identity_the_ledger_groups_by()
    {
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), Lookup());
        var (records, _) = await enricher.EnrichAsync([WithCards([Card("Bonecrusher Giant", 4)], [Card("Bonecrusher Giant")])]);

        var expected = Card("Bonecrusher Giant // Stomp", 4) with
        {
            OracleId = "oracle-giant", TypeLine = "Creature â€” Giant // Instant â€” Adventure", Cmc = 3, Layout = "adventure", ColorIdentity = "R",
        };
        Assert.Equal(expected, records[0].MyDeck!.Main[0]);
        Assert.Equal(expected with { Qty = 1 }, records[0].Games[0].OppCardsSeen[0]);   // cards seen too (masterplan E4)
    }

    [Fact]
    public async Task A_card_cached_before_type_lines_were_kept_is_asked_again_once()
    {
        var db = CompanionDb.InMemory();
        // A row as the cache wrote it before 2026-12-03: no type line, no mana value
        using (var old = db.Command("""
            INSERT INTO card_cache (key, name, oracle_id, colors, color_identity, layout, is_land, fetched_at)
            VALUES ('name:bonecrusher giant', 'Bonecrusher Giant // Stomp', 'oracle-giant', 'R', 'R', 'adventure', 0, $at)
            """, ("$at", CompanionDb.Iso(DateTimeOffset.UtcNow))))
            old.ExecuteNonQuery();
        var lookup = Lookup();
        var enricher = new CardEnricher(new CardCache(db), lookup);
        var record = WithCards([Card("Bonecrusher Giant", 4)], []);

        var (records, _) = await enricher.EnrichAsync([record]);
        await enricher.EnrichAsync([record]);

        Assert.Equal(1, lookup.Asked.Count(k => k == "name:bonecrusher giant"));
        Assert.Equal("Creature â€” Giant // Instant â€” Adventure", records[0].MyDeck!.Main[0].TypeLine);
    }

    [Fact]
    public async Task Colours_a_source_lacked_come_from_the_cards()
    {
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), Lookup());
        var (records, _) = await enricher.EnrichAsync([WithCards(
            [Card("Lightning Bolt", 4), Card("Hydroid Krasis", 2), Card("Swamp", 20)],   // the Swamp's black doesn't count
            [Card("Mountain"), Card("Swamp")])]);                                        // only lands seen: their identity

        Assert.Equal("URG", records[0].MyDeck!.Colors);
        Assert.Equal("BR", records[0].Opponent.ColorsSeen);
    }

    [Fact]
    public async Task Colours_the_source_knew_are_kept()
    {
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), Lookup());
        var (records, _) = await enricher.EnrichAsync([WithCards([Card("Lightning Bolt", 4)], [Card("Lightning Bolt")], "W", "U")]);

        Assert.Equal("W", records[0].MyDeck!.Colors);
        Assert.Equal("U", records[0].Opponent.ColorsSeen);
    }

    [Fact]
    public async Task Cards_are_asked_once_then_come_from_the_cache_misses_included()
    {
        var lookup = Lookup();
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), lookup);
        var record = WithCards([Card("Lightning Bolt", 4), Card("A-Unknown Alchemy Card", 2)], []);

        await enricher.EnrichAsync([record]);
        var asked = lookup.Asked.Count;
        var (records, pass) = await enricher.EnrichAsync([record]);

        Assert.Equal(asked, lookup.Asked.Count);                       // nothing new asked
        Assert.Equal("A-Unknown Alchemy Card", records[0].MyDeck!.Main[1].Name);   // an unknown card keeps its name
        Assert.Null(records[0].MyDeck!.Main[1].OracleId);
        Assert.Equal(1, pass.Unknown);
    }

    [Fact]
    public async Task A_miss_is_asked_again_after_a_week()
    {
        var time = new ManualTime(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var lookup = Lookup();
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory(), time), lookup);
        var record = WithCards([Card("A-Unknown Alchemy Card")], []);

        await enricher.EnrichAsync([record]);
        time.Advance(TimeSpan.FromDays(8));
        await enricher.EnrichAsync([record]);

        Assert.Equal(2, lookup.Asked.Count(k => k == "name:a-unknown alchemy card"));
    }

    [Fact]
    public async Task An_mtgo_id_scryfall_lacks_falls_back_to_the_name()
    {
        var lookup = Lookup();
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), lookup);
        var (records, _) = await enricher.EnrichAsync([WithCards([Card("Lightning Bolt", 4, mtgoId: 4242), Card("Mountain", 20, mtgoId: 999)], [])]);

        Assert.Equal("oracle-bolt", records[0].MyDeck!.Main[0].OracleId);       // by id
        Assert.Equal("oracle-mountain", records[0].MyDeck!.Main[1].OracleId);   // id unknown â†’ by name
        Assert.Contains("mtgo:999", lookup.Asked);
        Assert.Contains("name:mountain", lookup.Asked);
    }

    [Fact]
    public async Task A_foil_mtgo_id_scryfall_lacks_is_named_by_its_regular_printing()
    {
        // MTGO's foil copy has the regular one's id + 1 (TRK pools, 2026-12-10: Scryfall knows only the regular id)
        var lookup = Lookup();
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), lookup);
        var record = WithCards([Card(null, 1, mtgoId: 4243)], []);

        var (records, pass) = await enricher.EnrichAsync([record]);

        Assert.Equal("Lightning Bolt", records[0].MyDeck!.Main[0].Name);
        Assert.Equal("oracle-bolt", records[0].MyDeck!.Main[0].OracleId);
        Assert.Equal(4243, records[0].MyDeck!.Main[0].MtgoId);   // the id read stays
        Assert.Equal(["mtgo:4243", "mtgo:4242"], lookup.Asked.Where(k => k.StartsWith("mtgo:")));
        Assert.Equal(0, pass.Unknown);
    }

    [Fact]
    public async Task A_card_with_no_name_nobody_knows_is_left_out_of_the_list()
    {
        // The add-on's deck reads carry ids only: one Scryfall can't name would otherwise go up as name null
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), Lookup());
        var record = WithCards([Card("Lightning Bolt", 4)], []);
        record = record with { MyDeck = record.MyDeck! with { Side = [Card(null, 1, mtgoId: 777), Card(null, 1, mtgoId: 4242)] } };

        var (records, _) = await enricher.EnrichAsync([record]);

        Assert.Equal(["Lightning Bolt"], records[0].MyDeck!.Side.Select(c => c.Name));
    }

    /// <summary>MTGO's catalogue as a fixed list, counting what it was asked.</summary>
    private sealed class FakeCatalog(params (int Id, string Name)[] names) : IMtgoCatalog
    {
        public List<int> Asked { get; } = [];

        public IReadOnlyDictionary<int, string> NamesOf(IReadOnlyCollection<int> ids)
        {
            Asked.AddRange(ids);
            return names.Where(n => ids.Contains(n.Id)).ToDictionary(n => n.Id, n => n.Name);
        }
    }

    [Fact]
    public async Task An_mtgo_id_scryfall_lacks_is_named_by_mtgos_catalogue_then_asked_by_name()
    {
        // Seen 2026-12-12: the phantom Vintage Cube's retro promos (MTGO set PRM_RTO) have ids Scryfall doesn't list
        var catalog = new FakeCatalog((144340, "Lightning Bolt"), (555, "Card Scryfall Lacks Too"));
        var lookup = Lookup();
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), lookup, catalog);
        var record = WithCards([Card(null, 1, mtgoId: 144340), Card(null, 1, mtgoId: 4242), Card(null, 1, mtgoId: 555), Card(null, 1, mtgoId: 666)], []);

        var (records, pass) = await enricher.EnrichAsync([record]);

        var main = records[0].MyDeck!.Main;
        // Both Bolts (two printings) are one line of 2 since 2026-12-20 (MergeByName)
        Assert.Equal(["Lightning Bolt", "Card Scryfall Lacks Too"], main.Select(c => c.Name));
        Assert.Equal(2, main[0].Qty);
        Assert.Equal("oracle-bolt", main[0].OracleId);
        Assert.Equal(144340, main[0].MtgoId);   // the id read stays
        Assert.Null(main[1].OracleId);            // named, not known: kept with MTGO's name
        Assert.Equal([555, 666, 144340], catalog.Asked.Order());   // only the ids Scryfall missed
        Assert.Equal([666], pass.Unnamed);        // nobody knows it: left out, and said so
    }

    [Fact]
    public async Task Mtgos_catalogue_names_cards_while_scryfall_is_down()
    {
        var lookup = Lookup();
        lookup.Down = true;
        var enricher = new CardEnricher(new CardCache(CompanionDb.InMemory()), lookup, new FakeCatalog((144340, "Mishra's Workshop")));

        var (records, _) = await enricher.EnrichAsync([WithCards([Card(null, 1, mtgoId: 144340)], [])]);

        Assert.Equal("Mishra's Workshop", records[0].MyDeck!.Main[0].Name);
    }

    [Fact]
    public async Task Without_scryfall_records_go_through_as_they_were()
    {
        var lookup = Lookup();
        lookup.Down = true;
        var cache = new CardCache(CompanionDb.InMemory());
        var enricher = new CardEnricher(cache, lookup);
        var record = WithCards([Card("Lightning Bolt", 4)], []);

        var (records, pass) = await enricher.EnrichAsync([record]);

        Assert.Equal(record.MyDeck!.Main, records[0].MyDeck!.Main);
        Assert.Equal("offline", pass.LookupError);
        Assert.False(cache.Get("name:lightning bolt").Known);   // not remembered as a miss
    }

    [Fact]
    public async Task Scryfall_answers_are_read_and_paired_with_their_keys()
    {
        var server = new FakeServer().On("/cards/collection", body =>
        {
            var ids = JsonNode.Parse(body)!["identifiers"]!.AsArray();
            Assert.Equal("Bonecrusher Giant", ids[0]!["name"]!.GetValue<string>());   // the front face is asked
            Assert.Equal(1234, ids[1]!["mtgo_id"]!.GetValue<int>());
            // Unknown cards are dropped from data and the order isn't the request's
            return FakeServer.Json(HttpStatusCode.OK, """
                {"data":[
                  {"name":"Fable of the Mirror-Breaker // Reflection of Kiki-Jiki","mtgo_id":1234,"layout":"transform","cmc":2.0,
                   "oracle_id":"oracle-fable","color_identity":["R"],
                   "card_faces":[{"type_line":"Enchantment â€” Saga","colors":["R"]},{"type_line":"Enchantment Creature â€” Goblin Shaman","colors":["R"]}]},
                  {"name":"Bonecrusher Giant // Stomp","layout":"adventure","oracle_id":"oracle-giant","colors":["R"],"color_identity":["R"],"cmc":3,
                   "type_line":"Creature â€” Giant // Instant â€” Adventure"},
                  {"name":"Emeria's Call // Emeria, Shattered Skyclave","layout":"modal_dfc","oracle_id":"oracle-emeria","color_identity":["W"],
                   "card_faces":[{"type_line":"Sorcery","colors":["W"]},{"type_line":"Land","colors":[]}]}
                ],"not_found":[{"name":"Nope"}]}
                """);
        });
        using var http = new HttpClient(server);
        var client = new ScryfallClient(http, "https://api.example", TimeSpan.Zero);

        var found = await client.LookupAsync([
            new CardKey("Bonecrusher Giant // Stomp", null), new CardKey(null, 1234),
            new CardKey("Emeria's Call", null), new CardKey("Nope", null)]);

        Assert.Equal(new ResolvedCard("Bonecrusher Giant // Stomp", "oracle-giant", "R", "R", "adventure", false,
            "Creature â€” Giant // Instant â€” Adventure", 3), found["name:bonecrusher giant"]);
        // No top-level type line: the faces' joined
        Assert.Equal(new ResolvedCard("Fable of the Mirror-Breaker // Reflection of Kiki-Jiki", "oracle-fable", "R", "R", "transform", false,
            "Enchantment â€” Saga // Enchantment Creature â€” Goblin Shaman", 2), found["mtgo:1234"]);
        Assert.False(found["name:emeria's call"].IsLand);   // a spell front with a land back isn't a land
        Assert.False(found.ContainsKey("name:nope"));
    }

    [Fact]
    public async Task Scryfall_failing_is_reported_as_unavailable()
    {
        var server = new FakeServer().On("/cards/collection", _ => FakeServer.Json(HttpStatusCode.InternalServerError, "{}"));
        using var http = new HttpClient(server);
        var client = new ScryfallClient(http, "https://api.example", TimeSpan.Zero);

        await Assert.ThrowsAsync<CardLookupUnavailableException>(() => client.LookupAsync([new CardKey("Lightning Bolt", null)]));
    }
}
