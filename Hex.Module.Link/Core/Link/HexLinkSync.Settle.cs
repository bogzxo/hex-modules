using Hex.Core.Merge;

namespace Hex.Core;

internal sealed partial class HexLinkSync
{
    /// <summary>
    /// A conflict settled on the given text, whatever each side holds now: a side that already has it (line ends and a
    /// byte order mark aside) is left exactly as it is, the other is written with the text in its own encoding and line
    /// ends. This is what comes after the text went through a shared document, where the room saves the file itself and
    /// the editor refuses every other write; the sync then only finds both sides already agree. Null when it's done,
    /// why when it isn't (not a conflict, pull-only, a side moved again, a write the editor refused).
    /// </summary>
    public async Task<string?> ResolveToText(string wire, string resolved, CancellationToken cancel = default)
    {
        HexLinkSyncConflict? conflict;
        lock (gate)
        {
            if (!live || !ready)
                return Summary;
            if (!conflicts.TryGetValue(wire, out conflict))
                return $"{wire} isn't in conflict.";
        }

        try
        {
            string full = Jailed(wire);
            byte[]? local = await ReadLocal(full, cancel);
            if (local is null)
                return $"{wire} is missing here, keep one side instead.";
            HexLinkFile remoteFile = await Fetch(wire, cancel);

            // Each side is only written when its text isn't already the resolution, in its own line ends
            byte[]? localResolved = HexLinkMerge.EncodeLike(resolved, local);
            byte[]? remoteResolved = HexLinkMerge.EncodeLike(resolved, remoteFile.Bytes);
            if (localResolved is not { Length: <= HexLinkFiles.MOST_READ } || remoteResolved is not { Length: <= HexLinkFiles.MOST_READ })
                return "The resolved file is too large or its encoding changed.";

            bool localHolds = SameText(local, localResolved, ignoreUtf8Bom: true);
            bool remoteHolds = SameText(remoteFile.Bytes, remoteResolved, ignoreUtf8Bom: true);
            // Writing here is receiving, which View allows; writing there needs Edit and a peer that checks its writes
            if (!localHolds && !CanReceive)
                return "The replica currently has View only.";
            if (!remoteHolds && (pullOnly || !remoteCertified))
                return $"{peer.Device.Name} doesn't let this device write there, only theirs can be kept.";

            byte[] localNow = local, remoteNow = remoteFile.Bytes;
            if (!localHolds)
            {
                string? written = await ApplyLocal(full, wire, HexLinkFiles.Hash(local), localResolved, cancel, null);
                if (written != HexLinkFiles.Hash(localResolved))
                    return $"{wire} changed locally during the resolution.";
                localNow = localResolved;
                Interlocked.Increment(ref received);
            }

            if (!remoteHolds)
            {
                string written = await Asked(() => peer.Write(wire, remoteFile.Hash, remoteResolved, cancel), cancel);
                if (written != HexLinkFiles.Hash(remoteResolved))
                    return $"{wire} changed remotely during the resolution.";
                remoteNow = remoteResolved;
                Interlocked.Increment(ref sent);
            }

            lock (gate)
            {
                mergePreviews.Remove(wire);
                RemoveConflict(wire);
                SetBase(wire, AgreedOf(localNow, remoteNow));
            }

            await DropCopy(conflict, cancel);
            Save();
            Notify();
            return null;
        }
        catch (Exception e) when (e is HexLinkException or IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// The text of one side of a conflict as it is now, this device's file or the other's, so it can be put into a shared
    /// document. Null when that side is missing, isn't text or the path isn't in conflict.
    /// </summary>
    public async Task<string?> ConflictSideText(string wire, HexLinkSyncKeep keep, CancellationToken cancel = default)
    {
        bool theirs;
        lock (gate)
        {
            if (!live || !ready || !conflicts.ContainsKey(wire))
                return null;
            theirs = remote.ContainsKey(wire);
        }

        try
        {
            byte[]? bytes = keep == HexLinkSyncKeep.Mine
                ? await ReadLocal(Jailed(wire), cancel)
                : theirs ? (await Fetch(wire, cancel)).Bytes : null;
            return bytes is null ? null : HexLinkFiles.Decode(bytes)?.Text;
        }
        catch (Exception e) when (e is HexLinkException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// A conflict settled: <see cref="HexLinkSyncKeep.Mine"/> sends this side's version (or its delete) over the other's,
    /// <see cref="HexLinkSyncKeep.Theirs"/> writes the other's (or its delete) here. The copy put beside it goes when
    /// it's still what was put there. Null when it's done, why when it isn't (not a conflict, pull-only, the other side
    /// moved again).
    /// </summary>
    public async Task<string?> Resolve(string path, HexLinkSyncKeep keep, CancellationToken cancel = default)
    {
        HexLinkSyncConflict? conflict;
        HexLinkTreeFile? theirs;
        lock (gate)
        {
            if (!live || !ready)
                return Summary;
            if (insensitivePaths && (hereNames.Collides(path) || thereNames.Collides(path) ||
                (hereNames.Name(path) is { } here && here != path) || (thereNames.Name(path) is { } there && there != path)))
                return "The path collides with another spelling on this link.";
            conflicts.TryGetValue(path, out conflict);
            remote.TryGetValue(path, out theirs);
        }

        if (theirs?.Unavailable == true)
            return "The other device cannot read this file yet.";
        if (conflict is null)
            return $"{path} isn't in conflict.";
        if (keep == HexLinkSyncKeep.Mine && !remoteCertified)
            return UNCERTIFIED_WRITE_MESSAGE;
        if (keep == HexLinkSyncKeep.Mine && pullOnly)
            return $"{peer.Device.Name} doesn't let this device write there, only theirs can be kept.";
        if (keep == HexLinkSyncKeep.Theirs && !CanReceive)
            return "The replica currently has View only.";

        string full;
        try
        {
            full = Jailed(path);
        }
        catch (HexLinkException e)
        {
            return e.Message;
        }

        try
        {
            // What both sides have once it's done, null when neither has it; whichever way it goes it's written in the
            // receiver's line ends, those of the file it replaces there or what most files there use
            HexLinkSyncAgreed? agreed;
            byte[]? settled = null;
            byte[]? mine = await ReadLocal(full, cancel);
            // Both versions are kept so the resolve can be undone, see Undo: the losing one's bytes, and what this side's file is after
            byte[]? lost = null;
            string? resultHash = mine is null ? null : HexLinkFiles.Hash(mine);
            bool recordable = true;
            if (keep == HexLinkSyncKeep.Mine)
            {
                if (theirs?.Hash is not null)
                {
                    try
                    {
                        lost = (await Fetch(path, cancel)).Bytes;
                    }
                    catch (HexLinkException)
                    {
                        recordable = false;
                    }
                }

                if (mine is null)
                {
                    if (theirs?.Hash is { } there)
                        await Asked(() => peer.Delete(path, there, cancel), cancel);
                    agreed = null;
                }
                else
                {
                    if (mine.Length > HexLinkFiles.MOST_READ)
                        return $"{path} is over {HexLinkFiles.MOST_READ / 1024 / 1024} MB, a link doesn't carry it.";
                    TextInfo info = TextOf(mine);
                    HexLinkEol eol = HexLinkEol.Unknown;
                    if (info.Norm is not null)
                        eol = lost is not null ? TextOf(lost).Eol : HexLinkEol.Unknown;
                    byte[] sending = Converted(mine, info, eol);
                    await Asked(() => peer.Write(path, theirs?.Hash, sending, cancel), cancel);
                    agreed = AgreedOf(mine, sending);
                    settled = mine;
                }

                Interlocked.Increment(ref sent);
            }
            else
            {
                if (theirs is null)
                {
                    if (!await ConfirmRemoteAbsent(path, cancel))
                        return UNCONFIRMED_DELETE_MESSAGE;
                    if (mine is not null)
                        await ApplyLocal(full, path, HexLinkFiles.Hash(mine), null, cancel, null);
                    resultHash = null;
                    agreed = null;
                }
                else
                {
                    HexLinkFile file = await Fetch(path, cancel);
                    HexLinkEol eol = mine is null ? HexLinkEol.Unknown : TextOf(mine).Eol;
                    byte[] written = Converted(file.Bytes, TextOf(file.Bytes), eol);
                    await ApplyLocal(full, path, mine is null ? null : HexLinkFiles.Hash(mine), written, cancel, null);
                    agreed = AgreedOf(written, file.Bytes);
                    settled = written;
                    lost = file.Bytes;
                    resultHash = HexLinkFiles.Hash(written);
                }

                Interlocked.Increment(ref received);
            }

            lock (gate)
            {
                RemoveConflict(path);
                if (agreed is null)
                    Agree(path, null);
                else
                    SetBase(path, agreed);
            }

            KeepBase(settled);
            if (recordable)
                resolutions?.Add(path, peer.Device.Name, peer.Device.Id, keep, mine, lost, resultHash);
            await DropCopy(conflict, cancel);
            Save();
            Notify();
            return null;
        }
        catch (HexLinkException e) when (e.Code == HexLinkErrors.CONFLICT)
        {
            return OpenTabMarked(e);
        }
        catch (HexLinkException e)
        {
            return e.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// <summary>A refusal's words, with the shared-open marker when an open tab (shared or plain) is what refused, so a window can offer to close it.</summary>
    internal static string OpenTabMarked(HexLinkException e) =>
        e.Detail is System.Text.Json.Nodes.JsonObject detail && HexLinkData.Bool(detail, "editor_dirty") == true && !IsSharedOpenRefusal(e.Message)
            ? e.Message + " " + SHARED_OPEN_MARKER
            : e.Message;

    // The copy put beside a file in conflict deleted, when it's still what was put there
    private async Task DropCopy(HexLinkSyncConflict conflict, CancellationToken cancel)
    {
        if (conflict.Copy is null || conflict.CopyHash is null)
            return;
        try
        {
            // A copy is the sync's own name, which Jailed refuses, so only the jail itself and the name are checked
            string full = HexLinkWorkspaceFiles.Resolve([folder], conflict.Copy);
            if (Path.GetFileName(full).Contains(THEIRS, StringComparison.OrdinalIgnoreCase))
                await ApplyLocal(full, conflict.Copy, conflict.CopyHash, null, cancel, null);
        }
        catch (Exception e) when (e is HexLinkException or IOException or UnauthorizedAccessException)
        {
        }
    }
}
