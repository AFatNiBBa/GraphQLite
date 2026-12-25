using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GraphQLite.Storage;

internal enum Space : byte { Data = 0, Nodes = 1, Rels = 2 }

internal static unsafe class Pages
{
    public const int Size = 8192;
    public const int Shift = 13;
    public const long OffsetMask = Size - 1;

    /// <summary>A permanently zeroed page, returned for pages that do not exist yet.</summary>
    public static readonly byte* Zero = (byte*)NativeMemory.AlignedAlloc(Size, 64);

    static Pages() => NativeMemory.Clear(Zero, Size);

    /// <summary>
    /// Pool of free page buffers. Copy-on-write allocates a page for every page a transaction touches and the
    /// checkpoint frees them all at once: recycling them avoids the native heap, which dominated bulk loads.
    /// </summary>
    private static readonly nint[] _pool = new nint[PoolCapacity];
    private static int _pooled;
    private static readonly Lock _poolLock = new();
    private const int PoolCapacity = 16384; // 128 MB

    public static byte* Alloc()
    {
        lock (_poolLock)
        {
            if (_pooled > 0) return (byte*)_pool[--_pooled];
        }
        return (byte*)NativeMemory.AlignedAlloc(Size, 64);
    }

    public static void Free(byte* p)
    {
        lock (_poolLock)
        {
            if (_pooled < PoolCapacity)
            {
                _pool[_pooled++] = (nint)p;
                return;
            }
        }
        NativeMemory.AlignedFree(p);
    }
    public static void Copy(byte* src, byte* dst) => Buffer.MemoryCopy(src, dst, Size, Size);
}

/// <summary>
/// The checkpointed ("base") image of one space: a sequence of segments that are either views of a
/// memory-mapped file or native memory (in-memory databases). Segments grow geometrically
/// (1, 1, 2, 4 … 32 MB, then 64 MB each) and are never remapped, so page pointers stay valid.
/// </summary>
internal sealed unsafe class SegmentedSpace : IDisposable
{
    private const int MaxGeometric = 7;
    private readonly FileStream? _file;
    private readonly List<MemoryMappedFile> _maps = new();
    private readonly List<MemoryMappedViewAccessor> _views = new();
    private byte*[] _bases = new byte*[64];
    private int _count;
    private long _capacityPages;

    public long CapacityPages => Volatile.Read(ref _capacityPages);

    private SegmentedSpace(FileStream? file) => _file = file;

    public static SegmentedSpace InMemory() => new(null);

    public static SegmentedSpace OpenFile(string path)
    {
        FileStream fs;
        try
        {
            fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.RandomAccess);
        }
        catch (IOException ex)
        {
            throw new GraphQLiteException($"Database file '{path}' is locked by another process", ex);
        }
        var s = new SegmentedSpace(fs);
        long pages = fs.Length >> Pages.Shift;
        if (pages > 0) s.EnsurePages(pages);
        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SegStart(int k) => k == 0 ? 0 : k < MaxGeometric ? 128L << (k - 1) : 8192L + (k - MaxGeometric) * 8192L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SegPages(int k) => k == 0 ? 128 : k < MaxGeometric ? 128L << (k - 1) : 8192;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SegOf(long page) =>
        page < 8192 ? (page < 128 ? 0 : BitOperations.Log2((ulong)(page >> 7)) + 1) : MaxGeometric + (int)((page - 8192) >> 13);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* PagePtr(long page)
    {
        if ((ulong)page >= (ulong)_capacityPages) return Pages.Zero;
        int k = SegOf(page);
        return _bases[k] + ((page - SegStart(k)) << Pages.Shift);
    }

