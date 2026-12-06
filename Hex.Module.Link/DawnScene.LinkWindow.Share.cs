using System.Globalization;
using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Link;

// What Link's window shows of the code shared with linked devices (docs/hex-link-plan.md, 5.3 to 5.5), over what the
// sharing part keeps (DawnScene.LinkSync, DawnScene.LinkGit). Under each connected device a row for each workspace
// folder both machines have open: how its sync is doing in a word and a line, how many files went each way, whether
// it only pulls (the other doesn't let this one write there), and Start or Stop, with Sync Anyway when the two have
// different commits checked out. Then every file in conflict, with Keep Mine, Take Theirs and Open Difference, and the
// changes other devices offered, with Apply, Keep as File and Discard. Nothing of it is there while nothing's shared.
internal sealed partial class LinkController
{
    // The part of the window the conflicts and offered changes are in, made again with the rest
    private StackPanel? linkWindowShare;

    /// <summary>The folders a linked device and this machine both have open, by name, what a sync can be of.</summary>
    private List<string> LinkSharedFolders(HexLinkPeer peer, HashSet<string>? localNames = null)
    {
        HashSet<string> here = localNames ?? new HashSet<string>(explorer.workspace.Folders.Select(folder => Path.GetFileName(folder.TrimEnd('/', '\\'))), StringComparer.OrdinalIgnoreCase);
        var shared = new List<string>();
        foreach (HexLinkFolder folder in peer.Workspace.Folders)
        {
            if (here.Contains(folder.Name) && !shared.Contains(folder.Name, StringComparer.OrdinalIgnoreCase))
                shared.Add(folder.Name);
        }
        return shared;
    }

    private HexLinkFolder? LinkProvisionedLocalIn(IReadOnlyList<ProvisionedFolder> bindings, string deviceId, string name)
    {
        for (int i = 0; i < bindings.Count; i++)
        {
            ProvisionedFolder binding = bindings[i];
            if (binding.DeviceId == deviceId && PlatformPaths.Comparer.Equals(binding.Folder.Name, name) && Directory.Exists(binding.Folder.Path))
                return LinkSystemFilePolicy(binding.Folder);
        }
        return null;
    }

