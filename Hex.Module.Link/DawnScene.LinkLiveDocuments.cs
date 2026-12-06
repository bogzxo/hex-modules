using Hex.Core.Git;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Horizon.UI.Components;

namespace Hex.Module.Link;

internal sealed partial class LinkController
{
    private sealed class LinkLiveDocument(HexDocument tab, string wire, HexLinkAuthority authority,
        HexLinkDocumentReplica replica, HexLinkDocumentRoom? room)
    {
        public HexDocument Tab { get; } = tab;
        public string Wire { get; } = wire;
        public HexLinkAuthority Authority { get; } = authority;
        public HexLinkDocumentReplica Replica { get; } = replica;
        public HexLinkDocumentRoom? Room { get; } = room;
        public ScopedDocumentDraft? Draft;
        public HexDocView Shown = replica.View;
        public IReadOnlyList<HexDocParticipant> Participants = replica.Participants;
        public HexLinkPeer? Connection;
        public int Version = tab.Editor.Document.Version;
        public bool Busy, Offline;
        public Task ActiveStep = Task.CompletedTask;
        public bool SaveRequested;
        public HexDocSaved? Saved, DiskSave;
        public long DiskSaveRetryAt;
        public int DiskSaveInFlight;
        public bool CheckingObservedSave;
        public readonly Queue<LinkLiveAgentWork> AgentEdits = new();
        public readonly Queue<bool> UndoRequests = new();
        public bool OriginalReadOnly = tab.Editor.ReadOnly;
        public float Wait;
        public long LastLocalChange = Environment.TickCount64;
        public long PresenceAt, MaintenanceAt, RetryAt;
        public int OfflineLinkVersion = -1, CheckedLinkVersion = -1;
        public (UITextPosition Caret, UITextPosition Anchor, UITextPosition? Pointer)? LastPresence;
        public LinkLiveRevision? RevisionReply;
        public bool HoldEditsForTest, ApplyingRemote, HandlingTextChanged;

        /// <summary>The buffer's version at the last change made on this device, 0 for none since the last save: what an editing claim is for.</summary>
        public long LocalEditVersion;
        public Action? TextChanged;
        public CancellationTokenSource? RevisionWait;
        public long RevisionWaitRetryAt;
        public HexLinkPeer? RevisionWaitUnsupported;
        public Action<LinkLiveTiming, string, long>? TestTiming;
        public Action? TestBeforeDiskSave;
    }

    private enum LinkLiveTiming { LocalChange, Dispatch, WorkerStart, WireReplay, Prepared }

    private sealed record LinkLiveRevision(Guid Epoch, long Revision, HexDocExchange Reply, long Arrived);
    private sealed record ScopedDocumentDraft(string SharedText, string Reason);
    private sealed record LinkLiveAgentWork(string Agent, string Name, string Before, string After, TaskCompletionSource<string?> Done);

    private Dictionary<HexDocument, LinkLiveDocument>? liveDocumentSessions;
    private Dictionary<HexDocument, LinkLiveDocument> linkLiveDocuments => LazyInitializer.EnsureInitialized(ref liveDocumentSessions, static () => []);
    private HashSet<string> linkLiveJoining { get => LazyInitializer.EnsureInitialized(ref field, static () => new(PlatformPaths.Comparer)); }
    private HashSet<string> linkLivePaused { get => LazyInitializer.EnsureInitialized(ref field, static () => new(PlatformPaths.Comparer)); }
    private Dictionary<string, long> linkLiveRetry { get => LazyInitializer.EnsureInitialized(ref field, static () => new(PlatformPaths.Comparer)); }
    private float linkLiveScan;
    private int linkLiveScanStamp;
    private int linkLiveJoinGeneration;

    // How often a shared document with its revision wait armed and nothing to do here asks the authority anyway, in milliseconds
    private const int KEEPALIVE_MS = 15_000;
    private uint linkLiveRelayCursor;

