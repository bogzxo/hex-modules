namespace Hex.Core;

internal sealed partial class HexLinkSync
{
    // The first comparison done: what differs queued, both trees watched from now on
    private void Begin(HexLinkManifest mine, HexLinkManifest theirs, HexLinkTreeSubscription watch, HexLinkManifest actual,
        CancellationTokenSource sessionStop)
    {
        var here = new Dictionary<string, HexLinkTreeFile>(StringComparer.Ordinal);
        foreach (HexLinkTreeFile file in mine.Files)
        {
            if (!Ours(file.Path))
                here[file.Path] = file;
        }

        var differ = new Dictionary<string, long>(StringComparer.Ordinal);
        CancellationToken stop;
        lock (gate)
        {
            if (!live || !ReferenceEquals(stopping, sessionStop))
                throw new OperationCanceledException("Sync stopped before comparison finished.");
            if (earlyOverflow)
                throw new HexLinkException(HexLinkErrors.TOO_BIG, "Too many paths changed during the manifest read. Retry the sync.");
            stop = sessionStop.Token;
            remote.Clear();
            remoteObservedWhileWorking.Clear();
            ignoredByLink.Clear();
            remoteHeld.Clear();
            remoteHeld.UnionWith(theirs.HeldPaths ?? []);
            offeredWhileHeld.Clear();
            remoteSeenWhileHeld.Clear();
            releasedPeerOffers.Clear();
            remoteCertified = theirs.Certified;
            CompareHeads(mine, theirs);
            insensitivePaths = mine.CaseSensitive != true || theirs.CaseSensitive != true;
            hereNames.Clear();
            thereNames.Clear();
            foreach (string path in here.Keys)
                hereNames.Add(path);
            foreach (HexLinkTreeFile file in theirs.Files)
            {
                if (!Ours(file.Path))
                {
                    remote[file.Path] = file;
                    thereNames.Add(file.Path);
                }
            }

            // What the other side said changed while the two were being listed, on top of its manifest
            foreach (HexLinkTreeChange change in early ?? [])
            {
                if (!Ours(change.Path) && (!change.Deleted || remoteCertified))
                    There(change);
            }

            early = null;
            var paths = new HashSet<string>(here.Keys, StringComparer.Ordinal);
            paths.UnionWith(remote.Keys);
            paths.UnionWith(bases.Keys);
            paths.UnionWith(conflicts.Keys);
            paths.UnionWith(holdPaths);
            paths.UnionWith(remoteHeld);
            foreach (string path in paths)
            {
                if (BlockedRepository(path))
                    continue;
                if (holdPaths.Contains(path) || remoteHeld.Contains(path) || CaseDiffers(path))
                {
                    differ.Add(path, TransferSize(here.GetValueOrDefault(path), remote.GetValueOrDefault(path)));
                    continue;
                }

                HexLinkTreeFile? mineFile = here.GetValueOrDefault(path), theirsFile = remote.GetValueOrDefault(path);
                string? m = mineFile?.Hash, t = theirsFile?.Hash;
                bool mineThere = mineFile is not null, theirsThere = theirsFile is not null;
                if (peer.Session.SupportsBulk && m is not null && m == t &&
                    mineFile!.Executable is { } mineMode && theirsFile!.Executable is { } theirsMode && mineMode != theirsMode)
                {
                    differ.Add(path, TransferSize(mineFile, theirsFile));
                }
                else if (m is not null && bases.TryGetValue(path, out HexLinkSyncAgreed? agreed) && agreed.Local == m && agreed.Remote == t)
                {
                    // Keep agreement metadata current across upgrades, including the text hash and executable mode.
                    string? text = mineFile!.Text == theirsFile?.Text ? mineFile.Text : agreed.Text;
                    bool? mode = mineFile.Executable == theirsFile?.Executable ? mineFile.Executable : agreed.Executable;
                    if (text != agreed.Text || mode != agreed.Executable)
                        SetBase(path, agreed with { Text = text, Executable = mode });
                    RemoveConflict(path);
                }
                else if (m is not null && m == t)
                {
                    // The same on both, agreed whatever was known before, a conflict settled by hand on both sides with it
                    bool? mode = mineFile!.Executable ?? theirsFile!.Executable;
                    if (mineFile.Text is { } same && mineFile.Eol is not null)
                        SetBase(path, new HexLinkSyncAgreed(m, m, same, EolIn(mineFile.Eol), EolIn(mineFile.Eol), mode));
                    else
                        SetBase(path, Identical(m) with { Executable = mode });
                    RemoveConflict(path);
                }
                else if (m is not null && t is not null && mineFile!.Text is { } text && text == theirsFile!.Text)
                {
                    // The same text with other line ends, a CRLF checkout against an LF one, told by the two manifests
                    // alone: agreed as each side has it, nothing read
                    SetBase(path, new HexLinkSyncAgreed(m, t, text, EolIn(mineFile.Eol), EolIn(theirsFile.Eol),
                        mineFile.Executable == theirsFile.Executable ? mineFile.Executable : null));
                    RemoveConflict(path);
                    eolOnly++;
                }
                else if (!mineThere && !theirsThere)
                {
                    if (remoteCertified)
                    {
                        RemoveBase(path);
                        RemoveConflict(path);
                    }
                }
                else
                {
                    differ.Add(path, TransferSize(mineFile, theirsFile));
                }
            }

            ResetProgress();
            passSizes = differ;
            filesTotal = differ.Count;
            long totalBytes = 0;
            foreach (long size in differ.Values)
                totalBytes += size;
            bytesTotal = totalBytes;
            foreach (string path in differ.Keys)
            {
                queued.Add(path);
                queue.Enqueue(path);
            }
            local = watch;
            ready = true;
            State = pullOnly ? HexLinkSyncState.PullOnly : HexLinkSyncState.Syncing;
            Why = pullOnly ? $"{peer.Device.Name} doesn't let this device write there (Edit)" : null;
            followPoll = followRepositories.Length != 0 ? Task.Run(() => PollGitFollow(stop)) : Task.CompletedTask;
        }

        watch.Seed(actual);
        Notify();
        _ = Task.Run(() => Work(stop));
        if (differ.Count > 0)
            wake.Release((differ.Count + MOST_BATCH - 1) / MOST_BATCH);
        CheckIdle();
        Save();
    }

