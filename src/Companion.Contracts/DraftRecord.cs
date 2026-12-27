namespace Companion.Contracts;

/// <summary>
/// A draft, pick by pick (masterplan E7, ledger docs/draft-records-plan.md §2): every pack the player saw, whole, and
/// what they took from it, in order. Derived from the draft's recording (<see cref="GameStream"/> of a draft format),
/// never sent on its own. Arena keys cards by its card ids, MTGO by card name.
/// </summary>
public sealed record DraftRecord
{
    public const int Version = 1;
    /// <summary><c>arena</c> | <c>mtgo</c>.</summary>
    public required string Source { get; init; }
    /// <summary>The draft's own id (MTGO: the id in the draft log's file name).</summary>
    public required string DraftId { get; init; }
    /// <summary>MTGO's <c>Event #</c> (may be shared by drafts of the same kind).</summary>
    public string? EventNumber { get; init; }
    /// <summary>Each pack's set code, in pack order (MTGO: from the file name; a cube has its own code).</summary>
    public IReadOnlyList<string> SetCodes { get; init; } = [];
    public required DateTimeOffset StartedAt { get; init; }
    /// <summary>My seat at the table (1-based) and the table's size, when known.</summary>
    public int? Seat { get; init; }
    public int? Seats { get; init; }
    public required IReadOnlyList<DraftPick> Picks { get; init; }
    /// <summary>Every pack's picks are there (as many as its first pick had cards).</summary>
    public required bool Complete { get; init; }
    /// <summary>The cards I took, in pick order (one entry per copy).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<string> Pool => Picks.SelectMany(p => p.Picked);
}

/// <param name="Pack">1-based.</param>
/// <param name="Pick">1-based, within the pack.</param>
/// <param name="PackName">The pack's set or cube as the client names it.</param>
/// <param name="Options">The pack as shown, every card (the picked one included), in the client's order.</param>
/// <param name="Picked">What I took (a list: some drafts take two a pick).</param>
public sealed record DraftPick(int Pack, int Pick, string? PackName, IReadOnlyList<string> Options, IReadOnlyList<string> Picked);
