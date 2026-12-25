using System.Numerics;

namespace GraphQLite.Storage;

/// <summary>
/// Lists of property keys saved once and referred to by id from the entities that have exactly those keys, in that
/// order. Like tokens they are only ever added, also by transactions that are then rolled back.
/// <para>
/// A list is added only after it was met <see cref="Repeats"/> times, and up to <see cref="MaxShapes"/> of them: the
/// entities whose list is not here carry it themselves, so data without a regular structure costs what it would
/// without this table.
/// </para>
/// Lock-free reads, appends under a lock.
/// </summary>
internal sealed class ShapeTable(TokenTable names)
{
    public const int MaxShapes = 1024;
    /// <summary>Longest list: it has to fit in a page of the token log.</summary>
    public const int MaxKeys = 1000;
    private const int Repeats = 8;

    private readonly PropsShape?[] _buckets = new PropsShape?[8192];
    /// <summary>
    /// How many times the lists not in the table were met lately: [hash, 24 bits][count, 8 bits]. Two lists with the
    /// same place chase each other away; threads may lose some increments.
    /// </summary>
    private readonly uint[] _met = new uint[4096];
    /// <summary>
    /// Shapes of the entities read last among those not in the table, by hash. An entry is just replaced by another one
    /// with the same place: entities that are all different cannot make it grow.
    /// </summary>
    private readonly PropsShape?[] _unsaved = new PropsShape?[1024];
    private PropsShape[] _byId = new PropsShape[16];
    private int _count;
    private readonly Lock _lock = new();
    /// <summary>Shapes with id below this value are stored in the database file.</summary>
    public int PersistedCount;

    public int Count => Volatile.Read(ref _count);

    public PropsShape this[int id] => Volatile.Read(ref _byId)[id];

    private static uint Hash(ReadOnlySpan<int> keys)
    {
        uint h = (uint)keys.Length;
        foreach (int k in keys) h = (BitOperations.RotateLeft(h, 5) ^ (uint)k) * 0x9E3779B1;
        return h;
    }

    /// <summary>The saved shape for the keys of an entity being written, or null when it has to carry its own list.</summary>
    public PropsShape? ForWrite(ReadOnlySpan<int> keys)
    {
        if (keys.Length > MaxKeys) return null;
        uint h = Hash(keys);
        if (Find(keys, h) is { } known) return known;
        if (Count >= MaxShapes) return null;
        ref uint met = ref _met[h >> 20];
        uint tag = h << 8, m = met;
        if ((m & ~0xFFu) != tag) m = tag;
        met = ++m;
        if ((m & 0xFF) < Repeats) return null;
        lock (_lock)
        {
            if (Find(keys, h) is { } added) return added;
            return _count < MaxShapes ? Append(keys.ToArray(), h) : null;
        }
    }

    /// <summary>The saved shape for these keys, if there is one: unlike <see cref="ForWrite"/> it does not count them as met.</summary>
    public PropsShape? Known(ReadOnlySpan<int> keys) => Find(keys, Hash(keys));

    /// <summary>The shape of an entity that carries its own list of keys.</summary>
    public PropsShape ForRead(ReadOnlySpan<int> keys)
    {
        ref var entry = ref _unsaved[Hash(keys) >> 22];
        var shape = Volatile.Read(ref entry);
        if (shape != null && keys.SequenceEqual(shape.Ids)) return shape;
        shape = Create(keys.ToArray(), -1);
        Volatile.Write(ref entry, shape);
        return shape;
    }

    /// <summary>Adds a shape read from the database file.</summary>
    public void DefineAt(int id, int[] keys)
    {
        lock (_lock)
        {
            if (id != _count) throw new GraphQLiteException($"Corrupt shape table: found {id} instead of {_count}");
            Append(keys, Hash(keys));
        }
    }

    private PropsShape Create(int[] keys, int id) => new(keys, Array.ConvertAll(keys, names.Name), id);

    private PropsShape? Find(ReadOnlySpan<int> keys, uint hash)
    {
        for (var s = Volatile.Read(ref _buckets[hash >> 19]); s != null; s = s.Next)
            if (keys.SequenceEqual(s.Ids)) return s;
        return null;
    }

    private PropsShape Append(int[] keys, uint hash)
    {
        var shape = Create(keys, _count);
        ref var bucket = ref _buckets[hash >> 19];
        shape.Next = bucket;
        if (_count == _byId.Length)
        {
            var grown = new PropsShape[_byId.Length * 2];
            Array.Copy(_byId, grown, _count);
            Volatile.Write(ref _byId, grown);
        }
        _byId[_count] = shape;
        Volatile.Write(ref _count, _count + 1);
        Volatile.Write(ref bucket, shape);
        return shape;
    }
}
