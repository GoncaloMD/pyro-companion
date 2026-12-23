using System.Text.Json;
using System.Text.Json.Serialization;

namespace Companion.Contracts;

/// <summary>Source-generated JSON for the contract: snake_case, nulls written (the server expects every key).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(ClientMatchRecord))]
[JsonSerializable(typeof(IReadOnlyList<ClientMatchRecord>))]
[JsonSerializable(typeof(List<ClientMatchRecord>))]
[JsonSerializable(typeof(DraftRecord))]
public sealed partial class ContractJson : JsonSerializerContext
{
    /// <summary>One record, compact (the outbox stores it; the server receives it as is).</summary>
    public static string SerializeOne(ClientMatchRecord record) =>
        JsonSerializer.Serialize(record, Compact.ClientMatchRecord);

    /// <summary>Under the server's cap on one record (256 KiB of its jsonb text, which spaces out every key and value).</summary>
    public const int MaxRecordBytes = 200_000;

    /// <summary>
    /// One record, compact, within <paramref name="maxBytes"/> (UTF-8): game logs are dropped, the last game's first,
    /// until it fits. The match itself is never cut.
    /// </summary>
    public static string SerializeWithin(ClientMatchRecord record, int maxBytes = MaxRecordBytes)
    {
        var json = SerializeOne(record);
        var games = record.Games.ToList();
        for (int i = games.Count - 1; i >= 0 && System.Text.Encoding.UTF8.GetByteCount(json) > maxBytes; i--)
        {
            if (games[i].Log is null) continue;
            games[i] = games[i] with { Log = null };
            json = SerializeOne(record with { Games = games.ToList() });
        }
        return json;
    }

    /// <summary>Records from a file: a JSON array (the CLI's output) or a single record (a fixture).</summary>
    public static List<ClientMatchRecord> DeserializeMany(string json) =>
        json.TrimStart().StartsWith('[')
            ? JsonSerializer.Deserialize(json, Default.ListClientMatchRecord) ?? []
            : JsonSerializer.Deserialize(json, Default.ClientMatchRecord) is { } one ? [one] : [];

    // The same settings as the attribute, unindented
    private static readonly ContractJson Compact = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    });

    public static string Serialize(IReadOnlyList<ClientMatchRecord> records) =>
        JsonSerializer.Serialize(records, Default.IReadOnlyListClientMatchRecord);

    /// <summary>A draft's record as <c>save_event_draft</c> takes it (compact, snake_case).</summary>
    public static string SerializeDraft(DraftRecord record) => JsonSerializer.Serialize(record, Compact.DraftRecord);

    public static ClientMatchRecord? Deserialize(string json) =>
        JsonSerializer.Deserialize(json, Default.ClientMatchRecord);
}
