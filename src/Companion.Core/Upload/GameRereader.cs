using Companion.Contracts;
using Companion.Core.Api;
using Companion.Core.Auth;
using Companion.Core.Cards;
using Companion.Core.Storage;

namespace Companion.Core.Upload;

/// <summary>How one pass of reading again went (a log line).</summary>
public sealed record RereadPass(int Applied, int Done, string? Error)
{
    public static readonly RereadPass Nothing = new(0, 0, null);
}

/// <summary>
/// Reads stored games again with today's readers (ledger docs/game-recording-plan.md §7): a recording whose record an
/// older reader made (<see cref="ClientMatchRecord.ReaderVersion"/>) is replayed from its file, enriched as a live record
/// is, and sent to <c>apply_rederived_match</c>, which replaces what the companion placed (results while sure, game logs,
/// facts, sideboarding, cards seen) and keeps whatever the user changed. Only recordings the server knows are read;
/// the server's version guard makes a second computer's (or a second run's) try harmless. A match still being played
/// is left for a later run; a file the reader can't read is passed over until the next reader.
/// </summary>
public sealed class GameRereader(GameArchive archive, LedgerApi api, ApiSession session, CardEnricher enricher)
{
    public const int BatchSize = 10;

    private readonly HashSet<Guid> _later = [];

    /// <summary>
    /// Read again up to <see cref="BatchSize"/> recordings: <paramref name="read"/> replays a file into its record (null:
    /// this computer can't read it now, e.g. Arena's card database is missing). <paramref name="sendGameLogs"/> off
    /// sends the records without their play-by-play logs.
    /// </summary>
    public async Task<RereadPass> RunOnceAsync(Func<GameStream, ClientMatchRecord?> read, bool sendGameLogs, CancellationToken ct = default)
    {
        var due = archive.TakeDueRereads(ClientMatchRecord.ReaderVersion, BatchSize, _later);
        if (due.Count == 0) return RereadPass.Nothing;
        int applied = 0, done = 0;
        foreach (var recording in due)
        {
            ClientMatchRecord? record;
            try
            {
                record = read(archive.Open(recording));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                archive.MarkRead(recording.RecordingId, ClientMatchRecord.ReaderVersion);   // unreadable by this reader
                done++;
                continue;
            }
            if (record is null || record.InProgress)
            {
                _later.Add(recording.RecordingId);
                continue;
            }

            var (enriched, _) = await enricher.EnrichAsync([record], ct);
            record = sendGameLogs ? enriched[0] : LivePipeline.WithoutGameLogs(enriched[0]);
            var json = ContractJson.SerializeWithin(record);
            try
            {
                var (status, _) = await session.CallAsync(t => api.ApplyRederivedAsync(t, json, ClientMatchRecord.ReaderVersion, ct), ct);
                if (status == "skipped")
                {
                    _later.Add(recording.RecordingId);   // still being played (or a pod): asked again on the next run
                    continue;
                }
                archive.MarkRead(recording.RecordingId, ClientMatchRecord.ReaderVersion);
                if (status is "applied" or "pending") applied++;
                done++;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or LedgerApiException or InvalidOperationException
                                      && !ct.IsCancellationRequested)
            {
                // Offline or the server is down: the rest waits for the next pass
                return new RereadPass(applied, done, e.Message);
            }
        }
        return new RereadPass(applied, done, null);
    }
}
