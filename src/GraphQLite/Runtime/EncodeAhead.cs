using System.Buffers;
using System.Runtime.ExceptionServices;
using GraphQLite.Storage;

namespace GraphQLite.Runtime;

/// <summary>Computes the properties of an entity to create, already in the stored format.</summary>
internal abstract class PropsBuilder
{
    /// <summary>
    /// Appends the properties to <paramref name="w"/> (nothing when there are none) and returns how many they are.
    /// Unless <paramref name="create"/> is set, returns -1 when a key has no token yet: only the writer can add it.
    /// </summary>
    public abstract int Encode(ExecContext ctx, BinWriter w, TokenTable keys, bool create);
}

/// <summary>Properties written one by one: <c>{a: x, b: y}</c>. The keys must be distinct.</summary>
internal sealed class LiteralProps(TokenRef[] names, Eval[] values) : PropsBuilder
{
    public override int Encode(ExecContext ctx, BinWriter w, TokenTable keys, bool create)
    {
        var vals = ArrayPool<Value>.Shared.Rent(values.Length);
        try
        {
            int count = 0;
            for (int i = 0; i < values.Length; i++)
            {
                vals[i] = values[i](ctx);
                if (!vals[i].IsNull) count++;
            }
            if (count == 0) return 0;
            var blob = new PropsEncoder(w, count);
            for (int i = 0; i < values.Length; i++)
            {
                if (vals[i].IsNull) continue;
                int key = create ? names[i].GetOrCreate(keys) : names[i].Resolve(keys);
                if (key < 0) return blob.Undo();
                blob.Add(key, vals[i]);
            }
            blob.End();
            return count;
        }
        finally
        {
            vals.AsSpan(0, values.Length).Clear();
            ArrayPool<Value>.Shared.Return(vals);
        }
    }
}

/// <summary>Properties taken from a map, or copied from another entity.</summary>
internal sealed class MapProps(Eval map) : PropsBuilder
{
    public override int Encode(ExecContext ctx, BinWriter w, TokenTable keys, bool create)
    {
        var v = map(ctx);
        Dictionary<string, Value> m;
        switch (v.Kind)
        {
            case ValueKind.Null: return 0;
            case ValueKind.Map: m = v.MapItems; break;
            case ValueKind.Node: m = ctx.Store.PropsDict(ctx.Store.NodePropsAddr(v.EntityId)); break;
            case ValueKind.Relationship: m = ctx.Store.PropsDict(ctx.Store.RelPropsAddr(v.EntityId)); break;
            default: throw new CypherRuntimeException($"Expected a map of properties, got {v.Kind}");
        }
        int count = 0;
        foreach (var kv in m)
            if (!kv.Value.IsNull) count++;
        if (count == 0) return 0;
        var blob = new PropsEncoder(w, count);
        foreach (var kv in m)
        {
            if (kv.Value.IsNull) continue;
            int key = create ? keys.GetOrCreate(kv.Key) : keys.Lookup(kv.Key);
            if (key < 0) return blob.Undo();
            blob.Add(key, kv.Value);
        }
        blob.End();
        return count;
    }
}

/// <summary>Properties of one row computed by <see cref="EncodeAheadOp"/>, valid until it moves to the next row.</summary>
internal sealed class EncodedProps
{
    public byte[] Buffer = [];
    public int Start, Length;
    /// <summary>Number of properties, or -1 when they could not be computed ahead.</summary>
    public int Count;

    public ReadOnlySpan<byte> Blob => new(Buffer, Start, Length);
}

/// <summary>Properties of the following CREATE clauses that depend only on the rows entering an <see cref="EncodeAheadOp"/>.</summary>
internal sealed class AheadProps(HashSet<int> slots)
{
    /// <summary>Slots that have a value when the row enters the operator.</summary>
    public readonly HashSet<int> Slots = slots;
    /// <summary>What to compute, and the hidden slot that carries the result (<see cref="EncodedProps"/>) to the CREATE.</summary>
    public readonly List<(PropsBuilder Props, int Slot)> Items = [];
}

