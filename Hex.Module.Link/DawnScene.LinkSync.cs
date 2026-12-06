using Horizon.UI.Components;

namespace Hex.Module.Link;

// The working tree kept the same on this machine and a linked one (docs/hex-link-plan.md, 5.5): an agent here changes
// the code, the agent on the Mac builds it a moment later, and what it changes comes back the same way. Hex.Core's
// HexLinkSync does the syncing, a folder and a device at a time; this is where one is made, started, stopped, shown and
// resumed. The person turns it on (Link: Sync Folder with a device) or an agent does (hex_link_sync), the choice is kept
// in the settings folder's link folder per device and folder, so the sync starts again by itself when the device links
// again, and stops with the link.
//
// Incoming changes use the on-disk base and keep dirty tabs intact. Conflicts and commit differences are shown
// in the Link window with the actions that settle them.
internal sealed partial class LinkController
{
    // The file the person's (and the agents') choices of what's synced are kept in, in the settings folder's link folder
    private const string LINK_SYNC_CHOICES = "sync.json";

    // Where the syncs' states are kept, under the link data folder
    private const string LINK_SYNC_STATES = "sync";

    // How long hex_link_sync waits at most for a sync's first comparison or a flush
    private static readonly TimeSpan LINK_SYNC_PATIENCE = TimeSpan.FromMinutes(5);

    // The settings folder's link folder (or a self test's home), where the device's key, the known devices and the sync
    // choices are kept; set as Link starts
    private string linkKeys = string.Empty;

    // The syncs by device and folder, running or not, touched from the tools' threads as well as the editor's
    private Dictionary<string, LinkSyncEntry> linkSyncs { get => LazyInitializer.EnsureInitialized(ref field, static () => new(StringComparer.OrdinalIgnoreCase)); }
    private Lock linkSyncGate { get => LazyInitializer.EnsureInitialized(ref field, static () => new()); }

    /// <summary>One sync as this scene keeps it: the device and folder, the engine while there's a link for it, and what's been said of it.</summary>
    private sealed class LinkSyncEntry(string deviceId, string folder)
    {
        public string DeviceId { get; } = deviceId;
        public string Folder { get; } = folder;
        public string DeviceName { get; set; } = string.Empty;
        public HexLinkSync? Sync { get; set; }
        public Task? Starting { get; set; }
        public CancellationTokenSource? StartingCancel { get; set; }
        public HexLinkSyncState Said { get; set; } = HexLinkSyncState.Off;
        public HashSet<string> Announced { get; } = new(StringComparer.Ordinal);
        public UINotification? GitCard { get; set; }
    }

    private static string LinkSyncKey(string deviceId, string folder) => deviceId + "\n" + folder;

    /* What the Link window shows */

    /// <summary>The syncs of this Hex, by device and folder: those running and those that stopped (the link went, it failed, it waits on git).</summary>
    internal IReadOnlyList<LinkSyncShown> LinkSyncs
    {
        get
        {
            lock (linkSyncGate)
            {
                LinkSyncNamesCurrent();
                return [.. linkSyncs.Values.OrderBy(entry => entry.DeviceName, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.Folder, StringComparer.OrdinalIgnoreCase).Select(LinkSyncShownOf)];
            }
        }
    }

    // What each device is called now (a rename is told to the link), under linkSyncGate: the name a sync was made with goes stale
    private void LinkSyncNamesCurrent()
    {
        foreach (LinkSyncEntry entry in linkSyncs.Values)
        {
            if (link?.PeerOf(entry.DeviceId)?.Device.Name is { Length: > 0 } now)
                entry.DeviceName = now;
        }
    }

    private static LinkSyncShown LinkSyncShownOf(LinkSyncEntry entry)
    {
        HexLinkSync? sync = entry.Sync;
        if (sync is null)
            return new LinkSyncShown(entry.DeviceId, entry.DeviceName, entry.Folder, HexLinkSyncState.Off, $"Sync of {entry.Folder} with {entry.DeviceName} waits for it to link", null, 0, 0, 0, 0, false);
        return new LinkSyncShown(entry.DeviceId, entry.DeviceName, entry.Folder, sync.State, sync.Summary, sync.Why, sync.Sent, sync.Received, sync.Conflicts.Count, sync.Skipped.Count, sync.PullOnly,
            sync.FilesDone, sync.FilesTotal, sync.BytesDone, sync.BytesTotal, sync.Queued, sync.Detail, sync.Held, sync.GitFollowIssue);
    }

