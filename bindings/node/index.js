"use strict";
const native = require(`./prebuilds/${process.platform}-${process.arch}/graphqlite.node`);

// ---------------------------------------------------------------------------- values

class Node {
    constructor(id, labels, properties) {
        this.id = id;
        this.labels = labels;
        this.properties = properties;
    }
}

class Relationship {
    constructor(id, type, start, end, properties) {
        this.id = id;
        this.type = type;
        this.start = start;
        this.end = end;
        this.properties = properties;
    }
}

class Path {
    constructor(nodes, relationships) {
        this.nodes = nodes;
        this.relationships = relationships;
    }
}

class Point {
    constructor(srid, x, y, z) {
        this.srid = srid;
        this.x = x;
        this.y = y;
        if (z === z) this.z = z;
    }
}

// ---------------------------------------------------------------------------- results
// The format is described in ResultWriter.cs. The state is global because decoding never stops halfway, and
// variables of the module are faster than the fields of an object.

let buf, view, pos, heap, heapPos, shapes;

/** Names of a list of properties: the objects that have them are created by a function compiled for them. */
class Shape {
    constructor(names) {
        this.names = Object.freeze(names);
        this.uses = 0;
        this.create = this.createSlowly;
    }

    createSlowly() {
        // compiling costs as much as creating some hundred objects
        if (++this.uses === 100 && this.names.length <= 1000)
            this.create = new Function("value", `return () => ({${this.names.map(n => `[${JSON.stringify(n)}]:value()`).join()}})`)(value);
        const res = {};
        for (const n of this.names) {
            if (n === "__proto__") Object.defineProperty(res, n, { value: value(), enumerable: true, configurable: true, writable: true });
            else res[n] = value();
        }
        return res;
    }
}

/** Shapes of the previous results, by their names: small queries find them already compiled. */
const known = new Map();

function shape() {
    const id = int();
    if (id > 0) return shapes[id - 1];
    const names = new Array(int());
    for (let i = 0; i < names.length; i++) names[i] = chars(int());
    const key = names.join("\0");
    let s = known.get(key);
    if (s === undefined || s.names.length !== names.length) {
        if (known.size >= 1000) known.clear();
        known.set(key, s = new Shape(names));
    }
    if (id < 0) shapes[-id - 1] = s;
    return s;
}

function int() {
    const v = view.getInt32(pos, true);
    pos += 4;
    return v;
}

function float() {
    const v = view.getFloat64(pos, true);
    pos += 8;
    return v;
}

function chars(length) {
    return heap.slice(heapPos, heapPos += length);
}

function node() {
    const id = float();
    const labels = shape().names;
    return new Node(id, labels, shape().create());
}

function relationship() {
    const id = float(), start = float(), end = float();
    const type = chars(int());
    return new Relationship(id, type, start, end, shape().create());
}

function value() {
    switch (buf[pos++]) {
        case 0: return null;
        case 1: return true;
        case 2: return false;
        case 3: return int();
        case 4: {
            const v = view.getBigInt64(pos, true);
            pos += 8;
            const n = Number(v);
            return Number.isSafeInteger(n) ? n : v;
        }
        case 5: return float();
        case 6: return chars(buf[pos++]);
        case 7: return chars(int());
        case 8: {
            const res = new Array(int());
            for (let i = 0; i < res.length; i++) res[i] = value();
            return res;
        }
        case 9: return shape().create();
        case 10: return node();
        case 11: return relationship();
        case 12: {
            const length = int();
            const nodes = new Array(length + 1), rels = new Array(length);
            for (let i = 0; i <= length; i++) nodes[i] = node();
            for (let i = 0; i < length; i++) rels[i] = relationship();
            return new Path(nodes, rels);
        }
        case 13: return new Date(Math.floor(float()));
        case 14: return chars(int());
        case 15: return new Point(int(), float(), float(), float());
    }
    throw new Error("Corrupted result");
}

const Counters = ["nodesCreated", "nodesDeleted", "relationshipsCreated", "relationshipsDeleted", "propertiesSet",
    "labelsAdded", "labelsRemoved", "indexesAdded", "indexesRemoved"];

/** Rows of a query: an array, with the names of the columns and the counters of the updates. */
class Result extends Array {
    static get [Symbol.species]() { return Array; }
}

