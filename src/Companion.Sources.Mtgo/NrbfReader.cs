using System.Text;

namespace Companion.Sources.Mtgo;

/// <summary>An object read from an NRBF stream: its .NET class name and its members (primitives, strings, arrays, objects).</summary>
public sealed class NrbfObject(string className)
{
    public string ClassName { get; } = className;
    public Dictionary<string, object?> Members { get; } = [];

    public object? this[string member] => Members.GetValueOrDefault(member);

    /// <summary>A member as a .NET enum value (stored as an object with one <c>value__</c> member), or a plain int.</summary>
    public int? Int(string member) => this[member] switch
    {
        int i => i,
        NrbfObject { Members.Count: 1 } e when e["value__"] is int v => v,
        _ => null,
    };

    public string? Str(string member) => this[member] as string;

    /// <summary>A <c>List&lt;T&gt;</c> member: its first <c>_size</c> items.</summary>
    public IReadOnlyList<object?> List(string member) => (this[member] as NrbfObject)?.Items() ?? [];

    /// <summary>This object as a <c>List&lt;T&gt;</c>: its first <c>_size</c> items (empty when it isn't one).</summary>
    public IReadOnlyList<object?> Items() =>
        this["_items"] is object?[] items && this["_size"] is int size ? items.Take(size).ToList() : [];

    public override string ToString() => ClassName;
}

/// <summary>
/// A minimal, read-only reader of .NET BinaryFormatter output (MS-NRBF), enough for MTGO's <c>mtgo_game_history</c>
/// (architecture §7.3). It never instantiates a type and never runs code: every class becomes an
/// <see cref="NrbfObject"/> of names and values, so a hostile file can at worst fail to parse.
/// References are resolved after the whole stream is read.
/// </summary>
public sealed class NrbfReader
{
    private readonly byte[] _b;
    private int _i;
    private readonly Dictionary<int, object?> _objects = [];
    private readonly Dictionary<int, (string Name, string[] Members, (byte Type, object? Extra)[] Types)> _classes = [];

    private sealed record Ref(int Id);
    private sealed class End : Exception;

    private NrbfReader(byte[] bytes) => _b = bytes;