    /// <summary>Grows the space so that it holds at least <paramref name="pages"/> pages.</summary>
    public void EnsurePages(long pages)
    {
        while (_capacityPages < pages)
        {
            int k = _count;
            long startBytes = SegStart(k) << Pages.Shift;
            long sizeBytes = SegPages(k) << Pages.Shift;
            byte* p;
            if (_file is null)
            {
                p = (byte*)NativeMemory.AlignedAlloc((nuint)sizeBytes, 4096);
                NativeMemory.Clear(p, (nuint)sizeBytes);
            }
            else
            {
                long end = startBytes + sizeBytes;
                if (_file.Length < end) _file.SetLength(end);
                var map = MemoryMappedFile.CreateFromFile(_file, null, Math.Max(end, _file.Length), MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                var view = map.CreateViewAccessor(startBytes, sizeBytes, MemoryMappedFileAccess.ReadWrite);
                p = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                p += view.PointerOffset;
                _maps.Add(map);
                _views.Add(view);
            }
            if (k >= _bases.Length)
            {
                var nb = new byte*[_bases.Length * 2];
                for (int i = 0; i < _bases.Length; i++) nb[i] = _bases[i];
                _bases = nb;
            }
            _bases[k] = p;
            _count++;
            Volatile.Write(ref _capacityPages, SegStart(k) + SegPages(k));
        }
    }

    public void Flush() => Flush(0, long.MaxValue);

    /// <summary>Makes the pages in [<paramref name="from"/>, <paramref name="to"/>) durable (and maybe others).</summary>
    public void Flush(long from, long to)
    {
        if (_file is null) return;
        for (int k = 0; k < _views.Count; k++)
            if (SegStart(k) < to && SegStart(k) + SegPages(k) > from) _views[k].Flush();
        _file.Flush(true);
    }

    /// <summary>
    /// Starts writing the segments completely below page <paramref name="to"/>, from <paramref name="segment"/> on (moved
    /// forward). They are durable only after <see cref="Flush(long, long)"/>, which then has less to do. Null when there
    /// is nothing to write.
    /// </summary>
    public Action? FlushAhead(ref int segment, long to)
    {
        if (_file is null) return null;
        int first = segment;
        while (segment < _views.Count && SegStart(segment) + SegPages(segment) <= to) segment++;
        if (segment == first) return null;
        var views = _views.GetRange(first, segment - first); // the list may grow meanwhile
        return () =>
        {
            foreach (var v in views) v.Flush();
        };
    }

    public static int SegmentOf(long page) => SegOf(page);

    /// <summary>Test hook: what the operating system has of the file, flushed or not.</summary>
    internal byte[] FileImage() => Pager.FileImage(_file!.SafeFileHandle);

    public void Dispose()
    {
        if (_file is null)
        {
            for (int i = 0; i < _count; i++) NativeMemory.AlignedFree(_bases[i]);
        }
        else
        {
            foreach (var v in _views)
            {
                v.SafeMemoryMappedViewHandle.ReleasePointer();
                v.Dispose();
            }
            foreach (var m in _maps) m.Dispose();
            _file.Dispose();
        }
        _count = 0;
        _capacityPages = 0;
    }
}

/// <summary>A committed page image. Versions of the same page form a newest-first chain.</summary>
internal sealed unsafe class PageVersion(long seq, byte* ptr, PageVersion? older)
{
    public readonly long Seq = seq;
    public readonly byte* Ptr = ptr;
    public readonly PageVersion? Older = older;
}

/// <summary>Sparse array indexed by page number (chunks of 4096 entries). Lock-free reads, single writer.</summary>
internal sealed class PageTable<T>
{
    private const int Shift = 12, ChunkSize = 1 << Shift, Mask = ChunkSize - 1;
    private T[]?[] _chunks = new T[]?[8];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? Get(long page)
    {
        var ch = Volatile.Read(ref _chunks);
        long c = page >> Shift;
        if ((ulong)c >= (ulong)ch.Length) return default;
        var a = ch[c];
        return a is null ? default : a[page & Mask];
    }

    public void Set(long page, T value)
    {
        long c = page >> Shift;
        var ch = _chunks;
        if (c >= ch.Length)
        {
            var n = new T[]?[Math.Max(ch.Length * 2, c + 1)];
            Array.Copy(ch, n, ch.Length);
            Volatile.Write(ref _chunks, n);
            ch = n;
        }
        var a = ch[c];
        if (a is null)
        {
            a = new T[ChunkSize];
            Volatile.Write(ref ch[c], a);
        }
        a[page & Mask] = value;
    }

    public void Clear() => Volatile.Write(ref _chunks, new T[]?[8]);
}

/// <summary>
/// Page manager with multi-version concurrency:
/// <list type="bullet">
/// <item>a write transaction modifies private copies of pages (<see cref="WriteTx"/>);</item>
/// <item>commit appends the page images to the WAL and publishes them as new versions in an overlay (the new pages of a
/// big commit go straight to the base instead);</item>
/// <item>readers see the newest version not newer than their snapshot, falling back to the base image;</item>
/// <item>checkpoint copies the newest versions into the base (memory-mapped files) and truncates the WAL.</item>
/// </list>
/// </summary>
/// <summary>Asynchronous wait of the group commit (<see cref="Pager.WaitDurableAsync"/>): <c>await</c> is not allowed in the unsafe <see cref="Pager"/>.</summary>
internal static class GroupCommit
{
    public static async ValueTask WaitAsync(Pager pager, long seq)
    {
        while (!pager.DurableStep(seq, out var running, out long target))
        {
            if (running != null) await running.ConfigureAwait(false);
            else pager.SyncAsLeader(target);
        }
    }
}

internal sealed unsafe class Pager : IDisposable
{
    public readonly SegmentedSpace[] Spaces;
    private readonly PageTable<PageVersion>[] _overlay = [new(), new(), new()];
    private readonly List<long> _overlayKeys = new();
    private long _committedSeq;
    private long _visibleSeq;
    private long _overlayBytes;
    private readonly Wal? _wal;
    /// <summary>SyncMode.Full: commits become visible once fsync'ed, and concurrent commits share one fsync.</summary>
    private readonly bool _groupSync;
    private readonly object _syncLock = new();
    private bool _syncing;
    /// <summary>Completed when the running fsync ends: what <see cref="WaitDurableAsync"/> waits on (created lazily).</summary>
    private TaskCompletionSource? _syncDone;
    private long _syncs;

    /// <summary>Number of group-commit fsyncs so far (tests).</summary>
    internal long GroupSyncs => Volatile.Read(ref _syncs);

    /// <summary>Test hook: runs on the group-commit leader right before the fsync.</summary>
    internal Action? BeforeGroupSync;

    /// <summary>Newest commit written to the WAL: what write transactions build on.</summary>
    public long CommittedSeq => Volatile.Read(ref _committedSeq);

    /// <summary>
    /// Newest commit snapshots may see. Equal to <see cref="CommittedSeq"/>, except with SyncMode.Full where it
    /// trails it until the WAL is fsync'ed: nobody can read data that a power loss could still take away.
    /// </summary>
    public long VisibleSeq => Volatile.Read(ref _visibleSeq);
    public long OverlayBytes => Volatile.Read(ref _overlayBytes);
    public long WalSize => _wal?.Length ?? 0;
    public bool Durable => _wal != null;

