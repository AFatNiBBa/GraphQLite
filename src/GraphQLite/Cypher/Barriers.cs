using GraphQLite.Runtime;

namespace GraphQLite.Cypher;

/// <summary>
/// What the operators planned since the last barrier (an operator that reads its whole input first) read from the
/// graph. They run row by row together with the following clauses, so a write to something they still have to read
/// would change the next rows.
/// </summary>
internal sealed class PipelineReads
{
    /// <summary>Something has been read from the graph.</summary>
    public bool Any;
    public bool VarExpand;
    /// <summary>An index scan is active in the pipeline: writes could move B+tree entries under it.</summary>
    public bool Index;
    /// <summary>The pipeline also writes. Not a read: <see cref="Add"/> ignores it.</summary>
    public bool Writes;
    /// <summary>
    /// Slot of the only entity read, when each one is read by a single row, or -1: changing the labels or the
    /// properties of an entity already read cannot affect the following rows.
    /// </summary>
    public int Once = -1;

    /// <summary>Names read; the <c>All*</c> flags mean that some of them are not known (dynamic, negated, ...).</summary>
    public readonly HashSet<string> Labels = new(StringComparer.Ordinal), Props = new(StringComparer.Ordinal), RelTypes = new(StringComparer.Ordinal);
    public bool AllLabels, AllProps, AllRelTypes;
    /// <summary>A property of a value that does not come from the graph: it can still be an entity passed as a parameter.</summary>
    public bool PlainProps;
    /// <summary>
    /// Labels required by the scans that may start again, and so find the nodes created meanwhile: all of the first
    /// ones and at least one of the others. A scan that runs once stops at the nodes that existed when it started.
    /// </summary>
    public readonly List<(string[] All, string[] Any)> Rescans = [];

    public void Add(PipelineReads other)
    {
        Any |= other.Any;
        VarExpand |= other.VarExpand;
        Index |= other.Index;
        Labels.UnionWith(other.Labels);
        Props.UnionWith(other.Props);
        RelTypes.UnionWith(other.RelTypes);
        AllLabels |= other.AllLabels;
        AllProps |= other.AllProps;
        AllRelTypes |= other.AllRelTypes;
        PlainProps |= other.PlainProps;
        Rescans.AddRange(other.Rescans);
        Once = -1;
    }

    public void AddEverything()
    {
        Any = AllLabels = AllProps = AllRelTypes = true;
        Rescans.Add(([], []));
        Once = -1;
    }
}

internal sealed partial class Planner
{
    /// <summary>Reads since the last barrier.</summary>
    private PipelineReads _reads = new();
    /// <summary>
    /// Reads before the last barrier. They only matter for a nested plan, which starts again for every outer row
    /// (<see cref="Nested"/>): its barriers do not separate it from the clauses after it.
    /// </summary>
    private PipelineReads _pastReads = new();
    /// <summary>Slots of values that do not come from the graph (parameters, CSV rows): reading them never conflicts with a write.</summary>
    private readonly HashSet<int> _plainSlots = [];

    /// <summary>The operators planned so far read all their input before the next ones start.</summary>
    private void ForgetReads()
    {
        _pastReads.Add(_reads);
        _reads = new();
    }

    private Operator Barrier(Operator op)
    {
        ForgetReads();
        return new EagerOp(op);
    }

    /// <summary>Plans something that runs again for every row, and returns everything it reads.</summary>
    private PipelineReads Nested(Action plan)
    {
        var (reads, past) = (_reads, _pastReads);
        (_reads, _pastReads) = (new(), new());
        plan();
        var inner = _pastReads;
        inner.Add(_reads);
        // these are about cursors still open, not about what will be read again
        inner.Index = _reads.Index;
        inner.VarExpand = _reads.VarExpand;
        (_reads, _pastReads) = (reads, past);
        return inner;
    }

    // ------------------------------------------------------------------ reads

    private void ReadsLabels(IEnumerable<string> labels)
    {
        foreach (var l in labels)
        {
            _reads.Any = true;
            _reads.Labels.Add(l);
        }
    }

    private void ReadsLabels(LabelExpression e)
    {
        _reads.Any = true;
        foreach (var leaf in e.Leaves)
        {
            if (leaf is LabelName n) _reads.Labels.Add(n.Name);
            else _reads.AllLabels = true;
        }
    }

    /// <summary>A property of <paramref name="target"/> is read; <paramref name="key"/> is null when it is not known.</summary>
    private void ReadsProp(Expr target, string? key, Dictionary<string, int> scope)
    {
        if (IsPlain(target, scope))
        {
            _reads.PlainProps = true;
            return;
        }
        _reads.Any = true;
        if (key is null) _reads.AllProps = true;
        else _reads.Props.Add(key);
    }

