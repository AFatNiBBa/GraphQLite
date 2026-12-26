namespace GraphQLite.Storage;

/// <summary>
/// Copies the snapshot of a read transaction into a new database directory, while others keep writing: the pages of a
/// snapshot never change, in the overlay or in the files (a checkpoint waits for the readers, and what big commits
/// write straight to the data file is above the <c>DataPageHigh</c> of the snapshot). The copy needs no WAL.
/// </summary>
internal static unsafe class Backup
{
    private const int BlockPages = 256; // 2 MB

    /// <summary>
    /// Added to the name of the directory until the copy is complete and durable: an interrupted backup can never be
    /// mistaken for a good one.
    /// </summary>
    public const string Partial = ".partial";

    /// <param name="afterBlock">Test hook: runs after each block is copied.</param>
    /// <returns>Size of the copy in bytes.</returns>
    public static long Write(StoreTx tx, string directory, CancellationToken ct, Action? afterBlock = null, int blockPages = BlockPages)
    {
        if (tx.IsWriter) throw new GraphQLiteException("A backup needs a read-only transaction");
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        ThrowIfUsed(target);
        var temp = target + Partial;
        Directory.CreateDirectory(temp);
        var h = tx.H;
        (Space Space, long Pages)[] spaces =
        [
            (Space.Data, h->DataPageHigh),
            (Space.Nodes, (h->NodeHigh + NodeRec.PerPage - 1) / NodeRec.PerPage),
            (Space.Rels, (h->RelHigh + RelRec.PerPage - 1) / RelRec.PerPage),
        ];
        var files = new List<FileStream>();
        bool owned = false;
        try
        {
            // all at once: when another backup is writing here this fails, and leaves its files alone
            foreach (var (space, _) in spaces)
            {
                files.Add(new FileStream(Path.Combine(temp, Pager.FileNames[(int)space]), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 0));
                owned = true;
            }
            File.Delete(Path.Combine(temp, "wal"));
            long total = 0;
            for (int i = 0; i < spaces.Length; i++)
            {
                files[i].SetLength(0); // what an interrupted backup left
                Copy(tx, spaces[i].Space, spaces[i].Pages, files[i], ct, afterBlock, blockPages);
                files[i].Flush(flushToDisk: true);
                total += spaces[i].Pages * Pages.Size;
            }
            foreach (var f in files) f.Dispose();
            ThrowIfUsed(target);
            if (Directory.Exists(target)) Directory.Delete(target);
            Directory.Move(temp, target);
            return total;
        }
        catch
        {
            foreach (var f in files) f.Dispose();
            if (owned)
            {
                try
                {
                    foreach (var f in files) File.Delete(f.Name);
                    Directory.Delete(temp);
                }
                catch
                {
                    // the next backup with this name starts from here
                }
            }
            throw;
        }
    }

    private static void ThrowIfUsed(string target)
    {
        if (File.Exists(target) || Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new GraphQLiteException($"'{target}' already exists: a backup needs a new directory");
    }

    private static void Copy(StoreTx tx, Space space, long pages, FileStream file, CancellationToken ct, Action? afterBlock, int blockPages)
    {
        var buffer = GC.AllocateUninitializedArray<byte>((int)Math.Min(blockPages, Math.Max(1, pages)) * Pages.Size);
        for (long at = 0; at < pages; at += blockPages)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(blockPages, pages - at);
            for (int i = 0; i < count; i++)
                new ReadOnlySpan<byte>(tx.Page(space, at + i), Pages.Size).CopyTo(buffer.AsSpan(i * Pages.Size));
            file.Write(buffer, 0, count * Pages.Size);
            afterBlock?.Invoke();
        }
    }
}
