// node bench.js [rows] [directory]     (without a directory: in memory)
"use strict";
const { performance } = require("node:perf_hooks");
const fs = require("node:fs");

const rss = () => Math.round(process.memoryUsage().rss / 2 ** 20);
const before = rss();
let start = performance.now();
const { Database } = require(".");
const loaded = performance.now() - start;
start = performance.now();
new Database(":memory:").close();
console.log(`load the library ${loaded.toFixed(1)} ms, first open and close ${(performance.now() - start).toFixed(1)} ms, memory +${rss() - before} MB`);

const n = Number(process.argv[2] ?? 200_000), dir = process.argv[3];
if (dir && fs.existsSync(dir)) throw new Error(`${dir} already exists`);
const db = new Database(dir ?? ":memory:", { sync: "full" });

const time = async (name, count, work, rounds = 3) => {
    let best = Infinity, first;
    for (let r = 0; r < rounds; r++) {
        const start = performance.now();
        await work();
        const t = performance.now() - start;
        first ??= t;
        best = Math.min(best, t);
    }
    console.log(`${name.padEnd(48)} best ${best.toFixed(1).padStart(8)} ms  first ${first.toFixed(1).padStart(8)} ms  ${(best * 1000 / count).toFixed(2).padStart(7)} us each`);
};

(async () => {
    const text = k => Array.from({ length: 20 }, (_, i) => String.fromCharCode(97 + (k * 7 + i * i) % 26)).join("");
    const pool = Array.from({ length: 10_000 }, (_, i) => {
        const row = { id: 0 };
        for (let k = 1; k < 60; k++) row["c" + k] = k % 4 === 0 ? i * k : k % 4 === 1 ? "value " + i * k : k % 4 === 2 ? i / 7 + k : text(i + k);
        return JSON.parse(JSON.stringify(row)); // objects filled by computed names are slow to read: not what is measured here
    });
    const batch = 10_000;
    // ahead: prepares the next rows while the previous ones are being written
    const load = async (write, ahead) => {
        await db.transaction(async tx => {
            let last;
            for (let i = 0; i < n; i += batch) {
                const rows = Array.from({ length: Math.min(batch, n - i) }, (_, k) => ({ ...pool[k], id: i + k }));
                if (!write) continue;
                const next = tx.run("UNWIND $rows AS r CREATE (n:L) SET n = r", { rows });
                await (ahead ? last : next);
                last = next;
            }
            await last;
        });
    };
    await time(`create ${n} rows of 60 properties (JS only)`, n, () => load(false));
    await time("load them in one transaction", n, () => load(true, false), 1);
    db.runSync("MATCH (n) DETACH DELETE n");
    await time("load them, two batches at a time", n, () => load(true, true), 1);
    db.runSync("CREATE CONSTRAINT FOR (n:L) REQUIRE n.id IS UNIQUE");

    const some = Math.min(n, 100_000);
    await time(`read ${some} nodes of 60 properties`, some, () => db.run("MATCH (n:L) WHERE n.id < $some RETURN n", { some }));
    await time(`read 5 properties of ${some} nodes`, some, () => db.run("MATCH (n:L) WHERE n.id < $some RETURN n.id AS id, n.c1 AS a, n.c2 AS b, n.c3 AS c, n.c4 AS d", { some }));
    await time("sum over all the nodes", n, () => db.run("MATCH (n:L) RETURN sum(n.c4) AS s"), 10);

    const calls = 50_000;
    await time("RETURN 1, sync", calls, () => { for (let i = 0; i < calls; i++) db.runSync("RETURN 1 AS x"); }, 5);
    await time("one node by id, 5 properties, sync", calls, () => { for (let i = 0; i < calls; i++) db.runSync("MATCH (n:L {id: $id}) RETURN n.id AS id, n.c1 AS a, n.c2 AS b, n.c3 AS c, n.c4 AS d", { id: i % n }); }, 5);
    await time("one node by id, 5 properties, async", calls, async () => { for (let i = 0; i < calls; i++) await db.run("MATCH (n:L {id: $id}) RETURN n.id AS id, n.c1 AS a, n.c2 AS b, n.c3 AS c, n.c4 AS d", { id: i % n }); }, 3);
    await time("the same, 100 at a time", calls, async () => {
        for (let i = 0; i < calls; i += 100)
            await Promise.all(Array.from({ length: 100 }, (_, k) => db.run("MATCH (n:L {id: $id}) RETURN n.id AS id, n.c1 AS a, n.c2 AS b, n.c3 AS c, n.c4 AS d", { id: (i + k) % n })));
    }, 3);
    console.log(`memory ${rss()} MB`);
    db.close();
    if (dir) fs.rmSync(dir, { recursive: true });
})();
