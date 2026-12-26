namespace GraphQLite.NodeJs;

/// <summary>Something that JavaScript refers to with a number: a database, a transaction or a stream of rows.</summary>
internal abstract class Session(DatabaseSession? database)
{
    private Task _last = Task.CompletedTask;

    public DatabaseSession Database => database ?? (DatabaseSession)this;
    /// <summary>Holds, or is waiting for, the right to write, and gives it back only when JavaScript says so.</summary>
    public bool BlocksWriters;
    public bool IsBusy => !_last.IsCompleted;

    /// <summary>
    /// Runs an operation on the thread pool after the previous ones of this session. Called by the JavaScript thread, so
    /// the order is that of the calls.
    /// </summary>
    protected Task<ResultWriter?> Queue(Func<Task<ResultWriter?>> work)
    {
        var task = Run(_last, work, Database);
        _last = task;
        return task;

        static async Task<ResultWriter?> Run(Task previous, Func<Task<ResultWriter?>> work, DatabaseSession db)
        {
            Interlocked.Increment(ref db.Running);
            try
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
                return await work().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref db.Running);
            }
        }
    }

    public void ThrowIfBusy()
    {
        if (IsBusy) throw new InvalidOperationException("An asynchronous operation of this transaction is still running: await it first");
    }

    /// <summary>Waits for the operations in progress, whatever their result.</summary>
    protected void Drain() => ((IAsyncResult)_last).AsyncWaitHandle.WaitOne();

    /// <summary>Gives back everything. Called by the JavaScript thread, after the cancellation of the database.</summary>
    public abstract void Close();
}

internal sealed class DatabaseSession(GraphDatabase db) : Session(null)
{
    public readonly GraphDatabase Db = db;
    public readonly CancellationTokenSource Closing = new();
    public readonly HashSet<Session> Children = [];
    /// <summary>Asynchronous operations in progress.</summary>
    public int Running;

    public ResultWriter Execute(string query, Message? parameters)
    {
        using var owned = parameters;
        if (Db.GetStatement(query).IsWrite) ThrowIfWritersBlocked();
        using var cursor = Db.Stream(query, ParamReader.Read(parameters));
        return Results.ReadAll(cursor);
    }

    /// <summary>
    /// A synchronous write waits for the other writers on the JavaScript thread, which is the one that should end them.
    /// </summary>
    public void ThrowIfWritersBlocked()
    {
        if (Children.Any(c => c.BlocksWriters))
            throw new InvalidOperationException("A transaction or a stream that writes is open: end it first, or use the asynchronous methods");
    }

    public Task<ResultWriter?> ExecuteAsync(string query, Message? parameters)
    {
        Interlocked.Increment(ref Running);
        return Task.Run(async () =>
        {
            using var owned = parameters;
            try
            {
                await using var cursor = await Db.StreamAsync(query, ParamReader.Read(parameters), Closing.Token).ConfigureAwait(false);
                return await Results.ReadAsync(cursor, new ResultWriter(), int.MaxValue).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref Running);
            }
        });
    }

    public Task<ResultWriter?> BackupAsync(string directory)
    {
        Interlocked.Increment(ref Running);
        return Task.Run(ResultWriter? () =>
        {
            try
            {
                Db.Backup(directory, Closing.Token);
                return null;
            }
            finally
            {
                Interlocked.Decrement(ref Running);
            }
        });
    }

    public override void Close()
    {
        Closing.Cancel();
        foreach (var c in Children) c.Close();
        Children.Clear();
        var wait = new SpinWait();
        while (Volatile.Read(ref Running) > 0) wait.SpinOnce();
        Db.Dispose();
    }
}

internal sealed class TransactionSession(DatabaseSession database) : Session(database)
{
    private Transaction? _tx;

    public void Begin(int mode) => _tx = mode switch
    {
        0 => Database.Db.BeginTransaction(),
        1 => Database.Db.BeginReadTransaction(),
        _ => Database.Db.BeginConcurrentTransaction(),
    };

