using System.Text.Json.Nodes;

namespace Hex.Core;

internal sealed partial class HexLinkSync
{
    private const string UNCERTIFIED_WRITE_MESSAGE = "The peer does not support checked working-tree writes.";
    private const string UNCONFIRMED_DELETE_MESSAGE = "The peer cannot confirm a working-tree deletion.";

    private async Task<bool> ConfirmRemoteAbsent(string wire, CancellationToken cancel) =>
        remoteCertified && await Asked(() => peer.ConfirmAbsent(folder.Name, wire, cancel), cancel);

    private async Task<bool> RequireRemoteAbsent(string wire, CancellationToken cancel)
    {
        if (await ConfirmRemoteAbsent(wire, cancel))
            return true;
        Skip(wire, UNCONFIRMED_DELETE_MESSAGE);
        return false;
    }

    private bool TryBeginPush(string wire, out int grantedAt, bool skipUncertified = true)
    {
        if (!remoteCertified)
        {
            grantedAt = 0;
            if (skipUncertified)
                Skip(wire, UNCERTIFIED_WRITE_MESSAGE);
            return false;
        }

        lock (gate)
        {
            if (!live || !ready)
            {
                grantedAt = 0;
                return false;
            }
            if (pullOnly || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.Edit))
            {
                deferredPushes.Add(wire);
                grantedAt = 0;
                return false;
            }

            grantedAt = rightsVersion;
            return true;
        }
    }

    private void HandlePushNotAllowed(string wire, int grantedAt, HexLinkException e)
    {
        if (HexLinkData.Bool(e.Detail as JsonObject, "held") == true)
            RecordHeldOffer(wire, null);
        else if (HexLinkData.String(e.Detail as JsonObject, "needs", 40) != HexLinkData.Word(HexLinkRights.Edit))
            Skip(wire, e.Message);
        else
            HoldDeniedPush(wire, grantedAt);
    }

    private HexLinkSyncAgreed? RecordConflict(string wire, string kind, string? copy = null, string? copyHash = null)
    {
        HexLinkSyncAgreed? agreed;
        lock (gate)
        {
            agreed = AgreedFor(wire);
            conflicts[wire] = new HexLinkSyncConflict(wire, kind, copy, copyHash, agreed?.Local);
            RemoveBase(wire);
            stateRevision++;
        }
        return agreed;
    }

    private bool RemoveConflict(string wire)
    {
        if (!conflicts.Remove(wire))
            return false;
        stateRevision++;
        return true;
    }

    private bool TrySettleEolOnly(string wire, byte[] local, byte[] remoteBytes, bool countEol)
    {
        if (!SameText(local, remoteBytes, ignoreUtf8Bom: true))
            return false;
        lock (gate)
            SetBase(wire, AgreedOf(local, remoteBytes));
        if (countEol)
            Interlocked.Increment(ref eolOnly);
        Notify();
        return true;
    }

    private async Task CommitConflictAsync(string wire, string full, string kind, string? copy, string? copyHash, CancellationToken stop)
    {
        HexLinkSyncAgreed? agreed = RecordConflict(wire, kind, copy, copyHash);
        await KeepConflictBase(full, agreed, stop);
        Save();
        Notify();
    }

    // A path looked at as it is on both sides now against its base, and whatever that calls for done
    private async Task Reconcile(string wire, bool ignored, CancellationToken stop)
    {
        if (BlockedRepository(wire))
            return;
        string full;
        try
        {
            full = Jailed(wire, respectLinkIgnore: !ignored);
        }
        catch (HexLinkException e)
        {
            Skip(wire, e.Message);
            return;
        }

        // Keep the path eligible for another comparison if the local rules are later relaxed.
        if (ignored)
        {
            if (HexLinkIgnore.Matches(tree.LinkIgnore.Read(), wire[folderPrefix.Length..]))
            {
                lock (gate)
                    ignoredByLink.Add(wire);
            }
            return;
        }

        bool unavailable;
        lock (gate)
            unavailable = remote.GetValueOrDefault(wire)?.Unavailable == true;
        if (unavailable)
        {
            Again(wire, "The other device cannot read this file. Link will retry.");
            return;
        }

        if (DefersPublication(wire) || await ReconcileHold(wire, stop))
            return;
        await EnsureLocalGitFollowFile(full, stop);
        if (await ReconcileCase(wire, stop))
            return;

        // This side's file hashed from what's on the disk now, never a hash cached by its length and time written, which
        // two saves within one tick of the clock can share
        HexLinkTreeFile? mine = null;
        byte[]? localBytes = null;
        HexLinkTreeFile? theirs;
        HexLinkSyncAgreed? agreed;
        HexLinkSyncConflict? held;
        bool firstComparison;
        await using (await HexLinkPublicationFence.ForRoot(full).EnterLive(stop))
        {
            if (DefersPublication(wire))
                return;
            if (!PlatformPaths.Comparer.Equals(full, Jailed(wire)))
                throw new HexLinkException(HexLinkErrors.CONFLICT, "The file path changed before it was compared.");
            if (HexLinkTree.RegularFile(full, tree.Root) is { } info)
            {
                if (info.Length > HexLinkFiles.MOST_READ)
                    mine = await ReadStreamedMetadata(wire, full, info, stop);
                else
                {
                    using (HexLinkSyncTiming.Measure("reconcile.read-source"))
                        localBytes = peer.Session.SupportsBulk && info.Length <= 64 * 1024
                            ? HexLinkFiles.ReadShared(full)
                            : await HexLinkFiles.ReadSharedAsync(full, stop);
                    TextInfo text = TextOf(localBytes);
                    mine = new HexLinkTreeFile(wire, HexLinkFiles.Hash(localBytes), localBytes.LongLength, text.Norm, EolWord(text.Eol), tree.Mode(full));
                }
            }
            lock (gate)
            {
                remote.TryGetValue(wire, out theirs);
                remoteObservedWhileWorking.Remove(wire);
                bases.TryGetValue(wire, out agreed);
                conflicts.TryGetValue(wire, out held);
                firstComparison = passSizes?.ContainsKey(wire) == true;
            }
        }

        if (theirs?.Unavailable == true)
        {
            Again(wire, "The other device cannot read this file. Link will retry.");
            return;
        }

        if (mine is { Big: true } || theirs is { Big: true })
        {
            Skip(wire, $"it's over {HexLinkFiles.MOST_READ / 1024 / 1024} MB, a link doesn't carry it");
            return;
        }

        Unskip(wire);
        if (await ReconcilePeerHold(wire, full, mine, theirs, agreed, localBytes, stop)
            || await TakeReleasedPeerChange(wire, full, mine, theirs, stop))
            return;
        if (!CanReceive && await ReconcileWithoutReplicaEdits(wire, full, mine, theirs, agreed, localBytes, stop))
            return;
        if (held?.HasUnsavedChanges != true && mine is not null && theirs is not null &&
            await ReconcileMode(wire, full, mine, theirs, agreed, localBytes, stop))
            return;
        if ((mine?.Size ?? 0) > HexLinkFiles.MOST_READ || (theirs?.Size ?? 0) > HexLinkFiles.MOST_READ)
        {
            if (firstComparison && agreed is null && held is null && (mine is null || theirs is null) &&
                (staleTracked.Contains(wire) || await StreamedPathHadSharedBase(wire, stop)))
            {
                HoldStreamedConflict(wire, "tracked large file has no agreed working-tree hash");
                return;
            }
            await ReconcileStreamed(wire, full, mine, theirs, agreed, held, stop);
            return;
        }
        string? m = mine?.Hash, t = theirs?.Hash;
        // Each side is still at its previously agreed version.
        if (held is null && agreed is not null && m == agreed.Local && t == agreed.Remote)
            return;

        if (m == t)
        {
            bool settled;
            lock (gate)
            {
                if (m is not null && mine!.Text is { } text)
                    SetBase(wire, new HexLinkSyncAgreed(m, m, text, EolIn(mine.Eol), EolIn(mine.Eol), mine.Executable ?? theirs?.Executable));
                else
                    Agree(wire, m);
                settled = RemoveConflict(wire);
            }

            if (settled)
            {
                Save();
                Notify();
            }

            return;
        }

        // The same text but for line ends, by what the other side said of its file: agreed as each has it, nothing read.
        // A change there of only its line ends lands here.
        if (m is not null && t is not null && mine!.Text is { } same && same == theirs!.Text)
        {
            bool settled;
            lock (gate)
            {
                SetBase(wire, new HexLinkSyncAgreed(m, t, same, EolIn(mine.Eol), EolIn(theirs.Eol),
                    mine.Executable == theirs.Executable ? mine.Executable : null));
                settled = RemoveConflict(wire);
            }

            Interlocked.Increment(ref eolOnly);
            if (settled)
                Save();
            Notify();
            return;
        }

        // A conflict waits for somebody to pick a side, or for both sides to come to the same thing
        if (held is not null)
            return;

        // A formatting-only rewrite is also unchanged against the base. The other side's content wins.
        if (agreed is not null)
        {
            if (m == agreed.Local || (agreed.Text is { } text && mine?.Text == text))
            {
                await Pull(wire, full, m, theirs, stop);
                return;
            }

            if (t == agreed.Remote || (agreed.Text is { } remoteText && theirs?.Text == remoteText))
            {
                await Push(wire, full, agreed, localBytes, m, t, stop);
                return;
            }
        }
        else if ((firstComparison || HasFollowBase(wire)) && await ReconcileFromHead(wire, full, mine, theirs, localBytes, stop))
        {
            return;
        }
        else if (firstComparison && staleTracked.Contains(wire))
        {
            await Conflict(wire, full, m, t, stop);
            return;
        }
        else if (m is null)
        {
            await Pull(wire, full, null, theirs, stop);
            return;
        }
        else if (t is null)
        {
            await Push(wire, full, null, localBytes, m, null, stop);
            return;
        }

        if (await TryTextMerge(wire, full, agreed, localBytes, m, t, stop)) return;
        await Conflict(wire, full, m, t, stop);
    }

    // The other side's version written here (or its delete carried out), when this side's is still what it was
    // (expected) by the time it's written
    private async Task Pull(string wire, string full, string? expected, HexLinkTreeFile? theirs, CancellationToken stop)
    {
        if (await ReconcileHold(wire, stop))
            return;
        if (theirs is null)
        {
            if (!await RequireRemoteAbsent(wire, stop))
                return;

            if (expected is not null)
            {
                try
                {
                    await ApplyLocal(full, wire, expected, null, stop, null);
                }
                catch (HexLinkException e) when (EditorDirty(e))
                {
                    await HoldEditorConflict(wire, full, null, "unsaved changes here, deleted there", stop);
                    return;
                }
            }
            lock (gate)
                Agree(wire, null);
            Interlocked.Increment(ref received);
            Notify();
            return;
        }

        HexLinkFile file = await Fetch(wire, stop);
        if (file.Hash != theirs.Hash)
        {
            Again(wire);
            return;
        }
        byte[]? local = await ReadLocal(full, stop);

        string? now = local is null ? null : HexLinkFiles.Hash(local);
        if (now != expected)
        {
            // Changed here while it was being fetched, looked at again with both as they are now
            Again(wire);
            return;
        }

        // The same here already, or the same but for line ends: what changed there was only its line ends, nothing's
        // written and each side keeps its own
        if (local is not null && TrySettleEolOnly(wire, local, file.Bytes, now != file.Hash))
            return;

        // Held while it was being fetched: the hold keeps the file as it is, the other version is looked at as incoming
        if (Holds?.IsHeld(wire) == true)
        {
            Again(wire);
            return;
        }

        // Written in this side's line ends: those of the file it replaces. A new one arrives byte for byte as it was sent
        // (an LF script stays LF in a CRLF checkout, git's own filters decide what a commit makes of it)
        TextInfo info = TextOf(file.Bytes);
        HexLinkEol here = local is null ? HexLinkEol.Unknown : TextOf(local).Eol;
        if (here is not (HexLinkEol.Lf or HexLinkEol.Crlf))
        {
            lock (gate)
                here = bases.GetValueOrDefault(wire)?.LocalEol ?? HexLinkEol.Unknown;
        }

        byte[] written = Converted(file.Bytes, info, here);

        try
        {
            await ApplyLocal(full, wire, expected, written, stop, file.Executable ?? theirs.Executable);
            tree.RememberMode(full, file.Executable ?? theirs.Executable);
        }
        catch (HexLinkException e) when (EditorDirty(e))
        {
            await HoldEditorConflict(wire, full, file.Bytes, "unsaved changes in the editor", stop);
            return;
        }

        lock (gate)
            SetBase(wire, AgreedOf(written, file.Bytes) with { Executable = file.Executable ?? theirs.Executable });
        KeepBase(written);

        Interlocked.Increment(ref received);
        Notify();
    }

    // This side's version sent over the other's (or its delete), with what the other side had (theirs) as the base, so
    // the other side refuses it if it moved on meanwhile
    private async Task Push(string wire, string full, HexLinkSyncAgreed? agreed, byte[]? bytes, string? expectedLocal, string? theirs, CancellationToken stop)
    {
        if (Holds?.IsHeld(wire) == true)
            return;
        if (!TryBeginPush(wire, out int grantedAt))
            return;

        if (bytes is null && HexLinkTree.RegularFile(full, tree.Root) is not null)
        {
            Again(wire);
            return;
        }

        HeldSubmission? submission = HeldSubmissionFor(wire, expectedLocal);
        bool heldSubmission = submission is not null;
        try
        {
            if (bytes is null)
            {
                if (theirs is not null)
                {
                    try
                    {
                        await Asked(() => peer.Delete(wire, theirs, stop, heldSubmission), stop);
                    }
                    catch (HexLinkException e) when (e.Code == HexLinkErrors.NOT_FOUND)
                    {
                    }
                }

                lock (gate)
                {
                    if (!remoteObservedWhileWorking.Contains(wire) && remote.GetValueOrDefault(wire)?.Hash == theirs)
                        RemoveRemote(wire);
                    Agree(wire, null);
                }
            }
            else
            {
                if (bytes.Length > HexLinkFiles.MOST_READ)
                {
                    Skip(wire, $"it's over {HexLinkFiles.MOST_READ / 1024 / 1024} MB, a link doesn't carry it");
                    return;
                }

                TextInfo info = TextOf(bytes);
                HexLinkEol there = HexLinkEol.Unknown;
                if (info.Norm is not null && theirs is not null)
                {
                    // Only its line ends changed here since both agreed: nothing goes, this side's hash moves on
                    if (agreed?.Text is { } text && text == info.Norm)
                    {
                        lock (gate)
                            SetBase(wire, agreed with { Local = expectedLocal!, LocalEol = info.Eol });
                        Interlocked.Increment(ref eolOnly);
                        Notify();
                        return;
                    }

                    there = agreed?.RemoteEol ?? HexLinkEol.Unknown;
                    bool known = there is HexLinkEol.Lf or HexLinkEol.Crlf;
                    HexLinkTreeFile? said;
                    lock (gate)
                        said = remote.GetValueOrDefault(wire);
                    if (!known && said is { Text: { } saidText } && said.Hash == theirs)
                    {
                        known = true;
                        // What the other side said of its file (a peer that says its text and line ends): the same text
                        // is nothing to send, otherwise it goes in its line ends, or what most files there have
                        if (saidText == info.Norm)
                        {
                            lock (gate)
                                SetBase(wire, new HexLinkSyncAgreed(expectedLocal!, theirs, saidText, info.Eol, EolIn(said.Eol)));
                            Interlocked.Increment(ref eolOnly);
                            Notify();
                            return;
                        }

                        there = EolIn(said.Eol) is HexLinkEol.Lf or HexLinkEol.Crlf ? EolIn(said.Eol) : Most(here: false);
                    }

                    if (!known)
                    {
                        // What the other side has isn't known by its line ends (a base from before they were kept, or
                        // one agreed by hash alone), so it's read: the same but for line ends is nothing to send
                        HexLinkFile now = await Fetch(wire, stop);
                        if (now.Hash != theirs)
                        {
                            lock (gate)
                                There(wire, now.Hash);
                            Again(wire);
                            return;
                        }

                        if (TrySettleEolOnly(wire, bytes, now.Bytes, countEol: true))
                            return;

                        there = TextOf(now.Bytes).Eol;
                    }
                }
                else if (theirs is null && info.Norm is not null)
                {
                    // A new file there goes exactly as it is
                    there = HexLinkEol.Unknown;
                }

                byte[] sending = Converted(bytes, info, there);
                await PushPacked(wire, theirs, sending, tree.Mode(full), stop, heldSubmission);
                lock (gate)
                    SetBase(wire, AgreedOf(bytes, sending) with { Executable = tree.Mode(full) });
                KeepBase(bytes);
            }

            if (submission is not null)
                ForgetHeldSubmission(wire, submission);
            Interlocked.Increment(ref sent);
            Notify();
        }
        catch (HexLinkException e) when (EditorDirty(e))
        {
            await HoldEditorConflict(wire, full, null, "unsaved changes on the other device", stop);
        }
        catch (HexLinkException e) when (e.Code is HexLinkErrors.CONFLICT or HexLinkErrors.NOT_FOUND)
        {
            // A failed read or compare can be a lock or loss of access. Only the tree watcher can confirm deletion.
            Again(wire, e.Message);
        }
        catch (HexLinkException e) when (e.Code == HexLinkErrors.NOT_ALLOWED)
        {
            if (HexLinkData.Bool(e.Detail as JsonObject, "held") == true)
                RecordHeldOffer(wire, expectedLocal);
            else
                HandlePushNotAllowed(wire, grantedAt, e);
        }
    }

    private static bool EditorDirty(HexLinkException e) =>
        e.Code == HexLinkErrors.CONFLICT && e.Detail is JsonObject detail && HexLinkData.Bool(detail, "editor_dirty") == true;

    private async Task HoldEditorConflict(string wire, string full, byte[]? bytes, string kind, CancellationToken stop)
    {
        string? copy = null, hash = null;
        if (bytes is not null)
        {
            (string copyFull, copy) = Beside(full, wire);
            using var allowed = ReceiveLease(stop);
            hash = await HexLinkFiles.CompareAndReplace(copyFull, copy, null, bytes, allowed?.Token ?? stop);
        }
        await CommitConflictAsync(wire, full, kind, copy, hash, stop);
    }

    // Both changed since they agreed: nothing overwritten, the other side's version put beside this one's, the path
    // held until somebody picks a side
    private async Task Conflict(string wire, string full, string? mine, string? theirs, CancellationToken stop)
    {
        string kind = mine is null ? "deleted here, changed there" : theirs is null ? "changed here, deleted there" : "changed on both";
        string? copy = null, copyHash = null;
        if (mine is not null && theirs is not null)
        {
            HexLinkFile file = await Fetch(wire, stop);
            byte[]? local = await ReadLocal(full, stop);
            if (file.Hash != theirs)
            {
                Again(wire);
                return;
            }

            if (local is null || HexLinkFiles.Hash(local) != mine)
            {
                Again(wire);
                return;
            }

            // The same, or the same but for line ends (a CRLF checkout against an LF one): agreed as each side has it
            if (TrySettleEolOnly(wire, local, file.Bytes, mine != file.Hash))
                return;

            (string copyFull, copy) = Beside(full, wire);
            using var allowed = ReceiveLease(stop);
            copyHash = await HexLinkFiles.CompareAndReplace(copyFull, copy, null, file.Bytes, allowed?.Token ?? stop);
        }

        await CommitConflictAsync(wire, full, kind, copy, copyHash, stop);
    }

    // Where the other side's version of a file in conflict goes: name.theirs-device.ext beside it, numbered past any
    // copy already there, never over one
    private (string Full, string Wire) Beside(string full, string wire)
    {
        string directory = Path.GetDirectoryName(full)!, name = Path.GetFileName(full);
        string extension = Path.GetExtension(name), stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length == 0)
        {
            // .gitignore and the like, the whole name is the stem
            stem = name;
            extension = string.Empty;
        }

        string parent = wire[..wire.LastIndexOf('/')];
        for (int n = 1; ; n++)
        {
            string made = $"{stem}{THEIRS}{slug}{(n == 1 ? string.Empty : "-" + n)}{extension}";
            string at = Path.Combine(directory, made);
            if (!File.Exists(at) && !Directory.Exists(at))
                return (at, parent + "/" + made);
        }
    }
}
