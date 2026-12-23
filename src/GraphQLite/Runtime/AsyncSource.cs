namespace GraphQLite.Runtime;

/// <summary>
/// An asynchronous sequence streamed into a statement. Operators are synchronous: when the next element is not ready
/// the whole plan stops (every Next() returns false, with <see cref="ExecContext.Waiting"/> set) and the asynchronous
/// caller waits for the task and calls Next() again, which goes on from where it was.
/// </summary>
internal abstract class AsyncSource
{
    /// <summary>
    /// The source behind a parameter, or null when it is not an asynchronous sequence. Reference types are covariant;
    /// a sequence of any other value type can be passed through ReadAhead().
    /// </summary>
    public static AsyncSource? From(object? o) => o switch
    {
        null or string or ValueType => null, // first: every parameter of every query goes through here
        IAsyncEnumerable<object?> s => new Of<object?>(s),
        IAsyncEnumerable<Value> s => new Of<Value>(s),
        IAsyncEnumerable<int> s => new Of<int>(s),
        IAsyncEnumerable<long> s => new Of<long>(s),
        IAsyncEnumerable<double> s => new Of<double>(s),
        IAsyncEnumerable<float> s => new Of<float>(s),
        IAsyncEnumerable<decimal> s => new Of<decimal>(s),
        IAsyncEnumerable<bool> s => new Of<bool>(s),
        IAsyncEnumerable<Guid> s => new Of<Guid>(s),
        IAsyncEnumerable<System.DateTime> s => new Of<System.DateTime>(s),
        IAsyncEnumerable<DateTimeOffset> s => new Of<DateTimeOffset>(s),
        IAsyncEnumerable<DateOnly> s => new Of<DateOnly>(s),
        IAsyncEnumerable<System.Text.Json.JsonElement> s => new Of<System.Text.Json.JsonElement>(s),
        _ => null,
    };

    /// <summary>True when some parameter is an asynchronous sequence.</summary>
    public static bool Any(IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is null) return false;
        foreach (var kv in parameters)
        {
            if (From(kv.Value) != null) return true;
        }
        return false;
    }

    /// <summary>
    /// Moves to the next element: true (<paramref name="value"/> is set), false at the end, null when it is not ready
    /// yet (<see cref="ExecContext.Waiting"/> is set).
    /// </summary>
    public abstract bool? Poll(ExecContext ctx, out Value value);

    /// <summary>Stops and disposes the source, waiting for it. Never throws; can be called more than once.</summary>
    public abstract Task CloseAsync();

    /// <summary>Reads all the elements.</summary>
    public abstract Task<Value> ToListAsync(CancellationToken ct);

    /// <summary>
    /// Waits for a task, whatever its outcome, and continues on the thread pool: the thread that completes it may
    /// belong to the source, which has to go on producing.
    /// </summary>
    public static Task Completion(Task task)
    {
        if (task.IsCompleted) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(tcs.SetResult);
        return tcs.Task;
    }

    private sealed class Of<T>(IAsyncEnumerable<T> source) : AsyncSource
    {
        private IAsyncEnumerator<T>? _items;
        /// <summary>Cancelled with the token of the query and when the statement ends before the source.</summary>
        private CancellationTokenSource? _stop;
        private Task<bool>? _pending;
        private bool _ended;
        private Task? _closed;

        public override bool? Poll(ExecContext ctx, out Value value)
        {
            value = default;
            bool moved;
            if (_pending is { } pending)
            {
                if (!pending.IsCompleted)
                {
                    ctx.Waiting = pending;
                    return null;
                }
                _pending = null;
                moved = pending.GetAwaiter().GetResult();
            }
            else
            {
                if (_ended) return false;
                if (_items is null)
                {
                    _stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cancellation);
                    _items = source.GetAsyncEnumerator(_stop.Token);
                }
                var move = _items.MoveNextAsync();
                if (!move.IsCompleted)
                {
                    ctx.Waiting = _pending = move.AsTask();
                    return null;
                }
                moved = move.GetAwaiter().GetResult();
            }
            if (moved)
            {
                var item = _items!.Current;
                value = item is Value v ? v : Value.FromObject(item);
                return true;
            }
            if (_ended) return false;
            _ended = true;
            // an error of the disposal fails the statement, as for a synchronous sequence
            var items = _items!;
            _items = null;
            var disposal = items.DisposeAsync();
            if (!disposal.IsCompleted)
            {
                ctx.Waiting = _pending = AtEnd(disposal);
                return null;
            }
            disposal.GetAwaiter().GetResult();
            return false;
        }

        private static async Task<bool> AtEnd(ValueTask disposal)
        {
            await disposal.ConfigureAwait(false);
            return false;
        }

        public override Task CloseAsync() => _closed ??= Close();

        private async Task Close()
        {
            _ended = true;
            try
            {
                if (_items != null || _pending != null) _stop!.Cancel();
            }
            catch
            {
                // a callback of the source; the outcome of the statement is already decided, here and below
            }
            if (_pending is { } pending)
            {
                await Completion(pending).ConfigureAwait(false); // it cannot be disposed while it moves
                _ = pending.Exception; // observed
                _pending = null;
            }
            if (_items is { } items)
            {
                _items = null;
                try
                {
                    var disposal = items.DisposeAsync().AsTask();
                    await Completion(disposal).ConfigureAwait(false);
                    _ = disposal.Exception;
                }
                catch
                {
                }
            }
            _stop?.Dispose();
        }

        public override async Task<Value> ToListAsync(CancellationToken ct)
        {
            var list = new List<Value>();
            await foreach (var item in source.WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                list.Add(item is Value v ? v : Value.FromObject(item));
            }
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding); // see Completion
            return Value.FromList(list.ToArray());
        }
    }
}
