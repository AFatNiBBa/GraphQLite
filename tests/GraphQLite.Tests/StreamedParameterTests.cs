namespace GraphQLite.Tests;

/// <summary>UNWIND over a lazy sequence passed as a parameter: elements are pulled while the query runs.</summary>
public class StreamedParameterTests : IDisposable
{
    private readonly GraphDatabase _db = GraphDatabase.OpenInMemory();

    public void Dispose() => _db.Dispose();

    /// <summary>A source that can be read only once and records how it is used.</summary>
    private sealed class Source(int count, Action<int>? onItem = null)
    {
        public int Produced, Started, Disposed;

        public IEnumerable<object?> Items()
        {
            Started++;
            if (Started > 1) throw new InvalidOperationException("read twice");
            try
            {
                for (int i = 0; i < count; i++)
                {
                    onItem?.Invoke(i);
                    Produced++;
                    yield return new Dictionary<string, object?> { ["i"] = i };
                }
            }
            finally
            {
                Disposed++;
            }
        }
    }

    private static Dictionary<string, object?> P(object? rows) => new() { ["rows"] = rows };

    [Fact]
    public void Elements_Are_Pulled_One_At_A_Time()
    {
        var s = new Source(int.MaxValue);
        using (var c = _db.Stream("UNWIND $rows AS r RETURN r.i AS i", P(s.Items())))
        {
            for (int k = 0; k < 3; k++)
            {
                Assert.True(c.MoveNext());
                Assert.Equal(k, c.Current.Get<long>(0));
                Assert.Equal(k + 1, s.Produced);
            }
        }
        Assert.Equal(1, s.Disposed); // closed with the cursor

        s = new Source(int.MaxValue);
        Assert.Equal(5, _db.Execute("UNWIND $rows AS r RETURN r.i LIMIT 5", P(s.Items())).Count);
        Assert.Equal((5, 1), (s.Produced, s.Disposed));

        s = new Source(0);
        Assert.Empty(_db.Execute("UNWIND $rows AS r RETURN r", P(s.Items())));
        Assert.Equal((1, 1), (s.Started, s.Disposed));
    }

    [Theory]
    [InlineData("UNWIND $rows AS r CREATE (:X {i: r.i})")]
    [InlineData("CREATE (b:Batch) WITH b UNWIND $rows AS r CREATE (b)-[:HAS]->(:X {i: r.i})")]
    [InlineData("MATCH (n:Missing) WITH count(n) AS c UNWIND $rows AS r CREATE (:X {i: r.i + c})")]
    public void Rows_Are_Written_While_The_Source_Is_Read(string query)
    {
        using var tx = _db.BeginTransaction();
        long max = 0;
        // when a row is requested the store of the transaction already holds the previous ones, except for a small
        // block whose properties may be encoded ahead (EncodeAheadOp)
        var s = new Source(1000, i => max = Math.Max(max, i - tx.Store.NodeCount));
        tx.Execute(query, P(s.Items()));
        tx.Commit();
        Assert.True(max <= 64, $"{max} rows were read ahead");
        Assert.Equal(499_500L, _db.Execute("MATCH (x:X) RETURN sum(x.i)").Scalar<long>());
        Assert.Equal(1, s.Disposed);
    }

    [Fact]
    public void In_Transactions_Commits_While_The_Source_Is_Read()
    {
        var committed = new List<long>();
        var s = new Source(30, i => { if (i % 10 == 5) committed.Add(_db.NodeCount); });
        _db.Execute("UNWIND $rows AS r CALL { WITH r CREATE (:X {i: r.i}) } IN TRANSACTIONS OF 10 ROWS", P(s.Items()));
        Assert.Equal([0L, 10L, 20L], committed);
        Assert.Equal(30L, _db.NodeCount);
    }

    [Theory] // the parameter is needed more than once: it is collected into a list, and still read only once
    [InlineData("UNWIND $rows AS r RETURN count(r) + size($rows)", 20L)]
    [InlineData("UNWIND [1, 2, 3] AS k UNWIND $rows AS r RETURN count(*)", 30L)]
    [InlineData("UNWIND $rows AS a UNWIND $rows AS b RETURN count(*)", 100L)]
    [InlineData("UNWIND [1, 2] AS k CALL { UNWIND $rows AS r RETURN count(r) AS c } RETURN sum(c)", 20L)]
    [InlineData("UNWIND [1, 2] AS k CALL { WITH 1 AS x UNWIND $rows AS r RETURN count(r) AS c } RETURN sum(c)", 20L)]
    [InlineData("UNWIND [1, 2] AS k CALL { WITH count(*) AS x UNWIND $rows AS r RETURN count(r) AS c } RETURN sum(c)", 20L)]
    [InlineData("RETURN size($rows)", 10L)]
    public void Other_Uses_Get_A_List(string query, long expected)
    {
        var s = new Source(10);
        Assert.Equal(expected, _db.Execute(query, P(s.Items())).Scalar<long>());
        Assert.Equal(1, s.Started);
    }

