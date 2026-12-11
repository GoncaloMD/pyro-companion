using Xunit.Abstractions;
using Companion.Contracts;

namespace Companion.Sources.Mtgo.Tests;

/// <summary>Reads this machine's MTGO history when there is one (aggregates only; skipped elsewhere).</summary>
public class RealFilesProbe(ITestOutputHelper output)
{
    [Fact]
    public void Local_history_reads()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Apps", "2.0", "Data");
        if (!Directory.Exists(root)) return;
        var newest = Directory.EnumerateFiles(root, "mtgo_game_history", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (newest is null) return;
        var matches = MtgoHistory.Read(File.ReadAllBytes(newest));
        output.WriteLine($"matches {matches.Count}, tournaments {matches.Select(m => m.Event.TournamentId).Distinct().Count(i => i is not null)}, " +
                         $"range {matches.Min(m => m.StartTime):yyyy-MM-dd} → {matches.Max(m => m.StartTime):yyyy-MM-dd}, " +
                         $"codes {string.Join(" ", matches.GroupBy(m => m.Event.GameStructureCode).Select(g => $"{g.Key}={g.Count()}"))}");
        Assert.NotEmpty(matches);
        Assert.All(matches, m => Assert.True(m.Id > 0));
    }
}

/// <summary>Parses this machine's game logs, pairs them with the history and picks decks: aggregates only.</summary>
public class RealLogsProbe(ITestOutputHelper output)
{
    [Fact]
    public void Local_logs_parse_and_pair()
    {
        var root = MtgoPaths.DefaultRoot();
        var folders = MtgoPaths.DataFolders(root);
        if (folders.Count == 0) return;
        var files = folders.SelectMany(f => new DirectoryInfo(f).EnumerateFiles("Match_GameLog_*.dat"))
            .GroupBy(f => f.Name).Select(g => g.MaxBy(f => f.LastWriteTimeUtc)!).ToList();
        var logs = files.Select(f => MtgoGameLog.Read(File.ReadAllBytes(f.FullName))).ToList();
        var me = MtgoGameLog.GuessMe(logs.Take(200));
        Assert.NotNull(me);
        var parsed = logs.Select(l => MtgoGameLog.Parse(l, me!)).OfType<LogMatch>().ToList();
        var history = folders.SelectMany(f => Directory.EnumerateFiles(f, MtgoPaths.HistoryFile))
            .SelectMany(p => MtgoHistory.Read(File.ReadAllBytes(p))).GroupBy(m => m.Id).Select(g => g.First()).ToList();
        var pairs = MtgoMatchBuilder.Pair(history, parsed);
        var decks = folders.SelectMany(f => Directory.EnumerateFiles(f, "grouping *.xml")).Select(p => MtgoDeckFile.Read(File.ReadAllText(p))).OfType<MtgoDeck>().ToList();
        int agree = 0, disagree = 0, withDeck = 0;
        foreach (var (id, log) in pairs)
        {
            var h = history.First(x => x.Id == id);
            var w = log.Games.Count(g => g.Result == GameResult.Win); var l = log.Games.Count(g => g.Result == GameResult.Loss);
            if (w == h.GameWins && l == h.GameLosses) agree++; else { disagree++; output.WriteLine($"  log {w}-{l} unk {log.Games.Count(g => g.Result == GameResult.Unknown)} draw {log.Games.Count(g => g.Result == GameResult.Draw)} line {log.MatchLine} hist {h.GameWins}-{h.GameLosses}/{h.GameCount} ends {string.Join(',', log.Games.Select(g => g.EndReason))}"); }
            if (MtgoDeckFile.Pick(decks, h.Event.GameStructureCode, MtgoMatchBuilder.ToUtc(h.StartTime, TimeZoneInfo.Local), log.MyCardIds) is not null) withDeck++;
        }
        var places = MtgoMatchBuilder.Places(history);
        output.WriteLine($"logs {logs.Count} (legacy {logs.Count(l => l.Legacy)}), parsed {parsed.Count}, games {string.Join(" ", parsed.GroupBy(p => p.Games.Count).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}"))}");
        output.WriteLine($"unknown game results {parsed.Sum(p => p.Games.Count(g => g.Result == GameResult.Unknown))}, match lines {parsed.Count(p => p.MatchLine is not null)}, onplay known {parsed.Sum(p => p.Games.Count(g => g.OnPlay is not null))}/{parsed.Sum(p => p.Games.Count)}");
        output.WriteLine($"history {history.Count}, paired {pairs.Count}, results agree {agree}, disagree {disagree}, deck found {withDeck}, decks {decks.Count}");
        output.WriteLine($"places {string.Join(" ", places.Values.GroupBy(p => p.Kind).Select(g => $"{g.Key}={g.Count()}"))}, leagues {places.Values.Where(p => p.Kind == EventKind.League).Select(p => p.ExternalId).Distinct().Count()}");
        output.WriteLine($"opp-left {parsed.Count(p => p.OpponentLeft)}, i-lost-connection {parsed.Count(p => p.ILostConnection)}");
    }
}

/// <summary>Replays this machine's MTGO recordings (the companion's game archive): each game's board must chain.</summary>
public class RealRecordingsProbe(ITestOutputHelper output)
{
    [Fact]
    public void Local_recordings_replay_and_chain()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PyroLedger", "Companion", "games", "mtgo");
        if (!Directory.Exists(root)) return;
        var dump = Environment.GetEnvironmentVariable("PYRO_DUMP_DIR");
        foreach (var file in Directory.EnumerateFiles(root, "*.br", SearchOption.AllDirectories))
        {
            var stream = GameStreamFile.Read(File.ReadAllBytes(file));
            if (stream.Header.FormatVersion < 2) continue;
            var record = MtgoRecording.Replay(stream, "test");
            foreach (var g in record.Games.Where(g => g.Log is { Turns.Count: > 0 }))
            {
                var log = g.Log!;
                output.WriteLine($"{Path.GetFileName(file)} game {g.Number}: {log.Turns!.Count} turns, {log.Events.Count} events, " +
                                 $"{System.Text.Json.JsonSerializer.Serialize(log).Length / 1024.0:F1} KB");
                Assert.Null(BoardRecorder.Check(log));
            }
            if (dump is not null) File.WriteAllText(Path.Combine(dump, Path.GetFileName(file) + ".json"), ContractJson.SerializeOne(record));
        }
    }
}
