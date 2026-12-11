using System.Text.Json.Nodes;

namespace Companion.Core.Upload;

/// <summary>
/// A match the server added on its own (masterplan E3): the tray's "Logged: …" line, with Open / Name it….
/// <paramref name="EventId"/> is the ledger event it went into; <paramref name="OpenPlay"/> picks where Name it… goes.
/// <paramref name="RunKey"/> groups a multi-round run (a league, an event): the tray shows one line for the run,
/// not one per match (null: a single match, e.g. Open Play).
/// </summary>
public sealed record LoggedMatch(long EventId, bool OpenPlay, string? RunKey, string? RunName, string Matchup, int Wins, int Losses, int Draws, string? Special)
{
    /// <summary>"2-1" ("2-1-1" with draws), or the special result ("Bye")</summary>
    public string Score => Special ?? $"{Wins}-{Losses}{(Draws > 0 ? $"-{Draws}" : "")}";

    /// <summary>Read from the record's payload (the outbox's JSON, as the server received it)</summary>
    public static LoggedMatch FromPayload(long eventId, bool openPlay, string payloadJson)
    {
        var p = JsonNode.Parse(payloadJson);
        var kind = p?["event_kind"]?.GetValue<string>();
        var multiRound = !openPlay && kind is "League" or "Tournament" or "Draft" or "Sealed";
        var games = (p?["games"] as JsonArray ?? []).Select(g => g?["result"]?.GetValue<string>()).ToList();
        return new LoggedMatch(
            eventId,
            openPlay,
            multiRound ? $"{eventId}" : null,
            p?["event_name"]?.GetValue<string>(),
            $"{DeckColors.Name(p?["my_deck"]?["colors"]?.GetValue<string>()) ?? "Your deck"} vs {DeckColors.Name(p?["opponent"]?["colors_seen"]?.GetValue<string>()) ?? "unknown"}",
            games.Count(r => r == "Win"),
            games.Count(r => r == "Loss"),
            games.Count(r => r == "Draw"),
            SpecialLabel(p?["special"]?.GetValue<string>(), p?["outcome"]?.GetValue<string>()));
    }

    private static string? SpecialLabel(string? special, string? outcome) => special switch
    {
        null => null,
        "Bye" => "Bye",
        "NoShow" => "No-show",
        "ConcededBeforeGame1" => outcome == "Loss" ? "You conceded" : "Opponent conceded",
        "OpponentLeft" => "Opponent left",
        "SelfDisconnect" => "Disconnected",
        "IntentionalDraw" => "Intentional draw",
        "OpponentTimedOut" => "Opponent timed out",
        "SelfTimedOut" => "You timed out",
        _ => special,
    };
}

/// <summary>A deck's colour name, as the ledger shows it (getColorCombinationName in the webapp's colorCombinations.ts)</summary>
public static class DeckColors
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["W"] = "Mono-White", ["U"] = "Mono-Blue", ["B"] = "Mono-Black", ["R"] = "Mono-Red", ["G"] = "Mono-Green",
        ["WU"] = "Azorius", ["WB"] = "Orzhov", ["WR"] = "Boros", ["WG"] = "Selesnya", ["UB"] = "Dimir",
        ["UR"] = "Izzet", ["UG"] = "Simic", ["BR"] = "Rakdos", ["BG"] = "Golgari", ["RG"] = "Gruul",
        ["WUG"] = "Bant", ["WUB"] = "Esper", ["UBR"] = "Grixis", ["BRG"] = "Jund", ["WRG"] = "Naya",
        ["WBG"] = "Abzan", ["WUR"] = "Jeskai", ["UBG"] = "Sultai", ["WBR"] = "Mardu", ["URG"] = "Temur",
    };

    /// <summary>WUBRG letters (any order, any case) → "Izzet"; "" → "Colorless"; null → null (unknown)</summary>
    public static string? Name(string? letters)
    {
        if (letters is null) return null;
        var sorted = new string("WUBRG".Where(c => letters.Contains(c, StringComparison.OrdinalIgnoreCase)).ToArray());
        return sorted.Length switch
        {
            0 => "Colorless",
            4 => "4c",
            5 => "5c",
            _ => Names[sorted],
        };
    }
}

/// <summary>What the tray shows for the latest logged match: its line, and where Open / Name it… go.</summary>
public sealed record LoggedNotice(string Text, long EventId, bool OpenPlay);

/// <summary>
/// The tray's "Logged: …" line (masterplan E3). A single match: "Logged: Izzet vs Rakdos, 2-1". A multi-round run
/// (league, event) stays one line, its match record so far: "Logged: Competitive Draft, 2-1" — quiet while it runs,
/// never one line per round.
/// </summary>
public sealed class LoggedFeed
{
    private readonly Dictionary<string, (int Won, int Lost, int Drawn)> _runs = [];

    public LoggedNotice? Latest { get; private set; }

    public LoggedNotice Add(LoggedMatch match)
    {
        if (match.RunKey is { } key)
        {
            var (won, lost, drawn) = _runs.GetValueOrDefault(key);
            var result = match.Special switch
            {
                "Bye" or "No-show" or "Opponent conceded" or "Opponent left" or "Opponent timed out" => 1,
                "You conceded" or "Disconnected" or "You timed out" => -1,
                "Intentional draw" => 0,
                _ => Math.Sign(match.Wins - match.Losses),
            };
            _runs[key] = result > 0 ? (won + 1, lost, drawn) : result < 0 ? (won, lost + 1, drawn) : (won, lost, drawn + 1);
            var run = _runs[key];
            var score = $"{run.Won}-{run.Lost}{(run.Drawn > 0 ? $"-{run.Drawn}" : "")}";
            return Latest = new LoggedNotice($"Logged: {match.RunName ?? "Event"}, {score}", match.EventId, match.OpenPlay);
        }
        return Latest = new LoggedNotice($"Logged: {match.Matchup}, {match.Score}", match.EventId, match.OpenPlay);
    }
}
