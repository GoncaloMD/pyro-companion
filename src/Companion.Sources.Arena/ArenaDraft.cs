using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Companion.Contracts;

namespace Companion.Sources.Arena;

/// <summary>One draft message as recorded: its direction, kind, the last time the log showed before it, the body's text.</summary>
public sealed record ArenaDraftEntry(EntryDirection Direction, string Kind, string? Time, string Raw);

/// <summary>
/// Arena drafts (masterplan E7, ledger docs/draft-records-plan.md §1): the packs and picks Arena logs as they happen.
/// <list type="bullet">
/// <item><b>Bots</b> (Quick Draft): <c>BotDraftDraftStatus</c> answers the first pack, each <c>BotDraftDraftPick</c>
/// request carries a pick and its answer the next pack.</item>
/// <item><b>Players</b> (Premier, Traditional): <c>Draft.Notify</c> shows a pack, the <c>EventPlayerDraftMakePick</c>
/// request takes from it. <c>LogBusinessEvents</c> can carry both at once (the pack and its pick).</item>
/// <item><b>Both</b>: <c>DraftCompleteDraft</c> ends it and names the course.</item>
/// </list>
/// Checked on a real Premier Draft (2026-12-26: counted from 1, the first pack shown, no business event). The bots'
/// messages and the business event are as manasight-parser and 17Lands' client read them, not seen by us yet.
/// A recording keeps the messages as Arena wrote them; <see cref="Parse"/> reads the picks from it.
/// </summary>
public static partial class ArenaDraft
{
    public const string Format = "arena-draft";
    /// <summary>v1 (2026-12-26): entries <c>{o, dir, kind, ts, raw}</c>, as a match's; context = the draft's ids and its cards' names.</summary>
    public const int FormatVersion = 1;
    /// <summary>v1: <see cref="Kinds"/>.</summary>
    public const int AllowListVersion = 1;
    /// <summary>v1: values of the keys that name a player (<see cref="PrivateKey"/>).</summary>
    public const int ScrubVersion = 1;

    public const string Notify = "Draft.Notify";
    public const string BusinessEvents = "LogBusinessEvents";

    /// <summary>The draft messages, without the underscores some Arena versions write in them (<c>BotDraft_DraftPick</c>).</summary>
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>
    {
        Notify, "BotDraftDraftStatus", "BotDraftDraftPick", "EventPlayerDraftMakePick", BusinessEvents, "DraftCompleteDraft",
    };

    /// <summary>The recording's key in the archive (a draft has no match id).</summary>
    public static string ExternalId(string draftId) => $"draft-{draftId}";

    // ---- one message ---------------------------------------------------------------------------------------------

    internal enum MessageType { Pack, Pick, PackAndPick, Done }

    /// <param name="DraftId">Drafts against players only.</param>
    /// <param name="Pack">As Arena numbers it (from 0 or from 1: <see cref="Parse"/> works out which).</param>
    internal sealed record Message(MessageType Type, string? DraftId, string? EventName, string? CourseId,
                                   int Pack, int Pick, IReadOnlyList<int> Options, IReadOnlyList<int> Picked);

