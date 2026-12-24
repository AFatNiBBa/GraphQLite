using GraphQLite.Runtime;
using GraphQLite.Storage;

namespace GraphQLite.Cypher;

internal sealed class PlannedQuery
{
    public required Operator Root;
    public required string[] Columns;
    public required int[] ColumnSlots;
    public required int SlotCount;
    public required string[] ParamNames;
    /// <summary>Parameters read only by one UNWIND that runs once: a lazy sequence can be streamed (<see cref="UnwindParamOp"/>).</summary>
    public required bool[] StreamedParams;
    public required bool IsWrite;
    public bool Explain;
}

/// <summary>
/// Turns the AST into a tree of physical operators. All variables of a query share a single
/// "wide row" (Value[]); the planner assigns each variable a fixed slot.
/// </summary>
internal sealed partial class Planner
{
    private readonly StoreTx _store;
    private int _slots;
    private int _anon;
    private readonly Dictionary<string, int> _params = new(StringComparer.Ordinal);
    /// <summary>Uses of each parameter by an <see cref="UnwindParamOp"/>, and parameters used by any other expression.</summary>
    private readonly Dictionary<int, int> _streamUses = [];
    private readonly HashSet<int> _valueParams = [];
    private bool _readsSinceBarrier;
    private bool _varExpandSinceBarrier;
    private bool _writesSinceBarrier;
    /// <summary>An index range scan is active in the pipeline: writes could move B+tree entries under it.</summary>
    private bool _indexSinceBarrier;
    private bool _isWrite;
    /// <summary>
    /// Labels tested so far, and whether some of them are not known (dynamic, negated, ...): writing one of them while
    /// the nodes are still being read could change which ones are found.
    /// </summary>
    private readonly HashSet<string> _labelsRead = new(StringComparer.Ordinal);
    private bool _anyLabelRead;
    /// <summary>
    /// Slot of the only node read since the last barrier, by a scan that runs once, or -1: changing the labels of a
    /// node already read cannot affect the following ones.
    /// </summary>
    private int _onlyNodeRead = -1;

    private Planner(StoreTx store) => _store = store;

    private int NewSlot() => _slots++;
    private string Anon() => "  anon" + (_anon++);
    public static bool IsAnon(string name) => name.StartsWith("  ", StringComparison.Ordinal);

    private int ParamIndex(string name)
    {
        if (!_params.TryGetValue(name, out var i))
        {
            i = _params.Count;
            _params[name] = i;
        }
        return i;
    }

    public static PlannedQuery Plan(StoreTx store, QueryStatement q)
    {
        var p = new Planner(store);
        return p.PlanQuery(q);
    }

    private (Operator Root, string[] Columns, int[] Slots) PlanBody(QueryStatement q, Dictionary<string, int>? initialScope)
    {
        if (q.Parts.Count == 1) return PlanSingle(q.Parts[0], null, null, initialScope);
        int[]? unionSlots = null;
        string[]? unionCols = null;
        var branches = new List<Operator>();
        foreach (var part in q.Parts)
        {
            var (op, cols, s) = PlanSingle(part, unionSlots, unionCols, initialScope);
            unionSlots ??= s;
            unionCols ??= cols;
            branches.Add(op);
        }
        bool all = q.UnionAll.All(x => x);
        if (q.UnionAll.Distinct().Count() > 1) throw new CypherSemanticException("Mixing UNION and UNION ALL is not supported");
        return (new UnionOp(branches.ToArray(), unionSlots!, !all), unionCols!, unionSlots!);
    }

    /// <summary>
    /// Runs on several threads the chains of row-local operators over a partitioned scan that produce the result of
    /// a read query (<see cref="GatherOp"/>). Aggregations and sorts parallelize their own input; below a LIMIT the
    /// sequential scan stops after a few rows, while workers would compute whole ranges.
    /// </summary>
    /// <param name="output">Slots of the result columns: the workers also materialize the entities there.</param>
    private static Operator Parallelize(Operator op, int[] output)
    {
        if (Partitioning.FindLeaf(op) is { } leaf) return new GatherOp(op, leaf, output);
        if (op is UnionOp union) return union.WithBranches(union.Children.Select(b => Parallelize(b, output)).ToArray());
        if (op is UnaryOperator u and not LimitOp)
        {
            var input = Parallelize(u.Input, output);
            if (!ReferenceEquals(input, u.Input) && u.WithInput(input) is { } rewritten) return rewritten;
        }
        return op;
    }

    private PlannedQuery PlanQuery(QueryStatement q)
    {
        var (root, columns, slots) = PlanBody(q, null);
        if (!_isWrite) root = Parallelize(root, slots);
        var names = new string[_params.Count];
        foreach (var kv in _params) names[kv.Value] = kv.Key;
        return new PlannedQuery
        {
            Root = root,
            Columns = columns,
            ColumnSlots = slots,
            SlotCount = _slots,
            ParamNames = names,
            StreamedParams = Enumerable.Range(0, names.Length).Select(i => _streamUses.GetValueOrDefault(i) == 1 && !_valueParams.Contains(i)).ToArray(),
            IsWrite = _isWrite,
            Explain = q.Explain,
        };
    }

    // ================================================================== single query

    private (Operator, string[], int[]) PlanSingle(List<Clause> clauses, int[]? unionSlots, string[]? unionCols, Dictionary<string, int>? initialScope)
    {
        Operator op = new StartOp(once: initialScope is null);
        var scope = initialScope is null ? new Dictionary<string, int>(StringComparer.Ordinal) : new Dictionary<string, int>(initialScope, StringComparer.Ordinal);
        _readsSinceBarrier = false;
        _varExpandSinceBarrier = false;
        _writesSinceBarrier = false;
        _indexSinceBarrier = false;
        for (int i = 0; i < clauses.Count; i++)
        {
            var clause = clauses[i];
            bool last = i == clauses.Count - 1;
            switch (clause)
            {
                case ReturnClause rc:
                    {
                        if (!last) throw new CypherSemanticException("RETURN can only be used at the end of the query");
                        var (o, newScope, cols) = PlanProjection(op, scope, rc.Projection, unionSlots);
                        if (unionCols != null && !cols.SequenceEqual(unionCols))
                            throw new CypherSemanticException("All sub queries in an UNION must have the same return column names");
                        var colSlots = cols.Select(c => newScope[c]).ToArray();
                        return (o, cols, colSlots);
                    }
                case CallClause cc when last && cc.Yields is null && i == 0:
                    {
                        // standalone procedure call: return every output column
                        var proc = Procedures.Find(cc.Procedure) ?? throw new CypherSemanticException($"Unknown procedure '{cc.Procedure}'");
                        var outSlots = proc.Outputs.Select(_ => NewSlot()).ToArray();
                        var args = (cc.Args ?? []).Select(a => Compile(a, scope)).ToArray();
                        op = new ProcedureCallOp(op, proc, args, outSlots);
                        return (op, proc.Outputs, outSlots);
                    }
                case CallClause cc when last && i == 0 && unionSlots is null:
                    {
                        // standalone call with YIELD (and optionally WHERE): returns the yielded columns
                        op = PlanClause(op, scope, cc);
                        var cols = cc.Yields!.Select(y => y.Alias).ToArray();
                        return (op, cols, cols.Select(c => scope[c]).ToArray());
                    }
                default:
                    op = PlanClause(op, scope, clause);
                    if (last)
                    {
                        if (clause is MatchClause or WithClause or UnwindClause or CallClause or LoadCsvClause)
                            throw new CypherSemanticException($"Query cannot conclude with {ClauseName(clause)} (must be RETURN or an update clause)");
                        if (unionSlots != null) throw new CypherSemanticException("UNION sub queries must end with RETURN");
                        return (op, [], []);
                    }
                    break;
            }
        }
        throw new CypherSemanticException("Empty query");
    }

