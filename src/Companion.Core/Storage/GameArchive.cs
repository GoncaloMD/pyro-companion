using System.Security.Cryptography;
using Companion.Contracts;

namespace Companion.Core.Storage;

public enum ArchiveResult
{
    /// <summary>Written to the archive.</summary>
    Stored,
    /// <summary>This match is already there (a re-read after a restart): the first copy stays.</summary>
    Duplicate,
    /// <summary>The scrub's guard withheld it: nothing written.</summary>
    Withheld,
}

/// <summary>Where a recording stands with the server (the <c>upload_state</c> column; NULL = still to send).</summary>
public static class UploadState
{
    /// <summary>Stored on the server from this computer.</summary>
    public const string Uploaded = "uploaded";
    /// <summary>The same file was already on the server (another computer, or an earlier run): this one is a holder.</summary>
    public const string OnServer = "on_server";
    /// <summary>The server keeps a different file for this match and version: this one stays local only.</summary>
    public const string Conflict = "conflict";
    /// <summary>The server's copy is gone for good (past its backup): never sent again.</summary>
    public const string Expired = "expired";
    /// <summary>Not taken now (uploads switched off, or over a cap): asked again later.</summary>
    public const string Refused = "refused";
    /// <summary>The file no longer matches its checksum: never sent.</summary>
    public const string Damaged = "damaged";
}

/// <summary>
/// Where the archive's recordings stand with the server (the status window): <see cref="Waiting"/> still to send
/// (<see cref="Failing"/> of them failed at least once, the last error in <see cref="LastError"/>), <see cref="Paused"/>
/// refused for now (uploads off or over a cap), <see cref="OnServer"/> stored there, <see cref="LocalOnly"/> kept on this
/// computer only (conflict, expired, damaged).
/// </summary>
public sealed record UploadCounts(int Waiting, int Failing, int Paused, int OnServer, int LocalOnly, string? LastError)
{
    public static readonly UploadCounts None = new(0, 0, 0, 0, 0, null);
}

/// <summary>A recording due to be sent, with the failures it had so far.</summary>
public sealed record PendingUpload(ArchivedRecording Recording, int Attempts);

/// <summary>A recording in the archive, as its index lists it. <see cref="Path"/> is relative to the archive's folder.</summary>
public sealed record ArchivedRecording(
    Guid RecordingId, string Source, string ExternalMatchId, string Format, int FormatVersion, string Path,
    long Bytes, string Sha256, DateTimeOffset StartedAt, bool Complete);

