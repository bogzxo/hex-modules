using System.Diagnostics;
using Horizon.UI.Components;

namespace Hex.Module.Link;

internal sealed partial class LinkController
{
    private readonly List<LinkLiveDocument> linkLiveWalk = [];

    private void UpdateLinkLiveDocuments(float dt)
    {
        if (linkServices is not { } services)
            return;
        // Which tabs could be shared is only looked at when what it depends on moved (the tabs, the link, where the others are),
        // and every few seconds otherwise to retry a join that was refused
        int scanStamp = HashCode.Combine(documents.Count, LinkVersion, linkLiveDocuments.Count, linkPresenceVersion);
        bool scanMoved = scanStamp != linkLiveScanStamp;
        if ((linkLiveScan -= dt) <= 0 || scanMoved)
        {
            linkLiveScanStamp = scanStamp;
            linkLiveScan = scanMoved ? 0.25f : 3f;
            foreach (HexDocument tab in documents)
                LinkLiveAutoOpen(services, tab);
        }
        if (linkLiveDocuments.Count == 0)
            return;
        // A copy to walk (closing one changes the dictionary), kept between ticks so an idle tick makes nothing
        linkLiveWalk.Clear();
        linkLiveWalk.AddRange(linkLiveDocuments.Values);
        foreach (var shared in linkLiveWalk)
        {
            if (!documents.Contains(shared.Tab))
            {
                LinkLiveDocumentClose(shared, false);
                continue;
            }
            if (!shared.Busy) shared.Wait -= dt;
            LinkLiveFlush(shared, urgent: shared.RevisionReply is not null || shared.Version != shared.Tab.Editor.Document.Version);
        }
    }

    private void LinkLiveFlush(LinkLiveDocument shared, bool urgent)
    {
        long now = Environment.TickCount64;
        if (linkServices is not { } services || shared.Busy || shared.Draft is not null || shared.HoldEditsForTest || !urgent && shared.Wait > 0)
            return;
        if (shared.RetryAt > now && !(shared.Offline && shared.OfflineLinkVersion != LinkVersion))
            return;

        var buffer = shared.Tab.Editor.Document;
        bool changed = shared.Version != buffer.Version;
        if (changed) shared.LastLocalChange = now;
        var replica = shared.Replica;
        bool localWork = changed || replica.HasPending || replica.Revision < replica.Head || shared.SaveRequested
            || shared.AgentEdits.Count > 0 || shared.UndoRequests.Count > 0;
        var wake = shared.RevisionReply;
        if (!urgent && !shared.Offline && !localWork && wake is null && now < shared.MaintenanceAt
            && shared.CheckedLinkVersion == LinkVersion
            && (shared.Room is not null || shared.Connection is { IsClosed: false })
            && (shared.RevisionWait is not null || shared.Connection == shared.RevisionWaitUnsupported))
        {
            if (now < shared.PresenceAt || document != shared.Tab
                || ((UITextPosition, UITextPosition, UITextPosition?)?)(buffer.Caret, buffer.Anchor, shared.Tab.Editor.PointerTextPosition) == shared.LastPresence)
            {
                shared.Wait = 0.05f;
                return;
            }
        }

        if (LiveFolder(shared.Wire) is { } folder && services.FolderAuthorities.Of(folder) is { } pin && pin != shared.Authority)
        {
            if (shared.Room is not null) services.Documents.Rooms.Close(shared.Wire);
            LinkLiveDraft(shared, "The folder's authority changed.");
            return;
        }
        shared.CheckedLinkVersion = LinkVersion;

        shared.Wait = 0.05f;
        var peer = shared.Room is null ? LinkLiveRoute(shared.Authority, shared.Connection) : null;
        if (peer != shared.Connection) LinkLiveStopRevisionWait(shared);
        if (shared.Room is null && (peer is null || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.View)))
        {
            LinkLiveStopRevisionWait(shared);
            if (!shared.Offline)
            {
                shared.Offline = true;
                linkPresenceDrawnHash = null;
                DrainAgentEdits(shared, "The shared document's owner is offline.");
                shared.Tab.Editor.RemoteCarets = [];
                tabsDirty = true;
                Say(Said("link.doc_offline", ("path", shared.Wire)));
            }
            if (peer is not null) shared.Tab.Editor.ReadOnly = true;
            shared.Connection = null;
            peer = null;
            if (shared.Version == buffer.Version && shared.UndoRequests.Count == 0)
            {
                shared.RetryAt = now + 1000;
                shared.OfflineLinkVersion = LinkVersion;
                return;
            }
        }

