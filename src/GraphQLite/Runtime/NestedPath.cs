using System.Text;
using GraphQLite.Storage;

namespace GraphQLite.Runtime;

/// <summary>One step of <c>x.a['b'][0]</c>: a key, or a constant position of a list.</summary>
/// <param name="brackets">Written as <c>['b']</c>: on some types it fails in another way than <c>.b</c>.</param>
internal sealed class PathStep(string? key, long position, bool brackets)
{
    public readonly string? Key = key;
    public readonly long Position = position;
    /// <summary>The key as it is stored inside a map.</summary>
    public readonly byte[] Utf8 = key is null ? [] : Encoding.UTF8.GetBytes(key);
    /// <summary>The key as property of an entity.</summary>
    public readonly TokenRef Token = new(key ?? "", TokenKind.PropKey);

    public Value Apply(ExecContext ctx, in Value target) =>
        Key is null ? ExprOps.Index(ctx, target, Value.FromInt(Position))
        : brackets ? ExprOps.Index(ctx, target, Value.FromString(Key))
        : ExprOps.Property(ctx, target, Token);
}

/// <summary>
/// Place reached by some steps from the same expression, shared by the paths of a plan that go through it: this is how
/// <c>n.m.a</c> and <c>n.m.b</c> know that they read the same map.
/// </summary>
internal sealed class PathNode(int index)
{
    /// <summary>Position in <see cref="ExecContext.ScanOf"/>.</summary>
    public readonly int Index = index;
    /// <summary>Keys that the plan reads from here.</summary>
    public byte[][] Wanted = [];
    /// <summary>Position in <see cref="Wanted"/> of the parent.</summary>
    public int WantedIndex = -1;
    private readonly Dictionary<(string? Key, long Position), PathNode> _next = [];

    /// <param name="count">Nodes of the plan so far.</param>
    public PathNode Next(PathStep step, ref int count)
    {
        if (_next.TryGetValue((step.Key, step.Position), out var node)) return node;
        node = new PathNode(count++);
        if (step.Key != null)
        {
            node.WantedIndex = Wanted.Length;
            Wanted = [.. Wanted, step.Utf8];
        }
        _next.Add((step.Key, step.Position), node);
        return node;
    }
}

/// <summary>
/// Scan of a stored map from which a plan reads more than one key. It goes only as far as the key asked for, and goes on
/// from there when another one is needed: the map is read at most once per row, and no further than needed when a filter
/// discards the row. It holds offsets, not pointers, and only until the properties of some entity change.
/// </summary>
internal sealed class MapScan(PathNode node)
{
    /// <summary>Entries whose key is remembered.</summary>
    private const int MaxSeen = 64;

    private ValueKind _kind;
    private long _id = -1, _version;
    /// <summary>Offset of the value of each wanted key; 0 when not met yet.</summary>
    private int[] _found = [];
    private int _at, _entry, _left;
    /// <summary>The scan stopped before this value, instead of after.</summary>
    private bool _beforeValue;
    /// <summary>
    /// Keys met in the first row, by position, and which wanted key they are (or -1): the maps of a property mostly have
    /// the same keys in the same order, so that one comparison replaces one for each wanted key.
    /// </summary>
    private (byte[] Key, int Wanted)[] _seen = [];

    /// <param name="map">Offset of the map in the properties of the entity.</param>
    /// <returns>Offset of the value, or -1.</returns>
    public int Find(in Value entity, long version, ReadOnlySpan<byte> blob, int map, int wanted)
    {
        SpanReader r;
        if (_id == entity.EntityId && _version == version && _kind == entity.Kind)
        {
            int off = _found[wanted];
            if (off != 0) return off;
            r = new SpanReader(blob, _at);
            if (_beforeValue) r.SkipValue();
        }
        else
        {
            r = new SpanReader(blob, map + 1);
            int n = r.ReadVarInt32();
            _id = entity.EntityId;
            _version = version;
            _kind = entity.Kind;
            var found = _found;
            if (found.Length != node.Wanted.Length) _found = new int[node.Wanted.Length];
            else for (int i = 0; i < found.Length; i++) found[i] = 0; // short: faster than Array.Clear
            _left = n;
            _entry = 0;
        }
        _beforeValue = false;
        while (_left > 0)
        {
            _left--;
            int w = Match(r.ReadStringBytes());
            if (w >= 0)
            {
                _found[w] = r.Pos;
                if (w == wanted)
                {
                    _beforeValue = true;
                    return _at = r.Pos;
                }
            }
            r.SkipValue();
        }
        _at = r.Pos;
        return -1;
    }

    private int Match(ReadOnlySpan<byte> key)
    {
        int entry = _entry++;
        var seen = _seen;
        if (entry < seen.Length && key.SequenceEqual(seen[entry].Key)) return seen[entry].Wanted;
        int w = node.Wanted.Length - 1;
        while (w >= 0 && !key.SequenceEqual(node.Wanted[w])) w--;
        if (entry == seen.Length && entry < MaxSeen) _seen = [.. seen, (key.ToArray(), w)];
        return w;
    }
}

/// <summary>
/// Evaluates a chain of steps. What is inside a property of an entity is found in its stored bytes: the maps and the
/// lists on the way are never built.
/// </summary>
/// <param name="nodes">Where each step gets to.</param>
internal sealed class NestedPath(PathStep[] steps, PathNode[] nodes)
{
    public readonly PathStep[] Steps = steps;
    public readonly PathNode[] Nodes = nodes;

    public Value Eval(ExecContext ctx, Value v)
    {
        var steps = Steps;
        for (int i = 0; i < steps.Length; i++)
        {
            if (v.Kind is ValueKind.Node or ValueKind.Relationship && i + 1 < steps.Length && steps[i].Key != null)
                v = ctx.Store.NestedProp(ctx, v, steps[i].Token.Resolve(ctx.Store), this, ref i);
            else
                v = steps[i].Apply(ctx, v);
        }
        return v;
    }
}
