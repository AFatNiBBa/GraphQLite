using Xunit;

namespace GraphQLite.Tests;

public class LabelSetTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Shared_Labels_Are_Those_Of_Each_Node(int parallelism)
    {
        // more combinations than the table holds, with up to 12 labels: when more than 4 they are not in the node record
        var rnd = new Random(4);
        using var db = GraphDatabase.OpenInMemory(new DatabaseOptions { MaxDegreeOfParallelism = parallelism });
        var expected = new Dictionary<long, string[]>();
        var rows = new List<object?>();
        for (long i = 0; i < 40000; i++)
        {
            var labels = i % 2 == 0 ? ["A", "B"] : Enumerable.Range(0, 12).Where(_ => rnd.Next(3) == 0).Select(k => "L" + k).ToArray();
            expected[i] = labels;
            rows.Add(new Dictionary<string, object?> { ["i"] = i, ["l"] = labels });
        }
        db.Execute("UNWIND $rows AS r CREATE (n:$(r.l) {i: r.i})", new Dictionary<string, object?> { ["rows"] = rows });
        var result = db.Execute("MATCH (n) RETURN n, labels(n) AS l");
        Assert.Equal(40000, result.Count);
        foreach (var row in result)
        {
            var n = row.Get<Node>("n");
            var want = expected[n["i"].AsInt64()].Order();
            Assert.Equal(want, n.Labels.Order());
            Assert.Equal(want, row["l"].AsList().Select(x => x.AsString()).Order());
        }
        Assert.Equal(20000L, db.Execute("MATCH (n) WITH labels(n) AS l, count(*) AS c WHERE 'A' IN l RETURN c").Scalar<long>());
    }

    [Fact]
    public void Changes_Do_Not_Reach_Other_Nodes()
    {
        using var db = GraphDatabase.OpenInMemory();
        db.Execute("CREATE (:A:B {i: 1}), (:A:B {i: 2}), ({i: 3})");
        string Labels(int i) => db.Execute($"MATCH (n {{i: {i}}}) RETURN labels(n) AS l")[0]["l"].ToString();
        Assert.Equal("['A', 'B']|['A', 'B', 'C']", string.Join('|', db.Execute(
            "MATCH (n {i: 1}) WITH n, labels(n) AS before SET n:C RETURN before, labels(n) AS after")[0].Values));
        Assert.Equal("['A', 'B']", Labels(2));
        Assert.Equal("[]", Labels(3));
        // functions that work on a list must not change the shared one
        Assert.Equal("['B', 'A']", db.Execute("MATCH (n {i: 2}) RETURN reverse(labels(n)) AS l")[0]["l"].ToString());
        db.Execute("MATCH (n {i: 2}) RETURN labels(n) + 'X' AS a, [x IN labels(n) | x + '!'] AS b, tail(labels(n)) AS c");
        Assert.Equal("['A', 'B']", Labels(2));
        // a rolled back label, whose number stays
        using (var tx = db.BeginTransaction())
        {
            tx.Execute("MATCH (n {i: 2}) SET n:D RETURN labels(n)");
            tx.Rollback();
        }
        Assert.Equal("['A', 'B']", Labels(2));

        var labels = db.Execute("MATCH (n {i: 2}) RETURN n, labels(n) AS l")[0];
        Assert.False(labels.Get<Node>("n").Labels is string[]);
        Assert.False(labels["l"].AsList() is Value[]);
        Assert.Throws<NotSupportedException>(() => ((IList<Value>)labels["l"].AsList())[0] = Value.Null);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)labels.Get<Node>("n").Labels)[0] = "Z");
    }
}
