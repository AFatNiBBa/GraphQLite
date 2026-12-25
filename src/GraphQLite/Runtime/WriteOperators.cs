using GraphQLite.Cypher;
using GraphQLite.Storage;

namespace GraphQLite.Runtime;

/// <summary><c>Ahead</c> is the slot where an <see cref="EncodeAheadOp"/> may have left the properties, or -1.</summary>
internal sealed record CreateNodeSpec(int Slot, TokenRef[] Labels, DynamicTokens[] Dynamic, PropsBuilder? Props, int Ahead);
/// <summary>Either <c>Type</c> or <c>Dynamic</c> is null. For <c>Ahead</c> see <see cref="CreateNodeSpec"/>.</summary>
internal sealed record CreateRelSpec(int Slot, int FromSlot, int ToSlot, TokenRef? Type, DynamicTokens? Dynamic, PropsBuilder? Props, int Ahead);
internal sealed record PathSpec(int PathSlot, int[] NodeSlots, int[] RelSlots);

internal sealed class CreateSpec(CreateNodeSpec[] nodes, CreateRelSpec[] rels, PathSpec[] paths)
{
    public readonly CreateNodeSpec[] Nodes = nodes;
    public readonly CreateRelSpec[] Rels = rels;
    public readonly PathSpec[] Paths = paths;

    public void Execute(ExecContext ctx)
    {
        var store = ctx.Store;
        var row = ctx.Row;
        foreach (var n in Nodes)
        {
            int[]? labels = null;
            if (n.Labels.Length > 0)
            {
                labels = new int[n.Labels.Length];
                for (int i = 0; i < labels.Length; i++) labels[i] = n.Labels[i].GetOrCreate(store);
            }
            foreach (var d in n.Dynamic) labels = [.. labels ?? [], .. d.Resolve(ctx, create: true)];
            var props = Props(ctx, n.Props, n.Ahead, out int count);
            long id = store.CreateNode(labels, props);
            ctx.Stats.NodesCreated++;
            ctx.Stats.LabelsAdded += labels?.Distinct().Count() ?? 0;
            ctx.Stats.PropertiesSet += count;
            row[n.Slot] = Value.FromNodeId(id);
        }
        foreach (var r in Rels)
        {
            var a = row[r.FromSlot];
            var b = row[r.ToSlot];
            if (a.Kind != ValueKind.Node || b.Kind != ValueKind.Node)
                throw new CypherRuntimeException("Failed to create relationship: endpoint node is null");
            var props = Props(ctx, r.Props, r.Ahead, out int count);
            long id = store.CreateRel(a.EntityId, b.EntityId, r.Type?.GetOrCreate(store) ?? r.Dynamic!.SingleType(ctx), props);
            ctx.Stats.RelationshipsCreated++;
            ctx.Stats.PropertiesSet += count;
            row[r.Slot] = Value.FromRelId(id);
        }
        foreach (var p in Paths) row[p.PathSlot] = BuildPathOp.Build(ctx, p.NodeSlots, p.RelSlots);
    }

    /// <summary>The encoded properties, valid until the next call.</summary>
    private static ReadOnlySpan<byte> Props(ExecContext ctx, PropsBuilder? props, int ahead, out int count)
    {
        count = 0;
        if (props is null) return default;
        if (ahead >= 0 && ctx.Row[ahead].Obj is EncodedProps e)
        {
            count = e.Count;
            return e.Blob;
        }
        var w = ctx.PropsBuffer;
        w.Reset();
        count = props.Encode(ctx, w, ctx.Store.PropKeys, create: true);
        return w.Written;
    }
}

internal sealed class CompiledSetItem(SetKind kind, Eval target, TokenRef? key, Eval? value, TokenRef[]? labels, string[]? subPath = null)
{
    public readonly SetKind Kind = kind;
    public readonly Eval Target = target;
    public readonly TokenRef? Key = key;
    public readonly Eval? Value = value;
    public readonly TokenRef[]? Labels = labels;
    /// <summary>Keys inside the map stored in property <see cref="Key"/> (<c>SET n.a.b.c = v</c>: Key = a, SubPath = [b, c]).</summary>
    public readonly string[]? SubPath = subPath;
    /// <summary>
    /// Assignments (or removals, with null values) of plain properties of the same <see cref="Target"/>, applied with
    /// one write. The planner groups them only when none reads a property assigned before it.
    /// </summary>
    public (TokenRef Key, Eval? Value)[]? Group { get; init; }
    public DynamicTokens[] DynamicLabels { get; init; } = [];
}