    /// <summary>The files in conflict across every sync, each with where the other machine's version was put beside it.</summary>
    internal IReadOnlyList<LinkConflictShown> LinkConflicts
    {
        get
        {
            var all = new List<LinkConflictShown>();
            lock (linkSyncGate)
            {
                LinkSyncNamesCurrent();
                foreach (LinkSyncEntry entry in linkSyncs.Values)
                {
                    if (entry.Sync is not { } sync)
                        continue;
                    foreach (HexLinkSyncConflict conflict in sync.Conflicts)
                        all.Add(new LinkConflictShown(entry.DeviceId, entry.DeviceName, entry.Folder, conflict.Path, conflict.Kind, conflict.Copy));
                }
            }

            return all;
        }
    }

    /// <summary>The files a sync leaves alone and why (too big, a name the other side can't take), for the window to list.</summary>
    internal IReadOnlyList<HexLinkSyncSkipped> LinkSyncSkipped(string deviceId, string folder) =>
        LinkSyncOf(deviceId, folder)?.Skipped ?? [];

    /// <summary>The engine of a device's folder's sync, null when there isn't one.</summary>
    private HexLinkSync? LinkSyncOf(string deviceId, string folder)
    {
        lock (linkSyncGate)
            return linkSyncs.TryGetValue(LinkSyncKey(deviceId, folder), out LinkSyncEntry? entry) ? entry.Sync : null;
    }

    /// <summary>The sync a wire path is under (its folder's, with that device), null when there's none.</summary>
    private HexLinkSync? LinkSyncOfPath(string deviceId, string wire) =>
        wire.IndexOf('/') is > 0 and var slash ? LinkSyncOf(deviceId, wire[..slash]) : null;

    /* Starting and stopping */

