using System.Text;
using System.Text.RegularExpressions;
using Companion.Contracts;

namespace Companion.Sources.Mtgo;

/// <summary>One line of a game log: MTGO's local time and the text (leading <c>@P</c> markers removed).</summary>
public sealed record LogLine(DateTime Time, string Text);

/// <summary>A game log file read: its match GUID (MTGO's match token) and lines. <see cref="Legacy"/>: the 2023 format, skipped.</summary>
public sealed record GameLogFile(string? Token, IReadOnlyList<LogLine> Lines, bool Legacy);

/// <summary>A game as the log tells it. Card ids are the log's (2 × Scryfall <c>mtgo_id</c>, architecture §9).</summary>
/// <param name="Lines">The game's own lines, from its "chooses to play first" (its play by play, masterplan E6).</param>
public sealed record LogGame(
    int Number, GameResult Result, GameEndReason? EndReason, bool? OnPlay, int Mulligans, int Turns,
    IReadOnlyList<(int CatId, string Name)> OppCards, DateTime Start, DateTime? End, IReadOnlyList<LogLine>? Lines = null);

/// <param name="MatchLine">"X wins the match A-B", from my side: (my wins, my losses); MTGO's own tally (§12.2).</param>
/// <param name="ILostConnection">My last connection loss wasn't followed by a reconnect.</param>
/// <param name="OpponentLeft">The opponent left, timed out or lost the connection for good.</param>
/// <param name="MyCardIds">Log card ids of cards I was seen playing: they pick the deck file (§7.4).</param>
/// <param name="ClockRanOut">Whose match clock ran out ("X has run out of time and has lost the match"): true = mine,
/// false = the opponent's, null = nobody's. MTGO then scores the game in progress for the other player.</param>
/// <param name="Me">My screen name, as the log was read with (local only: game logs name players me / opp).</param>
public sealed record LogMatch(
    string? Token, string? Opponent, IReadOnlyList<LogGame> Games, (int Wins, int Losses)? MatchLine,
    DateTime FirstLine, DateTime LastLine, bool ILostConnection, bool OpponentLeft, IReadOnlySet<int> MyCardIds,
    string? Me = null, bool? ClockRanOut = null);

/// <summary>
/// MTGO's game logs (<c>Match_GameLog_&lt;guid&gt;.dat</c>, architecture §7.2, §12.2): .NET BinaryWriter output, a
/// header of <c>[UInt16 tag][string]</c> items holding the match GUID, then <c>[Int64 ticks][byte][string]</c> records.
/// </summary>
public static partial class MtgoGameLog
{
    /// <summary>Reads a log; a last record still being written is left out (read again next time, §7.5 point 7).</summary>
    public static GameLogFile Read(byte[] b)
    {
        var i = 0;
        string? token = null;
        var legacy = false;
        while (i + 2 < b.Length && b[i] is 1 or 4 && b[i + 1] == 0 && b[i + 2] == 0x24)
        {
            i += 2;
            if (!TryString(b, ref i, out var s)) return new GameLogFile(token, [], legacy);
            if (Guid.TryParse(s, out var g)) token = g.ToString();
            else legacy = true;
        }
        if (legacy || token is null) return new GameLogFile(token, [], Legacy: true);

        var lines = new List<LogLine>();
        while (i + 9 <= b.Length)
        {
            var ticks = BitConverter.ToInt64(b, i);
            var at = i + 9;
            if (!TryString(b, ref at, out var text)) break;
            i = at;
            lines.Add(new LogLine(new DateTime(ticks & 0x3FFFFFFFFFFFFFFF, DateTimeKind.Unspecified), StripMarkers(text)));
        }
        return new GameLogFile(token, lines, Legacy: false);
    }

    /// <summary>The GUID from a file name (<c>Match_GameLog_&lt;guid&gt;.dat</c>), or null.</summary>
    public static string? TokenOf(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return name.StartsWith("Match_GameLog_", StringComparison.Ordinal) && Guid.TryParse(name["Match_GameLog_".Length..], out var g) ? g.ToString() : null;
    }