    /// <summary>What a draft message says; null when it says nothing about a pack, a pick or the end.</summary>
    internal static Message? Read(EntryDirection direction, string kind, JsonElement body)
    {
        var o = Unwrap(body);
        if (o.ValueKind != JsonValueKind.Object) return null;
        var outgoing = direction == EntryDirection.ToServer;
        switch (kind)
        {
            case "BotDraftDraftStatus" or "BotDraftDraftPick" when !outgoing:
                return Str(o, "DraftStatus") == "PickNext" && Str(o, "EventName") is { Length: > 0 } botEvent
                    ? Positioned(MessageType.Pack, null, botEvent, o, "PackNumber", "PickNumber", Ids(o, "DraftPack"), []) : null;
            case "BotDraftDraftPick":
            {
                if (!Prop(o, "PickInfo", out var info)) return null;
                var name = Str(o, "EventName") ?? Str(info, "EventName");
                var ids = Ids(info, "CardIds") is { Count: > 0 } many ? many : Ids(info, "CardId");
                return string.IsNullOrEmpty(name) ? null : Positioned(MessageType.Pick, null, name, info, "PackNumber", "PickNumber", [], ids);
            }
            case Notify:
                return Str(o, "draftId") is { Length: > 0 } notified
                    ? Positioned(MessageType.Pack, notified, null, o, "SelfPack", "SelfPick", Ids(o, "PackCards"), []) : null;
            case "EventPlayerDraftMakePick" when outgoing:
                return Str(o, "DraftId") is { Length: > 0 } picking
                    ? Positioned(MessageType.Pick, picking, Str(o, "EventName"), o, "Pack", "Pick", [], Ids(o, "GrpIds")) : null;
            case BusinessEvents when outgoing:
                return Str(o, "DraftId") is { Length: > 0 } logged
                    ? Positioned(MessageType.PackAndPick, logged, Str(o, "EventId"), o, "PackNumber", "PickNumber", Ids(o, "CardsInPack"), Ids(o, "PickGrpId")) : null;
            case "DraftCompleteDraft":
            {
                // The answer is the course (alone, or under Course); the request only names the event
                var course = Prop(o, "Course", out var c) && c.ValueKind == JsonValueKind.Object ? c : o;
                var name = Str(course, "InternalEventName") ?? Str(course, "EventName");
                return name is null ? null : new Message(MessageType.Done, Str(course, "DraftId"), name, Str(course, "CourseId"), 0, 0, [], []);
            }
            default:
                return null;
        }
    }

    private static Message? Positioned(MessageType type, string? draftId, string? eventName, JsonElement o, string packKey, string pickKey,
                                       IReadOnlyList<int> options, IReadOnlyList<int> picked)
    {
        if (Int(o, packKey) is not { } pack || Int(o, pickKey) is not { } pick) return null;
        if (type == MessageType.Pick ? picked.Count == 0 : options.Count == 0) return null;
        return new Message(type, draftId, string.IsNullOrEmpty(eventName) ? null : eventName, null, pack, pick, options, picked);
    }

    /// <summary>A request's or a payload's own JSON, which Arena writes as a string inside the message.</summary>
    private static JsonElement Unwrap(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return body;
        foreach (var key in new[] { "request", "Payload" })
        {
            if (!Prop(body, key, out var inner)) continue;
            if (inner.ValueKind == JsonValueKind.Object) return inner;
            if (inner.ValueKind != JsonValueKind.String) continue;
            try
            {
                using var doc = JsonDocument.Parse(inner.GetString()!);
                return doc.RootElement.Clone();
            }
            catch (JsonException) { }
        }
        return body;
    }

    // ---- the recording ------------------------------------------------------------------------------------------

    /// <summary>A draft's recording; null while it has no pack with its pick. <paramref name="cards"/> names its cards.</summary>
    internal static GameStream? Build(ArenaOpenDraft draft, ArenaCardDatabase? cards, string clientVersion)
    {
        var ids = Messages(draft.Entries).SelectMany(m => m.Message.Options.Concat(m.Message.Picked)).Distinct().Order();
        var names = new JsonObject();
        foreach (var id in ids)
            if (cards?.Get(id)?.Name is { Length: > 0 } name) names[Key(id)] = name;

        var context = new JsonObject
        {
            ["draft_id"] = draft.Id,
            ["event_name"] = draft.EventName,
            ["course_id"] = draft.CourseId,
            ["started_at"] = draft.StartedAt.ToString("O", CultureInfo.InvariantCulture),
            ["over"] = draft.Over,
            ["cards"] = names,
        };
        var record = Parse(draft.Entries, context, null);
        if (record.Picks.Count == 0) return null;

        var header = new GameStreamHeader
        {
            Format = Format,
            FormatVersion = FormatVersion,
            RecordingId = Guid.CreateVersion7(draft.StartedAt),
            Source = "arena",
            ExternalMatchId = ExternalId(draft.Id),
            ExternalEventId = draft.CourseId,
            EventName = draft.EventName,
            ClientVersion = clientVersion,
            StartedAt = draft.StartedAt,
            Complete = record.Complete,
            AllowListVersion = AllowListVersion,
            ScrubVersion = ScrubVersion,
            Context = context,
        };
        return ArenaRecording.Build(header,
            [.. draft.Entries.Select(e => new ArenaRecording.Entry(e.Direction, e.Kind, e.Time, Scrub(e.Raw)))], []);
    }

