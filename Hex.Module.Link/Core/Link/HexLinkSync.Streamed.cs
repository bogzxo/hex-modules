using Hex.Core.Git;

namespace Hex.Core;

internal sealed partial class HexLinkSync
{
    private async Task<HexLinkTreeFile> ReadStreamedMetadata(string wire, string full, FileInfo info, CancellationToken cancel)
    {
        long length = info.Length;
        if (!peer.Session.SupportsBulk || length > HexLinkFileTransfer.MaximumLength)
            return new HexLinkTreeFile(wire, null, length);

        await using FileStream read = HexLinkFileTransfer.Read(full);
        string hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(read, cancel));
        if (read.Length != length)
            throw new IOException($"{wire} changed while Link read its hash.");
        return new HexLinkTreeFile(wire, hash, length, Executable: tree.Mode(full));
    }

    private async Task<bool> StreamedPathHadSharedBase(string wire, CancellationToken cancel)
    {
        if (!remoteCertified)
            return false;
        string relative = wire[folderPrefix.Length..];
        HeadRepository? repo = headRepositories.FirstOrDefault(each => relative.StartsWith(each.Prefix, StringComparison.Ordinal));
        if (repo?.Head is not { } head)
            return false;
        string directory = Path.Combine(tree.Root, repo.Prefix);
        GitResult listed = await Task.Run(() => GitProcess.Run(directory,
            ["--literal-pathspecs", "ls-tree", "-z", head, "--", relative[repo.Prefix.Length..]],
            cancel: cancel), cancel);
        if (!listed.Ok)
            throw new IOException($"Git could not confirm the shared base of {wire}: {listed.Why}");
        return listed.Output.Length != 0;
    }

    private async Task ReconcileStreamed(string wire, string full, HexLinkTreeFile? mine, HexLinkTreeFile? theirs,
        HexLinkSyncAgreed? agreed, HexLinkSyncConflict? held, CancellationToken cancel)
    {
        string? m = mine?.Hash, t = theirs?.Hash;
        if (held is null && agreed is not null && m == agreed.Local && t == agreed.Remote)
            return;
        if (m == t)
        {
            lock (gate)
            {
                Agree(wire, m);
                RemoveConflict(wire);
            }
            return;
        }
        if (held is not null)
            return;

        if (m == agreed?.Local)
        {
            await PullStreamed(wire, full, m, theirs, cancel);
        }
        else if (t == agreed?.Remote)
        {
            await PushStreamed(wire, full, mine, t, cancel);
        }
        else
        {
            HoldStreamedConflict(wire, "large file changed on both devices");
        }
    }

    private async Task<bool> ApplyFencedStream(string full, string wire, string? expected, Stream? content, long length,
        string? hash, CancellationToken cancel, bool? executable)
    {
        await using var lease = await HexLinkPublicationFence.ForRoot(full).EnterLive(cancel);
        if (DefersPublication(wire))
            return false;
        if (!PlatformPaths.Comparer.Equals(full, Jailed(wire)))
            throw new HexLinkException(HexLinkErrors.CONFLICT, "The streamed file path changed before it was written.");
        using var allowed = ReceiveLease(cancel);
        await ApplyStream(full, wire, expected, content, length, hash, allowed?.Token ?? cancel, executable);
        if (content is not null)
            tree.RememberMode(full, executable);
        return true;
    }

    private async Task PullStreamed(string wire, string full, string? expected, HexLinkTreeFile? theirs, CancellationToken cancel)
    {
        if (await ReconcileHold(wire, cancel))
            return;
        try
        {
            if (theirs is null)
            {
                if (!await RequireRemoteAbsent(wire, cancel))
                    return;
                if (expected is not null && !await ApplyFencedStream(full, wire, expected, null, 0, null, cancel, null))
                    return;
            }
            else
            {
                if (!peer.CanReadFilePacks)
                {
                    Skip(wire, "The peer cannot send a streamed file on this link.");
                    return;
                }
                Interlocked.Increment(ref reads);
                var transfer = new HexLinkFileTransfer(wire, theirs.Size, theirs.Hash!, Executable: theirs.Executable);
                string partial = transfer.PartialPath(Path.Combine(Path.GetDirectoryName(StateFile)!, "transfers"), tree.Root + "\n" + peer.Device.Id);
                await peer.ReadStreamedFile(transfer, partial, cancel);
                try
                {
                    await using (FileStream staged = HexLinkFileTransfer.Read(partial))
                    {
                        if (!await ApplyFencedStream(full, wire, expected, staged, transfer.Length, transfer.Hash, cancel, transfer.Executable))
                            return;
                    }
                }
                catch (HexLinkException e) when (e.Code == HexLinkErrors.INVALID_PARAMS)
                {
                    Again(wire, e.Message);
                    return;
                }
                finally
                {
                    HexLinkGit.TryDelete(partial);
                }
            }
        }
        catch (HexLinkException e) when (EditorDirty(e))
        {
            HoldStreamedConflict(wire, "unsaved changes in a local tab");
            return;
        }

        lock (gate)
        {
            if (theirs is null)
            {
                Agree(wire, null);
                RemoveRemote(wire);
            }
            else
            {
                SetBase(wire, Identical(theirs.Hash!) with { Executable = theirs.Executable });
                remote[wire] = theirs;
            }
        }
        Interlocked.Increment(ref received);
        Notify();
    }

    private async Task PushStreamed(string wire, string full, HexLinkTreeFile? mine, string? expected, CancellationToken cancel)
    {
        if (Holds?.IsHeld(wire) == true)
            return;
        if (!TryBeginPush(wire, out _))
            return;

        try
        {
            if (mine is null)
            {
                if (HexLinkTree.RegularFile(full, tree.Root) is not null)
                {
                    Again(wire);
                    return;
                }
                if (expected is not null)
                    await peer.DeleteStreamedFile(wire, expected, cancel);
            }
            else
            {
                await peer.WriteStreamedFile(new HexLinkFileTransfer(wire, mine.Size, mine.Hash!, expected, mine.Executable), full, cancel);
            }
        }
        catch (HexLinkException e) when (EditorDirty(e))
        {
            HoldStreamedConflict(wire, "unsaved changes in a remote tab");
            return;
        }

        lock (gate)
        {
            if (mine is null)
            {
                Agree(wire, null);
                RemoveRemote(wire);
            }
            else
            {
                SetBase(wire, Identical(mine.Hash!) with { Executable = mine.Executable });
                remote[wire] = mine;
            }
        }
        Interlocked.Increment(ref sent);
        Notify();
    }

    private void HoldStreamedConflict(string wire, string kind)
    {
        RecordConflict(wire, kind);
        Save();
        Notify();
    }

}
