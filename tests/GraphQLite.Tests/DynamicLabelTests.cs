namespace GraphQLite.Tests;

/// <summary>Labels and relationship types computed at execution time: $(expr), $all(expr), $any(expr).</summary>
public class DynamicLabelTests : IDisposable
{
    private readonly GraphDatabase _db = GraphDatabase.OpenInMemory();

    public void Dispose() => _db.Dispose();

    private QueryResult Q(string q, Dictionary<string, object?>? p = null) => _db.Execute(q, p);

    private static string Rows(QueryResult r) => string.Join("\n", r.Select(x => string.Join(" | ", x.Values)).Order(StringComparer.Ordinal));

    private static readonly Dictionary<string, object?> Params = new()
    {
        ["a"] = "A", ["ab"] = new[] { "A", "B" }, ["bc"] = new[] { "B", "C" }, ["none"] = Array.Empty<string>(), ["missing"] = "Missing",
        ["am"] = new[] { "A", "Missing" }, ["dup"] = new[] { "A", "A" }, ["r"] = "R", ["rs"] = new[] { "R", "S" }, ["x"] = 3, ["xs"] = new[] { 1, 3, 3, 99 },
    };

    private void Seed()
    {
        // every combination of labels, some nodes without any
        Q("""
            UNWIND range(0, 599) AS i CREATE (n {i: i, x: i % 40, s: 's' + (i % 40), kind: 'ABC'[i % 3]})
            FOREACH (_ IN CASE WHEN i % 2 = 0 THEN [1] ELSE [] END | SET n:A)
            FOREACH (_ IN CASE WHEN i % 3 = 0 THEN [1] ELSE [] END | SET n:B)
            FOREACH (_ IN CASE WHEN i % 5 = 0 THEN [1] ELSE [] END | SET n:C)
            """.Replace("'ABC'[i % 3]", "['A', 'B', 'C'][i % 3]"));
        Q("MATCH (a), (b) WHERE b.i = a.i + 1 AND a.i % 2 = 0 CREATE (a)-[:R]->(b)");
        Q("MATCH (a), (b) WHERE b.i = a.i + 1 AND a.i % 2 = 1 CREATE (a)-[:S]->(b)");
        Q("MATCH (a), (b) WHERE b.i = a.i + 7 CREATE (a)-[:T]->(b)");
    }

    [Theory]
    [InlineData("(n:$($a))", "(n:A)")]
    [InlineData("(n:$all($a))", "(n:A)")]
    [InlineData("(n:$any($a))", "(n:A)")]
    [InlineData("(n:$('A'))", "(n:A)")]
    [InlineData("(n:$($ab))", "(n:A&B)")]
    [InlineData("(n:$($dup))", "(n:A)")]
    [InlineData("(n:$any($ab))", "(n:A|B)")]
    [InlineData("(n:$any($am))", "(n:A)")]
    [InlineData("(n:$($am))", "(n:Missing)")]
    [InlineData("(n:$($missing))", "(n:Missing)")]
    [InlineData("(n:$any($missing))", "(n:Missing)")]
    [InlineData("(n:$($none))", "(n)")]
    [InlineData("(n:$any($none))", "(n:Missing)")]
    [InlineData("(n:C:$($ab))", "(n:C&A&B)")]
    [InlineData("(n:C&$any($ab))", "(n:C&(A|B))")]
    [InlineData("(n:$($a):$any($bc))", "(n:A&(B|C))")]
    [InlineData("(n:$any($ab):$any($bc))", "(n:(A|B)&(B|C))")]
    [InlineData("(n:(A|C):$any($bc))", "(n:(A|C)&(B|C))")]
    [InlineData("(n:!$($a))", "(n:!A)")]
    [InlineData("(n:B|$($a))", "(n:B|A)")]
    [InlineData("(n:!$any($ab)&C)", "(n:!(A|B)&C)")]
    public void Nodes_Match_As_With_Static_Labels(string dynamic, string expected)
    {
        Seed();
        string[] wheres = ["", "WHERE n.x = $x", "WHERE $x = n.x AND n.s = 's3'", "WHERE n.x IN $xs", "WHERE n.x > 5 AND n.x <= 8", "WHERE n.x < 2",
            "WHERE n.s STARTS WITH 's1'", "WHERE n.x = null", "WHERE n.x = 's3'"];
        string[] schemas = ["RETURN 1", "CREATE INDEX FOR (n:A) ON (n.x)", "CREATE INDEX FOR (n:B) ON (n.s)", "CREATE INDEX FOR (n:B) ON (n.x)", "CREATE CONSTRAINT FOR (n:C) REQUIRE n.i IS UNIQUE"];
        foreach (var schema in schemas)
        {
            Q(schema);
            foreach (var where in wheres)
            {
                // the reference never uses an index
                var reference = Rows(Q($"MATCH {expected} WITH n {where} RETURN n.i", Params));
                Assert.Equal(reference, Rows(Q($"MATCH {dynamic} {where} RETURN n.i", Params)));
            }
            Assert.Equal(Rows(Q($"MATCH {expected} WITH n WHERE n.i = 30 RETURN n.i")), Rows(Q($"MATCH {dynamic} WHERE n.i = 30 RETURN n.i", Params)));
            var label = dynamic[2..^1];
            Assert.Equal(Rows(Q($"MATCH {expected} RETURN n.i")), Rows(Q($"MATCH (n) WHERE n{label} RETURN n.i", Params)));
            Assert.Equal(Rows(Q($"MATCH (m)-->{expected} RETURN m.i, n.i")), Rows(Q($"MATCH (m)-->{dynamic} RETURN m.i, n.i", Params)));
            Assert.Equal(Rows(Q($"MATCH (m:B) RETURN m.i, EXISTS {{ (m)--{expected} }}")), Rows(Q($"MATCH (m:B) RETURN m.i, EXISTS {{ (m)--{dynamic} }}", Params)));
        }
    }