    /// <summary>
    /// A workspace folder synced with a linked device, from any thread: the engine made (or the one there taken again)
    /// and started, the choice kept so it starts again by itself when the device links again. Done when the first
    /// comparison is, the sync's state then says how it went. Null when it started (or was running), why when it
    /// couldn't (no such device linked, no such folder here or there). <paramref name="force"/> goes on when the two
    /// have different commits checked out.
    /// </summary>
    internal async Task<string?> LinkSyncStart(string deviceId, string folder, bool force = false, bool remember = true, bool automatic = false,
        bool boundEngine = false, CancellationToken cancel = default, bool resume = false)
    {
        if (link is not { } links || linkServices is not { } services)
            return Said("link.off");
        if (links.PeerOf(deviceId) is not { } peer || peer.IsClosed)
            return Said("link.sync_not_linked", ("device", LinkKnown.FirstOrDefault(known => known.Device.Id == deviceId)?.Device.Name ?? deviceId));
        if ((LinkProvisionedLocal(deviceId, folder) ?? services.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(each.Name, folder))) is not { } local)
            return Said("link.sync_no_folder_here", ("folder", folder));
        HexLinkAuthority? authority = services.FolderAuthorities.Of(local);
        HexLinkFolder? remote = peer.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(local.Name, each.Name));
        if (resume || remember || authority is not null || remote?.Authority is not null)
        {
            if (!await TryRefreshLinkWorkspace(peer).WaitAsync(cancel).ConfigureAwait(false))
                return Said("link.sync_authority_required", ("folder", local.Name));
            remote = peer.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(local.Name, each.Name));
        }
        // An existing checkout can opt into the same authenticated source as a workspace obtained through Get.
        // The source must advertise its own pin, the link must still permit View and a saved sync cannot replace a pin.
        if (authority is null && !boundEngine && (remember || LinkSyncChosen(deviceId).Contains(local.Name, PlatformPaths.Comparer)) &&
            remote?.Authority is { } advertised && advertised.DeviceId == peer.Device.Id &&
            services == linkServices && !peer.IsClosed && HexLinkAllowed.Has(peer.Granted, HexLinkRights.View))
        {
            await LinkDrainBoundEngine(deviceId, local.Name, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (services != linkServices || peer.IsClosed || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.View) ||
                !peer.Workspace.Folders.Any(each => PlatformPaths.Comparer.Equals(each.Name, local.Name) && each.Authority == advertised))
                return Said("link.sync_authority_required", ("folder", local.Name));
            try
            {
                authority = services.FolderAuthorities.Bind(local, advertised, HexLinkAuthorityProvenance.Provisioned);
                links.WorkspaceMoved();
            }
            catch (HexLinkException error)
            {
                return error.Message;
            }
        }
        bool pairedAuthority = authority is not null && remote?.Authority is not null;
        // A sync set up two-way (Sync Folder) stays two-way once its folder is pinned: the pin serves publication and claims
        // and the one engine of a legacy pair goes on, only a folder provisioned as a replica runs bound
        bool twoWay = pairedAuthority && !boundEngine && LinkSyncTwoWay(deviceId, local.Name);
        if (twoWay)
            pairedAuthority = false;
        if (LinkSyncPaused(deviceId).FirstOrDefault(pause => PlatformPaths.Comparer.Equals(pause.Folder, local.Name)) is { } localPause)
        {
            if (!resume)
                return LinkStoppedOn(localPause, LinkDevice?.Name ?? "this device");
        }
        if (!pairedAuthority && peer.PausedSyncFolders.FirstOrDefault(pause =>
                PlatformPaths.Comparer.Equals(pause.Folder, local.Name) && (resume || pause.By is not null)) is { } remotePause)
        {
            if (!resume || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.Steer))
                return LinkStoppedOn(remotePause, peer.Device.Name) + " " + Said("link.sync_start_there");
            try { await peer.ResumeLegacyPair(local.Name, cancel).ConfigureAwait(false); }
            catch (HexLinkException error) { return error.Message; }
        }
        if (boundEngine && !pairedAuthority)
            return Said("link.sync_authority_required", ("folder", local.Name));
        if (pairedAuthority && authority is not null)
        {
            if (authority != remote?.Authority || (authority.DeviceId != services.Device.Id && authority.DeviceId != peer.Device.Id))
                return Said("link.sync_authority_required", ("folder", local.Name));
            if (!boundEngine)
            {
                if (remember || resume)
                    LinkSyncRemember(deviceId, local.Name, on: true);
                if (authority.DeviceId == peer.Device.Id)
                    return await LinkStartBoundReplica(peer, local.Name, authority, cancel, resume);
                if (!resume && LinkSyncOf(deviceId, local.Name) is { State: HexLinkSyncState.Syncing or HexLinkSyncState.Idle })
                    return null;
                try
                {
                    await peer.ActivateSync(local.Name, authority, "recheck", cancel, resume);
                    return null;
                }
                catch (HexLinkException error)
                {
                    return error.Message;
                }
            }
            if (authority.DeviceId == peer.Device.Id
                ? HexLinkAllowed.Has(peer.Session.Connection.Rights, HexLinkRights.Edit)
                : !HexLinkAllowed.Has(peer.Granted, HexLinkRights.Edit))
                return "The link's rights changed before the sync engine started.";
        }

        Task starting;
        LinkSyncEntry entry;
        lock (linkSyncGate)
        {
            string key = LinkSyncKey(peer.Device.Id, local.Name);
            if (!linkSyncs.TryGetValue(key, out LinkSyncEntry? found))
                linkSyncs[key] = found = new LinkSyncEntry(peer.Device.Id, local.Name);
            entry = found;
            entry.DeviceName = peer.Device.Name;

            if (entry.Starting is { IsCompleted: false } already)
            {
                starting = already;
            }
            else if (entry.Sync is { } running && LinkSyncSamePeer(running, peer)
                && running.State is HexLinkSyncState.Syncing or HexLinkSyncState.Idle or HexLinkSyncState.PullOnly or HexLinkSyncState.Comparing)
            {
                starting = Task.CompletedTask;
            }
            else
            {
                entry.Sync?.Dispose();
                var sync = new HexLinkSync(peer, local with { Authority = pairedAuthority ? authority : null }, Path.Combine(linkData, LINK_SYNC_STATES))
                {
                    Holds = services.Holds(local),
                    ApplyLocal = LinkCompareAndReplace,
                    ApplyStream = LinkCompareAndReplaceStream,
                    RenameLocal = LinkRenameCase,
                    Excludes = () => services.Excludes,
                    TreeCacheDirectory = services.TreeCacheDirectory,
                    BoundAuthorityEngine = boundEngine && authority?.DeviceId == services.Device.Id,
                    BoundPullMirror = boundEngine && authority?.DeviceId == peer.Device.Id,
                    GitFollowEnabled = !pairedAuthority && !twoWay && (authority is not null || remote?.Authority is not null)
                        ? static () => false : LinkGitFollowChoice(local, peer, !automatic),
                    GitFollowData = linkData,
                    GitFollowAudited = detail => services.Audit("git", peer.Device, detail)
                };
                sync.Changed = () => PostLink(() => LinkSyncMoved(entry));
                entry.Sync = sync;
                entry.Announced.Clear();
                entry.Said = HexLinkSyncState.Off;
                var startingCts = CancellationTokenSource.CreateLinkedTokenSource(cancel, linkCancel?.Token ?? CancellationToken.None);
                entry.StartingCancel = startingCts;
                CancellationToken startToken = startingCts.Token;
                starting = entry.Starting = Task.Run(async () =>
                {
                    try
                    {
                        await LinkEnsureWorktreePublication();
                        LinkRestorePublicationDeferrals(sync);
                        startToken.ThrowIfCancellationRequested();
                        await sync.Start(force, startToken, automatic: automatic);
                        if (sync.PublicationPairReady)
                            LinkPublicationPairReady();
                    }
                    finally
                    {
                        lock (linkSyncGate)
                        {
                            if (ReferenceEquals(entry.StartingCancel, startingCts))
                                entry.StartingCancel = null;
                        }
                        startingCts.Dispose();
                    }
                });
            }
        }

        if (remember)
            LinkSyncRemember(peer.Device.Id, local.Name, on: true);
        await starting.WaitAsync(cancel);
        linkDirty = true;
        LinkMoved();
        return null;
    }

    // Whether a sync is of this link of a device (a link made again makes a peer of its own)
    private static bool LinkSyncSamePeer(HexLinkSync sync, HexLinkPeer peer) => sync.UsesPeer(peer) && !peer.IsClosed
        && sync.State is not HexLinkSyncState.Off and not HexLinkSyncState.Failed;

    /// <summary>A device's folder no longer synced, by the person or an agent, and not started again when it links. False when it wasn't.</summary>
    internal bool LinkSyncStop(string deviceId, string folder, string? stoppedBy = null)
    {
        LinkSyncEntry? entry;
        CancellationTokenSource? startingCancel = null;
        UINotification? gitCard = null;
        lock (linkSyncGate)
        {
            string key = LinkSyncKey(deviceId, folder);
            if (linkSyncs.Remove(key, out entry))
            {
                startingCancel = entry.StartingCancel;
                entry.StartingCancel = null;
                gitCard = entry.GitCard;
                entry.GitCard = null;
                entry.Sync?.Dispose();
            }
        }

        if (startingCancel is not null)
        {
            try { startingCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        LinkSyncRemember(deviceId, folder, on: false, stoppedBy: stoppedBy ?? Environment.UserName);
        PostLink(LinkRemoteHoldsRebuild);
        bool remote = LinkStopBoundReplica(deviceId, folder);
        if (entry is not null)
            LinkReportSync(deviceId);
        if (gitCard is not null)
            PostLink(gitCard.Close);
        PostLink(() => LinkCloseConflictCards(deviceId, folder, folder: true));
        LinkMoved();
        return entry is not null || remote;
    }

    // A device linked: the folders the person chose to sync with it started again
    private void LinkSyncResume(HexLinkPeer peer)
    {
        foreach (string folder in LinkSyncChosen(peer.Device.Id))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (linkServices is not { } services)
                        return;
                    var local = services.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(each.Name, folder));
                    var remote = peer.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(each.Name, folder));
                    if (local?.Authority is { } pin && remote?.Authority is not null && !LinkSyncTwoWay(peer.Device.Id, folder))
                    {
                        if (pin != remote.Authority || pin.DeviceId != peer.Device.Id)
                            return; // The replica requests activation after advertising its binding.
                    }
                    else if (peer.ChosenSyncFolders.Contains(folder, PlatformPaths.Comparer) &&
                        !LinkAutoSyncOwner(peer.Session.Connection.Dialled, peer.Session.Connection.Rights, peer.Granted))
                        return; // If both saved the legacy choice, the elected engine resumes.
                    if (await LinkSyncStart(peer.Device.Id, folder, remember: false, cancel: peer.Session.Closing) is { } why)
                        PostLink(() => Say(Said("link.sync_not_resumed", ("folder", folder), ("device", peer.Device.Name), ("why", why))));
                }
                catch (Exception e)
                {
                    PostLink(() => Say(Said("link.sync_not_resumed", ("folder", folder), ("device", peer.Device.Name), ("why", e.Message)), error: true));
                }
            });
        }
    }

    // Link going down: every sync stopped, its state kept, the choices left as they are for next time
    private void LinkSyncStopAll()
    {
        List<UINotification>? gitCards = null;
        List<CancellationTokenSource>? startingCancels = null;
        lock (linkSyncGate)
        {
            foreach (LinkSyncEntry entry in linkSyncs.Values)
            {
                if (entry.StartingCancel is { } startingCancel)
                {
                    (startingCancels ??= []).Add(startingCancel);
                    entry.StartingCancel = null;
                }
                entry.Sync?.Dispose();
                if (entry.GitCard is { } card)
                {
                    (gitCards ??= []).Add(card);
                    entry.GitCard = null;
                }
            }

            linkSyncs.Clear();
        }

        if (startingCancels is not null)
        {
            for (int i = 0; i < startingCancels.Count; i++)
            {
                try { startingCancels[i].Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
        if (gitCards is not null)
        {
            for (int i = 0; i < gitCards.Count; i++)
                gitCards[i].Close();
        }
        LinkSyncActivationStopAll();

        void CloseConflictsAndRebuild()
        {
            foreach (UINotification card in linkConflictCards.Values)
                card.Close();
            linkConflictCards.Clear();
            LinkRemoteHoldsRebuild();
        }
        if (unloaded)
            CloseConflictsAndRebuild();
        else
            PostLink(CloseConflictsAndRebuild);
    }
}