    private Pager(SegmentedSpace[] spaces, Wal? wal, SyncMode sync = SyncMode.Normal)
    {
        Spaces = spaces;
        _wal = wal;
        _groupSync = wal != null && sync == SyncMode.Full;
    }

    public static Pager InMemory() => new([SegmentedSpace.InMemory(), SegmentedSpace.InMemory(), SegmentedSpace.InMemory()], null);

    /// <summary>Opens a database directory: <c>data</c>, <c>nodes</c>, <c>rels</c> (memory-mapped) and <c>wal</c>.</summary>
    public static Pager OpenFiles(string directory, SyncMode sync)
    {
        var dir = System.IO.Path.GetFullPath(directory);
        if (File.Exists(dir)) throw new GraphQLiteException($"'{directory}' is a file: a GraphQLite database is a directory");
        Directory.CreateDirectory(dir);
        var opened = new List<IDisposable>();
        try
        {
            var wal = Wal.Open(System.IO.Path.Combine(dir, "wal"), sync);
            opened.Add(wal);
            var data = SegmentedSpace.OpenFile(System.IO.Path.Combine(dir, "data"));
            opened.Add(data);
            var nodes = SegmentedSpace.OpenFile(System.IO.Path.Combine(dir, "nodes"));
            opened.Add(nodes);
            var rels = SegmentedSpace.OpenFile(System.IO.Path.Combine(dir, "rels"));
            opened.Add(rels);
            var pager = new Pager([data, nodes, rels], wal, sync);
            pager.Recover();
            return pager;
        }
        catch
        {
            foreach (var d in opened) d.Dispose();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Key(Space s, long page) => ((long)s << 56) | page;

    private const long PageMask = 0x00FF_FFFF_FFFF_FFFF;

    /// <summary>Reads a committed page as seen by a snapshot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* Read(Space s, long page, long snapshot)
    {
        var v = _overlay[(int)s].Get(page);
        if (v != null)
        {
            for (; v != null; v = v.Older)
                if (v.Seq <= snapshot) return v.Ptr;
        }
        return Spaces[(int)s].PagePtr(page);
    }

    /// <summary>
    /// New data pages in one commit above which they go straight to the data file (<see cref="WriteDirect"/>). It
    /// costs a flush, so small commits only write to the WAL.
    /// </summary>
    internal int DirectPages = 1024;

    /// <summary>
    /// Test hook: called after every step that changes the files, or makes them durable, with the name of the file
    /// that became durable or null.
    /// </summary>
    internal Action<string?>? AfterFileStep;
    internal static readonly string[] FileNames = ["data", "nodes", "rels", "wal"];
    internal byte[] FileImage(int file) => file < 3 ? Spaces[file].FileImage() : _wal!.FileImage();

    internal static byte[] FileImage(Microsoft.Win32.SafeHandles.SafeFileHandle file)
    {
        var image = new byte[RandomAccess.GetLength(file)];
        for (int n = 0, read; n < image.Length && (read = RandomAccess.Read(file, image.AsSpan(n), n)) > 0;) n += read;
        return image;
    }

    /// <summary>
    /// Copies the new pages of a big commit into the data file and makes them durable, instead of writing them to the
    /// WAL now and to the file at the checkpoint. The commit happens later, with a WAL frame that has only the other
    /// pages: until then the new ones are above <c>DataPageHigh</c>, where nobody looks. Pages taken from the free
    /// list are not new: older snapshots may still read them.
    /// <para>
    /// If the commit fails the file is left with garbage above <c>DataPageHigh</c>, perhaps not even durable: whoever
    /// uses those pages next must not rely on their content (<see cref="PreviousImage"/>).
    /// </para>
    /// </summary>
    /// <returns>True when the pages were written: they need no frame and no version.</returns>
    private bool WriteDirect(List<(long Key, nint Ptr)> dirty, long high, (long From, long To) early)
    {
        if (high == 0) return false; // the header itself does not exist yet
        var (from, to) = early;
        var pages = new List<(long Page, nint Ptr)>();
        foreach (var (key, ptr) in dirty)
        {
            if (!IsNew(key, high)) continue;
            pages.Add((key, ptr)); // the data space is 0: its keys are the page numbers
            from = Math.Min(from, key);
            to = Math.Max(to, key + 1);
        }
        if (pages.Count < DirectPages && early.To == 0) return false;
        CopyToData(pages, to);
        AfterFileStep?.Invoke(null);
        WaitEarlyFlush();
        // before the frame, whatever the SyncMode: a power loss could keep the frame and lose the pages
        Spaces[(int)Space.Data].Flush(from, to);
        AfterFileStep?.Invoke("data");
        return true;
    }

    private void CopyToData(List<(long Page, nint Ptr)> pages, long to)
    {
        var data = Spaces[(int)Space.Data];
        data.EnsurePages(to); // safe with active readers: they never reach pages above the header of their snapshot
        const int block = 256;
        Parallel.For(0, (pages.Count + block - 1) / block, b =>
        {
            int end = Math.Min(pages.Count, (b + 1) * block);
            for (int i = b * block; i < end; i++) Pages.Copy((byte*)pages[i].Ptr, data.PagePtr(pages[i].Page));
        });
    }

    /// <summary>
    /// New data pages waiting in the exclusive transaction above which they go to the data file before the commit
    /// (<see cref="WriteEarly"/>).
    /// </summary>
    internal int EarlyPages = 2048;
    private Task _earlyFlush = Task.CompletedTask;
    /// <summary>Test hook: runs in the background before each early flush.</summary>
    internal Action? EarlyFlushStarts;

    /// <summary>
    /// First half of <see cref="WriteDirect"/>, done while the transaction is still running: copies new pages into the
    /// data file, and starts writing them to disk in the background. The transaction can then drop its copies and read
    /// the pages from the file. Only for the exclusive writer: concurrent ones use the same page numbers.
    /// </summary>
    /// <param name="segment">Where the background flush of this transaction has got to.</param>
    public void WriteEarly(List<(long Page, nint Ptr)> pages, long to, ref int segment)
    {
        CopyToData(pages, to);
        AfterFileStep?.Invoke(null);
        if (Spaces[(int)Space.Data].FlushAhead(ref segment, to) is not { } flush) return;
        // one after the other. After an error the others do not run, and the commit fails: the operating system may
        // report it only once
        _earlyFlush = _earlyFlush.ContinueWith(before =>
        {
            before.GetAwaiter().GetResult();
            EarlyFlushStarts?.Invoke();
            flush();
        }, CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);
    }

    private void WaitEarlyFlush()
    {
        var running = _earlyFlush;
        try
        {
            running.GetAwaiter().GetResult();
        }
        finally
        {
            _earlyFlush = Task.CompletedTask;
        }
    }

    /// <summary>True for a data page that no commit has used yet; <paramref name="high"/> is the last committed DataPageHigh.</summary>
    private static bool IsNew(long key, long high) => key >> 56 == (long)Space.Data && key >= high;

    /// <summary>
    /// Image the WAL delta of a page is computed against. For a new page it is a page of zeros, not what the file
    /// contains: it could be garbage that would not be the same after a power loss.
    /// </summary>
    private nint PreviousImage(long key, long high) =>
        IsNew(key, high) ? (nint)Pages.Zero : (nint)Read((Space)(key >> 56), key & PageMask, long.MaxValue);

    private void Publish(long seq, long key, nint ptr)
    {
        var table = _overlay[(int)(key >> 56)];
        long page = key & PageMask;
        var older = table.Get(page);
        if (older is null) _overlayKeys.Add(key);
        table.Set(page, new PageVersion(seq, (byte*)ptr, older));
    }

    /// <summary>
    /// Writes the dirty pages of a transaction to the WAL and publishes them. Caller holds the writer gate.
    /// With SyncMode.Full the commit is not durable (nor visible to snapshots) yet: the caller must call
    /// <see cref="WaitDurable"/> with <see cref="CommittedSeq"/>, preferably after releasing the gate so that
    /// concurrent commits can share the fsync.
    /// </summary>
    /// <param name="dirty">The private pages.</param>
    /// <param name="early">Range of the pages already written by <see cref="WriteEarly"/>, or (long.MaxValue, 0).</param>
    public void Commit(List<(long Key, nint Ptr)> dirty, (long From, long To) early)
    {
        if (dirty.Count == 0) return;
        long seq = _committedSeq + 1;
        long high = ((Header*)Read(Space.Data, 0, long.MaxValue))->DataPageHigh;
        var logged = dirty;
        bool direct = WriteDirect(dirty, high, early);
        if (direct) logged = dirty.FindAll(d => !IsNew(d.Key, high));
        _wal?.Append(seq, logged, key => PreviousImage(key, high));
        AfterFileStep?.Invoke(null);
        if (direct)
        {
            foreach (var (key, ptr) in dirty)
                if (IsNew(key, high)) Pages.Free((byte*)ptr);
        }
        foreach (var (key, ptr) in logged) Publish(seq, key, ptr);
        Interlocked.Add(ref _overlayBytes, (long)logged.Count * Pages.Size);
        Volatile.Write(ref _committedSeq, seq);
        if (!_groupSync) Volatile.Write(ref _visibleSeq, seq);
    }

    /// <summary>
    /// Group commit: returns once commit <paramref name="seq"/> is durable (and visible). The first caller to find
    /// it pending becomes the leader and fsyncs everything written so far; callers arriving meanwhile wait for it,
    /// and the next leader covers all of them with a single fsync.
    /// </summary>
    public void WaitDurable(long seq)
    {
        if (!_groupSync || Volatile.Read(ref _visibleSeq) >= seq) return;
        while (true)
        {
            long target;
            lock (_syncLock)
            {
                while (_syncing && _visibleSeq < seq) Monitor.Wait(_syncLock);
                if (_visibleSeq >= seq) return;
                _syncing = true;
                target = Volatile.Read(ref _committedSeq); // every frame up to here is fully written
            }
            SyncAsLeader(target);
        }
    }

    /// <summary>
    /// <see cref="WaitDurable"/> that does not block a thread while another caller's fsync is running: with many
    /// concurrent committers only the leader's thread is busy (in the fsync itself, which has no asynchronous API).
    /// </summary>
    public ValueTask WaitDurableAsync(long seq) =>
        !_groupSync || Volatile.Read(ref _visibleSeq) >= seq ? ValueTask.CompletedTask : GroupCommit.WaitAsync(this, seq);

    /// <summary>
    /// One step of <see cref="WaitDurableAsync"/>: true when <paramref name="seq"/> is durable; otherwise either
    /// <paramref name="running"/> is the fsync in progress to wait for, or the caller became the leader and must call
    /// <see cref="SyncAsLeader"/> with <paramref name="target"/>.
    /// </summary>
    internal bool DurableStep(long seq, out Task? running, out long target)
    {
        running = null;
        target = 0;
        lock (_syncLock)
        {
            if (_visibleSeq >= seq) return true;
            if (_syncing) running = (_syncDone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            else
            {
                _syncing = true;
                target = Volatile.Read(ref _committedSeq);
            }
        }
        return false;
    }

    /// <summary>Fsyncs the WAL up to <paramref name="target"/> and wakes the waiters (caller set <see cref="_syncing"/>).</summary>
    internal void SyncAsLeader(long target)
    {
        bool synced = false;
        try
        {
            BeforeGroupSync?.Invoke();
            _wal!.Sync();
            AfterFileStep?.Invoke("wal");
            Interlocked.Increment(ref _syncs);
            synced = true;
        }
        finally
        {
            TaskCompletionSource? done;
            lock (_syncLock)
            {
                _syncing = false;
                if (synced && target > _visibleSeq) Volatile.Write(ref _visibleSeq, target);
                Monitor.PulseAll(_syncLock); // after publishing: woken waiters see the new visible seq
                done = _syncDone;
                _syncDone = null;
            }
            done?.SetResult(); // asynchronous waiters (they re-check, and one of them may lead the next fsync)
        }
    }

    /// <summary>Copies the newest page versions into the base image and frees the overlay.
    /// Caller guarantees exclusivity (no readers, no active write transaction).</summary>
    public void MergeOverlay()
    {
        if (_overlayKeys.Count == 0) return;
        if (_groupSync) WaitDurable(CommittedSeq);
        else if (_wal != null)
        {
            _wal.Sync();
            AfterFileStep?.Invoke("wal");
        }
        foreach (var key in _overlayKeys)
        {
            var space = Spaces[(int)(key >> 56)];
            long page = key & PageMask;
            var v = _overlay[(int)(key >> 56)].Get(page)!;
            space.EnsurePages(page + 1);
            Pages.Copy(v.Ptr, space.PagePtr(page));
            for (var x = v; x != null; x = x.Older) Pages.Free(x.Ptr);
        }
        _overlayKeys.Clear();
        foreach (var t in _overlay) t.Clear();
        Volatile.Write(ref _overlayBytes, 0);
    }

    /// <summary>Makes the base image durable and truncates the WAL. Caller excludes writers.</summary>
    public void FlushAndTruncateWal()
    {
        if (_wal is null) return;
        AfterFileStep?.Invoke(null);
        for (int i = 0; i < Spaces.Length; i++)
        {
            Spaces[i].Flush();
            AfterFileStep?.Invoke(FileNames[i]);
        }
        if (_wal.Invalidate()) AfterFileStep?.Invoke("wal");
        _wal.Truncate();
        AfterFileStep?.Invoke("wal");
    }

    private void Recover()
    {
        long last = 0;
        _wal!.Recover(key => (nint)Read((Space)(key >> 56), key & PageMask, long.MaxValue), (seq, pages) =>
        {
            foreach (var (key, ptr) in pages) Publish(seq, key, ptr);
            last = seq;
        });
        _committedSeq = _visibleSeq = last;
        if (_overlayKeys.Count > 0)
        {
            MergeOverlay();
            FlushAndTruncateWal();
        }
    }

    public void Dispose()
    {
        ((IAsyncResult)_earlyFlush).AsyncWaitHandle.WaitOne(); // of a transaction rolled back: its errors do not matter
        foreach (var key in _overlayKeys)
            for (var x = _overlay[(int)(key >> 56)].Get(key & PageMask); x != null; x = x.Older) Pages.Free(x.Ptr);
        _overlayKeys.Clear();
        foreach (var s in Spaces) s.Dispose();
        _wal?.Dispose();
    }
}

/// <summary>
/// Private page copies of a write transaction, with statement savepoints. The exclusive writer reads the latest
/// committed pages; a concurrent (optimistic) writer reads the snapshot it started from.
/// </summary>
internal sealed unsafe class WriteTx
{
    private readonly Pager _pager;
    private readonly long _snapshot;
    private readonly PageTable<nint>[] _dirty = [new(), new(), new()];
    private List<(long Key, nint Ptr)> _dirtyList = new();
    private Dictionary<long, nint>? _spBackup;
    private HashSet<long>? _spCreated;
    // single-entry cache of the last written page
    private long _lastKey = -1;
    private byte* _lastPtr;

    public WriteTx(Pager pager, long snapshot = long.MaxValue)
    {
        _pager = pager;
        _snapshot = snapshot;
        Restart();
    }

    // ------------------------------------------------------------------ early writes

    /// <summary>
    /// Data pages from here on can go to the file before the commit. They did not exist when the statement began (or the
    /// transaction, outside statements): a rollback never needs their previous content.
    /// </summary>
    private long _earlyFrom;
    /// <summary>First data page that no commit uses.</summary>
    private long _newFrom;
    /// <summary>Entries of the dirty list before this one have already been considered.</summary>
    private int _considered;
    private (long From, long To) _early;
    private int _flushSegment;
    /// <summary>Pages modified after they were written: indexes, bitmaps... They stay in memory from then on.</summary>
    private readonly HashSet<long> _hot = new();

    private long NextNewPage => ((Header*)Read(Space.Data, 0))->DataPageHigh;

    private void Restart()
    {
        long high = _snapshot == long.MaxValue ? NextNewPage : 0;
        _newFrom = _earlyFrom = high == 0 ? long.MaxValue : high;
        _considered = 0;
        _early = (long.MaxValue, 0);
        _flushSegment = high == 0 ? 0 : SegmentedSpace.SegmentOf(high);
        _hot.Clear();
    }

    /// <summary>
    /// Moves the new pages to the data file when they are many, so that a big commit finds most of the work done and the
    /// memory stays bounded. No pointer to a page may be in use: the private copies are freed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEarly()
    {
        if (_dirtyList.Count - _considered >= _pager.EarlyPages) WriteEarlySlow();
    }

    private void WriteEarlySlow()
    {
        var pages = new List<(long Page, nint Ptr)>();
        long from = _early.From, to = _early.To;
        for (int i = _considered; i < _dirtyList.Count; i++)
        {
            var (key, ptr) = _dirtyList[i];
            if (!IsEarly(key)) continue;
            pages.Add((key, ptr));
            from = Math.Min(from, key);
            to = Math.Max(to, key + 1);
        }
        if (pages.Count > 0)
        {
            _pager.WriteEarly(pages, to, ref _flushSegment);
            _early = (from, to);
            int kept = _considered;
            for (int i = _considered; i < _dirtyList.Count; i++)
                if (!IsEarly(_dirtyList[i].Key)) _dirtyList[kept++] = _dirtyList[i];
            _dirtyList.RemoveRange(kept, _dirtyList.Count - kept);
            foreach (var (page, ptr) in pages)
            {
                _dirty[(int)Space.Data].Set(page, 0);
                Pages.Free((byte*)ptr);
            }
            _lastKey = -1;
        }
        _considered = _dirtyList.Count;
    }

    // the data space is 0: its keys are the page numbers
    private bool IsEarly(long key) => key >> 56 == (long)Space.Data && key >= _earlyFrom && !_hot.Contains(key);

    public int DirtyCount => _dirtyList.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* Read(Space s, long page)
    {
        nint p = _dirty[(int)s].Get(page);
        return p != 0 ? (byte*)p : _pager.Read(s, page, _snapshot);
    }

    /// <summary>Returns a writable private copy of the page.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* Write(Space s, long page)
    {
        long key = Pager.Key(s, page);
        if (key == _lastKey) return _lastPtr;
        return WriteSlow(s, page, key, false);
    }

    /// <summary>Returns a writable zeroed page (the page is known to be new).</summary>
    public byte* WriteFresh(Space s, long page) => WriteSlow(s, page, Pager.Key(s, page), true);

    private byte* WriteSlow(Space s, long page, long key, bool fresh)
    {
        byte* p = (byte*)_dirty[(int)s].Get(page);
        if (p != null)
        {
            if (_spBackup != null && !_spCreated!.Contains(key) && !_spBackup.ContainsKey(key))
            {
                var b = Pages.Alloc();
                Pages.Copy(p, b);
                _spBackup[key] = (nint)b;
            }
            if (fresh) NativeMemory.Clear(p, Pages.Size);
        }
        else
        {
            p = Pages.Alloc();
            if (!fresh && s == Space.Data && page >= _newFrom) _hot.Add(page); // private again
            if (fresh) NativeMemory.Clear(p, Pages.Size);
            else Pages.Copy(_pager.Read(s, page, _snapshot), p);
            _dirty[(int)s].Set(page, (nint)p);
            _dirtyList.Add((key, (nint)p));
            _spCreated?.Add(key);
        }
        _lastKey = key;
        _lastPtr = p;
        return p;
    }

    // ------------------------------------------------------------------ savepoints (statement atomicity)

    public void BeginSavepoint()
    {
        ReleaseSavepoint();
        // between statements only the whole transaction can be rolled back
        _earlyFrom = _newFrom;
        WriteEarly();
        if (_newFrom != long.MaxValue) _earlyFrom = NextNewPage;
        _spBackup = new Dictionary<long, nint>();
        _spCreated = new HashSet<long>();
        _lastKey = -1;
    }

    public void ReleaseSavepoint()
    {
        if (_spBackup is null) return;
        foreach (var (_, b) in _spBackup) Pages.Free((byte*)b);
        _spBackup = null;
        _spCreated = null;
    }

    public void RollbackToSavepoint()
    {
        if (_spBackup is null) return;
        if (_spCreated!.Count > 0)
        {
            var keep = new List<(long, nint)>(_dirtyList.Count);
            foreach (var (key, p) in _dirtyList)
            {
                if (_spCreated.Contains(key))
                {
                    Pages.Free((byte*)p);
                    _dirty[(int)(key >> 56)].Set(key & 0x00FF_FFFF_FFFF_FFFF, 0);
                }
                else keep.Add((key, p));
            }
            _dirtyList = keep;
            _considered = Math.Min(_considered, keep.Count);
        }
        foreach (var (key, b) in _spBackup)
        {
            Pages.Copy((byte*)b, (byte*)_dirty[(int)(key >> 56)].Get(key & 0x00FF_FFFF_FFFF_FFFF));
            Pages.Free((byte*)b);
        }
        _spBackup = null;
        _spCreated = null;
        _lastKey = -1;
    }

    // ------------------------------------------------------------------ end

    /// <summary>Publishes the pages; the transaction can continue with an empty change set.</summary>
    public void Commit()
    {
        ReleaseSavepoint();
        _pager.Commit(_dirtyList, _early);
        ResetDirty();
        Restart();
    }

    public void Abort()
    {
        ReleaseSavepoint();
        foreach (var (_, p) in _dirtyList) Pages.Free((byte*)p);
        ResetDirty();
    }

    private void ResetDirty()
    {
        _dirtyList = new List<(long, nint)>();
        foreach (var t in _dirty) t.Clear();
        _lastKey = -1;
    }
}
/// <summary>
/// Write-ahead log. One checksummed frame per commit; each page is logged as the byte ranges that differ from
/// its previous committed image (or as a full image when most of it changed). Replaying the deltas in order is
/// idempotent byte by byte, so recovery is correct even if a checkpoint was interrupted half way.
/// </summary>
internal sealed unsafe class Wal : IDisposable
{
    private const uint Magic = 0x344C4157;   // "WAL4": the CRC covers the whole header except itself
    private const uint MagicV3 = 0x334C4157; // "WAL3": still replayed (its CRC did not cover the page count)
    private const int HeaderSize = 24;     // magic, page count, seq, crc, body length
    private const ushort FullPage = 0xFFFF;
    /// <summary>Flag of the number of ranges: they apply to a page of zeros instead of the previous image.</summary>
    private const ushort FromZero = 0x8000;
    private const int MergeGap = 16;
    // positional I/O on a raw handle: frames are appended under the writer gate while a group-commit leader may be
    // fsyncing from another thread, which a FileStream (with its own position and buffer) would not allow
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _file;
    private long _end;
    /// <summary>
    /// SyncMode.Full: committed frames wait here (in memory) for the group-commit leader, which writes all of them
    /// with one write and one fsync. Writers never touch the file while an fsync runs (on Windows a flush blocks
    /// concurrent writes to the file, which would serialize the commits again).
    /// </summary>
    private readonly bool _deferred;
    private BinWriter _pending = new(1 << 16), _flushing = new(1 << 16);
    private readonly object _pendingLock = new();
    private readonly BinWriter _body = new(1 << 16);

    private Wal(Microsoft.Win32.SafeHandles.SafeFileHandle file, SyncMode sync)
    {
        _file = file;
        _deferred = sync == SyncMode.Full;
        _end = RandomAccess.GetLength(file);
    }

    public long Length => Volatile.Read(ref _end);

    /// <summary>Test hook: what the operating system has of the file, flushed or not.</summary>
    internal byte[] FileImage() => Pager.FileImage(_file);

    public static Wal Open(string path, SyncMode sync)
    {
        try
        {
            return new Wal(File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), sync);
        }
        catch (IOException ex)
        {
            throw new GraphQLiteException($"Database '{path}' is locked by another process", ex);
        }
    }

    /// <summary>Appends the delta of every dirty page against its previous committed image (<see cref="Pages.Zero"/> when it has none).</summary>
    public void Append(long seq, List<(long Key, nint Ptr)> pages, Func<long, nint> previous)
    {
        var w = _body;
        w.Reset();
        Span<(int Off, int Len)> segs = stackalloc (int, int)[64];
        foreach (var (key, ptr) in pages)
        {
            var cur = new ReadOnlySpan<byte>((byte*)ptr, Pages.Size);
            nint prev = previous(key);
            var old = new ReadOnlySpan<byte>((byte*)prev, Pages.Size);
            int n = 0, total = 0;
            bool full = false;
            int i = 0;
            while (i < Pages.Size)
            {
                // skip equal blocks quickly (vectorized)
                int blk = Math.Min(64, Pages.Size - i);
                if (cur.Slice(i, blk).SequenceEqual(old.Slice(i, blk))) { i += blk; continue; }
                while (cur[i] == old[i]) i++;
                int start = i, end = i;
                int j = i;
                while (j < Pages.Size)
                {
                    if (cur[j] != old[j]) { end = j + 1; j++; continue; }
                    if (j - end >= MergeGap) break;
                    j++;
                }
                if (n > 0 && start - (segs[n - 1].Off + segs[n - 1].Len) < MergeGap)
                {
                    segs[n - 1].Len = end - segs[n - 1].Off;
                }
                else
                {
                    if (n == segs.Length) { full = true; break; }
                    segs[n++] = (start, end - start);
                }
                total += end - start;
                i = j; // bytes in [end, j) are known to be equal
                if (total > Pages.Size / 2) { full = true; break; }
            }
            w.WriteInt64(key);
            if (full)
            {
                BinaryPrimitivesWriteU16(w, FullPage);
                w.WriteBytes(cur);
                continue;
            }
            BinaryPrimitivesWriteU16(w, (ushort)(prev == (nint)Pages.Zero ? n | FromZero : n));
            for (int k = 0; k < n; k++)
            {
                BinaryPrimitivesWriteU16(w, (ushort)segs[k].Off);
                BinaryPrimitivesWriteU16(w, (ushort)segs[k].Len);
                w.WriteBytes(cur.Slice(segs[k].Off, segs[k].Len));
            }
        }
        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], pages.Count);
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], seq);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], w.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], FrameCrc(header, w.Written, Magic));
        if (_deferred)
        {
            // written and fsync'ed by the group commit (Sync, called by Pager.WaitDurable outside the writer gate)
            lock (_pendingLock)
            {
                _pending.WriteBytes(header);
                _pending.WriteBytes(w.Written);
            }
            if (w.Length > 1 << 22) _body.Reset();
            return;
        }
        // written straight to the OS: survives a process crash
        long pos = _end;
        try
        {
            RandomAccess.Write(_file, header, pos);
            RandomAccess.Write(_file, w.Written, pos + HeaderSize);
        }
        catch
        {
            try { RandomAccess.SetLength(_file, pos); } catch { }
            throw;
        }
        Volatile.Write(ref _end, pos + HeaderSize + w.Length);
        if (w.Length > 1 << 22) _body.Reset();
    }

    /// <summary>CRC32C of a frame: header fields after the magic (except the CRC itself) and body.</summary>
    private static uint FrameCrc(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body, uint magic)
    {
        uint crc = magic == MagicV3
            ? CrcStream.Update(0xFFFFFFFFu, header.Slice(8, 8))
            : CrcStream.Update(0xFFFFFFFFu, header.Slice(4, 12));
        crc = CrcStream.Update(crc, header.Slice(20, 4));
        return ~CrcStream.Update(crc, body);
    }

    private static void BinaryPrimitivesWriteU16(BinWriter w, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(w.Reserve(2), v);

    /// <summary>Replays valid frames; <paramref name="current"/> returns the latest image of a page (recovered so far or base).</summary>
    public void Recover(Func<long, nint> current, Action<long, List<(long Key, nint Ptr)>> apply)
    {
        long good = 0, len = RandomAccess.GetLength(_file);
        Span<byte> header = stackalloc byte[HeaderSize];
        byte[] body = [];
        while (good + HeaderSize <= len)
        {
            if (RandomAccess.Read(_file, header, good) != HeaderSize) break;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (magic != Magic && magic != MagicV3) break;
            int count = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            long seq = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
            int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
            if (count <= 0 || bodyLen < 0 || good + HeaderSize + bodyLen > len) break;
            if (body.Length < bodyLen) body = new byte[bodyLen];
            if (RandomAccess.Read(_file, body.AsSpan(0, bodyLen), good + HeaderSize) != bodyLen) break;
            if (FrameCrc(header, body.AsSpan(0, bodyLen), magic) != crc) break;
            if (!Validate(body.AsSpan(0, bodyLen), count)) break; // inconsistent frame: treated as a torn tail
            var pages = new List<(long, nint)>(count);
            int p = 0;
            for (int i = 0; i < count; i++)
            {
                long key = BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(p));
                ushort n = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(p + 8));
                p += 10;
                var img = Pages.Alloc();
                var dst = new Span<byte>(img, Pages.Size);
                if (n == FullPage)
                {
                    body.AsSpan(p, Pages.Size).CopyTo(dst);
                    p += Pages.Size;
                }
                else
                {
                    Pages.Copy((n & FromZero) != 0 ? Pages.Zero : (byte*)current(key), img);
                    n &= FromZero - 1;
                    for (int k = 0; k < n; k++)
                    {
                        int off = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(p));
                        int l = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(p + 2));
                        body.AsSpan(p + 4, l).CopyTo(dst[off..]);
                        p += 4 + l;
                    }
                }
                pages.Add((key, (nint)img));
            }
            apply(seq, pages);
            good += HeaderSize + bodyLen;
        }
        if (good != len)
        {
            RandomAccess.SetLength(_file, good);
            RandomAccess.FlushToDisk(_file);
        }
        _end = good;
    }

    /// <summary>Checks that a frame body holds exactly <paramref name="count"/> well-formed page records.</summary>
    private static bool Validate(ReadOnlySpan<byte> body, int count)
    {
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            if (body.Length - p < 10) return false;
            long key = BinaryPrimitives.ReadInt64LittleEndian(body[p..]);
            ushort n = BinaryPrimitives.ReadUInt16LittleEndian(body[(p + 8)..]);
            p += 10;
            if (key < 0 || (key >> 56) > (long)Space.Rels) return false;
            if (n == FullPage)
            {
                if (body.Length - p < Pages.Size) return false;
                p += Pages.Size;
                continue;
            }
            n &= FromZero - 1;
            for (int k = 0; k < n; k++)
            {
                if (body.Length - p < 4) return false;
                int off = BinaryPrimitives.ReadUInt16LittleEndian(body[p..]);
                int l = BinaryPrimitives.ReadUInt16LittleEndian(body[(p + 2)..]);
                p += 4;
                if (off + l > Pages.Size || body.Length - p < l) return false;
                p += l;
            }
        }
        return p == body.Length;
    }

    /// <summary>Makes every appended frame durable. Not reentrant: callers serialize it (group-commit leader).</summary>
    public void Sync()
    {
        if (_deferred)
        {
            lock (_pendingLock) (_pending, _flushing) = (_flushing, _pending);
            var batch = _flushing;
            if (batch.Length > 0)
            {
                long pos = _end;
                try
                {
                    RandomAccess.Write(_file, batch.Written, pos);
                }
                catch
                {
                    try { RandomAccess.SetLength(_file, pos); } catch { }
                    throw;
                }
                Volatile.Write(ref _end, pos + batch.Length);
                batch.Reset();
            }
        }
        if (Volatile.Read(ref _end) > 0) RandomAccess.FlushToDisk(_file);
    }

    /// <summary>
    /// Makes the frames unreadable, durably, by erasing the header of the first one. Must precede <see cref="Truncate"/>:
    /// if a power loss left only some of the frames, the first ones would be replayed over the newer pages of the
    /// checkpoint. False when there are none.
    /// </summary>
    public bool Invalidate()
    {
        if (RandomAccess.GetLength(_file) == 0) return false;
        Span<byte> zeros = stackalloc byte[HeaderSize]; // in one sector: written completely or not at all
        zeros.Clear();
        RandomAccess.Write(_file, zeros, 0);
        RandomAccess.FlushToDisk(_file);
        return true;
    }

    public void Truncate()
    {
        RandomAccess.SetLength(_file, 0);
        Volatile.Write(ref _end, 0);
        RandomAccess.FlushToDisk(_file);
    }

    public void Dispose() => _file.Dispose();
}