    [Theory]
    [InlineData("[r:$($r)]", "[r:R]")]
    [InlineData("[r:$any($r)]", "[r:R]")]
    [InlineData("[r:$any($rs)]", "[r:R|S]")]
    [InlineData("[r:$($rs)]", "[r:Missing]")]
    [InlineData("[r:T|$($r)]", "[r:T|R]")]
    [InlineData("[r:$($r)|T|$('S')]", "[r:T|R|S]")]
    [InlineData("[r:$($none)]", "[r]")]
    [InlineData("[r:$any($none)]", "[r:Missing]")]
    [InlineData("[r:$($missing)]", "[r:Missing]")]
    [InlineData("[r:$any($rs)*1..3]", "[r:R|S*1..3]")]
    [InlineData("[r:$($missing)*0..2]", "[r:Missing*0..2]")]
    public void Relationships_Match_As_With_Static_Types(string dynamic, string expected)
    {
        Seed();
        foreach (var (l, r) in new[] { ("-", "->"), ("<-", "-"), ("-", "-") })
            Assert.Equal(Rows(Q($"MATCH (a:A){l}{expected}{r}(b) RETURN a.i, b.i")), Rows(Q($"MATCH (a:A){l}{dynamic}{r}(b) RETURN a.i, b.i", Params)));
        if (!dynamic.Contains('*'))
        {
            string With(string rel) => $"MATCH (a {{i: 3}}), (b {{i: 9}}), p = shortestPath((a)-{rel[..^1]}*]-(b)) RETURN length(p)";
            Assert.Equal(Rows(Q(With(expected))), Rows(Q(With(dynamic), Params)));
        }
    }

