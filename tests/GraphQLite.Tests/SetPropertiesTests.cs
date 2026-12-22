namespace GraphQLite.Tests;

/// <summary>SET and REMOVE of several properties are applied with one write: same results as one at a time.</summary>
public class SetPropertiesTests : IDisposable
{
    private readonly GraphDatabase _db = GraphDatabase.OpenInMemory();

    public void Dispose() => _db.Dispose();

    private QueryResult Q(string query, object? map = null) =>
        _db.Execute(query, new Dictionary<string, object?> { ["map"] = map });

    private string Json(string query) => Q(query).Single()[0].ToJson();

    [Theory] // an assignment sees the ones before it
    [InlineData("SET n.a = n.b, n.b = n.a", 2, 2, 3)]
    [InlineData("SET n.a = 10, n.b = n.a + 1, n.c = n.b + 1", 10, 11, 12)]
    [InlineData("SET n.a = 10, n.b = 20, n.c = n.a + n.b", 10, 20, 30)]
    [InlineData("SET n.a = 10, n.b = properties(n).a, n.c = n['b']", 10, 10, 10)]
    [InlineData("SET n.a = 10, m.b = m.a + 1, n.c = 5", 10, 11, 5)] // m is the same node
    [InlineData("SET n.a = 10, n.b = COUNT { MATCH (x:N) WHERE x.a = 10 }, n.c = 0", 10, 1, 0)]
    [InlineData("SET n.a = 10, n.b = size(keys(n)), n.d = 1, n.c = size(keys(n))", 10, 4, 5)]
    [InlineData("SET n.a = 5, n.a = n.a + 1, n.a = n.a * 2", 12, 2, 3)]
    [InlineData("SET n.a = 5, n.a = 6, n.b = 7", 6, 7, 3)]
    [InlineData("SET n.c = coalesce(n.zz, n.b, 9), n.b = CASE WHEN n.a = 1 THEN 100 ELSE 0 END, n.a = 7", 7, 100, 2)]
    public void Assignments_Are_Sequential(string set, long a, long b, long c)
    {
        Q("CREATE (:N {a: 1, b: 2, c: 3, id: 0})");
        Q("MATCH (n:N) MATCH (m:N) " + set);
        var row = Q("MATCH (n:N) RETURN n.a, n.b, n.c").Single();
        Assert.Equal((a, b, c), (row.Get<long>(0), row.Get<long>(1), row.Get<long>(2)));
    }

    [Fact]
    public void Statistics_And_Nulls()
    {
        Q("CREATE (:N {a: 1, b: 2})-[:R {a: 1, b: 2}]->(:M)");
        foreach (var e in new[] { "(e:N)", "()-[e:R]->()" })
        {
            Assert.Equal(3, Q($"MATCH {e} SET e.a = null, e.b = 5, e.c = 6, e.neverSeen = null").Statistics.PropertiesSet);
            Assert.Equal("{\"b\":5,\"c\":6}", Json($"MATCH {e} RETURN properties(e)"));
            Assert.Equal(2, Q($"MATCH {e} REMOVE e.a, e.b, e.c, e.alsoNever").Statistics.PropertiesSet);
            Assert.Equal("{}", Json($"MATCH {e} RETURN properties(e)"));
            Assert.Equal(2, Q($"MATCH {e} SET e = $map", new Dictionary<string, object?> { ["x"] = 1, ["y"] = "z" }).Statistics.PropertiesSet);
            Assert.Equal(3, Q($"MATCH {e} SET e = {{x: 2, w: 3}}").Statistics.PropertiesSet); // y removed
            Q($"MATCH {e} SET e += {{x: null, k: [1, 2]}}");
            Assert.Equal(["k", "w"], Q($"MATCH {e} UNWIND keys(e) AS k RETURN k ORDER BY k").Select(r => r.Get<string>(0)));
            Q($"MATCH {e} SET e = {{}}");
            Assert.Equal("{}", Json($"MATCH {e} RETURN properties(e)"));
        }
        Assert.Equal(0, Q("OPTIONAL MATCH (n:Missing) SET n.a = 1, n.b = 2 REMOVE n.a, n.b").Statistics.PropertiesSet);
    }

