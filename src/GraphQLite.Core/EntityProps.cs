using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace GraphQLite;

/// <summary>
/// Property names of an entity, in order, shared by the entities that have the same ones: finding a name costs as
/// much as in a dictionary, but each entity only allocates its values. Thread-safe.
/// </summary>
/// <param name="ids">Tokens of the names: they identify the shape.</param>
internal sealed class PropsShape(int[] ids, string[] names)
{
    /// <summary>Up to this many names a linear search is never much slower than a hash lookup.</summary>
    private const int MaxLinear = 8;
    /// <summary>Lookups that pay for the index: a shape may belong to a single entity.</summary>
    private const int LookupsBeforeIndex = 8;

    public readonly int[] Ids = ids;
    public readonly string[] Names = names;
    private Dictionary<string, int>? _index;
    private int _lookups; // approximate: threads may lose some increments

    /// <summary>Position of a name, or -1.</summary>
    public int Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var index = Volatile.Read(ref _index);
        if (index != null) return index.TryGetValue(name, out int at) ? at : -1;
        var names = Names;
        if (names.Length > MaxLinear && ++_lookups > LookupsBeforeIndex)
        {
            index = new Dictionary<string, int>(names.Length);
            for (int i = 0; i < names.Length; i++) index[names[i]] = i;
            Volatile.Write(ref _index, index);
        }
        for (int i = 0; i < names.Length; i++)
            if (names[i] == name) return i;
        return -1;
    }
}

/// <summary>Read-only properties of a returned entity: the values, and a shape shared with the similar ones.</summary>
internal sealed class EntityProps(PropsShape shape, Value[] values) : IReadOnlyDictionary<string, Value>
{
    public static readonly EntityProps Empty = new(new PropsShape([], []), []);

    public int Count => values.Length;
    // wrapped: the array of the names belongs to other entities too
    public IEnumerable<string> Keys => new ReadOnlyCollection<string>(shape.Names);
    public IEnumerable<Value> Values => new ReadOnlyCollection<Value>(values);
    public bool ContainsKey(string key) => shape.Find(key) >= 0;

    public Value this[string key] => TryGetValue(key, out var v)
        ? v
        : throw new KeyNotFoundException($"The given key '{key}' was not present in the dictionary.");

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out Value value)
    {
        int i = shape.Find(key);
        value = i < 0 ? default : values[i];
        return i >= 0;
    }

    public IEnumerator<KeyValuePair<string, Value>> GetEnumerator()
    {
        for (int i = 0; i < values.Length; i++) yield return new(shape.Names[i], values[i]);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