/// <summary>
/// Reads some rows ahead and encodes on several threads the properties that the following CREATE clauses will write;
/// the clauses themselves run on this thread, row by row and in order, so ids, tokens, statistics and errors are those
/// of a sequential run. The planner uses it only over an input that does not read the graph.
/// <para>
/// The workers never touch the store (it is changing). A row they cannot handle (a new property key, an error, an
/// entity to read) is left to the CREATE, which computes the properties again.
/// </para>
/// </summary>
internal sealed class EncodeAheadOp(Operator input, AheadProps props) : UnaryOperator(input)
{
    private readonly AheadProps props = props;

    /// <summary>
    /// False when somebody may stop before the last row, or look at the first ones before the next are read: the input
    /// may be a sequence of the caller, which must not be read further than needed.
    /// </summary>
    public bool Enabled;

    public override string Name => "EncodeProperties";
    public override Cursor Open(ExecContext ctx) =>
        Enabled && ctx.Options.MaxDegreeOfParallelism > 1 ? new C(this, Input.Open(ctx), ctx) : Input.Open(ctx);

    // Few rows in flight: those waiting outlive gen0 and the GC has to copy them.
    private const int BlockRows = 64;
    /// <summary>The thread that writes keeps up with a few encoders only.</summary>
    private const int MaxWorkers = 6;
    /// <summary>Below this average size of the properties of a row the hand-off costs more than the encoding.</summary>
    private const int MinRowBytes = 256;

    private const int Idle = 0, Waiting = 1, Running = 2, Done = 3;

    private sealed class Block(int width, int items)
    {
        public int State;
        public int Count;
        public readonly Value[] Rows = new Value[BlockRows * width];
        public readonly EncodedProps[] Props = Enumerable.Range(0, BlockRows * items).Select(_ => new EncodedProps()).ToArray();
        public readonly BinWriter Writer = new(BlockRows * MinRowBytes);
        public ExecContext? Context;
    }

    private sealed class C(EncodeAheadOp op, Cursor input, ExecContext ctx) : Cursor
    {
        private readonly (PropsBuilder Props, int Slot)[] _items = op.props.Items.ToArray();
        private readonly TokenTable _keys = ctx.Store.PropKeys;
        private readonly Queue<Block> _queue = new();
        private readonly Stack<Block> _free = new();
        private readonly int _width = ctx.Row.Length;
        /// <summary>Block still being filled.</summary>
        private Block? _open;
        /// <summary>Block whose rows are being returned.</summary>
        private Block? _current;
        private int _pos;
        /// <summary>The row as the input left it: ours goes back to older rows, and the input relies on its own slots.</summary>
        private Value[]? _inputRow;
        private int _direct = BlockRows;
        /// <summary>Blocks to keep in flight; a single one, encoded here, until the size of the rows is known.</summary>
        private int _window = 1;
        private bool _ended;
        private volatile bool _off;
        private ExceptionDispatchInfo? _error;

        public override bool Next()
        {
            if (_direct > 0)
            {
                // the first rows go straight on: they create the tokens of the keys, and small statements end here
                if (!input.Next()) return false;
                _direct--;
                return true;
            }
            if (_inputRow is null)
            {
                _inputRow = RowOps.Snapshot(ctx.Row);
                ctx.OnStop(Stop);
            }
            while (true)
            {
                if (_current != null)
                {
                    if (_pos < _current.Count)
                    {
                        Deliver(_current, _pos++);
                        return true;
                    }
                    _free.Push(_current);
                    _current = null;
                }
                Fill();
                if (!_queue.TryDequeue(out var block))
                {
                    _error?.Throw();
                    if (_ended || !_off || ctx.Waiting != null) return false;
                    _current = null;
                    return Direct();
                }
                Run(block); // nobody took it yet
                lock (block)
                {
                    while (block.State != Done) Monitor.Wait(block);
                }
                if (_window == 1) Measure(block);
                _current = block;
                _pos = 0;
            }
        }

        /// <summary>From now on the rows are not buffered.</summary>
        private bool Direct()
        {
            RowOps.Restore(_inputRow!, ctx.Row);
            foreach (var (_, slot) in _items) ctx.Row[slot] = default;
            _direct = int.MaxValue;
            return Next();
        }