    [Fact]
    public void Names_Can_Come_From_The_Row()
    {
        Seed();
        Assert.Equal(Rows(Q("MATCH (n:A) RETURN 'A' AS l, count(*) UNION ALL MATCH (n:C) RETURN 'C' AS l, count(*)")),
            Rows(Q("UNWIND ['A', 'C'] AS l MATCH (n:$(l)) RETURN l, count(*)")));
        // a property of the node itself, or of another node of the same pattern
        Assert.Equal(Rows(Q("MATCH (n) WHERE n.kind IN labels(n) RETURN n.i")), Rows(Q("MATCH (n:$(n.kind)) RETURN n.i")));
        Assert.Equal(Rows(Q("MATCH (a)-->(b) WHERE a.kind IN labels(b) RETURN a.i, b.i")), Rows(Q("MATCH (a)-->(b:$(a.kind)) RETURN a.i, b.i")));
        Assert.Equal(Rows(Q("MATCH (a:A)-->(b:B) RETURN a.i, b.i")), Rows(Q("WITH ['A', 'B'] AS l MATCH (a:$(l[0]))-->(b:$(l[1])) RETURN a.i, b.i")));
        Assert.Equal(Rows(Q("MATCH (a {i: 0}) UNWIND ['R', 'T'] AS t MATCH (a)-[r]->(b) WHERE type(r) = t RETURN t, b.i")),
            Rows(Q("MATCH (a {i: 0}) UNWIND ['R', 'T'] AS t MATCH (a)-[:$(t)]->(b) RETURN t, b.i")));
        Assert.Equal(Rows(Q("MATCH (a:C) RETURN a.i, [(a)-->(b:B) | b.i]")), Rows(Q("MATCH (a:C) RETURN a.i, [(a)-->(b:$('B')) | b.i]")));
        Assert.Equal(Rows(Q("MATCH (n:C) RETURN n.i, n:A")), Rows(Q("MATCH (n:C) RETURN n.i, n:$($a)", Params)));
        Assert.True(Q("OPTIONAL MATCH (n:Missing) RETURN n:$('A') AS x").Single()["x"].IsNull);
        // the plan is shared between names: the ids of the previous ones must not be reused
        foreach (var l in new[] { "A", "B", "Missing", "A", "C" })
            Assert.Equal(Q($"MATCH (n:{l}) RETURN count(*)").Scalar<long>(), Q("MATCH (n:$($l)) RETURN count(*)", new() { ["l"] = l }).Scalar<long>());
        // a list changed by the caller between two executions
        var names = new Value[] { "A" };
        var p = new Dictionary<string, object?> { ["l"] = Value.FromList(names) };
        Q("MATCH (n:$($l)) RETURN count(*)", p);
        names[0] = "C";
        Assert.Equal(Q("MATCH (n:C) RETURN count(*)").Scalar<long>(), Q("MATCH (n:$($l)) RETURN count(*)", p).Scalar<long>());
    }

    [Fact]
    public void Writes()
    {
        var r = Q("CREATE (a:X:$($ls):$('X') {i: 1})-[r:$($t)]->(b:$([])) RETURN labels(a) AS a, type(r) AS t, labels(b) AS b", new() { ["ls"] = new[] { "Y", "Z", "Y" }, ["t"] = new[] { "T1" } });
        Assert.Equal(3, r.Statistics.LabelsAdded);
        var row = r.Single();
        Assert.Equal(["X", "Y", "Z"], row["a"].AsList().Select(v => v.AsString()).Order());
        Assert.Equal("T1", row.Get<string>("t"));
        Assert.Empty(row["b"].AsList());

        Q("UNWIND ['P', 'Q', 'P'] AS l CREATE (:$(l) {from: l})");
        Assert.Equal(2L, Q("MATCH (n:P {from: 'P'}) RETURN count(*)").Scalar<long>());
        // a label created earlier in the same query
        Assert.Equal(1L, Q("CREATE (:New1) WITH 'New' + 1 AS l MATCH (n:$(l)) RETURN count(*)").Scalar<long>());

        for (int i = 0; i < 2; i++)
            Q("MERGE (n:$($l) {k: 1}) ON CREATE SET n:$('Created') ON MATCH SET n:$('Matched')", new() { ["l"] = "M" });
        Assert.Equal(1L, Q("MATCH (n:M:Created:Matched) RETURN count(*)").Scalar<long>());
        for (int i = 0; i < 2; i++) Q("MATCH (a:M), (b:X) MERGE (a)-[:$($t)]->(b)", new() { ["t"] = "MT" });
        Assert.Equal(1L, Q("MATCH ()-[r:MT]->() RETURN count(*)").Scalar<long>());

        Assert.Equal(2, Q("MATCH (n:P) SET n:$(n.from + '2'):S").Statistics.LabelsAdded / 2);
        Assert.Equal(2L, Q("MATCH (n:P2:S) RETURN count(*)").Scalar<long>());
        Assert.Equal(6, Q("MATCH (n:P) REMOVE n:$(labels(n)):$('NeverSeen')").Statistics.LabelsRemoved);
        Assert.Equal(2L, Q("MATCH (n {from: 'P'}) WHERE size(labels(n)) = 0 RETURN count(*)").Scalar<long>());
        Assert.True(Q("OPTIONAL MATCH (n:Missing) SET n:$(null) RETURN n").Single()["n"].IsNull);
    }

