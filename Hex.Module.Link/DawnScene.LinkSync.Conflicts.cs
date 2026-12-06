using Horizon.UI.Components;

namespace Hex.Module.Link;

// Sync state notifications, Git alignment prompts, and conflict resolution.
internal sealed partial class LinkController
{
    /* What's said of a sync as it moves */

    // On the editor's thread, a sync moved: a card when it waits on git or a file came into conflict, a line when it failed
    private void LinkSyncMoved(LinkSyncEntry entry)
    {
        linkDirty = true;
        LinkRemoteHoldsRebuild();
        if (entry.Sync is not { } sync)
            return;
        lock (linkSyncGate)
        {
            if (!linkSyncs.TryGetValue(LinkSyncKey(entry.DeviceId, entry.Folder), out LinkSyncEntry? kept) || kept != entry)
                return;
        }

        LinkReportSync(entry.DeviceId);
        HexLinkSyncState state = sync.State;
        if (state != entry.Said)
        {
            entry.Said = state;
            LinkClearRecoveredSyncError(entry.DeviceId, entry.Folder, state);
            if (state == HexLinkSyncState.NeedsGit)
                LinkSyncAskGit(entry, sync);
            else if (state == HexLinkSyncState.Failed)
                LinkSaySyncError(entry.DeviceId, entry.DeviceName, entry.Folder, sync.Why);
            else if (state == HexLinkSyncState.PullOnly)
                Say(Said("link.sync_pull_only", ("folder", entry.Folder), ("device", entry.DeviceName)));
            else if (state is HexLinkSyncState.Syncing or HexLinkSyncState.Idle && entry.GitCard is { } card)
            {
                card.Close();
                entry.GitCard = null;
            }
        }

        var fresh = new List<HexLinkSyncConflict>();
        foreach (HexLinkSyncConflict conflict in sync.Conflicts)
        {
            if (entry.Announced.Add(conflict.Path + "\n" + conflict.Copy))
                fresh.Add(conflict);
        }

        // Several at once are one card that opens the picker, one at a time each has its own
        // and once there is a card for several, more that come are counted in it rather than stacked beside it
        bool grouped = linkConflictCards.TryGetValue(entry.DeviceId + "\n" + LINK_CONFLICT_GROUP, out UINotification? group) && !group.Closed;
        if (fresh.Count > 1 || grouped && fresh.Count > 0)
            LinkSyncAnnounceConflicts(entry, fresh);
        else if (fresh.Count == 1)
            LinkSyncAnnounceConflict(entry, fresh[0]);

        // A conflict resolved (here or by both sides coming to the same thing) is said again if it comes back
        entry.Announced.RemoveWhere(said => !sync.Conflicts.Any(conflict => conflict.Path + "\n" + conflict.Copy == said));

        // The card of a conflict that's settled goes with it, however it was settled
        if (linkConflictCards.Count > 0)
        {
            foreach (string said in linkConflictCards.Keys.Where(key => key.StartsWith(entry.DeviceId + "\n", StringComparison.Ordinal)
                && (key == entry.DeviceId + "\n" + LINK_CONFLICT_GROUP ? sync.Conflicts.Count == 0
                    : !sync.Conflicts.Any(conflict => entry.DeviceId + "\n" + conflict.Path + "\n" + conflict.Copy == key))).ToArray())
            {
                linkConflictCards.Remove(said, out UINotification? settled);
                settled?.Close();
            }
        }

        LinkSyncCountGroup(entry, sync.Conflicts.Count);
    }

    private readonly Dictionary<string, UINotification> linkConflictCards = [];

    // The two sides have different commits checked out. Offer a safe fast-forward to the host.
    private void LinkSyncAskGit(LinkSyncEntry entry, HexLinkSync sync)
    {
        entry.GitCard?.Close();
        string device = entry.DeviceName, folder = entry.Folder, id = entry.DeviceId;
        entry.GitCard = toasts.Show(Said("link.sync_needs_git", ("folder", folder), ("device", device), ("why", sync.Why ?? string.Empty)), "warning", null, 0.0f,
            (Said("link.provision.align_button", ("device", device)), () =>
            {
                entry.GitCard?.Close();
                entry.GitCard = null;
                LinkAlignWorkspaceCommand(id, folder);
            }),
            (Said("link.sync_anyway"), () =>
            {
                entry.GitCard?.Close();
                entry.GitCard = null;
                _ = LinkSyncStart(id, folder, force: true);
            }));
    }