    private static bool TryString(byte[] b, ref int i, out string text)
    {
        text = "";
        int n = 0, shift = 0, k = i;
        while (true)
        {
            if (k >= b.Length || shift > 28) return false;
            var c = b[k++];
            n |= (c & 0x7F) << shift;
            shift += 7;
            if ((c & 0x80) == 0) break;
        }
        if (n < 0 || k + n > b.Length) return false;
        text = Encoding.UTF8.GetString(b, k, n);
        i = k + n;
        return true;
    }

    private static string StripMarkers(string s)
    {
        while (s.StartsWith("@P", StringComparison.Ordinal)) s = s[2..];
        return s;
    }

    // ---- the match ------------------------------------------------------------------------------------------

    [GeneratedRegex(@"^(?<x>.+?) (?:rolled a \d+|joined the game)\.$")] private static partial Regex Joined();
    [GeneratedRegex(@"^(?<x>.+?) chooses to (?<not>not )?play first\.$")] private static partial Regex Chooses();
    [GeneratedRegex(@"^Turn (?<n>\d+): (?<x>.+?)(?: - Extra Turn)?$")] private static partial Regex Turn();
    [GeneratedRegex(@"begins the game with (?<n>\w+) cards? in hand")] private static partial Regex Hand();
    [GeneratedRegex(@"^(?<x>.+?) wins the match (?<a>\d+)-(?<b>\d+)$")] private static partial Regex MatchWin();
    [GeneratedRegex(@"@\[(?<name>.*?)@:(?<id>\d+),\d+:@\]")] private static partial Regex CardRef();
    [GeneratedRegex(@"^(?<x>.+?) (?:plays|casts) @\[")] private static partial Regex PlaysOrCasts();

    [GeneratedRegex(@"^(?<x>.+) has run out of time and has lost the match\.$")] private static partial Regex ClockOut();

    private static readonly (Regex Rx, bool SubjectWins, GameEndReason Reason, bool LeftOrTimeout)[] Ends =
    [
        (new(@"^(?<x>.+) wins the game\.$"), true, GameEndReason.Game, false),
        (new(@"^(?<x>.+) loses the game\.$"), false, GameEndReason.Game, false),
        (new(@"^(?<x>.+) has conceded from the game\.$"), false, GameEndReason.Concede, false),
        (new(@"^(?<x>.+) has lost the game due to inaction\.$"), false, GameEndReason.Timeout, true),
        (new(@"^(?<x>.+) has lost the game due to disconnection time out\.$"), false, GameEndReason.Disconnect, true),
        (new(@"^(?<x>.+) has run out of time and has lost the match\.$"), false, GameEndReason.Timeout, false),
        (new(@"^(?<x>.+) loses because of .+\.$"), false, GameEndReason.Game, false),
    ];

