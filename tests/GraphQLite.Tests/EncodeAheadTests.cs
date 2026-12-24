using Xunit;

namespace GraphQLite.Tests;

/// <summary>The properties encoded on several threads must give the same graph as a run on one thread.</summary>
public sealed class EncodeAheadTests
{
    private const string Op = "EncodeProperties";

    private static GraphDatabase Open(int threads) => GraphDatabase.OpenInMemory(new DatabaseOptions { MaxDegreeOfParallelism = threads });

    /// <summary>Rows with about <paramref name="width"/> properties of every type, some of them null or with a key of their own.</summary>
    private static IEnumerable<Dictionary<string, object?>> Rows(int count, int width = 24)
    {
        for (int i = 0; i < count; i++)
        {
            var d = new Dictionary<string, object?> { ["id"] = i, ["list"] = new object?[] { i, "x" + i }, ["sub"] = new Dictionary<string, object?> { ["a"] = i } };
            for (int k = 0; k < width; k++)
                d["k" + k] = (i + k) % 7 == 0 ? null : (k % 3) switch { 0 => i * k, 1 => "a string value " + i, _ => (object)(i / 3.0) };
            if (i % 97 == 0) d["only" + i] = i;
            yield return d;
        }
    }

    private static Dictionary<string, object?> P(object? rows) => new() { ["rows"] = rows };

    private static string Dump(GraphDatabase db) =>
        string.Join("\n", db.Execute("MATCH (n) RETURN id(n) AS id, labels(n) AS l, toJson(properties(n)) AS p ORDER BY id").Select(r => $"{r[0]} {r[1]} {r[2]}"))
        + "\n--\n"
        + string.Join("\n", db.Execute("MATCH (a)-[r]->(b) RETURN id(r) AS id, id(a), type(r), id(b), toJson(properties(r)) AS p ORDER BY id").Select(r => $"{r[0]} {r[1]} {r[2]} {r[3]} {r[4]}"));