    private void LinkLiveDocumentCommands(List<(string Text, Action Picked)> commands)
    {
        if (linkLiveDocuments.TryGetValue(document, out var shared))
        {
            commands.Add((Said("link.doc_leave", ("path", shared.Wire)), () => LinkLiveDocumentClose(shared, true)));
            if (shared.Draft is { } draft)
                commands.Add((Said("link.doc_compare"), () => OpenDiff(shared.Tab.Path!, "link-document", Said("link.doc_compare"),
                    GitDiffText.Of(draft.SharedText, shared.Tab.Editor.Text), -1)));
            foreach (var member in shared.Participants.Where(p => p.Author != shared.Replica.Author && p.Caret is not null))
                commands.Add((Said("link.command_follow", ("device", LinkDeviceLabel(member.Device, member.Name))), () => LinkFollow(member.Device)));
            return;
        }

        if (document is { IsText: true, Path: { } path, DiffOf: null } && !(remoteTabs?.ContainsKey(path) == true) && LinkWireOf(path) is { } wire)
            commands.Add((Said("link.doc_host", ("path", wire)), () => LinkLiveDocumentHost(document, wire, explicitly: true)));
        foreach (HexLinkPeer peer in LinkPeers.Where(p => HexLinkAllowed.Has(p.Granted, HexLinkRights.View)))
            commands.Add((Said("link.doc_join", ("device", LinkDeviceLabel(peer.Device))), () =>
                AskText(Said("link.doc_title"), Said("link.doc_prompt"), string.Empty, Said("link.doc_button"),
                    path => LinkDocumentJoin(peer, path.Trim()))));
    }

    private void LinkLiveDocumentHost(HexDocument tab, string wire, bool explicitly)
    {
        if (linkServices is not { } services || tab.Path is null || linkLiveDocuments.ContainsKey(tab))
            return;
        try
        {
            HexLinkFolder folder = LiveFolder(wire) ?? throw HexLinkException.NotFound("The shared folder is no longer open.");
            if (LinkHoldBlocksDocument(wire, tab.Path))
                throw new HexLinkException(HexLinkErrors.DOCUMENT_HELD, "Shared editing is paused while this file is held.");
            if (!PlatformPaths.Same(HexLinkWorkspaceFiles.Resolve([folder], wire, services.Excludes), tab.Path))
                return;
            HexLinkAuthority pin = services.FolderAuthorities.Of(folder) ?? new HexLinkAuthority(services.Device.Id, 1);
            if (pin.DeviceId != services.Device.Id)
            {
                if (explicitly) Say("This folder's owner must host the shared document.", error: true);
                return;
            }

            linkLivePaused.Remove(wire);
            var room = services.Documents.Rooms.Open(wire, tab.Editor.Text,
                new HexDocFileBasis(tab.DiskText, tab.DiskEncoding, tab.SavedCrLf));
            var replica = new HexLinkDocumentReplica(room.Join(services.Device.Id, tab, services.Device));
            linkDocumentRejoinAfterHold.Remove(wire);
            LinkLiveAttach(tab, wire, pin, replica, room, null);
            if (explicitly) Say(Said("link.doc_hosted", ("path", wire)));
        }
        catch (Exception error)
        {
            if (explicitly) Say(error.Message, error: true);
        }
    }

    private HexLinkFolder? LiveFolder(string wire)
    {
        int slash = wire.IndexOf('/');
        if (slash <= 0 || linkServices?.Workspace.Folders is not { } folders)
            return null;
        // The folder's name is the wire's first part, looked for without making a copy of it or a closure (asked every tick per shared document)
        string? first = null;
        foreach (HexLinkFolder folder in folders)
        {
            if (folder.Name.Length == slash && wire.AsSpan(0, slash).SequenceEqual(folder.Name))
                return folder;
            if (folder.Name.Length == slash && PlatformPaths.Comparer.Equals(folder.Name, first ??= wire[..slash]))
                return folder;
        }
        return null;
    }