internal static class Mutations
{
    private static void SetProp(ExecContext ctx, in Value entity, int key, in Value v)
    {
        if (entity.Kind == ValueKind.Node) ctx.Store.SetNodeProp(entity.EntityId, key, v);
        else ctx.Store.SetRelProp(entity.EntityId, key, v);
        ctx.Stats.PropertiesSet++;
    }

    /// <summary>Writes all the properties of an entity at once.</summary>
    private static void ReplaceProps(ExecContext ctx, in Value entity, PropertyMap map)
    {
        if (entity.Kind == ValueKind.Node) ctx.Store.ReplaceNodeProps(entity.EntityId, map);
        else ctx.Store.ReplaceRelProps(entity.EntityId, map);
    }

    /// <summary>SET n.a = x, n.b = y, ... with a single write.</summary>
    private static void SetGroup(ExecContext ctx, in Value target, (TokenRef Key, Eval? Value)[] group)
    {
        var store = ctx.Store;
        if (OneByOne(ctx, target, group.Length))
        {
            foreach (var (key, value) in group)
            {
                var v = value!(ctx);
                int k = v.IsNull ? key.Resolve(store) : key.GetOrCreate(store);
                if (k >= 0) SetProp(ctx, target, k, v);
            }
            return;
        }
        var props = PropsOf(ctx, target) ?? new PropertyMap(group.Length);
        bool changed = false;
        foreach (var (key, value) in group)
        {
            var v = value!(ctx);
            int k = v.IsNull ? key.Resolve(store) : key.GetOrCreate(store);
            if (k < 0) continue;
            changed |= SetIn(props, k, v);
            ctx.Stats.PropertiesSet++;
        }
        if (changed) ReplaceProps(ctx, target, props);
    }

    /// <summary>REMOVE n.a, n.b, ... with a single write.</summary>
    private static void RemoveGroup(ExecContext ctx, in Value target, (TokenRef Key, Eval? Value)[] group)
    {
        if (PropsOf(ctx, target) is not { } props) return;
        int before = props.Count;
        foreach (var (key, _) in group)
            if (key.Resolve(ctx.Store) is >= 0 and var k) props.Remove(k);
        if (props.Count == before) return;
        ctx.Stats.PropertiesSet += before - props.Count;
        ReplaceProps(ctx, target, props);
    }

    /// <summary>Sets (or removes, when null) a property; false when there was nothing to remove.</summary>
    private static bool SetIn(PropertyMap props, int key, in Value v)
    {
        if (v.IsNull) return !props.Remove(key).IsNull;
        StoreTx.ValidatePropertyValue(v);
        props.Set(key, v);
        return true;
    }

    /// <summary>
    /// Whether few properties change among many: the others are then copied as they are at each change, which costs less
    /// than decoding and encoding all of them once.
    /// </summary>
    private static bool OneByOne(ExecContext ctx, in Value entity, int changes) =>
        changes == 1 || changes * 4 <= ctx.Store.PropCount(PropsAddr(ctx, entity));

    private static long PropsAddr(ExecContext ctx, in Value entity) =>
        entity.Kind == ValueKind.Node ? ctx.Store.NodePropsAddr(entity.EntityId) : ctx.Store.RelPropsAddr(entity.EntityId);

    private static PropertyMap? PropsOf(ExecContext ctx, in Value entity) =>
        ctx.Store.DecodeProps(PropsAddr(ctx, entity));

    private static void CheckEntity(ExecContext ctx, in Value e)
    {
        if (e.Kind == ValueKind.Node && !ctx.Store.NodeAlive(e.EntityId) || e.Kind == ValueKind.Relationship && !ctx.Store.RelAlive(e.EntityId))
            throw new CypherRuntimeException("Cannot set properties on a deleted entity");
    }