/** Decodes a message, appending its rows to `rows`. */
function decode(message, rows, state) {
    buf = message;
    view = new DataView(message.buffer, message.byteOffset, message.byteLength);
    shapes = state.shapes;
    try {
        for (let at = 0; at < message.length;) {
            pos = at;
            const bytes = int(), length = int(), count = int(), flags = int();
            const heapStart = pos + bytes;
            const wide = flags & 1;
            at = heapStart + (wide ? 2 * length : length);
            heap = wide ? message.ucs2Slice(heapStart, at) : message.latin1Slice(heapStart, at);
            heapPos = 0;
            if (flags & 2) state.columns = shape();
            const columns = state.columns;
            for (let i = 0; i < count; i++) rows.push(columns.create());
            if (flags & 4) {
                state.statistics = {};
                for (const c of Counters) state.statistics[c] = int();
            }
        }
    } finally {
        buf = view = heap = shapes = undefined;
    }
    return rows;
}

function result(message) {
    const state = { shapes: [], columns: undefined, statistics: undefined };
    const rows = decode(message, new Result(), state);
    Object.defineProperty(rows, "columns", { value: state.columns.names });
    Object.defineProperty(rows, "statistics", { value: state.statistics });
    return rows;
}

// ---------------------------------------------------------------------------- parameters
// The format is described in ParamReader.cs.

let out = Buffer.allocUnsafeSlow(64 << 10), outView = new DataView(out.buffer), outPos, outChars, outLength, outShapes, depth;

function reserve(bytes) {
    if (outPos + bytes <= out.length) return;
    const next = Buffer.allocUnsafeSlow(Math.max(2 * out.length, outPos + bytes));
    out.copy(next, 0, 0, outPos);
    out = next;
    outView = new DataView(out.buffer);
}

function writeInt(v) {
    outView.setInt32(outPos, v, true);
    outPos += 4;
}

function writeChars(s) {
    writeInt(s.length);
    outChars.push(s);
    outLength += s.length;
}

function writeNumber(v) {
    if ((v | 0) === v && !(v === 0 && 1 / v < 0)) {
        out[outPos++] = 3;
        writeInt(v);
    } else if (Number.isSafeInteger(v) && v !== 0) {
        out[outPos++] = 4;
        outView.setBigInt64(outPos, BigInt(v), true);
        outPos += 8;
    } else {
        out[outPos++] = 5;
        outView.setFloat64(outPos, v, true);
        outPos += 8;
    }
}

function write(v) {
    reserve(16);
    switch (typeof v) {
        case "string":
            out[outPos++] = 6;
            writeChars(v);
            return;
        case "number": return writeNumber(v);
        case "boolean":
            out[outPos++] = v ? 1 : 2;
            return;
        case "undefined":
            out[outPos++] = 0;
            return;
        case "bigint":
            if (BigInt.asIntN(64, v) !== v) throw new RangeError(`${v} does not fit in 64 bits`);
            out[outPos++] = 4;
            outView.setBigInt64(outPos, v, true);
            outPos += 8;
            return;
        case "object": break;
        default: throw new TypeError(`A ${typeof v} cannot be a parameter`);
    }
    if (v === null) {
        out[outPos++] = 0;
        return;
    }
    if (++depth > 500) throw new RangeError("The parameters are nested too deeply, or refer to themselves");
    if (Array.isArray(v)) {
        out[outPos++] = 8;
        writeInt(v.length);
        for (let i = 0; i < v.length; i++) write(v[i]);
    } else if (v instanceof Date) {
        if (Number.isNaN(v.getTime())) throw new RangeError("Invalid date");
        out[outPos++] = 13;
        outView.setFloat64(outPos, v.getTime(), true);
        outPos += 8;
    } else {
        const proto = Object.getPrototypeOf(v);
        // another realm (vm, jest) has its own Object
        if (proto !== null && proto !== Object.prototype && Object.getPrototypeOf(proto) !== null)
            throw new TypeError(`A ${proto.constructor?.name} cannot be a parameter`);
        writeMap(v);
    }
    depth--;
}

/** Objects with the same names in the same order: the names are written once. */
function writeMap(v) {
    const names = Object.keys(v), n = names.length;
    out[outPos++] = 9;
    let id = outShapes.findLastIndex(s => sameNames(s, names));
    if (id >= 0) writeInt(id);
    else {
        if (outShapes.length < 32) outShapes.push(names); // the reader stops numbering them too
        writeInt(~n);
        for (const k of names) {
            reserve(4);
            writeChars(k);
        }
    }
    for (let i = 0; i < n; i++) write(v[names[i]]);
}

