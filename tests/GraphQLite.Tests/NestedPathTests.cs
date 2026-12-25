using Xunit;

namespace GraphQLite.Tests;

public class NestedPathTests
{
    private static readonly string[] Keys = ["a", "b", "c", "è", "a long key, longer than the others", ""];

    private static Value Random(Random rnd, int depth, bool nested = false)
    {
        int kind = nested ? rnd.Next(13, 18) : rnd.Next(depth > 0 ? 18 : 13);
        return kind switch
        {
            0 => Value.Null,
            1 => Value.FromBool(rnd.Next(2) == 0),
            2 => Value.FromInt(rnd.NextInt64(long.MinValue, long.MaxValue) >> rnd.Next(64)),
            3 => Value.FromObject(rnd.NextDouble()),
            4 => Value.FromString(new string('é', rnd.Next(100))),
            5 => Value.FromObject(new DateOnly(2000, 1, 1).AddDays(rnd.Next(9000))),
            6 => Value.FromObject(new TimeOnly(rnd.NextInt64(TimeSpan.TicksPerDay))),
            7 => Value.FromObject(new DateTime(rnd.NextInt64(DateTime.MaxValue.Ticks))),
            8 => Value.FromObject(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.FromMinutes(rnd.Next(-600, 600)))),
            9 => Cypher("datetime('2024-05-06T07:08:09[Europe/Rome]')"),
            10 => Cypher("time('10:11:12.5+03:00')"),
            11 => Cypher("duration('P1Y2M3DT4H5M6.7S')"),
            12 => Cypher(rnd.Next(2) == 0 ? "point({x: 1, y: 2})" : "point({x: 1, y: 2, z: 3})"),
            13 or 14 => Value.FromList(Enumerable.Range(0, rnd.Next(5)).Select(_ => Random(rnd, depth - 1)).ToArray()),
            _ => Value.FromMap(Keys.Where(_ => rnd.Next(3) > 0).ToDictionary(k => k, _ => Random(rnd, depth - 1))),
        };
    }

    /// <summary>Steps that mostly exist in the value, and sometimes do not or make no sense there.</summary>
    private static string RandomPath(Random rnd, Value v)
    {
        string path = "";
        for (int i = 1 + rnd.Next(4); i > 0; i--)
        {
            string key = Keys[rnd.Next(5)];
            int at = rnd.Next(-5, 5);
            bool guided = rnd.Next(8) > 0;
            if (guided && v.Kind == ValueKind.Map && v.MapItems.Keys.Where(k => k != "").ToArray() is { Length: > 0 } keys)
                v = v.MapItems[key = keys[rnd.Next(keys.Length)]];
            else if (guided && v.Kind == ValueKind.List && v.ListItems.Length > 0)
            {
                int n = v.ListItems.Length, k = rnd.Next(n);
                v = v.ListItems[k];
                path += $"[{(rnd.Next(2) == 0 ? k : k - n)}]";
                continue;
            }
            else if (guided && path != "") break;
            path += rnd.Next(5) switch { 0 when !guided => $"[{at}]", 1 => $"['{key}']", _ => $".`{key}`" };
        }
        return path;
    }

    private static readonly Dictionary<string, Value> _constants = [];

    private static Value Cypher(string expr)
    {
        if (_constants.TryGetValue(expr, out var v)) return v;
        using var db = GraphDatabase.OpenInMemory();
        return _constants[expr] = db.Execute("RETURN " + expr + " AS v")[0]["v"];
    }

    private static string Outcome(Func<QueryResult> run)
    {
        try { return run()[0]["v"].ToString()!; }
        catch (CypherRuntimeException e) { return "error: " + e.Message; }
    }

    [Fact]
    public void Same_Result_As_On_The_Whole_Value()
    {
        var rnd = new Random(5);
        using var db = GraphDatabase.OpenInMemory();
        int values = 0, errors = 0;
        for (int i = 0; i < 3000; i++)
        {
            // more properties than those read, and sometimes more than a slot can hold
            var props = new Dictionary<string, Value> { ["x"] = Random(rnd, 4), ["p"] = Random(rnd, 4, true), ["y"] = Value.FromString(new string('y', i % 20 == 0 ? 9000 : 3)) };
            var parameters = new Dictionary<string, object?> { ["p"] = Value.FromMap(props) };
            bool rel = i % 3 == 0;
            db.Execute(rel ? "CREATE ()-[n:R]->() SET n = $p" : "CREATE (n:R) SET n = $p", parameters);
            string path = RandomPath(rnd, props["p"]);
            string match = rel ? "MATCH ()-[n:R]->()" : "MATCH (n:R)";
            // coalesce() hides the chain: the property is built, and the steps run on it one by one
            string whole = "coalesce(n.p, null)";
            string expected = Outcome(() => db.Execute($"{match} WITH {whole} AS w RETURN w{path} AS v"));
            Assert.Equal(expected, Outcome(() => db.Execute($"{match} RETURN n.p{path} AS v")));
            Assert.Equal(expected, Outcome(() => db.Execute($"{match} RETURN [n][0]['p']{path} AS v")));
            if (expected.StartsWith("error")) errors++; else if (expected != "null") values++;
            db.Execute("MATCH (n) DETACH DELETE n");
        }
        Assert.True(values > 200 && errors > 50, $"{values} values, {errors} errors");
    }

    [Fact]
    public void Works_In_Every_Clause()
    {
        using var db = GraphDatabase.OpenInMemory();
        db.Execute("UNWIND range(1, 6) AS i CREATE (:N {i: i, m: {g: i % 2, deep: {v: i}, l: [i, i * 10]}})");
        Assert.Equal(21L, db.Execute("MATCH (n:N) WHERE n.m.deep.v > 0 RETURN sum(n.m.deep.v) AS v").Scalar<long>());
        Assert.Equal("[[0, 120], [1, 90]]", db.Execute(
            "MATCH (n:N) WITH n.m.g AS g, sum(n.m.l[-1]) AS s ORDER BY g RETURN collect([g, s]) AS v")[0]["v"].ToString());
        // grouping by a map, then reading inside the key: n is not there any more
        Assert.Equal("[1, 2, 3, 4, 5, 6]", db.Execute(
            "MATCH (n:N) RETURN n.m.deep.v AS v, n.m.deep AS d, count(*) AS c ORDER BY n.m.deep.v")
            .Select(r => r["v"].ToString()).Aggregate("[", (a, x) => a == "[" ? a + x : a + ", " + x) + "]");
        // a write to the property that the next rows still have to read
        db.Execute("MATCH (a:N), (b:N) WHERE a.i = 1 AND b.m.deep.v > 0 SET a.m.deep.v = a.m.deep.v + 1");
        Assert.Equal(7L, db.Execute("MATCH (n:N {i: 1}) RETURN n.m.deep.v AS v").Scalar<long>());
        db.Execute("CREATE (:W {m: {v: 1}}), (:W {m: {v: 2}}), (:W {m: {v: 3}})");
        Assert.Equal(6L, db.Execute("MATCH (a:W) MATCH (b:W) WHERE b.m.v > 1 SET a.m.v = 0 RETURN count(*) AS c").Scalar<long>());
        Assert.True(db.Execute("MATCH (n:N {i: 2}) RETURN n.m.missing.v AS v")[0]["v"].IsNull);
        Assert.True(db.Execute("MATCH (n:N {i: 2}) RETURN n.missing.a.b AS v")[0]["v"].IsNull);
        Assert.Equal(3L, db.Execute("WITH {a: {b: [1, 2, 3]}} AS m RETURN m.a.b[-1] AS v").Scalar<long>());
        Assert.Equal(2024L, db.Execute("CREATE (n:D {m: {d: date('2024-01-02')}}) RETURN n.m.d.year AS v").Scalar<long>());
    }
}
