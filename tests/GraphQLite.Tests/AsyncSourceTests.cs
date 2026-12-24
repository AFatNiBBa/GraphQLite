using System.Runtime.CompilerServices;

namespace GraphQLite.Tests;

/// <summary>Asynchronous sequences as parameters: the plan stops while they are not ready and then goes on.</summary>
public class AsyncSourceTests : IDisposable
{
    private readonly GraphDatabase _db = GraphDatabase.OpenInMemory();
    private int _produced, _disposed;

    public void Dispose() => _db.Dispose();

    private static Dictionary<string, object?> P(object? rows) => new() { ["rows"] = rows };

    /// <summary>Is never ready at once: neither the elements, nor the end, nor the disposal.</summary>
    private async IAsyncEnumerable<object?> Slow(int count, int failAt = -1, [EnumeratorCancellation] CancellationToken ct = default)
    {
        try
        {
            for (int i = 0; i < count; i++)
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                if (i == failAt) throw new FormatException("bad line");
                _produced++;
                yield return i;
            }
            await Task.Yield();
        }
        finally
        {
            await Task.Yield();
            _disposed++;
        }
    }

    /// <summary>Hands over an element only when told to.</summary>
    private sealed class Gate
    {
        private readonly System.Threading.Channels.Channel<int> _ch = System.Threading.Channels.Channel.CreateUnbounded<int>();
        public void Push(int i) => _ch.Writer.TryWrite(i);
        public void End() => _ch.Writer.Complete();
        public IAsyncEnumerable<int> Items => _ch.Reader.ReadAllAsync();
    }

    private static string Dump(QueryResult r) =>
        string.Join("\n", r.Select(x => string.Join("|", x.Values.Select(v => v.ToString())))) + "\n" + r.Statistics;

    private static void Seed(GraphDatabase db)
    {
        db.Execute("CREATE INDEX FOR (p:P) ON (p.id)");
        db.Execute("UNWIND range(0, 19) AS i CREATE (:P {id: i, g: i % 3})");
        db.Execute("MATCH (a:P), (b:P) WHERE b.id = a.id + 1 CREATE (a)-[:NEXT {w: a.id}]->(b)");
    }

    /// <summary>Every operator above a source that waits at each element gives what it gives for a list.</summary>
    [Theory]
    [InlineData("UNWIND $rows AS r RETURN r")]
    [InlineData("UNWIND $rows AS r WITH r WHERE r % 2 = 0 RETURN r * 2 AS x")]
    [InlineData("UNWIND $rows AS r RETURN r SKIP 3 LIMIT 5")]
    [InlineData("UNWIND $rows AS r RETURN r LIMIT 0")]
    [InlineData("UNWIND $rows AS r RETURN DISTINCT r % 4 AS k")]
    [InlineData("UNWIND $rows AS r RETURN r ORDER BY r % 5, r DESC")]
    [InlineData("UNWIND $rows AS r RETURN r ORDER BY r % 5, r DESC LIMIT 4")]
    [InlineData("UNWIND $rows AS r RETURN count(*), sum(r), collect(r), avg(r)")]
    [InlineData("UNWIND $rows AS r RETURN count(*)")]
    [InlineData("UNWIND $rows AS r RETURN r % 3 AS k, count(*) AS c")]
    [InlineData("UNWIND $rows AS r RETURN r % 3 AS k, r % 2 AS j, collect(r) AS c, count(DISTINCT r % 5) AS d")]
    [InlineData("UNWIND $rows AS r WITH r / 4 AS k, max(r) AS m WHERE m > 5 RETURN k, m ORDER BY m DESC")]
    [InlineData("UNWIND $rows AS r UNWIND [1, 2] AS k RETURN r, k")]
    [InlineData("UNWIND $rows AS r MATCH (p:P {id: r}) RETURN r, p.g")]
    [InlineData("UNWIND $rows AS r MATCH (p) WHERE id(p) = r RETURN r, p.id")]
    [InlineData("UNWIND $rows AS r MATCH (p:P) WHERE p.g = r RETURN r, count(p) AS c")]
    [InlineData("UNWIND $rows AS r MATCH (p) WHERE p.id > r RETURN r, count(p) AS c")]
    [InlineData("UNWIND $rows AS r OPTIONAL MATCH (p:P {id: r + 10})-[:NEXT]->(q) RETURN r, q.id")]
    [InlineData("UNWIND $rows AS r MATCH (p:P {id: r})-[e:NEXT*1..3]->(q) RETURN r, q.id, size(e)")]
    [InlineData("UNWIND $rows AS r MATCH x = (p:P {id: r})-[:NEXT]->() RETURN length(x), r")]
    [InlineData("UNWIND $rows AS r MATCH (a:P {id: r}), (b:P {id: 15}), x = shortestPath((a)-[:NEXT*]->(b)) RETURN r, length(x)")]
    [InlineData("UNWIND $rows AS r CALL { WITH r MATCH (p:P) WHERE p.g = r RETURN count(p) AS c } RETURN r, c")]
    [InlineData("UNWIND $rows AS r CALL { WITH r MATCH (p:P) WHERE p.g = r RETURN p.id AS i } RETURN r, i")]
    [InlineData("UNWIND $rows AS r CALL db.labels() YIELD label RETURN r, label")]
    [InlineData("UNWIND $rows AS r RETURN r UNION ALL UNWIND [100, 101] AS r RETURN r")]
    [InlineData("UNWIND [1, 100] AS r RETURN r UNION UNWIND $rows AS r RETURN r")]
    [InlineData("UNWIND $rows AS r WITH count(r) AS n UNWIND $more AS m RETURN n, m")]
    [InlineData("UNWIND $rows AS r RETURN r UNION ALL UNWIND $more AS r RETURN r")]
    [InlineData("UNWIND $rows AS r RETURN r + size($rows) AS x")]
    [InlineData("UNWIND [1, 2] AS k UNWIND $rows AS r RETURN k, r")]
    [InlineData("UNWIND $rows AS r CREATE (n:X {i: r}) RETURN n.i")]
    [InlineData("UNWIND $rows AS r CREATE (n:X {i: r}) SET n.j = r + 1 REMOVE n.i")]
    [InlineData("UNWIND $rows AS r MERGE (p:P {id: r * 3}) ON CREATE SET p.new = true ON MATCH SET p.old = true RETURN p.id, p.new, p.old")]
    [InlineData("UNWIND $rows AS r MERGE (p:P {g: r}) RETURN r, count(p) AS c")]
    [InlineData("UNWIND $rows AS r MATCH (p:P {id: r}) DETACH DELETE p")]
    [InlineData("UNWIND $rows AS r MATCH (p:P {id: r}) SET p.id = p.id + 100")]
    [InlineData("UNWIND $rows AS r FOREACH (k IN range(0, r) | CREATE (:X {i: k}))")]
    [InlineData("UNWIND $rows AS r MATCH (p:P) WHERE p.g = r CREATE (:P {g: r})")]
    [InlineData("UNWIND $rows AS r CALL { WITH r CREATE (:X {i: r}) } IN TRANSACTIONS OF 5 ROWS")]
    [InlineData("UNWIND $rows AS r MATCH (p:$('P') {id: r}) RETURN r, p.g")]
    [InlineData("UNWIND $rows AS r MATCH (p:$any(['P', 'X'])) WHERE p.g = r RETURN r, count(p) AS c")]
    [InlineData("UNWIND $rows AS r MATCH (p:$('P') {id: r})-[:$('NEXT')*1..3]->(q) RETURN r, q.id")]
    [InlineData("UNWIND $rows AS r CREATE (n:$('L' + (r % 3)) {i: r}) RETURN labels(n)")]
    [InlineData("CREATE (b:B) WITH b UNWIND $rows AS r CREATE (b)-[:HAS]->(:X {i: r}) RETURN count(*)")]
    public async Task Same_Result_As_A_List(string query)
    {
        const string state = "MATCH (n) OPTIONAL MATCH (n)-[e]->(m) RETURN labels(n), properties(n), type(e), properties(m) ORDER BY id(n), id(e)";
        foreach (int count in new[] { 0, 1, 12 })
        {
            using var plain = GraphDatabase.OpenInMemory();
            using var db = GraphDatabase.OpenInMemory();
            Seed(plain);
            Seed(db);
            var list = P(Enumerable.Range(0, count).ToArray());
            list["more"] = new[] { 0, 1, 2 };
            var expected = plain.Execute(query, list);
            var slow = P(Slow(count));
            slow["more"] = Slow(3);
            var actual = await db.ExecuteAsync(query, slow);
            Assert.Equal(Dump(expected), Dump(actual));
            Assert.Equal(Dump(plain.Execute(state)), Dump(db.Execute(state)));
        }
    }

    [Fact]
    public async Task The_Thread_Is_Free_While_The_Source_Is_Not_Ready()
    {
        var g = new Gate();
        var run = _db.ExecuteAsync("UNWIND $rows AS r CREATE (:X {i: r}) RETURN r", P(g.Items)).AsTask(); // would block here
        for (int i = 0; i < 3; i++)
        {
            Assert.False(run.IsCompleted);
            g.Push(i);
            await Task.Delay(5);
        }
        Assert.Equal(0L, _db.NodeCount); // not committed yet, and readers are free
        g.End();
        Assert.Equal(3, (await run).Count);
        Assert.Equal(3L, _db.NodeCount);
    }

    [Fact]
    public async Task Rows_Are_Streamed_As_The_Source_Produces_Them()
    {
        var g = new Gate();
        await using var c = await _db.StreamAsync("UNWIND $rows AS r RETURN r * 10 AS x", P(g.Items));
        Assert.Equal(["x"], c.Columns);
        for (int i = 0; i < 3; i++)
        {
            var next = c.MoveNextAsync();
            Assert.False(next.IsCompleted);
            g.Push(i);
            Assert.True(await next);
            Assert.Equal(i * 10, c.Current.Get<long>(0));
        }
        g.End();
        Assert.False(await c.MoveNextAsync());
        Assert.False(await c.MoveNextAsync());
    }

    [Fact]
    public async Task Synchronous_Methods_Reject_An_Asynchronous_Source()
    {
        const string q = "UNWIND $rows AS r CREATE (:X {i: r})";
        using (var tx = _db.BeginTransaction())
        {
            foreach (var run in new Action[] { () => tx.Execute(q, P(Slow(3))), () => tx.Stream(q, P(Slow(3))) })
                Assert.Contains("ExecuteAsync", Assert.Throws<GraphQLiteException>(run).Message);
            tx.Commit();
        }
        Assert.Throws<GraphQLiteException>(() => _db.Execute(q, P(Slow(3).ReadAhead())));
        Assert.Throws<GraphQLiteException>(() => _db.Execute("RETURN size($rows)", P(Slow(3))));
        Assert.Equal((0, 0L), (_produced, _db.NodeCount));
        _db.Execute(q, P(Slow(3).ToBlockingEnumerable()));
        await _db.ExecuteAsync(q, P(new[] { 1 }));
        await _db.ExecuteAsync(q, P(Enumerable.Range(0, 2).Where(i => i > 0)));
        Assert.Equal(5L, _db.NodeCount);
    }

    [Fact]
    public async Task The_Source_Is_Closed_Before_The_Query_Returns()
    {
        Assert.Equal(2, (await _db.ExecuteAsync("UNWIND $rows AS r RETURN r LIMIT 2", P(Slow(int.MaxValue)))).Count);
        Assert.Equal((2, 1), (_produced, _disposed));

        await using (var c = await _db.StreamAsync("UNWIND $rows AS r RETURN r", P(Slow(int.MaxValue)))) await c.MoveNextAsync();
        Assert.Equal(2, _disposed);

        using var tx = _db.BeginTransaction();
        await tx.ExecuteAsync("CREATE (:Keep)");
        await Assert.ThrowsAsync<FormatException>(async () => await tx.ExecuteAsync("UNWIND $rows AS r CREATE (:X)", P(Slow(9, failAt: 5))));
        Assert.Equal(3, _disposed);
        await Assert.ThrowsAnyAsync<GraphQLiteException>(async () => await tx.ExecuteAsync("UNWIND $rows AS r CREATE (:X {v: r + date()})", P(Slow(9))));
        Assert.Equal(4, _disposed);
        await tx.CommitAsync();
        Assert.Equal(1L, _db.NodeCount);
    }

    [Fact]
    public async Task The_Token_Of_The_Query_Reaches_A_Waiting_Source()
    {
        static async IAsyncEnumerable<int> Stuck([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return 1;
            await Task.Delay(Timeout.Infinite, ct);
        }
        using var cts = new CancellationTokenSource();
        var run = _db.ExecuteAsync("UNWIND $rows AS r CREATE (:X)", P(Stuck()), cts.Token).AsTask();
        var list = _db.ExecuteAsync("RETURN size($rows)", P(Stuck()), cts.Token).AsTask();
        Assert.False(run.IsCompleted || list.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => list);
        Assert.Equal(0L, _db.NodeCount);
        _db.Execute("CREATE (:Y)"); // the writer gate was released
    }

    [Fact]
    public async Task An_Updating_Cursor_Is_Completed_When_Disposed()
    {
        await using (var c = await _db.StreamAsync("UNWIND $rows AS r CREATE (n:X {i: r}) RETURN n.i", P(Slow(10)))) await c.MoveNextAsync();
        Assert.Equal((10L, 1), (_db.NodeCount, _disposed));
        int seen = 0;
        await foreach (var r in await _db.StreamAsync("UNWIND $rows AS r CREATE (n:X {i: r}) RETURN n.i AS i", P(Slow(10)))) Assert.Equal(seen++, r.Get<long>(0));
        Assert.Equal((10, 20L), (seen, _db.NodeCount));
        // a failure while it is completed rolls it back
        await using (var c = await _db.StreamAsync("UNWIND $rows AS r CREATE (n:X {i: r}) RETURN n.i", P(Slow(10, failAt: 5)))) await c.MoveNextAsync();
        Assert.Equal(20L, _db.NodeCount);
        _db.Execute("CREATE (:Y)");
    }

    [Fact]
    public async Task An_Open_Cursor_Is_Buffered_Or_Completed_By_The_Asynchronous_Methods_Only()
    {
        using (var tx = _db.BeginTransaction())
        {
            var c = await tx.StreamAsync("UNWIND $rows AS r CREATE (n:X {i: r}) RETURN n.i", P(Slow(5)));
            Assert.True(await c.MoveNextAsync());
            Assert.Throws<GraphQLiteException>(() => tx.Execute("RETURN 1"));
            Assert.Throws<GraphQLiteException>(tx.Commit);
            Assert.Equal(5L, (await tx.ExecuteAsync("MATCH (x:X) RETURN count(x)")).Scalar<long>());
            for (int i = 1; i < 5; i++)
            {
                Assert.True(await c.MoveNextAsync());
                Assert.Equal(i, c.Current.Get<long>(0));
            }
            Assert.False(await c.MoveNextAsync());
            _ = await tx.StreamAsync("UNWIND $rows AS r CREATE (n:X {i: r}) RETURN n.i", P(Slow(5)));
            await tx.CommitAsync();
        }
        Assert.Equal((10L, 2), (_db.NodeCount, _disposed));

        // a rollback cannot wait, but stops the source
        using (var tx = _db.BeginTransaction())
        {
            var c = await tx.StreamAsync("UNWIND $rows AS r CREATE (n:X {i: r}) RETURN n.i", P(Slow(int.MaxValue)));
            await c.MoveNextAsync();
            tx.Rollback();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await c.MoveNextAsync());
            await c.DisposeAsync();
        }
        for (int i = 0; i < 200 && Volatile.Read(ref _disposed) < 3; i++) await Task.Delay(5);
        Assert.Equal((10L, 3), (_db.NodeCount, _disposed));
    }

    [Fact]
    public async Task A_Concurrent_Transaction_Replays_The_Same_Elements()
    {
        using var tx = _db.BeginConcurrentTransaction();
        await tx.ExecuteAsync("UNWIND $rows AS r CREATE (:X {i: r})", P(Slow(10)));
        _db.Execute("CREATE (:Other)"); // forces the replay
        await tx.CommitAsync();
        Assert.Equal((10, 1), (_produced, _disposed));
        Assert.Equal(45L, _db.Execute("MATCH (x:X) RETURN sum(x.i)").Scalar<long>());
    }

    [Fact]
    public async Task Waits_For_Durability_And_Many_Queries_Together()
    {
        var dir = Directory.CreateTempSubdirectory("gqlasync").FullName;
        try
        {
            using (var db = GraphDatabase.Open(dir, new DatabaseOptions { Sync = SyncMode.Full }))
            {
                await Task.WhenAll(Enumerable.Range(0, 20).Select(async k =>
                {
                    static async IAsyncEnumerable<int> Few()
                    {
                        for (int i = 0; i < 20; i++)
                        {
                            await Task.Yield();
                            yield return i;
                        }
                    }
                    if (k % 2 == 0) await db.ExecuteAsync("UNWIND $rows AS r CREATE (:X {i: r})", P(Few()));
                    else Assert.Equal(190L, (await db.ExecuteAsync("UNWIND $rows AS r RETURN sum(r)", P(Few().ReadAhead()))).Scalar<long>());
                }));
                Assert.Equal(200L, db.NodeCount);
                using var tx = await db.BeginTransactionAsync();
                Assert.Equal(200L, (await tx.ExecuteAsync("MATCH (x:X) RETURN count(x)")).Scalar<long>());
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
