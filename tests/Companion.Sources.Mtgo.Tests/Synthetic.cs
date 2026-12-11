using System.Text;

namespace Companion.Sources.Mtgo.Tests;

/// <summary>Writes a game log the way MTGO does (§12.2): two GUID header items, then [ticks][0][string] records.</summary>
internal sealed class LogBuilder(string token = "c47f489e-7e72-41ce-a0cd-f6af5aedd5bf")
{
    private readonly List<(DateTime Time, string Text)> _lines = [];
    public DateTime Clock { get; set; } = new(2026, 11, 26, 15, 20, 19);
    public string Token => token;

    public LogBuilder Line(string text, int seconds = 5)
    {
        _lines.Add((Clock, text));
        Clock = Clock.AddSeconds(seconds);
        return this;
    }

    /// <summary>A whole game: the choice, the keeps, a land each, then the end line.</summary>
    public LogBuilder Game(string chooser, bool play, string end, string me = "Me", string opp = "Opp", string myHand = "seven", int turns = 3)
    {
        Line($"@P{chooser} chooses to {(play ? "" : "not ")}play first.");
        Line($"@P{me} begins the game with {myHand} cards in hand.");
        Line($"@P{opp} begins the game with seven cards in hand.");
        for (var t = 1; t <= turns; t++)
        {
            Line($"Turn {t}: {me}");
            Line($"@P{me} plays @[Island@:204784,{t}:@].");
            Line($"Turn {t}: {opp}");
            Line($"@P{opp} casts @[Lightning Bolt@:{2 * 97000},{100 + t}:@].");
            Line($"@P{me} is being attacked by @[Goblin Guide@:{2 * 98000},{200 + t}:@]");
        }
        return Line(end);
    }

    public LogBuilder Start(string me = "Me", string opp = "Opp") =>
        Line($"@P{me} rolled a 4.").Line($"@P{opp} rolled a 2.").Line($"@P@P{me} joined the game.").Line($"@P@P{opp} joined the game.");

    public byte[] Bytes(int truncate = 0)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write((ushort)1); w.Write(token);
        w.Write((ushort)4); w.Write(token);
        foreach (var (time, text) in _lines)
        {
            w.Write(time.Ticks);
            w.Write((byte)0);
            w.Write(text);
        }
        var bytes = ms.ToArray();
        return bytes[..^truncate];
    }
}

/// <summary>An object for <see cref="NrbfWriter"/>: a class name and its members (int, DateTime, string, Obj, int[] / Obj[] as List&lt;T&gt;).</summary>
internal sealed record Obj(string Class, params (string Name, object? Value)[] Members);

/// <summary>A minimal MS-NRBF writer: enough to give the reader a history file in the shape MTGO writes.</summary>
internal sealed class NrbfWriter
{
    private readonly BinaryWriter _w;
    private readonly MemoryStream _ms = new();
    private readonly Dictionary<string, int> _classes = [];
    private int _next = 1;

    private NrbfWriter() => _w = new BinaryWriter(_ms, Encoding.UTF8);

    /// <summary>A stream whose root is a <c>List&lt;object&gt;</c> of <paramref name="items"/>.</summary>
    public static byte[] Write(IEnumerable<Obj> items)
    {
        var n = new NrbfWriter();
        n._w.Write((byte)0); n._w.Write(1); n._w.Write(-1); n._w.Write(1); n._w.Write(0);
        n._w.Write((byte)12); n._w.Write(99); n._w.Write("MTGO.Data, Version=1.0");
        n.Value(items.ToArray());
        n._w.Write((byte)11);
        return n._ms.ToArray();
    }

    private void Value(object? v)
    {
        switch (v)
        {
            case null: _w.Write((byte)10); break;
            case string s: _w.Write((byte)6); _w.Write(_next++); _w.Write(s); break;
            case Obj o: Class(o); break;
            case int[] ints:
                List("System.Collections.Generic.List`1[[System.Int32]]", () =>
                {
                    _w.Write((byte)15); _w.Write(_next++); _w.Write(ints.Length); _w.Write((byte)8);
                    foreach (var i in ints) _w.Write(i);
                }, ints.Length);
                break;
            case Obj[] objs:
                List("System.Collections.Generic.List`1[[MTGO.HistoricalItem]]", () =>
                {
                    _w.Write((byte)16); _w.Write(_next++); _w.Write(objs.Length + 2);
                    foreach (var o in objs) Value(o);
                    _w.Write((byte)13); _w.Write((byte)2);   // two empty slots past _size
                }, objs.Length);
                break;
            default: throw new ArgumentException($"can't write {v.GetType()}");
        }
    }

    private void List(string name, Action items, int size)
    {
        _w.Write((byte)4); _w.Write(_next++); _w.Write(name); _w.Write(3);
        _w.Write("_items"); _w.Write("_size"); _w.Write("_version");
        _w.Write((byte)2); _w.Write((byte)0); _w.Write((byte)0);
        _w.Write((byte)8); _w.Write((byte)8);
        items();
        _w.Write(size); _w.Write(0);
    }

    private void Class(Obj o)
    {
        var id = _next++;
        if (_classes.TryGetValue(o.Class, out var shape))
        {
            _w.Write((byte)1); _w.Write(id); _w.Write(shape);
        }
        else
        {
            _classes[o.Class] = id;
            _w.Write((byte)5); _w.Write(id); _w.Write(o.Class); _w.Write(o.Members.Length);
            foreach (var (name, _) in o.Members) _w.Write(name);
            foreach (var (_, v) in o.Members) _w.Write((byte)(v is int or DateTime ? 0 : v is string ? 1 : 2));
            foreach (var (_, v) in o.Members) if (v is int or DateTime) _w.Write((byte)(v is int ? 8 : 13));
            _w.Write(99);
        }
        foreach (var (_, v) in o.Members)
        {
            if (v is int i) _w.Write(i);
            else if (v is DateTime t) _w.Write(t.Ticks);
            else Value(v);
        }
    }

    public static Obj Structure(string code, string name) =>
        new("MTGO.SerializableGameStructure", ("Description", name), ("GameStructureCd", code));

    public static Obj Match(int id, DateTime start, int wins, int losses, int games, string description = "Play up to 5 rounds", string code = "CSTANDARD", int round = 0, int level = 1) =>
        new("MTGO.HistoricalMatch",
            ("Id", id), ("Round", round), ("StartTime", start), ("GameWins", wins), ("GameLosses", losses),
            ("Description", description), ("OrganizationLevel", level), ("TournamentStructureCode", 0),
            ("GameStructure", Structure(code, code == "CSTANDARD" ? "Standard" : code)),
            ("GameIds", Enumerable.Range(1, games).Select(g => id * 10 + g).ToArray()));

    public static Obj Tournament(int id, string description, string code, DateTime start, params Obj[] matches) =>
        new("MTGO.HistoricalTournament",
            ("Id", id), ("Description", description), ("StartTime", start), ("OrganizationLevel", 2), ("TournamentStructureCode", 11),
            ("GameStructure", Structure(code, code)), ("MatchWins", 0), ("MatchLosses", 0), ("Matches", matches));
}
