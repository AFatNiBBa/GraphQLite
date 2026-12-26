using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GraphQLite.NodeJs;

/// <summary>
/// The functions that index.js calls. Databases, transactions and streams are numbers, and are used only by the
/// JavaScript thread that opened them; the asynchronous operations run on the .NET thread pool.
/// </summary>
internal static unsafe class Addon
{
    /// <summary>State of a JavaScript environment: the main thread, or a worker.</summary>
    private sealed class Env
    {
        public readonly Dictionary<int, Session> Sessions = [];
        public int NextId = 1;
        /// <summary>Brings the results of the other threads to the JavaScript one.</summary>
        public nint Completions;
        /// <summary>Promises not settled yet: they keep the process alive.</summary>
        public int Pending;
        public bool Closed;
        public GCHandle Handle;

        public int Add(Session s)
        {
            Sessions[NextId] = s;
            return NextId++;
        }

        public T Get<T>(int id) where T : Session =>
            Sessions.GetValueOrDefault(id) as T ?? throw new ObjectDisposedException(typeof(T) == typeof(DatabaseSession) ? "database" : "transaction");

        public void Remove(int id)
        {
            if (!Sessions.Remove(id, out var s)) return;
            s.Database.Children.Remove(s);
        }
    }

    /// <summary>Result of an operation, on its way to the JavaScript thread.</summary>
    private sealed class Completion(nint deferred, bool keepWriter)
    {
        public readonly nint Deferred = deferred;
        public readonly bool KeepWriter = keepWriter;
        public ResultWriter? Writer;
        public Exception? Error;
    }

    private delegate nint Function(Env env, Args args);