    public Task<ResultWriter?> BeginAsync(int mode) => Queue(async () =>
    {
        if (mode == 0) _tx = await Database.Db.BeginTransactionAsync(Database.Closing.Token).ConfigureAwait(false);
        else Begin(mode);
        return null;
    });

    public ResultWriter Execute(string query, Message? parameters)
    {
        using var owned = parameters;
        using var cursor = Tx.Stream(query, ParamReader.Read(parameters));
        return Results.ReadAll(cursor);
    }

    public Task<ResultWriter?> ExecuteAsync(string query, Message? parameters) => Queue(async () =>
    {
        using var owned = parameters;
        await using var cursor = await Tx.StreamAsync(query, ParamReader.Read(parameters), Database.Closing.Token).ConfigureAwait(false);
        return await Results.ReadAsync(cursor, new ResultWriter(), int.MaxValue).ConfigureAwait(false);
    });

    public Transaction Tx => _tx ?? throw new InvalidOperationException("The transaction did not start");

    public void End(bool commit)
    {
        if (commit) Tx.Commit();
        else _tx?.Rollback();
    }

    public Task<ResultWriter?> EndAsync(bool commit) => Queue(async () =>
    {
        if (commit) await Tx.CommitAsync().ConfigureAwait(false);
        else _tx?.Rollback();
        return null;
    });

    public override void Close()
    {
        Drain();
        _tx?.Rollback();
    }
}

/// <summary>Rows read a few at a time. It is opened by the first read.</summary>
internal sealed class StreamSession(DatabaseSession database, string query, Message? parameters) : Session(database)
{
    private AsyncQueryCursor? _cursor;
    private ResultWriter? _writer;
    private bool _ended;

    public Task<ResultWriter?> NextAsync(int rows) => Queue(async () =>
    {
        if (_ended) throw new ObjectDisposedException("stream");
        _cursor ??= await Database.Db.StreamAsync(query, ParamReader.Read(parameters), Database.Closing.Token).ConfigureAwait(false);
        // kept between the calls, with the lists of names already sent: the caller must not dispose it
        _writer ??= new ResultWriter();
        return await Results.ReadAsync(_cursor, _writer, rows).ConfigureAwait(false);
    });

    public Task<ResultWriter?> EndAsync() => Queue(async () =>
    {
        await EndCore().ConfigureAwait(false);
        return null;
    });

    private async Task EndCore()
    {
        if (_ended) return;
        _ended = true;
        _writer?.Dispose();
        if (_cursor != null) await _cursor.DisposeAsync().ConfigureAwait(false);
        parameters?.Dispose(); // the cursor may read them until the end
    }

    public override void Close()
    {
        try
        {
            EndAsync();
            Drain();
        }
        catch
        {
            // closing anyway
        }
    }
}

internal static class Results
{
    public static ResultWriter ReadAll(QueryCursor cursor)
    {
        var w = new ResultWriter();
        try
        {
            w.Columns(cursor.Columns);
            while (cursor.NextValues() is { } row) w.Row(row);
            w.End(cursor.Statistics);
            return w;
        }
        catch
        {
            w.Dispose();
            throw;
        }
    }

    /// <summary>Reads up to <paramref name="rows"/> rows. The first message has the columns and the last one the statistics.</summary>
    public static async Task<ResultWriter?> ReadAsync(AsyncQueryCursor cursor, ResultWriter w, int rows)
    {
        try
        {
            if (w.IsNew) w.Columns(cursor.Columns);
            else w.Reset();
            bool more = true;
            while (w.Rows < rows && (more = await cursor.MoveNextAsync().ConfigureAwait(false))) w.Row(cursor.Current.Values);
            w.End(more ? null : cursor.Statistics);
            return w;
        }
        catch
        {
            w.Dispose();
            throw;
        }
    }
}
