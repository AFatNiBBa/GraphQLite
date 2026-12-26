using System.Runtime.CompilerServices;

namespace GraphQLite.Tests;

/// <summary>Streamed parameters read on another thread (<see cref="ReadAheadExtensions"/>).</summary>
public class ReadAheadTests : IDisposable
{
    private const string Import = "UNWIND $rows AS r CREATE (:X {i: r.i})";
    private readonly GraphDatabase _db = GraphDatabase.OpenInMemory();
    private int _produced, _disposed;

    public void Dispose() => _db.Dispose();

    private static Dictionary<string, object?> P(object? rows) => new() { ["rows"] = rows };

    private static Dictionary<string, object?> Row(int i) => new() { ["i"] = i };

    private IEnumerable<object?> Items(int count, int failAt = -1)
    {
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (i == failAt) throw new FormatException("bad line");
                Volatile.Write(ref _produced, i + 1);
                yield return Row(i);
            }
        }
        finally
        {
            _disposed++;
        }
    }

    private async IAsyncEnumerable<object?> ItemsAsync(int count, int failAt = -1, int waitEvery = 10,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (i % waitEvery == waitEvery - 1) await Task.Yield();
                ct.ThrowIfCancellationRequested();
                if (i == failAt) throw new FormatException("bad line");
                Volatile.Write(ref _produced, i + 1);
                yield return Row(i);
            }
        }
        finally
        {
            _disposed++;
        }
    }

    private IAsyncEnumerable<Value> Source(bool async, int count, int failAt = -1) =>
        async ? ItemsAsync(count, failAt).ReadAhead() : Items(count, failAt).ReadAhead();

    [Theory]
    [CombinatorialSizes]
    public async Task Every_Element_Arrives_Once_And_In_Order(bool async, int count)
    {
        var result = await _db.ExecuteAsync("UNWIND $rows AS r RETURN r.i AS i", P(Source(async, count)));
        var values = result.Select(r => r.Get<long>(0));
        Assert.Equal(Enumerable.Range(0, count).Select(i => (long)i), values);
        Assert.Equal(1, _disposed);
    }

    private sealed class CombinatorialSizesAttribute : Xunit.Sdk.DataAttribute
    {
        public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo testMethod) =>
            from async in new[] { false, true }
            from count in new[] { 0, 1, 63, 64, 65, 256, 5000 }
            select new object[] { async, count };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_Buffer_Is_Bounded_And_The_Source_Is_Closed_With_The_Query(bool async)
    {
        await using (var c = await _db.StreamAsync("UNWIND $rows AS r RETURN r.i AS i", P(Source(async, int.MaxValue))))
        {
            Assert.True(await c.MoveNextAsync());
            await Task.Delay(50); // let it fill the buffer
            Assert.InRange(Volatile.Read(ref _produced), 1, 400);
            Assert.Equal(0, _disposed);
        }
        Assert.Equal(1, _disposed);
        int produced = _produced;
        await Task.Delay(20);
        Assert.Equal(produced, _produced);

        Assert.Equal(100, (await _db.ExecuteAsync("UNWIND $rows AS r RETURN r.i LIMIT 100", P(Source(async, int.MaxValue)))).Count);
        Assert.Equal(2, _disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Error_Of_The_Source_Follows_The_Elements_Before_It(bool async)
    {
        await Assert.ThrowsAsync<FormatException>(async () => await _db.ExecuteAsync(Import, P(Source(async, 1000, failAt: 135))));
        Assert.Equal(0L, _db.NodeCount);
        // the batches completed before the error stay, as without the read-ahead
        await Assert.ThrowsAsync<FormatException>(async () => await _db.ExecuteAsync(
            "UNWIND $rows AS r CALL { WITH r CREATE (:X {i: r.i}) } IN TRANSACTIONS OF 10 ROWS", P(Source(async, 1000, failAt: 135))));
        Assert.Equal(130L, _db.NodeCount);
        Assert.Equal(2, _disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Error_Of_The_Query_Or_Of_A_Conversion_Closes_The_Source(bool async)
    {
        await Assert.ThrowsAnyAsync<GraphQLiteException>(async () =>
            await _db.ExecuteAsync("UNWIND $rows AS r CREATE (:X {v: r.i + date()})", P(Source(async, int.MaxValue))));
        Assert.Equal(1, _disposed);
        await Assert.ThrowsAsync<ArgumentException>(async () => await _db.ExecuteAsync(Import, P(new[] { new object() }.ReadAhead())));
        Assert.Equal(0L, _db.NodeCount);
    }

    [Fact]
    public async Task Cancellation_Interrupts_A_Waiting_Async_Source()
    {
        static async IAsyncEnumerable<int> Stuck([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return 1;
            await Task.Delay(Timeout.Infinite, ct);
        }
        using var cts = new CancellationTokenSource();
        await using var c = await _db.StreamAsync("UNWIND $rows AS r RETURN r", P(Stuck().ReadAhead()), cts.Token);
        Assert.True(await c.MoveNextAsync()); // handed over although the block is not full
        var next = c.MoveNextAsync().AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);

        // the end of the query interrupts it too
        Assert.Equal(1L, (await _db.ExecuteAsync("UNWIND $rows AS r RETURN r LIMIT 1", P(Stuck().ReadAhead()))).Scalar<long>());
    }

    /// <summary>A row whose conversion runs the code of the test.</summary>
    private static IEnumerable<object?> Lazy(Func<int> value)
    {
        yield return value();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Error_Of_A_Conversion_Follows_The_Elements_Before_It(bool async)
    {
        IEnumerable<object?> Rows()
        {
            for (int i = 0; i < 1000; i++) yield return i == 135 ? new() { ["i"] = new object() } : Row(i);
        }
        async IAsyncEnumerable<object?> RowsAsync()
        {
            foreach (var row in Rows())
            {
                await Task.Yield();
                yield return row;
            }
        }
        await Assert.ThrowsAsync<ArgumentException>(async () => await _db.ExecuteAsync(
            "UNWIND $rows AS r CALL { WITH r CREATE (:X {i: r.i}) } IN TRANSACTIONS OF 10 ROWS",
            P(async ? RowsAsync().ReadAhead() : Rows().ReadAhead())));
        Assert.Equal(130L, _db.NodeCount);
    }

    [Fact]
    public async Task Blocks_Converted_Out_Of_Order_Are_Delivered_In_Order()
    {
        // the first element of every other block is slow
        IEnumerable<object?> Rows() => Enumerable.Range(0, 2000).Select(i => (object?)Lazy(() =>
        {
            if (i % 128 == 0) Thread.Sleep(2);
            return i;
        }));
        var result = await _db.ExecuteAsync("UNWIND $rows AS r RETURN r[0] AS i", P(Rows().ReadAhead()));
        Assert.Equal(Enumerable.Range(0, 2000).Select(i => (long)i), result.Select(r => r.Get<long>(0)));
    }

    [Fact]
    public async Task No_Conversion_Is_Running_When_The_Query_Is_Closed()
    {
        for (int round = 0; round < 10; round++)
        {
            bool closed = false;
            int late = 0;
            IEnumerable<object?> Rows() => Enumerable.Range(0, int.MaxValue).Select(i => (object?)Lazy(() =>
            {
                if (i >= 64 && i % 16 == 15) Thread.Sleep(1); // the first block is ready before the others
                if (Volatile.Read(ref closed)) Interlocked.Increment(ref late);
                return i;
            }));
            await using (var c = await _db.StreamAsync("UNWIND $rows AS r RETURN r", P(Rows().ReadAhead())))
            {
                Assert.True(await c.MoveNextAsync());
            }
            Volatile.Write(ref closed, true);
            await Task.Delay(50); // longer than a pause of the conversion
            Assert.Equal(0, Volatile.Read(ref late));
        }
    }

    [Fact]
    public void Works_With_A_Synchronous_Query()
    {
        _db.Execute(Import, P(Items(1000).ReadAhead().ToBlockingEnumerable()));
        Assert.Equal(499500L, _db.Execute("MATCH (x:X) RETURN sum(DISTINCT x.i)").Scalar<long>());
    }

    [Fact]
    public async Task Works_As_A_List_And_In_A_Concurrent_Transaction()
    {
        Assert.Equal(200L, (await _db.ExecuteAsync("UNWIND $rows AS r RETURN count(r) + size($rows)", P(Items(100).ReadAhead()))).Scalar<long>());
        using var tx = _db.BeginConcurrentTransaction();
        await tx.ExecuteAsync(Import, P(Items(100).ReadAhead()));
        _db.Execute("CREATE (:Other)"); // forces the replay
        tx.Commit();
        Assert.Equal(4950L, _db.Execute("MATCH (x:X) RETURN sum(x.i)").Scalar<long>());
        Assert.Equal(2, _disposed);
    }
}