    [Fact]
    public void Union_Branches_Can_Each_Stream_Or_Share_The_Parameter()
    {
        var s = new Source(4);
        Assert.Equal(8, _db.Execute("UNWIND $rows AS r RETURN r.i AS i UNION ALL UNWIND $rows AS r RETURN r.i AS i", P(s.Items())).Count);
        Source a = new(2), b = new(3);
        Assert.Equal(5, _db.Execute("UNWIND $a AS r RETURN r.i AS i UNION ALL UNWIND $b AS r RETURN r.i AS i",
            new Dictionary<string, object?> { ["a"] = a.Items(), ["b"] = b.Items() }).Count);
    }

    [Fact]
    public void The_Same_Plan_Accepts_Sequences_And_Plain_Values()
    {
        const string q = "UNWIND $rows AS r RETURN r";
        long[] Run(object? rows) => _db.Execute(q, P(rows)).Select(r => r.Get<long>(0)).ToArray();
        Assert.Equal([1L, 2L], Run(new[] { 1, 2 }));
        Assert.Equal([2L, 4L], Run(new List<int> { 1, 2 }.Select(x => x * 2)));
        Assert.Equal([7L], Run(7));
        Assert.Empty(Run(null));
        Assert.Equal("abc", _db.Execute(q, P("abc")).Scalar<string>()); // a string is not a sequence of characters
        Assert.Single(_db.Execute(q, P(new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2 })));
    }

    [Fact]
    public void A_Failing_Source_Rolls_Back_The_Statement()
    {
        using var tx = _db.BeginTransaction();
        tx.Execute("CREATE (:Keep)");
        var s = new Source(10, i => { if (i == 5) throw new FormatException("bad line"); });
        Assert.Throws<FormatException>(() => tx.Execute("UNWIND $rows AS r CREATE (:X)", P(s.Items())));
        Assert.Equal(1, s.Disposed);
        s = new Source(10);
        Assert.ThrowsAny<GraphQLiteException>(() => tx.Execute("UNWIND $rows AS r CREATE (:X {v: r.i + date()})", P(s.Items())));
        Assert.Equal(1, s.Disposed);
        tx.Commit();
        Assert.Equal(1L, _db.NodeCount);
    }

    [Fact]
    public void Rollback_And_Cancellation_Close_The_Source()
    {
        var s = new Source(int.MaxValue);
        var tx = _db.BeginReadTransaction();
        tx.Stream("UNWIND $rows AS r RETURN r", P(s.Items())).MoveNext();
        tx.Rollback();
        Assert.Equal(1, s.Disposed);

        using var cts = new CancellationTokenSource();
        s = new Source(int.MaxValue, i => { if (i == 10) cts.Cancel(); });
        Assert.ThrowsAny<OperationCanceledException>(() => _db.Execute("UNWIND $rows AS r CREATE (:X)", P(s.Items()), cts.Token));
        Assert.Equal((11, 1), (s.Produced, s.Disposed));
        Assert.Equal(0L, _db.NodeCount);
    }

    [Fact]
    public void The_Source_Cannot_Use_The_Transaction_That_Reads_It()
    {
        using var tx = _db.BeginTransaction();
        foreach (var use in new Action[] { () => tx.Execute("RETURN 1"), tx.Commit, tx.Rollback })
        {
            var s = new Source(3, i => { if (i == 1) use(); });
            var e = Assert.Throws<GraphQLiteException>(() => tx.Execute("UNWIND $rows AS r CREATE (:X)", P(s.Items())));
            Assert.Contains("cannot use the transaction", e.Message);
        }
        tx.Execute("CREATE (:Y)"); // still usable
        tx.Commit();
        Assert.Equal(1L, _db.NodeCount);
        // another transaction is fine
        using var other = _db.Stream("MATCH (y:Y) RETURN 5 AS v");
        IEnumerable<long> Values() { while (other.MoveNext()) yield return other.Current.Get<long>(0); }
        _db.Execute("UNWIND $rows AS v CREATE (:Z {v: v})", P(Values()));
        Assert.Equal(5L, _db.Execute("MATCH (z:Z) RETURN z.v").Scalar<long>());
    }

    [Fact]
    public void A_Concurrent_Transaction_Replays_The_Same_Elements()
    {
        var s = new Source(10);
        using var tx = _db.BeginConcurrentTransaction();
        tx.Execute("UNWIND $rows AS r CREATE (:X {i: r.i})", P(s.Items()));
        _db.Execute("CREATE (:Other)"); // forces the replay
        tx.Commit();
        Assert.Equal(1, s.Started);
        Assert.Equal(45L, _db.Execute("MATCH (x:X) RETURN sum(x.i)").Scalar<long>());
    }

    [Fact]
    public async Task Works_With_ExecuteAsync()
    {
        await _db.ExecuteAsync("UNWIND $rows AS r CREATE (:X {i: r.i})", P(new Source(10).Items()));
        Assert.Equal(10L, _db.NodeCount);
    }
}