    /// <summary>The stream's root object (references resolved). Throws <see cref="InvalidDataException"/> on a malformed stream.</summary>
    public static object? Read(byte[] bytes)
    {
        var r = new NrbfReader(bytes);
        object? root = null;
        try
        {
            while (r._i < r._b.Length)
            {
                var record = r.Record();
                root ??= record;
            }
        }
        catch (End) { }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException or KeyNotFoundException or DecoderFallbackException)
        {
            throw new InvalidDataException($"malformed NRBF at byte {r._i}", e);
        }
        return r.ResolveAll(root);
    }

    private object? Record()
    {
        var type = U8();
        switch (type)
        {
            case 0: _i += 16; return null;                                   // SerializationHeader
            case 12: I32(); Str(); return Record();                         // BinaryLibrary, then the record it precedes
            case 4 or 5:                                                    // SystemClassWithMembersAndTypes / ClassWithMembersAndTypes
            {
                var (id, name, members) = ClassInfo();
                var types = MemberTypes(members.Length);
                if (type == 5) I32();                                       // library id
                _classes[id] = (name, members, types);
                return Members(id, name, members, types);
            }
            case 1:                                                         // ClassWithId: same shape as an earlier class
            {
                var id = I32();
                var (name, members, types) = _classes[I32()];
                _classes[id] = (name, members, types);
                return Members(id, name, members, types);
            }
            case 6: { var id = I32(); var s = Str(); _objects[id] = s; return s; }   // BinaryObjectString
            case 9: return new Ref(I32());                                  // MemberReference
            case 10: return null;                                           // ObjectNull
            case 13: return new object?[U8()];                              // ObjectNullMultiple256
            case 14: return new object?[I32()];                             // ObjectNullMultiple
            case 8: return Primitive(U8());                                 // MemberPrimitiveTyped
            case 15:                                                        // ArraySinglePrimitive
            {
                var id = I32(); var n = I32(); var t = U8();
                var arr = new object?[n];
                for (var k = 0; k < n; k++) arr[k] = Primitive(t);
                _objects[id] = arr;
                return arr;
            }
            case 16 or 17:                                                  // ArraySingleObject / ArraySingleString
            {
                var id = I32(); var n = I32();
                var arr = Elements(n, () => Record());
                _objects[id] = arr;
                return arr;
            }
            case 7:                                                         // BinaryArray
            {
                var id = I32(); var kind = U8(); var rank = I32();
                var n = 1;
                for (var k = 0; k < rank; k++) n *= I32();
                if (kind is 3 or 4 or 5) for (var k = 0; k < rank; k++) I32();   // lower bounds
                var (bt, extra) = MemberTypes(1)[0];
                var arr = bt == 0 ? Elements(n, () => Primitive((byte)extra!)) : Elements(n, () => Record());
                _objects[id] = arr;
                return arr;
            }
            case 11: throw new End();                                       // MessageEnd
            default: throw new InvalidDataException($"NRBF record type {type} at byte {_i - 1}");
        }
    }

    /// <summary>n array elements; a null run (ObjectNullMultiple) fills several slots at once.</summary>
    private object?[] Elements(int n, Func<object?> next)
    {
        var arr = new object?[n];
        for (var k = 0; k < n;)
        {
            var v = next();
            if (v is object?[] nulls && nulls.All(x => x is null) && nulls.Length > 0 && v is not string) { k += nulls.Length; continue; }
            arr[k++] = v;
        }
        return arr;
    }

    private NrbfObject Members(int id, string name, string[] members, (byte Type, object? Extra)[] types)
    {
        var o = new NrbfObject(name);
        _objects[id] = o;
        for (var k = 0; k < members.Length; k++)
            o.Members[members[k]] = types[k].Type == 0 ? Primitive((byte)types[k].Extra!) : Record();
        return o;
    }

    private (int Id, string Name, string[] Members) ClassInfo()
    {
        var id = I32(); var name = Str(); var n = I32();
        var members = new string[n];
        for (var k = 0; k < n; k++) members[k] = Str();
        return (id, name, members);
    }

    private (byte Type, object? Extra)[] MemberTypes(int n)
    {
        var types = new byte[n];
        for (var k = 0; k < n; k++) types[k] = U8();
        var result = new (byte, object?)[n];
        for (var k = 0; k < n; k++)
            result[k] = (types[k], types[k] switch
            {
                0 or 7 => U8(),                       // Primitive / PrimitiveArray: the primitive type
                3 => Str(),                           // SystemClass: its name
                4 => (Str(), I32()),                  // Class: name + library id
                _ => null,
            });
        return result;
    }

    private object? Primitive(byte t)
    {
        switch (t)
        {
            case 1: return U8() != 0;
            case 2: return U8();
            case 3: return (char)U8();
            case 5 or 18: return Str();               // Decimal (as text), String
            case 6: { var v = BitConverter.ToDouble(_b, _i); _i += 8; return v; }
            case 7: { var v = BitConverter.ToInt16(_b, _i); _i += 2; return v; }
            case 8: return I32();
            case 9: { var v = BitConverter.ToInt64(_b, _i); _i += 8; return v; }
            case 10: return (sbyte)U8();
            case 11: { var v = BitConverter.ToSingle(_b, _i); _i += 4; return v; }
            case 12: { var v = BitConverter.ToInt64(_b, _i); _i += 8; return TimeSpan.FromTicks(v); }
            case 13:
            {
                // The top two bits are the DateTimeKind; MTGO writes Unspecified (local time, §12.7)
                var v = BitConverter.ToInt64(_b, _i); _i += 8;
                return new DateTime(v & 0x3FFFFFFFFFFFFFFF, DateTimeKind.Unspecified);
            }
            case 14: { var v = BitConverter.ToUInt16(_b, _i); _i += 2; return v; }
            case 15: { var v = BitConverter.ToUInt32(_b, _i); _i += 4; return v; }
            case 16: { var v = BitConverter.ToUInt64(_b, _i); _i += 8; return v; }
            default: throw new InvalidDataException($"NRBF primitive type {t}");
        }
    }

    /// <summary>
    /// Replaces every reference with the object it names, in one pass over the objects read (no recursion: a cyclic
    /// stream can't loop, and a shared object stays one object).
    /// </summary>
    private object? ResolveAll(object? root)
    {
        object? Target(object? v) => v is Ref r ? _objects.GetValueOrDefault(r.Id) : v;
        foreach (var o in _objects.Values.Append(root))
        {
            if (o is NrbfObject obj)
                foreach (var key in obj.Members.Keys.ToList()) obj.Members[key] = Target(obj.Members[key]);
            else if (o is object?[] arr)
                for (var k = 0; k < arr.Length; k++) arr[k] = Target(arr[k]);
        }
        return Target(root);
    }

    private byte U8() => _b[_i++];

    private int I32()
    {
        var v = BitConverter.ToInt32(_b, _i);
        _i += 4;
        return v;
    }

    private string Str()
    {
        int n = 0, shift = 0;
        byte c;
        do { c = U8(); n |= (c & 0x7F) << shift; shift += 7; } while ((c & 0x80) != 0);
        var s = Encoding.UTF8.GetString(_b, _i, n);
        _i += n;
        return s;
    }
}