    public static void ApplySet(ExecContext ctx, CompiledSetItem item)
    {
        var target = item.Target(ctx);
        if (target.IsNull) return;
        var store = ctx.Store;
        switch (item.Kind)
        {
            case SetKind.Property:
                {
                    if (target.Kind is not (ValueKind.Node or ValueKind.Relationship))
                        throw new CypherRuntimeException($"SET requires a node or relationship, got {target.Kind}");
                    CheckEntity(ctx, target);
                    if (item.Group is { } group)
                    {
                        SetGroup(ctx, target, group);
                        break;
                    }
                    var v = item.Value!(ctx);
                    if (item.SubPath is { Length: > 0 })
                    {
                        SetNested(ctx, target, item, v);
                        break;
                    }
                    if (v.IsNull)
                    {
                        int k = item.Key!.Resolve(store);
                        if (k >= 0) SetProp(ctx, target, k, v);
                    }
                    else SetProp(ctx, target, item.Key!.GetOrCreate(store), v);
                    break;
                }
            case SetKind.ReplaceMap:
            case SetKind.MergeMap:
                {
                    if (target.Kind is not (ValueKind.Node or ValueKind.Relationship))
                        throw new CypherRuntimeException($"SET requires a node or relationship, got {target.Kind}");
                    CheckEntity(ctx, target);
                    var src = item.Value!(ctx);
                    Dictionary<string, Value> map = src.Kind switch
                    {
                        ValueKind.Map => src.MapItems,
                        ValueKind.Node => store.PropsDict(store.NodePropsAddr(src.EntityId)),
                        ValueKind.Relationship => store.PropsDict(store.RelPropsAddr(src.EntityId)),
                        ValueKind.Null => new Dictionary<string, Value>(),
                        _ => throw new CypherRuntimeException($"Expected a map, got {src.Kind}"),
                    };
                    if (item.Kind == SetKind.MergeMap && OneByOne(ctx, target, map.Count))
                    {
                        foreach (var kv in map)
                        {
                            int k = kv.Value.IsNull ? store.PropKeys.Lookup(kv.Key) : store.PropKeys.GetOrCreate(kv.Key);
                            if (k >= 0) SetProp(ctx, target, k, kv.Value);
                        }
                        break;
                    }
                    // all the changes are applied in memory first: writing the properties once per key would be quadratic
                    var props = PropsOf(ctx, target) ?? new PropertyMap(map.Count);
                    bool changed = false;
                    if (item.Kind == SetKind.ReplaceMap)
                    {
                        foreach (var k in props.Keys.ToArray())
                        {
                            if (map.ContainsKey(store.PropKeys.Name(k))) continue;
                            changed |= SetIn(props, k, Value.Null);
                            ctx.Stats.PropertiesSet++;
                        }
                    }
                    foreach (var kv in map)
                    {
                        int k = kv.Value.IsNull ? store.PropKeys.Lookup(kv.Key) : store.PropKeys.GetOrCreate(kv.Key);
                        if (k < 0) continue;
                        changed |= SetIn(props, k, kv.Value);
                        ctx.Stats.PropertiesSet++;
                    }
                    if (changed) ReplaceProps(ctx, target, props);
                    break;
                }
            case SetKind.Labels:
                {
                    if (target.Kind != ValueKind.Node) throw new CypherRuntimeException("Labels can only be set on nodes");
                    CheckEntity(ctx, target);
                    // evaluated before the changes: they may read the labels of the node
                    var dynamic = Array.ConvertAll(item.DynamicLabels, d => d.Resolve(ctx, create: true));
                    foreach (var l in item.Labels!)
                        if (store.AddLabel(target.EntityId, l.GetOrCreate(store))) ctx.Stats.LabelsAdded++;
                    foreach (var ids in dynamic)
                        foreach (int id in ids)
                            if (store.AddLabel(target.EntityId, id)) ctx.Stats.LabelsAdded++;
                    break;
                }
        }
    }