/// <summary>
/// The local game archive (masterplan E8, ledger docs/game-recording-plan.md §5.3): every recording this computer made,
/// kept for good under <c>games\&lt;source&gt;\&lt;yyyy-mm&gt;\</c> in the data folder, never deleted by the companion.
/// The folder is the truth; the <c>game_archive</c> table indexes it (checksums, sizes) and <see cref="Rebuild"/> makes it
/// again from the files. One recording per match and format version: a re-read keeps the first, except that a
/// complete recording replaces an incomplete one.
/// </summary>
public sealed class GameArchive(CompanionDb db, string root, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Root => root;

    public ArchiveResult Save(GameStream stream)
    {
        if (stream.Withheld is not null) return ArchiveResult.Withheld;
        var h = stream.Header;
        var existing = Find(h.Source, h.ExternalMatchId, h.FormatVersion);
        if (existing is not null && (existing.Complete || !h.Complete)) return ArchiveResult.Duplicate;

        var bytes = GameStreamFile.Write(stream);
        var relative = System.IO.Path.Combine(h.Source, h.StartedAt.UtcDateTime.ToString("yyyy-MM"), GameStreamFile.FileName(h));
        var path = System.IO.Path.Combine(root, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        // Written whole, then renamed into place: a crash never leaves half a recording under its real name
        var temp = path + ".tmp";
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);

        using var tx = db.Connection.BeginTransaction();
        if (existing is not null)
        {
            using var drop = db.Command("DELETE FROM game_archive WHERE recording_id = $id", ("$id", existing.RecordingId.ToString()));
            drop.Transaction = tx;
            drop.ExecuteNonQuery();
        }
        Insert(new ArchivedRecording(h.RecordingId, h.Source, h.ExternalMatchId, h.Format, h.FormatVersion, relative,
            bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), h.StartedAt, h.Complete), tx,
            // Recorded now: the match's record came from today's reader (a file found by Rebuild is read again, once)
            ClientMatchRecord.ReaderVersion);
        tx.Commit();
        // The incomplete copy it replaces (the server, if it has it, gives way to the complete one: register_game_stream)
        if (existing is not null && existing.Path != relative) TryDelete(System.IO.Path.Combine(root, existing.Path));
        return ArchiveResult.Stored;
    }

    private const string Columns = "recording_id, source, external_match_id, format, format_version, path, bytes, sha256, started_at, complete";

    public ArchivedRecording? Find(string source, string externalMatchId, int formatVersion)
    {
        using var cmd = db.Command($"""
            SELECT {Columns}
            FROM game_archive WHERE source = $s AND external_match_id = $m AND format_version = $v
            """, ("$s", source), ("$m", externalMatchId), ("$v", formatVersion));
        return Read(cmd).FirstOrDefault();
    }

    public IReadOnlyList<ArchivedRecording> List()
    {
        using var cmd = db.Command($"""
            SELECT {Columns}
            FROM game_archive ORDER BY started_at
            """);
        return Read(cmd);
    }

    /// <summary>How many recordings the archive holds, and their size on disk (Settings).</summary>
    public (int Count, long Bytes) Totals()
    {
        using var cmd = db.Command("SELECT count(*), coalesce(sum(bytes), 0) FROM game_archive");
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt64(1));
    }

    /// <summary>The recordings counted by where they stand with the server (<see cref="UploadCounts"/>).</summary>
    public UploadCounts UploadCounts()
    {
        using var cmd = db.Command($"""
            SELECT
              count(*) FILTER (WHERE upload_state IS NULL),
              count(*) FILTER (WHERE upload_state IS NULL AND upload_attempts > 0),
              count(*) FILTER (WHERE upload_state = '{UploadState.Refused}'),
              count(*) FILTER (WHERE upload_state IN ('{UploadState.Uploaded}', '{UploadState.OnServer}')),
              count(*) FILTER (WHERE upload_state IN ('{UploadState.Conflict}', '{UploadState.Expired}', '{UploadState.Damaged}')),
              (SELECT upload_error FROM game_archive WHERE upload_state IS NULL AND upload_error IS NOT NULL
               ORDER BY upload_next_at DESC LIMIT 1)
            FROM game_archive
            """);
        using var r = cmd.ExecuteReader();
        r.Read();
        return new UploadCounts(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4),
            r.IsDBNull(5) ? null : r.GetString(5));
    }

    public GameStream Open(ArchivedRecording recording) =>
        GameStreamFile.Read(File.ReadAllBytes(System.IO.Path.Combine(root, recording.Path)));

    // ---- uploads (the archive is the stream outbox: docs/game-recording-plan.md §6.3) --------------------------------

    /// <summary>Up to <paramref name="max"/> recordings due to be sent, oldest match first.</summary>
    public IReadOnlyList<PendingUpload> TakeDueUploads(int max)
    {
        using var cmd = db.Command($"""
            SELECT {Columns}, upload_attempts FROM game_archive
            WHERE (upload_state IS NULL OR upload_state = '{UploadState.Refused}')
              AND (upload_next_at IS NULL OR upload_next_at <= $now)
            ORDER BY started_at LIMIT $max
            """, ("$now", CompanionDb.Iso(_time.GetUtcNow())), ("$max", max));
        var list = new List<PendingUpload>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new PendingUpload(ReadRow(r), r.GetInt32(10)));
        return list;
    }

    /// <summary>The recordings stored on the server that this computer holds (the holdings report).</summary>
    public IReadOnlyList<(ArchivedRecording Recording, Guid ServerRecordingId)> OnServer()
    {
        using var cmd = db.Command($"""
            SELECT {Columns}, server_recording_id FROM game_archive
            WHERE upload_state IN ('{UploadState.Uploaded}', '{UploadState.OnServer}') AND server_recording_id IS NOT NULL
            ORDER BY started_at
            """);
        var list = new List<(ArchivedRecording, Guid)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((ReadRow(r), Guid.Parse(r.GetString(10))));
        return list;
    }

    /// <summary>What the server said about a recording; <paramref name="retryAt"/> asks again then (Refused).</summary>
    public void MarkUpload(Guid recordingId, string state, Guid? serverRecordingId = null, string? ledgerState = null, DateTimeOffset? retryAt = null)
    {
        using var cmd = db.Command("""
            UPDATE game_archive SET upload_state = $state, upload_next_at = $next, upload_error = NULL,
              server_recording_id = coalesce($server, server_recording_id), ledger_state = coalesce($ledger, ledger_state)
            WHERE recording_id = $id
            """, ("$state", state), ("$next", retryAt is { } at ? CompanionDb.Iso(at) : null),
            ("$server", serverRecordingId?.ToString()), ("$ledger", ledgerState), ("$id", recordingId.ToString()));
        cmd.ExecuteNonQuery();
    }

    /// <summary>A failed try: wait before the next (the outbox's backoff, 1 s → 15 min).</summary>
    public void MarkUploadRetry(Guid recordingId, int attemptsSoFar, string error)
    {
        using var cmd = db.Command("""
            UPDATE game_archive SET upload_attempts = upload_attempts + 1, upload_next_at = $next, upload_error = $e
            WHERE recording_id = $id
            """, ("$next", CompanionDb.Iso(_time.GetUtcNow() + Outbox.Backoff(attemptsSoFar + 1))), ("$e", error),
            ("$id", recordingId.ToString()));
        cmd.ExecuteNonQuery();
    }

    // ---- reading again (docs/game-recording-plan.md §7) ---------------------------------------------------------------

    /// <summary>
    /// Up to <paramref name="max"/> complete recordings the server holds whose record an older reader made, oldest first,
    /// leaving out <paramref name="skip"/> (asked already this run).
    /// </summary>
    public IReadOnlyList<ArchivedRecording> TakeDueRereads(int version, int max, IReadOnlySet<Guid> skip)
    {
        using var cmd = db.Command($"""
            SELECT {Columns} FROM game_archive
            WHERE read_version < $v AND complete = 1 AND server_recording_id IS NOT NULL
            ORDER BY started_at LIMIT $max
            """, ("$v", version), ("$max", max + skip.Count));
        return [.. Read(cmd).Where(r => !skip.Contains(r.RecordingId)).Take(max)];
    }

    /// <summary>The server has this recording's record from <paramref name="version"/>'s reader (or nothing to take).</summary>
    public void MarkRead(Guid recordingId, int version)
    {
        using var cmd = db.Command("UPDATE game_archive SET read_version = $v WHERE recording_id = $id",
            ("$v", version), ("$id", recordingId.ToString()));
        cmd.ExecuteNonQuery();
    }

    /// <summary>The file's bytes, or null when it's missing or no longer matches its checksum.</summary>
    public byte[]? ReadVerified(ArchivedRecording recording)
    {
        try
        {
            var bytes = File.ReadAllBytes(System.IO.Path.Combine(root, recording.Path));
            return Convert.ToHexStringLower(SHA256.HashData(bytes)) == recording.Sha256 ? bytes : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The index made again from the files (a lost or copied store, a moved folder): files it doesn't list are added,
    /// rows whose file is gone are dropped. Returns how many it added; unreadable files are left alone and counted apart.
    /// </summary>
    public (int Added, int Dropped, int Unreadable) Rebuild()
    {
        var known = List().ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
        var (added, unreadable) = (0, 0);
        if (Directory.Exists(root))
            foreach (var file in Directory.EnumerateFiles(root, $"*.jsonl.{GameStreamFile.Codec}", SearchOption.AllDirectories))
            {
                var relative = System.IO.Path.GetRelativePath(root, file);
                if (known.Remove(relative)) continue;
                try
                {
                    var bytes = File.ReadAllBytes(file);
                    var h = GameStreamFile.ReadHeader(bytes);
                    if (Find(h.Source, h.ExternalMatchId, h.FormatVersion) is not null) continue;   // a second copy: the indexed one stays
                    Insert(new ArchivedRecording(h.RecordingId, h.Source, h.ExternalMatchId, h.Format, h.FormatVersion, relative,
                        bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), h.StartedAt, h.Complete), null);
                    added++;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
                {
                    unreadable++;
                }
            }
        foreach (var gone in known.Values)
        {
            using var drop = db.Command("DELETE FROM game_archive WHERE recording_id = $id", ("$id", gone.RecordingId.ToString()));
            drop.ExecuteNonQuery();
        }
        return (added, known.Count, unreadable);
    }

    /// <summary>The recordings whose file is missing or no longer matches its checksum (the weekly check).</summary>
    public IReadOnlyList<ArchivedRecording> Damaged() =>
        [.. List().Where(r =>
        {
            var path = System.IO.Path.Combine(root, r.Path);
            try { return !File.Exists(path) || Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) != r.Sha256; }
            catch (IOException) { return true; }
        })];

    private void Insert(ArchivedRecording r, Microsoft.Data.Sqlite.SqliteTransaction? tx, int readVersion = 0)
    {
        using var cmd = db.Command("""
            INSERT INTO game_archive (recording_id, source, external_match_id, format, format_version, path, bytes, sha256, started_at, complete, stored_at, read_version)
            VALUES ($id, $source, $match, $format, $version, $path, $bytes, $sha, $started, $complete, $now, $read)
            """,
            ("$read", readVersion), ("$id", r.RecordingId.ToString()), ("$source", r.Source), ("$match", r.ExternalMatchId), ("$format", r.Format),
            ("$version", r.FormatVersion), ("$path", r.Path), ("$bytes", r.Bytes), ("$sha", r.Sha256),
            ("$started", CompanionDb.Iso(r.StartedAt)), ("$complete", r.Complete ? 1 : 0), ("$now", CompanionDb.Iso(_time.GetUtcNow())));
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    private static List<ArchivedRecording> Read(Microsoft.Data.Sqlite.SqliteCommand cmd)
    {
        var list = new List<ArchivedRecording>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadRow(r));
        return list;
    }

    /// <summary>The first ten columns, in <see cref="Columns"/>' order.</summary>
    private static ArchivedRecording ReadRow(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4),
            r.GetString(5), r.GetInt64(6), r.GetString(7), DateTimeOffset.Parse(r.GetString(8), System.Globalization.CultureInfo.InvariantCulture),
            r.GetInt32(9) == 1);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
