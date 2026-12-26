/** A value that can be passed to a query. A number without decimals becomes an integer, a `Date` a datetime. */
export type Param = null | undefined | boolean | number | bigint | string | Date | readonly Param[] | { readonly [name: string]: Param };
export type Params = { readonly [name: string]: Param };

export class Node<P = Record<string, any>> {
    readonly id: number;
    readonly labels: readonly string[];
    readonly properties: P;
}

export class Relationship<P = Record<string, any>> {
    readonly id: number;
    readonly type: string;
    readonly start: number;
    readonly end: number;
    readonly properties: P;
}

export class Path {
    readonly nodes: Node[];
    readonly relationships: Relationship[];
}

export class Point {
    readonly srid: number;
    readonly x: number;
    readonly y: number;
    readonly z?: number;
}

export interface Statistics {
    nodesCreated: number;
    nodesDeleted: number;
    relationshipsCreated: number;
    relationshipsDeleted: number;
    propertiesSet: number;
    labelsAdded: number;
    labelsRemoved: number;
    indexesAdded: number;
    indexesRemoved: number;
}

/**
 * The rows. Integers beyond `Number.MAX_SAFE_INTEGER` are `bigint`; datetimes are `Date` (precise to the millisecond);
 * the other temporal values are ISO 8601 strings.
 */
export interface Result<R> extends Array<R> {
    readonly columns: readonly string[];
    readonly statistics: Statistics;
}

/** `write`: excludes the other writers; `concurrent`: may fail at the commit, and must be retried; `read`: a snapshot. */
export type Mode = "write" | "read" | "concurrent";

interface Runner {
    /** Runs on another thread. */
    run<R = Record<string, any>>(query: string, params?: Params | null): Promise<Result<R>>;
    /** Blocks the JavaScript thread: the fastest way for small queries. */
    runSync<R = Record<string, any>>(query: string, params?: Params | null): Result<R>;
}

/** Its operations run one after the other, in the order of the calls. */
export class Transaction implements Runner {
    private constructor();
    run<R = Record<string, any>>(query: string, params?: Params | null): Promise<Result<R>>;
    runSync<R = Record<string, any>>(query: string, params?: Params | null): Result<R>;
    commit(): Promise<void>;
    rollback(): Promise<void>;
    commitSync(): void;
    rollbackSync(): void;
}

export class Database implements Runner {
    /** Opens a directory, creating it when missing, or `":memory:"`. `sync: "full"` makes every commit survive a power loss. */
    constructor(path: string, options?: { sync?: "normal" | "full" });
    run<R = Record<string, any>>(query: string, params?: Params | null): Promise<Result<R>>;
    runSync<R = Record<string, any>>(query: string, params?: Params | null): Result<R>;
    /** Reads the rows a few at a time. A query that writes excludes the other writers until the end of the loop. */
    stream<R = Record<string, any>>(query: string, params?: Params | null, options?: { batchSize?: number }): AsyncGenerator<R, void>;
    begin(mode?: Mode): Promise<Transaction>;
    beginSync(mode?: Mode): Transaction;
    /** Commits when `work` ends, rolls back when it fails. */
    transaction<T>(work: (tx: Transaction) => Promise<T> | T, mode?: Mode): Promise<T>;
    transactionSync<T>(work: (tx: Transaction) => T, mode?: Mode): T;
    /** Copies the database, as it is now, to a new directory; reads and writes go on meanwhile. */
    backup(directory: string): Promise<void>;
    /** Interrupts what is running and rolls back the open transactions. Done automatically when the process ends. */
    close(): void;
    [Symbol.dispose](): void;
}
