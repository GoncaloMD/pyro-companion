namespace Companion.Contracts;

/// <summary>What a source is doing, for the tray's per-source status line (architecture §5).</summary>
public enum SourceState
{
    /// <summary>Nothing to read yet (the game isn't installed or hasn't started).</summary>
    Waiting,
    /// <summary>Reading the game as it's played.</summary>
    Watching,
    /// <summary>The game runs but doesn't log what the companion needs (Arena: Detailed Logs is off). Blocking: tell the user how to fix it.</summary>
    NeedsSetting,
    /// <summary>The last read failed; retried on the next poll.</summary>
    Error,
}

public sealed record SourceStatus(SourceState State, string? Detail = null);

/// <param name="Records">Matches finished since the last poll (cards may carry client ids only: the enricher follows).</param>
/// <param name="Cursor">Where to resume after a restart. Saved in the same transaction as <paramref name="Records"/>, never before them.</param>
/// <param name="Streams">Recordings of the matches that ended (masterplan E8): kept in the local archive before the cursor moves on.</param>
public sealed record SourceBatch(IReadOnlyList<ClientMatchRecord> Records, string? Cursor, SourceStatus Status, IReadOnlyList<GameStream>? Streams = null);

/// <summary>
/// A match source (Arena's log, MTGO's files, the MTGO agent), polled by the companion's pipeline. Stateful: it keeps
/// half-seen matches in memory between polls; <see cref="Restore"/> once, with the last saved cursor, before the first poll.
/// </summary>
public interface IMatchSource : IDisposable
{
    /// <summary>"arena-log", "mtgo-gamelog", "mtgo-sdk": also the key its cursor is saved under.</summary>
    string Id { get; }

    void Restore(string? cursor);

    SourceBatch Poll();
}