    private static long TransferSize(HexLinkTreeFile? here, HexLinkTreeFile? there) =>
        here is { Big: true } || there is { Big: true } ? 0 : Math.Max(here?.Size ?? 0, there?.Size ?? 0);

    // This side's tree changed (its watcher's thread): what isn't settled already is queued
    private void Saw(IReadOnlyList<HexLinkTreeChange> changes)
    {
        using var timing = HexLinkSyncTiming.Measure("watch.local-echo", changes.Count);
        List<string>? dirty = null;
        lock (gate)
        {
            if (!live || !ready)
                return;
            foreach (HexLinkTreeChange change in changes)
            {
                if (Ours(change.Path))
                    continue;
                NoteVacatedBy(change);
                if (change.Path == linkIgnoreWire && ignoredByLink.Count > 0)
                {
                    (dirty ??= []).AddRange(ignoredByLink);
                    ignoredByLink.Clear();
                }
                if (change.PreviousPath is { } previous)
                    hereNames.Remove(previous);
                if (change.Deleted)
                    hereNames.Remove(change.Path);
                else
                    hereNames.Add(change.Path);
                if (hereNames.Name(change.Path) is { } remaining && remaining != change.Path)
                    (dirty ??= []).Add(remaining);
                bases.TryGetValue(change.Path, out HexLinkSyncAgreed? agreed);
                remote.TryGetValue(change.Path, out HexLinkTreeFile? theirs);
                // A file written here from the other side, reported back by the watcher with the hash it was agreed at
                bool settled = change.Deleted
                    ? agreed is null && theirs is null
                    : change.Hash is not null && agreed is not null && change.Hash == agreed.Local && theirs?.Hash == agreed.Remote &&
                        (change.Executable is null || change.Executable == agreed.Executable);
                if (!settled || remoteHeld.Contains(change.Path) || change.PreviousPath is not null || CaseDiffers(change.Path))
                    (dirty ??= []).Add(change.Path);
            }
        }

        if (dirty is null)
            return;
        if (dirty.Remove(linkIgnoreWire))
            Dirty(linkIgnoreWire);
        foreach (string path in dirty)
            Dirty(path);
    }