    /// <summary>The draft read again from its recording; <paramref name="cards"/> names the cards it couldn't name then.</summary>
    public static DraftRecord Replay(GameStream stream, ArenaCardDatabase? cards = null)
    {
        if (stream.Header.Format != Format || stream.Header.FormatVersion > FormatVersion)
            throw new NotSupportedException($"{stream.Header.Format} v{stream.Header.FormatVersion} isn't an Arena draft recording this version reads");
        var entries = stream.Entries.Select(line =>
        {
            var e = JsonNode.Parse(line)!;
            return new ArenaDraftEntry(e["dir"]!.GetValue<string>() == "in" ? EntryDirection.ToClient : EntryDirection.ToServer,
                e["kind"]!.GetValue<string>(), e["ts"]?.GetValue<string>(), e["raw"]!.GetValue<string>());
        }).ToList();
        return Parse(entries, stream.Header.Context!, cards);
    }

    private static IEnumerable<(string Channel, Message Message)> Messages(IEnumerable<ArenaDraftEntry> entries)
    {
        foreach (var e in entries)
        {
            using var doc = JsonDocument.Parse(e.Raw);
            if (Read(e.Direction, e.Kind, doc.RootElement) is { } m)
                yield return (e.Kind.StartsWith("BotDraft", StringComparison.Ordinal) ? "bot" : e.Kind, m);
        }
    }

    /// <summary>
    /// The picks, in order. Nothing is guessed: a pick whose pack was never shown (the companion started mid-draft) is
    /// left out, a pack whose pick wasn't logged keeps an empty pick, and either leaves the draft incomplete.
    /// </summary>
    internal static DraftRecord Parse(IReadOnlyList<ArenaDraftEntry> entries, JsonObject context, ArenaCardDatabase? cards)
    {
        var messages = Messages(entries).Where(m => m.Message.Type != MessageType.Done).ToList();
        // Arena's messages don't agree on numbering from 0 or 1: each kind that ever says 0 counts from 0
        var first = messages.GroupBy(m => m.Channel).ToDictionary(g => g.Key, g => g.Any(m => m.Message.Pack == 0 || m.Message.Pick == 0) ? 0 : 1);

        var options = new SortedDictionary<(int Pack, int Pick), IReadOnlyList<int>>();
        var picked = new Dictionary<(int Pack, int Pick), IReadOnlyList<int>>();
        foreach (var (channel, m) in messages)
        {
            var at = (m.Pack - first[channel] + 1, m.Pick - first[channel] + 1);
            if (m.Options.Count > 0) options.TryAdd(at, m.Options);
            if (m.Picked.Count > 0) picked[at] = m.Picked;
        }

        var over = context["over"]?.GetValue<bool>() == true;
        var last = options.Count > 0 ? options.Keys.Max() : default;
        var picks = new List<(int Pack, int Pick, IReadOnlyList<int> Options, IReadOnlyList<int> Picked)>();
        foreach (var (at, pack) in options)
        {
            var took = picked.GetValueOrDefault(at) ?? [];
            // A pack of one card leaves no choice, whether or not its pick was logged
            if (took.Count == 0 && pack.Count == 1 && (over || at != last)) took = pack;
            // The pack on screen, not picked from yet
            if (took.Count == 0 && at == last && !over) continue;
            picks.Add((at.Pack, at.Pick, pack, took));
        }

        // Complete: over, packs 1…n, each drained pick by pick from its first (one card a pick, or two)
        var complete = over && picks.Count > 0
            && picks.Select(p => p.Pack).Distinct().SequenceEqual(Enumerable.Range(1, picks[^1].Pack))
            && picks.GroupBy(p => p.Pack).All(g =>
            {
                var list = g.ToList();
                var perPick = list[0].Picked.Count;
                return perPick > 0
                    && list.Select((p, i) => p.Pick == i + 1 && p.Options.Count == list[0].Options.Count - i * perPick
                        && p.Picked.Count == Math.Min(perPick, p.Options.Count)).All(ok => ok)
                    && list[^1].Options.Count == list[^1].Picked.Count;
            });

        var names = context["cards"]?.AsObject();
        string Name(int id) => names?[Key(id)]?.GetValue<string>() ?? cards?.Get(id)?.Name ?? $"Arena card {Key(id)}";
        var eventName = context["event_name"]?.GetValue<string>();
        var set = SetOf(eventName);
        return new DraftRecord
        {
            Source = "arena",
            DraftId = context["draft_id"]!.GetValue<string>(),
            EventNumber = context["course_id"]?.GetValue<string>(),
            SetCodes = set is null || picks.Count == 0 ? [] : [.. Enumerable.Repeat(set, picks[^1].Pack)],
            StartedAt = DateTimeOffset.Parse(context["started_at"]!.GetValue<string>(), CultureInfo.InvariantCulture),
            Picks = [.. picks.Select(p => new DraftPick(p.Pack, p.Pick, null, [.. p.Options.Select(Name)], [.. p.Picked.Select(Name)]))],
            Complete = complete,
        };
    }