    private async Task<HexLinkDocumentRoom> LinkLiveOpenRoom(LinkServices services, string wire, string full, HexLinkDevice caller,
        bool automatic, CancellationToken cancel)
    {
        if (services.Documents.Rooms.TryFind(wire) is { } existing)
            return existing;
        if (!automatic)
            throw HexLinkException.NotFound("This document is not shared.");

        string? openText = await OnEditorForLink(() =>
        {
            cancel.ThrowIfCancellationRequested();
            if (LinkHoldBlocksDocument(wire, full))
                throw new HexLinkException(HexLinkErrors.DOCUMENT_HELD, "Shared editing is paused while this file is held.");
            if (services != linkServices || linkLivePaused.Contains(wire) || LiveFolder(wire) is not { } folder
                || link?.PeerOf(caller.Id) is not { } peer || !LinkLiveSynced(peer, folder.Name))
                throw HexLinkException.NotFound("The caller has no linked sync for this document.");
            var pin = services.FolderAuthorities.Of(folder);
            if (pin is not null && pin.DeviceId != services.Device.Id || pin is null &&
                !LinkAutoSyncOwner(peer.Session.Connection.Dialled, peer.Session.Connection.Rights, peer.Granted))
                throw HexLinkException.NotFound("This device does not own the shared folder.");

            if (Context.Documents.Find(full) is { IsText: true, DiffOf: null } tab)
            {
                LinkLiveDocumentHost(tab, wire, explicitly: false);
                return tab.Editor.Text;
            }
            return null;
        }, cancel).ConfigureAwait(false);

        if (openText is null)
        {
            JsonObject read = await Task.Run(() => HexLinkFiles.Read(full, wire), cancel).ConfigureAwait(false);
            if (read["text"] is not JsonValue value || !value.TryGetValue(out openText))
                throw HexLinkException.NotFound("Only text documents can be shared.");
            await OnEditorForLink(() =>
            {
                cancel.ThrowIfCancellationRequested();
                if (LinkHoldBlocksDocument(wire, full))
                    throw new HexLinkException(HexLinkErrors.DOCUMENT_HELD, "Shared editing is paused while this file is held.");
                if (services != linkServices || linkLivePaused.Contains(wire) || link?.PeerOf(caller.Id) is null)
                    throw HexLinkException.NotFound("The caller has no linked sync for this document.");
                return true;
            }, cancel).ConfigureAwait(false);
            return services.Documents.Rooms.Open(wire, openText.ReplaceLineEndings("\n"), HexDocFileBasis.FromRead(read, openText));
        }
        return services.Documents.Rooms.Find(wire);
    }

    private void LinkDocumentJoin(HexLinkPeer peer, string wire)
    {
        var folder = LiveFolder(wire);
        int slash = wire.IndexOf('/');
        string rootName = slash >= 0 ? wire[..slash] : wire;
        HexLinkFolder? remoteFolder = null;
        foreach (HexLinkFolder each in peer.Workspace.Folders)
            if (PlatformPaths.Comparer.Equals(each.Name, rootName)) { remoteFolder = each; break; }
        var pin = (folder is null ? null : linkServices?.FolderAuthorities.Of(folder))
            ?? remoteFolder?.Authority ?? new HexLinkAuthority(peer.Device.Id, 1);
        var route = LinkLiveRoute(pin, peer);
        if (route is null) { Say(Said("link.doc_offline", ("path", wire)), error: true); return; }
        linkLivePaused.Remove(wire);
        var tab = LinkLocalOf(wire) is { } local ? Context.Documents.Find(local) : null;
        _ = LinkLiveJoin(route, wire, pin, tab, explicitly: true);
    }

    private HexLinkPeer? LinkLiveRoute(HexLinkAuthority pin, HexLinkPeer? preferred = null)
    {
        if (link?.PeerOf(pin.DeviceId) is { IsClosed: false } direct) return direct;
        if (preferred is { IsClosed: false } && HexLinkAllowed.Has(preferred.Granted, HexLinkRights.Steer)) return preferred;
        IReadOnlyList<HexLinkPeer> peers = LinkPeers;
        int count = 0;
        for (int i = 0; i < peers.Count; i++)
            if (!peers[i].IsClosed && HexLinkAllowed.Has(peers[i].Granted, HexLinkRights.Steer)) count++;
        if (count == 0) return null;
        int target = (int)(linkLiveRelayCursor++ % (uint)count);
        for (int i = 0; i < peers.Count; i++)
            if (!peers[i].IsClosed && HexLinkAllowed.Has(peers[i].Granted, HexLinkRights.Steer) && target-- == 0) return peers[i];
        return null;
    }

