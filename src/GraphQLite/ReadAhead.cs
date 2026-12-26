using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace GraphQLite;

/// <summary>Sources for a streamed parameter (<c>UNWIND $rows AS r</c>) that are read on another thread.</summary>
public static class ReadAheadExtensions
{
    // The buffer is small on purpose: rows waiting in a long queue outlive gen0 and the GC has to copy them (16k wide
    // rows made an import twice as slow), while a few blocks are enough to keep both threads busy.
    private const int BlockSize = 64;
    /// <summary>Also limits how many blocks are converted at the same time: with more the GC pauses cancel the gain.</summary>
    private const int Blocks = 4;

    /// <summary>
    /// Reads the elements on a dedicated thread, and converts them on the thread pool, while the query consumes the
    /// previous ones. Worth it for imports of wide rows, or when producing a row costs something (parsing a file,
    /// reading from another database). Pass the result to
    /// <see cref="GraphDatabase.ExecuteAsync"/>; for a synchronous method, which blocks its thread while it waits, add
    /// <c>ToBlockingEnumerable()</c>.
    /// </summary>
    /// <remarks>
    /// The source starts with the query and is stopped and disposed before the query ends, even when it fails or does
    /// not need all the elements; some more elements than needed may be read. An exception of the source reaches the
    /// query after the elements that precede it. The source must not use the transaction of the query.
    /// <para>
    /// The elements are converted while the source goes on: it must return a new object for each of them, and not change
    /// it (nor the lists and maps inside it) afterwards. Filling the same dictionary again for every row would store
    /// wrong data without any error; without ReadAhead it is allowed.
    /// </para>
    /// </remarks>
    public static IAsyncEnumerable<Value> ReadAhead<T>(this IEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Consume<T>((writer, stop) =>
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() =>
            {
                Produce(source, writer, stop);
                done.SetResult();
            }) { IsBackground = true, Name = "GraphQLite read-ahead" }.Start();
            return done.Task;
        });
    }

    /// <summary>
    /// Reads the elements, and converts them, on the thread pool while the query consumes the previous ones. The elements that
    /// are ready are handed over whenever the source has to wait. The source receives a token that is cancelled with
    /// the one of the query, and when the query ends.
    /// </summary>
    /// <remarks><inheritdoc cref="ReadAhead{T}(IEnumerable{T})" path="/remarks"/></remarks>
    public static IAsyncEnumerable<Value> ReadAhead<T>(this IAsyncEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Consume<T>((writer, stop) => Task.Run(() => ProduceAsync(source, writer, stop), CancellationToken.None));
    }

    private static async IAsyncEnumerable<Value> Consume<T>(
        Func<ChannelWriter<Block<T>>, CancellationToken, Task> start, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var channel = Channel.CreateBounded<Block<T>>(new BoundedChannelOptions(Blocks) { SingleReader = true, SingleWriter = true });
        var producer = start(channel.Writer, stop.Token);
        try
        {
            // not cancelled: the producer is, and completes the channel with the error
            await foreach (var block in channel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                block.Execute(); // nobody took it yet: do not depend on the pool
                await block.Done.ConfigureAwait(false);
                for (int i = 0; i < block.Converted; i++) yield return block.Values[i];
                block.Error?.Throw();
            }
        }
        finally
        {
            // the source must not be in use when the query returns: the caller may be about to close what it reads
            stop.Cancel();
            await producer.ConfigureAwait(false);
            // the elements belong to the caller too
            while (channel.Reader.TryRead(out var block))
            {
                if (!block.TryTake()) await block.Done.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Elements converted together, by the first thread that takes them.</summary>
    private sealed class Block<T>(T[] items, int count) : IThreadPoolWorkItem
    {
        private readonly T[] _items = items;
        private readonly int _count = count;
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _taken;

        public Task Done => _done.Task;
        public Value[] Values = [];
        /// <summary>Number of valid <see cref="Values"/>: those before the <see cref="Error"/>, if any.</summary>
        public int Converted;
        public ExceptionDispatchInfo? Error;

        public bool TryTake() => Interlocked.Exchange(ref _taken, 1) == 0;

        /// <summary>Does nothing if another thread took the block. Never throws.</summary>
        public void Execute()
        {
            if (!TryTake()) return;
            try
            {
                Values = new Value[_count];
                for (; Converted < _count; Converted++) Values[Converted] = Value.FromObject(_items[Converted]);
            }
            catch (Exception e)
            {
                Error = ExceptionDispatchInfo.Capture(e);
            }
            _done.SetResult();
        }
    }

    /// <summary>Queues a block, then lets the pool convert it: one that could not be queued must not be read.</summary>
    private static async ValueTask Send<T>(ChannelWriter<Block<T>> writer, T[] items, int count, CancellationToken stop)
    {
        var block = new Block<T>(items, count);
        await writer.WriteAsync(block, stop).ConfigureAwait(false);
        ThreadPool.UnsafeQueueUserWorkItem(block, preferLocal: false);
    }

    /// <summary>Never throws: errors go through the channel.</summary>
    private static void Produce<T>(IEnumerable<T> source, ChannelWriter<Block<T>> writer, CancellationToken stop)
    {
        Exception? error = null;
        var block = new T[BlockSize];
        int count = 0;
        try
        {
            foreach (var item in source)
            {
                block[count++] = item;
                if (count == BlockSize)
                {
                    Send(writer, block, count, stop).AsTask().GetAwaiter().GetResult();
                    block = new T[BlockSize];
                    count = 0;
                }
                stop.ThrowIfCancellationRequested();
            }
        }
        catch (Exception e)
        {
            error = e;
        }
        try
        {
            if (count > 0) Send(writer, block, count, stop).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException e)
        {
            error ??= e; // the missing rows must not look like the end of the source
        }
        writer.Complete(error);
    }

    /// <inheritdoc cref="Produce"/>
    private static async Task ProduceAsync<T>(IAsyncEnumerable<T> source, ChannelWriter<Block<T>> writer, CancellationToken stop)
    {
        Exception? error = null;
        var block = new T[BlockSize];
        int count = 0;
        try
        {
            await using var items = source.GetAsyncEnumerator(stop);
            while (true)
            {
                var next = items.MoveNextAsync();
                if (count == BlockSize || count > 0 && !next.IsCompleted)
                {
                    try
                    {
                        await Send(writer, block, count, stop);
                    }
                    catch
                    {
                        // an enumerator cannot be disposed while it is moving; the first error is the one to report
                        try { await next; } catch { }
                        throw;
                    }
                    block = new T[BlockSize];
                    count = 0;
                }
                if (!await next) break;
                block[count++] = items.Current;
                stop.ThrowIfCancellationRequested();
            }
        }
        catch (Exception e)
        {
            error = e;
        }
        try
        {
            if (count > 0) await Send(writer, block, count, stop);
        }
        catch (OperationCanceledException e)
        {
            error ??= e;
        }
        writer.Complete(error);
    }
}