    private static readonly Dictionary<string, int> Numbers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7,
    };

    /// <summary>The players named in a log (roll / join lines), in order.</summary>
    public static IReadOnlyList<string> Players(GameLogFile log)
    {
        var players = new List<string>();
        foreach (var l in log.Lines)
            if (Joined().Match(l.Text) is { Success: true } m && !players.Contains(m.Groups["x"].Value)) players.Add(m.Groups["x"].Value);
        return players;
    }

    private sealed class Game
    {
        public required int Number;
        public required DateTime Start;
        public GameResult Result = GameResult.Unknown;
        public GameEndReason? Reason;
        public bool? OnPlay;
        public int Mulligans, Turns;
        public DateTime? End;
        public readonly List<(int, string)> Opp = [];
        public readonly HashSet<int> OppIds = [];
        public readonly List<LogLine> Lines = [];
    }

    /// <summary>
    /// The match from my side (<paramref name="me"/> = my screen name; null when I'm not in this log). A game starts at
    /// "X chooses to (not) play first", but only once the current game has a result: after a reconnect MTGO repeats
    /// that line for the same game (§12.7). A server restart draws the game and a new one follows.
    /// </summary>
    public static LogMatch? Parse(GameLogFile log, string me)
    {
        var players = Players(log);
        if (!players.Contains(me) || log.Lines.Count == 0) return null;
        var opponent = players.FirstOrDefault(p => p != me);
        var games = new List<Game>();
        Game? cur = null;
        (int, int)? matchLine = null;
        bool lostConnection = false, opponentLeft = false;
        bool? clockRanOut = null;
        var mine = new HashSet<int>();

        foreach (var line in log.Lines)
        {
            var (time, text) = line;
            if (Chooses().Match(text) is { Success: true } c)
            {
                if (cur is null || cur.Result != GameResult.Unknown)
                    games.Add(cur = new Game { Number = games.Count + 1, Start = time });
                cur.Lines.Add(line);
                cur.OnPlay ??= (c.Groups["x"].Value == me) != c.Groups["not"].Success;
                lostConnection = false;   // the match went on
                continue;
            }
            if (Joined().Match(text) is { Success: true } j && j.Groups["x"].Value == me) lostConnection = false;
            if (MatchWin().Match(text) is { Success: true } mw)
            {
                int a = int.Parse(mw.Groups["a"].Value), b = int.Parse(mw.Groups["b"].Value);
                matchLine = mw.Groups["x"].Value == me ? (a, b) : (b, a);
                continue;
            }
            if (ClockOut().Match(text) is { Success: true } co) clockRanOut = co.Groups["x"].Value == me;
            if (text.StartsWith(me + " has lost connection to the game", StringComparison.Ordinal)) lostConnection = true;
            if (opponent is not null && cur is { Result: GameResult.Unknown } && (text == $"{opponent} has left the game." || text == $"{opponent} has lost connection to the game.")) opponentLeft = true;
            // Only cards a player plays or casts are theirs ("X is being attacked by @[…]" names the other side's card)
            if (PlaysOrCasts().Match(text) is { Success: true } pc && CardRef().Match(text, pc.Length - 2) is { Success: true } card)
            {
                var id = int.Parse(card.Groups["id"].Value);
                var who = pc.Groups["x"].Value;
                if (who == me) mine.Add(id);
                else if (cur is not null && who == opponent && cur.OppIds.Add(id)) cur.Opp.Add((id, card.Groups["name"].Value));
            }
            if (cur is null) continue;
            if (cur.Result == GameResult.Unknown) cur.Lines.Add(line);   // up to its end line

            if (Turn().Match(text) is { Success: true } t)
            {
                var n = int.Parse(t.Groups["n"].Value);
                cur.Turns = Math.Max(cur.Turns, n);
                if (n == 1) cur.OnPlay ??= t.Groups["x"].Value == me;
                continue;
            }
            if (text.StartsWith(me + " ", StringComparison.Ordinal) && Hand().Match(text) is { Success: true } h && Numbers.TryGetValue(h.Groups["n"].Value, out var size))
                cur.Mulligans = Math.Max(0, 7 - size);
            if (text.Contains("game will draw", StringComparison.OrdinalIgnoreCase) && cur.Result == GameResult.Unknown)
            {
                (cur.Result, cur.Reason, cur.End) = (GameResult.Draw, GameEndReason.Draw, time);
                continue;
            }
            if (cur.Result != GameResult.Unknown) continue;
            foreach (var (rx, subjectWins, reason, leftOrTimeout) in Ends)
            {
                if (rx.Match(text) is not { Success: true } e) continue;
                var isMe = e.Groups["x"].Value == me;
                cur.Result = subjectWins == isMe ? GameResult.Win : GameResult.Loss;
                (cur.Reason, cur.End) = (reason, time);
                if (leftOrTimeout && !isMe) opponentLeft = true;
                break;
            }
        }

        return new LogMatch(
            log.Token, opponent,
            [.. games.Select(g => new LogGame(g.Number, g.Result, g.Reason, g.OnPlay, g.Mulligans, g.Turns, g.Opp, g.Start, g.End, g.Lines))],
            matchLine, log.Lines[0].Time, log.Lines[^1].Time, lostConnection, opponentLeft, mine, me, clockRanOut);
    }

    /// <summary>
    /// My screen name, guessed from the logs (the player in most of them, as spike 2 did: 912 of 923 files). Needs a few
    /// logs to be sure; kept on this machine only.
    /// </summary>
    public static string? GuessMe(IEnumerable<GameLogFile> logs, int minLogs = 3)
    {
        var counts = new Dictionary<string, int>();
        var total = 0;
        foreach (var log in logs.Where(l => !l.Legacy))
        {
            total++;
            foreach (var p in Players(log)) counts[p] = counts.GetValueOrDefault(p) + 1;
        }
        if (total < minLogs || counts.Count == 0) return null;
        var best = counts.MaxBy(kv => kv.Value);
        return best.Value * 2 > total ? best.Key : null;   // in more than half of them
    }
}
