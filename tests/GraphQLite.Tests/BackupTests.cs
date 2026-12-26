using GraphQLite.Storage;

namespace GraphQLite.Tests;

public class BackupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gdbtest_" + Guid.NewGuid().ToString("N"));

    public BackupTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string At(string name) => Path.Combine(_dir, name);

    /// <summary>Everything a user can see, also through the index and the adjacency lists.</summary>
    private static string[] Dump(GraphDatabase db)
    {
        using var tx = db.BeginReadTransaction();
        return Dump(tx);
    }

    private static string[] Dump(Transaction tx) =>
    [
        .. tx.Execute("MATCH (n) RETURN id(n) AS id, labels(n) AS l, properties(n) AS p ORDER BY id").Select(r => r.ToString()),
        .. tx.Execute("MATCH (a)-[r]->(b) RETURN id(r) AS id, id(a) AS a, type(r) AS t, properties(r) AS p, id(b) AS b ORDER BY id").Select(r => r.ToString()),
        .. tx.Execute("UNWIND range(0, 400) AS k MATCH (n:N {k: k}) RETURN k, id(n) AS id ORDER BY k").Select(r => r.ToString()),
        .. tx.Execute("CALL db.indexes()").Select(r => r.ToString()),
        $"{tx.Execute("MATCH (n) RETURN count(n) AS c").Scalar<long>()} {tx.Execute("MATCH (:N) RETURN count(*) AS c").Scalar<long>()}",
    ];

    private static void Change(GraphDatabase db, Random rnd, int round)
    {
        int a = rnd.Next(400), b = rnd.Next(400);
        switch (rnd.Next(6))
        {
            case 0: db.Execute("MERGE (n:N {k: $a}) SET n.v = $s", P(a, b)); break;
            case 1: db.Execute("MATCH (n:N {k: $a}) DETACH DELETE n", P(a, b)); break;
            case 2: db.Execute("MATCH (a:N {k: $a}), (b:N {k: $b}) CREATE (a)-[:R {w: $a}]->(b)", P(a, b)); break;
            case 3: db.Execute("MATCH (n:N) WHERE n.k % 7 = $a % 7 SET n.v = $s, n.x" + round + " = $b", P(a, b)); break;
            case 4: db.Execute("MATCH (n:N) WHERE n.k % 5 = $a % 5 SET n:L" + round + " REMOVE n.v", P(a, b)); break;
            default: // enough new pages to go straight to the data file
                db.Execute("UNWIND range(1, 60) AS i CREATE (:Big {i: i, s: $s})", P(a, b));
                break;
        }
        static Dictionary<string, object?> P(int a, int b) => new() { ["a"] = a, ["b"] = b, ["s"] = new string((char)('a' + a % 26), 20 + b * 3) };
    }

    private static GraphDatabase OpenSource(string path, long checkpoint = 256L << 20)
    {
        var db = GraphDatabase.Open(path, new DatabaseOptions { CheckpointThresholdBytes = checkpoint });
        db.Store.Pager.DirectPages = 8;
        db.Store.Pager.EarlyPages = 5;
        return db;
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public void The_Copy_Is_The_State_At_The_Start_Whatever_Is_Written_Meanwhile(int seed, bool onDisk)
    {
        var rnd = new Random(seed);
        using var db = OpenSource(onDisk ? At("db") : ":memory:", checkpoint: 64 << 20); // high: a write that must checkpoint would wait for the backup, on its own thread
        db.Execute("CREATE CONSTRAINT FOR (n:N) REQUIRE n.k IS UNIQUE");
        for (int round = 0; round < 6; round++)
        {
            for (int i = 0; i < 20; i++) Change(db, rnd, round);
            if (round % 2 == 0) db.Checkpoint(); // part of the pages in the files, part in memory
            for (int i = 0; i < 5; i++) Change(db, rnd, round);
            var before = Dump(db);
            var copy = At("copy" + round);
            int blocks = 0, changes = 0;
            db.Backup(copy, default, () =>
            {
                blocks++;
                Assert.False(Directory.Exists(copy));
                if (blocks > 3 && (changes >= 25 || rnd.Next(4) > 0)) return;
                changes++;
                Change(db, rnd, 100 + round);
            }, blockPages: 2);
            Assert.True(blocks > 10 && changes > 3);
            Assert.NotEqual(before, Dump(db));
            using var opened = GraphDatabase.Open(copy);
            Assert.Equal(before, Dump(opened));
            // it goes on like any other database
            for (int i = 0; i < 20; i++) Change(opened, rnd, 200 + round);
            var after = Dump(opened);
            opened.Dispose();
            using var again = GraphDatabase.Open(copy);
            Assert.Equal(after, Dump(again));
        }
        Assert.DoesNotContain(Directory.GetDirectories(_dir), d => d.EndsWith(Backup.Partial));
    }

    [Fact]
    public void Consistent_With_Writers_And_Checkpoints_On_Other_Threads()
    {
        using var db = OpenSource(At("db"), checkpoint: 256 << 10);
        db.Execute("UNWIND range(0, 199) AS k CREATE (:A {k: k, v: 100})");
        using var stop = new ManualResetEventSlim();
        Exception? error = null;
        long commits = 0;
        var writers = Enumerable.Range(0, 3).Select(t => new Thread(() =>
        {
            try
            {
                var rnd = new Random(t);
                while (!stop.IsSet)
                {
                    // the sum of v stays the same, and every node created here has its relationship
                    db.Execute("MATCH (a:A {k: $a}), (b:A {k: $b}) SET a.v = a.v - 1, b.v = b.v + 1 CREATE (a)-[:MOVED]->(:M {s: $s})",
                        new Dictionary<string, object?> { ["a"] = rnd.Next(100), ["b"] = 100 + rnd.Next(100), ["s"] = new string('x', rnd.Next(3000)) });
                    Interlocked.Increment(ref commits);
                }
            }
            catch (Exception e)
            {
                error = e;
            }
        })).ToArray();
        foreach (var w in writers) w.Start();
        try
        {
            for (int i = 0; i < 15; i++)
            {
                // every copy has something new, and the writers never stop for good
                long seen = Interlocked.Read(ref commits);
                Assert.True(SpinWait.SpinUntil(() => Interlocked.Read(ref commits) > seen + 5 || error != null, 30_000));
                db.Backup(At("copy" + i));
            }
        }
        finally
        {
            stop.Set();
            foreach (var w in writers) w.Join();
        }
        Assert.Null(error);
        long last = 0;
        for (int i = 0; i < 15; i++)
        {
            using var copy = GraphDatabase.Open(At("copy" + i));
            Assert.Equal(20_000L, copy.Execute("MATCH (a:A) RETURN sum(a.v)").Scalar<long>());
            long nodes = copy.Execute("MATCH (m:M) RETURN count(m)").Scalar<long>();
            Assert.Equal(nodes, copy.Execute("MATCH (:A)-[r:MOVED]->(:M) RETURN count(r)").Scalar<long>());
            Assert.Equal(nodes, copy.RelationshipCount);
            Assert.True(nodes > last);
            last = nodes;
        }
    }

    [Fact]
    public void Uncommitted_Changes_Are_Not_Copied()
    {
        using var db = GraphDatabase.Open(At("db"));
        db.Execute("CREATE (:A)");
        using (var tx = db.BeginTransaction())
        {
            tx.Execute("CREATE (:B {newKey: 1})-[:NewType]->(:NewLabel)");
            db.Backup(At("copy"));
            tx.Commit();
        }
        using var copy = GraphDatabase.Open(At("copy"));
        Assert.Equal(1, copy.NodeCount);
        copy.Execute("CREATE (:C {other: 2})");
        Assert.Equal(2L, copy.Execute("MATCH (c:C) RETURN c.other").Scalar<long>());
    }

    [Fact]
    public void An_Empty_Database_Can_Be_Copied()
    {
        using var db = GraphDatabase.OpenInMemory();
        Directory.CreateDirectory(At("copy")); // an empty directory is as good as a missing one
        db.Backup(At("copy") + Path.DirectorySeparatorChar);
        using var copy = GraphDatabase.Open(At("copy"));
        Assert.Equal(0, copy.NodeCount);
    }

    [Fact]
    public void Nothing_Is_Overwritten_And_Nothing_Is_Left_Behind()
    {
        using var db = GraphDatabase.Open(At("db"));
        db.Execute("CREATE (:A)");
        db.Backup(At("copy"));
        Assert.Throws<GraphQLiteException>(() => db.Backup(At("copy")));
        Assert.Throws<GraphQLiteException>(() => db.Backup(At("db")));
        File.WriteAllText(At("file"), "mine");
        Assert.Throws<GraphQLiteException>(() => db.Backup(At("file")));
        Assert.Equal("mine", File.ReadAllText(At("file")));

        using var cts = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => db.Backup(At("cancelled"), cts.Token, cts.Cancel));
        // two at the same time with the same name: the second one fails, the first one is not disturbed
        bool first = true;
        db.Backup(At("same"), default, () =>
        {
            if (!first) return;
            first = false;
            Assert.ThrowsAny<IOException>(() => db.Backup(At("same")));
        });
        using (var same = GraphDatabase.Open(At("same"))) Assert.Equal(1, same.NodeCount);

        // left by a crash, bigger than the new one
        Directory.CreateDirectory(At("crashed" + Backup.Partial));
        foreach (var f in Pager.FileNames) File.WriteAllBytes(Path.Combine(At("crashed" + Backup.Partial), f), Enumerable.Repeat((byte)7, 3_000_000).ToArray());
        db.Backup(At("crashed"));
        using (var crashed = GraphDatabase.Open(At("crashed"))) Assert.Equal(1, crashed.NodeCount);

        Assert.Equal(["copy", "crashed", "db", "file", "same"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void The_Procedure_Writes_Only_In_The_Chosen_Directory()
    {
        using (var closed = GraphDatabase.OpenInMemory())
            Assert.Contains("disabled", Assert.Throws<CypherRuntimeException>(() => closed.Execute("CALL db.backup('x')")).Message);

        using var db = GraphDatabase.OpenInMemory(new DatabaseOptions { BackupDirectory = At("backups") });
        db.Execute("CREATE (:A), (:A)");
        var r = db.Execute("CALL db.backup($name) YIELD path, bytes RETURN path, bytes", new Dictionary<string, object?> { ["name"] = "monday" })[0];
        Assert.Equal(Path.Combine(At("backups"), "monday"), r.Get<string>("path"));
        Assert.True(r.Get<long>("bytes") > 0);
        using (var copy = GraphDatabase.Open(r.Get<string>("path")!)) Assert.Equal(2, copy.NodeCount);
        foreach (var name in new object?[] { "", ".", "..", "../x", @"..\x", "a/b", "C:x", "/x", "a\0b", null, 1 })
            Assert.Throws<CypherRuntimeException>(() => db.Execute("CALL db.backup($name)", new Dictionary<string, object?> { ["name"] = name }));
        using var tx = db.BeginTransaction();
        Assert.Contains("read-only", Assert.Throws<CypherRuntimeException>(() => tx.Execute("CALL db.backup('y')")).Message);
        Assert.Equal(["backups"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName));
        Assert.Single(Directory.GetFileSystemEntries(At("backups")));
    }
}
