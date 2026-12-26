"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const { Worker } = require("node:worker_threads");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { Database, Node, Relationship, Path, Point } = require("..");

function open(t) {
    const db = new Database(":memory:");
    t.after(() => db.close());
    return db;
}

test("values survive a round trip", async t => {
    const db = open(t);
    const values = {
        nothing: null, yes: true, no: false, zero: 0, int: -7, big: 2 ** 40, huge: 2n ** 62n, min: -(2n ** 63n), half: 0.5, wide: 1e300,
        inf: Infinity, empty: "", ascii: "ciao", latin: "perché", cjk: "漢字 🚀", long: "x".repeat(100_000),
        list: [1, "a", [null, [true]]], map: { a: { b: [1, { c: "d" }] }, "": 1, "with space": 2, "0": 3 },
        date: new Date("2024-02-29T12:34:56.789Z"), old: new Date("1899-12-31T23:59:59.001Z"),
    };
    for (const run of [db.run.bind(db), db.runSync.bind(db)]) {
        const [row] = await run("RETURN $v AS v", { v: values });
        assert.deepEqual(row.v, values);
        for (const [k, v] of Object.entries(values)) assert.deepEqual((await run("RETURN $v AS v", { v }))[0].v, v, k);
    }
    assert.ok(Number.isNaN(db.runSync("RETURN $v AS v", { v: NaN })[0].v));
    assert.ok(Object.is(db.runSync("RETURN $v AS v", { v: -0 })[0].v, -0));
    assert.equal(db.runSync("RETURN $v IS NULL AS v", { v: undefined })[0].v, true);
});

test("random values survive a round trip", t => {
    const db = open(t);
    let seed = 12345;
    const rnd = n => (seed = (seed * 1103515245 + 12345) & 0x7fffffff) % n;
    const make = depth => {
        switch (rnd(depth > 3 ? 6 : 8)) {
            case 0: return null;
            case 1: return rnd(2) === 0;
            case 2: return rnd(1000) - 500;
            case 3: return rnd(1e9) * 1e5;
            case 4: return rnd(1000) / 7;
            case 5: return String.fromCharCode(...Array.from({ length: rnd(400) }, () => rnd(3) ? 97 + rnd(26) : 1 + rnd(0xd000)));
            case 6: return Array.from({ length: rnd(5) }, () => make(depth + 1));
            default: return Object.fromEntries(Array.from({ length: rnd(5) }, () => ["k" + rnd(50), make(depth + 1)]));
        }
    };
    for (let i = 0; i < 300; i++) {
        const v = Array.from({ length: rnd(150) }, () => make(0));
        const res = db.runSync("UNWIND $v AS x RETURN x", { other: { k1: 1 }, v, last: [{ k1: 2 }] });
        assert.deepEqual(res.map(r => r.x), v);
        assert.deepEqual(db.runSync("RETURN $v AS x, $last AS l", { v, last: [{ k1: 2 }] })[0], { x: v, l: [{ k1: 2 }] });
    }
});

test("nodes, relationships, paths and other types", t => {
    const db = open(t);
    const [r] = db.runSync(`CREATE p = (a:A:B {x: 1})-[k:K {w: 'è'}]->(b:C)
        RETURN a, k, b, p, date('2024-01-02') AS d, duration('P1DT2H') AS u, point({x: 1, y: 2.5}) AS pt, datetime('2024-01-01T00:00:00Z') AS dt`);
    assert.ok(r.a instanceof Node && r.k instanceof Relationship && r.p instanceof Path && r.pt instanceof Point);
    assert.deepEqual({ ...r.a, labels: [...r.a.labels] }, { id: r.a.id, labels: ["A", "B"], properties: { x: 1 } });
    assert.deepEqual({ ...r.k }, { id: r.k.id, type: "K", start: r.a.id, end: r.b.id, properties: { w: "è" } });
    assert.deepEqual(r.p.nodes, [r.a, r.b]);
    assert.deepEqual(r.p.relationships, [r.k]);
    assert.equal(r.d, "2024-01-02");
    assert.equal(r.u, "P1DT2H");
    assert.deepEqual({ ...r.pt }, { srid: 7203, x: 1, y: 2.5 });
    assert.deepEqual(r.dt, new Date("2024-01-01T00:00:00Z"));
});

