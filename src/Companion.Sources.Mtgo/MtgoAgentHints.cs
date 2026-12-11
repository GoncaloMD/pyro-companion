using System.Collections.Concurrent;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>
/// What the MTGO agent has told the App (architecture §7.1), shared with <see cref="MtgoFileSource"/>: the files still
/// close every match, the agent only sharpens it (exact pairing, the real league id, the deck MTGO registered).
/// Written by the agent's reader thread, read by the source's polls.
/// </summary>
public sealed class MtgoAgentHints
{
    private readonly ConcurrentDictionary<int, AgentMatch> _matches = new();
    private readonly ConcurrentDictionary<string, List<AgentHand>> _hands = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A match keeps at most this many hand reads (a read is sent only when the hand changes).</summary>
    public const int MaxHandsPerMatch = 1000;
    private readonly ConcurrentDictionary<string, List<AgentBoard>> _boards = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A match keeps at most this many board messages (one per action: a long Bo3 sends a couple of thousand).</summary>
    public const int MaxBoardsPerMatch = 6000;
    private readonly ConcurrentDictionary<int, List<AgentGameDeck>> _gameDecks = new();
    private volatile string? _screenName;

    /// <summary>The signed-in MTGO user, from the agent's hello (local only).</summary>
    public string? ScreenName { get => _screenName; set => _screenName = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }

    /// <summary>The agent is reading MTGO right now (its link's state): what it knows of a match will come.</summary>
    public bool Watching { get => _watching; set => _watching = value; }
    private volatile bool _watching;

    public void Put(AgentMatch match) => _matches.AddOrUpdate(match.MatchId, match, (_, old) => Merge(old, match));

    public IReadOnlyCollection<AgentMatch> All() => [.. _matches.Values];

    /// <summary>My deck for one game (sideboarding), kept by match id; a later read of the same game replaces it.</summary>
    public void PutGameDeck(AgentGameDeck read)
    {
        var list = _gameDecks.GetOrAdd(read.MatchId, _ => []);
        lock (list)
        {
            list.RemoveAll(r => r.GameId == read.GameId);
            if (list.Count < 20) list.Add(read);
        }
    }

    /// <summary>The game-deck reads so far, by match id; taken (and forgotten here) by the file source, which keeps them.</summary>
    public IReadOnlyDictionary<int, List<AgentGameDeck>> TakeGameDecks()
    {
        var taken = new Dictionary<int, List<AgentGameDeck>>();
        foreach (var key in _gameDecks.Keys)
            if (_gameDecks.TryRemove(key, out var list))
                lock (list) taken[key] = [.. list];
        return taken;
    }

    /// <summary>A read of my hand (E6), kept by the match's token (the game log's GUID), else its id.</summary>
    public void PutHand(AgentHand hand)
    {
        var list = _hands.GetOrAdd(HandKey(hand), _ => []);
        lock (list) if (list.Count < MaxHandsPerMatch) list.Add(hand);
    }

    /// <summary>The hand reads so far, by match key; taken (and forgotten here) by the file source, which keeps them.</summary>
    public IReadOnlyDictionary<string, List<AgentHand>> TakeHands()
    {
        var taken = new Dictionary<string, List<AgentHand>>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _hands.Keys)
            if (_hands.TryRemove(key, out var list))
                lock (list) taken[key] = [.. list];
        return taken;
    }

    public static string HandKey(AgentHand hand) => hand.Token ?? hand.MatchId.ToString();

    /// <summary>A board message (game log v2), kept like the hand reads: by the match's token, else its id.</summary>
    public void PutBoard(AgentBoard board)
    {
        var list = _boards.GetOrAdd(BoardKey(board), _ => []);
        lock (list) if (list.Count < MaxBoardsPerMatch) list.Add(board);
    }

    /// <summary>The board messages so far, by match key; taken (and forgotten here) by the file source, which keeps them.</summary>
    public IReadOnlyDictionary<string, List<AgentBoard>> TakeBoards()
    {
        var taken = new Dictionary<string, List<AgentBoard>>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _boards.Keys)
            if (_boards.TryRemove(key, out var list))
                lock (list) taken[key] = [.. list];
        return taken;
    }

    public static string BoardKey(AgentBoard board) => board.Token ?? board.MatchId.ToString();

    /// <summary>A later snapshot keeps what an earlier one knew and it lost (the deck is read once, the round can blank).</summary>
    private static AgentMatch Merge(AgentMatch old, AgentMatch next) => next with
    {
        Token = next.Token ?? old.Token,
        EventId = next.EventId ?? old.EventId,
        EventName = next.EventName ?? old.EventName,
        FormatCode = next.FormatCode ?? old.FormatCode,
        Round = next.Round ?? old.Round,
        Deck = next.Deck ?? old.Deck,
        Ended = next.Ended || old.Ended,
    };

    /// <summary>The agent's deck as a deck file would give it.</summary>
    public static MtgoDeck? ToDeck(AgentMatch match)
    {
        if (match.Deck is not { Main.Count: > 0 } d) return null;
        static Dictionary<int, int> Count(IEnumerable<AgentCard> cards) =>
            cards.Where(c => c.Qty > 0).GroupBy(c => c.CatId).ToDictionary(g => g.Key, g => g.Sum(c => c.Qty));
        return new MtgoDeck(d.Name, null, match.FormatCode, DateTimeOffset.MinValue, Count(d.Main), Count(d.Side));
    }
}
