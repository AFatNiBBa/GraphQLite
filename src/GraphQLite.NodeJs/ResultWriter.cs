using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GraphQLite.NodeJs;

/// <summary>
/// Encodes the rows of a result for index.js, which decodes them: one call to JavaScript for many rows instead of
/// several for each value. A message is a sequence of blocks: <c>[value bytes][characters][rows][flags]</c> (int32), the
/// values, then all the characters of their strings. JavaScript turns the characters of a block into a single string,
/// and takes the others from it.
/// </summary>
internal sealed class ResultWriter : IDisposable
{
    /// <summary>A block ends after this many characters: a string taken from it may keep all of it in memory.</summary>
    private const int BlockChars = 32 << 10;
    private const int BlockBytes = 128 << 10;
    private const int HeaderBytes = 16;
    /// <summary>With irregular data every entity has its own list of names: not worth remembering them all.</summary>
    private const int MaxShapes = 4096;
    private const long EpochTicks = 621_355_968_000_000_000;

    private const int Wide = 1, First = 2, Last = 4;

    // same numbers in index.js
    private const byte Null = 0, True = 1, False = 2, Int32 = 3, Int64 = 4, Float = 5, Str = 6, LongStr = 7, List = 8, Map = 9,
        NodeTag = 10, Rel = 11, Path = 12, Instant = 13, Temporal = 14, Point = 15;

    private byte[] _out = ArrayPool<byte>.Shared.Rent(4096);
    private int _length = HeaderBytes, _blockStart;
    private char[] _chars = ArrayPool<char>.Shared.Rent(1024);
    private int _charCount, _rows, _flags;
    private readonly Dictionary<object, int> _shapes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string[], int> _names = new(SameNames.Instance);
    private int _shapeCount;
    private string[] _mapNames = [];

    public ReadOnlySpan<byte> Message => _out.AsSpan(0, _length);
    /// <summary>Rows of this message.</summary>
    public int Rows { get; private set; }
    /// <summary>The columns were not written yet.</summary>
    public bool IsNew { get; private set; } = true;