    [GeneratedRegex(@"Draft_(?<set>[A-Z0-9]{3,4})_\d{8}")] private static partial Regex SetRx();

    /// <summary>The set an event drafts, from its name (<c>PremierDraft_SOS_20260421</c>); null for a cube or another name.</summary>
    internal static string? SetOf(string? eventName) =>
        eventName is not null && SetRx().Match(eventName) is { Success: true } m ? m.Groups["set"].Value : null;

    // ---- the scrub -----------------------------------------------------------------------------------------------

    [GeneratedRegex(@"^(player|user|account|persona|client|session)_?id$|^(player|screen|display|user)_?name$", RegexOptions.IgnoreCase)]
    private static partial Regex PrivateKey();

    /// <summary>
    /// The values of keys that name a player → <c>me</c>, inside JSON written as a string too. A message without any
    /// keeps its text exactly.
    /// </summary>
    internal static string Scrub(string raw)
    {
        var node = JsonNode.Parse(raw);
        return Clean(node) ? node!.ToJsonString() : raw;
    }

    private static bool Clean(JsonNode? node)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o.ToList())
                {
                    if (value is JsonValue v)
                    {
                        if (PrivateKey().IsMatch(key)) { o[key] = "me"; changed = true; }
                        else if (v.TryGetValue<string>(out var text) && text.StartsWith('{'))
                        {
                            JsonNode? inner;
                            try { inner = JsonNode.Parse(text); } catch (JsonException) { continue; }
                            if (Clean(inner)) { o[key] = inner!.ToJsonString(); changed = true; }
                        }
                    }
                    else changed |= Clean(value);
                }
                break;
            case JsonArray a:
                foreach (var item in a) changed |= Clean(item);
                break;
        }
        return changed;
    }

    // ---- JSON ----------------------------------------------------------------------------------------------------

    private static string Key(int id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>A property whatever its case (Arena mixes <c>draftId</c> and <c>DraftId</c>).</summary>
    private static bool Prop(JsonElement o, string name, out JsonElement value)
    {
        if (o.TryGetProperty(name, out value)) return true;
        foreach (var p in o.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        return false;
    }

    private static string? Str(JsonElement o, string name) =>
        Prop(o, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement o, string name) => Prop(o, name, out var v) ? Number(v) : null;

    private static int? Number(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetInt32(out var n) => n,
        JsonValueKind.String when int.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };

    /// <summary>Card ids: a list (numbers or text), one id, or ids in one text with commas. 0 is Arena's "no card".</summary>
    private static IReadOnlyList<int> Ids(JsonElement o, string name)
    {
        if (!Prop(o, name, out var v)) return [];
        IEnumerable<int?> ids = v.ValueKind switch
        {
            JsonValueKind.Array => v.EnumerateArray().Select(Number),
            JsonValueKind.String => v.GetString()!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null),
            _ => [Number(v)],
        };
        return [.. ids.OfType<int>().Where(id => id > 0)];
    }
}
