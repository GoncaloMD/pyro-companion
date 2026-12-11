using Companion.Core.Storage;

namespace Companion.Core.Cards;

/// <summary>
/// Cards already looked up (architecture §8.1 <c>card_cache</c>), so Scryfall is asked about each card once. A card
/// Scryfall didn't know is remembered too (name NULL) and asked again after <see cref="MissRetry"/>; a known one is
/// refreshed after <see cref="HitRefresh"/> (oracle data rarely changes), or at once when it was cached before the type
/// line was kept (2026-12-03).
/// </summary>
public sealed class CardCache(CompanionDb db, TimeProvider? time = null)
{
    public static readonly TimeSpan HitRefresh = TimeSpan.FromDays(90);
    public static readonly TimeSpan MissRetry = TimeSpan.FromDays(7);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The cached answer for a key: (true, card) for a hit, (true, null) for a remembered miss, (false, _) when it must be asked.</summary>
    public (bool Known, ResolvedCard? Card) Get(string key)
    {
        using var cmd = db.Command(
            "SELECT name, oracle_id, colors, color_identity, layout, is_land, fetched_at, type_line, cmc FROM card_cache WHERE key = $k", ("$k", key));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (false, null);
        var fetched = DateTimeOffset.Parse(r.GetString(6), System.Globalization.CultureInfo.InvariantCulture);
        var age = _time.GetUtcNow() - fetched;
        if (r.IsDBNull(0)) return age < MissRetry ? (true, null) : (false, null);
        if (age >= HitRefresh || r.IsDBNull(7)) return (false, null);
        return (true, new ResolvedCard(
            r.GetString(0),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.IsDBNull(2) ? "" : r.GetString(2),
            r.IsDBNull(3) ? "" : r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            !r.IsDBNull(5) && r.GetInt64(5) != 0,
            r.GetString(7) is { Length: > 0 } type ? type : null,
            r.IsDBNull(8) ? null : r.GetDouble(8)));
    }

    /// <summary>Remember an answer (null: Scryfall doesn't know the card).</summary>
    public void Put(string key, ResolvedCard? card)
    {
        using var cmd = db.Command("""
            INSERT INTO card_cache (key, name, oracle_id, colors, color_identity, layout, is_land, type_line, cmc, fetched_at)
            VALUES ($k, $name, $oracle, $colors, $ci, $layout, $land, $type, $cmc, $at)
            ON CONFLICT (key) DO UPDATE SET name = excluded.name, oracle_id = excluded.oracle_id, colors = excluded.colors,
              color_identity = excluded.color_identity, layout = excluded.layout, is_land = excluded.is_land,
              type_line = excluded.type_line, cmc = excluded.cmc, fetched_at = excluded.fetched_at
            """,
            ("$k", key), ("$name", card?.Name), ("$oracle", card?.OracleId), ("$colors", card?.Colors),
            ("$ci", card?.ColorIdentity), ("$layout", card?.Layout), ("$land", card is null ? null : card.IsLand ? 1 : 0),
            ("$type", card is null ? null : card.TypeLine ?? ""), ("$cmc", card?.Cmc),
            ("$at", CompanionDb.Iso(_time.GetUtcNow())));
        cmd.ExecuteNonQuery();
    }
}
