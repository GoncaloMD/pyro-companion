using Companion.Contracts;
using Xunit.Abstractions;

namespace Companion.Sources.Arena.Tests;

/// <summary>Replays this machine's Arena recordings (the companion's game archive): each game's board must chain.
/// <c>PYRO_DUMP_DIR</c> set: each replayed record is written there too.</summary>
public class RealRecordingsProbe(ITestOutputHelper output)
{
    [Fact]
    public void Local_recordings_replay_and_chain()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PyroLedger", "Companion", "games", "arena");
        if (!Directory.Exists(root)) return;
        var dir = ArenaPaths.DefaultLogDirectory();
        var install = new[] { "Player-prev.log", "Player.log" }.Select(f => Path.Combine(dir, f)).Where(File.Exists)
            .Select(f => ArenaPaths.FindInstallDirectory(f)).FirstOrDefault(d => d is not null);
        using var cards = install is null ? null : ArenaCardDatabase.OpenFromInstall(install);
        var dump = Environment.GetEnvironmentVariable("PYRO_DUMP_DIR");
        foreach (var file in Directory.EnumerateFiles(root, "*.br", SearchOption.AllDirectories))
        {
            if (ArenaRecording.Replay(GameStreamFile.Read(File.ReadAllBytes(file)), cards, "test") is not { } record) continue;
            foreach (var g in record.Games.Where(g => g.Log is { Turns.Count: > 0 }))
            {
                output.WriteLine($"{Path.GetFileName(file)} game {g.Number}: {g.Log!.Turns!.Count} turns, {g.Log.Events.Count} events");
                Assert.Null(BoardRecorder.Check(g.Log));
            }
            if (dump is not null) File.WriteAllText(Path.Combine(dump, Path.GetFileName(file) + ".json"), ContractJson.SerializeOne(record));
        }
    }
}