    // The other side's tree changed (the link's reading task, so nothing slow): what it has now noted, and what isn't
    // at the base queued. What this side sent comes back here with the hash it was agreed at and is dropped.
    private void Heard(IReadOnlyList<HexLinkTreeChange> changes)
    {
        using var timing = HexLinkSyncTiming.Measure("watch.remote-echo", changes.Count);
        List<string>? dirty = null;
        bool remoteHoldChanged = false;
        lock (gate)
        {
            if (!live)
                return;
            if (!ready)
            {
                if (early is not null)
                {
                    foreach (HexLinkTreeChange change in changes)
                    {
                        if (early.Count >= HexLinkTree.MOST_FILES)
                        {
                            earlyOverflow = true;
                            break;
                        }

                        early.Add(change);
                    }
                }
                return;
            }

            foreach (HexLinkTreeChange change in changes)
            {
                if (Ours(change.Path) || (change.Deleted && !remoteCertified))
                    continue;
                NoteVacatedBy(change);
                remoteHoldChanged |= There(change);
                if (change.HoldNotice is not null)
                {
                    (dirty ??= []).Add(change.Path);
                    continue;
                }
                bases.TryGetValue(change.Path, out HexLinkSyncAgreed? agreed);
                bool settled = change.Deleted ? agreed is null : change.Hash is not null && change.Hash == agreed?.Remote &&
                    (change.Executable is null || change.Executable == agreed.Executable);
                if (!settled || running.Contains(change.Path) || holdPaths.Contains(change.Path) || remoteHeld.Contains(change.Path))
                    (dirty ??= []).Add(change.Path);
                if (change.PreviousPath is { } previous && (running.Contains(previous) || holdPaths.Contains(previous)))
                    (dirty ??= []).Add(previous);
            }
        }

        if (remoteHoldChanged)
            Notify();
        if (dirty is null)
            return;
        if (dirty.Remove(linkIgnoreWire))
            Dirty(linkIgnoreWire);
        foreach (string path in dirty)
            Dirty(path);
    }

    // What the other side has of a path now, noted (under the gate)
    private bool There(HexLinkTreeChange change)
    {
        if (change.HoldNotice is { } held)
            return NoteRemoteHold(change.Path, held, fromNotice: true);
        if (running.Contains(change.Path))
            remoteObservedWhileWorking.Add(change.Path);
        ObserveDuringPublication(change.Path);
        if (change.PreviousPath is { } previous && remoteCertified)
        {
            if (running.Contains(previous))
                remoteObservedWhileWorking.Add(previous);
            ObserveDuringPublication(previous);
            RemoveRemote(previous);
        }
        if (change.Deleted)
            RemoveRemote(change.Path);
        else
        {
            remote[change.Path] = new HexLinkTreeFile(change.Path, change.Hash, change.Size, change.Text, change.Eol, change.Executable, change.Unavailable);
            thereNames.Add(change.Path);
        }
        return false;
    }

    private void RemoveRemote(string path)
    {
        remote.Remove(path);
        thereNames.Remove(path);
    }

    private void There(string path, string? hash)
    {
        if (hash is null)
            RemoveRemote(path);
        else if (remote.GetValueOrDefault(path)?.Hash != hash)
        {
            remote[path] = new HexLinkTreeFile(path, hash, 0);
            thereNames.Add(path);
        }
    }

    // Accessed under the sync gate. One spelling per path is common, so only allocate a set for actual collisions.
    private sealed class CaseNames
    {
        private readonly Dictionary<string, (string First, HashSet<string>? Others)> names = new(StringComparer.OrdinalIgnoreCase);