test("columns and statistics", t => {
    const db = open(t);
    const created = db.runSync("CREATE (:A {x: 1})-[:K]->(:B)");
    assert.equal(created.length, 0);
    assert.equal(created.statistics.nodesCreated, 2);
    assert.equal(created.statistics.relationshipsCreated, 1);
    assert.deepEqual([...db.runSync("MATCH (n:Missing) RETURN n AS a, 1 AS b").columns], ["a", "b"]);
});

test("many rows, with the same names and with different ones", async t => {
    const db = open(t);
    const rows = Array.from({ length: 20_000 }, (_, i) => i % 3 ? { id: i, name: "nome " + i, x: i / 4 } : { id: i, ["k" + i % 6000]: "漢" + i });
    await db.run("UNWIND $rows AS r CREATE (n:L) SET n = r", { rows });
    const read = await db.run("MATCH (n:L) RETURN n ORDER BY n.id");
    assert.deepEqual(read.map(r => r.n.properties), rows);
    assert.deepEqual((await db.run("MATCH (n:L) RETURN properties(n) AS p ORDER BY n.id")).map(r => r.p), rows);
    let i = 0;
    for await (const r of db.stream("MATCH (n:L) RETURN n ORDER BY n.id", null, { batchSize: 777 })) assert.deepEqual(r.n.properties, rows[i++]);
    assert.equal(i, rows.length);
});

test("dangerous names", t => {
    const db = open(t);
    const row = JSON.parse('{"__proto__": 1, "constructor": 2, "a\\"]:x": 3}');
    for (let i = 0; i < 3; i++) {
        const res = db.runSync("UNWIND range(1, 200) AS i RETURN $row AS r", { row });
        for (const { r } of res) {
            assert.deepEqual(Object.entries(r), Object.entries(row));
            assert.equal(Object.getPrototypeOf(r), Object.prototype);
        }
    }
});

test("errors", async t => {
    const db = open(t);
    assert.throws(() => db.runSync("MATCH ("), { code: "CypherSyntaxException" });
    await assert.rejects(db.run("RETURN $missing"), e => e instanceof Error && e.code.startsWith("Cypher"));
    await assert.rejects(db.run("UNWIND [1, 0] AS x RETURN 1 / x"), { code: "CypherRuntimeException" });
    db.runSync("CREATE CONSTRAINT FOR (n:U) REQUIRE n.id IS UNIQUE");
    db.runSync("CREATE (:U {id: 1})");
    assert.throws(() => db.runSync("CREATE (:U {id: 1})"), { code: "ConstraintViolationException" });
    const loop = {};
    loop.self = loop;
    for (const v of [loop, () => 1, new Map(), 2n ** 64n, new Date(NaN), Symbol()]) assert.throws(() => db.runSync("RETURN $v", { v }));
    assert.throws(() => db.runSync(5), /must be a string/);
    assert.throws(() => new Database(":memory:", { sync: "maybe" }), /Unknown sync mode/);
    assert.equal(db.runSync("RETURN 1 AS x")[0].x, 1);
});

test("transactions", async t => {
    const db = open(t);
    const count = () => db.runSync("MATCH (n) RETURN count(n) AS c")[0].c;
    const tx = await db.begin();
    // not awaited: they run in order
    const all = [tx.run("CREATE (:A)"), tx.run("CREATE (:B)"), tx.run("MATCH (n) RETURN count(n) AS c")];
    assert.equal((await all[2])[0].c, 2);
    assert.equal(count(), 0);
    // it would wait forever: this thread is the one that must end the transaction
    assert.throws(() => db.runSync("CREATE (:C)"), /end it first/);
    assert.throws(() => db.beginSync(), /end it first/);
    const waiting = db.run("CREATE (:C)");
    await tx.commit();
    await waiting;
    assert.equal(count(), 3);
    assert.throws(() => tx.runSync("RETURN 1"));

    await assert.rejects(db.transaction(async tx => {
        await tx.run("CREATE (:D)");
        throw new Error("no");
    }), /no/);
    assert.throws(() => db.transactionSync(tx => { tx.runSync("CREATE (:D)"); throw new Error("no"); }), /no/);
    assert.equal(count(), 3);
    assert.equal(db.transactionSync(tx => tx.runSync("CREATE (n:D) RETURN n")).length, 1);
    assert.equal(count(), 4);

    const busy = db.beginSync();
    const p = busy.run("RETURN 1");
    try { busy.runSync("RETURN 1"); } catch (e) { assert.match(e.message, /still running/); }
    await p;
    busy.rollbackSync();
});

