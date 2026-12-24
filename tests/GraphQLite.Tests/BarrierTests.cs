using Xunit;

namespace GraphQLite.Tests;

/// <summary>A clause must not see the writes of the following ones, although they run together row by row.</summary>
public sealed class BarrierTests : IDisposable
{
    private readonly GraphDatabase _db = GraphDatabase.OpenInMemory();

    public BarrierTests()
    {
        // a chain of 10 nodes (9 relationships); only the first one has p
        Q("UNWIND range(0, 9) AS i CREATE (:N {i: i})");
        Q("MATCH (a:N), (b:N) WHERE b.i = a.i + 1 CREATE (a)-[:R {w: a.i}]->(b)");
        Q("MATCH (a:N {i: 0}) SET a.p = 1");
    }

    public void Dispose() => _db.Dispose();

    private QueryResult Q(string q, Dictionary<string, object?>? p = null) => _db.Execute(q, p);

    private static readonly Dictionary<string, object?> Params = new()
    {
        ["map"] = new Dictionary<string, object?> { ["p"] = 1 },
        ["rows"] = new[] { 1, 2 }.Select(i => new Dictionary<string, object?> { ["id"] = i, ["p"] = i }).ToArray(),
    };

    [Theory]
    // properties
    [InlineData("MATCH (a:N {p: 1})-[:R]->(b) SET b.p = 1", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N {p: 1})-[:R]->(b) SET b += {p: 1}", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N {p: 1})-[:R]->(b) SET b += $map", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N {p: 1})-[:R]->(b) SET b = {p: 1}", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N)-[:R]->(b) WHERE properties(a).p = 1 SET b.p = 1", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N)-[:R]->(b) WHERE a['p'] = 1 SET b.p = 1", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N)-[:R]->(b) WHERE 'p' IN keys(a) SET b.p = 1", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N)-[:R]->(b) WHERE a {.p}.p = 1 SET b.p = 1", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N)-[:R]->(b) WHERE a {.*}.p = 1 SET b.p = 1", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N)-[:R]->(b) WHERE a.i IS NOT NULL REMOVE b.i", "MATCH (n:N) WHERE n.i IS NOT NULL", 1)]
    [InlineData("MATCH (a:N {p: 1})-[:R]->(b) MERGE (b)-[:S]->(c:M) ON CREATE SET b.p = 1", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N {p: 1})-[:R]->(b) CALL { WITH b SET b.p = 1 }", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N {p: 1})-[:R]->(b) FOREACH (x IN [b] | SET x.p = 1)", "MATCH (n {p: 1})", 2)]
    [InlineData("MATCH (a:N {p: 1}) UNWIND [1, 2, 3] AS x WITH a, a.p AS q SET a.p = q + 1", "MATCH (n {p: 2})", 1)]
    [InlineData("MATCH (a:N) WHERE NOT EXISTS { (:N {p: 2}) } SET a.p = 2", "MATCH (n {p: 2})", 10)]
    [InlineData("UNWIND [1, 2] AS i CALL { WITH i MATCH (b:N {p: i}) RETURN b } SET b.p = 2", "MATCH (n {p: 2})", 1)]
    [InlineData("MATCH (a:N)-[r:R]-(b) WHERE r.w < 100 SET r.w = r.w + 100", "MATCH ()-[r:R]->() WHERE r.w < 200", 0)]
    // nodes
    [InlineData("MATCH (a:N), (b:N) CREATE (:N)", "MATCH (n:N)", 110)]
    [InlineData("MATCH (a:N), (b) CREATE (:M)", "MATCH (n:M)", 100)]
    [InlineData("MATCH (a:N), (b:N|X) CREATE (:X)", "MATCH (n:X)", 100)]
    [InlineData("MATCH (a:N), (b:N) CREATE (:$(['N']))", "MATCH (n:N)", 110)]
    [InlineData("UNWIND [1, 2] AS x MATCH (a:N) CREATE (:N)", "MATCH (n:N)", 30)]
    [InlineData("MATCH (a:N) OPTIONAL MATCH (b:N) CREATE (:N)", "MATCH (n:N)", 110)]
    [InlineData("MATCH (a:N) CALL { MATCH (b:N) RETURN count(b) AS c } CREATE (:N {c: c})", "MATCH (n:N {c: 10})", 10)]
    [InlineData("MATCH (a:N) WITH a, COUNT { (:N) } AS c CREATE (:N {c: c})", "MATCH (n:N {c: 10})", 10)]
    [InlineData("UNWIND [1, 2] AS i MERGE (a:K {k: i}) CREATE (:K {k: i + 1})", "MATCH (n:K)", 4)]
    [InlineData("MATCH (a:N), (b:N) MERGE (c:N {k: a.i * 10 + b.i})", "MATCH (n:N)", 110)]
    // relationships
    [InlineData("MATCH (a:N)-[:R]->(b) CREATE (b)-[:R]->(:M)", "MATCH ()-[r:R]->()", 18)]
    [InlineData("MATCH (a:N)-->(b) CREATE (b)-[:S]->(a)", "MATCH ()-[r:S]->()", 9)]
    [InlineData("MATCH (a:N)-[:R]->(b)-[:R]->(c) CREATE (a)-[:R]->(c)", "MATCH ()-[r:R]->()", 17)]
    [InlineData("MATCH (a:N)-[:R]->(b)-[:R]->(c) MERGE (b)-[:$('R')]->(a)", "MATCH ()-[r:R]->()", 17)]
    public void Reads_Do_Not_See_Later_Writes(string query, string check, long expected)
    {
        Q(query, query.Contains('$') && query.Contains("$map") ? Params : null);
        Assert.Equal(expected, Q(check + " RETURN count(*)").Scalar<long>());
    }

    [Theory]
    [InlineData("MATCH (a:N) DETACH DELETE a WITH 1 AS x MATCH (b:N) RETURN count(*)", 0)]
    [InlineData("MATCH (a:N) FOREACH (x IN [1] | CREATE (:M)) WITH a MATCH (b:M) RETURN count(*)", 100)]
    [InlineData("MATCH (a:N)-[:R*2]->(b) CREATE (:M) WITH a MATCH (b:M) RETURN count(*)", 64)]
    [InlineData("MATCH (a:N) CALL { WITH a CREATE (:M) } MATCH (b:M) RETURN count(*)", 100)]
    public void Matches_See_All_The_Previous_Writes(string query, long expected) => Assert.Equal(expected, Q(query).Scalar<long>());

    [Theory]
    [InlineData("MATCH (n:N) WHERE n.p = 1 SET n.p = 2", false)]
    [InlineData("MATCH (n:N) CREATE (:N)", false)]
    [InlineData("MATCH (n:N {p: 1})-[:R]->(b) SET b.q = 1", false)]
    [InlineData("MATCH (:N)-[r:R]->() WHERE r.w > 1 SET r.w = 0", false)]
    [InlineData("MATCH (:N)-[r:R]-() WHERE r.w > 1 SET r.w = 0", true)]
    [InlineData("MATCH (a:N), (b:N) CREATE (a)-[:S]->(b)", false)]
    [InlineData("MATCH (a:N), (b:N) CREATE (a)-[:S]->(:M)", false)]
    [InlineData("MATCH (a:N)-[:R]->(b) CREATE (a)-[:S]->(b)", false)]
    [InlineData("MATCH (a:N)-[:R]->(b) CREATE (a)-[:R]->(b)", true)]
    [InlineData("CREATE (n:N {p: 1}) SET n.q = n.p SET n.p = 3", false)]
    // imports keep reading the rows as they come
    [InlineData("UNWIND $rows AS row CREATE (n:N {id: row.id}) SET n.p = row.p", false)]
    [InlineData("UNWIND $rows AS row WITH row.id AS id, row WHERE row.p > 0 MATCH (n:N {i: id}) SET n.p = row.p", false)]
    [InlineData("UNWIND $rows AS row WITH row WHERE row.p > 0 CALL { WITH row MATCH (n:N {i: row.id}) SET n.p = 5 } IN TRANSACTIONS", false)]
    [InlineData("LOAD CSV WITH HEADERS FROM 'x.csv' AS row CREATE (n:N {id: row.id}) SET n.p = row.p", false)]
    // two rows may carry the same node
    [InlineData("UNWIND $nodes AS n WITH n, n.p AS q SET n.p = q + 1", true)]
    public void Barriers_Are_Only_Added_When_Needed(string query, bool eager)
    {
        var plan = Q("EXPLAIN " + query, Params).Single()[0].AsString();
        Assert.True(plan.Contains("Eager") == eager, plan);
    }
}
