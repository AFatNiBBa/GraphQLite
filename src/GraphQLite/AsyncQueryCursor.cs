namespace GraphQLite;

/// <summary>
/// <see cref="QueryCursor"/> whose waits are asynchronous: for the elements of an asynchronous source, and for the
/// commit. Obtained from <see cref="Transaction.StreamAsync"/> or <see cref="GraphDatabase.StreamAsync"/>; read it with
/// <c>await foreach</c> or <see cref="MoveNextAsync"/>, once. It can only be disposed asynchronously: an updating query
/// is always run to completion, and may have to wait for its source.
/// </summary>
public sealed class AsyncQueryCursor : IAsyncEnumerable<Record>, IAsyncEnumerator<Record>
{
    private readonly Transaction _tx;
    private readonly QueryCursor _cursor;
    private readonly bool _ownsTransaction;
    private Value[]? _current;
    private CancellationToken _ct;
    private bool _ended;

    internal AsyncQueryCursor(Transaction tx, QueryCursor cursor, bool ownsTransaction)
    {
        _tx = tx;
        _cursor = cursor;
        _ownsTransaction = ownsTransaction;
    }

    public IReadOnlyList<string> Columns => _cursor.Columns;

    /// <summary>Current row (after <see cref="MoveNextAsync"/> returned true).</summary>
    public Record Current => new(_cursor.ColumnSet, _current ?? throw new InvalidOperationException("No current row"));

    /// <summary>Update counters: final once the cursor is exhausted or disposed.</summary>
    public QueryStatistics Statistics => _cursor.Statistics;

    public async ValueTask<bool> MoveNextAsync()
    {
        _current = null;
        if (_ended) return false;
        _tx.ThrowIfFinished();
        _ct.ThrowIfCancellationRequested();
        try
        {
            _current = await _cursor.NextValuesAsync().ConfigureAwait(false);
        }
        catch
        {
            _ended = true;
            if (_ownsTransaction) _tx.Rollback();
            throw;
        }
        if (_current is null)
        {
            _ended = true;
            if (_ownsTransaction) await EndTransactionAsync().ConfigureAwait(false);
            return false;
        }
        if (_tx.MustWaitToExposeRows) await _tx.BeforeExposingRowsAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>Stops a read query, finishes an updating one, and ends the transaction it owns.</summary>
    public async ValueTask DisposeAsync()
    {
        _current = null;
        if (_ended) return;
        _ended = true;
        if (_tx.IsFinished) return;
        await _cursor.FinishAsync().ConfigureAwait(false);
        if (_ownsTransaction) await EndTransactionAsync().ConfigureAwait(false);
    }

    private async ValueTask EndTransactionAsync()
    {
        try
        {
            if (!_cursor.HasFailed) await _tx.CommitAsync().ConfigureAwait(false);
        }
        finally
        {
            _tx.Rollback(); // nothing to do after a commit
        }
    }

    /// <summary>The cursor itself: its rows can be read once.</summary>
    public IAsyncEnumerator<Record> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        _ct = cancellationToken;
        return this;
    }
}