    [Fact]
    public void Invalid_Values_And_Constraints_Roll_Back()
    {
        Q("CREATE CONSTRAINT FOR (u:U) REQUIRE u.k IS UNIQUE");
        Q("CREATE (:U {k: 1, v: 1}), (:U {k: 2, v: 2})");
        Assert.Throws<ConstraintViolationException>(() => Q("MATCH (u:U {k: 1}) SET u.v = 9, u.k = 2"));
        Assert.Throws<ConstraintViolationException>(() => Q("MATCH (u:U {k: 1}) SET u += {v: 9, k: 2}"));
        Assert.Throws<ConstraintViolationException>(() => Q("MATCH (u:U {k: 1}) SET u.k = 2, u.k = 3")); // conflict in between
        Assert.Throws<CypherRuntimeException>(() => Q("MATCH (u:U {k: 1}) MATCH (o:U {k: 2}) SET u.v = 9, u.w = o"));
        Assert.Throws<CypherRuntimeException>(() => Q("MATCH (u:U {k: 1}) MATCH (o:U {k: 2}) SET u += {v: 9, w: [o]}"));
        Assert.Equal("[1,2]", Json("MATCH (u:U) WITH u ORDER BY u.k RETURN collect(u.v)"));
        Q("MATCH (u:U {k: 1}) SET u += {k: 1, v: 3}"); // its own value is not a conflict
        Q("MATCH (u:U {k: 1}) SET u = {k: 7, v: 4}");
        Q("CREATE (:U {k: 1})"); // released
        Assert.Throws<ConstraintViolationException>(() => Q("CREATE (:U {k: 7})"));
        Assert.Equal(4L, Q("MATCH (u:U {k: 7}) RETURN u.v").Scalar<long>());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Same_As_One_Property_At_A_Time(int seed)
    {
        Q("CREATE CONSTRAINT FOR (n:N) REQUIRE n.id IS UNIQUE");
        Q("CREATE INDEX FOR (n:N) ON (n.p0)");
        Q("CREATE INDEX FOR (n:L) ON (n.p1)");
        Q("UNWIND range(0, 19) AS i CREATE (:N:L {id: i, side: 'a'}), (:N:L {id: i + 1000, side: 'b'})");
        var rnd = new Random(seed);
        object? Random() => rnd.Next(8) switch
        {
            0 or 1 => null,
            2 => rnd.Next(4),
            3 => (double)rnd.Next(4), // equal to the integer, different type
            4 => "s" + rnd.Next(4),
            5 => new string('x', rnd.Next(1, 12_000)), // long enough for chained blobs and truncated index keys
            6 => rnd.Next(2) == 0,
            _ => new List<object?> { rnd.Next(3), "e" },
        };
        for (int step = 0; step < 300; step++)
        {
            int id = rnd.Next(20);
            var map = Enumerable.Range(0, 8).Where(_ => rnd.Next(2) == 0).ToDictionary(i => "p" + i, _ => Random());
            int kind = rnd.Next(4);
            var names = map.Keys.ToArray();
            var ps = new Dictionary<string, object?> { ["id"] = id, ["map"] = map };
            var one = new Dictionary<string, object?> { ["id"] = id + 1000, ["map"] = map };
            string values = string.Join(", ", names.Select(k => $"n.{k} = $map.{k}")), removes = string.Join(", ", names.Select(k => "n." + k));
            if (names.Length == 0) continue;
            _db.Execute("MATCH (n:N {id: $id}) " + kind switch
            {
                0 => "SET n += $map", 1 => "SET n = $map SET n.id = $id, n.side = 'a'", 2 => "SET " + values, _ => "REMOVE " + removes,
            }, ps);
            if (kind == 1)
                foreach (var k in Enumerable.Range(0, 8).Select(i => "p" + i).Except(names)) _db.Execute($"MATCH (n:N {{id: $id}}) SET n.{k} = null", one);
            foreach (var k in names)
                _db.Execute($"MATCH (n:N {{id: $id}}) " + (kind == 3 ? $"REMOVE n.{k}" : $"SET n.{k} = $map.{k}"), one);
        }
        string State(string side, int shift) => Q($"MATCH (n:N {{side: '{side}'}}) UNWIND keys(n) AS k WITH n, k ORDER BY n.id, k WHERE k <> 'side' AND k <> 'id' " +
            $"RETURN collect([n.id - {shift}, k, n[k]])").Single()[0].ToJson();
        Assert.Equal(State("b", 1000), State("a", 0));
        // the indexes agree with a scan
        foreach (var (label, key) in new[] { ("N", "p0"), ("L", "p1") })
            foreach (var v in new object[] { 0, 1, 2, 3, 1.0, "s0", "s1", "s2", "s3", true, false })
            {
                var p = new Dictionary<string, object?> { ["v"] = v };
                Assert.Equal(_db.Execute($"MATCH (n:{label}) WHERE coalesce(n.{key}) = $v RETURN count(n)", p).Scalar<long>(),
                    _db.Execute($"MATCH (n:{label} {{{key}: $v}}) RETURN count(n)", p).Scalar<long>());
            }
    }

    [Fact]
    public void Merge_And_Reopen()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gql-set-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rows = Enumerable.Range(0, 500).Select(i => (object?)Enumerable.Range(0, 60).ToDictionary(k => "k" + k, k => (object?)(k == 0 ? i % 250 : $"{i}-{k}"))).ToList();
            using (var db = GraphDatabase.Open(dir))
            {
                db.Execute("CREATE CONSTRAINT FOR (n:W) REQUIRE n.k0 IS UNIQUE");
                db.Execute("UNWIND $rows AS r MERGE (n:W {k0: r.k0}) ON CREATE SET n = r, n.created = true ON MATCH SET n += r, n.a = 1, n.b = 2",
                    new Dictionary<string, object?> { ["rows"] = rows });
            }
            using (var db = GraphDatabase.Open(dir))
            {
                Assert.Equal(250L, db.Execute("MATCH (n:W) WHERE size(keys(n)) = 63 AND n.created AND n.a = 1 AND n.b = 2 RETURN count(n)").Scalar<long>());
                Assert.Equal("257-59", db.Execute("MATCH (n:W {k0: 7}) RETURN n.k59").Scalar<string>());
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
