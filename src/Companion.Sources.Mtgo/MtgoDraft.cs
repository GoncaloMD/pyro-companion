using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>
/// MTGO drafts (masterplan E7, ledger docs/draft-records-plan.md §1b): MTGO writes a draft log text file when a draft
/// ends (a client option; the Documents folder by default), named <c>&lt;screen name&gt;-&lt;yyyy.M.d&gt;-[&lt;event
/// #&gt;-]&lt;draft id&gt;-&lt;set codes&gt;.txt</c>. It holds the table (screen names, mine marked <c>--&gt;</c>), then every
/// pick: the pack's cards, the one taken marked <c>--&gt;</c>. A draft's recording keeps the file's lines with the
/// table's names replaced (<c>me</c>, <c>p2</c>…), like a match's recording; <see cref="Parse"/> reads the picks from it.
/// Recorded once the draft is done, never live (the user, 2026-12-14).
/// </summary>
public static partial class MtgoDraft
{
    public const string Format = "mtgo-draft";
    /// <summary>v1 (2026-12-14): entries <c>line</c> (the file's lines, in order).</summary>
    public const int FormatVersion = 1;
    public const int AllowListVersion = 1;
    /// <summary>v1: the table's screen names → me / p2…; the file name's screen name dropped.</summary>
    public const int ScrubVersion = 1;
    /// <summary>The recording's key in the archive (a draft has no match id).</summary>
    public static string ExternalId(string draftId) => $"draft-{draftId}";

    [GeneratedRegex(@"^(?<name>.+)-(?<y>\d{4})\.(?<m>\d{1,2})\.(?<d>\d{1,2})-(?<ids>\d+(?:-\d+)*)-(?<sets>[A-Z0-9]+)\.txt$", RegexOptions.IgnoreCase)]
    private static partial Regex FileNameRx();

    /// <summary>What a draft log's file name says.</summary>
    public sealed record DraftFile(string Path, string ScreenName, DateOnly Date, string DraftId, string? EventNumber, IReadOnlyList<string> SetCodes);

    /// <summary>The file name read, or null when it isn't a draft log's.</summary>
    public static DraftFile? ReadName(string path)
    {
        var m = FileNameRx().Match(System.IO.Path.GetFileName(path));
        if (!m.Success) return null;
        if (!DateOnly.TryParse($"{m.Groups["y"].Value}-{m.Groups["m"].Value}-{m.Groups["d"].Value}", CultureInfo.InvariantCulture, out var date))
            return null;
        var ids = m.Groups["ids"].Value.Split('-');
        var sets = m.Groups["sets"].Value.ToUpperInvariant();
        // Three-letter codes, one per pack (a cube has its own: C03); anything else is kept whole
        IReadOnlyList<string> codes = sets.Length % 3 == 0 ? [.. Enumerable.Range(0, sets.Length / 3).Select(i => sets.Substring(i * 3, 3))] : [sets];
        return new DraftFile(path, m.Groups["name"].Value, date, ids[^1], ids.Length > 1 ? ids[0] : null, codes);
    }

