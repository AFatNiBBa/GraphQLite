using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace GraphQLite;

/// <summary>Sources for a streamed parameter (<c>UNWIND $rows AS r</c>) that are read on another thread.</summary>
public static class ReadAheadExtensions
{
    // The buffer is small on purpose: rows waiting in a long queue outlive gen0 and the GC has to copy them (16k wide
    // rows made an import twice as slow), while a few blocks are enough to keep both threads busy.
    private const int BlockSize = 64;
    private const int Blocks = 4;

    /// <summary>
    /// Reads and converts the elements on a dedicated thread while the query consumes the previous ones. Worth it when
    /// producing a row costs something (parsing a file, reading from another database). Pass the result to
    /// <see cref="GraphDatabase.ExecuteAsync"/>; for a synchronous method, which blocks its thread while it waits, add
    /// <c>ToBlockingEnumerable()</c>.
    /// </summary>
    /// <remarks>
    /// The source starts with the query and is stopped and disposed before the query ends, even when it fails or does
    /// not need all the elements; some more elements than needed may be read. An exception of the source reaches the
    /// query after the elements that precede it. Elements are converted (copied) as soon as they are produced, so the
    /// source can fill the same dictionary again for every row. The source must not use the transaction of the query.
    /// </remarks>
    public static IAsyncEnumerable<Value> ReadAhead<T>(this IEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Consume((writer, stop) =>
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
    /// Reads and converts the elements on the thread pool while the query consumes the previous ones. The elements that
    /// are ready are handed over whenever the source has to wait. The source receives a token that is cancelled with
    /// the one of the query, and when the query ends.
    /// </summary>
    /// <remarks><inheritdoc cref="ReadAhead{T}(IEnumerable{T})" path="/remarks"/></remarks>
    public static IAsyncEnumerable<Value> ReadAhead<T>(this IAsyncEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Consume((writer, stop) => Task.Run(() => ProduceAsync(source, writer, stop), CancellationToken.None));
    }

    private static async IAsyncEnumerable<Value> Consume(
        Func<ChannelWriter<ArraySegment<Value>>, CancellationToken, Task> start, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var channel = Channel.CreateBounded<ArraySegment<Value>>(new BoundedChannelOptions(Blocks) { SingleReader = true, SingleWriter = true });
        var producer = start(channel.Writer, stop.Token);
        try
        {
            // not cancelled: the producer is, and completes the channel with the error
            await foreach (var block in channel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                foreach (var value in block) yield return value;
            }
        }
        finally
        {
            // the source must not be in use when the query returns: the caller may be about to close what it reads
            stop.Cancel();
            await producer.ConfigureAwait(false);
        }
    }

    /// <summary>Never throws: errors go through the channel.</summary>
    private static void Produce<T>(IEnumerable<T> source, ChannelWriter<ArraySegment<Value>> writer, CancellationToken stop)
    {
        Exception? error = null;
        var block = new Value[BlockSize];
        int count = 0;
        try
        {
            foreach (var item in source)
            {
                block[count++] = Value.FromObject(item);
                if (count == BlockSize)
                {
                    writer.WriteAsync(block, stop).AsTask().GetAwaiter().GetResult();
                    block = new Value[BlockSize];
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
            if (count > 0) writer.WriteAsync(new(block, 0, count), stop).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException e)
        {
            error ??= e; // the missing rows must not look like the end of the source
        }
        writer.Complete(error);
    }

    /// <inheritdoc cref="Produce"/>
    private static async Task ProduceAsync<T>(IAsyncEnumerable<T> source, ChannelWriter<ArraySegment<Value>> writer, CancellationToken stop)
    {
        Exception? error = null;
        var block = new Value[BlockSize];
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
                        await writer.WriteAsync(new(block, 0, count), stop);
                    }
                    catch
                    {
                        // an enumerator cannot be disposed while it is moving; the first error is the one to report
                        try { await next; } catch { }
                        throw;
                    }
                    block = new Value[BlockSize];
                    count = 0;
                }
                if (!await next) break;
                block[count++] = Value.FromObject(items.Current);
                stop.ThrowIfCancellationRequested();
            }
        }
        catch (Exception e)
        {
            error = e;
        }
        try
        {
            if (count > 0) await writer.WriteAsync(new(block, 0, count), stop);
        }
        catch (OperationCanceledException e)
        {
            error ??= e;
        }
        writer.Complete(error);
    }
}
