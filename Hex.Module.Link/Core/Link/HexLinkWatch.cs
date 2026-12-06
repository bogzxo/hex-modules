namespace Hex.Core;

/// <summary>
/// The files a link's other end has open, looked at every second (their length and when they were last written, the
/// hash only when one of those moved), each that changed told by its wire path and new hash (null when it went).
/// Polling a handful of files is cheaper and steadier than a FileSystemWatcher per file across three platforms.
/// </summary>
internal sealed class HexLinkWatch : IDisposable
{
    /// <summary>The most files one link may watch.</summary>
    public const int MOST = 64;

    private readonly Dictionary<string, Watched> watched = new(StringComparer.Ordinal);
    private readonly Lock addRemove = new();
    private readonly Action<string, string?> changed;
    private readonly Func<string, string, (bool Held, string? Hash)>? projection;
    private readonly TimeSpan period;
    private readonly Timer timer;
    private int looking;
    private int lookingThread;
    private bool disposed;

    private sealed class Watched(string full)
    {
        public string Full { get; } = full;
        public long Length { get; set; } = -1;
        public long Written { get; set; }
        public string? Hash { get; set; }
        public bool WasHeld { get; set; }
    }

    public HexLinkWatch(Action<string, string?> changed, TimeSpan? every = null,
        Func<string, string, (bool Held, string? Hash)>? projection = null)
    {
        this.changed = changed;
        this.projection = projection;
        period = every ?? TimeSpan.FromSeconds(1);
        timer = new Timer(_ => Look(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>A file watched from now, its hash as it is, false past the most.</summary>
    public bool Add(string wire, string full, out string? hash)
    {
        if (Volatile.Read(ref disposed))
        {
            hash = null;
            return false;
        }

        var file = new Watched(full);
        var published = projection?.Invoke(wire, file.Full) ?? default;
        file.WasHeld = published.Held;
        if (!published.Held)
            Stamp(file);
        hash = file.Hash = published.Held ? published.Hash : HexLinkFiles.HashOf(full);

        lock (addRemove)
        {
            lock (watched)
            {
                if (disposed || (!watched.ContainsKey(wire) && watched.Count >= MOST))
                    return false;
                bool arm = watched.Count == 0;
                watched[wire] = file;
                if (arm)
                    timer.Change(period, period);
                return true;
            }
        }
    }

    public void Remove(string wire)
    {
        lock (addRemove)
        {
            lock (watched)
            {
                if (disposed)
                    return;
                if (watched.Remove(wire) && watched.Count == 0)
                    timer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
    }

    public int Count
    {
        get
        {
            lock (watched)
                return watched.Count;
        }
    }

    // Whether a file's length or time moved since it was last looked at, and they're kept for next time
    private static bool Stamp(Watched file)
    {
        var info = new FileInfo(file.Full);
        long length = info.Exists ? info.Length : -1, written = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
        bool moved = length != file.Length || written != file.Written;
        file.Length = length;
        file.Written = written;
        return moved;
    }

    // Every period, off any thread, one look at a time
    private void Look()
    {
        if (Volatile.Read(ref disposed) || Interlocked.Exchange(ref looking, 1) != 0)
            return;
        Volatile.Write(ref lookingThread, Environment.CurrentManagedThreadId);
        try
        {
            KeyValuePair<string, Watched>[] all;
            lock (watched)
            {
                if (disposed || watched.Count == 0)
                    return;
                all = [.. watched];
            }
            foreach (var (wire, file) in all)
            {
                try
                {
                    if (Volatile.Read(ref disposed))
                        return;
                    var published = projection?.Invoke(wire, file.Full) ?? default;
                    bool wasHeld = file.WasHeld;
                    file.WasHeld = published.Held;
                    if (!published.Held && !Stamp(file) && !wasHeld)
                        continue;
                    string? hash = published.Held ? published.Hash : HexLinkFiles.HashOf(file.Full);
                    if (hash == file.Hash)
                        continue;
                    lock (watched)
                    {
                        if (disposed || !watched.TryGetValue(wire, out Watched? current) || !ReferenceEquals(current, file))
                            continue;
                        file.Hash = hash;
                    }
                    changed(wire, hash);
                }
                catch (Exception)
                {
                    // A file that can't be looked at now is looked at again next time
                }
            }
        }
        finally
        {
            lock (watched)
            {
                Volatile.Write(ref lookingThread, 0);
                Volatile.Write(ref looking, 0);
                Monitor.PulseAll(watched);
            }
        }
    }

    public void Dispose()
    {
        lock (watched)
        {
            if (disposed)
                return;
            disposed = true;
            watched.Clear();
            timer.Dispose();
            while (Volatile.Read(ref looking) != 0 && Volatile.Read(ref lookingThread) != Environment.CurrentManagedThreadId)
                Monitor.Wait(watched);
        }
    }
}
