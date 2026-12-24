using GraphQLite.Storage;

namespace GraphQLite.Runtime;

/// <summary>
/// Labels or relationship types whose names are computed at execution time: <c>$(expr)</c>, or <c>$any(expr)</c> when
/// <see cref="Any"/>. The value must be a non-empty string or a list of them.
/// </summary>
internal sealed class DynamicTokens(Eval names, bool any, TokenKind kind, string text)
{
    private sealed record Cached(string[] Names, int[] Ids);

    public readonly bool Any = any;
    /// <summary>
    /// Last names resolved: usually they are the same for every row. Compared by reference, element by element; the
    /// object is immutable because plans are shared between threads.
    /// </summary>
    private Cached? _last;

    public override string ToString() => text;

    /// <summary>
    /// Distinct ids of the names, -1 for those that do not exist (yet), unless <paramref name="create"/>. The array
    /// is shared: it must not be modified.
    /// </summary>
    public int[] Resolve(ExecContext ctx, bool create = false)
    {
        var v = names(ctx);
        var last = _last;
        if (last != null && IsSame(v, last.Names)) return last.Ids;
        var list = v.Kind switch
        {
            ValueKind.String => [Name(v)],
            ValueKind.List => Array.ConvertAll(v.ListItems, x => Name(x)),
            _ => throw Invalid(v),
        };
        var tokens = ctx.Store.G.TokensOf(kind);
        var ids = new List<int>(list.Length);
        foreach (var name in list)
        {
            int id = create ? tokens.GetOrCreate(name) : tokens.Lookup(name);
            if (!ids.Contains(id)) ids.Add(id);
        }
        var res = ids.ToArray();
        if (!ids.Contains(-1)) _last = new Cached(list, res); // the others may be created later
        return res;
    }

    private static bool IsSame(in Value v, string[] names)
    {
        if (v.Kind == ValueKind.String) return names.Length == 1 && ReferenceEquals(v.Obj, names[0]);
        if (v.Kind != ValueKind.List) return false;
        var items = v.ListItems;
        if (items.Length != names.Length) return false;
        for (int i = 0; i < items.Length; i++)
            if (!ReferenceEquals(items[i].Obj, names[i])) return false;
        return true;
    }

    private string Name(in Value v) => v.Kind == ValueKind.String && v.Str.Length > 0 ? v.Str : throw Invalid(v);

    private CypherRuntimeException Invalid(in Value v) =>
        new($"{text} must be a non-empty string or a list of them, got {(v.Kind == ValueKind.String ? "an empty string" : v.Kind)}");

    /// <summary>True when the node has all the labels (at least one, for <see cref="Any"/>).</summary>
    public bool Matches(ExecContext ctx, long node)
    {
        foreach (var id in Resolve(ctx))
            if ((id >= 0 && ctx.Store.HasLabel(node, id)) == Any) return Any;
        return !Any;
    }

    /// <summary>The type of a relationship to create: exactly one.</summary>
    public int SingleType(ExecContext ctx) => Resolve(ctx, create: true) is [var id]
        ? id
        : throw new CypherRuntimeException($"{text} must contain exactly one relationship type to create a relationship");
}

/// <summary>Alternative relationship types of a pattern.</summary>
internal sealed class RelTypes(TokenRef[] names, DynamicTokens[] dynamic)
{
    public override string ToString() => names.Length + dynamic.Length == 0 ? "" : ":" + string.Join("|", names.Concat<object>(dynamic));

