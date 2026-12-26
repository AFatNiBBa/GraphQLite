using System.Buffers;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GraphQLite.NodeJs;

/// <summary>
/// A copy of the encoded parameters of an operation, which gives it back when it ends: they may take some MB, and a new
/// array of that size each time would keep the GC busy.
/// </summary>
internal sealed class Message(ReadOnlySpan<byte> bytes) : IDisposable
{
    public byte[] Data { get; private set; } = Copy(bytes);

    private static byte[] Copy(ReadOnlySpan<byte> bytes)
    {
        var data = ArrayPool<byte>.Shared.Rent(bytes.Length);
        bytes.CopyTo(data);
        return data;
    }

    public void Dispose()
    {
        var data = Data;
        Data = [];
        if (data.Length > 0) ArrayPool<byte>.Shared.Return(data);
    }
}

/// <summary>
/// Decodes the parameters written by index.js: <c>[value bytes]</c> (int32), the values, then the UTF-16 characters of
/// all their strings.
/// </summary>
internal struct ParamReader
{
    // same numbers in index.js
    private const byte Null = 0, True = 1, False = 2, Int32 = 3, Int64 = 4, Float = 5, Str = 6, List = 8, Map = 9, Instant = 13;
    private const long EpochTicks = 621_355_968_000_000_000;

    /// <summary>Lists shorter than this are read at once.</summary>
    private const int MinLazy = 64;

    private const int MaxShapes = 32;

    private readonly byte[] _data;
    private readonly int _chars;
    private int _pos, _char;
    /// <summary>Lists of names met so far. The elements of a list passed as a parameter have their own.</summary>
    private List<string[]> _shapes = [];

    private ParamReader(byte[] data, int pos, int firstChar)
    {
        _data = data;
        _chars = 4 + Unsafe.ReadUnaligned<int>(ref data[0]);
        _pos = pos;
        _char = firstChar;
    }

    public static Dictionary<string, object?>? Read(Message? message)
    {
        if (message is null) return null;
        var data = message.Data;
        var r = new ParamReader(data, 4, 0);
        int count = r.Raw<int>();
        var res = new Dictionary<string, object?>(count);
        for (int i = 0; i < count; i++)
        {
            string name = r.String();
            res[name] = r.Parameter();
        }
        return res;
    }

    private object Parameter()
    {
        if (_data[_pos] != List) return Value();
        _pos++;
        int count = Raw<int>(), bytes = Raw<int>(), chars = Raw<int>();
        var rows = new Rows(_data, _pos, _char, count);
        _pos += bytes;
        _char += chars;
        // converted while the query runs, when it can read them in a stream: the rows do not pile up in memory
        return count >= MinLazy ? rows : GraphQLite.Value.FromList(rows);
    }

    private sealed class Rows(byte[] data, int pos, int firstChar, int count) : IEnumerable<Value>
    {
        public IEnumerator<Value> GetEnumerator()
        {
            var r = new ParamReader(data, pos, firstChar);
            for (int i = 0; i < count; i++) yield return r.Value();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private T Raw<T>() where T : unmanaged
    {
        var v = Unsafe.ReadUnaligned<T>(ref _data[_pos]);
        _pos += Unsafe.SizeOf<T>();
        return v;
    }

    private string String()
    {
        int length = Raw<int>();
        var s = new string(MemoryMarshal.Cast<byte, char>(_data.AsSpan(_chars + 2 * _char, 2 * length)));
        _char += length;
        return s;
    }

    private Value Value()
    {
        byte tag = _data[_pos++];
        switch (tag)
        {
            case Null: return GraphQLite.Value.Null;
            case True: return GraphQLite.Value.True;
            case False: return GraphQLite.Value.False;
            case Int32: return GraphQLite.Value.FromInt(Raw<int>());
            case Int64: return GraphQLite.Value.FromInt(Raw<long>());
            case Float: return GraphQLite.Value.FromFloat(Raw<double>());
            case Str: return GraphQLite.Value.FromString(String());
            case Instant: return GraphQLite.Value.FromZonedUtc(EpochTicks + (long)Raw<double>() * TimeSpan.TicksPerMillisecond, ZoneInfo.FromOffset(0));
            case List:
                {
                    var items = new Value[Raw<int>()];
                    for (int i = 0; i < items.Length; i++) items[i] = Value();
                    return GraphQLite.Value.FromList(items);
                }
            case Map:
                {
                    int id = Raw<int>();
                    string[] names;
                    if (id >= 0) names = _shapes[id];
                    else
                    {
                        names = new string[~id];
                        for (int i = 0; i < names.Length; i++) names[i] = String();
                        if (_shapes.Count < MaxShapes) _shapes.Add(names); // index.js stops numbering them too
                    }
                    var map = new Dictionary<string, Value>(names.Length);
                    foreach (var n in names) map[n] = Value();
                    return GraphQLite.Value.FromMap(map);
                }
        }
        throw new InvalidDataException($"Unexpected tag {tag}");
    }
}