    public static void ApplyRemove(ExecContext ctx, CompiledSetItem item)
    {
        var target = item.Target(ctx);
        if (target.IsNull) return;
        var store = ctx.Store;
        if (item.Kind == SetKind.Labels)
        {
            if (target.Kind != ValueKind.Node) throw new CypherRuntimeException("Labels can only be removed from nodes");
            if (!store.NodeAlive(target.EntityId)) return;
            var dynamic = Array.ConvertAll(item.DynamicLabels, d => d.Resolve(ctx));
            foreach (var l in item.Labels!) Remove(l.Resolve(store));
            foreach (var ids in dynamic)
                foreach (int id in ids) Remove(id);

            void Remove(int id)
            {
                if (id >= 0 && store.RemoveLabel(target.EntityId, id)) ctx.Stats.LabelsRemoved++;
            }
            return;
        }
        if (target.Kind is not (ValueKind.Node or ValueKind.Relationship))
            throw new CypherRuntimeException($"REMOVE requires a node or relationship, got {target.Kind}");
        if (target.Kind == ValueKind.Node && !store.NodeAlive(target.EntityId)) return;
        if (target.Kind == ValueKind.Relationship && !store.RelAlive(target.EntityId)) return;
        if (item.Group is { } group)
        {
            RemoveGroup(ctx, target, group);
            return;
        }
        int key = item.Key!.Resolve(store);
        if (key < 0) return;
        if (item.SubPath is { Length: > 0 })
        {
            SetNested(ctx, target, item, Value.Null);
            return;
        }
        var cur = target.Kind == ValueKind.Node ? store.NodeProp(target.EntityId, key) : store.RelProp(target.EntityId, key);
        if (cur.IsNull) return;
        SetProp(ctx, target, key, Value.Null);
    }

    /// <summary>
    /// <c>SET n.a.b.c = v</c> / <c>REMOVE n.a.b.c</c>: rebuilds the maps along the path inside property <c>a</c>.
    /// Missing maps are created; null removes the key (and leaves the property untouched if the path does not exist).
    /// </summary>
    private static void SetNested(ExecContext ctx, in Value target, CompiledSetItem item, Value v)
    {
        var store = ctx.Store;
        int key = v.IsNull ? item.Key!.Resolve(store) : item.Key!.GetOrCreate(store);
        if (key < 0) return;
        var cur = target.Kind == ValueKind.Node ? store.NodeProp(target.EntityId, key) : store.RelProp(target.EntityId, key);
        if (v.IsNull && cur.IsNull) return;
        var updated = SetIn(cur, item.SubPath!, 0, v, out bool changed);
        if (changed) SetProp(ctx, target, key, updated);
    }

    private static Value SetIn(in Value cur, string[] path, int i, in Value v, out bool changed)
    {
        if (i == path.Length)
        {
            changed = true;
            return v;
        }
        if (cur.IsNull)
        {
            if (v.IsNull)
            {
                changed = false;
                return cur;
            }
        }
        else if (cur.Kind != ValueKind.Map)
        {
            throw new CypherRuntimeException($"Cannot set key '{path[i]}' of a {cur.Kind.ToString().ToLowerInvariant()}: only maps have keys");
        }
        var map = cur.IsNull ? new Dictionary<string, Value>() : new Dictionary<string, Value>(cur.MapItems);
        var child = SetIn(map.GetValueOrDefault(path[i]), path, i + 1, v, out changed);
        if (!changed) return cur;
        if (child.IsNull)
        {
            if (!map.Remove(path[i]))
            {
                changed = false;
                return cur;
            }
        }
        else map[path[i]] = child;
        return Value.FromMap(map);
    }

    public static void Delete(ExecContext ctx, in Value v, bool detach)
    {
        var store = ctx.Store;
        switch (v.Kind)
        {
            case ValueKind.Null: return;
            case ValueKind.Relationship:
                if (store.RelAlive(v.EntityId))
                {
                    store.DeleteRel(v.EntityId);
                    ctx.Stats.RelationshipsDeleted++;
                }
                return;
            case ValueKind.Node:
                {
                    long id = v.EntityId;
                    if (!store.NodeAlive(id)) return;
                    if (detach)
                    {
                        foreach (var r in store.NodeRels(id))
                        {
                            if (!store.RelAlive(r)) continue;
                            store.DeleteRel(r);
                            ctx.Stats.RelationshipsDeleted++;
                        }
                    }
                    else
                    {
                        var (o, i) = store.Degree(id);
                        if (o > 0 || i > 0) (ctx.PendingNodeDeletes ??= new HashSet<long>()).Add(id);
                    }
                    store.DeleteNode(id);
                    ctx.Stats.NodesDeleted++;
                    return;
                }
            case ValueKind.Path:
                {
                    var p = (GraphPath)v.Obj!;
                    foreach (var r in p.RelIds) Delete(ctx, Value.FromRelId(r), false);
                    foreach (var n in p.NodeIds) Delete(ctx, Value.FromNodeId(n), detach);
                    return;
                }
            case ValueKind.List:
                foreach (var x in v.ListItems) Delete(ctx, x, detach);
                return;
            default:
                throw new CypherRuntimeException($"DELETE expects a node, relationship or path, got {v.Kind}");
        }
    }
}