    [Fact]
    public void Indexes_Follow_Dynamic_Writes()
    {
        Q("CREATE CONSTRAINT FOR (n:U) REQUIRE n.k IS UNIQUE");
        Q("CREATE (:$('U') {k: 1}), (:Other {k: 1})");
        Assert.Throws<ConstraintViolationException>(() => Q("CREATE (:$('U') {k: 1})"));
        Assert.Throws<ConstraintViolationException>(() => Q("MATCH (n:Other) SET n:$('U')"));
        Q("MATCH (n:U) REMOVE n:$('U')");
        Q("MATCH (n:Other) SET n:$('U')");
        Assert.Equal(["Other", "U"], Q("MATCH (n:$('U') {k: 1}) RETURN labels(n)").Single()[0].AsList().Select(v => v.AsString()).Order());
    }

    [Fact]
    public void Invalid_Names_And_Unsupported_Forms()
    {
        Seed();
        foreach (var bad in new object?[] { null, "", 1, new object?[] { "A", null }, new object?[] { "A", 2 }, new[] { "" } })
        {
            var p = new Dictionary<string, object?> { ["l"] = bad };
            foreach (var q in new[] { "MATCH (n:$($l)) RETURN n", "MATCH (n:$any($l)) RETURN n", "MATCH (a:A)-[:$($l)]->() RETURN a", "CREATE (:$($l))", "CREATE ()-[:$($l)]->()",
                "MERGE (:$($l))", "MATCH (n:A) SET n:$($l)", "MATCH (n:A) REMOVE n:$($l)", "MATCH (n:A) WHERE n:$($l) RETURN n" })
                Assert.Throws<CypherRuntimeException>(() => Q(q, p));
        }
        long rels = Q("MATCH ()-[r]->() RETURN count(r)").Scalar<long>();
        Assert.Throws<CypherRuntimeException>(() => Q("CREATE ()-[:$(['R', 'S'])]->()"));
        Assert.Throws<CypherRuntimeException>(() => Q("CREATE ()-[:$([])]->()"));
        Assert.Equal(600L, Q("MATCH (n) RETURN count(n)").Scalar<long>());
        Assert.Equal(rels, Q("MATCH ()-[r]->() RETURN count(r)").Scalar<long>());
        foreach (var q in new[] { "CREATE (:$any(['A']))", "CREATE (:A|B)", "CREATE (:!A)", "MERGE (:$any('A'))", "CREATE ()-[:$any('R')]->()", "CREATE ()-[:R|$('S')]->()",
            "CREATE (n:$(n.x))", "MATCH (n:$(nope)) RETURN n", "MATCH (a)-[:$(a.kind)]->() RETURN a" })
            Assert.Throws<CypherSemanticException>(() => Q(q));
        foreach (var q in new[] { "MATCH (n) SET n:$any('A')", "MATCH (n) SET n:A|B", "MATCH (n) REMOVE n:!A", "MATCH (n:$l) RETURN n", "MATCH (n:$()) RETURN n" })
            Assert.Throws<CypherSyntaxException>(() => Q(q));
    }