    /// <summary>The draft logs in <paramref name="folder"/> (mine only, when <paramref name="me"/> is known).</summary>
    public static IEnumerable<DraftFile> Find(string folder, string? me)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.txt"))
            if (ReadName(path) is { } f && (me is null || string.Equals(f.ScreenName, me, StringComparison.OrdinalIgnoreCase)))
                yield return f;
    }

    // ---- the recording ------------------------------------------------------------------------------------------

    /// <summary>
    /// A draft log's recording. Null when the file isn't a draft log (no <c>Event #</c> header) or has no pick yet.
    /// <paramref name="zone"/> is the PC's (MTGO writes local times).
    /// </summary>
    public static GameStream? Build(DraftFile file, IReadOnlyList<string> lines, TimeZoneInfo zone, string clientVersion)
    {
        if (lines.Count == 0 || !lines[0].StartsWith("Event #:", StringComparison.Ordinal)) return null;
        var (scrubbed, table) = Scrub(lines);
        var draft = Parse(scrubbed, file.DraftId, file.EventNumber, file.SetCodes, StartedAt(file, lines, zone), table);
        if (draft.Picks.Count == 0) return null;

        var context = new JsonObject
        {
            ["draft_id"] = file.DraftId,
            ["event_number"] = file.EventNumber,
            ["set_codes"] = new JsonArray([.. file.SetCodes.Select(c => (JsonNode)c)]),
            ["started_at"] = draft.StartedAt.ToString("O", CultureInfo.InvariantCulture),
            ["table"] = table,
        };
        var header = new GameStreamHeader
        {
            Format = Format,
            FormatVersion = FormatVersion,
            RecordingId = Guid.CreateVersion7(draft.StartedAt),
            Source = "mtgo",
            ExternalMatchId = ExternalId(file.DraftId),
            ExternalEventId = file.EventNumber,
            EventName = draft.Picks[0].PackName,
            ClientVersion = clientVersion,
            StartedAt = draft.StartedAt,
            Complete = draft.Complete,
            AllowListVersion = AllowListVersion,
            ScrubVersion = ScrubVersion,
            Context = context,
        };
        var entries = scrubbed.Select((text, i) => new JsonObject { ["o"] = i, ["kind"] = "line", ["text"] = text }.ToJsonString()).ToList();
        // The guard (fail closed): the file's screen name anywhere but a card line, a token or an e-mail address
        foreach (var text in entries)
            if (Leak(text, file.ScreenName) is { } leak) return new GameStream(header, [], $"{leak} in a line entry");
        return new GameStream(header, entries);
    }

    /// <summary>The draft read again from its recording.</summary>
    public static DraftRecord Replay(GameStream stream)
    {
        if (stream.Header.Format != Format || stream.Header.FormatVersion > FormatVersion)
            throw new NotSupportedException($"{stream.Header.Format} v{stream.Header.FormatVersion} isn't an MTGO draft recording this version reads");
        var c = stream.Header.Context!;
        var lines = stream.Entries.Select(e => JsonNode.Parse(e)!).Where(e => e["kind"]?.GetValue<string>() == "line")
            .Select(e => e["text"]!.GetValue<string>()).ToList();
        return Parse(lines, c["draft_id"]!.GetValue<string>(), c["event_number"]?.GetValue<string>(),
            [.. c["set_codes"]!.AsArray().Select(n => n!.GetValue<string>())],
            DateTimeOffset.Parse(c["started_at"]!.GetValue<string>(), CultureInfo.InvariantCulture), c["table"]?.AsObject());
    }

    /// <summary>
    /// The table's names (the <c>Players:</c> block, mine marked <c>--&gt;</c>) replaced: me, then p2, p3… in seat order
    /// (the seat numbers stay). Returns the lines and the table (my seat, its size).
    /// </summary>
    internal static (List<string> Lines, JsonObject Table) Scrub(IReadOnlyList<string> lines)
    {
        var result = new List<string>(lines.Count);
        int? mySeat = null;
        var seats = 0;
        var inTable = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line == "Players:") { inTable = true; result.Add(line); continue; }
            if (inTable)
            {
                if (line.StartsWith("--> ", StringComparison.Ordinal) || line.StartsWith("    ", StringComparison.Ordinal))
                {
                    seats++;
                    var mine = line.StartsWith("--> ", StringComparison.Ordinal);
                    if (mine) mySeat = seats;
                    result.Add(mine ? "--> me" : $"    p{seats}");
                    continue;
                }
                inTable = false;
            }
            result.Add(line);
        }
        return (result, new JsonObject { ["seat"] = mySeat, ["seats"] = seats == 0 ? null : seats });
    }

    [GeneratedRegex(@"^Pack (?<pack>\d+) pick \d+:\s*$")] private static partial Regex PickRx();
    [GeneratedRegex(@"^-+ Pack \d+: (?<name>.+?) -+\s*$")] private static partial Regex PackRx();

    internal static DraftRecord Parse(IReadOnlyList<string> lines, string draftId, string? eventNumber, IReadOnlyList<string> setCodes,
                                      DateTimeOffset startedAt, JsonObject? table)
    {
        var picks = new List<DraftPick>();
        string? packName = null;
        (int Pack, int Pick)? at = null;
        List<string> options = [], picked = [];
        void Close()
        {
            if (at is { } p && options.Count > 0) picks.Add(new DraftPick(p.Pack, p.Pick, packName, options, picked));
            at = null;
            options = [];
            picked = [];
        }
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (PackRx().Match(line) is { Success: true } pack) { Close(); packName = pack.Groups["name"].Value; continue; }
            if (PickRx().Match(line) is { Success: true } pick)
            {
                Close();
                // MTGO's pick numbers are wrong (2026-12 files: 1, 2, 2, 2 … 3, 3 within a pack); its pack numbers and the
                // order are right, so a pick is numbered by its place in its pack
                var packNo = int.Parse(pick.Groups["pack"].Value, CultureInfo.InvariantCulture);
                at = (packNo, picks.Count(p => p.Pack == packNo) + 1);
                continue;
            }
            if (at is null) continue;
            if (line.StartsWith("--> ", StringComparison.Ordinal)) { var card = line[4..].Trim(); options.Add(card); picked.Add(card); }
            else if (line.StartsWith("    ", StringComparison.Ordinal) && line.Trim().Length > 0) options.Add(line.Trim());
            else if (line.Length == 0 || line.StartsWith("Picked:", StringComparison.Ordinal)) { }
            else Close();
        }
        Close();

        // Complete: packs 1…n, each with as many picks as its first pick had cards, one card fewer each pick (a pick
        // missing from the file shows as a jump)
        var complete = picks.Count > 0
            && picks.Select(p => p.Pack).Distinct().Order().SequenceEqual(Enumerable.Range(1, picks.Max(p => p.Pack)))
            && picks.GroupBy(p => p.Pack).All(g =>
            {
                var list = g.ToList();
                return list.Count == list[0].Options.Count
                    && list.Select((p, i) => p.Options.Count == list[0].Options.Count - i).All(ok => ok);
            });

        return new DraftRecord
        {
            Source = "mtgo",
            DraftId = draftId,
            EventNumber = eventNumber,
            SetCodes = setCodes,
            StartedAt = startedAt,
            Seat = table?["seat"]?.GetValue<int>(),
            Seats = table?["seats"]?.GetValue<int>(),
            Picks = picks,
            Complete = complete,
        };
    }

    [GeneratedRegex(@"^Time:\s*.*?(?<h>\d{1,2}):(?<min>\d{2}):(?<s>\d{2})\s*$")] private static partial Regex TimeRx();

    /// <summary>
    /// When the draft started: the file name's date (always yyyy.M.d) and the header's time of day (its date follows the
    /// PC's regional format, so it isn't read), in the PC's zone. Without a time: the date's midnight.
    /// </summary>
    internal static DateTimeOffset StartedAt(DraftFile file, IReadOnlyList<string> lines, TimeZoneInfo zone)
    {
        var time = lines.Take(5).Select(l => TimeRx().Match(l.TrimEnd('\r'))).FirstOrDefault(m => m.Success) is { } m
            ? new TimeOnly(int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["min"].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture))
            : TimeOnly.MinValue;
        var local = file.Date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.")] private static partial Regex Jwt();
    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}")] private static partial Regex Email();

    /// <summary>My screen name outside a card line (a card may share a word with it), a token, or an e-mail address.</summary>
    internal static string? Leak(string entry, string screenName)
    {
        var text = JsonNode.Parse(entry)!["text"]!.GetValue<string>();
        var cardLine = text.StartsWith("    ", StringComparison.Ordinal) || text.StartsWith("--> ", StringComparison.Ordinal) || text.StartsWith("Picked:", StringComparison.Ordinal);
        if (!cardLine && screenName.Length >= 2 && Regex.IsMatch(text, $@"(?<![\w]){Regex.Escape(screenName)}(?![\w])", RegexOptions.IgnoreCase))
            return "a player name";
        if (Jwt().IsMatch(text)) return "a token";
        if (Email().IsMatch(text)) return "an e-mail address";
        return null;
    }
}