test("many operations at the same time", async t => {
    const db = open(t);
    const writes = Array.from({ length: 200 }, (_, i) => db.transaction(tx => tx.run("CREATE (:N {i: $i})", { i })));
    const reads = Array.from({ length: 200 }, () => db.run("MATCH (n:N) RETURN count(n) AS c"));
    await Promise.all([...writes, ...reads]);
    assert.equal(db.runSync("MATCH (n:N) RETURN sum(n.i) AS s")[0].s, 19900);
});

test("a stream can be left early", async t => {
    const db = open(t);
    let n = 0;
    for await (const { i } of db.stream("UNWIND range(1, 100000000) AS i RETURN i")) if ((n = i) === 2500) break;
    assert.equal(n, 2500);
    for await (const _ of db.stream("UNWIND range(1, 5000) AS i CREATE (n:S) RETURN i")) break; // a write is completed anyway
    assert.equal(db.runSync("MATCH (n:S) RETURN count(n) AS c")[0].c, 5000);
    await assert.rejects(async () => { for await (const _ of db.stream("UNWIND [1, 0] AS x RETURN 1 / x")); }, { code: "CypherRuntimeException" });
});

test("a database on disk is closed with the process", () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "graphqlite-node-"));
    const file = path.join(dir, "db");
    const run = code => execFileSync(process.execPath, ["-e", `const db = new (require(${JSON.stringify(path.join(__dirname, ".."))}).Database)(${JSON.stringify(file)}); ${code}`], { encoding: "utf8", timeout: 20_000 });
    try {
        run(`db.runSync("CREATE (:A)")`);
        run(`const tx = db.beginSync(); tx.runSync("CREATE (:A)"); process.exit(0)`); // not committed
        run(`db.run("CREATE (:A)")`); // the promise keeps the process alive
        run(`db.begin().then(tx => { tx.run("CREATE (:B)"); db.run("CREATE (:B)"); process.exit(0); })`);
        assert.equal(run(`console.log(db.runSync("MATCH (n:A) RETURN count(n) AS c")[0].c)`).trim(), "2");
    } finally {
        fs.rmSync(dir, { recursive: true });
    }
});

test("backup", async () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "graphqlite-node-"));
    try {
        const db = new Database(":memory:");
        db.runSync("UNWIND range(1, 1000) AS i CREATE (:A {i: i})");
        await Promise.all([db.backup(path.join(dir, "copy")), db.run("CREATE (:B)")]);
        await assert.rejects(db.backup(path.join(dir, "copy")), /already exists/);
        db.close();
        const copy = new Database(path.join(dir, "copy"));
        assert.equal(copy.runSync("MATCH (n:A) RETURN sum(n.i) AS s")[0].s, 500500);
        copy.close();
    } finally {
        fs.rmSync(dir, { recursive: true });
    }
});

test("closing with operations in progress", async () => {
    const db = new Database(":memory:");
    const tx = await db.begin();
    const all = [tx.run("CREATE (:A)"), db.run("CREATE (:B)"), db.begin().then(tx => tx.run("RETURN 1")),
        db.run("UNWIND range(1, 1000000000) AS i WITH i WHERE i < 0 RETURN i")];
    db.close();
    db.close();
    const res = await Promise.allSettled(all);
    assert.equal(res[1].status, "rejected");
    assert.throws(() => db.runSync("RETURN 1"), { code: "ObjectDisposedException" });
});

test("worker threads", async () => {
    const code = `const { Database } = require(${JSON.stringify(path.join(__dirname, ".."))});
        const db = new Database(":memory:");
        db.run("UNWIND range(1, 1000) AS i CREATE (n:X {i: i}) RETURN n").then(r => require("node:worker_threads").parentPort.postMessage(r.length));`;
    const res = await Promise.all(Array.from({ length: 4 }, () => new Promise((ok, fail) => {
        const w = new Worker(code, { eval: true });
        let n;
        w.on("message", m => n = m).on("error", fail).on("exit", () => ok(n));
    })));
    assert.deepEqual(res, [1000, 1000, 1000, 1000]);
});
