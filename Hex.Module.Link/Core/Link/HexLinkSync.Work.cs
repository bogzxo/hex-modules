namespace Hex.Core;

internal sealed partial class HexLinkSync
{
    // How many paths the queue hands over at once, asking git which of them it ignores in one go
    private const int MOST_BATCH = 64;

    // Cap retries at a ten-second delay without dropping a pending path.
    private const int MAX_RETRY_DELAY = 10_000;

    // The most skipped files listed
    private const int MOST_SKIPPED = 2000;

    private static readonly HashSet<string> EmptyIgnored = new(0, StringComparer.Ordinal);

    // Per wire path: what both sides last agreed on (each side's hash of it, which differ when only their line ends do),
    // what the other side has now as far as it's said (a file whose hash is null is too big to hash), the conflicts
    // waiting and what doesn't travel
    private readonly Dictionary<string, HexLinkSyncAgreed> bases = new(StringComparer.Ordinal);
    private int eolOnly;
    private readonly CaseNames hereNames = new(), thereNames = new();
    private readonly Dictionary<string, HexLinkTreeFile> remote = new(StringComparer.Ordinal);
    private readonly HashSet<string> remoteObservedWhileWorking = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HexLinkSyncConflict> conflicts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HexLinkSyncSkipped> skipped = new(StringComparer.Ordinal);

    // The queue: paths waiting in the order they changed, those being worked on, those that changed again while they
    // were (looked at again once they're done, so a path is only ever worked on once at a time and in order), and how
    // many times each has been tried again in a row
    private readonly Queue<string> queue = new();
    private readonly HashSet<string> queued = new(StringComparer.Ordinal), running = new(StringComparer.Ordinal), again = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> tries = new(StringComparer.Ordinal);
    private readonly HashSet<string> deferredPushes = new(StringComparer.Ordinal);
    private readonly HashSet<string> ignoredByLink = new(StringComparer.Ordinal);
    private readonly string linkIgnoreWire;
    private int rightsVersion;
    private readonly SemaphoreSlim wake = new(0), slots;
    private readonly HashSet<string> retrying = new(StringComparer.Ordinal);
    private int taking, filesDone, filesTotal;
    private long bytesDone, bytesTotal;
    private string? detail, retryDetail;
    private Dictionary<string, long>? passSizes;
    private TaskCompletionSource? drained;

    // Both sides have a path with the same bytes (or neither has it), the base from now on (under the gate)
    private void Agree(string path, string? hash)
    {
        if (hash is null)
        {
            RemoveBase(path);
            tries.Remove(path);
        }
        else if (!bases.TryGetValue(path, out HexLinkSyncAgreed? was) || was.Local != hash || was.Remote != hash)
        {
            SetBase(path, Identical(hash));
        }
    }

    // A path queued to be looked at, after whatever's already being done with it
    private void Dirty(string wire, bool retry = false)
    {
        bool woke = false, busy = false;
        lock (gate)
        {
            if (!live || !ready)
                return;
            if (retry)
            {
                retrying.Remove(wire);
                if (retrying.Count == 0)
                    Volatile.Write(ref retryDetail, null);
            }
            else if (!retrying.Contains(wire))
                tries.Remove(wire);
            if (running.Contains(wire))
            {
                again.Add(wire);
            }
            else if (queued.Add(wire))
            {
                queue.Enqueue(wire);
                woke = true;
            }

            if (State == HexLinkSyncState.Idle)
            {
                State = HexLinkSyncState.Syncing;
                busy = true;
            }
        }

        if (woke)
            wake.Release();
        if (busy)
            Notify();
    }

    private void Again(string wire, string? why = null, bool reportAsSkipped = true)
    {
        int count;
        CancellationToken stop;
        lock (gate)
        {
            if (!live || !ready || !retrying.Add(wire))
                return;
            count = tries[wire] = Math.Min(tries.GetValueOrDefault(wire) + 1, 15);
            stop = stopping.Token;
            Volatile.Write(ref retryDetail, why ?? wire);
        }

        if (reportAsSkipped && (why is not null || count > 6))
            Skip(wire, why ?? "The file kept changing during sync. Link will retry.");
        _ = Retry(wire, Math.Min(MAX_RETRY_DELAY, 50 * count * count), stop);
    }

    private async Task Retry(string wire, int wait, CancellationToken stop)
    {
        try
        {
            await Task.Delay(wait, stop);
            stop.ThrowIfCancellationRequested();
            Dirty(wire, retry: true);
            CheckIdle();
        }
        catch (OperationCanceledException)
        {
        }
    }

