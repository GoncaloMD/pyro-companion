using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Companion.Contracts;

/// <summary>
/// The first line of a game recording (masterplan E8, ledger docs/game-recording-plan.md §4): what the file holds and
/// how it was made. Everything after it is the client's own entries, one per line.
/// </summary>
public sealed record GameStreamHeader
{
    /// <summary><c>arena-entries</c> or <c>mtgo-entries</c>: the entry layout, read by that source's replay.</summary>
    public required string Format { get; init; }
    /// <summary>Raised only when the entries or the allow-list change; every version ever written stays readable.</summary>
    public required int FormatVersion { get; init; }
    /// <summary>The recording's own id, made when recording starts (UUID v7, time-ordered): the key everywhere.</summary>
    public required Guid RecordingId { get; init; }
    /// <summary><c>arena</c> | <c>mtgo</c>.</summary>
    public required string Source { get; init; }
    public required string ExternalMatchId { get; init; }
    public string? ExternalEventId { get; init; }
    public string? EventName { get; init; }
    /// <summary>The companion that recorded it (not the one that reads it later).</summary>
    public required string ClientVersion { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>The match was seen from its start to its end (false: a match that never finished, or was cut).</summary>
    public required bool Complete { get; init; }
    public required int AllowListVersion { get; init; }
    public required int ScrubVersion { get; init; }
    /// <summary>Entries inside the match's window that the allow-list left out, by kind: a new kind shows up here.</summary>
    public Dictionary<string, int> Excluded { get; init; } = [];
    public int Entries { get; init; }
    /// <summary>
    /// What the companion knew before the first entry and the entries can't repeat (Arena: the event's course, listed
    /// at login, maybe sessions earlier). Made by the companion, never by the client; the replay starts from it.
    /// </summary>
    public JsonObject? Context { get; init; }
}

/// <summary>A match's recording: its header and its entries (each one JSON line, as its source writes them).</summary>
/// <param name="Withheld">Set when the scrub's guard found something private: nothing is kept, and this says what kind (never the value).</param>
public sealed record GameStream(GameStreamHeader Header, IReadOnlyList<string> Entries, string? Withheld = null);

/// <summary>
/// A recording on disk: UTF-8 JSON lines (header, then entries), Brotli at its smallest (quality 11, 16 MB window).
/// Measured 2026-12-06 on 11 real Arena matches: median ~50 KB, the same as xz's best, and built into .NET. Files are
/// written once and never changed (plan P4).
/// </summary>
public static class GameStreamFile
{
    public const string Codec = "br";

    public static string FileName(GameStreamHeader h) => $"{h.RecordingId}.s{h.FormatVersion}.jsonl.{Codec}";

    public static byte[] Write(GameStream stream)
    {
        var text = new StringBuilder();
        text.Append(JsonSerializer.Serialize(stream.Header with { Entries = stream.Entries.Count }, GameStreamJson.Default.GameStreamHeader)).Append('\n');
        foreach (var e in stream.Entries) text.Append(e).Append('\n');
        var raw = Encoding.UTF8.GetBytes(text.ToString());
        var packed = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
        if (!BrotliEncoder.TryCompress(raw, packed, out var written, quality: 11, window: 24))
            throw new InvalidOperationException("Brotli couldn't compress the recording");
        return packed[..written];
    }

    public static GameStream Read(byte[] file)
    {
        using var reader = Open(file);
        var header = ParseHeader(reader.ReadLine());
        var entries = new List<string>();
        while (reader.ReadLine() is { } line)
            if (line.Length > 0) entries.Add(line);
        return new GameStream(header, entries);
    }

    /// <summary>The header alone (rebuilding the archive's index from its files).</summary>
    public static GameStreamHeader ReadHeader(byte[] file)
    {
        using var reader = Open(file);
        return ParseHeader(reader.ReadLine());
    }

    private static StreamReader Open(byte[] file) =>
        new(new BrotliStream(new MemoryStream(file), CompressionMode.Decompress), Encoding.UTF8);

    private static GameStreamHeader ParseHeader(string? line) =>
        (line is null ? null : JsonSerializer.Deserialize(line, GameStreamJson.Default.GameStreamHeader))
        ?? throw new InvalidDataException("not a game recording: no header");
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = false)]
[JsonSerializable(typeof(GameStreamHeader))]
internal sealed partial class GameStreamJson : JsonSerializerContext;