        private void Deliver(Block b, int row)
        {
            b.Rows.AsSpan(row * _width, _width).CopyTo(ctx.Row);
            for (int i = 0; i < _items.Length; i++)
            {
                var p = b.Props[row * _items.Length + i];
                ctx.Row[_items[i].Slot] = p.Count < 0 ? default : new Value(ValueKind.Null, 0, p);
            }
        }

        /// <summary>Queues enough blocks, or whatever is left: every row read must get there.</summary>
        private void Fill()
        {
            if (!_ended && _error is null && !_off && _queue.Count < _window) Read();
            // the last rows, or all those that an asynchronous source has for now
            if (_queue.Count == 0 && _open is { Count: > 0 }) Enqueue();
            if (_queue.Count > 0) ctx.Waiting = null; // there is something to do meanwhile
        }

        /// <summary>Reads rows until enough blocks are queued. An error is reported after the rows that precede it.</summary>
        private void Read()
        {
            RowOps.Restore(_inputRow!, ctx.Row);
            try
            {
                while (_queue.Count < _window)
                {
                    var b = _open ??= _free.TryPop(out var used) ? Reset(used) : new Block(_width, _items.Length);
                    if (!input.Next())
                    {
                        _ended = ctx.Waiting is null;
                        break;
                    }
                    ctx.Row.AsSpan().CopyTo(b.Rows.AsSpan(b.Count++ * _width));
                    if (b.Count == BlockRows) Enqueue();
                }
            }
            catch (Exception e)
            {
                _error = ExceptionDispatchInfo.Capture(e);
            }
            RowOps.Restore(ctx.Row, _inputRow!);
        }

        private static Block Reset(Block b)
        {
            b.Count = 0;
            b.State = Idle;
            b.Writer.Reset();
            return b;
        }

        private void Enqueue()
        {
            var b = _open!;
            _open = null;
            if (b.Context is null)
            {
                // no store: whatever needs it fails, and is left to the writer
                b.Context = new ExecContext(null!, _width, ctx.Params, ctx.Options, ctx.Cancellation) { Now = ctx.Now };
            }
            b.State = Waiting;
            _queue.Enqueue(b);
            if (_window > 1) ThreadPool.UnsafeQueueUserWorkItem(static s => s.Self.Run(s.Block), (Self: this, Block: b), false);
        }

        /// <summary>Encodes a block, unless another thread took it. Never throws.</summary>
        private void Run(Block b)
        {
            if (Interlocked.CompareExchange(ref b.State, Running, Waiting) != Waiting) return;
            var w = b.Writer;
            int n = 0;
            for (int row = 0; row < b.Count; row++)
            {
                b.Rows.AsSpan(row * _width, _width).CopyTo(b.Context!.Row);
                foreach (var (props, _) in _items)
                {
                    var p = b.Props[n++];
                    int start = w.Length;
                    try
                    {
                        p.Count = _off ? -1 : props.Encode(b.Context, w, _keys, create: false);
                    }
                    catch
                    {
                        // the writer finds the error again, in its order; the next rows would probably fail too
                        w.Truncate(start);
                        p.Count = -1;
                        _off = true;
                    }
                    p.Start = start;
                    p.Length = w.Length - start;
                }
            }
            for (int i = 0; i < n; i++) b.Props[i].Buffer = w.Buffer; // it may have grown
            lock (b)
            {
                b.State = Done;
                Monitor.PulseAll(b);
            }
        }

        private void Measure(Block b)
        {
            int rows = 0;
            for (int row = 0; row < b.Count; row++)
            {
                bool all = true;
                for (int i = 0; i < _items.Length; i++) all &= b.Props[row * _items.Length + i].Count >= 0;
                if (all) rows++;
            }
            if (rows < b.Count / 2) return; // many new keys: try again with the next block
            if (b.Writer.Length / b.Count < MinRowBytes) _off = true;
            else _window = 1 + 2 * Math.Min(MaxWorkers, ctx.Options.MaxDegreeOfParallelism - 1);
        }

        /// <summary>End of the statement: the values being encoded belong to the caller.</summary>
        private void Stop()
        {
            _off = true;
            foreach (var b in _queue)
            {
                if (Interlocked.CompareExchange(ref b.State, Idle, Waiting) == Waiting) continue;
                lock (b)
                {
                    while (b.State == Running) Monitor.Wait(b);
                }
            }
        }
    }
}