    /// <summary>A connected device's sync rows, a folder each, put under its card's rights.</summary>
    private void LinkDeviceSyncRows(StackPanel column, HexLinkPeer peer, in LinkDevicesDrawCache cache)
    {
        List<string> folders = LinkSharedFolders(peer, cache.LocalFolderNames);
        IReadOnlyList<LinkSyncShown> syncs = cache.Syncs;
        IReadOnlyList<LinkSyncShown> ownerSyncs = LinkRemoteSyncs(peer);
        var paused = LinkPausedSyncs(peer, cache.SyncChoices).ToDictionary(choice => choice.Folder, choice => choice.Reason, PlatformPaths.Comparer);
        foreach (string folder in paused.Keys)
        {
            if (!folders.Contains(folder, PlatformPaths.Comparer))
                folders.Add(folder);
        }
        // A sync kept for a folder that isn't open on both now still shows, to be stopped
        foreach (LinkSyncShown kept in syncs.Concat(ownerSyncs))
        {
            if (kept.DeviceId.Equals(peer.Device.Id, StringComparison.OrdinalIgnoreCase) && !folders.Contains(kept.Folder, StringComparer.OrdinalIgnoreCase))
                folders.Add(kept.Folder);
        }

        if (folders.Count == 0)
        {
            column.Add(LinkLine(Said("link.devices_sync_none")));
            return;
        }
        column.Add(new Label { Text = Said("link.sync_heading"), TextScale = LINK_SMALL, Bold = true, Align = Origin.Left, Fill = UIFill.Horizontal, Tooltip = Said("link.sync_hint") });
        foreach (string folder in folders)
        {
            LinkSyncShown? sync = syncs.FirstOrDefault(each => each.DeviceId.Equals(peer.Device.Id, StringComparison.OrdinalIgnoreCase) && each.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase));
            LinkSyncShown? owner = sync is null || sync.State is HexLinkSyncState.Off or HexLinkSyncState.Failed
                ? ownerSyncs.FirstOrDefault(each => each.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase) && each.State != HexLinkSyncState.Off)
                : null;
            column.Add(LinkSyncRow(peer, folder, owner ?? sync, cache, reportedByOwner: owner is not null,
                pausedOn: (sync is null or { State: HexLinkSyncState.Off }) && owner is null ? paused.GetValueOrDefault(folder) : null));
        }
    }

    // A folder's sync with a device: its name and state, what it says, the counts, and its buttons
    private UIComponent LinkSyncRow(HexLinkPeer peer, string folder, LinkSyncShown? sync, in LinkDevicesDrawCache cache,
        bool reportedByOwner = false, string? pausedOn = null)
    {
        string id = peer.Device.Id;
        var holder = new StackPanel { Spacing = 2.0f, Fill = UIFill.Horizontal, Padding = new UIEdges(12, 0, 0, 0) };
        var row = holder.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8.0f, Fill = UIFill.Horizontal, Size = new Vector2(0, LINK_ROW) });
        Label folderLabel = row.Add(new Label { Text = $"$(folder) [b]{UIRichText.Literal(OneLine(folder, 25))}[/b]", TextScale = LINK_TEXT, Anchor = Origin.Left, Pivot = Origin.Left, Align = Origin.Left, Tooltip = folder });
        HexLinkSyncState state = sync?.State ?? HexLinkSyncState.Off;
        // Paused over there: the card says who paused it, whatever this side's engine says
        bool pausedThere = peer.PausedSyncFolders.Any(pause => PlatformPaths.Comparer.Equals(pause.Folder, folder));
        // Nothing is said of a folder that isn't syncing: its button says what to do. "Up to date" is only said when it is
        bool differ = state == HexLinkSyncState.Idle && sync is { Conflicts: > 0 };
        // One state at a time: the card's Needs you leads when files are in conflict here, and where the other device runs the
        // sync it is "sorting out" the files, so the row doesn't also say they differ
        bool needsYou = cache.DevicesWithConflicts.Contains(id);
        bool sorting = reportedByOwner && sync is { Conflicts: > 0 };
        if ((pausedThere || pausedOn is not null || state != HexLinkSyncState.Off) && !needsYou && !sorting)
            row.Add(new Badge
            {
                Text = pausedThere ? Said("link.sync_paused_by", ("device", OneLine(LinkNameOf(id, peer.Device.Name), 30)))
                    : pausedOn is not null ? Said("link.sync_paused")
                    : differ ? Said(sync!.Conflicts == 1 ? "link.devices_files_differ_one" : "link.devices_files_differ", ("count", sync.Conflicts.ToString(CultureInfo.InvariantCulture)))
                    : Said("link.sync_state_" + state.ToString().ToLowerInvariant()),
                Tone = differ ? UIBadgeTone.Warning : state switch
                {
                    HexLinkSyncState.Idle => UIBadgeTone.Success,
                    HexLinkSyncState.Syncing or HexLinkSyncState.Comparing => UIBadgeTone.Info,
                    HexLinkSyncState.NeedsGit or HexLinkSyncState.PullOnly => UIBadgeTone.Warning,
                    HexLinkSyncState.Failed => UIBadgeTone.Danger,
                    _ => UIBadgeTone.Neutral
                },
                Colour = state is HexLinkSyncState.Syncing or HexLinkSyncState.Comparing ? LinkBadgeInfoColour : null,
                Dot = true, TextScale = LINK_SMALL, Anchor = Origin.Left, Pivot = Origin.Left,
                Tooltip = differ ? Said("link.devices_files_differ_tip") : string.Empty
            });
        if (!reportedByOwner && sync is { PullOnly: true } && state != HexLinkSyncState.PullOnly)
            row.Add(new Badge { Text = Said("link.sync_state_pullonly"), Tone = UIBadgeTone.Warning, TextScale = LINK_SMALL, Anchor = Origin.Left, Pivot = Origin.Left, Tooltip = Said("link.sync_pull_only_tip") });
        if (reportedByOwner)
            holder.Add(LinkLine(sorting && !needsYou
                ? Said(sync!.Conflicts == 1 ? "link.devices_owner_sorting_one" : "link.devices_owner_sorting", ("device", LinkNameOf(id, peer.Device.Name)), ("n", sync.Conflicts.ToString(CultureInfo.InvariantCulture)))
                : Said("link.devices_sync_runs_there", ("device", LinkNameOf(id, peer.Device.Name)))));
        // What moved is a detail, not a second state: in the folder's tooltip, with the files that don't travel
        if (sync is not null && (sync.Sent != 0 || sync.Received != 0 || sync.Skipped != 0))
        {
            var parts = new List<string>(3);
            if (sync.Sent != 0)
                parts.Add(Said("link.sync_count_sent", ("n", sync.Sent.ToString(CultureInfo.InvariantCulture))));
            if (sync.Received != 0)
                parts.Add(Said("link.sync_count_received", ("n", sync.Received.ToString(CultureInfo.InvariantCulture))));
            if (sync.Skipped != 0)
                parts.Add(Said("link.sync_count_skipped", ("n", sync.Skipped.ToString(CultureInfo.InvariantCulture))));
            folderLabel.Tooltip = folder + "\n" + string.Join(" · ", parts);
            if (!reportedByOwner && sync.Skipped > 0)
                folderLabel.Tooltip += "\n" + Said("link.sync_skipped_tip") + "\n" + string.Join("\n", LinkSyncSkipped(id, folder).Take(20).Select(each => each.ToString()));
        }

        bool running = state is HexLinkSyncState.Comparing or HexLinkSyncState.Syncing or HexLinkSyncState.Idle or HexLinkSyncState.PullOnly or HexLinkSyncState.NeedsGit;
        if (!reportedByOwner)
        {
            if (running)
                row.Add(LinkButton(Said("link.sync_stop"), "debug-pause", () => LinkSyncStop(id, folder))).Tooltip = Said("link.tip_pause_sync");
            else
            {
                Button go = row.Add(LinkButton(Said(pausedOn is not null ? "link.sync_resume" : state == HexLinkSyncState.Failed ? "link.devices_try_now" : "link.sync_start"),
                    "sync", () => LinkSyncGo(id, folder, force: false)));
                go.Enabled = HexLinkAllowed.Has(peer.Granted, HexLinkRights.View);
                go.Primary = true;
            }
            if (state == HexLinkSyncState.NeedsGit)
                row.Add(LinkButton(Said("link.sync_anyway"), "warning", () => LinkSyncGo(id, folder, force: true)));
        }

        if (sync is not null)
            DrawLinkSyncProgress(holder, sync);

        string? follow = sync?.GitFollowIssue;
        if (follow is not null)
            row.Add(LinkButton(Said("link.provision.align_button", ("device", peer.Device.Name)), "git-merge", () => LinkAlignWorkspaceCommand(id, folder)));
        string said = pausedOn ?? follow ?? sync?.Why ?? string.Empty;
        if (said.Length > 0)
            holder.Add(new Label { Text = UIRichText.Literal(said), TextScale = LINK_SMALL, Dim = true, Wrap = true, Align = Origin.Left, Fill = UIFill.Horizontal, Padding = new UIEdges(18, 0, 0, 0) });
        DrawLinkFolderHolds(holder, peer, folder);
        DrawLinkResolutions(holder, peer, folder);
        DrawLinkFolderAuthority(holder, peer, folder);
        LinkMissingRepositoryRow(holder, peer, folder, state);
        DrawLinkPrivateWorktreePresence(holder, peer, folder);
        DrawLinkPrivateWorktree(holder, folder, LinkProvisionedLocalIn(cache.Provisioned, peer.Device.Id, folder));
        return holder;
    }

    private void DrawLinkSyncProgress(StackPanel holder, LinkSyncShown sync)
    {
        int filesDone = 0, filesTotal = 0;
        long bytesDone = 0, bytesTotal = 0;
        int queued = 0;
        string? detail = null;
        LinkDeviceSyncProgress(sync, ref filesDone, ref filesTotal, ref bytesDone, ref bytesTotal, ref queued, ref detail);
        // A pass that's on keeps its bar from the first tick, empty until the counts come, so the row doesn't grow under the pointer
        bool passing = sync.State is HexLinkSyncState.Syncing or HexLinkSyncState.Comparing;
        if (filesTotal > 0 || bytesTotal > 0 || passing)
        {
            holder.Add(new ProgressBar
            {
                Size = new Vector2(0, 9), Fill = UIFill.Horizontal, ShowText = false,
                Progress = bytesTotal > 0 ? (float)((double)bytesDone / bytesTotal) : filesTotal > 0 ? (float)filesDone / filesTotal : 0.0f
            });
        }

        if (filesTotal > 0 || bytesTotal > 0)
        {
            var counts = new List<string>(3);
            if (filesTotal > 0)
                counts.Add(Said("link.devices_sync_progress", ("done", filesDone.ToString(CultureInfo.InvariantCulture)), ("total", filesTotal.ToString(CultureInfo.InvariantCulture))));
            if (bytesTotal > 0)
                counts.Add(Said("link.devices_sync_bytes", ("done", (bytesDone / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)),
                    ("total", (bytesTotal / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture))));
            if (queued > 0)
                counts.Add(Said("link.devices_sync_queue", ("count", queued.ToString(CultureInfo.InvariantCulture))));
            holder.Add(LinkLine(string.Join(" · ", counts)));
        }

        if (detail is { Length: > 0 })
            holder.Add(LinkLine(detail));
    }

    private void DrawLinkFolderAuthority(StackPanel holder, HexLinkPeer peer, string folder)
    {
        HexLinkAuthority? local = linkServices?.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(each.Name, folder))?.Authority;
        HexLinkAuthority? authority = local ?? peer.Workspace.Folders.FirstOrDefault(each => PlatformPaths.Comparer.Equals(each.Name, folder))?.Authority;
        if (authority is null)
            return;

        bool here = string.Equals(authority.DeviceId, LinkDevice?.Id, StringComparison.OrdinalIgnoreCase);
        holder.Add(LinkLine(here ? Said("link.devices_wins_here") : Said("link.devices_wins_there", ("device", LinkNameOf(authority.DeviceId)))))
            .Tooltip = Said("link.tip_source_of_truth");
        if (local is not null && !here)
            LinkActionRow(holder).Add(LinkButton(Said("link.authority_make"), "shield", () => ConfirmLinkFolderAuthority(folder, local)));
    }

    private void ConfirmLinkFolderAuthority(string folder, HexLinkAuthority previous)
    {
        if (LinkPeerOf(previous.DeviceId) is null or { IsClosed: true })
        {
            // The existing transfer command asks explicitly about taking over from an unavailable owner.
            LinkMakeAuthorityCommand(folder);
            return;
        }

        string confirm = Said("link.authority_make");
        Context.Windows.Ask(confirm, Said("link.devices_authority_confirm", ("folder", folder)),
            [Said("link.pair_cancel"), confirm], answer =>
            {
                if (answer == confirm)
                    LinkMakeAuthorityCommand(folder);
            }, risky: confirm);
    }

    // Worker A supplies counters for the active pass when the sync engine reports them.
    partial void LinkDeviceSyncProgress(LinkSyncShown sync, ref int filesDone, ref int filesTotal, ref long bytesDone, ref long bytesTotal, ref int queued, ref string? detail);

    // A sync started from the window, why it couldn't said
    private void LinkSyncGo(string deviceId, string folder, bool force)
    {
        IEnumerable<string> roots = linkServices?.Workspace.Folders
            .Where(local => PlatformPaths.Comparer.Equals(local.Name, folder)).Select(local => local.Path) ?? [];
        OfferLinkIgnoreFiles(roots, () => StartLinkSyncFromWindow(deviceId, folder, force));
    }

    private void StartLinkSyncFromWindow(string deviceId, string folder, bool force)
    {
        _ = Task.Run(async () =>
        {
            string? why;
            try
            {
                why = await LinkSyncStart(deviceId, folder, force, resume: true);
            }
            catch (Exception e)
            {
                why = e.Message;
            }

            if (why is not null)
                PostLink(() => LinkSaySyncError(deviceId, LinkNameOf(deviceId), folder, why));
        });
    }

    /// <summary>The conflicts and the changes offered, made again with the rest of the window.</summary>
    private void DrawLinkShare()
    {
        if (linkWindowShare is not { } share)
            return;
        ClearRows(share);
        IReadOnlyList<LinkPatchOffer> offered = LinkPatchesOffered;
        // The files in conflict are said once, on the card of their device (Needs you, with Resolve), and picked one by one
        // there, not listed a second time here with buttons of their own

        // The other devices' files open here, each opened again with a press
        IReadOnlyList<LinkRemoteShown> remote = LinkRemoteFiles;
        if (remote.Count > 0)
        {
            share.Add(LinkHeading(Said("link.remote_files_heading", ("count", remote.Count.ToString(CultureInfo.InvariantCulture)))));
            foreach (LinkRemoteShown file in remote)
            {
                var row = share.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8.0f, Fill = UIFill.Horizontal, Size = new Vector2(0, LINK_ROW) });
                string said = Said(file.CanEdit ? "link.remote_file" : "link.remote_file_read_only", ("device", LinkNameOf(file.DeviceId, file.DeviceName)));
                row.Add(new Label
                {
                    Text = $"[color:{HexColour(LinkDeviceTint(file.DeviceId, Skin))}]$(vm)[/color] [b]{UIRichText.Literal(file.Wire)}[/b]  {UIRichText.Literal(said)}",
                    TextScale = LINK_TEXT, Anchor = Origin.Left, Pivot = Origin.Left, Align = Origin.Left, Tooltip = file.Copy
                });
                if (file.MovedThere)
                    row.Add(new Badge { Text = Said("link.remote_file_moved"), Tone = UIBadgeTone.Warning, TextScale = 0.11f, Anchor = Origin.Left, Pivot = Origin.Left });
                string device = file.DeviceId, wire = file.Wire;
                row.Add(LinkButton(Said("link.remote_file_open"), "go-to-file", () =>
                {
                    // The person starts working in the file: the window gets out of the way
                    CloseLinkWindow();
                    _ = LinkOpenRemote(device, wire);
                }));
            }
        }

        if (offered.Count > 0)
        {
            share.Add(LinkHeading(Said("link.patches_heading", ("count", offered.Count.ToString(CultureInfo.InvariantCulture)))));
            foreach (LinkPatchOffer offer in offered)
                share.Add(LinkPatchRow(offer));
        }
    }

    // Changes another device offered: who, the title, how big, and what to do with them
    private UIComponent LinkPatchRow(LinkPatchOffer offer)
    {
        Panel card = StripedCard(LinkDeviceTint(offer.Device.Id, Skin));
        var column = card.Add(new StackPanel { Spacing = 4.0f, Fill = UIFill.Horizontal });
        int lines = offer.Diff.Count(c => c == '\n');
        column.Add(new Label
        {
            Text = $"[b]{UIRichText.Literal(OneLine(offer.Title, 120))}[/b]  {UIRichText.Literal(Said("link.patch_from", ("device", LinkNameOf(offer.Device.Id, offer.Device.Name)), ("lines", lines.ToString(CultureInfo.InvariantCulture))))}",
            TextScale = LINK_TEXT, Align = Origin.Left, Fill = UIFill.Horizontal
        });
        var buttons = column.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8.0f, Fill = UIFill.Horizontal, Size = new Vector2(0, LINK_ROW) });
        buttons.Add(LinkButton(Said("link.patch_apply"), "check", () => LinkPatchSaid(offer, "applied"))).Primary = true;
        buttons.Add(LinkButton(Said("link.patch_keep"), "save", () => LinkPatchSaid(offer, "kept")));
        buttons.Add(LinkButton(Said("link.patch_discard"), "trash", () => LinkPatchSaid(offer, "discarded")));
        return card;
    }

    // What the person did with offered changes, said as the sharing part says it
    private void LinkPatchSaid(LinkPatchOffer offer, string decision)
    {
        string said = LinkDecidePatch(offer, decision);
        if (said.Length > 0)
            Say(said);
        linkWindowStale = true;
    }
}
