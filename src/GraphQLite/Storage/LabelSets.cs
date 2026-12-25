using System.Collections.ObjectModel;

namespace GraphQLite.Storage;

/// <summary>Names of the labels of a node, shared by the nodes that have the same ones.</summary>
internal sealed class LabelSet(ulong key, int[] ids, string[] names)
{
    /// <summary>The labels as they are in the node record (<see cref="LabelSets.KeyOf"/>), or <see cref="LabelSets.NoKey"/>.</summary>
    public readonly ulong Key = key;
    /// <summary>The labels that do not fit in the record, otherwise empty.</summary>
    public readonly int[] Ids = ids;
    // wrapped: whoever receives it must not be able to change the labels of the other nodes
    public readonly ReadOnlyCollection<string> Names = Array.AsReadOnly(names);
    private Value[]? _list;

    /// <summary>The names as a Cypher list, never modified.</summary>
    public Value List => Value.FromList(_list ??= Array.ConvertAll(names, Value.FromString));
}

/// <summary>
/// Label sets of the nodes returned, by hash. Fixed size and lock-free: two nodes with the same labels may well have
/// different instances.
/// </summary>
internal sealed class LabelSets(TokenTable names)
{
    /// <summary>Key of a node without labels in its record.</summary>
    public const ulong NoKey = ulong.MaxValue;
    private const int Bits = 10;
    private readonly LabelSet?[] _sets = new LabelSet?[1 << Bits];

    /// <summary>The labels of a record in one number: 0xFFFF, never used by a label there, fills the missing ones.</summary>
    public static ulong KeyOf(ulong labels, int count) => count == 0 ? NoKey : labels | (count < 4 ? NoKey << (16 * count) : 0);

    /// <summary>
    /// The shared set of a node with these labels in its record. Null when another set has the same place: building one
    /// for a single node would cost more than its names alone, so with too many combinations nothing is shared.
    /// </summary>
    public LabelSet? Of(long node, ulong key)
    {
        ref var entry = ref _sets[key * 0x9E3779B97F4A7C15 >> (64 - Bits)];
        var set = Volatile.Read(ref entry);
        if (set != null)
        {
            if (set.Key == key) return set;
            if (!Replaces(node)) return null;
        }
        int count = 0;
        while (count < 4 && (ushort)(key >> (16 * count)) != ushort.MaxValue) count++;
        var labels = new string[count];
        for (int i = 0; i < count; i++) labels[i] = names.Name((ushort)(key >> (16 * i)));
        return Add(ref entry, new LabelSet(key, [], labels));
    }

    /// <summary>As above, for labels that do not fit in the record.</summary>
    public LabelSet? Of(long node, ReadOnlySpan<int> ids)
    {
        ulong h = 0;
        foreach (int id in ids) h = (h ^ (uint)id) * 0x9E3779B97F4A7C15;
        ref var entry = ref _sets[h >> (64 - Bits)];
        var set = Volatile.Read(ref entry);
        if (set != null)
        {
            if (ids.SequenceEqual(set.Ids)) return set;
            if (!Replaces(node)) return null;
        }
        var copy = ids.ToArray();
        return Add(ref entry, new LabelSet(NoKey, copy, Array.ConvertAll(copy, names.Name)));
    }

    /// <summary>One node out of 64 takes the place of another set, so that the frequent ones end up in the table.</summary>
    private static bool Replaces(long node) => (ulong)node * 0x9E3779B97F4A7C15 >> 58 == 0;

    private static LabelSet Add(ref LabelSet? entry, LabelSet set)
    {
        Volatile.Write(ref entry, set);
        return set;
    }
}
