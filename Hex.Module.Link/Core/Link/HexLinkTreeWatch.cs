namespace Hex.Core;

/// <summary>
/// A workspace folder's tree watched for the working-tree sync: what changed in it said in batches, a short while
/// (<see cref="Quiet"/>) after the last change, only for files the tree carries, and only when a file's hash really
/// moved. A FileSystemWatcher says where to look; a slow look over the whole tree (<see cref="Rescan"/>) catches what
/// it dropped, which watchers do when a lot changes at once.
/// </summary>
internal sealed class HexLinkTreeWatch : IDisposable
{
    // The most changes a batch says, the rest in the next
    public const int MOST_BATCH = 1000;

    private readonly HexLinkTree tree;
    private readonly Action<IReadOnlyList<HexLinkTreeChange>> changed;
    private readonly FileSystemWatcher? watcher;
    private readonly Timer quiet, rescan;
    private readonly SemaphoreSlim looking = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationToken stopped;
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> unseen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> caseMoves = new(StringComparer.Ordinal);
    private Dictionary<string, (string? Hash, bool? Executable, bool Unavailable)> known = new(StringComparer.Ordinal);
    private HashSet<string> projectedHolds = new(PlatformPaths.Comparer);
    private bool everything, seeded, disposed, verifyOnScan;
    private int activeLooks = 1;
    // Every file hashed again from its bytes (what the stat-keyed hash cache can't see): a watcher that says nothing was dropped
    // makes that a rare check, one without it keeps the five minutes
    private TimeSpan VerifyEvery => watcher is null ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(30);
    private long verifyAt = Environment.TickCount64 + (long)TimeSpan.FromMinutes(5).TotalMilliseconds;

    /// <summary>How long after the last change a batch goes, 150 ms.</summary>
    public TimeSpan Quiet { get; }

    /// <summary>How often the whole tree is looked over in case the watcher dropped something, 15 seconds.</summary>
    public TimeSpan Rescan { get; }

    /// <summary>Collects events immediately, then reports changes from the snapshot passed to Seed.</summary>
    public HexLinkTreeWatch(HexLinkTree tree, Action<IReadOnlyList<HexLinkTreeChange>> changed, TimeSpan? quietFor = null, TimeSpan? rescanEvery = null)
    {
        this.tree = tree;
        this.changed = changed;
        realRoot = new Lazy<string?>(() => HexLinkTree.RealPath(tree.Root) is { } real && !PlatformPaths.Same(real, tree.Root) ? real : null);
        stopped = stopping.Token;
        Quiet = quietFor ?? TimeSpan.FromMilliseconds(150);
        Rescan = rescanEvery ?? TimeSpan.FromSeconds(15);
        quiet = new Timer(_ => _ = Look(), null, Timeout.Infinite, Timeout.Infinite);
        rescan = new Timer(_ =>
        {
            lock (pending)
            {
                if (disposed)
                    return;
                everything = true;
            }
            _ = Look();
        }, null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            watcher = new FileSystemWatcher(tree.Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
                InternalBufferSize = 64 * 1024
            };
            watcher.Changed += (_, e) => Moved(e.FullPath, contentOnly: true);
            watcher.Created += (_, e) => Moved(e.FullPath);
            watcher.Deleted += (_, e) => Moved(e.FullPath);
            watcher.Renamed += (_, e) => Renamed(e.OldFullPath, e.FullPath);
            // Events dropped, the whole tree looked over instead
            watcher.Error += (_, _) =>
            {
                lock (pending)
                {
                    if (disposed)
                        return;
                    everything = verifyOnScan = true;
                }
                Poke();
            };
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            // No watcher here (too many already on Linux), the slow look alone
            watcher?.Dispose();
            watcher = null;
        }

        if (tree.Holds is not null)
            tree.Holds.Changed += HoldsChanged;
    }

    /// <summary>
    /// A file written here by the sync, not by a person. What the watcher last saw of it is let go of, so the next look
    /// says what it is then. Left alone, a change made in the moments after (a git checkout putting back what the file was
    /// when the watch started, the two events coalesced by the system) was the hash the watcher already had and went
    /// unsaid, though the sync's own base was now another one.
    /// </summary>
    public void Unsee(string wire)
    {
        lock (pending)
        {
            known.Remove(wire);
            unseen.Add(wire);
        }
    }

    private void HoldsChanged()
    {
        lock (pending)
        {
            if (disposed)
                return;
            everything = true;
        }
        Poke();
    }