    /// <summary>Writing a label while the nodes that have it are being read must not add rows (it did, with static labels too).</summary>
    [Theory]
    [InlineData("MATCH (a:Seen)-[:NEXT]->(b) SET b:Seen", 1, 2)]
    [InlineData("MATCH (a:$('Seen'))-[:NEXT]->(b) SET b:Seen", 1, 2)]
    [InlineData("MATCH (a:Seen)-[:NEXT]->(b) SET b:$('Seen')", 1, 2)]
    [InlineData("MATCH (a)-[:NEXT]->(b) WHERE a:Seen SET b:Seen", 1, 2)]
    [InlineData("MATCH (a)-[:NEXT]->(b) WHERE 'Seen' IN labels(a) SET b:Seen", 1, 2)]
    [InlineData("MATCH (a:!Seen)-[:NEXT]->(b) SET b:Seen", 8, 9)]
    [InlineData("MATCH (a:All)-[:NEXT]->(b) REMOVE b:All SET a.done = 1", 9, 1)]
    [InlineData("UNWIND [1, 2] AS i MATCH (a:Seen) REMOVE a:Seen", 2, 0)]
    public void Label_Writes_Do_Not_Change_The_Rows_Being_Read(string query, long rows, long labelled)
    {
        Q("UNWIND range(0, 999) AS i CREATE (:All {i: i})");
        Q("MATCH (a:All), (b:All) WHERE a.i % 100 = 0 AND b.i = a.i + 100 CREATE (a)-[:NEXT]->(b)");
        Q("MATCH (a:All) WHERE a.i % 100 <> 0 REMOVE a:All");
        Q("MATCH (a:All {i: 0}) SET a:Seen");
        Assert.Equal(rows, Q(query + " RETURN count(*)").Scalar<long>());
        Assert.Equal(labelled, Q($"MATCH (n:{(query.Contains("All") ? "All" : "Seen")}) RETURN count(*)").Scalar<long>());
    }

    [Fact]
    public void Barriers_Are_Only_Added_When_Needed()
    {
        string Plan(string q) => Q("EXPLAIN " + q).Single()[0].AsString();
        Assert.DoesNotContain("Eager", Plan("MATCH (n:A) SET n:B"));
        Assert.DoesNotContain("Eager", Plan("MATCH (n:A) REMOVE n:A SET n:B"));
        Assert.DoesNotContain("Eager", Plan("MATCH (n:$('A')) SET n:$(n.kind)"));
        Assert.DoesNotContain("Eager", Plan("MATCH (a:A)-->(b:B) SET b:C"));
        Assert.Contains("Eager", Plan("MATCH (a:A)-->(b:B) SET b:$(a.kind)"));
    }

    [Fact]
    public void Index_Is_Chosen_At_Execution()
    {
        Q("CREATE CONSTRAINT FOR (n:Idx) REQUIRE n.id IS UNIQUE");
        Q("UNWIND range(0, 49999) AS i CREATE (:Idx:Both {id: i}) CREATE (:Plain:Both {id: i})");
        Assert.Contains("index on id", Q("EXPLAIN MATCH (n:$($l) {id: $id}) RETURN n").Single()[0].AsString());
        Assert.DoesNotContain("index on", Q("EXPLAIN MATCH (n:$($l) {other: $id}) RETURN n").Single()[0].AsString());
        long Time(object label, string kind = "")
        {
            long best = long.MaxValue;
            for (int i = 0; i < 20; i++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Q($"MATCH (n:${kind}($l) {{id: $id}}) RETURN n.id", new() { ["l"] = label, ["id"] = 100 + i });
                best = Math.Min(best, sw.ElapsedTicks);
            }
            return best;
        }
        Assert.True(Time("Idx") * 5 < Time("Plain"), "the seek must be much faster than the scan");
        Assert.True(Time(new[] { "Both", "Idx" }) * 5 < Time("Plain"), "any of the labels can have the index");
        Assert.Equal(2L, Q("MATCH (n:$any(['Idx', 'Plain']) {id: 7}) RETURN count(*)").Scalar<long>());
        // the parallel scan, for a label without index, gives the same rows
        Assert.Equal(49_900L, Q("MATCH (n:$('Plain')) WHERE n.id >= 100 RETURN count(*)").Scalar<long>());
        Assert.Equal(49_900L, Q("MATCH (n:$('Idx')) WHERE n.id >= 100 RETURN count(*)").Scalar<long>());
        Assert.Equal(99_800L, Q("MATCH (n:$any(['Plain', 'Idx'])) WHERE n.id >= 100 RETURN count(*)").Scalar<long>());
        Assert.Equal(100_000, Q("MATCH (n:$([])) RETURN n.id").Count);
    }

    [Fact]
    public void Concurrent_Transactions_Replay_Dynamic_Labels()
    {
        using var tx = _db.BeginConcurrentTransaction();
        tx.Execute("CREATE (:$($l) {i: 1})", new Dictionary<string, object?> { ["l"] = "Replayed" });
        Q("CREATE (:Other)");
        tx.Commit();
        Assert.Equal(1L, Q("MATCH (n:$('Replayed')) RETURN count(*)").Scalar<long>());
    }
}
