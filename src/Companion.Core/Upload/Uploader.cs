using Companion.Core.Api;
using Companion.Core.Auth;
using Companion.Core.Storage;

namespace Companion.Core.Upload;

/// <summary>
/// How one upload pass went (the tray's status line, the CLI's report). <paramref name="Logged"/>: the records the
/// server added on its own (the tray's "Logged: …" line).
/// </summary>
public sealed record UploadPass(int Sent, int Rejected, int Retrying, string? Error, IReadOnlyList<LoggedMatch>? Logged = null)
{
    public static readonly UploadPass Nothing = new(0, 0, 0, null);
}

/// <summary>
/// Sends the outbox to the server's Inbox (architecture §8.3): batches of up to 20 due records to
/// ingest_client_matches. Offline-tolerant: a failed batch waits and retries (1 s → 15 min). An expired access
/// token refreshes once; a device the server lost is registered again; an unlinked session stops the uploader
/// with <see cref="CompanionUnlinkedException"/> (the outbox is kept for after relinking).
/// </summary>
public sealed class Uploader(Outbox outbox, LedgerApi api, ApiSession session)
{
    public const int BatchSize = 20;

    /// <summary>Send one batch of due records. Throws <see cref="CompanionUnlinkedException"/> when unlinked.</summary>
    public async Task<UploadPass> RunOnceAsync(CancellationToken ct = default)
    {
        var batch = outbox.TakeDue(BatchSize);
        if (batch.Count == 0) return UploadPass.Nothing;

        IReadOnlyList<IngestResult> results;
        try
        {
            results = await SendAsync(batch, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or LedgerApiException
                                   && !ct.IsCancellationRequested)
        {
            // Offline, a server error, or a refusal of the whole batch: nothing is lost, it waits and retries
            foreach (var item in batch) outbox.MarkRetry(item.Id, item.Attempts, e.Message);
            return new UploadPass(0, 0, batch.Count, e.Message);
        }

        var byMatch = results.GroupBy(r => r.ExternalMatchId).ToDictionary(g => g.Key, g => g.First());
        int sent = 0, rejected = 0, retrying = 0;
        var logged = new List<LoggedMatch>();
        foreach (var item in batch)
        {
            if (!byMatch.TryGetValue(item.ExternalMatchId, out var result))
            {
                outbox.MarkRetry(item.Id, item.Attempts, "no answer for this record");
                retrying++;
            }
            else if (result.Status == "rejected")
            {
                outbox.MarkRejected(item.Id, result.Error ?? "rejected");
                rejected++;
            }
            else
            {
                outbox.MarkSent(item.Id, result.InboxId, result.Status);
                sent++;
                if (result is { Status: "committed", EventId: { } eventId })
                    logged.Add(LoggedMatch.FromPayload(eventId, result.OpenPlay ?? false, item.PayloadJson));
            }
        }
        return new UploadPass(sent, rejected, retrying, null, logged.Count > 0 ? logged : null);
    }

    /// <summary>Send until nothing is due (or a pass fails). For the CLI and the app's wake-ups.</summary>
    public async Task<UploadPass> DrainAsync(CancellationToken ct = default)
    {
        int sent = 0, rejected = 0, retrying = 0;
        var logged = new List<LoggedMatch>();
        while (true)
        {
            var pass = await RunOnceAsync(ct);
            sent += pass.Sent;
            rejected += pass.Rejected;
            retrying += pass.Retrying;
            logged.AddRange(pass.Logged ?? []);
            if (pass == UploadPass.Nothing || pass.Error is not null || pass.Retrying > 0)
                return new UploadPass(sent, rejected, retrying, pass.Error, logged.Count > 0 ? logged : null);
        }
    }

    private Task<IReadOnlyList<IngestResult>> SendAsync(IReadOnlyList<OutboxItem> batch, CancellationToken ct)
    {
        var payloads = batch.Select(i => i.PayloadJson).ToList();
        return session.CallAsync(token => api.IngestAsync(token, payloads, ct), ct);
    }
}
