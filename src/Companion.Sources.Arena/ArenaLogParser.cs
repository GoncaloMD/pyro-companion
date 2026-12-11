using Companion.Contracts;

namespace Companion.Sources.Arena;

/// <summary>One-shot parse of whole log files (the CLI and tests). The live tailer (§6.2) feeds the same assembler.</summary>
public static class ArenaLogParser
{
    /// <param name="Streams">The matches' recordings, when asked for (masterplan E8): finished ones, and with includeOpen the open ones too.</param>
    public sealed record Result(IReadOnlyList<ClientMatchRecord> Matches, ArenaLogReader.Stats Stats, IReadOnlyDictionary<string, int> IgnoredKinds,
        IReadOnlyList<GameStream>? Streams = null);

    /// <param name="logPaths">Oldest first, e.g. Player-prev.log then Player.log.</param>
    public static Result ParseFiles(IEnumerable<string> logPaths, ArenaCardDatabase? cards, string clientVersion, bool includeOpen = false, bool record = false)
    {
        var assembler = new ArenaMatchAssembler(cards, clientVersion) { Record = record };
        var stats = new ArenaLogReader.Stats();
        foreach (var path in logPaths.Where(File.Exists))
        {
            using var reader = ArenaPaths.OpenShared(path);
            Feed(assembler, reader, stats);
        }
        return Done(assembler, stats, includeOpen, record);
    }

    public static Result ParseText(TextReader reader, ArenaCardDatabase? cards, string clientVersion, bool includeOpen = false, bool record = false)
    {
        var assembler = new ArenaMatchAssembler(cards, clientVersion) { Record = record };
        var stats = new ArenaLogReader.Stats();
        Feed(assembler, reader, stats);
        return Done(assembler, stats, includeOpen, record);
    }

    private static Result Done(ArenaMatchAssembler assembler, ArenaLogReader.Stats stats, bool includeOpen, bool record) =>
        new(assembler.Results(includeOpen), stats, assembler.IgnoredKinds,
            record ? [.. assembler.TakeStreams(), .. includeOpen ? assembler.OpenStreams() : []] : null);

    private static void Feed(ArenaMatchAssembler assembler, TextReader reader, ArenaLogReader.Stats stats)
    {
        foreach (var entry in ArenaLogReader.Read(reader, stats))
            using (entry) assembler.Accept(entry);
    }
}