    // A file both sides changed: a card naming it and the copy of theirs beside it, to look at the two or pick a side
    private void LinkSyncAnnounceConflict(LinkSyncEntry entry, HexLinkSyncConflict conflict)
    {
        string id = entry.DeviceId, path = conflict.Path;
        string device = LinkNameOf(id, entry.DeviceName);
        string text = conflict.Copy is { } copy
            ? Said("link.sync_conflict", ("name", Path.GetFileName(path)), ("device", device), ("copy", copy[(copy.LastIndexOf('/') + 1)..]))
            : Said("link.sync_conflict_deleted", ("path", path), ("device", device), ("kind", conflict.Kind));
        UINotification? card = null;
        var buttons = new List<(string Label, Action Pressed)>();
        // At most three: keep, use theirs, compare (the merge editor, or the difference where there's no copy to merge)
        buttons.Add((Said("link.conflict_merge"), () => LinkOpenConflictMerge(id, path)));
        buttons.Add((Said("link.sync_keep_mine"), () =>
        {
            card?.Close();
            LinkResolveSaying(id, path, HexLinkSyncKeep.Mine);
        }));
        buttons.Add((Said("link.sync_keep_theirs", ("device", device)), () =>
        {
            card?.Close();
            LinkResolveSaying(id, path, HexLinkSyncKeep.Theirs);
        }));
        card = toasts.Show(text, "warning", null, 0.0f, [.. buttons]);
        linkConflictCards[id + "\n" + path + "\n" + conflict.Copy] = card;
        Note(text, error: false);
    }

    /* Conflicts */

    /// <summary>
    /// A file in conflict settled, this machine's version sent over the other's (mine) or the other's written here
    /// (theirs), the copy beside it gone. Null when it's done, why when it isn't. From any thread.
    /// </summary>
    internal async Task<string?> LinkResolve(string deviceId, string path, HexLinkSyncKeep keep)
    {
        if (LinkSyncOfPath(deviceId, path) is not { } sync)
            return Said("link.sync_none_for", ("path", path));
        CancellationToken cancel = linkCancel?.Token ?? default;

        // A file open in a shared document is settled through it: the room refuses a write it hasn't saved itself, so the
        // chosen side's text goes into the room and is saved there, and the sync then finds both sides agreeing
        string? side = await LinkSharedOpen(path) ? await sync.ConflictSideText(path, keep, cancel) : null;
        string? why = side is not null
            ? await LinkSettleOn(sync, path, side, cancel, () => sync.Resolve(path, keep, cancel))
            : await sync.Resolve(path, keep);
        if (why is null)
            PostLink(() => LinkCloseConflictCards(deviceId, path));
        linkDirty = true;
        LinkMoved();
        return why;
    }

    // The "changed on both ... nothing was overwritten" cards of a path (or, with no path, of a device and folder prefix)
    // closed however the conflict was settled: the card buttons, hex_link_sync resolve, the merge editor or a sync stopped
    private void LinkCloseConflictCards(string deviceId, string pathOrFolder, bool folder = false)
    {
        string head = deviceId + "\n" + pathOrFolder + (folder ? "/" : "\n");
        foreach (string key in linkConflictCards.Keys.Where(key => key.StartsWith(head, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            linkConflictCards.Remove(key, out UINotification? card);
            card?.Close();
        }
    }

    // Resolved from a card, what came of it said
    private void LinkResolveSaying(string deviceId, string path, HexLinkSyncKeep keep) => _ = Task.Run(async () =>
    {
        string? why;
        try
        {
            why = await LinkResolve(deviceId, path, keep);
        }
        catch (Exception e) when (e is IOException or HexLinkException or InvalidOperationException)
        {
            why = e.Message;
        }

        PostLink(() =>
        {
            if (why is null)
            {
                string device = LinkSyncOfPath(deviceId, path) is { } synced ? LinkNameOf(deviceId, synced.Device.Name) : string.Empty;
                LinkNotifyResolved(deviceId, path, Said(keep == HexLinkSyncKeep.Mine ? "link.sync_resolved_mine" : "link.sync_resolved_theirs",
                    ("name", Path.GetFileName(path)), ("device", device)));
            }
            else
                LinkResolveRefused(deviceId, path, keep, why);
        });
    });

    /// <summary>
    /// A file in conflict and the other machine's version of it put beside it, in Hex's diff, theirs taken out and
    /// mine put in. On the editor's thread. False when there's no such conflict or no copy to look at.
    /// </summary>
    internal bool LinkOpenConflictDifference(string deviceId, string path)
    {
        // Never a diff or a marker file of its own: the one Link merge editor, which saves to the real file
        if (LinkSyncOfPath(deviceId, path) is not { } sync || sync.Conflicts.All(each => each.Path != path))
            return false;
        LinkOpenConflictMerge(deviceId, path);
        return true;
    }
}

/// <summary>
/// A sync as the Link window shows it: the device and folder, where it is, its line, why it's stopped or pull-only,
/// how many files went each way, how many are in conflict and how many don't travel.
/// </summary>
internal sealed record LinkSyncShown(string DeviceId, string DeviceName, string Folder, HexLinkSyncState State, string Summary, string? Why,
    int Sent, int Received, int Conflicts, int Skipped, bool PullOnly,
    int FilesDone = 0, int FilesTotal = 0, long BytesDone = 0, long BytesTotal = 0, int Queued = 0, string? Detail = null, int Held = 0, string? GitFollowIssue = null);

/// <summary>A file in conflict as the Link window lists it, the device and folder it's synced with, its wire path, what happened and the copy of theirs beside it.</summary>
internal sealed record LinkConflictShown(string DeviceId, string DeviceName, string Folder, string Path, string Kind, string? Copy);
