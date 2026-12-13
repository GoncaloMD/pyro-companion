using Companion.Contracts;
using Companion.Core.Auth;
using Companion.Core.Storage;

namespace Companion.Core;

/// <summary>
/// The companion's runtime loop (architecture §5): poll every source, enrich what it finished, queue it in the outbox
/// together with the source's cursor (one transaction: a cursor never gets ahead of what's stored), and upload.
/// The CLI's <c>watch</c> runs it; the tray app (M6) will host the same loop.
/// <list type="bullet">
/// <item>A source that throws is marked <see cref="SourceState.Error"/> and polled again next time; it never stops the loop.</item>
/// <item>A batch the outbox couldn't store is held and stored before that source is polled again (nothing is dropped).</item>
/// <item>The cursor alone (no new match) is saved at most every <see cref="CursorSaveInterval"/>: Arena writes constantly.</item>
/// <item>Uploads run when something was queued, and every <see cref="UploadInterval"/> for retries: the records first,
/// then the archive's recordings. Not linked: both stay queued and the sources keep being read.</item>
/// <item>A batch's recordings (masterplan E8) go to the local archive first, before its records and cursor are stored:
/// a crash between the two re-reads the match, and the archive keeps the first copy. A recording that can't be written
/// is reported and never holds the records back.</item>
/// </list>
/// </summary>
public sealed class LivePipeline(CompanionServices core, IReadOnlyList<IMatchSource> sources, bool upload = true, TimeProvider? time = null)
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan CursorSaveInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan UploadInterval = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, SourceBatch> _held = [];
    private readonly Dictionary<string, string?> _savedCursor = [];
    private readonly Dictionary<string, DateTimeOffset> _nextCursorSave = [];
    private readonly Dictionary<string, SourceStatus> _status = [];
    private DateTimeOffset _nextUpload = DateTimeOffset.MinValue;
    private bool _restored;
    private bool _toldUnlinked;

    /// <summary>
    /// The user's "Keep full game records" (ledger docs/game-recording-plan.md §11): off, nothing about a game's moves
    /// leaves this computer, so the records go without their play-by-play logs (results, decks, cards seen and the
    /// compact facts still go). The sources stop recording streams on their own switch.
    /// </summary>
    public bool SendGameLogs { get; set; } = true;

    /// <summary>
    /// Replays a stored recording into its record with the sources' readers (null: can't now). Set, the pipeline reads
    /// the archive's older recordings again after each upload (<see cref="Upload.GameRereader"/>).
    /// </summary>
    public Func<GameStream, ClientMatchRecord?>? ReadRecording { get; set; }

    /// <summary>A source's status changed (the tray's per-source line).</summary>
    public event Action<string, SourceStatus>? SourceStatusChanged;

    /// <summary>Something worth a log line: a match queued, an upload pass, a problem.</summary>
    public event Action<string>? Message;

    /// <summary>The server added a match on its own (the tray's "Logged: …" line), in upload order.</summary>
    public event Action<Upload.LoggedMatch>? Logged;

    public async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            await StepAsync(ct);
            await Task.Delay(PollInterval, _time, ct);
        }
    }

    /// <summary>One round: every source once, then an upload if one is due (tests drive this directly).</summary>
    public async Task StepAsync(CancellationToken ct = default)
    {
        if (!_restored)
        {
            foreach (var s in sources) s.Restore(core.Db.GetCursor(s.Id));
            _restored = true;
        }
        var queued = false;
        foreach (var source in sources) queued |= await PollAsync(source, ct);
        if (upload && (queued || _time.GetUtcNow() >= _nextUpload)) await UploadAsync(ct);
    }

    private async Task<bool> PollAsync(IMatchSource source, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (!_held.Remove(source.Id, out var batch))
        {
            try { batch = source.Poll(); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                SetStatus(source.Id, new SourceStatus(SourceState.Error, e.Message));
                return false;
            }
            SetStatus(source.Id, batch.Status);
        }

        var cursorMoved = batch.Cursor is not null && batch.Cursor != _savedCursor.GetValueOrDefault(source.Id);
        var streams = batch.Streams ?? [];
        if (batch.Records.Count == 0 && streams.Count == 0 && (!cursorMoved || now < _nextCursorSave.GetValueOrDefault(source.Id))) return false;

        foreach (var stream in streams) Archive(source.Id, stream);
        batch = batch with { Streams = null };   // archived: a held batch doesn't write them again

        IReadOnlyList<ClientMatchRecord> records = batch.Records;
        if (records.Count > 0)
        {
            var (enriched, pass) = await core.Enricher.EnrichAsync(records, ct);
            records = SendGameLogs ? enriched : [.. enriched.Select(WithoutGameLogs)];
            if (pass.LookupError is not null) Message?.Invoke($"cards: Scryfall skipped ({pass.LookupError}); sent with the game's names");
            if (pass.Unnamed is { } unnamed) Message?.Invoke($"cards: MTGO ids neither Scryfall nor MTGO's catalogue knows, left out: {string.Join(", ", unnamed)}");
        }

        IReadOnlyList<OutboxEnqueueResult> results;
        try { results = core.Outbox.Enqueue(records, source.Id, batch.Cursor); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _held[source.Id] = batch;   // stored on the next round, before this source is read further
            Message?.Invoke($"[{source.Id}] couldn't queue {records.Count} match(es): {e.Message}");
            return false;
        }
        _savedCursor[source.Id] = batch.Cursor;
        _nextCursorSave[source.Id] = now + CursorSaveInterval;
        for (var i = 0; i < records.Count; i++)
            Message?.Invoke($"[{source.Id}] match {records[i].ExternalMatchId} ({records[i].EventName}, {Score(records[i])}): {results[i]}");
        return results.Any(r => r != OutboxEnqueueResult.Kept);
    }

    private void Archive(string sourceId, GameStream stream)
    {
        try
        {
            switch (core.Archive.Save(stream))
            {
                case ArchiveResult.Stored:
                    Message?.Invoke($"[{sourceId}] match {stream.Header.ExternalMatchId} recorded ({stream.Entries.Count} entries)");
                    break;
                case ArchiveResult.Withheld:
                    Message?.Invoke($"[{sourceId}] match {stream.Header.ExternalMatchId} not recorded: the privacy check found {stream.Withheld}");
                    break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Message?.Invoke($"[{sourceId}] match {stream.Header.ExternalMatchId} not recorded: {e.Message}");
        }
    }

    private async Task UploadAsync(CancellationToken ct)
    {
        _nextUpload = _time.GetUtcNow() + UploadInterval;
        if (!core.Auth.IsLinked)
        {
            if (!_toldUnlinked) Message?.Invoke("not linked: matches stay queued until this computer is linked");
            _toldUnlinked = true;
            return;
        }
        try
        {
            var pass = await core.Uploader.DrainAsync(ct);
            _toldUnlinked = false;
            foreach (var match in pass.Logged ?? []) Logged?.Invoke(match);
            if (pass.Sent + pass.Rejected + pass.Retrying > 0 || pass.Error is not null)
                Message?.Invoke($"upload: sent {pass.Sent}, rejected {pass.Rejected}, retrying {pass.Retrying}{(pass.Error is null ? "" : $" ({pass.Error})")}");
            // Then the recordings (masterplan E8): a file never waits in front of a record
            var streams = await core.Streams.DrainAsync(ct);
            if (streams != Upload.StreamPass.Nothing)
                Message?.Invoke($"recordings: uploaded {streams.Uploaded}, kept on this computer {streams.Kept}, retrying {streams.Retrying}{(streams.Error is null ? "" : $" ({streams.Error})")}");
            // Then the games an older reader read (a few per pass: never in the way of new matches)
            if (ReadRecording is { } read && streams.Error is null)
            {
                var reread = await core.Rereader.RunOnceAsync(read, SendGameLogs, ct);
                if (reread != Upload.RereadPass.Nothing)
                    Message?.Invoke($"read again: {reread.Done} recordings, {reread.Applied} matches updated{(reread.Error is null ? "" : $" ({reread.Error})")}");
            }
        }
        catch (CompanionUnlinkedException e)
        {
            if (!_toldUnlinked) Message?.Invoke($"{e.Message} Matches stay queued until this computer is linked again.");
            _toldUnlinked = true;
        }
    }

    private void SetStatus(string id, SourceStatus status)
    {
        if (_status.GetValueOrDefault(id) == status) return;
        _status[id] = status;
        SourceStatusChanged?.Invoke(id, status);
    }

    /// <summary>The record without its games' play-by-play logs.</summary>
    public static ClientMatchRecord WithoutGameLogs(ClientMatchRecord r) =>
        r.Games.Any(g => g.Log is not null) ? r with { Games = [.. r.Games.Select(g => g with { Log = null })] } : r;

    private static string Score(ClientMatchRecord r) =>
        r.Special is { } special ? special.ToString()
        : $"{r.Games.Count(g => g.Result == GameResult.Win)}-{r.Games.Count(g => g.Result == GameResult.Loss)}";
}
