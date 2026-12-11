namespace Companion.Sources.Mtgo;

/// <summary>A match in MTGO's history: inside a tournament, or standalone (leagues, casual play).</summary>
/// <param name="Id">MTGO's match id (the number all three MTGO sources share, architecture §7).</param>
/// <param name="StartTime">Local time, as MTGO writes it.</param>
/// <param name="GameCount">How many games the match had (its game ids).</param>
public sealed record HistoryMatch(
    int Id, int Round, DateTime StartTime, int GameWins, int GameLosses, int GameCount,
    HistoryEventInfo Event);

/// <param name="TournamentId">Set for a scheduled tournament (Prelim, Challenge…); null for leagues and casual matches.</param>
/// <param name="Description">The event's name. For casual matches it's text the room's creator typed: never uploaded.</param>
/// <param name="GameStructureCode">e.g. <c>CSTANDARD</c>, <c>S6TRK</c>, <c>DSOSSOSSOS</c>: the server's format rules read it.</param>
/// <param name="GameStructureName">e.g. <c>Standard</c>, <c>TRKx6</c>.</param>
public sealed record HistoryEventInfo(
    int? TournamentId, string? Description, string? GameStructureCode, string? GameStructureName,
    int? OrganizationLevel, int? TournamentStructure, DateTime TournamentStart, int? MatchWins, int? MatchLosses);

/// <summary>
/// MTGO's match history file (<c>mtgo_game_history</c>, architecture §7.3): .NET BinaryFormatter output of
/// <c>List&lt;HistoricalItem&gt;</c>, read with <see cref="NrbfReader"/>. Tournaments are flattened into their matches.
/// </summary>
public static class MtgoHistory
{
    public static IReadOnlyList<HistoryMatch> Read(byte[] bytes)
    {
        if (NrbfReader.Read(bytes) is not NrbfObject list) throw new InvalidDataException("the history isn't a list");
        var matches = new List<HistoryMatch>();
        foreach (var item in list.Items().OfType<NrbfObject>())
        {
            if (item.ClassName.EndsWith(".HistoricalTournament", StringComparison.Ordinal))
            {
                var info = Info(item, tournament: true);
                foreach (var m in item.List("Matches").OfType<NrbfObject>()) matches.Add(Match(m, info));
            }
            else if (item.ClassName.EndsWith(".HistoricalMatch", StringComparison.Ordinal))
            {
                matches.Add(Match(item, Info(item, tournament: false)));
            }
        }
        return matches;
    }

    private static HistoryEventInfo Info(NrbfObject o, bool tournament)
    {
        var structure = o["GameStructure"] as NrbfObject;
        return new HistoryEventInfo(
            tournament ? o.Int("Id") : null,
            o.Str("Description"),
            structure?.Str("GameStructureCd"),
            structure?.Str("Description"),
            o.Int("OrganizationLevel"),
            o.Int("TournamentStructureCode"),
            o["StartTime"] is DateTime t ? t : default,
            tournament ? o.Int("MatchWins") : null,
            tournament ? o.Int("MatchLosses") : null);
    }

    private static HistoryMatch Match(NrbfObject m, HistoryEventInfo info) => new(
        m.Int("Id") ?? 0,
        m.Int("Round") ?? 0,
        m["StartTime"] is DateTime t ? t : default,
        m.Int("GameWins") ?? 0,
        m.Int("GameLosses") ?? 0,
        m.List("GameIds").Count,
        // a match inside a tournament carries its own copy of the event fields: keep the tournament's id and name
        info.TournamentId is null ? Info(m, tournament: false) : info);
}