    private static string ClauseName(Clause c) => c switch
    {
        MatchClause => "MATCH",
        WithClause => "WITH",
        UnwindClause => "UNWIND",
        CallClause => "CALL",
        _ => c.GetType().Name,
    };

    private Operator PlanClause(Operator op, Dictionary<string, int> scope, Clause clause)
    {
        switch (clause)
        {
            case MatchClause m:
                // reads after writes must observe the complete effect of the previous clauses (Neo4j "Eager")
                if (_writesSinceBarrier) op = Barrier(op);
                return PlanMatch(op, scope, m);
            case LoadCsvClause lc:
                {
                    var url = Compile(lc.Url, scope);
                    int slot = NewSlot();
                    scope[lc.Variable] = slot;
                    char sep = lc.FieldTerminator is { Length: > 0 } ft ? (ft == "\\t" ? '\t' : ft[0]) : ',';
                    return new LoadCsvOp(op, url, slot, lc.Headers, sep);
                }
            case SubqueryClause sq:
                return PlanSubquery(op, scope, sq);
            case UnwindClause { List: ParamExpr p } u when AtMostOneRow(op):
                {
                    int index = ParamIndex(p.Name);
                    _streamUses[index] = _streamUses.GetValueOrDefault(index) + 1;
                    int slot = NewSlot();
                    scope[u.Variable] = slot;
                    return new UnwindParamOp(op, index, p.Name, slot);
                }
            case UnwindClause u:
                {
                    var list = Compile(u.List, scope);
                    int slot = NewSlot();
                    scope[u.Variable] = slot;
                    return new UnwindOp(op, list, slot);
                }
            case WithClause w:
                {
                    var (o, newScope, _) = PlanProjection(op, scope, w.Projection, null);
                    scope.Clear();
                    foreach (var kv in newScope) scope[kv.Key] = kv.Value;
                    if (w.Where != null) o = Filter(o, Compile(w.Where, scope), w.Where.Text);
                    return o;
                }
            case CreateClause c:
                {
                    // creating only relationships between bound nodes never touches node indexes
                    bool onlyRels = c.Pattern.All(p => p.Nodes.All(n => n.Variable != null && scope.ContainsKey(n.Variable)));
                    if (!onlyRels) op = BeforeWrite(op);
                    MarkWrite();
                    if (_varExpandSinceBarrier) op = Barrier(op);
                    var spec = BuildCreateSpec(c.Pattern, new HashSet<string>(scope.Keys), scope, false);
                    return new CreateOp(op, spec);
                }
            case MergeClause mc:
                return PlanMerge(op, scope, mc);
            case SetClause sc:
                op = BeforeLabelWrite(BeforeWrite(op), sc.Items, scope);
                MarkWrite();
                return new SetOp(op, CompileSetItems(sc.Items, scope), false);
            case RemoveClause rc:
                op = BeforeLabelWrite(BeforeWrite(op), rc.Items, scope);
                MarkWrite();
                return new SetOp(op, CompileSetItems(rc.Items, scope), true);
            case DeleteClause dc:
                {
                    op = BeforeWrite(op);
                    MarkWrite();
                    if (_readsSinceBarrier) op = Barrier(op);
                    return new DeleteOp(op, dc.Exprs.Select(e => Compile(e, scope)).ToArray(), dc.Detach);
                }
            case ForeachClause fc:
                {
                    MarkWrite();
                    var list = Compile(fc.List, scope);
                    var inner = new Dictionary<string, int>(scope, StringComparer.Ordinal);
                    int slot = NewSlot();
                    inner[fc.Variable] = slot;
                    bool r = _readsSinceBarrier, v = _varExpandSinceBarrier;
                    Operator body = new StartOp();
                    foreach (var c in fc.Body) body = PlanClause(body, inner, c);
                    _readsSinceBarrier = r;
                    _varExpandSinceBarrier = v;
                    if (_readsSinceBarrier) op = Barrier(op);
                    return new ForeachOp(op, slot, list, body);
                }
            case CallClause cc:
                {
                    var proc = Procedures.Find(cc.Procedure) ?? throw new CypherSemanticException($"Unknown procedure '{cc.Procedure}'");
                    var args = (cc.Args ?? []).Select(a => Compile(a, scope)).ToArray();
                    var outSlots = new int[proc.Outputs.Length];
                    Array.Fill(outSlots, -1);
                    var yields = cc.Yields ?? proc.Outputs.Select(o => (o, o)).ToList();
                    foreach (var (field, alias) in yields)
                    {
                        int idx = Array.FindIndex(proc.Outputs, o => o.Equals(field, StringComparison.OrdinalIgnoreCase));
                        if (idx < 0) throw new CypherSemanticException($"Procedure {proc.Name} has no output '{field}'");
                        int slot = NewSlot();
                        outSlots[idx] = slot;
                        scope[alias] = slot;
                    }
                    op = new ProcedureCallOp(op, proc, args, outSlots);
                    if (cc.Where != null) op = Filter(op, Compile(cc.Where, scope), cc.Where.Text);
                    return op;
                }
            case ReturnClause:
                throw new CypherSemanticException("RETURN can only be used at the end of the query");
        }
        throw new CypherSemanticException($"Unsupported clause {clause.GetType().Name}");
    }

    /// <summary>True when the operator certainly runs once per query and produces at most one row.</summary>
    private static bool AtMostOneRow(Operator op) => op switch
    {
        StartOp s => s.Once,
        AggregateOp { Global: true } a => RunsOnce(a.Input),
        ProjectionOp or FilterOp or SkipOp or LimitOp or DistinctOp or SortOp or EagerOp or CreateOp or SetOp or DeleteOp or ForeachOp =>
            AtMostOneRow(((UnaryOperator)op).Input),
        _ => false,
    };

    /// <summary>True when the operator belongs to the main plan, not to one opened again for every outer row.</summary>
    private static bool RunsOnce(Operator op) => op switch
    {
        StartOp s => s.Once,
        UnaryOperator u => RunsOnce(u.Input),
        _ => false,
    };

    private void MarkWrite()
    {
        _isWrite = true;
        _writesSinceBarrier = true;
    }

    /// <summary>Called before planning an updating clause.</summary>
    private Operator BeforeWrite(Operator op) => _indexSinceBarrier ? Barrier(op) : op;

    private void ReadsLabels(LabelExpression e)
    {
        foreach (var leaf in e.Leaves)
        {
            if (leaf is LabelName n) _labelsRead.Add(n.Name);
            else _anyLabelRead = true;
        }
    }

    /// <summary>Called before planning a SET or REMOVE: a label the query is reading can change only when all the rows have been read.</summary>
    private Operator BeforeLabelWrite(Operator op, IEnumerable<SetItem> items, Dictionary<string, int> scope)
    {
        if (!_readsSinceBarrier) return op;
        foreach (var it in items)
        {
            if (it.Kind != SetKind.Labels) continue;
            bool conflict = _anyLabelRead || it.Labels!.Any(_labelsRead.Contains) || it.DynamicLabels is { Count: > 0 } && _labelsRead.Count > 0;
            if (!conflict || it.Target is VarExpr v && scope.TryGetValue(v.Name, out int slot) && slot == _onlyNodeRead) continue;
            return Barrier(op);
        }
        return op;
    }