    // The queue's worker: a batch at a time, git asked once which of it this side ignores, then each path worked on
    // with at most MOST_IN_FLIGHT at once
    private async Task Work(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await wake.WaitAsync(stop);
                var batch = new List<string>();
                lock (gate)
                {
                    taking++;
                    // Ship the rules before any newly visible paths from the same tree change.
                    if (queued.Remove(linkIgnoreWire))
                    {
                        running.Add(linkIgnoreWire);
                        batch.Add(linkIgnoreWire);
                    }
                    int limit = peer.Session.SupportsBulk ? 2 * HexLinkFilePack.MaximumFiles : MOST_BATCH;
                    while (batch.Count < limit && queue.TryDequeue(out string? wire))
                    {
                        if (!queued.Remove(wire))
                            continue;
                        running.Add(wire);
                        batch.Add(wire);
                    }
                }

                int next = 0;
                try
                {
                    if (batch.Count > 0 && batch[0] == linkIgnoreWire)
                    {
                        await slots.WaitAsync(stop);
                        next = 1;
                        await Run(linkIgnoreWire, ignored: false, stop);
                    }
                    if (next >= batch.Count)
                        continue;
                    HashSet<string> ignored;
                    try
                    {
                        ignored = await Task.Run(() => IgnoredOf(batch, next), stop);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        for (int i = next; i < batch.Count; i++)
                            Again(batch[i], e.Message);
                        continue;
                    }
                    while (next < batch.Count)
                    {
                        await slots.WaitAsync(stop);
                        string wire = batch[next];
                        bool isIgnored = ignored.Contains(wire);
                        next++;
                        _ = Task.Run(() => Run(wire, isIgnored, stop));
                    }
                }
                finally
                {
                    lock (gate)
                    {
                        for (int i = next; i < batch.Count; i++)
                            running.Remove(batch[i]);
                        taking--;
                    }
                    CheckIdle();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Which of a batch's paths git ignores here (or which are under bin, obj and the like outside a repository)
    private HashSet<string> IgnoredOf(List<string> batch, int start)
    {
        var relative = new List<string>(batch.Count - start);
        for (int i = start; i < batch.Count; i++)
        {
            string wire = batch[i];
            if (wire.StartsWith(folderPrefix, StringComparison.Ordinal))
                relative.Add(wire[folderPrefix.Length..]);
        }
        if (relative.Count == 0)
            return EmptyIgnored;
        HashSet<string> ignored = tree.Ignored(relative);
        if (ignored.Count == 0)
            return EmptyIgnored;
        var result = new HashSet<string>(ignored.Count, StringComparer.Ordinal);
        foreach (string each in ignored)
            result.Add(folderPrefix + each);
        return result;
    }

    private async Task<byte[]?> ReadLocal(string full, CancellationToken stop)
    {
        await using var lease = await HexLinkPublicationFence.ForRoot(full).EnterLive(stop);
        await EnsureLocalGitFollowFile(full, stop);
        return HexLinkTree.RegularFile(full, tree.Root) is null ? null : await HexLinkFiles.ReadSharedAsync(full, stop);
    }

    // One path worked on, whatever happens the queue going on after it
    private async Task Run(string wire, bool ignored, CancellationToken stop)
    {
        Volatile.Write(ref detail, wire);
        try
        {
            using var follow = AdmitGitFollowPath(wire);
            await Reconcile(wire, ignored, stop);
        }
        catch (OperationCanceledException)
        {
        }
        catch (HexLinkException e) when (e.Code == HexLinkErrors.CLOSED)
        {
        }
        catch (HexLinkException e) when (e.Code == HexLinkErrors.BUSY)
        {
            using var timing = HexLinkSyncTiming.Measure("retry.bulk-capacity");
            Again(wire, e.Message, reportAsSkipped: false);
        }
        catch (HexLinkException e) when (e.Code is HexLinkErrors.CONFLICT or HexLinkErrors.TIMED_OUT or HexLinkErrors.INTERNAL_ERROR or HexLinkErrors.NOT_FOUND)
        {
            using var timing = HexLinkSyncTiming.Measure($"retry.rpc-{e.Code}");
            Again(wire, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            using var timing = HexLinkSyncTiming.Measure("retry.io-unavailable");
            // Open here a moment (an editor saving it, a virus scanner, an indexer, on Windows any reader stops a file
            // being moved over), tried again in a moment rather than left until it next changes
            Again(wire, $"The file is unavailable. Link will retry. {e.Message}");
        }
        catch (Exception e)
        {
            using var timing = HexLinkSyncTiming.Measure(e is HexLinkException error ? $"skip.rpc-{error.Code}" : "skip.other");
            Skip(wire, e.Message);
        }
        finally
        {
            slots.Release();
            bool requeue;
            lock (gate)
            {
                running.Remove(wire);
                remoteObservedWhileWorking.Remove(wire);
                requeue = again.Remove(wire) && live && queued.Add(wire);
                if (requeue)
                    queue.Enqueue(wire);
                else if (!retrying.Contains(wire))
                {
                    tries.Remove(wire);
                    if (passSizes?.Remove(wire, out long size) == true)
                    {
                        Interlocked.Increment(ref filesDone);
                        Interlocked.Add(ref bytesDone, size);
                    }
                }
            }

            if (requeue)
                wake.Release();
            CheckIdle();
            MaybeSave();
        }
    }

    private void HoldDeniedPush(string path, int grantedAt)
    {
        bool retry, changed = false;
        lock (gate)
        {
            if (!live || !ready)
                return;

            // A newer grant can arrive while the refused request is in flight.
            retry = grantedAt != rightsVersion && !pullOnly;
            if (!retry)
            {
                deferredPushes.Add(path);
                changed = !pullOnly;
                pullOnly = true;
                State = HexLinkSyncState.PullOnly;
                Why = $"{peer.Device.Name} doesn't let this device write there (Edit)";
            }
        }

        if (retry)
            Again(path);
        if (changed)
            Notify();
    }

    private void UpdateRights()
    {
        if ((BoundAuthorityEngine && !HexLinkAllowed.Has(peer.Granted, HexLinkRights.Edit)) ||
            (BoundPullMirror && !HexLinkAllowed.Has(peer.Granted, HexLinkRights.View)))
        {
            Stop();
            return;
        }

        string[]? toDirty = null;
        bool changed = false;
        lock (gate)
        {
            rightsVersion++;
            bool nowPullOnly = BoundPullMirror || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.Edit);
            if (!live || pullOnly == nowPullOnly)
                return;
            pullOnly = nowPullOnly;
            if (!ready)
                return;

            State = pullOnly ? HexLinkSyncState.PullOnly : HexLinkSyncState.Syncing;
            Why = pullOnly ? $"{peer.Device.Name} doesn't let this device write there (Edit)" : null;
            changed = true;
            if (!pullOnly && deferredPushes.Count > 0)
            {
                // Recompare held paths against their bases before sending anything.
                toDirty = [.. deferredPushes];
                deferredPushes.Clear();
            }
        }

        if (toDirty is not null)
            foreach (string path in toDirty)
                Dirty(path);
        if (changed)
        {
            Notify();
            CheckIdle();
        }
    }

    private void Skip(string wire, string why)
    {
        lock (gate)
        {
            if (skipped.Count >= MOST_SKIPPED && !skipped.ContainsKey(wire))
                return;
            skipped[wire] = new HexLinkSyncSkipped(wire, why);
        }

        Notify();
    }

    private void Unskip(string wire)
    {
        bool was;
        lock (gate)
            was = skipped.Remove(wire);
        if (was)
            Notify();
    }

    // When nothing's queued, being worked on or waiting to be tried again: whoever waits for that let go, and Syncing
    // becomes Idle
    private void CheckIdle()
    {
        TaskCompletionSource? waiting = null;
        bool idled = false;
        lock (gate)
        {
            if (queue.Count > 0 || running.Count > 0 || taking > 0 || retrying.Count > 0)
                return;
            waiting = drained;
            drained = null;
            stoppingWork?.TrySetResult();
            stoppingWork = null;
            ResetProgress();
            if (State == HexLinkSyncState.Syncing)
            {
                State = HexLinkSyncState.Idle;
                idled = true;
            }
        }

        waiting?.TrySetResult();
        if (idled)
        {
            Save();
            Notify();
        }
    }

    // Under the gate, once a comparison has drained or been stopped.
    private void ResetProgress()
    {
        passSizes = null;
        Volatile.Write(ref filesDone, 0);
        Volatile.Write(ref filesTotal, 0);
        Volatile.Write(ref bytesDone, 0);
        Volatile.Write(ref bytesTotal, 0);
        Volatile.Write(ref detail, null);
        Volatile.Write(ref retryDetail, null);
    }

    // Done when the queue is empty and nothing's being worked on
    private async Task Drained(CancellationToken cancel)
    {
        Task wait;
        lock (gate)
        {
            if (!live || (queue.Count == 0 && running.Count == 0 && taking == 0 && retrying.Count == 0))
                return;
            drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = drained.Task;
        }

        await wait.WaitAsync(cancel);
    }
}