    [UnmanagedCallersOnly(EntryPoint = "napi_register_module_v1", CallConvs = [typeof(CallConvCdecl)])]
    public static nint Register(nint napi, nint exports)
    {
        var env = new Env();
        env.Handle = GCHandle.Alloc(env);
        nint state = GCHandle.ToIntPtr(env.Handle);
        Check(Napi.napi_create_threadsafe_function(napi, 0, 0, Napi.String(napi, "graphqlite"), 0, 1, 0, 0, 0, &Settle, out env.Completions));
        Check(Napi.napi_unref_threadsafe_function(napi, env.Completions));
        Check(Napi.napi_add_env_cleanup_hook(napi, &Cleanup, state));

        Export("open"u8, &Open);
        Export("exec"u8, &Exec);
        Export("begin"u8, &Begin);
        Export("end"u8, &End);
        Export("stream"u8, &Stream);
        Export("next"u8, &Next);
        Export("backup"u8, &Backup);
        Export("close"u8, &Close);
        return exports;

        void Export(ReadOnlySpan<byte> name, delegate* unmanaged[Cdecl]<nint, nint, nint> f)
        {
            fixed (byte* p = name)
            {
                Check(Napi.napi_create_function(napi, p, (nuint)name.Length, f, state, out var v));
                Check(Napi.napi_set_named_property(napi, exports, p, v)); // the literals end with a zero
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Cleanup(nint state)
    {
        try
        {
            var env = (Env)GCHandle.FromIntPtr(state).Target!;
            env.Closed = true;
            foreach (var s in env.Sessions.Values.ToArray())
                if (s is DatabaseSession) s.Close();
        }
        catch
        {
            // the process is ending: the log is replayed at the next opening
        }
    }

    // ------------------------------------------------------------------ arguments and results

    private static void Check(int status, [CallerArgumentExpression(nameof(status))] string? call = null)
    {
        if (status != 0) throw new InvalidOperationException($"Node-API error {status} in {call?.Split('(')[0]}");
    }

    private readonly ref struct Args(nint napi, ReadOnlySpan<nint> values)
    {
        public readonly nint Napi = napi;
        private readonly ReadOnlySpan<nint> _values = values;

        public int Int(int i)
        {
            Check(NodeJs.Napi.napi_get_value_int32(Napi, _values[i], out int v));
            return v;
        }

        public string? String(int i)
        {
            Check(NodeJs.Napi.napi_typeof(Napi, _values[i], out int type));
            if (type != 4) return null; // napi_string
            Check(NodeJs.Napi.napi_get_value_string_utf16(Napi, _values[i], null, 0, out var length));
            var buf = new char[length + 1];
            fixed (char* p = buf) Check(NodeJs.Napi.napi_get_value_string_utf16(Napi, _values[i], p, length + 1, out length));
            return new string(buf, 0, (int)length);
        }

        /// <summary>A copy: JavaScript may use its buffer again.</summary>
        public Message? Message(int i)
        {
            Check(NodeJs.Napi.napi_typeof(Napi, _values[i], out int type));
            if (type != 6) return null; // napi_object
            Check(NodeJs.Napi.napi_get_buffer_info(Napi, _values[i], out byte* data, out var length));
            return new Message(new(data, checked((int)length)));
        }
    }

    /// <summary>No exception may cross the native boundary.</summary>
    private static nint Call(nint napi, nint info, Function f)
    {
        try
        {
            nint* argv = stackalloc nint[4];
            nuint argc = 4;
            nint state;
            Check(Napi.napi_get_cb_info(napi, info, ref argc, argv, null, &state)); // the missing arguments are undefined
            return f((Env)GCHandle.FromIntPtr(state).Target!, new Args(napi, new(argv, 4)));
        }
        catch (Exception e)
        {
            Napi.napi_throw(napi, Napi.Error(napi, e));
            return 0;
        }
    }

    private static nint Int(nint napi, int v)
    {
        Check(Napi.napi_create_int32(napi, v, out var r));
        return r;
    }

    private static nint Buffer(nint napi, ResultWriter w)
    {
        var m = w.Message;
        fixed (byte* p = m)
        {
            Check(Napi.napi_create_buffer_copy(napi, (nuint)m.Length, p, null, out var r));
            return r;
        }
    }

    private static nint Result(nint napi, ResultWriter w)
    {
        using (w) return Buffer(napi, w);
    }

    private static nint Promise(Env env, nint napi, Task<ResultWriter?> task, bool keepWriter = false)
    {
        Check(Napi.napi_create_promise(napi, out var deferred, out var promise));
        if (env.Pending++ == 0) Napi.napi_ref_threadsafe_function(napi, env.Completions);
        var c = new Completion(deferred, keepWriter);
        task.ContinueWith(static (t, s) =>
        {
            var (env, c) = ((Env, Completion))s!;
            if (t.IsCompletedSuccessfully) c.Writer = t.Result;
            else c.Error = t.Exception?.InnerException ?? new OperationCanceledException("The database was closed");
            var h = GCHandle.Alloc((env, c));
            if (Napi.napi_call_threadsafe_function(env.Completions, GCHandle.ToIntPtr(h), 0) != 0) h.Free(); // JavaScript is ending
        }, (env, c), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return promise;
    }

    /// <summary>On the JavaScript thread: settles a promise.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Settle(nint napi, nint function, nint context, nint data)
    {
        try
        {
            var h = GCHandle.FromIntPtr(data);
            var (env, c) = ((Env, Completion))h.Target!;
            h.Free();
            if (napi == 0) return; // the environment is being destroyed
            if (--env.Pending == 0) Napi.napi_unref_threadsafe_function(napi, env.Completions);
            nint value = 0;
            if (c.Error is null)
            {
                try
                {
                    value = c.Writer is null ? Napi.Undefined(napi) : Buffer(napi, c.Writer);
                }
                catch (Exception e)
                {
                    c.Error = e;
                }
                if (!c.KeepWriter) c.Writer?.Dispose();
            }
            if (c.Error is null) Napi.napi_resolve_deferred(napi, c.Deferred, value);
            else Napi.napi_reject_deferred(napi, c.Deferred, Napi.Error(napi, c.Error));
        }
        catch
        {
            // nothing can be told to JavaScript
        }
    }

    // ------------------------------------------------------------------ functions

    /// <summary>open(path or null, sync mode) → database</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Open(nint napi, nint info) => Call(napi, info, static (env, a) =>
    {
        var options = new DatabaseOptions { Sync = (SyncMode)a.Int(1) };
        var db = a.String(0) is { } path ? GraphDatabase.Open(path, options) : GraphDatabase.OpenInMemory(options);
        return Int(a.Napi, env.Add(new DatabaseSession(db)));
    });

    /// <summary>exec(database or transaction, query, parameters or null, async) → buffer</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Exec(nint napi, nint info) => Call(napi, info, static (env, a) =>
    {
        var s = env.Get<Session>(a.Int(0));
        var query = a.String(1) ?? throw new ArgumentException("The query must be a string");
        var parameters = a.Message(2);
        bool async = a.Int(3) != 0;
        if (s is DatabaseSession db)
            return async ? Promise(env, a.Napi, db.ExecuteAsync(query, parameters)) : Result(a.Napi, db.Execute(query, parameters));
        var tx = (TransactionSession)s;
        if (async) return Promise(env, a.Napi, tx.ExecuteAsync(query, parameters));
        tx.ThrowIfBusy();
        return Result(a.Napi, tx.Execute(query, parameters));
    });

    /// <summary>begin(database, mode, async) → transaction; asynchronous: it can be used at once, its operations wait</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Begin(nint napi, nint info) => Call(napi, info, static (env, a) =>
    {
        var db = env.Get<DatabaseSession>(a.Int(0));
        int mode = a.Int(1);
        bool async = a.Int(2) != 0;
        var tx = new TransactionSession(db) { BlocksWriters = mode == 0 };
        if (async) _ = tx.BeginAsync(mode);
        else
        {
            if (mode == 0) db.ThrowIfWritersBlocked();
            tx.Begin(mode);
        }
        db.Children.Add(tx);
        return Int(a.Napi, env.Add(tx));
    });

    /// <summary>end(transaction or stream, commit, async)</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint End(nint napi, nint info) => Call(napi, info, static (env, a) =>
    {
        int id = a.Int(0);
        var s = env.Get<Session>(id);
        bool commit = a.Int(1) != 0, async = a.Int(2) != 0;
        if (s is StreamSession stream)
        {
            env.Remove(id);
            return Promise(env, a.Napi, stream.EndAsync());
        }
        var tx = (TransactionSession)s;
        if (!async)
        {
            tx.ThrowIfBusy();
            env.Remove(id);
            tx.End(commit);
            return 0;
        }
        env.Remove(id);
        return Promise(env, a.Napi, tx.EndAsync(commit));
    });