    public void Seed(HexLinkManifest from)
    {
        lock (pending)
        {
            if (disposed)
                return;
            foreach (HexLinkTreeFile file in from.Files)
                known[file.Path] = (file.Hash, file.Executable, file.Unavailable);
            projectedHolds = new(from.HeldPaths ?? [], PlatformPaths.Comparer);
            seeded = true;
            TimeSpan interval = watcher is not null && Rescan >= TimeSpan.FromSeconds(15) ? Rescan * 8 : Rescan;
            rescan.Change(interval, interval);
            if (watcher is null)
                everything = true;
            if (pending.Count > 0 || everything)
                Poke();
        }
    }

    private void Renamed(string oldFull, string newFull)
    {
        if (HexLinkTree.OnlyCase(oldFull, newFull))
        {
            string before = RelativeOf(oldFull), after = RelativeOf(newFull);
            lock (pending)
            {
                if (disposed)
                    return;
                if (caseMoves.Remove(before, out string? first))
                    before = first;
                if (before != after)
                    caseMoves[after] = before;
            }
        }

        Moved(oldFull);
        Moved(newFull);
    }

    // The root with its links resolved, which is how a watcher may spell what it reports (macOS's temp folder, /var, is
    // /private/var to FSEvents), null when it is spelled the same
    private readonly Lazy<string?> realRoot;

    /// <summary>A reported path as a path inside the tree: relative to the root as it's spelled, or as its links resolve.</summary>
    private string RelativeOf(string full)
    {
        string relative = HexLinkTree.RelativeTo(tree.Root, full);
        if (relative.StartsWith("..", StringComparison.Ordinal) && realRoot.Value is { } real)
        {
            string through = HexLinkTree.RelativeTo(real, full);
            if (!through.StartsWith("..", StringComparison.Ordinal))
                return through;
        }

        return relative;
    }

    // Something under the folder moved, looked at once it's been quiet a moment
    private void Moved(string full, bool contentOnly = false)
    {
        string relative = RelativeOf(full);
        if (relative.StartsWith("..", StringComparison.Ordinal) || HexLinkTree.SyncArtifact(relative) ||
            HexLinkTree.HasGitSegment(relative))
            return;
        bool rulesChanged = HexLinkIgnore.IsRulesFile(relative);
        if (rulesChanged)
            tree.LinkIgnore.Invalidate();
        if (relative.EndsWith(".gitignore", StringComparison.Ordinal))
            tree.ForgetIgnoreAnswers();
        bool folder = Directory.Exists(full);
        // A folder only changed (its entries written, its time touched): each entry brings an event of its own, and
        // a dropped one an Error and a whole look. Looking the whole tree over for it made a checkout of many files
        // in one folder rescan the workspace.
        if (folder && contentOnly)
            return;
        lock (pending)
        {
            if (disposed)
                return;
            // A folder made, renamed or deleted takes its files with it, the whole tree looked over
            if (rulesChanged)
            {
                everything = true;
                pending.Add(relative);
            }
            else if (tree.ExcludesSystemPath(relative) || folder || pending.Count > 10_000)
                everything = true;
            else
                pending.Add(relative);
        }

        tree.InvalidateSnapshot();
        Poke();
    }

