using System.Globalization;
using System.Text.Json.Serialization;
using Companion.Contracts;

namespace Companion.Sources.Arena;

/// <summary>
/// A draft being recorded. Saved whole with the cursor: a Quick Draft can stop and go on days later, over several Arena
/// sessions whose logs are gone by then.
/// </summary>
public sealed class ArenaOpenDraft
{
    /// <summary>The draft's id; null for a bot draft (it's told by its event, and named by its course).</summary>
    [JsonPropertyName("draft_id")] public string? DraftId { get; init; }
    [JsonPropertyName("event_name")] public string? EventName { get; set; }
    [JsonPropertyName("course_id")] public string? CourseId { get; set; }
    [JsonPropertyName("started_at")] public required DateTimeOffset StartedAt { get; init; }
    /// <summary>The draft ended (Arena said so, or its deck was submitted).</summary>
    [JsonPropertyName("over")] public bool Over { get; set; }
    [JsonPropertyName("entries")] public List<ArenaDraftEntry> Entries { get; init; } = [];

    /// <summary>What the recording is keyed by; a bot draft whose course isn't known goes by its event and start.</summary>
    [JsonIgnore] public string Id =>
        DraftId ?? CourseId ?? $"{EventName}-{StartedAt.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}";
}

/// <summary>
/// Collects each draft's messages and gives its recording when it ends: at <c>DraftCompleteDraft</c>'s answer, or when
/// its deck is submitted or its first match opens (that answer was missed). A draft another one replaces, or left for
/// <see cref="Forgotten"/>, is given as it stands, incomplete.
/// </summary>
/// <param name="courseId">The event's course id, as last listed.</param>
internal sealed class ArenaDraftRecorder(Func<ArenaOpenDraft, GameStream?> build, Func<string, string?> courseId, TimeProvider? time = null)
{
    /// <summary>A draft not touched to its end in this long is over.</summary>
    public static readonly TimeSpan Forgotten = TimeSpan.FromDays(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly List<ArenaOpenDraft> _open = [];
    private readonly List<GameStream> _done = [];

    public IReadOnlyList<ArenaOpenDraft> Open => _open;

    public void Restore(IEnumerable<ArenaOpenDraft>? drafts)
    {
        _open.Clear();
        _open.AddRange(drafts ?? []);
    }

    public void Clear() => _open.Clear();

    public IReadOnlyList<GameStream> Take()
    {
        var done = _done.ToList();
        _done.Clear();
        return done;
    }

    /// <summary>The drafts still open, as they stand (the one-shot parse).</summary>
    public IReadOnlyList<GameStream> OpenStreams() => [.. _open.Select(build).OfType<GameStream>()];

    public void Accept(ArenaLogEntry e)
    {
        if (ArenaDraft.Read(e.Direction, e.Kind, e.Body) is not { } m) return;
        var draft = m.Type == ArenaDraft.MessageType.Done ? Ending(m) : Current(m, e.Time);
        if (draft is null) return;
        draft.EventName ??= m.EventName;
        // The same message again (the draft opened again, or a log read twice)
        if (!draft.Entries.Any(x => x.Kind == e.Kind && x.Direction == e.Direction && x.Raw == e.Raw))
            draft.Entries.Add(new ArenaDraftEntry(e.Direction, e.Kind, e.Time, e.Raw));
        if (m.Type != ArenaDraft.MessageType.Done) return;
        draft.CourseId = m.CourseId ?? draft.CourseId;
        if (e.Direction == EntryDirection.ToClient) Finish(draft, over: true);
    }

    /// <summary>The event's deck was submitted, or its match opened: its draft is over.</summary>
    public void Over(string eventName)
    {
        foreach (var d in _open.Where(d => d.EventName == eventName).ToList()) Finish(d, over: true);
    }

    /// <summary>Arena restarted: drafts go on in the next session, unless they were forgotten.</summary>
    public void NewSession()
    {
        foreach (var d in _open.Where(d => d.StartedAt < _time.GetUtcNow() - Forgotten).ToList()) Finish(d, over: false);
    }

    /// <summary>The draft a pack or a pick belongs to: the open one, or a new one.</summary>
    private ArenaOpenDraft Current(ArenaDraft.Message m, string? stamp)
    {
        var bot = m.DraftId is null;
        var known = _open.FirstOrDefault(d => bot ? d.DraftId is null && d.EventName == m.EventName : d.DraftId == m.DraftId);
        if (known is not null && !(bot && StartsAgain(known, m))) return known;
        // A new draft: the same bot event entered again, or (one table at a time) another draft against players
        if (known is not null) Finish(known, over: false);
        if (!bot) foreach (var left in _open.Where(d => d.DraftId is not null).ToList()) Finish(left, over: false);
        var draft = new ArenaOpenDraft { DraftId = m.DraftId, EventName = m.EventName, StartedAt = ArenaTime.Parse(stamp, _time) ?? _time.GetUtcNow() };
        _open.Add(draft);
        return draft;
    }

    /// <summary>A pack this draft can't show: another one than it had at that place, or a place it's already past.</summary>
    private static bool StartsAgain(ArenaOpenDraft draft, ArenaDraft.Message m)
    {
        if (m.Type != ArenaDraft.MessageType.Pack) return false;
        var past = false;
        foreach (var e in draft.Entries)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(e.Raw);
            if (ArenaDraft.Read(e.Direction, e.Kind, doc.RootElement) is not { Type: ArenaDraft.MessageType.Pack } p) continue;
            var order = (p.Pack, p.Pick).CompareTo((m.Pack, m.Pick));
            if (order == 0) return !p.Options.SequenceEqual(m.Options);
            past |= order > 0;
        }
        return past;
    }

    private ArenaOpenDraft? Ending(ArenaDraft.Message m) =>
        _open.LastOrDefault(d => m.DraftId is not null && d.DraftId == m.DraftId)
        ?? _open.LastOrDefault(d => d.EventName == m.EventName)
        ?? _open.LastOrDefault(d => d.DraftId is not null && d.EventName is null);

    private void Finish(ArenaOpenDraft draft, bool over)
    {
        draft.Over = over;
        draft.CourseId ??= draft.EventName is { } name ? courseId(name) : null;
        if (build(draft) is { } stream) _done.Add(stream);
        _open.Remove(draft);
    }
}

/// <summary>Arena's log times: the PC's local time in its regional format, with no zone.</summary>
public static class ArenaTime
{
    /// <summary>
    /// The time, or null when it can't be read. Day and month can be read both ways (4/5/2026), so of the readings that
    /// aren't in the future the latest wins: a log is read within days of being written.
    /// </summary>
    public static DateTimeOffset? Parse(string? text, TimeProvider time)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var limit = time.GetUtcNow() + TimeSpan.FromHours(1);
        var readings = new List<DateTimeOffset>();
        foreach (var culture in new[] { CultureInfo.CurrentCulture, CultureInfo.GetCultureInfo("en-US"), CultureInfo.GetCultureInfo("en-GB") })
            if (DateTime.TryParse(text, culture, DateTimeStyles.None, out var local))
                readings.Add(new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), time.LocalTimeZone.GetUtcOffset(local)).ToUniversalTime());
        return readings.Where(r => r <= limit).Select(r => (DateTimeOffset?)r).Max();
    }
}