    /// <summary>stream(database, query, parameters or null) → stream</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Stream(nint napi, nint info) => Call(napi, info, static (env, a) =>
    {
        var db = env.Get<DatabaseSession>(a.Int(0));
        var query = a.String(1) ?? throw new ArgumentException("The query must be a string");
        var s = new StreamSession(db, query, a.Message(2)) { BlocksWriters = db.Db.GetStatement(query).IsWrite };
        db.Children.Add(s);
        return Int(a.Napi, env.Add(s));
    });

    /// <summary>next(stream, rows) → buffer</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Next(nint napi, nint info) => Call(napi, info, static (env, a) =>
        Promise(env, a.Napi, env.Get<StreamSession>(a.Int(0)).NextAsync(a.Int(1)), keepWriter: true));

    /// <summary>backup(database, directory)</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Backup(nint napi, nint info) => Call(napi, info, static (env, a) =>
        Promise(env, a.Napi, env.Get<DatabaseSession>(a.Int(0)).BackupAsync(a.String(1) ?? throw new ArgumentException("The directory must be a string"))));

    /// <summary>close(database): interrupts what is running and rolls back the open transactions</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Close(nint napi, nint info) => Call(napi, info, static (env, a) =>
    {
        int id = a.Int(0);
        if (env.Sessions.GetValueOrDefault(id) is not DatabaseSession db) return 0;
        env.Sessions.Remove(id);
        foreach (var (child, s) in env.Sessions.ToArray())
            if (s.Database == db) env.Sessions.Remove(child);
        db.Close();
        return 0;
    });
}
