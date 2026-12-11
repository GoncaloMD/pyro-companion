using Companion.Contracts;

namespace Companion.Core.Storage;

/// <summary>What happened to a record handed to the outbox.</summary>
public enum OutboxEnqueueResult
{
    /// <summary>New match: queued.</summary>
    Added,
    /// <summary>Known match, and this record knows at least as much: replaces it and is (re)sent.</summary>
    Replaced,
    /// <summary>Known match; kept as it was (this one knows less, or the server already settled it).</summary>
    Kept,
}

/// <summary>A queued record due for upload.</summary>
public sealed record OutboxItem(long Id, string Source, string ExternalMatchId, string PayloadJson, int Attempts);

/// <summary>Outbox counts, for the tray's status line.</summary>
public sealed record OutboxCounts(int Pending, int Sent, int Rejected);

/// <summary>
/// Records waiting to reach the server (architecture §5, §8). Never loses a match, never duplicates one: one row
/// per (source, external match id), replaced only by a record that knows at least as much (the merge rule, §8.2,
/// the same one the server applies to its inbox rows).
/// </summary>
public sealed class Outbox(CompanionDb db, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The longest wait between retries.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Queue records, and move the source's cursor past them in the same transaction (§5: a cursor never gets
    /// ahead of the outbox, so a crash re-reads rather than loses).
    /// </summary>
    public IReadOnlyList<OutboxEnqueueResult> Enqueue(IEnumerable<ClientMatchRecord> records, string? sourceId = null, string? cursorJson = null)
    {
        using var tx = db.Connection.BeginTransaction();
        var results = records.Select(r => EnqueueOne(r, tx)).ToList();
        if (sourceId is not null && cursorJson is not null) db.SetCursor(sourceId, cursorJson, tx);
        tx.Commit();
        return results;
    }

    private OutboxEnqueueResult EnqueueOne(ClientMatchRecord record, Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        var now = CompanionDb.Iso(_time.GetUtcNow());
        var payload = ContractJson.SerializeWithin(record);
        var completeness = CompletenessKey(record.Completeness);

        using (var find = db.Command(
            "SELECT completeness, payload_json, server_status FROM outbox WHERE source = $s AND external_match_id = $m",
            ("$s", record.Source), ("$m", record.ExternalMatchId)))
        {
            find.Transaction = tx;
            using var reader = find.ExecuteReader();
            if (reader.Read())
            {
                var storedCompleteness = reader.GetString(0);
                var storedPayload = reader.GetString(1);
                var serverStatus = reader.IsDBNull(2) ? null : reader.GetString(2);
                reader.Close();

                if (storedPayload == payload) return OutboxEnqueueResult.Kept;
                // A live match (E6): each record replaces the last one, until the finished one; never the other way
                var storedLive = ContractJson.Deserialize(storedPayload)?.InProgress ?? false;
                if (record.InProgress && !storedLive) return OutboxEnqueueResult.Kept;
                if (!storedLive)
                {
                    // Settled on the server (committed / dismissed): it ignores updates, so nothing to send
                    if (serverStatus is "committed" or "dismissed") return OutboxEnqueueResult.Kept;
                    if (!Covers(completeness, storedCompleteness)) return OutboxEnqueueResult.Kept;
                }

                using var update = db.Command("""
                    UPDATE outbox SET payload_json = $p, completeness = $c, source_detail = $d, status = 'pending',
                      attempts = 0, next_attempt_at = $now, last_error = NULL, updated_at = $now
                    WHERE source = $s AND external_match_id = $m
                    """, ("$p", payload), ("$c", completeness), ("$d", record.SourceDetail), ("$now", now),
                    ("$s", record.Source), ("$m", record.ExternalMatchId));
                update.Transaction = tx;
                update.ExecuteNonQuery();
                return OutboxEnqueueResult.Replaced;
            }
        }

        using var insert = db.Command("""
            INSERT INTO outbox (source, external_match_id, source_detail, completeness, payload_json, status, next_attempt_at, updated_at)
            VALUES ($s, $m, $d, $c, $p, 'pending', $now, $now)
            """, ("$s", record.Source), ("$m", record.ExternalMatchId), ("$d", record.SourceDetail),
            ("$c", completeness), ("$p", payload), ("$now", now));
        insert.Transaction = tx;
        insert.ExecuteNonQuery();
        return OutboxEnqueueResult.Added;
    }

    /// <summary>Pending records whose retry time has come, oldest first.</summary>
    public IReadOnlyList<OutboxItem> TakeDue(int max = 20)
    {
        using var cmd = db.Command("""
            SELECT id, source, external_match_id, payload_json, attempts FROM outbox
            WHERE status = 'pending' AND next_attempt_at <= $now ORDER BY id LIMIT $max
            """, ("$now", CompanionDb.Iso(_time.GetUtcNow())), ("$max", max));
        using var reader = cmd.ExecuteReader();
        var items = new List<OutboxItem>();
        while (reader.Read())
            items.Add(new OutboxItem(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4)));
        return items;
    }

    /// <summary>The server took it (its inbox row id and status).</summary>
    public void MarkSent(long id, long? serverInboxId, string? serverStatus) =>
        Update(id, "status = 'sent', server_inbox_id = $inbox, server_status = $ss, last_error = NULL",
            ("$inbox", serverInboxId), ("$ss", serverStatus));

    /// <summary>The server refused this record (a schema error): kept for the tray to show, never retried.</summary>
    public void MarkRejected(long id, string error) =>
        Update(id, "status = 'rejected', last_error = $e", ("$e", error));

    /// <summary>Sending failed (offline, server error): retry later, waiting longer each time (1 s → 15 min).</summary>
    public void MarkRetry(long id, int attemptsSoFar, string error)
    {
        var next = _time.GetUtcNow() + Backoff(attemptsSoFar + 1);
        Update(id, "attempts = attempts + 1, next_attempt_at = $next, last_error = $e",
            ("$next", CompanionDb.Iso(next)), ("$e", error));
    }

    /// <summary>Wait before attempt n+1 after n failures: 1 s, 2 s, 4 s… capped at 15 min.</summary>
    public static TimeSpan Backoff(int failures)
    {
        var seconds = Math.Pow(2, Math.Clamp(failures - 1, 0, 20));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
    }

    public OutboxCounts Counts()
    {
        using var cmd = db.Command("SELECT status, COUNT(*) FROM outbox GROUP BY status");
        using var reader = cmd.ExecuteReader();
        int pending = 0, sent = 0, rejected = 0;
        while (reader.Read())
        {
            var n = reader.GetInt32(1);
            switch (reader.GetString(0))
            {
                case "pending": pending = n; break;
                case "sent": sent = n; break;
                case "rejected": rejected = n; break;
            }
        }
        return new OutboxCounts(pending, sent, rejected);
    }

    /// <summary>When the next pending record is due (null: nothing pending).</summary>
    public DateTimeOffset? NextDueAt()
    {
        using var cmd = db.Command("SELECT MIN(next_attempt_at) FROM outbox WHERE status = 'pending'");
        return cmd.ExecuteScalar() is string s ? DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private void Update(long id, string set, params (string, object?)[] parameters)
    {
        using var cmd = db.Command($"UPDATE outbox SET {set}, updated_at = $now WHERE id = $id",
            [.. parameters, ("$now", CompanionDb.Iso(_time.GetUtcNow())), ("$id", id)]);
        cmd.ExecuteNonQuery();
    }

    // ---- completeness (§8.2) -----------------------------------------------------------------------------------

    /// <summary>The flags as a fixed-order string, e.g. "11011".</summary>
    internal static string CompletenessKey(Completeness c) =>
        string.Concat(new[] { c.HasEvent, c.HasDeck, c.HasPlayDraw, c.HasOppCards, c.ResultsCertain }.Select(f => f ? '1' : '0'));

    /// <summary>Does the new record know at least everything the stored one knew?</summary>
    internal static bool Covers(string next, string stored) =>
        next.Length == stored.Length && Enumerable.Range(0, stored.Length).All(i => stored[i] == '0' || next[i] == '1');
}