function sameNames(a, b) {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
    return true;
}

function encode(params) {
    if (params === undefined || params === null) return null;
    if (typeof params !== "object" || Array.isArray(params)) throw new TypeError("The parameters must be an object");
    outPos = 4;
    outChars = [];
    outLength = depth = 0;
    outShapes = [];
    try {
        const names = Object.keys(params);
        writeInt(names.length);
        for (const name of names) {
            reserve(32);
            writeChars(name);
            const v = params[name];
            if (!Array.isArray(v)) {
                write(v);
                continue;
            }
            // read apart from the rest, while the query runs: it has its own shapes, and its size
            out[outPos++] = 8;
            writeInt(v.length);
            const at = outPos, chars = outLength, outer = outShapes;
            outPos += 8;
            outShapes = [];
            for (let i = 0; i < v.length; i++) write(v[i]);
            outShapes = outer;
            outView.setInt32(at, outPos - at - 8, true);
            outView.setInt32(at + 4, outLength - chars, true);
        }
        outView.setInt32(0, outPos - 4, true);
        reserve(2 * outLength);
        out.ucs2Write(outChars.join(""), outPos);
        return out.subarray(0, outPos + 2 * outLength);
    } finally {
        outChars = outShapes = undefined;
        if (out.length > 16 << 20) {
            out = Buffer.allocUnsafeSlow(64 << 10);
            outView = new DataView(out.buffer);
        }
    }
}

// ---------------------------------------------------------------------------- API

const Sync = { off: 0, normal: 1, full: 2 };
const Mode = { write: 0, read: 1, concurrent: 2 };

function option(map, name, fallback, what) {
    const v = map[name ?? fallback];
    if (v === undefined) throw new TypeError(`Unknown ${what}: ${name}`);
    return v;
}

class Transaction {
    #id;

    constructor(id) {
        this.#id = id;
    }

    async run(query, params) {
        return result(await native.exec(this.#id, query, encode(params), 1));
    }

    runSync(query, params) {
        return result(native.exec(this.#id, query, encode(params), 0));
    }

    async commit() { await native.end(this.#id, 1, 1); }
    async rollback() { await native.end(this.#id, 0, 1); }
    commitSync() { native.end(this.#id, 1, 0); }
    rollbackSync() { native.end(this.#id, 0, 0); }
}

class Database {
    #id;

    constructor(path, options = {}) {
        if (typeof path !== "string") throw new TypeError("The path must be a string (or \":memory:\")");
        this.#id = native.open(path === ":memory:" ? null : path, option(Sync, options.sync, "normal", "sync mode"));
    }

    async run(query, params) {
        return result(await native.exec(this.#id, query, encode(params), 1));
    }

    runSync(query, params) {
        return result(native.exec(this.#id, query, encode(params), 0));
    }

    async *stream(query, params, { batchSize = 1000 } = {}) {
        const id = native.stream(this.#id, query, encode(params));
        const state = { shapes: [], columns: undefined, statistics: undefined };
        try {
            while (state.statistics === undefined) yield* decode(await native.next(id, batchSize), [], state);
        } finally {
            await native.end(id, 0, 1);
        }
    }

    async begin(mode) {
        return new Transaction(native.begin(this.#id, option(Mode, mode, "write", "transaction mode"), 1));
    }

    beginSync(mode) {
        return new Transaction(native.begin(this.#id, option(Mode, mode, "write", "transaction mode"), 0));
    }

    async transaction(work, mode) {
        const tx = await this.begin(mode);
        let res;
        try {
            res = await work(tx);
        } catch (e) {
            await tx.rollback();
            throw e;
        }
        await tx.commit();
        return res;
    }

    transactionSync(work, mode) {
        const tx = this.beginSync(mode);
        let res;
        try {
            res = work(tx);
            if (typeof res?.then === "function") throw new TypeError("transactionSync does not wait for promises: use transaction()");
        } catch (e) {
            tx.rollbackSync();
            throw e;
        }
        tx.commitSync();
        return res;
    }

    async backup(directory) { await native.backup(this.#id, directory); }
    close() { native.close(this.#id); }
    [Symbol.dispose ?? Symbol.for("dispose")]() { this.close(); }
}

module.exports = { Database, Transaction, Node, Relationship, Path, Point };
