using System.Text.Json.Nodes;
using Companion.Core.Api;
using Companion.Core.Auth;
using Companion.Core.Storage;

namespace Companion.Core.Upload;

/// <summary>How one pass of recording uploads went (a log line).</summary>
public sealed record StreamPass(int Uploaded, int Kept, int Retrying, string? Error)
{
    public static readonly StreamPass Nothing = new(0, 0, 0, null);
}

/// <summary>
/// Sends the game archive to the server (masterplan E8, ledger docs/game-recording-plan.md §6.3-§6.4), its own queue
/// apart from the match records (a 200 KB file never holds a record back). Per recording:
/// <list type="number">
/// <item><c>register_game_recording</c>, always: the server learns the match was recorded and answers what the ledger
/// did with it, which the archive keeps;</item>
/// <item><c>register_game_stream</c>, which checks the caps and the uniqueness and hands out the path;</item>
/// <item>the upload (write-once), then <c>confirm_game_stream</c>.</item>
/// </list>
/// A file the server already has makes this computer a holder (the holdings report); a conflicting, expired or damaged
/// one stays local for good; a refused one (uploads off, over a cap) is asked again a day later. A draft (E7) also
/// sends its packs and picks (<c>save_event_draft</c>, read by <see cref="ReadDraft"/>) right after step 1, whatever
/// happens to its file.
/// Failures back off
/// (1 s → 15 min) and the files never leave the PC (plan P7). The first pass after start-up reports every file the
/// server stores to <c>report_game_stream_holdings</c>.
/// </summary>
public sealed class StreamUploader(GameArchive archive, LedgerApi api, ApiSession session, TimeProvider? time = null)
{
    public const int BatchSize = 5;
    public const int HoldingsBatch = 500;
    public static readonly TimeSpan RefusedRetry = TimeSpan.FromDays(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Reads a draft's record from its recording (the host knows the sources' readers); null = not a draft.</summary>
    public Func<Contracts.GameStream, Contracts.DraftRecord?>? ReadDraft { get; set; }
    private bool _holdingsReported;

    /// <summary>Send up to <see cref="BatchSize"/> due recordings. Throws <see cref="CompanionUnlinkedException"/> when unlinked.</summary>
    public async Task<StreamPass> RunOnceAsync(CancellationToken ct = default)
    {
        if (!_holdingsReported)
        {
            try { await ReportHoldingsAsync(ct); }
            catch (Exception e) when (IsTransient(e, ct)) { }   // reported on a later pass
        }

        var due = archive.TakeDueUploads(BatchSize);
        if (due.Count == 0) return StreamPass.Nothing;
        int uploaded = 0, kept = 0;
        foreach (var item in due)
        {
            try
            {
                if (await SendAsync(item.Recording, ct)) uploaded++;
                else kept++;
            }
            catch (Exception e) when (IsTransient(e, ct))
            {
                archive.MarkUploadRetry(item.Recording.RecordingId, item.Attempts, e.Message);
                // Offline or the server is down: the rest of the batch would fail the same way and waits as it is
                return new StreamPass(uploaded, kept, due.Count - uploaded - kept, e.Message);
            }
        }
        return new StreamPass(uploaded, kept, 0, null);
    }

    /// <summary>Send until nothing is due (or a pass fails).</summary>
    public async Task<StreamPass> DrainAsync(CancellationToken ct = default)
    {
        int uploaded = 0, kept = 0;
        while (true)
        {
            var pass = await RunOnceAsync(ct);
            uploaded += pass.Uploaded;
            kept += pass.Kept;
            if (pass == StreamPass.Nothing || pass.Error is not null)
                return new StreamPass(uploaded, kept, pass.Retrying, pass.Error);
        }
    }