        public void Clear() => names.Clear();
        public string? Name(string path) => names.GetValueOrDefault(path).First;
        public bool Collides(string path) => names.GetValueOrDefault(path).Others is not null;

        public void Add(string path)
        {
            if (!names.TryGetValue(path, out var group))
                names.Add(path, (path, null));
            else if (path != group.First)
            {
                if (group.Others is null)
                    names[path] = (group.First, new HashSet<string>(StringComparer.Ordinal) { path });
                else
                    group.Others.Add(path);
            }
        }

        public void Remove(string path)
        {
            if (!names.TryGetValue(path, out var group))
                return;
            if (group.First == path)
            {
                if (group.Others is null)
                {
                    names.Remove(path);
                    return;
                }
                string next = group.Others.First();
                group.Others.Remove(next);
                group.First = next;
            }
            else
            {
                group.Others?.Remove(path);
            }

            if (group.Others is { Count: 0 })
                group.Others = null;
            names[path] = group;
        }
    }

    private bool CaseDiffers(string wire) =>
        (insensitivePaths && (hereNames.Collides(wire) || thereNames.Collides(wire))) ||
        (hereNames.Name(wire) is { } here && thereNames.Name(wire) is { } there && here != there);

    // A pair of spellings can be a rename only when one spelling has the previous shared base.
    private async Task<bool> ReconcileCase(string wire, CancellationToken stop)
    {
        string? before = null, after = null, expected = null;
        bool push = false, collision;
        lock (gate)
        {
            if (!CaseDiffers(wire))
                return false;

            string? here = hereNames.Name(wire), there = thereNames.Name(wire);
            collision = hereNames.Collides(wire) || thereNames.Collides(wire);
            if (!collision && remoteCertified && here is not null && there is not null)
            {
                HexLinkSyncAgreed? hereBase = bases.GetValueOrDefault(here), thereBase = bases.GetValueOrDefault(there);
                if (hereBase is null && thereBase is not null && !conflicts.ContainsKey(there))
                {
                    (before, after, expected, push) = (there, here, thereBase.Remote, true);
                }
                else if (thereBase is null && hereBase is not null && !conflicts.ContainsKey(here))
                {
                    (before, after, expected) = (here, there, hereBase.Local);
                }
            }
        }

        if (before is null || after is null || expected is null)
        {
            if (!insensitivePaths)
                return false;
            Skip(wire, "Its name collides with another path that differs only in case.");
            return true;
        }
        if (Holds?.IsHeld(before) == true || Holds?.IsHeld(after) == true)
            return false;
        if (wire != after)
            return true;

        string from = Jailed(before), to = Jailed(after);
        if (Path.GetDirectoryName(from) != Path.GetDirectoryName(to))
        {
            Skip(wire, "The directory name differs only in case and requires an explicit rename.");
            return true;
        }
        if (tree.Ignored([before[folderPrefix.Length..], after[folderPrefix.Length..]]).Count != 0)
        {
            Skip(wire, "The previous or new name is ignored.");
            return true;
        }

        if (push)
        {
            if (!TryBeginPush(wire, out _))
                return true;
            await Asked(() => peer.RenameCase(folder.Name, before, after, expected, stop), stop);
        }
        else
        {
            if (!CanReceive)
            {
                Skip(wire, VIEW_ONLY_REPLICA);
                return true;
            }
            await RenameLocal(from, to, expected, stop);
            tree.NoteCase(after[folderPrefix.Length..]);
        }

        lock (gate)
        {
            if (bases.TryGetValue(before, out HexLinkSyncAgreed? agreed))
            {
                RemoveBase(before);
                SetBase(after, agreed);
            }
            if (push)
            {
                if (remote.GetValueOrDefault(before) is { Hash: var hash } old && hash == expected)
                {
                    RemoveRemote(before);
                    remote[after] = old with { Path = after };
                    thereNames.Add(after);
                }
                Interlocked.Increment(ref sent);
            }
            else
            {
                hereNames.Remove(before);
                hereNames.Add(after);
                Interlocked.Increment(ref received);
            }
        }

        Unskip(before);
        Dirty(after);
        Notify();
        return true;
    }
}
