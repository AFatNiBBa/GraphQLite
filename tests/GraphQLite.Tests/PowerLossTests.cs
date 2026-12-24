using GraphQLite.Storage;
using Xunit;

namespace GraphQLite.Tests;

/// <summary>
/// Simulates a power loss at every step of commits and checkpoints: of what was written after the last flush of a file
/// each sector may have reached the disk or not, in any order. The database must reopen in the state of a commit.
/// </summary>
public sealed class PowerLossTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("graphqlite-power").FullName;
    private int _copies;

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed record Crash(byte[][] Files, int Acknowledged, int Started);

    /// <summary>Follows what of each file is certainly on disk, and collects the files left by power losses.</summary>
    private sealed class Disk(GraphDatabase db, Random rnd, int samples)
    {
        private readonly byte[][] _durable = Images(db);
        public readonly List<Crash> Crashes = [];
        /// <summary>Statements completed, and started.</summary>
        public int Acknowledged, Started;

        private static byte[][] Images(GraphDatabase db) => Enumerable.Range(0, 4).Select(db.Store.Pager.FileImage).ToArray();

        public void Step(string? durable)
        {
            var now = Images(db);
            int file = Array.IndexOf(Pager.FileNames, durable);
            // the power can also fail while flushing: the crash comes before the file is known to be durable
            for (int i = 0; i < samples; i++)
                Crashes.Add(new(Enumerable.Range(0, 4).Select(f => Mix(_durable[f], now[f], i)).ToArray(), Acknowledged, Started));
            if (file >= 0) _durable[file] = now[file];
        }

        private byte[] Mix(byte[] durable, byte[] now, int kind)
        {
            if (kind == 0) return durable; // nothing since the last flush
            if (kind == 1) return now;
            const int sector = 512;
            var res = new byte[rnd.Next(2) == 0 ? now.Length : durable.Length];
            int keep = rnd.Next(1, 100);
            for (int p = 0; p < res.Length; p += sector)
            {
                var src = rnd.Next(100) < keep ? durable : now;
                if (p < src.Length) src.AsSpan(p, Math.Min(sector, Math.Min(src.Length, res.Length) - p)).CopyTo(res.AsSpan(p));
            }
            return res;
        }
    }

    private static readonly DatabaseOptions Normal = new() { Sync = SyncMode.Normal }, Full = new() { Sync = SyncMode.Full };

    private static GraphDatabase Open(string path, DatabaseOptions options)
    {
        var db = GraphDatabase.Open(path, options);
        db.Store.Pager.DirectPages = 8;
        return db;
    }

    private string Write(byte[][] files)
    {
        var path = System.IO.Path.Combine(_dir, "c" + Interlocked.Increment(ref _copies));
        Directory.CreateDirectory(path);
        for (int f = 0; f < 4; f++) File.WriteAllBytes(System.IO.Path.Combine(path, Pager.FileNames[f]), files[f]);
        return path;
    }

    /// <summary>Everything in the graph, read by scans and also through the index.</summary>
    private static string Dump(GraphDatabase db)
    {
        var nodes = db.Execute("MATCH (n:A) RETURN n.k AS k, n.s AS s, n.v AS v ORDER BY k").Select(r => r.ToString()).ToList();
        var keys = db.Execute("UNWIND range(0, 3000) AS k MATCH (n:A {k: k}) RETURN count(*)").Scalar<long>();
        Assert.Equal(nodes.Count, keys);
        var rels = db.Execute("MATCH (a:A)-[r:R]->(b) RETURN a.k, b.k, r.w ORDER BY a.k, b.k").Select(r => r.ToString());
        return string.Join("\n", nodes) + "|" + string.Join("\n", rels);
    }

    // big ones write new pages directly, small ones use the WAL, and some free pages or touch those just written
    private static readonly string[] Statements =
    [
        "UNWIND range(0, 199) AS i CREATE (:A {k: i, s: $pad + i})",
        "CREATE (:A {k: 1000, s: $pad})",
        "UNWIND range(200, 399) AS i CREATE (:A {k: i, s: $pad + i, v: 1})",
        "MATCH (a:A) WHERE a.k % 3 = 0 SET a.v = 2, a.s = a.s + '!'",
        "MATCH (a:A), (b:A) WHERE a.k < 60 AND b.k = a.k + 200 CREATE (a)-[:R {w: $pad}]->(b)",
        "MATCH (a:A) WHERE a.k % 4 = 1 DETACH DELETE a",
        "UNWIND range(400, 599) AS i CREATE (:A {k: i, s: $pad + i})",
        "UNWIND range(600, 604) AS i CREATE (:A {k: i, s: $pad})",
    ];

    private static readonly Dictionary<string, object?> Params = new() { ["pad"] = new string('x', 700) };

    private static string[] States()
    {
        using var db = GraphDatabase.OpenInMemory();
        db.Execute("CREATE CONSTRAINT FOR (a:A) REQUIRE a.k IS UNIQUE");
        var states = new List<string> { Dump(db) };
        foreach (var q in Statements)
        {
            db.Execute(q, Params);
            states.Add(Dump(db));
        }
        return states.ToArray();
    }

    private static List<Crash> Run(GraphDatabase db, int first, Random rnd, int samples, Func<int, bool> checkpoint)
    {
        var disk = new Disk(db, rnd, samples) { Acknowledged = first, Started = first };
        db.Store.Pager.AfterFileStep = disk.Step;
        for (int i = first; i < Statements.Length; i++)
        {
            disk.Started = i + 1;
            db.Execute(Statements[i], Params);
            disk.Acknowledged = i + 1;
            if (checkpoint(i)) db.Checkpoint();
        }
        db.Store.Pager.AfterFileStep = null;
        return disk.Crashes;
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void Reopens_In_The_State_Of_A_Commit(bool full, int seed)
    {
        var rnd = new Random(seed);
        var options = full ? Full : Normal;
        var states = States();
        List<Crash> crashes;
        using (var db = Open(System.IO.Path.Combine(_dir, "db"), options))
        {
            db.Execute("CREATE CONSTRAINT FOR (a:A) REQUIRE a.k IS UNIQUE");
            db.Checkpoint();
            crashes = Run(db, 0, rnd, 3, i => i is 2 or 5);
            Assert.Equal(states[^1], Dump(db));
        }
        Assert.True(crashes.Count > 60);
        var found = CheckAll(crashes, options, states, full);
        Assert.Equal(Enumerable.Range(0, states.Length), found.Distinct().Order());

        // go on from there, on top of whatever the first power loss left in the files, and lose power again
        var second = new List<Crash>();
        for (int i = rnd.Next(8); i < crashes.Count; i += 8)
        {
            if (found[i] == Statements.Length) continue;
            using var db = Open(Write(crashes[i].Files), options);
            second.AddRange(Run(db, found[i], rnd, 3, _ => rnd.Next(4) == 0).Where(_ => rnd.Next(8) == 0));
            Assert.Equal(states[^1], Dump(db));
        }
        Assert.True(second.Count > 5);
        CheckAll(second, options, states, full);
    }

    private int[] CheckAll(List<Crash> crashes, DatabaseOptions options, string[] states, bool full)
    {
        var found = new int[crashes.Count];
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        int next = -1;
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            try
            {
                for (int i; errors.IsEmpty && (i = Interlocked.Increment(ref next)) < found.Length;) found[i] = Check(crashes[i], options, states, full);
            }
            catch (Exception e)
            {
                errors.Enqueue(e);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        if (errors.TryDequeue(out var error)) throw new InvalidOperationException(error.Message, error);
        return found;
    }

    /// <summary>Reopens the files: returns the number of statements found.</summary>
    private int Check(Crash crash, DatabaseOptions options, string[] states, bool full)
    {
        var path = Write(crash.Files);
        int at;
        using (var db = Open(path, options))
        {
            at = Array.IndexOf(states, Dump(db));
            Assert.InRange(at, full ? crash.Acknowledged : 0, crash.Started);
            // the recovered database can be written
            db.Execute("UNWIND range(2000, 2100) AS i CREATE (:A {k: i, s: $pad})", Params);
            db.SimulateCrash();
        }
        using (var db = Open(path, options))
        {
            db.Execute("MATCH (a:A) WHERE a.k >= 2000 DETACH DELETE a");
            Assert.Equal(states[at], Dump(db));
        }
        Directory.Delete(path, true);
        return at;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Failed_Direct_Write_Leaves_No_Trace(bool full)
    {
        var path = System.IO.Path.Combine(_dir, "db");
        var options = full ? Full : Normal;
        const string big = "UNWIND range(0, 199) AS i CREATE (:A {k: i, s: $pad + i})";
        string expected;
        using (var db = Open(path, options))
        {
            db.Execute("CREATE CONSTRAINT FOR (a:A) REQUIRE a.k IS UNIQUE");
            db.Store.Pager.AfterFileStep = _ => throw new IOException("disk");
            for (int i = 0; i < 3; i++) Assert.Throws<IOException>(() => db.Execute(big, Params));
            db.Store.Pager.AfterFileStep = null;
            Assert.Equal(0L, db.NodeCount);
            // the same pages, now through the WAL and over the garbage
            db.Store.Pager.DirectPages = int.MaxValue;
            db.Execute("UNWIND range(0, 99) AS i CREATE (:A {k: i, v: i})");
            db.Execute("MATCH (a:A) WHERE a.k < 50 SET a.s = 'small'");
            expected = Dump(db);
            db.SimulateCrash();
        }
        // the garbage was never flushed: the frames must not depend on it
        var data = System.IO.Path.Combine(path, "data");
        var bytes = File.ReadAllBytes(data);
        long high = BitConverter.ToInt64(bytes, 48);
        Assert.True(bytes.AsSpan((int)high * Pages.Size).IndexOf("xxxxxxxx"u8) >= 0, "there must be garbage");
        new Random(1).NextBytes(bytes.AsSpan((int)high * Pages.Size));
        File.WriteAllBytes(data, bytes);
        using (var db = Open(path, options)) Assert.Equal(expected, Dump(db));
    }

    [Fact]
    public void New_Pages_Skip_The_Wal()
    {
        var path = System.IO.Path.Combine(_dir, "db");
        using var db = Open(path, Normal);
        db.Execute("CREATE CONSTRAINT FOR (a:A) REQUIRE a.k IS UNIQUE");
        using var before = db.BeginReadTransaction();
        db.Execute("UNWIND range(0, 2999) AS i CREATE (:A {k: i, s: $pad + i})", Params);
        Assert.InRange(db.Store.Pager.WalSize, 1, 700 * 3000 / 4);
        Assert.InRange(db.Store.Pager.OverlayBytes, 1, 700 * 3000 / 4);
        Assert.Equal(0L, before.Execute("MATCH (n) RETURN count(n)").Scalar<long>());
        Assert.Equal(3000L, db.Execute("MATCH (n:A) WHERE n.s = $pad + n.k RETURN count(n)", Params).Scalar<long>());
    }
}