internal sealed class CreateOp(Operator input, CreateSpec spec) : UnaryOperator(input)
{
    public override string Name => "Create";
    public override Cursor Open(ExecContext ctx) => new C(Input.Open(ctx), ctx, spec);

    private sealed class C(Cursor input, ExecContext ctx, CreateSpec spec) : Cursor
    {
        public override bool Next()
        {
            if (!input.Next()) return false;
            spec.Execute(ctx);
            return true;
        }
    }
}

internal sealed class MergeOp(Operator input, Operator match, CreateSpec create, CompiledSetItem[] onCreate, CompiledSetItem[] onMatch)
    : UnaryOperator(input)
{
    private readonly Operator match = match;
    private readonly CreateSpec create = create;
    private readonly CompiledSetItem[] onCreate = onCreate;
    private readonly CompiledSetItem[] onMatch = onMatch;

    public override string Name => "Merge";
    public override IEnumerable<Operator> Children => [Input, match];
    public override Cursor Open(ExecContext ctx) => new C(this, Input.Open(ctx), ctx);

    private sealed class C(MergeOp op, Cursor input, ExecContext ctx) : Cursor
    {
        private Cursor? _match;

        public override bool Next()
        {
            while (true)
            {
                if (_match != null)
                {
                    if (_match.Next())
                    {
                        foreach (var s in op.onMatch) Mutations.ApplySet(ctx, s);
                        return true;
                    }
                    _match = null;
                }
                if (!input.Next()) return false;
                var m = op.match.Open(ctx);
                if (m.Next())
                {
                    foreach (var s in op.onMatch) Mutations.ApplySet(ctx, s);
                    _match = m;
                    return true;
                }
                op.create.Execute(ctx);
                foreach (var s in op.onCreate) Mutations.ApplySet(ctx, s);
                return true;
            }
        }
    }
}

internal sealed class SetOp(Operator input, CompiledSetItem[] items, bool remove) : UnaryOperator(input)
{
    public override string Name => remove ? "Remove" : "SetProperties";
    public override Cursor Open(ExecContext ctx) => new C(Input.Open(ctx), ctx, items, remove);

    private sealed class C(Cursor input, ExecContext ctx, CompiledSetItem[] items, bool remove) : Cursor
    {
        public override bool Next()
        {
            if (!input.Next()) return false;
            foreach (var it in items)
            {
                if (remove) Mutations.ApplyRemove(ctx, it);
                else Mutations.ApplySet(ctx, it);
            }
            return true;
        }
    }
}

internal sealed class DeleteOp(Operator input, Eval[] exprs, bool detach) : UnaryOperator(input)
{
    public override string Name => detach ? "DetachDelete" : "Delete";
    public override Cursor Open(ExecContext ctx) => new C(Input.Open(ctx), ctx, exprs, detach);

    private sealed class C(Cursor input, ExecContext ctx, Eval[] exprs, bool detach) : Cursor
    {
        public override bool Next()
        {
            if (!input.Next()) return false;
            foreach (var e in exprs) Mutations.Delete(ctx, e(ctx), detach);
            return true;
        }
    }
}

internal sealed class ForeachOp(Operator input, int slot, Eval list, Operator body) : UnaryOperator(input)
{
    public override string Name => "Foreach";
    public override IEnumerable<Operator> Children => [Input, body];
    public override Cursor Open(ExecContext ctx) => new C(Input.Open(ctx), ctx, slot, list, body);

    private sealed class C(Cursor input, ExecContext ctx, int slot, Eval list, Operator body) : Cursor
    {
        public override bool Next()
        {
            if (!input.Next()) return false;
            var v = list(ctx);
            if (v.IsNull) return true;
            var saved = RowOps.Snapshot(ctx.Row);
            var items = v.Kind == ValueKind.List ? v.ListItems : [v];
            foreach (var item in items)
            {
                ctx.Row[slot] = item;
                var c = body.Open(ctx);
                while (c.Next()) { }
                RowOps.Restore(saved, ctx.Row);
            }
            return true;
        }
    }
}