    [Theory]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n = r")]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n += r")]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n.a = r.k1, n.b = r.k4, n.c = r.list, n.d = r.sub, n.e = r.k0 + 1, n.f = r.k7, n.g = r.k10, n.h = r.k13, n.i = r.k16")]
    [InlineData("UNWIND $rows AS r CREATE (n:L $x) SET n.id = r.id, n.big = r")]
    [InlineData("UNWIND $rows AS r CREATE (n:L {id: r.id, big: r, n: size(r.list), up: toUpper(r.k1)})")]
    [InlineData("UNWIND $rows AS r CREATE (n:L {id: r.id, big: r})-[x:R {big: r}]->(m:M) SET m = r, n:Z, x.w = r.id")]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n = r WITH n, r WHERE r.id % 2 = 0 CREATE (m:M {big: r, of: n.id})")]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n = r CREATE (m:M {big: r}) CREATE (n)-[:R {big: r}]->(m)")]
    // the input goes back to its own slots, not to those of the rows being written
    [InlineData("UNWIND [1, 2, 3] AS x UNWIND $rows AS r WITH x, r WHERE r.id < 700 UNWIND [r.id, -r.id] AS y CREATE (n:L {x: x, y: y, big: r})")]
    // rows kept in memory after a CREATE that found its properties ready
    [InlineData("UNWIND $rows AS r CREATE (n:L {big: r}) WITH n, r ORDER BY r.id DESC CREATE (m:M {big: r})")]
    [InlineData("UNWIND $rows AS r CREATE (n:L {big: r}) WITH n, r MATCH (z:Z) CREATE (m:M {big: r})")]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n = r WITH n WHERE n.id < 100 CALL { WITH n CREATE (:M {big: properties(n)}) }")]
    [InlineData("UNWIND $rows AS r CALL { WITH r CREATE (n:L) SET n = r } IN TRANSACTIONS OF 100 ROWS")]
    [InlineData("UNWIND $rows AS r CALL { WITH r UNWIND r.list AS i CREATE (n:L {big: r}) CREATE (:M {i: i}) }")]
    [InlineData("UNWIND $rows AS r CALL { WITH r CREATE (n:L {big: r}) RETURN n } CREATE (n)-[:R {big: r}]->(:M)")]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n = r RETURN count(*)")]
    [InlineData("UNWIND $rows AS r CREATE (n:L) SET n = r RETURN n.id AS id ORDER BY id DESC LIMIT 5")]
    public void Same_Graph_As_One_Thread(string query)
    {
        foreach (bool lazy in new[] { true, false })
        {
            var dumps = new List<string>();
            foreach (int threads in new[] { 1, 8 })
            {
                using var db = Open(threads);
                db.Execute("CREATE INDEX FOR (n:L) ON (n.id)");
                db.Execute("CREATE (:Z)");
                var rows = Rows(1500);
                var p = P(lazy ? rows : rows.ToList());
                p["x"] = null;
                var plan = db.Execute("EXPLAIN " + query, p).Single()[0].AsString();
                if (!query.Contains("$x")) Assert.Contains(Op, plan);
                var res = db.Execute(query, p);
                dumps.Add(string.Join(",", res.Select(r => r[0])) + res.Statistics + Dump(db));
                Assert.Equal(db.Execute("MATCH (n:L) RETURN count(n.id)").Scalar<long>(), db.Execute("MATCH (n:L) WHERE n.id >= -1e9 RETURN count(*)").Scalar<long>());
            }
            Assert.True(dumps[0] == dumps[1], query);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(1000)]
    [InlineData(5000)]
    public void Every_Row_Is_Written_Whatever_Their_Number_And_Size(int count)
    {
        foreach (int width in new[] { 0, 40 })
        {
            using var db = Open(8);
            db.Execute("UNWIND $rows AS r CREATE (n:L) SET n = r", P(Rows(count, width)));
            var ids = db.Execute("MATCH (n:L) RETURN n.id ORDER BY id(n)").Select(r => r[0].AsInt64()).ToArray();
            Assert.Equal(Enumerable.Range(0, count).Select(i => (long)i), ids);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(700)]
    public void Errors_Are_Those_Of_One_Thread(int at)
    {
        IEnumerable<object> Failing()
        {
            foreach (var r in Rows(at)) yield return r;
            throw new InvalidOperationException("source");
        }

        IEnumerable<object> Wrong()
        {
            foreach (var r in Rows(2000)) yield return (int)r["id"]! == at ? 42 : r;
        }

        IEnumerable<object> Duplicate()
        {
            foreach (var r in Rows(2000))
            {
                if ((int)r["id"]! == at) r["id"] = 3;
                yield return r;
            }
        }

        foreach (int threads in new[] { 1, 8 })
        {
            using var db = Open(threads);
            db.Execute("CREATE CONSTRAINT FOR (n:L) REQUIRE n.id IS UNIQUE");
            const string q = "UNWIND $rows AS r CREATE (n:L) SET n = r";
            Assert.Equal("source", Assert.Throws<InvalidOperationException>(() => db.Execute(q, P(Failing()))).Message);
            Assert.Contains("Integer", Assert.Throws<CypherRuntimeException>(() => db.Execute(q, P(Wrong()))).Message);
            Assert.Throws<ConstraintViolationException>(() => db.Execute(q, P(Duplicate())));
            Assert.Equal(0L, db.NodeCount);
            // the batches before the error stay
            Assert.ThrowsAny<Exception>(() => db.Execute("UNWIND $rows AS r CALL { WITH r CREATE (n:L) SET n = r } IN TRANSACTIONS OF 50 ROWS", P(Failing())));
            Assert.Equal(at / 50 * 50, db.NodeCount);
        }
    }

    [Fact]
    public void Entities_Passed_As_Parameters_Are_Copied()
    {
        using var db = Open(8);
        db.Execute("UNWIND $rows AS r CREATE (n:L) SET n = r", P(Rows(500)));
        var nodes = db.Execute("MATCH (n:L) RETURN n").Select(r => (object)r[0]).ToList();
        db.Execute("UNWIND $rows AS r CREATE (n:Copy) SET n = r", P(nodes));
        Assert.Equal(500L, db.Execute("MATCH (a:L), (b:Copy) WHERE id(b) = id(a) + 500 AND properties(a) = properties(b) RETURN count(*)").Scalar<long>());
    }

    [Fact]
    public void Rows_Are_Not_Read_Ahead_When_Somebody_Sees_The_First_Ones()
    {
        using var db = Open(8);
        int read = 0;
        IEnumerable<object> Counted()
        {
            foreach (var r in Rows(3000))
            {
                read++;
                yield return r;
            }
        }
        using (var tx = db.BeginTransaction())
        {
            using var c = tx.Stream("UNWIND $rows AS r CREATE (n:L) SET n = r RETURN n.id", P(Counted()));
            for (int i = 1; i <= 500; i++)
            {
                Assert.True(c.MoveNext());
                Assert.Equal(i, read);
            }
        }
        read = 0;
        db.Execute("UNWIND $rows AS r CREATE (n:L) SET n = r WITH n LIMIT 300 SET n.seen = 1", P(Counted()));
        Assert.Equal(300, read);
    }

    [Fact]
    public async Task Asynchronous_Sources()
    {
        static async IAsyncEnumerable<object?> Source(int count, int pause)
        {
            foreach (var r in Rows(count))
            {
                if ((int)r["id"]! % pause == 0) await Task.Yield();
                yield return r;
            }
        }
        foreach (int pause in new[] { 1, 7, 100, 100_000 })
        {
            using var db = Open(8);
            await db.ExecuteAsync("UNWIND $rows AS r CREATE (n:L) SET n = r", P(Source(1500, pause)));
            await db.ExecuteAsync("UNWIND $rows AS r CREATE (n:L) SET n = r", P(Rows(1500).ReadAhead()));
            var ids = db.Execute("MATCH (n:L) RETURN n.id ORDER BY id(n)").Select(r => r[0].AsInt64()).ToArray();
            Assert.Equal(Enumerable.Range(0, 3000).Select(i => (long)i % 1500), ids);
        }
    }

    [Fact]
    public void Concurrent_Transactions_Replay()
    {
        using var db = Open(8);
        using var tx = db.BeginConcurrentTransaction();
        tx.Execute("UNWIND $rows AS r CREATE (n:L) SET n = r RETURN count(*)", P(Rows(1000)));
        db.Execute("CREATE (:Other {new: 1})");
        tx.Commit();
        Assert.Equal(1001L, db.NodeCount);
    }

    [Fact]
    public void Null_Properties_Are_Not_Counted()
    {
        using var db = Open(8);
        var res = db.Execute("UNWIND [{a: 1, b: null}, {a: null, b: 2}] AS r CREATE (n:L) SET n = r");
        Assert.Equal(2, res.Statistics.PropertiesSet);
    }
}
