using System.Globalization;
using System.Xml.Linq;

namespace Companion.Sources.Mtgo;

/// <summary>A saved MTGO deck (<c>grouping &lt;guid&gt;.xml</c>, architecture §7.4). Card ids are MTGO's (= Scryfall <c>mtgo_id</c>).</summary>
public sealed record MtgoDeck(
    string? Name, string? NetDeckId, string? FormatCode, DateTimeOffset SavedAt,
    IReadOnlyDictionary<int, int> Main, IReadOnlyDictionary<int, int> Side)
{
    /// <summary>Limited decks are saved as <c>CFREEFORM</c> or with no code (§7.4); constructed ones carry the match's code.</summary>
    public bool IsLimited => string.IsNullOrEmpty(FormatCode) || FormatCode == "CFREEFORM";
}

public static class MtgoDeckFile
{
    /// <summary>A deck file, or null when it isn't a deck (binders, wishlists) or can't be read.</summary>
    public static MtgoDeck? Read(string xml)
    {
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }
        if ((string?)root.Attribute("GroupingType") != "Deck") return null;

        var main = new Dictionary<int, int>();
        var side = new Dictionary<int, int>();
        foreach (var item in root.Elements("Item"))
        {
            if (!int.TryParse((string?)item.Attribute("CatId"), out var id) || !int.TryParse((string?)item.Attribute("Quantity"), out var qty) || qty <= 0) continue;
            var target = string.Equals((string?)item.Attribute("IsSideboard"), "true", StringComparison.OrdinalIgnoreCase) ? side : main;
            target[id] = target.GetValueOrDefault(id) + qty;
        }
        if (main.Count == 0) return null;

        var saved = DateTimeOffset.TryParse((string?)root.Attribute("Timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : DateTimeOffset.MinValue;
        return new MtgoDeck((string?)root.Attribute("Name"), (string?)root.Attribute("NetDeckId"), (string?)root.Attribute("FormatCode"), saved, main, side);
    }

    /// <summary>
    /// The deck I played (§7.4): of the decks that fit the match's format (the same code for constructed; a limited deck
    /// saved in the day before for limited), the one holding the most of the cards I was seen playing. Log card ids are
    /// 2 × MTGO's (§9). Null when no deck holds at least <paramref name="minShared"/> of them.
    /// </summary>
    public static MtgoDeck? Pick(IEnumerable<MtgoDeck> decks, string? formatCode, DateTimeOffset matchStart, IReadOnlySet<int> myLogCardIds, int minShared = 3)
    {
        var seen = myLogCardIds.Select(id => id / 2).ToHashSet();
        if (seen.Count == 0) return null;
        var limited = formatCode is not null && !formatCode.StartsWith('C');
        MtgoDeck? best = null;
        var bestScore = 0;
        foreach (var d in decks)
        {
            if (limited ? !(d.IsLimited && d.SavedAt <= matchStart.AddMinutes(5) && d.SavedAt >= matchStart.AddDays(-1))
                        : d.FormatCode != formatCode && formatCode is not null) continue;
            var score = seen.Count(id => d.Main.ContainsKey(id) || d.Side.ContainsKey(id));
            if (score > bestScore || (score == bestScore && best is not null && d.SavedAt > best.SavedAt)) (best, bestScore) = (d, score);
        }
        return bestScore >= Math.Min(minShared, seen.Count) ? best : null;
    }

    /// <summary>
    /// A guess for a match that has only started (no card of mine seen yet, no add-on): the deck of its format saved
    /// last before its first game (limited: in the day before the match). MTGO saves the deck I join with as I join
    /// (recorded 2026-12-04), which in an open-play room is long after the room opened (the history's start): so the
    /// bound is the first game, <paramref name="firstGame"/>, not the start. Only for its live record: the finished
    /// one picks by cards.
    /// </summary>
    public static MtgoDeck? Latest(IEnumerable<MtgoDeck> decks, string? formatCode, DateTimeOffset matchStart, DateTimeOffset firstGame)
    {
        if (formatCode is null) return null;
        var limited = !formatCode.StartsWith('C');
        var until = (firstGame > matchStart ? firstGame : matchStart).AddMinutes(1);
        return decks.Where(d => d.SavedAt <= until
                                && (limited ? d.IsLimited && d.SavedAt >= matchStart.AddDays(-1) : d.FormatCode == formatCode))
                    .MaxBy(d => d.SavedAt);
    }
}