        LinkLiveReadRights(shared, peer);
        if (shared.AgentEdits.Count > 0 && (!replica.CanEdit || shared.Tab.Editor.ReadOnly))
        {
            DrainAgentEdits(shared, "This device no longer has Edit rights on the shared document.");
            localWork = changed || replica.HasPending || replica.Revision < replica.Head || shared.SaveRequested || shared.UndoRequests.Count > 0;
        }
        var cursor = document == shared.Tab ? (buffer.Caret, buffer.Anchor, shared.Tab.Editor.PointerTextPosition) :
            ((UITextPosition, UITextPosition, UITextPosition?)?)null;
        shared.RevisionReply = null;
        bool connecting = peer != shared.Connection;
        bool useReplay = wake is not null && !connecting && !localWork && (wake.Epoch, wake.Revision) == (replica.Epoch, replica.Revision);
        bool updatePresence = !useReplay && now >= shared.PresenceAt && (connecting || cursor != shared.LastPresence);
        if (!useReplay && !localWork && !updatePresence && !connecting && shared.MaintenanceAt > now)
        {
            LinkLiveStartRevisionWait(shared);
            return;
        }

        if (!useReplay)
        {
            // With the long-poll armed and nothing to do here, the authority pushes what happens (a reply to the wait wakes this
            // at once), so the step is only a slow keepalive and not one every quarter second
            bool pushed = !localWork && !updatePresence && !connecting && shared.RevisionWait is not null;
            bool unsupportedWait = peer is not null && peer == shared.RevisionWaitUnsupported;
            shared.MaintenanceAt = now + (pushed ? KEEPALIVE_MS : unsupportedWait ? 500 : 250);
        }
        shared.Busy = true;
        shared.ActiveStep = LinkLiveStep(shared, peer, changed ? buffer.Text : shared.Shown.Text, buffer.Version, cursor,
            !shared.Tab.Editor.ReadOnly, updatePresence, useReplay ? wake : null, SafeLinkCancelToken());
    }

    private void LinkLiveStartRevisionWait(LinkLiveDocument shared)
    {
        var peer = shared.Connection;
        if (shared.RevisionWait is not null || shared.RevisionWaitRetryAt > Environment.TickCount64 || shared.Room is null &&
            (peer is null || peer == shared.RevisionWaitUnsupported || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.View)))
            return;
        CancellationToken stop = SafeLinkCancelToken();
        if (stop.IsCancellationRequested) return;
        CancellationTokenSource lifetime;
        try { lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop); }
        catch (ObjectDisposedException) { return; }
        shared.RevisionWait = lifetime;
        _ = LinkLiveWaitForRevision(shared, peer, shared.Replica.Epoch, shared.Replica.Revision, shared.Replica.RosterVersion,
            shared.Saved?.Revision ?? -1, lifetime);
    }

    private static void LinkLiveStopRevisionWait(LinkLiveDocument shared)
    {
        var previous = shared.RevisionWait;
        shared.RevisionWait = null;
        shared.RevisionReply = null;
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task LinkLiveWaitForRevision(LinkLiveDocument shared, HexLinkPeer? peer, Guid epoch, long revision,
        long roster, long knownSaved, CancellationTokenSource lifetime)
    {
        HexDocExchange? reply = null;
        bool timedOut = false, unsupported = false, failed = false;
        long arrived = 0;
        try
        {
            reply = shared.Room is { } room
                ? await Task.Run(() => room.WaitForRevision(shared.Authority.DeviceId, shared.Tab, epoch, revision,
                    lifetime.Token, roster, knownSaved), lifetime.Token).ConfigureAwait(false)
                : await peer!.WaitForDocumentRevision(shared.Wire, epoch, revision, lifetime.Token,
                    LinkLiveRelay(shared.Authority, peer), roster, knownSaved).ConfigureAwait(false);
            timedOut = reply is null;
            if (reply is not null && shared.TestTiming is not null) arrived = Stopwatch.GetTimestamp();
        }
        catch (HexLinkException error) when (error.Code == HexLinkErrors.METHOD_NOT_FOUND) { unsupported = true; }
        catch (Exception error) when (error is IOException or HexLinkException or OperationCanceledException)
        {
            failed = !lifetime.IsCancellationRequested;
        }
        finally { lifetime.Dispose(); }
        PostLink(() =>
        {
            if (shared.RevisionWait != lifetime) return;
            shared.RevisionWait = null;
            if (unsupported) shared.RevisionWaitUnsupported = peer;
            // A refused wait can finish immediately while the editor is still reacquiring its room.
            if (failed) shared.RevisionWaitRetryAt = Environment.TickCount64 + 1000;
            if (reply is not null)
            {
                shared.RevisionReply = new(epoch, revision, reply, arrived);
                LinkLiveFlush(shared, urgent: true);
            }
            else if (timedOut && !shared.Busy && (shared.Room is not null || peer is { IsClosed: false }))
                LinkLiveStartRevisionWait(shared);
        });
    }

    private void LinkLiveAutoOpen(LinkServices services, HexDocument tab)
    {
        if (tab is not { IsText: true, Path: { } path, DiffOf: null } || (remoteTabs?.ContainsKey(path) == true)
            || linkLiveDocuments.ContainsKey(tab) || linkDocument?.Tab == tab || LinkWireOf(path) is not { } wire
            || linkLivePaused.Contains(wire) || linkLiveJoining.Contains(wire) || LiveFolder(wire) is not { } folder
            || LinkHoldBlocksDocument(wire, path))
            return;

        var pin = services.FolderAuthorities.Of(folder);
        if (pin is null)
        {
            HexLinkPeer? unique = null;
            HexLinkFolder? remoteMatch = null;
            IReadOnlyList<HexLinkPeer> peers = LinkPeers;
            for (int i = 0; i < peers.Count; i++)
            {
                HexLinkPeer candidate = peers[i];
                IReadOnlyList<HexLinkFolder> remoteFolders = candidate.Workspace.Folders;
                for (int j = 0; j < remoteFolders.Count; j++)
                {
                    if (!PlatformPaths.Comparer.Equals(remoteFolders[j].Name, folder.Name)) continue;
                    if (unique is not null) return;
                    unique = candidate;
                    remoteMatch = remoteFolders[j];
                    break;
                }
            }
            if (unique is null) return;
            pin = remoteMatch!.Authority ?? new HexLinkAuthority(
                LinkAutoSyncOwner(unique.Session.Connection.Dialled, unique.Session.Connection.Rights, unique.Granted)
                    ? services.Device.Id : unique.Device.Id, 1);
        }

        if (pin.DeviceId == services.Device.Id)
        {
            if (HasPresenceForFile(wire) && HasSyncedPeerForFolder(folder.Name))
                LinkLiveDocumentHost(tab, wire, explicitly: false);
        }
        else if (LinkLiveRoute(pin) is { } owner && Environment.TickCount64 >= linkLiveRetry.GetValueOrDefault(wire))
        {
            linkLiveRetry[wire] = Environment.TickCount64 + 1500;
            try
            {
                if (PlatformPaths.Same(HexLinkWorkspaceFiles.Resolve([folder], wire, services.Excludes), path))
                    _ = LinkLiveJoin(owner, wire, pin, tab, explicitly: false);
            }
            catch (HexLinkException) { }
        }
    }

    private bool HasPresenceForFile(string wire)
    {
        foreach (LinkPresenceSeen each in linkPresence.Values)
            if (each.Presence?.File == wire) return true;
        return false;
    }

    private bool HasSyncedPeerForFolder(string folderName)
    {
        IReadOnlyList<HexLinkPeer> peers = LinkPeers;
        for (int i = 0; i < peers.Count; i++)
            if (LinkLiveSynced(peers[i], folderName)) return true;
        return false;
    }

    private bool LinkLiveSynced(HexLinkPeer peer, string name)
    {
        lock (linkSyncGate)
            if (linkSyncs.TryGetValue(LinkSyncKey(peer.Device.Id, name), out var entry)
                && entry.Sync is { State: HexLinkSyncState.Syncing or HexLinkSyncState.Idle or HexLinkSyncState.PullOnly })
                return true;
        IReadOnlyList<string> chosen = peer.ChosenSyncFolders;
        for (int i = 0; i < chosen.Count; i++)
            if (PlatformPaths.Comparer.Equals(chosen[i], name)) return true;
        return false;
    }

    private async Task LinkLiveStep(LinkLiveDocument shared, HexLinkPeer? peer, string local, int version,
        (UITextPosition Caret, UITextPosition Anchor, UITextPosition? Pointer)? cursor, bool editable, bool updatePresence,
        LinkLiveRevision? replay, CancellationToken cancel)
    {
        shared.TestTiming?.Invoke(LinkLiveTiming.Dispatch, local, Stopwatch.GetTimestamp());
        HexDocView basis = shared.Shown;
        HexDocView captured = basis;
        Guid epoch = shared.Replica.Epoch;
        Exception? error = null;
        IReadOnlyList<UICodeRemoteCaret>? carets = null;
        IReadOnlyList<UITextEdit>? patches = null;
        HexDocSaved? save = null;
        string? saveError = null;
        bool saveRequested = shared.SaveRequested;
        shared.AgentEdits.TryPeek(out var agent);
        bool idle = Environment.TickCount64 - shared.LastLocalChange > 2000;
        bool[] undo = shared.UndoRequests.Count == 0 ? [] : [.. shared.UndoRequests];
        shared.UndoRequests.Clear();
        bool agentAttempted = false;
        string? agentError = null;
        string? localPath = shared.Tab.Path;
        string? diskText = shared.Tab.DiskText;
        HexDocSaved? diskSave = shared.DiskSave;
        // A participant writes the acknowledged save to its own disk too (not only through a relay): working-tree sync
        // alone can refuse while the tab is modified, which left the tab modified for good.
        bool retryRelayedSave = peer is not null && localPath is not null && shared.DiskSaveRetryAt <= Environment.TickCount64;
        var diskEncoding = shared.Tab.DiskEncoding;
        bool diskCrLf = shared.Tab.SavedCrLf;
        HexDocSavedSnapshot? written = null;
        bool retryDiskSave = false;
        try
        {
            await Task.Run(async () =>
            {
                long started = shared.TestTiming is not null ? Stopwatch.GetTimestamp() : 0;
                var replica = shared.Replica;
                if (editable) captured = replica.Capture(basis, local);
                else if (basis.Text != local) throw new InvalidOperationException("Edit permission changed while the tab had local edits.");
                if (!editable && replica.HasPending)
                    throw new InvalidOperationException("Edit permission changed while edits were awaiting acknowledgement.");
                if (editable)
                    foreach (bool redo in undo) replica.ChangeUndo(redo);

                HexDocPoint? caret = null, anchor = null, pointer = null;
                if (updatePresence && cursor is { } here)
                {
                    caret = LivePoint(captured, here.Caret);
                    anchor = LivePoint(captured, here.Anchor);
                    pointer = here.Pointer is { } mouse ? LivePoint(captured, mouse) : null;
                }

                if (shared.Room is null && peer is null) return;

                bool ready = idle && undo.Length == 0 && !saveRequested && agent is null &&
                    replica.CheckpointSuggested && !replica.HasPending && replica.Revision == replica.Head;
                HexDocExchange response;
                if (replay is not null)
                    response = replay.Reply;
                else if (shared.Room is { } room)
                    response = room.Exchange(shared.Authority.DeviceId, shared.Tab, replica.Epoch, replica.Revision,
                        replica.Batch(), caret, anchor, pointer, ready, replica.RosterVersion, updatePresence);
                else if (peer != shared.Connection)
                    response = await peer!.OpenDocument(shared.Wire, replica.Epoch, replica.Revision, cancel,
                        relayTo: LinkLiveRelay(shared.Authority, peer)).ConfigureAwait(false);
                else
                    response = await peer!.ExchangeDocument(shared.Wire, replica.Epoch, replica.Revision,
                        replica.Batch(), caret, anchor, pointer, checkpointReady: ready, cancel: cancel,
                        relayTo: LinkLiveRelay(shared.Authority, peer), knownRoster: replica.RosterVersion, updatePresence: updatePresence).ConfigureAwait(false);

                replica.Receive(response);
                if (agent is not null && editable && replica.CanEdit && !replica.HasPending && replica.Revision == replica.Head)
                {
                    agentAttempted = true;
                    try
                    {
                        var change = new HexDocAgentChange(agent.Agent, agent.Name, HexDocAgentChange.HashText(agent.Before),
                            HexDocSplice.Between(agent.Before, agent.After));
                        var revised = shared.Room is { } authority
                            ? authority.AgentEdit(shared.Authority.DeviceId, shared.Tab,
                                new HexLinkDevice(shared.Authority.DeviceId, shared.Authority.DeviceId), replica.Epoch, replica.Revision, change)
                            : await peer!.EditDocumentAsAgent(shared.Wire, replica.Epoch, replica.Revision, change, cancel,
                                LinkLiveRelay(shared.Authority, peer)).ConfigureAwait(false);
                        replica.Receive(revised);
                    }
                    catch (Exception e) { agentError = e.Message; }
                }
                if (saveRequested && editable && replica.CanEdit && !replica.HasPending && replica.Revision == replica.Head)
                {
                    try
                    {
                        save = shared.Room is { } owned
                            ? await owned.Save(shared.Authority.DeviceId, shared.Tab, localPath!, replica.Epoch, replica.Revision, cancel).ConfigureAwait(false)
                            : await peer!.SaveDocument(shared.Wire, replica.Epoch, replica.Revision, cancel,
                                relayTo: LinkLiveRelay(shared.Authority, peer)).ConfigureAwait(false);
                    }
                    catch (HexLinkException e) when (e.Code == HexLinkErrors.DOCUMENT_HELD) { throw; }
                    catch (Exception e) when (e is IOException or HexLinkException or UnauthorizedAccessException) { saveError = e.Message; }
                }
                HexDocSaved? receipt = save ?? replica.Saved;
                if (receipt is not null && receipt != diskSave)
                {
                    if (shared.Room is { } authority) written = authority.SavedOnDisk();
                    else if (retryRelayedSave)
                    {
                        try
                        {
                            var relayBasis = new HexDocFileBasis(diskText, diskEncoding, diskCrLf);
                            retryDiskSave = !await LinkLiveSaveRelayed(shared, peer!, localPath!, relayBasis, receipt, cancel).ConfigureAwait(false);
                        }
                        catch (Exception e) when (e is IOException or HexLinkException or UnauthorizedAccessException or TimeoutException)
                        {
                            retryDiskSave = true;
                            if (save is not null) saveError ??= e.Message;
                        }
                    }
                }
                var updated = replica.View;
                if (shared.TestTiming is { } trace)
                {
                    if (replay is { Arrived: > 0 }) trace(LinkLiveTiming.WireReplay, updated.Text, replay.Arrived);
                    trace(LinkLiveTiming.WorkerStart, updated.Text, started);
                    trace(LinkLiveTiming.Prepared, updated.Text, Stopwatch.GetTimestamp());
                }
                if (epoch == replica.Epoch && captured.Text != updated.Text)
                {
                    HexDocSplice[] splices = captured.PatchesTo(updated);
                    if (splices.Length > 0)
                    {
                        var mapped = new UITextEdit[splices.Length];
                        for (int i = 0; i < splices.Length; i++)
                        {
                            HexDocSplice s = splices[i];
                            mapped[i] = new UITextEdit(LivePosition(captured, s.Start), LivePosition(captured, s.Start + s.Length), s.Inserted);
                        }
                        patches = mapped;
                    }
                }
                carets = LiveCarets(updated, replica.Participants, replica.Author);
            }, cancel).ConfigureAwait(false);
        }
        catch (Exception e) { error = e; }

        PostLink(() =>
        {
            if (!linkLiveDocuments.TryGetValue(shared.Tab, out var still) || still != shared) return;
            shared.Busy = false;
            shared.Shown = captured;
            shared.Version = version;
            if (agentAttempted && agent is not null && shared.AgentEdits.TryPeek(out var pending) && pending == agent)
            {
                shared.AgentEdits.Dequeue();
                agent.Done.TrySetResult(agentError);
            }
            if (error is HexLinkException { Code: HexLinkErrors.DOCUMENT_HELD } held)
            {
                bool saveLocal = shared.SaveRequested && document == shared.Tab && shared.Tab.Path is { } file
                    && LinkLocalOf(shared.Wire) is { } localFile && PlatformPaths.Same(file, localFile);
                linkDocumentRejoinAfterHold.Add(shared.Wire);
                LinkLiveDocumentClose(shared, false);
                Say(held.Message);
                if (saveLocal) SaveTo(shared.Tab.Path!);
                return;
            }
            if (error is InvalidOperationException or ArgumentException
                || error is HexLinkException { Code: HexLinkErrors.NOT_ALLOWED or HexLinkErrors.CONFLICT or HexLinkErrors.INVALID_REQUEST })
            {
                LinkLiveDraft(shared, error.Message, (error as HexDocEpochConflict)?.SharedText);
                return;
            }
            if (error is not null)
            {
                shared.RetryAt = Environment.TickCount64 + 1000;
                LinkLiveStopRevisionWait(shared);
                shared.Connection = null;
                DrainAgentEdits(shared, "The shared document's owner is offline.");
                if (!shared.Offline)
                {
                    shared.Offline = true;
                    tabsDirty = true;
                    Say(Said("link.doc_offline", ("path", shared.Wire)));
                }
                return;
            }

            if (shared.Room is null && peer is null)
            {
                if (undo.Length > 0 && shared.Tab.Editor.Document.Version == version)
                    LinkLiveApply(shared, shared.Replica.View, captured);
                return;
            }
            if (save is not null || saveError is not null)
            {
                shared.SaveRequested = false;
                Say(saveError is null ? Said("documents.saved", ("path", shared.Wire)) :
                    Said("documents.save_failed", ("path", shared.Wire), ("error", saveError)), error: saveError is not null);
            }
            LinkLiveRememberSaved(shared, save ?? shared.Replica.Saved);
            if (written is { Text: { } raw }) LinkLiveSetDiskSave(shared, written.Receipt, raw, diskText);
            if (retryDiskSave) shared.DiskSaveRetryAt = Environment.TickCount64 + 2000;
            if (shared.Offline || !LiveSamePeople(shared.Participants, shared.Replica.Participants)) tabsDirty = true;
            shared.Offline = false;
            if (shared.Connection != peer || epoch != shared.Replica.Epoch)
                shared.LastPresence = null;
            else if (updatePresence)
            {
                shared.LastPresence = cursor;
                shared.PresenceAt = Environment.TickCount64 + 50;
            }
            shared.Connection = peer;
            LinkLiveReadRights(shared, peer);
            if (shared.AgentEdits.Count > 0 && (!shared.Replica.CanEdit || shared.Tab.Editor.ReadOnly))
                DrainAgentEdits(shared, "This device no longer has Edit rights on the shared document.");
            shared.Participants = shared.Replica.Participants;
            if (shared.Tab.Editor.Document.Version != version)
            {
                if (epoch != shared.Replica.Epoch)
                    LinkLiveDraft(shared, "The shared document restarted while this tab was changing.");
                else
                    LinkLiveFlush(shared, urgent: true);
                return;
            }
            LinkLiveApply(shared, shared.Replica.View, epoch == shared.Replica.Epoch ? captured : null, patches);
            if (shared.DiskSave is not null) shared.Tab.Modified = HasChanges(shared.Tab);
            if (carets is not null)
            {
                var visible = LinkCaretsForShared(shared, carets);
                if (!shared.Tab.Editor.RemoteCarets.SequenceEqual(visible))
                    shared.Tab.Editor.RemoteCarets = visible;
            }
            if (shared.RevisionReply is not null || shared.Replica.Revision < shared.Replica.Head)
                LinkLiveFlush(shared, urgent: true);
            else
                LinkLiveStartRevisionWait(shared);
        });
    }

    private void LinkLiveApply(LinkLiveDocument shared, HexDocView view, HexDocView? previous, IReadOnlyList<UITextEdit>? patches = null)
    {
        var buffer = shared.Tab.Editor.Document;
        bool following = linkFollowDocument == shared.Tab && linkFollowVersion == buffer.Version && linkFollowCaret == buffer.Caret;
        shared.ApplyingRemote = true;
        try
        {
            shared.Tab.Editor.ApplySharedText(view.Text, (basis, draft, changed) => HexLinkDocuments.TryMerge(basis, draft, changed, out string merged) ? merged : null,
                previous is null ? null : point => view.OffsetOf(LivePoint(previous, point)) is { } offset ? LivePosition(view, offset) : point, patches);
        }
        finally { shared.ApplyingRemote = false; }
        shared.Shown = view;
        shared.Version = buffer.Version;
        if (following)
        {
            linkFollowCaret = buffer.Caret;
            linkFollowVersion = buffer.Version;
        }
    }
}