    /// <summary>Starts another message of the same result: the shapes already sent stay valid.</summary>
    public void Reset()
    {
        _length = HeaderBytes;
        _blockStart = _charCount = _rows = _flags = 0;
        Rows = 0;
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_out);
        ArrayPool<char>.Shared.Return(_chars);
        _out = [];
        _chars = [];
    }

    public void Columns(IReadOnlyList<string> columns)
    {
        IsNew = false;
        _flags |= First;
        WriteShape(columns as string[] ?? columns.ToArray());
    }

    public void Row(IReadOnlyList<Value> row)
    {
        foreach (var v in row as Value[] ?? row.ToArray()) Write(v);
        _rows++;
        Rows++;
        if (_charCount >= BlockChars || _length - _blockStart >= BlockBytes) EndBlock(more: true);
    }

    /// <summary>Ends the message; with the statistics when it is the last one of the result.</summary>
    public void End(QueryStatistics? stats)
    {
        if (stats != null)
        {
            _flags |= Last;
            ReadOnlySpan<int> counters =
            [
                stats.NodesCreated, stats.NodesDeleted, stats.RelationshipsCreated, stats.RelationshipsDeleted, stats.PropertiesSet,
                stats.LabelsAdded, stats.LabelsRemoved, stats.IndexesAdded, stats.IndexesRemoved,
            ];
            foreach (int c in counters) Raw(c);
        }
        EndBlock(more: false);
    }

    private void EndBlock(bool more)
    {
        var chars = _chars.AsSpan(0, _charCount);
        int values = _length - _blockStart - HeaderBytes;
        // Latin-1 whenever possible: half the memory in JavaScript too
        if (chars.ContainsAnyExceptInRange('\0', '\u00ff'))
        {
            _flags |= Wide;
            MemoryMarshal.AsBytes(chars).CopyTo(Reserve(chars.Length * 2));
        }
        else System.Text.Encoding.Latin1.GetBytes(chars, Reserve(chars.Length));
        var header = MemoryMarshal.Cast<byte, int>(_out.AsSpan(_blockStart, HeaderBytes));
        header[0] = values;
        header[1] = _charCount;
        header[2] = _rows;
        header[3] = _flags;
        _charCount = _rows = _flags = 0;
        if (!more) return;
        _blockStart = _length;
        Reserve(HeaderBytes);
    }

    // ------------------------------------------------------------------ bytes

    private Span<byte> Reserve(int count)
    {
        if (_out.Length - _length < count) Grow(count);
        var s = _out.AsSpan(_length, count);
        _length += count;
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int count)
    {
        long size = Math.Max((long)_length + count, Math.Min(2L * _out.Length, Array.MaxLength));
        if (size > Array.MaxLength) throw new GraphQLiteException("The result is over 2 GB: read it with stream()");
        var next = ArrayPool<byte>.Shared.Rent((int)size);
        _out.AsSpan(0, _length).CopyTo(next);
        ArrayPool<byte>.Shared.Return(_out);
        _out = next;
    }

    private void Tag(byte tag) => Reserve(1)[0] = tag;

    private void Raw<T>(T value) where T : unmanaged => Unsafe.WriteUnaligned(ref Reserve(Unsafe.SizeOf<T>())[0], value);

    private void Tagged<T>(byte tag, T value) where T : unmanaged
    {
        var s = Reserve(1 + Unsafe.SizeOf<T>());
        s[0] = tag;
        Unsafe.WriteUnaligned(ref s[1], value);
    }

    private void Chars(string s)
    {
        if (_chars.Length - _charCount < s.Length)
        {
            var next = ArrayPool<char>.Shared.Rent(Math.Max(_charCount + s.Length, 2 * _chars.Length));
            _chars.AsSpan(0, _charCount).CopyTo(next);
            ArrayPool<char>.Shared.Return(_chars);
            _chars = next;
        }
        s.CopyTo(_chars.AsSpan(_charCount));
        _charCount += s.Length;
    }

    private void String(string s)
    {
        if (s.Length < 256)
        {
            var b = Reserve(2);
            b[0] = Str;
            b[1] = (byte)s.Length;
        }
        else Tagged(LongStr, s.Length);
        Chars(s);
    }

    /// <summary>A string where only a string can be: no tag.</summary>
    private void Name(string s)
    {
        Raw(s.Length);
        Chars(s);
    }

    // ------------------------------------------------------------------ values

    private void Write(in Value v)
    {
        switch (v.Kind)
        {
            case ValueKind.Null: Tag(Null); return;
            case ValueKind.Boolean: Tag(v.AsBoolean() ? True : False); return;
            case ValueKind.Integer:
                if (v.Num == (int)v.Num) Tagged(Int32, (int)v.Num);
                else Tagged(Int64, v.Num);
                return;
            case ValueKind.Float: Tagged(Float, v.Num); return;
            case ValueKind.String: String(v.Str); return;
            case ValueKind.List:
                {
                    var items = v.ListItems;
                    Tagged(List, items.Length);
                    foreach (var x in items) Write(x);
                    return;
                }
            case ValueKind.Map:
                Tag(Map);
                WriteMap(v.MapItems);
                return;
            case ValueKind.Node:
                Tag(NodeTag);
                WriteNode(v.AsNode());
                return;
            case ValueKind.Relationship:
                Tag(Rel);
                WriteRel(v.AsRelationship());
                return;
            case ValueKind.Path:
                {
                    var p = v.AsPath();
                    Tagged(Path, p.Length);
                    foreach (var n in p.Nodes) WriteNode(n);
                    foreach (var r in p.Relationships) WriteRel(r);
                    return;
                }
            case ValueKind.DateTime: Tagged(Instant, (v.Num - EpochTicks) / (double)TimeSpan.TicksPerMillisecond); return;
            case ValueKind.Point:
                {
                    var p = v.AsPoint();
                    Tagged(Point, p.Srid);
                    Raw(p.X);
                    Raw(p.Y);
                    Raw(p.Z ?? double.NaN);
                    return;
                }
            default:
                Tag(Temporal);
                Name(GraphQLite.Temporal.Format(v));
                return;
        }
    }

    private void WriteNode(Node n)
    {
        Raw((double)n.Id);
        if (!Known(n.Labels, out int labels)) WriteNewShape(labels, n.Labels as string[] ?? n.Labels.ToArray());
        WriteProps(n.Properties);
    }

    private void WriteRel(Relationship r)
    {
        Raw((double)r.Id);
        Raw((double)r.StartNodeId);
        Raw((double)r.EndNodeId);
        Name(r.Type);
        WriteProps(r.Properties);
    }

    private void WriteProps(IReadOnlyDictionary<string, Value> props)
    {
        if (props is EntityProps p)
        {
            if (!Known(p.Shape, out int id)) WriteNewShape(id, p.Shape.Names);
            foreach (var x in p.Items) Write(x);
        }
        else WriteMap(new Dictionary<string, Value>(props));
    }

    private void WriteMap(Dictionary<string, Value> map)
    {
        // maps of the same query usually have the same keys in the same order
        if (_mapNames.Length != map.Count) _mapNames = new string[map.Count];
        bool same = true;
        int i = 0;
        foreach (var k in map.Keys)
        {
            if ((object)_mapNames[i] != k && _mapNames[i] != k)
            {
                if (same) _mapNames = (string[])_mapNames.Clone(); // the old one may be a key of _names
                same = false;
                _mapNames[i] = k;
            }
            i++;
        }
        WriteShape(_mapNames);
        foreach (var x in map.Values) Write(x);
    }

    // ------------------------------------------------------------------ shapes: lists of names sent once

    // id + 1: already sent; -(id + 1): first time, the names follow; 0: the names follow, and are not remembered

    /// <summary>Writes the number of a list of names, unless this is the first time: then <see cref="WriteNewShape"/> must follow.</summary>
    private bool Known(object names, out int id)
    {
        if (_shapes.TryGetValue(names, out id))
        {
            Raw(id + 1);
            return true;
        }
        id = -1;
        if (_shapes.Count < MaxShapes) _shapes[names] = id = _shapeCount++;
        return false;
    }

    private void WriteShape(string[] names)
    {
        if (_names.TryGetValue(names, out int id))
        {
            Raw(id + 1);
            return;
        }
        id = -1;
        if (_names.Count < MaxShapes) _names[names] = id = _shapeCount++;
        WriteNewShape(id, names);
    }

    private void WriteNewShape(int id, string[] names)
    {
        Raw(-(id + 1));
        Raw(names.Length);
        foreach (var n in names) Name(n);
    }

    private sealed class SameNames : IEqualityComparer<string[]>
    {
        public static readonly SameNames Instance = new();

        public bool Equals(string[]? a, string[]? b) => ReferenceEquals(a, b) || a.AsSpan().SequenceEqual(b);

        public int GetHashCode(string[] names)
        {
            // enough to tell most of them apart: Equals compares the rest
            var h = new HashCode();
            h.Add(names.Length);
            if (names.Length > 0)
            {
                h.Add(names[0]);
                h.Add(names[^1]);
            }
            return h.ToHashCode();
        }
    }
}