    /// <summary>
    /// Ids to accept, null for any type. <paramref name="impossible"/> when none exists; <paramref name="complete"/>
    /// when the result also holds for the next input rows.
    /// </summary>
    public int[]? Resolve(ExecContext ctx, out bool impossible, out bool complete)
    {
        impossible = false;
        complete = dynamic.Length == 0;
        if (names.Length + dynamic.Length == 0) return null;
        var list = new List<int>(names.Length + dynamic.Length);
        foreach (var t in names)
        {
            int id = t.Resolve(ctx.Store);
            if (id >= 0) list.Add(id);
            else complete = false;
        }
        foreach (var d in dynamic)
        {
            var ids = d.Resolve(ctx);
            if (!d.Any)
            {
                if (ids.Length == 0) return null; // no condition
                if (ids.Length > 1) continue; // a relationship has only one type
            }
            foreach (int id in ids) if (id >= 0) list.Add(id);
        }
        if (list.Count == 0) impossible = true;
        return list.ToArray();
    }
}

/// <summary>
/// Nodes with some dynamic labels: the labels are resolved for every input row, then the nodes come from an index on
/// one of them, if there is one for a property the query compares (<paramref name="seeks"/>), or from the label
/// bitmaps. Candidates of an index are re-checked by the predicate the planner keeps above this operator.
/// </summary>
/// <param name="labels">Labels known by the planner: the node has all of them.</param>
/// <param name="any">Labels known by the planner: the node has at least one of them, unless empty.</param>
/// <param name="dynamic">At most one is <see cref="DynamicTokens.Any"/>, and only when <paramref name="any"/> is empty.</param>
/// <param name="deterministic">False when the names may be different at every evaluation: the scan is never split.</param>
internal sealed class DynamicLabelScanOp(Operator input, int slot, string variable, TokenRef[] labels, TokenRef[] any, DynamicTokens[] dynamic,
    IndexSeek[] seeks, bool deterministic) : UnaryOperator(input), IPartitionedScan
{
    private readonly int slot = slot;
    private readonly IndexSeek[] seeks = seeks;

    public override string Name => "NodeByDynamicLabel";
    public override bool RowLocal => deterministic;
    public override string Details => variable + LabelUtil.Format(labels) + (any.Length > 0 ? ":(" + string.Join("|", any.Select(a => a.Name)) + ")" : "")
        + string.Concat(dynamic.Select(d => ":" + d)) + (seeks.Length > 0 ? " (index on " + string.Join(" or ", seeks.Select(s => s.ToString())) + ")" : "");
    public override Cursor Open(ExecContext ctx) => new C(this, Input.Open(ctx), ctx);

    /// <summary>Labels of the nodes to produce; <see cref="Any"/> is null when there is no such condition.</summary>
    private readonly record struct Target(int[] All, int[]? Any);

    /// <summary>Resolves the labels, null when no node can match.</summary>
    private Target? Resolve(ExecContext ctx)
    {
        var all = new List<int>();
        int[]? one = null;
        foreach (var t in labels) all.Add(t.Resolve(ctx.Store));
        if (any.Length > 0) one = Array.ConvertAll(any, t => t.Resolve(ctx.Store));
        foreach (var d in dynamic)
        {
            var ids = d.Resolve(ctx);
            if (d.Any) one = ids;
            else foreach (int id in ids) if (!all.Contains(id)) all.Add(id);
        }
        if (one != null) one = Array.FindAll(one, id => id >= 0);
        return all.Contains(-1) || one is { Length: 0 } ? null : new Target(all.ToArray(), one);
    }

    /// <summary>
    /// The best index usable for the labels: one on any of <see cref="Target.All"/>, otherwise those on the labels of
    /// <see cref="Target.Any"/> (the labels without one are left to a scan).
    /// </summary>
    private (IndexSeek Seek, IndexDef[] Indexes, int[] Scan)? FindIndex(StoreTx tx, Target t)
    {
        IndexSeek? best = null;
        IndexDef? index = null;
        foreach (var seek in seeks) // most selective first
        {
            int key = seek.Key.Resolve(tx);
            if (key < 0) continue;
            foreach (int label in t.All)
            {
                if (tx.Catalog.Find(label, key) is not { } ix) continue;
                if (index != null && !(ix.Unique && !index.Unique && seek.Mode == best!.Mode)) continue;
                (best, index) = (seek, ix);
            }
        }
        if (index != null) return (best!, [index], []);
        if (t.Any is null) return null;
        (IndexSeek, IndexDef[], int[] Scan)? partial = null;
        foreach (var seek in seeks)
        {
            int key = seek.Key.Resolve(tx);
            if (key < 0) continue;
            var found = t.Any.Select(l => tx.Catalog.Find(l, key)).OfType<IndexDef>().ToArray();
            if (found.Length == 0) continue;
            var rest = Array.FindAll(t.Any, l => tx.Catalog.Find(l, key) is null);
            if (partial is null || rest.Length < partial.Value.Scan.Length) partial = (seek, found, rest);
        }
        return partial;
    }

    public long EstimateRows(ExecContext ctx)
    {
        var tx = ctx.Store;
        if (Resolve(ctx) is not { } t || FindIndex(tx, t) != null) return 0;
        long n = t.Any is null ? tx.NodeCount : t.Any.Sum(tx.LabelCount);
        foreach (int l in t.All) n = Math.Min(n, tx.LabelCount(l));
        return n;
    }

    private sealed class C(DynamicLabelScanOp op, Cursor input, ExecContext ctx) : Cursor
    {
        private Target _target;
        private IndexSeekCursor? _seek;
        private IndexDef[] _indexes = [];
        private int _index;
        private LabelBitmapIterator? _scan;
        /// <summary>Range of node ids to scan when there is no condition on the labels.</summary>
        private long _node, _high;
        /// <summary>Nodes already produced, when more sources can give the same one.</summary>
        private HashSet<long>? _seen;

        public override bool Next()
        {
            while (!NextId())
            {
                if (!input.Next()) return false;
                Start();
            }
            return true;
        }

        private bool Emit(long id)
        {
            ctx.CheckCancel();
            ctx.Row[op.slot] = Value.FromNodeId(id);
            return true;
        }

        private bool NextId()
        {
            var tx = ctx.Store;
            while (_seek != null)
            {
                while (_seek.Next(out long id))
                    if (Accept(id)) return Emit(id);
                if (_index == _indexes.Length) _seek = null;
                else _seek.Start(_indexes[_index++]);
            }
            if (_scan != null)
            {
                while (_scan.Next(out long id))
                    if (_seen is null || _seen.Add(id)) return Emit(id);
                _scan = null;
            }
            while (_node < _high)
            {
                long id = _node++;
                if (tx.NodeAlive(id)) return Emit(id);
            }
            return false;
        }

        private bool Accept(long id)
        {
            var tx = ctx.Store;
            if (!tx.NodeAlive(id) || !LabelUtil.HasAll(tx, id, _target.All)) return false;
            if (_target.Any is { } any && !Array.Exists(any, l => tx.HasLabel(id, l))) return false;
            return _seen is null || _seen.Add(id);
        }

        /// <summary>Resolves the labels for a new input row: they may also be created by earlier clauses.</summary>
        private void Start()
        {
            var tx = ctx.Store;
            _seen = null;
            if (op.Resolve(ctx) is not { } target) return;
            _target = target;
            var (low, high) = ctx.PartitionOf(op);
            // a worker must stay in its range of ids (EstimateRows does not split the scan when there is an index)
            if (high == long.MaxValue && op.FindIndex(tx, target) is { } found)
            {
                _seek = new IndexSeekCursor(found.Seek, ctx);
                _indexes = found.Indexes;
                _index = 0;
                if (_indexes.Length > 1 || found.Scan.Length > 0 || found.Seek.Mode == SeekMode.In) _seen = [];
                if (found.Scan.Length > 0) _scan = new LabelBitmapIterator(tx, target.All, found.Scan);
            }
            else if (target.All.Length > 0 || target.Any != null) _scan = new LabelBitmapIterator(tx, target.All, target.Any ?? [], low, high);
            else (_node, _high) = (low, Math.Min(high, tx.NodeHigh));
        }
    }
}
