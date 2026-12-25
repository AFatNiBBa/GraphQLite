using Xunit;

namespace GraphQLite.Tests;

public class PropsShapeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gql_shapes_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void Names_Of_A_Rolled_Back_Transaction_Are_Saved_When_Used_Later()
    {
        using (var db = GraphDatabase.Open(_dir))
        {
            using (var tx = db.BeginTransaction())
            {
                tx.Execute("CREATE (:Later {later: 1})");
                tx.Rollback();
            }
            using (var tx = db.BeginTransaction()) tx.Commit(); // writes nothing
            db.Execute("CREATE (:Later {later: 2})");
        }
        using (var db = GraphDatabase.Open(_dir))
            Assert.Equal(2, db.Execute("MATCH (n:Later) RETURN n.later AS x").Scalar<long>());
    }

    private static Dictionary<string, object?> Row(int id, IEnumerable<string> keys, Func<string, object> value)
    {
        var d = new Dictionary<string, object?> { ["id"] = (long)id };
        foreach (var k in keys) d[k] = value(k);
        return d;
    }

    private static void Same(GraphDatabase db, Dictionary<long, Dictionary<string, object?>> expected)
    {
        var rows = db.Execute("MATCH (n:L) RETURN n, properties(n) AS p, keys(n) AS k, n.a5 AS a5");
        Assert.Equal(expected.Count, rows.Count);
        foreach (var row in rows)
        {
            var n = row.Get<Node>("n");
            var want = expected[n.Properties["id"].AsInt64()];
            Assert.Equal(want.Keys.Order(), n.Properties.Keys.Order());
            Assert.Equal(want.Keys.Order(), row["k"].ListItems.ToArray().Select(x => x.AsString()).Order());
            foreach (var (k, v) in want)
            {
                Assert.Equal(Value.FromObject(v), n.Properties[k]);
                Assert.Equal(Value.FromObject(v), row["p"].MapItems[k]);
            }
            Assert.Equal(Value.FromObject(want.GetValueOrDefault("a5")), row["a5"]);
        }
    }

    [Fact]
    public void Survives_Changes_And_Reopening()
    {
        var rnd = new Random(7);
        var all = Enumerable.Range(0, 40).Select(i => "a" + i).ToArray();
        // few regular lists, some lists met once, properties beyond a slot (4 KB) and beyond 16-bit offsets
        IEnumerable<string> Keys(int i) => (i % 5) switch
        {
            0 => all,
            1 => all[..7],
            2 => all.Where(_ => rnd.Next(2) == 0).ToArray(),
            3 => all[3..20],
            _ => [],
        };
        object Any(int i, string k) => rnd.Next(4) switch
        {
            0 => (long)rnd.Next(),
            1 => rnd.NextDouble(),
            2 => new string('x', i % 50 == 0 ? rnd.Next(4000) : rnd.Next(30)),
            _ => "v" + rnd.Next(1000),
        };
        var expected = new Dictionary<long, Dictionary<string, object?>>();
        for (int i = 0; i < 2000; i++) expected[i] = Row(i, Keys(i), k => Any(i, k));
        for (int i = 2000; i < 2010; i++) expected[i] = Row(i, all, k => new string('y', 3000));

        for (int round = 0; round < 4; round++)
        {
            using var db = GraphDatabase.Open(_dir);
            if (round == 0)
            {
                db.Execute("UNWIND $rows AS r CREATE (n:L) SET n = r", new Dictionary<string, object?> { ["rows"] = expected.Values.ToList() });
                Assert.InRange(db.Store.Shapes.Count, 4, 40); // the lists met once are not added
            }
            else Assert.InRange(db.Store.Shapes.Count, 4, 200);
            Same(db, expected);
            for (int i = 0; i < 300; i++)
            {
                long id = rnd.Next(2010);
                var row = expected[id];
                string k = all[rnd.Next(all.Length)];
                if (rnd.Next(3) == 0)
                {
                    db.Execute($"MATCH (n:L) WHERE n.id = $id REMOVE n.{k}", new Dictionary<string, object?> { ["id"] = id });
                    row.Remove(k);
                }
                else
                {
                    row[k] = Any(rnd.Next(100), k);
                    db.Execute($"MATCH (n:L) WHERE n.id = $id SET n.{k} = $v", new Dictionary<string, object?> { ["id"] = id, ["v"] = row[k] });
                }
            }
            Same(db, expected);
        }
        using (var db = GraphDatabase.Open(_dir)) Same(db, expected);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void One_Property_At_A_Time_Gives_The_Same_As_All_Together(int seed)
    {
        var rnd = new Random(seed);
        var all = Enumerable.Range(0, 30).Select(i => "a" + i).ToArray();
        object Any() => rnd.Next(6) switch
        {
            0 => (long)rnd.Next(100),
            1 => rnd.NextInt64(),
            2 => rnd.NextDouble(),
            3 => new string('x', rnd.Next(rnd.Next(30) == 0 ? 5000 : 40)),
            4 => new DateOnly(2000, 1, 1).AddDays(rnd.Next(9000)),
            _ => new List<object?> { 1L, "é", new Dictionary<string, object?> { ["k"] = rnd.Next(1000) } },
        };
        var expected = new Dictionary<long, Dictionary<string, object?>>();
        for (int i = 0; i < 60; i++) expected[i] = Row(i, i % 4 == 3 ? all[..2] : all, _ => Any());
        using (var db = GraphDatabase.Open(_dir))
        {
            db.Execute("CREATE CONSTRAINT FOR (n:L) REQUIRE n.id IS UNIQUE");
            db.Execute("CREATE INDEX FOR (n:L) ON (n.a3)");
            db.Execute("UNWIND $rows AS r CREATE (n:L) SET n = r CREATE (n)-[e:E]->(n) SET e = r", new Dictionary<string, object?> { ["rows"] = expected.Values.ToList() });
            for (int i = 0; i < 1500; i++)
            {
                long id = rnd.Next(60);
                var row = expected[id];
                var keys = rnd.GetItems(all, rnd.Next(1, 4)).Distinct().ToArray();
                var p = new Dictionary<string, object?> { ["id"] = id };
                var map = new Dictionary<string, object?>();
                foreach (var k in keys) p[k] = map[k] = rnd.Next(4) == 0 ? null : Any();
                p["m"] = map;
                string Set(string v) => string.Join(", ", keys.Select(k => $"{v}.{k} = ${k}"));
                string set = rnd.Next(4) switch
                {
                    0 => "SET n += $m, e += $m",
                    1 when map.Values.All(x => x is null) => $"REMOVE {string.Join(", ", keys.Select(k => $"n.{k}, e.{k}"))}",
                    _ => $"SET {Set("n")}, {Set("e")}",
                };
                using var tx = db.BeginTransaction();
                tx.Execute($"MATCH (n:L {{id: $id}})-[e:E]->() {set}", p);
                if (rnd.Next(5) == 0) continue; // rolled back
                tx.Commit();
                foreach (var (k, v) in map) if (v is null) row.Remove(k); else row[k] = v;
            }
            Check(db);
        }
        using (var db = GraphDatabase.Open(_dir)) Check(db);

        void Check(GraphDatabase db)
        {
            Same(db, expected);
            Assert.Equal(60L, db.Execute("MATCH (n:L)-[e:E]->() WHERE properties(n) = properties(e) RETURN count(*) AS c").Scalar<long>());
            foreach (var g in expected.Values.Where(r => r.GetValueOrDefault("a3") is long or string).GroupBy(r => r["a3"]))
                Assert.Equal(g.Count(), db.Execute("MATCH (n:L {a3: $v}) RETURN count(n) AS c", new Dictionary<string, object?> { ["v"] = g.Key }).Scalar<long>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void List_Added_By_A_Rolled_Back_Transaction_Is_Saved_When_Used_Later(bool concurrent)
    {
        const string create = "UNWIND range(1, 50) AS i CREATE (:L {id: i, a: 1, b: 'x'})";
        using (var db = GraphDatabase.Open(_dir))
        {
            using (var tx = concurrent ? db.BeginConcurrentTransaction() : db.BeginTransaction())
            {
                tx.Execute(create);
                tx.Rollback();
            }
            Assert.Equal(1, db.Store.Shapes.Count);
            using (var tx = db.BeginTransaction()) tx.Commit(); // writes nothing
            using (var tx = concurrent ? db.BeginConcurrentTransaction() : db.BeginTransaction())
            {
                tx.Execute(create);
                tx.Commit();
            }
        }
        using (var db = GraphDatabase.Open(_dir))
        {
            Assert.Equal(1, db.Store.Shapes.Count);
            Assert.Equal(50, db.Execute("MATCH (n:L) WHERE n.b = 'x' AND n.a = 1 RETURN count(n) AS c").Scalar<long>());
        }
    }

    [Fact]
    public void Entities_All_Different_Do_Not_Fill_The_Table()
    {
        var rnd = new Random(3);
        using var db = GraphDatabase.OpenInMemory();
        var rows = Enumerable.Range(0, 20000)
            .Select(i => Row(i, Enumerable.Range(0, 24).Where(_ => rnd.Next(2) == 0).Select(k => "a" + k).ToArray(), k => 1L))
            .ToList();
        db.Execute("UNWIND $rows AS r CREATE (n:L) SET n = r", new Dictionary<string, object?> { ["rows"] = rows });
        Assert.InRange(db.Store.Shapes.Count, 0, 5);
        Same(db, rows.ToDictionary(r => (long)r["id"]!));
    }
}
