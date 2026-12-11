using Microsoft.Data.Sqlite;

namespace Companion.Core.Storage;

/// <summary>
/// The companion's local store (architecture §8.1): source cursors, the outbox of records to send, the card
/// cache, the MTGO game-log index and small settings. One SQLite file; every write is a short transaction.
/// </summary>
public sealed class CompanionDb : IDisposable
{
    private readonly SqliteConnection _connection;

    public CompanionDb(string path)
    {
        if (path != ":memory:") Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON;");
        Migrate();
    }

    public static CompanionDb Open(CompanionOptions options) => new(Path.Combine(options.DataDirectory, "companion.db"));

    /// <summary>An in-memory store (tests).</summary>
    public static CompanionDb InMemory() => new(":memory:");

    internal SqliteConnection Connection => _connection;

    private void Migrate()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS outbox (
              id                INTEGER PRIMARY KEY,
              source            TEXT NOT NULL,
              external_match_id TEXT NOT NULL,
              source_detail     TEXT,
              completeness      TEXT NOT NULL,
              payload_json      TEXT NOT NULL,
              status            TEXT NOT NULL,          -- pending | sent | rejected
              attempts          INTEGER NOT NULL DEFAULT 0,
              next_attempt_at   TEXT NOT NULL,
              server_inbox_id   INTEGER,
              server_status     TEXT,                   -- the inbox row's status: pending | committed | dismissed
              last_error        TEXT,
              updated_at        TEXT NOT NULL,
              UNIQUE (source, external_match_id)
            );
            CREATE INDEX IF NOT EXISTS idx_outbox_due ON outbox (status, next_attempt_at);
            CREATE TABLE IF NOT EXISTS source_cursor (source_id TEXT PRIMARY KEY, cursor_json TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS card_cache (key TEXT PRIMARY KEY, name TEXT, oracle_id TEXT, colors TEXT, layout TEXT, fetched_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS mtgo_log_index (file_name TEXT PRIMARY KEY, path TEXT NOT NULL, last_write TEXT NOT NULL, processed INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);
            -- The local game archive's index (masterplan E8): one row per recording file in the games folder
            CREATE TABLE IF NOT EXISTS game_archive (
              recording_id      TEXT PRIMARY KEY,
              source            TEXT NOT NULL,
              external_match_id TEXT NOT NULL,
              format            TEXT NOT NULL,
              format_version    INTEGER NOT NULL,
              path              TEXT NOT NULL,          -- relative to the archive's folder
              bytes             INTEGER NOT NULL,
              sha256            TEXT NOT NULL,
              started_at        TEXT NOT NULL,
              complete          INTEGER NOT NULL,
              stored_at         TEXT NOT NULL,
              UNIQUE (source, external_match_id, format_version)
            );
            """);
        // card_cache gained the enricher's columns (2026-12-03); stores made before then get them added
        AddColumnIfMissing("card_cache", "color_identity", "TEXT");
        AddColumnIfMissing("card_cache", "is_land", "INTEGER");
        // ...and the type line / mana value the ledger groups lists by (2026-12-03, masterplan E1)
        AddColumnIfMissing("card_cache", "type_line", "TEXT");
        AddColumnIfMissing("card_cache", "cmc", "REAL");
        // ...and the archive's uploads to the server (2026-12-07, E8 phase 2): the archive is the stream outbox
        AddColumnIfMissing("game_archive", "upload_state", "TEXT");            // NULL = to send; see GameArchive.UploadState
        AddColumnIfMissing("game_archive", "upload_attempts", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing("game_archive", "upload_next_at", "TEXT");
        AddColumnIfMissing("game_archive", "upload_error", "TEXT");
        AddColumnIfMissing("game_archive", "server_recording_id", "TEXT");     // the server's id for the match (may differ: §4.1)
        AddColumnIfMissing("game_archive", "ledger_state", "TEXT");            // what the ledger did with it, as last heard
        AddColumnIfMissing("game_archive", "read_version", "INTEGER NOT NULL DEFAULT 0");   // the reader that made the server's record
    }

    private void AddColumnIfMissing(string table, string column, string type)
    {
        using var info = _connection.CreateCommand();
        info.CommandText = $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        if (Convert.ToInt64(info.ExecuteScalar()) == 0) Execute($"ALTER TABLE {table} ADD COLUMN {column} {type}");
    }

    // ---- settings ---------------------------------------------------------------------------------------------

    public string? GetSetting(string key)
    {
        using var cmd = Command("SELECT value FROM settings WHERE key = $key", ("$key", key));
        return cmd.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string? value)
    {
        using var cmd = Command(
            "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
            ("$key", key), ("$value", value));
        cmd.ExecuteNonQuery();
    }

    // ---- cursors ----------------------------------------------------------------------------------------------

    public string? GetCursor(string sourceId)
    {
        using var cmd = Command("SELECT cursor_json FROM source_cursor WHERE source_id = $id", ("$id", sourceId));
        return cmd.ExecuteScalar() as string;
    }

    internal void SetCursor(string sourceId, string cursorJson, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            INSERT INTO source_cursor (source_id, cursor_json, updated_at) VALUES ($id, $json, $now)
            ON CONFLICT (source_id) DO UPDATE SET cursor_json = excluded.cursor_json, updated_at = excluded.updated_at
            """, ("$id", sourceId), ("$json", cursorJson), ("$now", Iso(DateTimeOffset.UtcNow)));
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    internal SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private void Execute(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>UTC, fixed width: compares correctly as text.</summary>
    internal static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public void Dispose() => _connection.Dispose();
}