    private static string? LinkLiveRelay(HexLinkAuthority pin, HexLinkPeer peer) =>
        pin.DeviceId == peer.Device.Id ? null : pin.DeviceId;

    private async Task LinkLiveJoin(HexLinkPeer peer, string wire, HexLinkAuthority pin, HexDocument? tab, bool explicitly)
    {
        if (LinkHoldBlocksDocument(wire, tab?.Path))
        {
            if (explicitly) Say("Shared editing is paused while this file is held.", error: true);
            return;
        }
        if (!HexLinkAllowed.Has(peer.Granted, HexLinkRights.View) || tab is not null && linkLiveDocuments.ContainsKey(tab)
            || !linkLiveJoining.Add(wire))
            return;

        int generation = linkLiveJoinGeneration;
        CancellationToken cancel = SafeLinkCancelToken();
        string data = linkData;
        string? relay = LinkLiveRelay(pin, peer);
        bool afterHold = tab is not null && linkDocumentRejoinAfterHold.Contains(wire);
        bool openedOnPeer = false, copyOpened = false;
        string? copyDir = null;
        try
        {
            HexLinkFile? published = afterHold ? await peer.Read(wire, cancel).ConfigureAwait(false) : null;
            if (published is not null && !await OnEditorForLink(() => tab?.DiskText is { } disk &&
                published.Text is { } shared && HexDocSaved.NormalText(disk) == HexDocSaved.NormalText(shared), cancel).ConfigureAwait(false))
            {
                PostLink(() => { if (generation == linkLiveJoinGeneration) linkLiveJoining.Remove(wire); });
                return;
            }
            if (generation != linkLiveJoinGeneration) return;

            HexDocExchange opened = await peer.OpenDocument(wire, cancel: cancel, automatic: !explicitly, relayTo: relay).ConfigureAwait(false);
            openedOnPeer = true;
            if (generation != linkLiveJoinGeneration || cancel.IsCancellationRequested) { _ = LinkLiveLeave(peer, wire, relay); return; }

            var replica = new HexLinkDocumentReplica(opened);
            while (replica.Revision < replica.Head)
            {
                var next = await peer.ExchangeDocument(wire, replica.Epoch, replica.Revision, [], cancel: cancel, relayTo: relay).ConfigureAwait(false);
                replica.Receive(next);
            }

            string? copy = null;
            if (tab is null)
            {
                copyDir = Path.Combine(data, "documents", Guid.NewGuid().ToString("N"));
                copy = LinkRemoteCopyIn(copyDir, wire);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                await File.WriteAllTextAsync(copy, replica.View.Text, cancel).ConfigureAwait(false);
            }

            await OnEditorForLink(() =>
            {
                if (generation == linkLiveJoinGeneration) linkLiveJoining.Remove(wire);
                if (generation != linkLiveJoinGeneration || linkDocumentStaleJoins.Remove(wire)
                    || link?.PeerOf(peer.Device.Id) != peer || linkLivePaused.Contains(wire)
                    || LinkHoldBlocksDocument(wire, tab?.Path) || published is not null && (tab?.DiskText is not { } disk ||
                        published.Text is not { } remote || HexDocSaved.NormalText(disk) != HexDocSaved.NormalText(remote)))
                { _ = LinkLiveLeave(peer, wire, relay); return true; }
                if (LiveFolder(wire) is { } localFolder &&
                    linkServices?.FolderAuthorities.Of(localFolder) is { } current && current != pin)
                {
                    if (explicitly) Say(Said("link.sync_authority_required", ("folder", localFolder.Name)), error: true);
                    _ = LinkLiveLeave(peer, wire, relay);
                    return true;
                }
                if (tab is null)
                {
                    if (!OpenText(copy!, replica.View.Text)) { _ = LinkLiveLeave(peer, wire, relay); return true; }
                    tab = document;
                    copyOpened = documents.Contains(tab);
                }
                if (!documents.Contains(tab) || linkLiveDocuments.ContainsKey(tab)) { _ = LinkLiveLeave(peer, wire, relay); return true; }
                linkDocumentRejoinAfterHold.Remove(wire);
                LinkLiveAttach(tab, wire, pin, replica, null, peer);
                if (explicitly) Say(Said("link.doc_joined", ("path", wire), ("device", peer.Device.Name)));
                return true;
            }, cancel).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (openedOnPeer && !peer.IsClosed) _ = LinkLiveLeave(peer, wire, relay);
            if (!unloaded)
            {
                PostLink(() =>
                {
                    if (generation == linkLiveJoinGeneration) { linkLiveJoining.Remove(wire); linkDocumentStaleJoins.Remove(wire); }
                    if (error is HexLinkException { Code: HexLinkErrors.DOCUMENT_HELD }) linkDocumentRejoinAfterHold.Add(wire);
                    if (explicitly && !(error is OperationCanceledException && (cancel.IsCancellationRequested || unloaded)))
                        Say(error.Message, error: true);
                });
            }
        }
        finally
        {
            if (!copyOpened && copyDir is not null)
            {
                try { Directory.Delete(copyDir, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void LinkLiveAttach(HexDocument tab, string wire, HexLinkAuthority pin, HexLinkDocumentReplica replica,
        HexLinkDocumentRoom? room, HexLinkPeer? peer)
    {
        var shared = new LinkLiveDocument(tab, wire, pin, replica, room) { Connection = peer };
        linkLiveDocuments.Add(tab, shared);
        tab.Editor.Document.SharedUndo = redo =>
        {
            if (tab.Editor.ReadOnly || shared.Draft is not null || shared.UndoRequests.Count >= 32) return;
            shared.UndoRequests.Enqueue(redo);
            LinkLiveFlush(shared, urgent: true);
        };
        if (tab.Editor.Text != shared.Shown.Text)
        {
            if (tab.Modified || tab.Editor.Text != tab.SavedCode)
            {
                LinkLiveDraft(shared, "The local tab has unsaved text when the shared document started.");
                return;
            }
            LinkLiveApply(shared, shared.Shown, null);
        }
        LinkLiveReadRights(shared, peer);
        var buffer = tab.Editor.Document;
        shared.TextChanged = () =>
        {
            if (shared.ApplyingRemote) return;
            // Only what this device's person or agents change counts as editing, never the text others sent
            shared.LocalEditVersion = buffer.Version;
            shared.TestTiming?.Invoke(LinkLiveTiming.LocalChange, buffer.Text, Stopwatch.GetTimestamp());
            shared.HandlingTextChanged = true;
            try { LinkLiveFlush(shared, urgent: true); }
            finally { shared.HandlingTextChanged = false; }
        };
        buffer.Changed += shared.TextChanged;
        LinkLiveStartRevisionWait(shared);
        linkPresenceDrawnHash = null;
        shared.Tab.Editor.RemoteCarets = LinkCaretsForShared(shared, LiveCarets(shared.Shown, shared.Participants, shared.Replica.Author));
        tabsDirty = true;
    }

    private void LinkLiveReadRights(LinkLiveDocument shared, HexLinkPeer? peer)
    {
        if (peer is null) return;
        bool wasReadOnly = shared.Tab.Editor.ReadOnly;
        shared.Tab.Editor.ReadOnly = shared.OriginalReadOnly || !shared.Replica.CanEdit || !HexLinkAllowed.Has(peer.Granted, HexLinkRights.Edit);
        if (wasReadOnly != shared.Tab.Editor.ReadOnly) MarkLinkEditorNotices();
    }

    private void LinkLiveDraft(LinkLiveDocument shared, string reason, string? authorityText = null)
    {
        if (shared.HandlingTextChanged)
        {
            PostLink(() => { if (LinkLiveOf(shared.Tab) == shared && shared.Draft is null) LinkLiveDraft(shared, reason, authorityText); });
            return;
        }
        shared.Draft = new(authorityText ?? shared.Replica.View.Text, reason);
        linkPresenceDrawnHash = null;
        LinkLiveStopRevisionWait(shared);
        if (shared.TextChanged is { } changed) { shared.Tab.Editor.Document.Changed -= changed; shared.TextChanged = null; }
        DrainAgentEdits(shared, reason);
        shared.Tab.Editor.Document.SharedUndo = null;
        shared.Tab.Editor.ReadOnly = shared.OriginalReadOnly;
        shared.Tab.Editor.RemoteCarets = [];
        tabsDirty = true;
        Say(Said("link.doc_draft") + " " + reason, error: true);
    }

    private void LinkLiveDocumentClose(LinkLiveDocument shared, bool explicitly)
    {
        if (!linkLiveDocuments.Remove(shared.Tab)) return;
        LinkLiveStopRevisionWait(shared);
        if (shared.TextChanged is { } changed) { shared.Tab.Editor.Document.Changed -= changed; shared.TextChanged = null; }
        DrainAgentEdits(shared, "The shared document closed before the edit.");
        if (explicitly) linkLivePaused.Add(shared.Wire);
        if (shared.Room is { } room) { room.Leave(shared.Authority.DeviceId, shared.Tab); if (explicitly) linkServices?.Documents.Rooms.Close(shared.Wire); }
        else if (shared.Connection is { IsClosed: false } peer) _ = LinkLiveLeave(peer, shared.Wire, LinkLiveRelay(shared.Authority, peer));
        shared.Tab.Editor.Document.SharedUndo = null;
        shared.Tab.Editor.ReadOnly = shared.OriginalReadOnly;
        shared.Tab.Editor.RemoteCarets = [];
        linkPresenceDrawnHash = null;
        tabsDirty = true;
    }

    private static void DrainAgentEdits(LinkLiveDocument shared, string reason)
    {
        while (shared.AgentEdits.TryDequeue(out var request)) request.Done.TrySetResult(reason);
    }

    private static async Task LinkLiveLeave(HexLinkPeer peer, string wire, string? relay)
    {
        try { await peer.LeaveDocument(wire, relayTo: relay).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException or HexLinkException) { }
    }

    private void LinkLiveStopAll()
    {
        ++linkLiveJoinGeneration;
        foreach (var shared in linkLiveDocuments.Values.ToArray()) LinkLiveDocumentClose(shared, false);
        linkLivePaused.Clear(); linkLiveJoining.Clear(); linkLiveRetry.Clear();
        linkDocumentRejoinAfterHold.Clear(); linkDocumentStaleJoins.Clear();
    }

    private LinkLiveDocument? LinkLiveOf(HexDocument? tab) =>
        tab is not null ? liveDocumentSessions?.GetValueOrDefault(tab) : null;

    private IEnumerable<McpToolResult?> LinkLiveAgentWrite(JsonObject args, LinkLiveDocument shared, string before, string after, string said)
    {
        if (shared.Offline || shared.Draft is not null || shared.Tab.Editor.ReadOnly)
        { yield return McpToolResult.Error("The shared session cannot accept this edit. Its buffer and disk were kept."); yield break; }
        if (shared.AgentEdits.Count >= 16)
        { yield return McpToolResult.Error("The shared session is busy. Read the latest text and retry."); yield break; }

        bool wasClean = !shared.Tab.Modified;
        int? caller = McpServer.CallingChat.Value;
        string name = caller is { } id ? ChatById(id)?.Shown ?? $"#{id}" : "MCP";
        var outcome = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        shared.AgentEdits.Enqueue(new(caller?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "mcp",
            HexLinkNames.Clean(name) ?? "MCP", before, after, outcome));
        LinkLiveFlush(shared, urgent: true);
        while (!outcome.Task.IsCompleted)
        {
            if (unloaded || LinkLiveOf(shared.Tab) != shared || shared.Draft is not null)
            { yield return McpToolResult.Error("The shared document closed before the edit."); yield break; }
            yield return null;
        }
        if (outcome.Task.Result is { } error) { yield return McpToolResult.Error(error); yield break; }
        // An open tab with nothing unsaved is saved with the edit, an agent's build reads the disk. One with unsaved
        // changes of the person's keeps them, the edit is in the editor and says so
        string where;
        if (wasClean)
        {
            shared.SaveRequested = true;
            LinkLiveFlush(shared, urgent: true);
            long until = System.Environment.TickCount64 + 8000;
            while (shared.Tab.Modified && System.Environment.TickCount64 < until)
            {
                if (unloaded || LinkLiveOf(shared.Tab) != shared || !documents.Contains(shared.Tab)
                    || shared.Draft is not null || shared.Offline || shared.Tab.Editor.ReadOnly
                    || (!shared.SaveRequested && shared.DiskSaveInFlight == 0)) break;
                yield return null;
            }
            where = shared.Tab.Modified
                ? " Changed the shared buffer, saving it to disk didn't finish, it is NOT on disk yet."
                : " Changed the shared buffer and saved it to disk.";
        }
        else where = " Changed the shared buffer, the tab had unsaved changes, so this is in the editor only and NOT on disk until it is saved.";
        foreach (var step in McpThenCheck(args, shared.Tab.Path!, said + where)) yield return step;
    }

    private bool LinkLiveTrySave(HexDocument tab, string path)
    {
        if (liveDocumentSessions is null || !liveDocumentSessions.TryGetValue(tab, out var shared) || tab.Path is null || !PlatformPaths.Same(tab.Path, path))
            return false;
        if (shared.Draft is not null) { Say(Said("link.doc_draft"), error: true); return true; }
        if (shared.Offline || shared.Tab.Editor.ReadOnly)
        {
            Say(shared.Offline ? Said("link.doc_offline", ("path", shared.Wire))
                : $"{shared.Wire} is shared read-only here, so it cannot be saved. Ask for Edit rights, or use Link: Sync > resolve.", error: true);
            return true;
        }
        shared.SaveRequested = true;
        LinkLiveFlush(shared, urgent: true);
        return true;
    }

    private static bool LiveSamePeople(IReadOnlyList<HexDocParticipant> before, IReadOnlyList<HexDocParticipant> after)
    {
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
            if ((before[i].Author, before[i].Name) != (after[i].Author, after[i].Name))
                return false;
        return true;
    }

    private IReadOnlyList<System.Numerics.Vector4> LinkLiveTabColors(HexDocument tab) =>
        liveDocumentSessions?.TryGetValue(tab, out var shared) == true && !shared.Offline && shared.Draft is null
            ? [.. shared.Participants.Where(p => p.Author != shared.Replica.Author).Select(p => LinkDeviceTint(p.Device, Skin))]
            : [];

    private string? LinkLiveTooltip(HexDocument tab)
    {
        if (liveDocumentSessions is null || !liveDocumentSessions.TryGetValue(tab, out var shared)) return null;
        if (shared.Draft is { } draft) return Said("link.doc_draft") + " " + draft.Reason;
        if (shared.Offline) return Said("link.doc_offline", ("path", shared.Wire));
        string people = string.Join(", ", shared.Participants.Where(p => p.Author != shared.Replica.Author).Select(p => p.Name));
        return people.Length == 0 ? null : Said("link.doc_people", ("people", people));
    }

    private static HexDocPoint LivePoint(HexDocView view, UITextPosition position) =>
        view.PointAt(view.OffsetAt(position.Line, position.Column));

    private static UITextPosition LivePosition(HexDocView view, int offset)
    {
        var (line, column) = view.PositionAt(offset);
        return new(line, column);
    }

    private static IReadOnlyList<UICodeRemoteCaret> LiveCarets(HexDocView view, IReadOnlyList<HexDocParticipant> participants, int ownAuthor)
    {
        List<UICodeRemoteCaret>? result = null;
        for (int i = 0; i < participants.Count; i++)
        {
            HexDocParticipant member = participants[i];
            if (member.Author == ownAuthor || member.Caret is not { } caret || view.OffsetOf(caret) is not { } offset)
                continue;
            UITextPosition at = LivePosition(view, offset);
            UITextPosition anchor = member.Anchor is { } mark && view.OffsetOf(mark) is { } anchored ? LivePosition(view, anchored) : at;
            UITextPosition? pointer = member.Pointer is { } mouse && view.OffsetOf(mouse) is { } pointed ? LivePosition(view, pointed) : null;
            (result ??= []).Add(new(member.Device, member.Name, at.Line, at.Column, anchor.Line, anchor.Column,
                LinkDeviceColour(member.Device), pointer?.Line, pointer?.Column));
        }
        return (IReadOnlyList<UICodeRemoteCaret>?)result ?? [];
    }
}
