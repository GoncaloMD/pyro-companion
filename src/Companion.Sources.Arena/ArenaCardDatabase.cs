using Microsoft.Data.Sqlite;

namespace Companion.Sources.Arena;

/// <summary>One Arena card, from <c>Raw_CardDatabase_*.mtga</c> (architecture §12.1).</summary>
public sealed record ArenaCard(int GrpId, string Name, bool IsToken, bool IsLand, string Colors);

/// <summary>
/// Read-only access to Arena's own card database (SQLite, shipped with the game). Names come from
/// <c>Localizations_enUS</c>: the plain <c>Formatted = 0</c> row when it exists, else <c>Formatted = 1</c> (which then has no markup).
/// Split cards spelled <c>A /// B</c> are normalized to the ledger's <c>A // B</c>.
/// </summary>
public sealed class ArenaCardDatabase : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly Dictionary<int, ArenaCard?> _cache = [];
    private readonly HashSet<string> _landTypeIds;
    private static readonly string[] ColorLetters = ["", "W", "U", "B", "R", "G"]; // CardColor enum: 1 W … 5 G

    public string Version { get; }

    private ArenaCardDatabase(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        _db.Open();
        using (var pragma = _db.CreateCommand()) { pragma.CommandText = "PRAGMA query_only = 1"; pragma.ExecuteNonQuery(); }
        Version = Scalar("select group_concat(Type || '=' || Version, ' ') from Versions") ?? "unknown";
        _landTypeIds = [.. Column("""
            select e.Value from Enums e join Localizations_enUS l on l.LocId = e.LocId and l.Formatted = 1
            where e.Type = 'CardType' and l.Loc = 'Land'
            """)];
    }

    /// <summary>Opens the newest card database under <c>&lt;install&gt;/MTGA_Data/Downloads/Raw</c>; null if none is found.</summary>
    public static ArenaCardDatabase? OpenFromInstall(string installDir)
    {
        var raw = Path.Combine(installDir, "MTGA_Data", "Downloads", "Raw");
        if (!Directory.Exists(raw)) return null;
        var newest = new DirectoryInfo(raw).GetFiles("Raw_CardDatabase_*.mtga").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        return newest is null ? null : new ArenaCardDatabase(newest.FullName);
    }

    public ArenaCard? Get(int grpId)
    {
        if (_cache.TryGetValue(grpId, out var hit)) return hit;
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            select coalesce((select Loc from Localizations_enUS where LocId = c.TitleId and Formatted = 0),
                            (select Loc from Localizations_enUS where LocId = c.TitleId and Formatted = 1)),
                   c.IsToken, c.Types, c.Colors
            from Cards c where c.GrpId = $id
            """;
        cmd.Parameters.AddWithValue("$id", grpId);
        using var r = cmd.ExecuteReader();
        ArenaCard? card = null;
        if (r.Read() && !r.IsDBNull(0))
        {
            var types = r.IsDBNull(2) ? "" : r.GetString(2);
            var colors = r.IsDBNull(3) ? "" : r.GetString(3);
            card = new ArenaCard(
                grpId,
                r.GetString(0).Replace(" /// ", " // ", StringComparison.Ordinal),
                !r.IsDBNull(1) && r.GetBoolean(1),
                types.Split(',', StringSplitOptions.RemoveEmptyEntries).Any(_landTypeIds.Contains),
                ToLetters(colors));
        }
        _cache[grpId] = card;
        return card;
    }

    /// <summary>"1,5" → "WG" in WUBRG order.</summary>
    private static string ToLetters(string csv)
    {
        var ids = csv.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => int.TryParse(s, out var v) ? v : 0).ToHashSet();
        return string.Concat(Enumerable.Range(1, 5).Where(ids.Contains).Select(i => ColorLetters[i]));
    }

    private string? Scalar(string sql)
    {
        using var cmd = _db.CreateCommand(); cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    private List<string> Column(string sql)
    {
        using var cmd = _db.CreateCommand(); cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(Convert.ToString(r.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return list;
    }

    public void Dispose() => _db.Dispose();
}