    /// <summary>One recording through the protocol. True: stored from this computer now.</summary>
    private async Task<bool> SendAsync(ArchivedRecording r, CancellationToken ct)
    {
        var server = await session.CallAsync(t => api.RegisterRecordingAsync(t, r.RecordingId, r.Source, r.ExternalMatchId, r.StartedAt, ct), ct);
        var bytes = archive.ReadVerified(r);
        if (bytes is null)
        {
            archive.MarkUpload(r.RecordingId, UploadState.Damaged, server.RecordingId, server.LedgerState);
            return false;
        }

        if (ReadDraft is { } readDraft && readDraft(Contracts.GameStreamFile.Read(bytes)) is { } draft)
            await session.CallAsync(t => api.SaveDraftAsync(t, server.RecordingId, Contracts.ContractJson.SerializeDraft(draft),
                Contracts.DraftRecord.Version, ct), ct);

        var meta = new JsonObject
        {
            ["format"] = r.Format, ["format_version"] = r.FormatVersion, ["codec"] = Contracts.GameStreamFile.Codec,
            ["bytes"] = bytes.Length, ["sha256"] = r.Sha256, ["complete"] = r.Complete, ["client_version"] = ClientVersion(bytes),
        };
        var registration = await session.CallAsync(t => api.RegisterStreamAsync(t, server.RecordingId, meta, ct), ct);
        switch (registration.Status)
        {
            case "upload":
                break;
            case "exists":
                archive.MarkUpload(r.RecordingId, UploadState.OnServer, server.RecordingId, server.LedgerState);
                await ReportAsync([(r, server.RecordingId)], ct);
                return false;
            case "expired":
                archive.MarkUpload(r.RecordingId, UploadState.Expired, server.RecordingId, server.LedgerState);
                return false;
            case "conflict":
                archive.MarkUpload(r.RecordingId, UploadState.Conflict, server.RecordingId, server.LedgerState);
                return false;
            default:   // over_cap, disabled: the server may take it later
                archive.MarkUpload(r.RecordingId, UploadState.Refused, server.RecordingId, server.LedgerState, _time.GetUtcNow() + RefusedRetry);
                return false;
        }

        var streamId = registration.StreamId ?? throw new InvalidOperationException("register_game_stream gave no stream id");
        var path = registration.Path ?? throw new InvalidOperationException("register_game_stream gave no path");
        // A file already at the path is this one from an earlier try (the path is handed out for this checksum only)
        await session.CallAsync(t => api.UploadStreamAsync(t, path, bytes, ct), ct);
        var confirmed = await session.CallAsync(t => api.ConfirmStreamAsync(t, streamId, r.Sha256, ct), ct);
        switch (confirmed)
        {
            case "confirmed":
                archive.MarkUpload(r.RecordingId, UploadState.Uploaded, server.RecordingId, server.LedgerState);
                return true;
            case "expired":
                archive.MarkUpload(r.RecordingId, UploadState.Expired, server.RecordingId, server.LedgerState);
                return false;
            default:   // missing / size_mismatch: the next try registers and uploads again
                throw new InvalidOperationException($"the server didn't find the upload ({confirmed})");
        }
    }

    /// <summary>Tell the server which of its streams this computer holds; a stream it expired is marked so here.</summary>
    public async Task ReportHoldingsAsync(CancellationToken ct = default)
    {
        var held = archive.OnServer();
        for (var i = 0; i < held.Count; i += HoldingsBatch)
            await ReportAsync(held.Skip(i).Take(HoldingsBatch).ToList(), ct);
        _holdingsReported = true;
    }

    private async Task ReportAsync(IReadOnlyList<(ArchivedRecording Recording, Guid ServerRecordingId)> held, CancellationToken ct)
    {
        var items = held.Select(h => new StreamHolding(h.ServerRecordingId, h.Recording.FormatVersion, h.Recording.Sha256)).ToList();
        var known = await session.CallAsync(t => api.ReportHoldingsAsync(t, items, ct), ct);
        var byServerId = held.ToDictionary(h => (h.ServerRecordingId, h.Recording.FormatVersion), h => h.Recording.RecordingId);
        foreach (var s in known)
            if (s.State == "expired" && byServerId.TryGetValue((s.RecordingId, s.FormatVersion), out var local))
                archive.MarkUpload(local, UploadState.Expired);
    }

    /// <summary>The version that recorded the file (its header), as the server keeps it.</summary>
    private static string? ClientVersion(byte[] file)
    {
        try { return Contracts.GameStreamFile.ReadHeader(file).ClientVersion; }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Offline, a server error or a refusal: the recording waits and is tried again (an unlinked session isn't).</summary>
    private static bool IsTransient(Exception e, CancellationToken ct) =>
        e is HttpRequestException or TaskCanceledException or LedgerApiException or InvalidOperationException && !ct.IsCancellationRequested;
}
