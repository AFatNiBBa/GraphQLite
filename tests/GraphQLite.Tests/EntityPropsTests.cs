using Xunit;

namespace GraphQLite.Tests;

/// <summary>Properties of the returned entities: they share the names (<see cref="PropsShape"/>), which must not be visible.</summary>
public class EntityPropsTests
{
    private static Dictionary<string, Value> Random(Random rnd, int max)
    {
        var d = new Dictionary<string, Value>();
        for (int k = rnd.Next(max); k > 0; k--) d["key" + rnd.Next(40)] = Value.FromInt(rnd.Next(1000));
        return d;
    }

    private static void AssertSame(Dictionary<string, Value> expected, IReadOnlyDictionary<string, Value> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        // more than once: after some lookups the search changes
        for (int round = 0; round < 3; round++)
        {
            for (int k = 0; k < 41; k++)
            {
                string key = "key" + k;
                bool found = expected.TryGetValue(key, out var e);
                Assert.Equal(found, actual.TryGetValue(key, out var a));
                Assert.Equal(found, actual.ContainsKey(key));
                Assert.Equal(e, a);
                if (found) Assert.Equal(e, actual[key]);
                else Assert.Throws<KeyNotFoundException>(() => actual[key]);
            }
        }
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Keys, actual.Keys);
        Assert.Equal(expected.Values, actual.Values);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)] // parallel scan: the workers share the shapes
    public void Same_Content_As_A_Dictionary(int parallelism)
    {
        using var db = GraphDatabase.OpenInMemory(new DatabaseOptions { MaxDegreeOfParallelism = parallelism });
        var rnd = new Random(1);
        // many more shapes than the ones kept
        var maps = Enumerable.Range(0, 5000).Select(i => Random(rnd, i % 2 == 0 ? 4 : 30)).ToList();
        db.Execute("UNWIND $maps AS m CREATE (n:N) SET n = m CREATE (n)-[r:R]->(n) SET r = m", new Dictionary<string, object?> { ["maps"] = maps });
        db.Execute("UNWIND range(1, 60000) AS i CREATE (:N)");
        var nodes = db.Execute("MATCH (n:N) RETURN n").Select(r => r.Get<Node>(0)).Take(maps.Count).ToList();
        for (int i = 0; i < maps.Count; i++) AssertSame(maps[i], nodes[i].Properties);
        var rels = db.Execute("MATCH (n:N)-[r:R]->() RETURN r").Select(r => r.Get<Relationship>(0)).ToList();
        for (int i = 0; i < maps.Count; i += 10) AssertSame(maps[i], rels[i].Properties);
    }

    [Fact]
    public void Entities_Are_Independent()
    {
        using var db = GraphDatabase.OpenInMemory();
        db.Execute("CREATE (:A {x: 1, y: 'a'}), (:A {x: 2, y: 'b'}), (:A {y: 'c', x: 3}), (:B)");
        var a = db.Execute("MATCH (n:A) RETURN n ORDER BY n.x").Select(r => r.Get<Node>(0)).ToArray();
        Assert.Equal([1L, 2L, 3L], a.Select(n => n["x"].AsInt64()));
        Assert.Equal(["y", "x"], a[2].Properties.Keys);
        Assert.False(a[0].Properties.Keys is string[], "the names shared with the other nodes must not be modifiable");
        Assert.True(a[0]["missing"].IsNull);
        Assert.Throws<ArgumentNullException>(() => a[0].Properties.ContainsKey(null!));
        Assert.Empty(db.Execute("MATCH (n:B) RETURN n").Scalar<Node>()!.Properties);

        // a returned node does not change, and its properties can be used as a parameter
        db.Execute("MATCH (n:A {x: 1}) SET n.z = 5, n.x = 10");
        Assert.Equal("{x: 1, y: 'a'}", db.Execute("RETURN $p", new Dictionary<string, object?> { ["p"] = a[0].Properties }).Scalar<Value>().ToString());
        Assert.Equal("{\"x\":1,\"y\":\"a\"}", db.Execute("RETURN toJson($p)", new Dictionary<string, object?> { ["p"] = a[0].Properties }).Scalar<string>());
    }
}