    private void ReadsRels(RelPattern rel)
    {
        _reads.Any = true;
        _reads.RelTypes.UnionWith(rel.Types);
        if (rel.Types.Count == 0 || rel.DynamicTypes is { Count: > 0 }) _reads.AllRelTypes = true;
    }

    /// <summary>What a function reads from the entities passed as arguments.</summary>
    private void ReadsFunction(FuncExpr f, Dictionary<string, int> scope)
    {
        switch (f.Name.ToLowerInvariant())
        {
            case "labels":
                _reads.Any = _reads.AllLabels = true;
                break;
            case "keys" or "properties" when f.Args.Count > 0:
                ReadsProp(f.Args[0], null, scope);
                break;
            case "tojson" or "json.stringify" or "apoc.convert.tojson" when f.Args.Count > 0 && !IsPlain(f.Args[0], scope):
                _reads.Any = _reads.AllLabels = _reads.AllProps = true;
                break;
            case "degree":
                _reads.Any = _reads.AllRelTypes = true;
                break;
        }
    }

    /// <summary>True when the value certainly does not come from the graph.</summary>
    private bool IsPlain(Expr e, Dictionary<string, int> scope) => e switch
    {
        LiteralExpr or ParamExpr => true,
        VarExpr v => scope.TryGetValue(v.Name, out int slot) && _plainSlots.Contains(slot),
        PropertyExpr p => IsPlain(p.Target, scope),
        IndexExpr i => IsPlain(i.Target, scope),
        _ => false,
    };

    // ------------------------------------------------------------------ writes

    private void MarkWrite()
    {
        _isWrite = true;
        _reads.Writes = true;
    }

    /// <summary>
    /// Called before planning the creation of the nodes and relationships of a pattern that are not already bound:
    /// the ones the query is still looking for can be created only when all the rows have been read.
    /// </summary>
    private Operator BeforeCreate(Operator op, IEnumerable<PatternPart> parts, Dictionary<string, int> scope)
    {
        if (_reads.VarExpand) return Barrier(op);
        if (AtMostOneRow(op)) return _reads.Index ? Barrier(op) : op;
        foreach (var part in parts)
        {
            foreach (var n in part.Nodes)
            {
                if (n.Variable != null && scope.ContainsKey(n.Variable)) continue;
                // creating only relationships between bound nodes never touches node indexes
                if (_reads.Index || _reads.Rescans.Exists(s => Finds(s, n))) return Barrier(op);
            }
            foreach (var r in part.Rels)
            {
                if (r.Variable != null && scope.ContainsKey(r.Variable)) continue;
                if (_reads.AllRelTypes || r.Types.Exists(_reads.RelTypes.Contains) || r.DynamicTypes is { Count: > 0 } && _reads.RelTypes.Count > 0)
                    return Barrier(op);
            }
        }
        return op;
    }

    /// <summary>True when a scan may find a node created from the pattern.</summary>
    private static bool Finds((string[] All, string[] Any) scan, NodePattern created) =>
        created.Dynamic is { Count: > 0 }
        || scan.All.All(created.Labels.Contains) && (scan.Any.Length == 0 || scan.Any.Any(created.Labels.Contains));

    /// <summary>
    /// Called before planning a SET or REMOVE: a label or a property the query is reading can change only when all
    /// the rows have been read.
    /// </summary>
    private Operator BeforeSet(Operator op, IEnumerable<SetItem> items, Dictionary<string, int> scope)
    {
        if (_reads.Index) return Barrier(op);
        if (AtMostOneRow(op)) return op;
        foreach (var it in items)
        {
            var target = it.Target;
            while (target is PropertyExpr p) target = p.Target; // n.a.b changes the property a of n
            bool conflict = it.Kind == SetKind.Labels
                ? _reads.AllLabels || it.Labels!.Exists(_reads.Labels.Contains) || it.DynamicLabels is { Count: > 0 } && _reads.Labels.Count > 0
                : _reads.AllProps || WritesAny(it, _reads.Props) || _reads.PlainProps && IsPlain(target, scope);
            if (!conflict || target is VarExpr v && scope.TryGetValue(v.Name, out int slot) && slot == _reads.Once) continue;
            return Barrier(op);
        }
        return op;
    }

    /// <summary>True when the item may write one of the properties.</summary>
    private static bool WritesAny(SetItem it, HashSet<string> props)
    {
        if (it is { Kind: SetKind.MergeMap, Value: MapExpr m }) return m.Keys.Exists(props.Contains);
        if (it.Kind != SetKind.Property) return props.Count > 0;
        string key = it.Key!;
        for (var t = it.Target; t is PropertyExpr p; t = p.Target) key = p.Key;
        return props.Contains(key);
    }
}