    private void Poke()
    {
        lock (pending)
        {
            if (seeded && !disposed)
                quiet.Change(Quiet, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Everything changed so far looked at and said now, the tree looked over whole so nothing a watcher hasn't told
    /// yet is missed, and done when it's been said: what sync/flush answers after.
    /// </summary>
    public Task Flush(CancellationToken cancel = default)
    {
        if (cancel.IsCancellationRequested)
            return Task.FromCanceled(cancel);
        lock (pending)
        {
            if (disposed)
                return Task.FromCanceled(new CancellationToken(true));
            everything = true;
        }
        return Look(throwOnFailure: true, cancel);
    }

    private bool TryEnterLook()
    {
        while (true)
        {
            int current = Volatile.Read(ref activeLooks);
            if (current <= 0)
                return false;
            if (Interlocked.CompareExchange(ref activeLooks, current + 1, current) == current)
                return true;
        }
    }

    private void ReleaseWatchRef()
    {
        if (Interlocked.Decrement(ref activeLooks) == 0)
        {
            looking.Dispose();
            stopping.Dispose();
        }
    }

    // What's pending looked at, one look at a time, and what really changed said
    private async Task Look(bool throwOnFailure = false, CancellationToken cancel = default)
    {
        if (!TryEnterLook())
        {
            if (throwOnFailure)
                throw new OperationCanceledException(cancel);
            return;
        }

        using var timing = HexLinkSyncTiming.Measure("watch.look-and-hash");
        HexLinkPublicationFence.Lease? lease = null;
        bool acquiredLooking = false;
        CancellationTokenSource? linked = null;
        try
        {
            CancellationToken waitToken = stopped;
            if (cancel.CanBeCanceled)
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, stopped);
                waitToken = linked.Token;
            }

            await looking.WaitAsync(waitToken);
            acquiredLooking = true;
            lease = await HexLinkPublicationFence.ForRoot(tree.Root).EnterLive(waitToken);
            string[] paths;
            bool whole, verify;
            KeyValuePair<string, string>[] renames;
            Dictionary<string, (string? Hash, bool? Executable, bool Unavailable)> then;
            lock (pending)
            {
                if (!seeded || disposed)
                    return;
                paths = [.. pending];
                pending.Clear();
                renames = [.. caseMoves];
                caseMoves.Clear();
                unseen.Clear();
                verify = verifyOnScan || Environment.TickCount64 >= verifyAt;
                // A burst creates many directories. Keep processing its file events and coalesce the recursive
                // checks until the burst pauses. An explicit flush, watcher error or verification still scans now.
                bool defer = everything && !verify && !throwOnFailure && tree.DelayDirectoryRescan;
                whole = everything && !defer;
                everything = defer;
                verifyOnScan = false;
                if (defer)
                    quiet.Change(TimeSpan.FromMilliseconds(500), Timeout.InfiniteTimeSpan);
                then = new Dictionary<string, (string? Hash, bool? Executable, bool Unavailable)>(known, StringComparer.Ordinal);
            }

            foreach (string path in paths)
                tree.ForgetHash(path);
            string prefix = tree.Folder.Name + "/";
            var changes = new List<HexLinkTreeChange>();
            HashSet<string>? replaced = null;
            if (renames.Length > 0)
            {
                var candidateNames = new List<string>(renames.Length * 2);
                foreach (var (nextName, oldName) in renames)
                {
                    candidateNames.Add(nextName);
                    candidateNames.Add(oldName);
                }
                HashSet<string> ignoredNames = tree.Ignored(candidateNames);
                foreach (var (nextName, oldName) in renames)
                {
                    string from = prefix + oldName, to = prefix + nextName;
                    if (tree.HoldsRelative(oldName) || tree.HoldsRelative(nextName) ||
                        !then.ContainsKey(from) || then.ContainsKey(to) || ignoredNames.Contains(nextName) ||
                        ignoredNames.Contains(oldName) || !tree.IsSoleSpelling(nextName) || tree.FileOf(nextName) is not { } file)
                        continue;
                    tree.NoteCase(nextName);
                    replaced ??= new HashSet<string>(StringComparer.Ordinal);
                    replaced.Add(from);
                    replaced.Add(to);
                    changes.Add(new HexLinkTreeChange(to, file.Hash, Text: file.Text, Eol: file.Eol, PreviousPath: from, Size: file.Size, Executable: file.Executable, Unavailable: file.Unavailable));
                }
            }

            Dictionary<string, (string? Hash, bool? Executable, bool Unavailable)>? next = null;
            if (whole)
            {
                HexLinkManifest now = tree.Manifest(verify, reuse: false);
                if (tree.Holds is not null)
                {
                    foreach (string path in now.HeldPaths ?? [])
                        if (projectedHolds.Add(path))
                            changes.Add(new(path, null, HoldNotice: true));
                    List<string>? releasedHolds = null;
                    foreach (string path in projectedHolds)
                    {
                        if (!tree.Holds.IsHeld(path))
                            (releasedHolds ??= []).Add(path);
                    }
                    if (releasedHolds is not null)
                    {
                        foreach (string path in releasedHolds)
                        {
                            projectedHolds.Remove(path);
                            changes.Add(new(path, null, HoldNotice: false));
                        }
                    }
                }
                if (verify)
                    verifyAt = Environment.TickCount64 + (long)VerifyEvery.TotalMilliseconds;
                HexIgnoreFile? linkRules = tree.LinkIgnore.Read();
                next = new Dictionary<string, (string? Hash, bool? Executable, bool Unavailable)>(now.Files.Count, StringComparer.Ordinal);
                bool unavailable = false;
                foreach (HexLinkTreeFile file in now.Files)
                {
                    unavailable |= file.Unavailable;
                    next[file.Path] = (file.Hash, file.Executable, file.Unavailable);
                    if (replaced?.Contains(file.Path) != true &&
                        (!then.TryGetValue(file.Path, out var was) || was != (file.Hash, file.Executable, file.Unavailable)))
                        changes.Add(new HexLinkTreeChange(file.Path, file.Hash, Text: file.Text, Eol: file.Eol, Size: file.Size, Executable: file.Executable, Unavailable: file.Unavailable));
                }

                Dictionary<string, int>? added = null;
                foreach (var (path, hash) in then)
                {
                    string relative = path[prefix.Length..];
                    if (next.ContainsKey(path) || replaced?.Contains(path) == true || HexLinkIgnore.Matches(linkRules, relative))
                        continue;
                    added ??= AddedNames(then, changes);
                    if (!tree.HoldsRelative(relative) && added.Remove(path, out int index) && index >= 0 &&
                        tree.IsSoleSpelling(changes[index].Path[prefix.Length..]))
                    {
                        HexLinkTreeChange moved = changes[index];
                        changes[index] = moved with { PreviousPath = path };
                        tree.NoteCase(moved.Path[prefix.Length..]);
                        continue;
                    }
                    if (!unavailable && tree.Gone(relative))
                        changes.Add(new HexLinkTreeChange(path, null, Deleted: true));
                    else
                        next[path] = hash;
                }
                foreach (HexLinkTreeChange move in changes)
                {
                    if (move.PreviousPath is not { } previous)
                        continue;
                    next.Remove(previous);
                    next[move.Path] = (move.Hash, move.Executable, move.Unavailable);
                }
            }
            else if (paths.Length > 0)
            {
                HashSet<string> ignored = tree.IgnoredKept(paths);
                foreach (string relative in paths)
                {
                    if (ignored.Contains(relative) || tree.CanonicalCase(relative) != relative)
                        continue;
                    string wire = prefix + relative;
                    if (replaced?.Contains(wire) == true)
                        continue;
                    HexLinkTreeFile? file = tree.FileOf(relative);
                    bool had = then.TryGetValue(wire, out var was);
                    if (file is null)
                    {
                        if (had && tree.Gone(relative))
                            changes.Add(new HexLinkTreeChange(wire, null, Deleted: true));
                    }
                    else if (!had || was != (file.Hash, file.Executable, file.Unavailable))
                    {
                        changes.Add(new HexLinkTreeChange(wire, file.Hash, Text: file.Text, Eol: file.Eol, Size: file.Size, Executable: file.Executable, Unavailable: file.Unavailable));
                    }
                }
            }

            await lease.DisposeAsync();
            lease = null;

            lock (pending)
            {
                if (disposed)
                    return;
                if (whole)
                {
                    foreach (string wire in unseen)
                        next!.Remove(wire);
                    known = next!;
                }
                else if (changes.Count > 0)
                {
                    foreach (HexLinkTreeChange change in changes)
                    {
                        if (change.PreviousPath is { } previous)
                            known.Remove(previous);
                        if (change.Deleted)
                            known.Remove(change.Path);
                        else
                            known[change.Path] = (change.Hash, change.Executable, change.Unavailable);
                    }
                    foreach (string wire in unseen)
                        known.Remove(wire);
                }
                unseen.Clear();
            }

            for (int at = 0; at < changes.Count;)
            {
                if (Volatile.Read(ref disposed))
                    return;
                int end = at, bytes = 0;
                while (end < changes.Count && end - at < MOST_BATCH)
                {
                    bytes += HexLinkTree.WireCost(changes[end].Path);
                    if (changes[end].PreviousPath is { } previous)
                        bytes += 6 * previous.Length;
                    if (bytes > HexLinkTree.PAGE_BUDGET)
                        break;
                    end++;
                }

                changed(changes.GetRange(at, end - at));
                at = end;
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested && !throwOnFailure)
        {
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HexLinkException)
        {
            // No incomplete pass changes the baseline. Try the whole tree again on the next event or rescan.
            lock (pending)
                everything = true;
            if (throwOnFailure)
                throw;
        }
        finally
        {
            if (lease is not null)
                await lease.DisposeAsync();
            if (acquiredLooking)
                looking.Release();
            linked?.Dispose();
            ReleaseWatchRef();
        }
    }

    private static Dictionary<string, int> AddedNames(Dictionary<string, (string? Hash, bool? Executable, bool Unavailable)> known, List<HexLinkTreeChange> changes)
    {
        var added = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < changes.Count; index++)
        {
            HexLinkTreeChange change = changes[index];
            if (change.Deleted || change.HoldNotice is not null || change.PreviousPath is not null || known.ContainsKey(change.Path))
                continue;
            if (!added.TryAdd(change.Path, index))
                added[change.Path] = -1;
        }
        return added;
    }

    public void Dispose()
    {
        lock (pending)
        {
            if (disposed)
                return;
            disposed = true;
        }
        if (tree.Holds is not null)
            tree.Holds.Changed -= HoldsChanged;
        watcher?.Dispose();
        quiet.Dispose();
        rescan.Dispose();
        try { stopping.Cancel(); } catch (ObjectDisposedException) { }
        ReleaseWatchRef();
    }
}