    private Operator PlanSubquery(Operator op, Dictionary<string, int> scope, SubqueryClause sq)
    {
        Dictionary<string, int> inner;
        if (sq.Imports is null || sq.ImportAll) inner = new Dictionary<string, int>(scope, StringComparer.Ordinal);
        else
        {
            inner = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var v in sq.Imports)
            {
                if (!scope.TryGetValue(v, out var s)) throw new CypherSemanticException($"Variable `{v}` not defined");
                inner[v] = s;
            }
        }
        bool r = _readsSinceBarrier, ve = _varExpandSinceBarrier, w = _writesSinceBarrier;
        bool wasWrite = _isWrite;
        _isWrite = false;
        var (innerOp, cols, slots) = PlanBody(sq.Query, inner);
        bool innerWrites = _isWrite;
        _isWrite |= wasWrite;
        _readsSinceBarrier = r;
        _varExpandSinceBarrier = ve;
        _writesSinceBarrier = w || innerWrites;
        if (sq.InTransactions && !innerWrites) { /* allowed, just batching */ }
        for (int i = 0; i < cols.Length; i++)
        {
            if (scope.ContainsKey(cols[i]) && !(inner.TryGetValue(cols[i], out var s) && s == slots[i]))
                throw new CypherSemanticException($"Variable `{cols[i]}` already declared in outer scope");
            scope[cols[i]] = slots[i];
        }
        if (innerWrites && _readsSinceBarrier) op = Barrier(op);
        var batch = sq.InTransactions ? (sq.BatchSize is null ? (Eval)(_ => Value.FromInt(1000)) : Compile(sq.BatchSize, new Dictionary<string, int>())) : null;
        return new ApplyOp(op, innerOp, cols.Length == 0, batch);
    }

    private Operator Barrier(Operator op)
    {
        _readsSinceBarrier = false;
        _varExpandSinceBarrier = false;
        _indexSinceBarrier = false;
        _writesSinceBarrier = false;
        _indexSinceBarrier = false;
        return new EagerOp(op);
    }

    private static Operator Filter(Operator op, Eval pred, string text) => new FilterOp(op, pred, text);

    // ================================================================== projection

    private (Operator, Dictionary<string, int>, string[]) PlanProjection(Operator op, Dictionary<string, int> scope, Projection proj, int[]? fixedSlots)
    {
        var items = new List<ReturnItem>();
        if (proj.Star)
        {
            foreach (var name in scope.Keys.Where(k => !IsAnon(k)).Order(StringComparer.Ordinal))
                items.Add(new ReturnItem(new VarExpr(name) { Text = name }, null, name));
            if (items.Count == 0 && proj.Items.Count == 0)
                throw new CypherSemanticException("RETURN * is not allowed when there are no variables in scope");
        }
        items.AddRange(proj.Items);
        var dup = items.GroupBy(i => i.Name).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) throw new CypherSemanticException($"Multiple result columns with the same name '{dup.Key}'");
        if (fixedSlots != null && fixedSlots.Length != items.Count)
            throw new CypherSemanticException("All sub queries in an UNION must have the same number of return columns");

        var newScope = new Dictionary<string, int>(StringComparer.Ordinal);
        var columns = items.Select(i => i.Name).ToArray();
        bool hasAgg = items.Any(i => ContainsAggregate(i.Expr));
        var oldScope = new CompileScope(scope);
        CompileScope orderScope;

        if (!hasAgg)
        {
            var pSlots = new List<int>();
            var pEvals = new List<Eval>();
            var textSlots = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                int slot;
                if (fixedSlots is null && it.Expr is VarExpr v && (it.Alias is null || it.Alias == v.Name))
                {
                    slot = Slot(v.Name, oldScope);
                }
                else
                {
                    slot = fixedSlots?[i] ?? NewSlot();
                    pSlots.Add(slot);
                    pEvals.Add(Compile(it.Expr, oldScope));
                }
                newScope[it.Name] = slot;
                textSlots.TryAdd(it.Expr.Text, slot);
            }
            if (pSlots.Count > 0) op = new ProjectionOp(op, pSlots.ToArray(), pEvals.ToArray(), string.Join(", ", columns));
            if (proj.Distinct)
            {
                op = new DistinctOp(op, items.Select(i => newScope[i.Name]).ToArray());
                orderScope = new CompileScope(newScope, textSlots);
            }
            else
            {
                var merged = new Dictionary<string, int>(scope, StringComparer.Ordinal);
                foreach (var kv in newScope) merged[kv.Key] = kv.Value;
                orderScope = new CompileScope(merged);
            }
        }
        else
        {
            // ---- aggregation: grouping keys are the items without aggregates
            var keySlots = new List<int>();
            var keyEvals = new List<Eval>();
            var textSlots = new Dictionary<string, int>(StringComparer.Ordinal);
            var aggs = new List<AggSpec>();
            var aggByText = new Dictionary<string, int>(StringComparer.Ordinal);

            void AddAggregates(Expr e)
            {
                var found = new List<Expr>();
                CollectAggregates(e, found);
                foreach (var a in found)
                {
                    if (aggByText.ContainsKey(a.Text)) continue;
                    int slot = NewSlot();
                    aggByText[a.Text] = slot;
                    textSlots[a.Text] = slot;
                    aggs.Add(MakeAgg(a, oldScope, slot));
                }
            }

            var postSlots = new List<int>();
            var postItems = new List<(int Index, Expr Expr)>();
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (ContainsAggregate(it.Expr))
                {
                    AddAggregates(it.Expr);
                    postItems.Add((i, it.Expr));
                    continue;
                }
                int slot;
                if (fixedSlots is null && it.Expr is VarExpr v && (it.Alias is null || it.Alias == v.Name)) slot = Slot(v.Name, oldScope);
                else slot = fixedSlots?[i] ?? NewSlot();
                keySlots.Add(slot);
                keyEvals.Add(Compile(it.Expr, oldScope));
                newScope[it.Name] = slot;
                textSlots.TryAdd(it.Expr.Text, slot);
            }
            if (proj.OrderBy != null)
                foreach (var s in proj.OrderBy) AddAggregates(s.Expr);

            // slots the grouping keys depend on, when the keys are deterministic (see AggregateOp._keyDeps)
            int[]? keyDeps = null;
            var keyExprs = items.Select(it => it.Expr).Where(e => !ContainsAggregate(e)).ToList();
            if (!keyExprs.Any(IsRandom))
                keyDeps = keyExprs.SelectMany(FreeVars)
                    .Where(scope.ContainsKey)
                    .Select(v => scope[v])
                    .Distinct()
                    .ToArray();
            // the expressions computed after the aggregation can read the input variables that are not grouping keys
            // (from the first row of the group): only then the groups keep a snapshot of that row
            bool snapshot = postItems.Any(p => FreeVarsOutsideAggregates(p.Expr).Any(v => scope.ContainsKey(v) && !newScope.ContainsKey(v)));
            op = new AggregateOp(op, keySlots.ToArray(), keyEvals.ToArray(), aggs.ToArray(), snapshot, keyDeps);
            _readsSinceBarrier = false;
            _varExpandSinceBarrier = false;
            _writesSinceBarrier = false;
            _indexSinceBarrier = false;

            // grouping variables remain visible (first-row snapshot) for post-aggregation expressions
            var postVars = new Dictionary<string, int>(scope, StringComparer.Ordinal);
            foreach (var kv in newScope) postVars[kv.Key] = kv.Value;
            var postScope = new CompileScope(postVars, textSlots);
            var pSlots = new List<int>();
            var pEvals = new List<Eval>();
            foreach (var (index, expr) in postItems)
            {
                var it = items[index];
                int slot;
                if (fixedSlots is null && aggByText.TryGetValue(expr.Text, out var direct)) slot = direct;
                else
                {
                    slot = fixedSlots?[index] ?? NewSlot();
                    pSlots.Add(slot);
                    pEvals.Add(Compile(expr, postScope));
                }
                newScope[it.Name] = slot;
                textSlots.TryAdd(expr.Text, slot);
            }
            if (pSlots.Count > 0) op = new ProjectionOp(op, pSlots.ToArray(), pEvals.ToArray(), string.Join(", ", columns));
            if (proj.Distinct) op = new DistinctOp(op, items.Select(i => newScope[i.Name]).ToArray());
            var orderVars = new Dictionary<string, int>(newScope, StringComparer.Ordinal);
            orderScope = new CompileScope(orderVars, textSlots);
        }

        // ---- ORDER BY / SKIP / LIMIT
        var empty = new CompileScope(new Dictionary<string, int>());
        Eval? skip = proj.Skip is null ? null : Compile(proj.Skip, empty);
        Eval? limit = proj.Limit is null ? null : Compile(proj.Limit, empty);
        if (proj.OrderBy != null)
        {
            var keys = proj.OrderBy.Select(s => new SortKey(Compile(s.Expr, orderScope), s.Descending)).ToArray();
            Eval? top = null;
            if (limit != null)
            {
                var l = limit;
                var sk = skip;
                top = sk is null ? l : ctx => ExprOps.Add(l(ctx), sk(ctx));
            }
            op = new SortOp(op, keys, top);
            _readsSinceBarrier = false;
            _varExpandSinceBarrier = false;
            _writesSinceBarrier = false;
            _indexSinceBarrier = false;
        }
        if (skip != null) op = new SkipOp(op, skip);
        if (limit != null) op = new LimitOp(op, limit);
        return (op, newScope, columns);
    }

    private AggSpec MakeAgg(Expr e, CompileScope scope, int slot)
    {
        if (e is CountStarExpr) return new AggSpec(AggKind.CountStar, null, null, false, slot, e.Text);
        var f = (FuncExpr)e;
        var kind = AggSpec.Parse(f.Name)!.Value;
        foreach (var a in f.Args)
            if (ContainsAggregate(a)) throw new CypherSemanticException("Cannot nest aggregate functions");
        bool percentile = kind is AggKind.PercentileCont or AggKind.PercentileDisc;
        int expected = percentile ? 2 : 1;
        if (f.Args.Count != expected) throw new CypherSemanticException($"{f.Name}() expects {expected} argument(s)");
        var arg = Compile(f.Args[0], scope);
        var param = percentile ? Compile(f.Args[1], scope) : null;
        return new AggSpec(kind, arg, param, f.Distinct, slot, e.Text);
    }

    // ================================================================== MATCH

    private Operator PlanMatch(Operator op, Dictionary<string, int> scope, MatchClause m)
    {
        if (!m.Optional) return PlanPatternMatch(op, scope, m.Pattern, m.Where, nested: false);
        var inner = new Dictionary<string, int>(scope, StringComparer.Ordinal);
        var innerPlan = PlanPatternMatch(new StartOp(), inner, m.Pattern, m.Where, nested: false);
        var newSlots = new List<int>();
        foreach (var kv in inner)
        {
            if (scope.ContainsKey(kv.Key)) continue;
            scope[kv.Key] = kv.Value;
            newSlots.Add(kv.Value);
        }
        return new OptionalOp(op, innerPlan, newSlots.ToArray());
    }

    private sealed class Pred(Expr expr, HashSet<string> deps)
    {
        public readonly Expr Expr = expr;
        public readonly HashSet<string> Deps = deps;
        public bool Used;
    }

    private sealed class MatchState
    {
        public required Dictionary<string, int> Scope;
        public required List<Pred> Preds;
        /// <summary>Labels every node variable must have.</summary>
        public required Dictionary<string, List<string>> Labels;
        /// <summary>Disjunctions (at least one of) per node variable.</summary>
        public required Dictionary<string, List<string>> AnyLabels;
        /// <summary>Dynamic labels per node variable, with the predicate that tests them.</summary>
        public required Dictionary<string, List<(LabelDynamic Label, Pred Pred)>> Dynamic;
        public required List<int> ClauseRels;
    }

    private Operator PlanPatternMatch(Operator op, Dictionary<string, int> scope, List<PatternPart> parts, Expr? where, bool nested)
    {
        foreach (var part in parts)
        {
            foreach (var n in part.Nodes) n.Variable ??= Anon();
            foreach (var r in part.Rels)
            {
                r.Variable ??= Anon();
                // which end of a relationship is read first depends on the statistics: the expression cannot
                foreach (var d in r.DynamicTypes ?? [])
                    if (!BoundIn(FreeVars(d.Names), scope))
                        throw new CypherSemanticException($"The relationship type {d} can only use variables defined by the previous clauses");
            }
        }
        var preds = new List<Pred>();
        if (where != null)
            foreach (var c in SplitAnd(where)) preds.Add(new Pred(c, FreeVars(c)));

        var labels = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var anyLabels = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var dynamic = new Dictionary<string, List<(LabelDynamic, Pred)>>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            foreach (var n in part.Nodes)
            {
                var v = n.Variable!;
                _labelsRead.UnionWith(n.Labels);
                if (!labels.TryGetValue(v, out var l)) labels[v] = l = new List<string>();
                foreach (var x in n.Labels) if (!l.Contains(x)) l.Add(x);
                var target = new VarExpr(v) { Text = v };
                if (n.AnyLabels != null)
                {
                    anyLabels.TryAdd(v, n.AnyLabels);
                    LabelExpression or = new LabelName(n.AnyLabels[0]);
                    for (int i = 1; i < n.AnyLabels.Count; i++) or = new LabelOr(or, new LabelName(n.AnyLabels[i]));
                    preds.Add(new Pred(new LabelCheckExpr(target, [], or) { Text = v + ":" + or }, [v]));
                }
                if (n.Residual != null) preds.Add(LabelPred(target, n.Residual));
                foreach (var d in n.Dynamic ?? [])
                {
                    var pred = LabelPred(target, d);
                    preds.Add(pred);
                    if (!dynamic.TryGetValue(v, out var ds)) dynamic[v] = ds = [];
                    ds.Add((d, pred));
                }
                AddInlineProps(preds, v, n.Props);
            }
            foreach (var r in part.Rels)
                if (!r.VarLength) AddInlineProps(preds, r.Variable!, r.Props);
        }
        foreach (var (v, l) in labels)
        {
            if (l.Count == 0 || !scope.ContainsKey(v)) continue;
            var target = new VarExpr(v) { Text = v };
            preds.Add(new Pred(new LabelCheckExpr(target, l.ToList()) { Text = v + ":" + string.Join(":", l) }, [v]));
            l.Clear();
        }
        foreach (var v in anyLabels.Keys.ToList())
            if (scope.ContainsKey(v)) anyLabels.Remove(v);

        var st = new MatchState { Scope = scope, Preds = preds, Labels = labels, AnyLabels = anyLabels, Dynamic = dynamic, ClauseRels = new List<int>() };
        var remaining = new List<PatternPart>(parts);
        op = ApplyFilters(op, st);
        while (remaining.Count > 0)
        {
            int pick = remaining.FindIndex(p => p.Nodes.Any(n => scope.ContainsKey(n.Variable!)));
            if (pick < 0)
            {
                double best = double.MaxValue;
                for (int i = 0; i < remaining.Count; i++)
                {
                    foreach (var n in remaining[i].Nodes)
                    {
                        var c = ChooseLeaf(n, st).Cost;
                        if (c < best) { best = c; pick = i; }
                    }
                }
            }
            var part = remaining[pick];
            remaining.RemoveAt(pick);
            op = PlanPart(op, part, st);
        }
        var leftovers = preds.Where(p => !p.Used).ToList();
        foreach (var p in leftovers)
        {
            p.Used = true;
            op = Filter(op, Compile(p.Expr, scope), p.Expr.Text);
        }
        return op;
    }

    private static Pred LabelPred(VarExpr target, LabelExpression e)
    {
        var check = new LabelCheckExpr(target, [], e) { Text = target.Name + ":" + e };
        return new Pred(check, FreeVars(check));
    }

    private static void AddInlineProps(List<Pred> preds, string variable, Expr? props)
    {
        if (props is null) return;
        if (props is not MapExpr map)
            throw new CypherSemanticException("Parameter maps cannot be used in MATCH patterns; use a WHERE clause instead");
        for (int i = 0; i < map.Keys.Count; i++)
        {
            var target = new VarExpr(variable) { Text = variable };
            var prop = new PropertyExpr(target, map.Keys[i]) { Text = variable + "." + map.Keys[i] };
            var eq = new BinaryExpr(BinOp.Eq, prop, map.Values[i]) { Text = prop.Text + " = " + map.Values[i].Text };
            var deps = FreeVars(map.Values[i]);
            deps.Add(variable);
            preds.Add(new Pred(eq, deps));
        }
    }

    private Operator ApplyFilters(Operator op, MatchState st)
    {
        List<Pred>? ready = null;
        foreach (var p in st.Preds)
        {
            if (p.Used || !p.Deps.All(st.Scope.ContainsKey)) continue;
            p.Used = true;
            (ready ??= new List<Pred>()).Add(p);
        }
        if (ready is null) return op;
        var evals = ready.Select(p => Compile(p.Expr, st.Scope)).ToArray();
        var text = string.Join(" AND ", ready.Select(p => p.Expr.Text));
        if (evals.Length == 1) return Filter(op, evals[0], text);
        return Filter(op, ctx =>
        {
            foreach (var e in evals)
            {
                var v = e(ctx);
                if (v.Kind != ValueKind.Boolean || v.Num == 0) return Value.False;
            }
            return Value.True;
        }, text);
    }

    private enum LeafKind { AllNodes, Label, LabelAny, Index, Id, Dynamic }

    private sealed class Leaf
    {
        public LeafKind Kind;
        public double Cost;
        public SeekMode Mode;
        public Expr? Value;
        public Expr? Low, High;
        public bool LowInclusive, HighInclusive;
        public string? Label;
        public string? Key;
        public string Desc = "";
        /// <summary>Seeks to try at execution time, when the labels are known, most selective first.</summary>
        public List<Leaf> Seeks = [];
    }

    private static bool BoundIn(HashSet<string> deps, Dictionary<string, int> scope) => deps.All(scope.ContainsKey);

    private static BinOp Mirror(BinOp op) => op switch
    {
        BinOp.Lt => BinOp.Gt,
        BinOp.Gt => BinOp.Lt,
        BinOp.Le => BinOp.Ge,
        BinOp.Ge => BinOp.Le,
        _ => op,
    };

    /// <summary>Normalizes "v.key OP expr" / "expr OP v.key" where expr only depends on bound variables.</summary>
    private static (string Key, BinOp Op, Expr Other)? PropertyPredicate(Expr e, string v, Dictionary<string, int> scope)
    {
        if (e is not BinaryExpr be) return null;
        if (be.Op is not (BinOp.Eq or BinOp.In or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge or BinOp.StartsWith)) return null;
        if (be.Left is PropertyExpr { Target: VarExpr lv } lp && lv.Name == v)
        {
            var deps = FreeVars(be.Right);
            if (!deps.Contains(v) && BoundIn(deps, scope)) return (lp.Key, be.Op, be.Right);
        }
        if (be.Op is BinOp.In or BinOp.StartsWith) return null;
        if (be.Right is PropertyExpr { Target: VarExpr rv } rp && rv.Name == v)
        {
            var deps = FreeVars(be.Left);
            if (!deps.Contains(v) && BoundIn(deps, scope)) return (rp.Key, Mirror(be.Op), be.Left);
        }
        return null;
    }

    private Leaf ChooseLeaf(NodePattern node, MatchState st)
    {
        var v = node.Variable!;
        var labels = st.Labels.TryGetValue(v, out var l) ? l : [];
        var best = new Leaf { Kind = LeafKind.AllNodes, Cost = _store.NodeCount * 1.2 + 10 };
        // for a label not known yet (null) the average
        double LabelCount(string? name)
        {
            if (name is null) return (double)_store.NodeCount / Math.Max(1, _store.Labels.Count);
            int id = _store.Labels.Lookup(name);
            return id < 0 ? 0 : _store.LabelCount(id);
        }
        foreach (var lbl in labels)
        {
            double c = LabelCount(lbl);
            if (c < best.Cost) best = new Leaf { Kind = LeafKind.Label, Cost = c };
        }
        if (labels.Count == 0 && st.AnyLabels.TryGetValue(v, out var any))
        {
            double c = any.Sum(LabelCount) + 1;
            if (c < best.Cost) best = new Leaf { Kind = LeafKind.LabelAny, Cost = c };
        }
        // dynamic labels that can be resolved before reading the node
        var dynamic = DynamicLabels(v, st);
        var seeks = new List<Leaf>();
        var catalog = _store.Catalog;
        foreach (var p in st.Preds)
        {
            if (p.Used) continue;
            // id(n) = x / id(n) IN list
            if (p.Expr is BinaryExpr { Op: BinOp.Eq or BinOp.In } ide)
            {
                foreach (var (self, other, swapped) in new[] { (ide.Left, ide.Right, false), (ide.Right, ide.Left, true) })
                {
                    if (ide.Op == BinOp.In && swapped) continue;
                    if (self is not FuncExpr { Name: "id", Args: [VarExpr iv] } || iv.Name != v) continue;
                    var od = FreeVars(other);
                    if (od.Contains(v) || !BoundIn(od, st.Scope)) continue;
                    double c = ide.Op == BinOp.In ? (other is ListExpr le ? le.Items.Count : 10) : 1;
                    if (c < best.Cost) best = new Leaf { Kind = LeafKind.Id, Cost = c, Value = other };
                }
            }
            if (PropertyPredicate(p.Expr, v, st.Scope) is not { } pp) continue;
            int key = _store.PropKeys.Lookup(pp.Key);
            if (key < 0) continue;
            if (dynamic.Count > 0 && Array.Exists(catalog.Indexes, ix => ix.Key == key)) seeks.Add(SeekLeaf(p, pp, v, st, LabelCount(null), false));
            foreach (var lbl in labels)
            {
                int lid = _store.Labels.Lookup(lbl);
                if (lid < 0 || catalog.Find(lid, key) is not { } ix) continue;
                var cand = SeekLeaf(p, pp, v, st, LabelCount(lbl), ix.Unique);
                if (cand.Cost < best.Cost)
                {
                    cand.Kind = LeafKind.Index;
                    cand.Label = lbl;
                    best = cand;
                }
            }
        }
        if (dynamic.Count > 0)
        {
            seeks.Sort((a, b) => a.Cost.CompareTo(b.Cost));
            double c = LabelCount(null) + 1;
            if (best.Kind is LeafKind.Label or LeafKind.LabelAny) c = Math.Min(c, best.Cost); // all the labels are used together
            if (seeks.Count > 0) c = Math.Min(c, seeks[0].Cost);
            if (c <= best.Cost) best = new Leaf { Kind = LeafKind.Dynamic, Cost = c, Seeks = seeks };
        }
        return best;
    }

    /// <summary>The index seek for a predicate on a property, on a label with <paramref name="n"/> nodes.</summary>
    private static Leaf SeekLeaf(Pred p, (string Key, BinOp Op, Expr Other) pp, string v, MatchState st, double n, bool unique)
    {
        Leaf cand;
        switch (pp.Op)
        {
            case BinOp.Eq:
                cand = new Leaf { Mode = SeekMode.Equal, Cost = unique ? 0.5 : 1 + n / 1000.0, Value = pp.Other, Desc = "= " + pp.Other.Text };
                break;
            case BinOp.In:
                cand = new Leaf { Mode = SeekMode.In, Cost = (pp.Other is ListExpr le ? le.Items.Count : 10) * (unique ? 0.5 : 1 + n / 1000.0), Value = pp.Other, Desc = "IN " + pp.Other.Text };
                break;
            case BinOp.StartsWith:
                cand = new Leaf { Mode = SeekMode.Prefix, Cost = 2 + n * 0.05, Value = pp.Other, Desc = "STARTS WITH " + pp.Other.Text };
                break;
            default:
                {
                    // range: combine with a matching bound on the other side if present
                    cand = new Leaf { Mode = SeekMode.Range, Cost = 2 + n * 0.3 };
                    void Bound(BinOp op, Expr other)
                    {
                        if (op is BinOp.Gt or BinOp.Ge) { cand.Low ??= other; if (cand.Low == other) cand.LowInclusive = op == BinOp.Ge; }
                        else { cand.High ??= other; if (cand.High == other) cand.HighInclusive = op == BinOp.Le; }
                    }
                    Bound(pp.Op, pp.Other);
                    foreach (var q in st.Preds)
                    {
                        if (q == p || q.Used || PropertyPredicate(q.Expr, v, st.Scope) is not { } qq || qq.Key != pp.Key) continue;
                        if (qq.Op is BinOp.Lt or BinOp.Le or BinOp.Gt or BinOp.Ge) Bound(qq.Op, qq.Other);
                    }
                    if (cand.Low != null && cand.High != null) cand.Cost = 2 + n * 0.1;
                    cand.Desc = (cand.Low != null ? (cand.LowInclusive ? ">= " : "> ") + cand.Low.Text : "") +
                                (cand.Low != null && cand.High != null ? " AND " : "") +
                                (cand.High != null ? (cand.HighInclusive ? "<= " : "< ") + cand.High.Text : "");
                    break;
                }
        }
        cand.Key = pp.Key;
        return cand;
    }

    /// <summary>The unused predicates on dynamic labels of a node that only need variables already bound.</summary>
    private static List<(LabelDynamic Label, Pred Pred)> DynamicLabels(string v, MatchState st) =>
        st.Dynamic.TryGetValue(v, out var all) ? all.FindAll(d => !d.Pred.Used && BoundIn(FreeVars(d.Label.Names), st.Scope)) : [];

    private IndexSeek CompileSeek(Leaf leaf, MatchState st) => new(new TokenRef(leaf.Key!, TokenKind.PropKey), leaf.Mode,
        leaf.Value is null ? null : Compile(leaf.Value, st.Scope),
        leaf.Low is null ? null : Compile(leaf.Low, st.Scope), leaf.LowInclusive,
        leaf.High is null ? null : Compile(leaf.High, st.Scope), leaf.HighInclusive, leaf.Desc);

    private Operator BuildLeaf(Operator op, NodePattern node, MatchState st)
    {
        var v = node.Variable!;
        var leaf = ChooseLeaf(node, st);
        int slot = NewSlot();
        var labelNames = st.Labels.TryGetValue(v, out var l) ? l : [];
        var labels = labelNames.Select(x => new TokenRef(x, TokenKind.Label)).ToArray();
        _onlyNodeRead = !_readsSinceBarrier && AtMostOneRow(op) ? slot : -1;
        _readsSinceBarrier = true;
        switch (leaf.Kind)
        {
            case LeafKind.AllNodes:
                op = new AllNodesScanOp(op, slot, v);
                break;
            case LeafKind.Label:
                op = new LabelScanOp(op, slot, v, labels, []);
                break;
            case LeafKind.LabelAny:
                op = new LabelScanOp(op, slot, v, [], st.AnyLabels[v].Select(x => new TokenRef(x, TokenKind.Label)).ToArray());
                break;
            case LeafKind.Index:
                _indexSinceBarrier = true;
                op = new NodeIndexSeekOp(op, slot, v, labels, new TokenRef(leaf.Label!, TokenKind.Label), CompileSeek(leaf, st));
                break;
            case LeafKind.Dynamic:
                {
                    var any = (st.AnyLabels.TryGetValue(v, out var a) ? a : []).Select(x => new TokenRef(x, TokenKind.Label)).ToArray();
                    var dynamic = new List<DynamicTokens>();
                    bool hasAny = any.Length > 0, deterministic = true;
                    foreach (var (label, pred) in DynamicLabels(v, st))
                    {
                        if (label.Any && hasAny) continue; // stays a filter
                        hasAny |= label.Any;
                        pred.Used = true;
                        deterministic &= !IsRandom(label.Names);
                        dynamic.Add(Dynamic(label, TokenKind.Label, new CompileScope(st.Scope)));
                    }
                    _anyLabelRead = true;
                    if (leaf.Seeks.Count > 0) _indexSinceBarrier = true;
                    op = new DynamicLabelScanOp(op, slot, v, labels, any, dynamic.ToArray(), leaf.Seeks.Select(s => CompileSeek(s, st)).ToArray(), deterministic);
                    break;
                }
            case LeafKind.Id:
                op = new NodeByIdSeekOp(op, slot, v, Compile(leaf.Value!, st.Scope));
                if (labels.Length > 0)
                {
                    var lbls = labels;
                    op = Filter(op, ctx => ExprOps.HasLabels(ctx, ctx.Row[slot], lbls), v + LabelUtil.Format(labels));
                }
                break;
        }
        st.Scope[v] = slot;
        return ApplyFilters(op, st);
    }

    private Operator PlanPart(Operator op, PatternPart part, MatchState st)
    {
        var scope = st.Scope;
        if (part.Shortest != ShortestKind.None) return PlanShortest(op, part, st);
        var nodes = part.Nodes;
        int start = nodes.FindIndex(n => scope.ContainsKey(n.Variable!));
        if (start < 0)
        {
            double best = double.MaxValue;
            for (int i = 0; i < nodes.Count; i++)
            {
                var c = ChooseLeaf(nodes[i], st).Cost;
                if (c < best) { best = c; start = i; }
            }
            op = BuildLeaf(op, nodes[start], st);
        }
        for (int i = start; i < nodes.Count - 1; i++) op = PlanStep(op, part.Rels[i], nodes[i], nodes[i + 1], true, st);
        for (int i = start; i > 0; i--) op = PlanStep(op, part.Rels[i - 1], nodes[i], nodes[i - 1], false, st);
        if (part.PathVariable != null)
        {
            int slot = NewSlot();
            op = new BuildPathOp(op, slot, nodes.Select(n => scope[n.Variable!]).ToArray(), part.Rels.Select(r => scope[r.Variable!]).ToArray());
            scope[part.PathVariable] = slot;
            op = ApplyFilters(op, st);
        }
        return op;
    }

    private static Direction Flip(Direction d) => d switch
    {
        Direction.Out => Direction.In,
        Direction.In => Direction.Out,
        _ => Direction.Both,
    };

    private Operator PlanStep(Operator op, RelPattern rel, NodePattern from, NodePattern to, bool forward, MatchState st)
    {
        var scope = st.Scope;
        var dir = forward ? rel.Dir : Flip(rel.Dir);
        int fromSlot = scope[from.Variable!];
        bool toBound = scope.TryGetValue(to.Variable!, out int toSlot);
        if (!toBound) toSlot = NewSlot();
        var types = CompileTypes(rel, scope);
        var toLabels = toBound ? [] : (st.Labels.TryGetValue(to.Variable!, out var l) ? l : []).Select(x => new TokenRef(x, TokenKind.Label)).ToArray();
        bool relBound = scope.TryGetValue(rel.Variable!, out int boundRel);
        int relSlot = NewSlot();
        var uniq = st.ClauseRels.ToArray();
        string arrowL = dir == Direction.In ? "<-" : "-", arrowR = dir == Direction.Out ? "->" : "-";
        string desc = $"({from.Variable}){arrowL}[{(IsAnon(rel.Variable!) ? "" : rel.Variable)}{types}{(rel.VarLength ? $"*{rel.Min}..{rel.Max}" : "")}]{arrowR}({to.Variable}{LabelUtil.Format(toLabels)})";
        if (rel.VarLength)
        {
            (TokenRef, Eval)[] filter = [];
            if (rel.Props is MapExpr pm)
                filter = pm.Keys.Select((k, i) => (new TokenRef(k, TokenKind.PropKey), Compile(pm.Values[i], scope))).ToArray();
            else if (rel.Props != null) throw new CypherSemanticException("Parameter maps cannot be used in MATCH patterns");
            int min = rel.Min ?? 1, max = rel.Max ?? -1;
            if (max >= 0 && min > max) throw new CypherSemanticException("Invalid variable length range: min > max");
            op = new VarExpandOp(op, fromSlot, relSlot, toSlot, dir, types, toLabels, toBound, uniq, min, max, filter, !forward, desc);
            _varExpandSinceBarrier = true;
        }
        else
        {
            op = new ExpandOp(op, fromSlot, relSlot, toSlot, dir, types, toLabels, toBound, uniq, desc);
        }
        _readsSinceBarrier = true;
        _onlyNodeRead = -1;
        if (!relBound) st.ClauseRels.Add(relSlot);
        if (!toBound) scope[to.Variable!] = toSlot;
        if (relBound)
        {
            int a = relSlot, b = boundRel;
            op = Filter(op, ctx => ExprOps.Eq(ctx.Row[a], ctx.Row[b]), rel.Variable!);
        }
        else scope[rel.Variable!] = relSlot;
        return ApplyFilters(op, st);
    }

    private RelTypes CompileTypes(RelPattern rel, Dictionary<string, int> scope) => new(
        rel.Types.Select(t => new TokenRef(t, TokenKind.RelType)).ToArray(),
        (rel.DynamicTypes ?? []).Select(d => Dynamic(d, TokenKind.RelType, new CompileScope(scope))).ToArray());

    private Operator PlanShortest(Operator op, PatternPart part, MatchState st)
    {
        var scope = st.Scope;
        var a = part.Nodes[0];
        var b = part.Nodes[1];
        var rel = part.Rels[0];
        if (!scope.ContainsKey(a.Variable!)) op = BuildLeaf(op, a, st);
        if (!scope.ContainsKey(b.Variable!)) op = BuildLeaf(op, b, st);
        int relSlot = NewSlot();
        int pathSlot = part.PathVariable != null ? NewSlot() : -1;
        var types = CompileTypes(rel, scope);
        int min = rel.VarLength ? rel.Min ?? 1 : 1;
        int max = rel.VarLength ? rel.Max ?? -1 : 1;
        if (min > 1) throw new CypherSemanticException("shortestPath only supports a minimal length of 0 or 1");
        op = new ShortestPathOp(op, scope[a.Variable!], scope[b.Variable!], relSlot, pathSlot, rel.Dir, types, min, max,
            part.Shortest == ShortestKind.AllShortest);
        _readsSinceBarrier = true;
        _onlyNodeRead = -1;
        _varExpandSinceBarrier = true;
        scope[rel.Variable!] = relSlot;
        if (part.PathVariable != null) scope[part.PathVariable] = pathSlot;
        return ApplyFilters(op, st);
    }

    // ================================================================== updates

    private CreateSpec BuildCreateSpec(List<PatternPart> parts, HashSet<string> boundBefore, Dictionary<string, int> scope, bool merge)
    {
        var nodes = new List<CreateNodeSpec>();
        var rels = new List<CreateRelSpec>();
        var paths = new List<PathSpec>();
        var created = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (part.Shortest != ShortestKind.None) throw new CypherSemanticException("shortestPath cannot be used in CREATE/MERGE");
            foreach (var n in part.Nodes)
            {
                var name = n.Variable ??= Anon();
                if (boundBefore.Contains(name))
                {
                    if (!merge && (n.HasLabels || n.Props != null))
                        throw new CypherSemanticException($"Can't create node `{name}` with labels or properties here. The variable is already declared in this context");
                    continue;
                }
                if (created.Contains(name))
                {
                    if (n.HasLabels || n.Props != null)
                        throw new CypherSemanticException($"Can't create node `{name}` twice with labels or properties");
                    continue;
                }
                created.Add(name);
                if (n.AnyLabels != null || n.Residual != null || n.Dynamic is { } ds && ds.Exists(d => d.Any))
                    throw new CypherSemanticException("Only plain labels and $(...) can be used in CREATE/MERGE");
                // compiled before the variable exists: the node cannot depend on itself
                var dynamic = (n.Dynamic ?? []).Select(d => Dynamic(d, TokenKind.Label, new CompileScope(scope))).ToArray();
                if (!scope.TryGetValue(name, out var slot)) scope[name] = slot = NewSlot();
                var props = n.Props is null ? null : CompileProps(n.Props, scope);
                nodes.Add(new CreateNodeSpec(slot, n.Labels.Distinct().Select(x => new TokenRef(x, TokenKind.Label)).ToArray(), dynamic, props));
            }
            for (int i = 0; i < part.Rels.Count; i++)
            {
                var r = part.Rels[i];
                var name = r.Variable ??= Anon();
                if (boundBefore.Contains(name))
                {
                    if (merge) continue;
                    throw new CypherSemanticException($"Can't create relationship `{name}`: the variable is already declared in this context");
                }
                if (r.VarLength) throw new CypherSemanticException("Variable length relationships cannot be used in CREATE/MERGE");
                if (r.Types.Count + (r.DynamicTypes?.Count ?? 0) != 1 || r.DynamicTypes is [{ Any: true }])
                    throw new CypherSemanticException("A single relationship type must be specified for CREATE/MERGE");
                if (r.Dir == Direction.Both && !merge)
                    throw new CypherSemanticException("Only directed relationships are supported in CREATE");
                int fromSlot = scope[part.Nodes[i].Variable!];
                int toSlot = scope[part.Nodes[i + 1].Variable!];
                if (r.Dir == Direction.In) (fromSlot, toSlot) = (toSlot, fromSlot);
                if (!scope.TryGetValue(name, out var slot)) scope[name] = slot = NewSlot();
                var props = r.Props is null ? null : CompileProps(r.Props, scope);
                rels.Add(new CreateRelSpec(slot, fromSlot, toSlot, r.Types.Count > 0 ? new TokenRef(r.Types[0], TokenKind.RelType) : null,
                    r.DynamicTypes is [var type] ? Dynamic(type, TokenKind.RelType, new CompileScope(scope)) : null, props));
            }
            if (part.PathVariable != null)
            {
                if (!scope.TryGetValue(part.PathVariable, out var ps)) scope[part.PathVariable] = ps = NewSlot();
                paths.Add(new PathSpec(ps, part.Nodes.Select(n => scope[n.Variable!]).ToArray(), part.Rels.Select(x => scope[x.Variable!]).ToArray()));
            }
        }
        return new CreateSpec(nodes.ToArray(), rels.ToArray(), paths.ToArray());
    }

    /// <summary>Literal maps compile straight into a PropertyMap builder (no intermediate dictionary per row).</summary>
    private PropsBuilder CompileProps(Expr props, Dictionary<string, int> scope)
    {
        if (props is MapExpr m)
        {
            var keys = m.Keys.Select(k => new TokenRef(k, TokenKind.PropKey)).ToArray();
            var vals = m.Values.Select(v => Compile(v, scope)).ToArray();
            return ctx =>
            {
                PropertyMap? pm = null;
                for (int i = 0; i < keys.Length; i++)
                {
                    var v = vals[i](ctx);
                    if (v.IsNull) continue;
                    StoreTx.ValidatePropertyValue(v);
                    (pm ??= new PropertyMap(keys.Length)).Set(keys[i].GetOrCreate(ctx.Store), v);
                }
                return pm;
            };
        }
        var e = Compile(props, scope);
        return ctx => Mutations.BuildProps(ctx, e(ctx));
    }

    private Operator PlanMerge(Operator op, Dictionary<string, int> scope, MergeClause mc)
    {
        op = BeforeLabelWrite(BeforeWrite(op), mc.OnCreate.Concat(mc.OnMatch), scope);
        MarkWrite();
        if (_varExpandSinceBarrier) op = Barrier(op);
        var part = mc.Part;
        foreach (var n in part.Nodes)
            if (n.Props != null && n.Props is not MapExpr) throw new CypherSemanticException("Parameter maps cannot be used in MERGE patterns; use {key: $value}");
        var boundBefore = new HashSet<string>(scope.Keys, StringComparer.Ordinal);
        var inner = new Dictionary<string, int>(scope, StringComparer.Ordinal);
        bool r = _readsSinceBarrier, v = _varExpandSinceBarrier;
        var match = PlanPatternMatch(new StartOp(), inner, [part], null, nested: true);
        _readsSinceBarrier = r;
        _varExpandSinceBarrier = v;
        var spec = BuildCreateSpec([part], boundBefore, inner, merge: true);
        foreach (var kv in inner) scope[kv.Key] = kv.Value;
        var onCreate = CompileSetItems(mc.OnCreate, scope);
        var onMatch = CompileSetItems(mc.OnMatch, scope);
        return new MergeOp(op, match, spec, onCreate, onMatch);
    }

    /// <summary>
    /// Compiles the items of a SET or REMOVE. Consecutive plain properties of one variable become a single write, as
    /// long as each value would be the same if evaluated before the previous assignments (<see cref="ReadsOnlyOther"/>).
    /// </summary>
    private CompiledSetItem[] CompileSetItems(List<SetItem> items, Dictionary<string, int> scope)
    {
        var res = new List<CompiledSetItem>(items.Count);
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < items.Count;)
        {
            int end = i + 1;
            if (items[i] is { Kind: SetKind.Property, Target: VarExpr target })
            {
                assigned.Clear();
                assigned.Add(items[i].Key!);
                while (end < items.Count && items[end] is { Kind: SetKind.Property, Target: VarExpr t } it && t.Name == target.Name
                    && (it.Value is null || ReadsOnlyOther(it.Value, assigned)) && assigned.Add(it.Key!)) end++;
            }
            res.Add(end == i + 1
                ? CompileSetItem(items[i], scope)
                : new CompiledSetItem(SetKind.Property, Compile(items[i].Target, scope), null, null, null)
                {
                    Group = items[i..end]
                        .Select(it => (new TokenRef(it.Key!, TokenKind.PropKey), it.Value is null ? null : Compile(it.Value, scope)))
                        .ToArray(),
                });
            i = end;
        }
        return res.ToArray();
    }

    /// <summary>Functions of plain values: they never read the properties of an entity passed as an argument.</summary>
    private static readonly HashSet<string> ValueFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "coalesce", "toInteger", "toFloat", "toString", "toBoolean", "toUpper", "toLower", "trim", "abs", "round",
        "date", "datetime", "localdatetime", "time", "localtime", "duration", "timestamp",
    };

    /// <summary>True when the expression certainly does not depend on the given properties, whatever entity they belong to.</summary>
    private static bool ReadsOnlyOther(Expr e, HashSet<string> keys) => e switch
    {
        LiteralExpr or ParamExpr or VarExpr => true,
        PropertyExpr p => !keys.Contains(p.Key) && ReadsOnlyOther(p.Target, keys),
        FuncExpr f => ValueFunctions.Contains(f.Name) && f.Args.All(a => ReadsOnlyOther(a, keys)),
        BinaryExpr or UnaryExpr or IsNullExpr or ListExpr or MapExpr or CaseExpr => e.Children.All(c => ReadsOnlyOther(c, keys)),
        _ => false,
    };

    private CompiledSetItem CompileSetItem(SetItem it, Dictionary<string, int> scope)
    {
        if (it.Kind == SetKind.Property && it.Target is PropertyExpr)
        {
            // n.a.b.c: nested maps are allowed as property values, so this updates key path [b, c] of property a
            var keys = new List<string> { it.Key! };
            var root = it.Target;
            while (root is PropertyExpr pe)
            {
                keys.Add(pe.Key);
                root = pe.Target;
            }
            keys.Reverse();
            return new CompiledSetItem(it.Kind, Compile(root, scope), new TokenRef(keys[0], TokenKind.PropKey),
                it.Value is null ? null : Compile(it.Value, scope), null, keys.Skip(1).ToArray());
        }
        var target = Compile(it.Target, scope);
        return it.Kind switch
        {
            SetKind.Property => new CompiledSetItem(it.Kind, target, new TokenRef(it.Key!, TokenKind.PropKey),
                it.Value is null ? null : Compile(it.Value, scope), null),
            SetKind.Labels => new CompiledSetItem(it.Kind, target, null, null, it.Labels!.Select(l => new TokenRef(l, TokenKind.Label)).ToArray())
            {
                DynamicLabels = (it.DynamicLabels ?? []).Select(d => Dynamic(d, TokenKind.Label, new CompileScope(scope))).ToArray(),
            },
            _ => new CompiledSetItem(it.Kind, target, null, Compile(it.Value!, scope), null),
        };
    }
}
