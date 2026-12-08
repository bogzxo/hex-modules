using System.Net;

namespace Hex.Module.Link;

internal sealed partial class LinkController
{
    /* The links */

    /// <summary>
    /// A connection the transport handed over (taken in, dialled or paired) made a link, hello said both ways. Off the
    /// editor's thread; the editor told once it's up. The peer, or null when it couldn't be made one.
    /// </summary>
    private async Task<HexLinkPeer?> LinkAdd(HexLinkConnection connection, CancellationToken cancel = default)
    {
        HexLink? into = link;
        if (into is null)
        {
            connection.Dispose();
            return null;
        }

        CancellationToken stop = cancel.CanBeCanceled ? cancel : SafeLinkCancelToken();
        try
        {
            HexLinkPeer peer = await into.Add(connection, stop);
            PostLink(() => LinkJoined(peer));
            return peer;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested || unloaded || link is null)
        {
            connection.Dispose();
            return null;
        }
        catch (Exception e)
        {
            linkAudit?.Write("link failed", connection.Device.Id, e.Message);
            PostLink(() => Say(Said("link.not_linked", ("device", connection.Device.Name), ("why", e.Message)), error: true));
            return null;
        }
    }

    // A link up, said, its device's redials started over, and its fleet and tools asked for when it lets this one see
    private void LinkJoined(HexLinkPeer peer)
    {
        if (peer.IsClosed)
            return;
        linkRedial.Soon(peer.Device.Id);
        linkGitWait = 0.0f;
        linkClaimWait = 0.0f;
        linkHeldOff.Remove(peer.Device.Id);
        linkHeldOffBy.Remove(peer.Device.Id);
        // Its name as it says it kept as its own (the person's name for it, if any, still wins), and kept as it changes
        linkTrust?.Seen(peer.Device.Id, peer.Device, string.Empty);
        RememberLinkAddresses(peer);
        peer.AddressesMoved += () => PostLink(() => RememberLinkAddresses(peer));
        peer.SyncPausesChanged = () => PostLink(() => LinkAcceptRemotePauses(peer));
        peer.WorkspaceChanged = () => PostLink(() =>
        {
            if (LinkPeerOf(peer.Device.Id) != peer)
                return;
            LinkLearnAuthority(peer);
            LinkPinSyncedFolders(peer);
        });
        LinkAcceptRemotePauses(peer);
        HexLinkRights lastGranted = peer.Granted;
        peer.RightsChanged += () => PostLink(() =>
        {
            HexLinkRights was = lastGranted;
            lastGranted = peer.Granted;
            if (LinkPeerOf(peer.Device.Id) != peer)
                return;
            LinkSyncRightsChangedLocally(peer);
            LinkRightsGrantedMoved(peer, was);
        });
        peer.ViewRestored += () => PostLink(() =>
        {
            if (link?.PeerOf(peer.Device.Id) == peer && HexLinkAllowed.Has(peer.Granted, HexLinkRights.View))
                LinkShareJoined(peer);
        });
        peer.Renamed = device => PostLink(() =>
        {
            linkTrust?.Seen(device.Id, device, string.Empty);
            linkDirty = true;
        });
        Say(Said("link.connected", ("device", LinkNameOf(peer.Device.Id, peer.Device.Name))));
        linkDirty = true;
        // What's shared with it taken up again: the folders synced with it, presence, its remote tabs (DawnScene.LinkSync, ...)
        LinkShareJoined(peer);
        if (HexLinkAllowed.Has(peer.Granted, HexLinkRights.View))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await peer.WatchFleet();
                    await peer.ListTools();
                }
                catch (Exception)
                {
                    // What it shows is the UI's to ask again for, the link is up whatever this said
                }
            });
        }
    }

    private void RememberLinkAddresses(HexLinkPeer peer)
    {
        if (linkTrust?.Find(peer.Device.Id) is not { } known || peer.IsClosed)
            return;
        HexLinkConnection connection = peer.Session.Connection;
        HexLinkEndpoint? reached = connection.Dialled ? HexLinkRedial.Endpoint(connection.Address, known.Port) : null;
        // The endpoint this link is through leads next time: the one dialled, or for a link the device made the address it
        // dialled from with the port it listens on (the first it advertises), which is the way it reached this machine
        // and so very likely the way back
        HexLinkEndpoint? worked = reached ?? (peer.RedialAddresses is [var from, ..]
            && IPAddress.TryParse(connection.Address, out var observed)
            && from.Host == HexLinkAddresses.Show(observed) ? from : null);
        if (worked is { } through)
            linkRedial.Linked(peer.Device.Id, through);
        linkRedial.Remember(peer.Device.Id, peer.RedialAddresses, reached);
        linkDirty = true;
    }

    private void LinkNetworkAddressChanged(object? sender, EventArgs args)
    {
        IReadOnlyList<string> current = HexLinkRedial.LocalAddresses(loopbackOnly: false);
        PostLink(() =>
        {
            if (!linkListeningForAddressChanges)
                return;
            linkDiscovery?.ScheduleRefresh();
            if (linkListenAddresses.SequenceEqual(current))
                return;
            linkListenAddresses = current;
            linkTailnet?.Refresh();
            if (linkServices is { } services)
            {
                foreach (HexLinkPeer peer in LinkPeers)
                    peer.Session.TellLatest("link/addresses", services.RedialAdvertisement());
            }

            // A different network (Wi-Fi changed, Tailscale came back) may make a device reachable that wasn't a minute
            // ago, so the ones waiting out their backoff are tried now rather than when it's up
            LinkRedialNow();
        });
    }

    private DateTime linkTickedAt = DateTime.UtcNow;

    /// <summary>Every known device that isn't linked, or held off by the person, dialled now whatever it was waiting for.</summary>
    private void LinkRedialNow()
    {
        if (linkTrust is null || link is null)
            return;
        foreach (HexLinkKnown known in linkTrust.Known)
        {
            string id = known.Device.Id;
            if (!linkHeldOff.Contains(id) && link.PeerOf(id) is null)
                linkRedial.Soon(id);
        }

        LinkRedialDue();
    }

    // A link gone, said unless Link itself was turned off
    private void LinkClosed(HexLinkDevice device, string why)
    {
        if (linkPresence.Remove(device.Id))
        {
            linkPresenceVersion++;
            LinkUpdateExplorerPresence();
        }
        linkDirty = true;
        if (linkTransport is null)
            return;

        // A known device that dropped (the machine slept, the network changed) and wasn't cut by the person is got back at
        // once, and shown as being reconnected rather than offline until it's linked or refuses
        if (linkTrust?.Find(device.Id) is not null && !linkHeldOff.Contains(device.Id) && link?.PeerOf(device.Id) is null)
            linkRedial.Dropped(device.Id);
        Say(Said("link.disconnected", ("device", LinkNameOf(device.Id, device.Name)), ("why", why)));
    }

    // A device forgotten here (or elsewhere through the file): what's shown of it goes
    private void LinkTrustChanged(string id) => PostLink(() =>
    {
        if (linkTrust?.Find(id) is null)
            linkRedial.Forget(id);
        linkDirty = true;
    });

    /* Redialling the known devices */

    /// <summary>
    /// The known devices that aren't linked and whose wait is over dialled, each at the addresses it was last at and
    /// those the LAN says it's at now, best first (HexLinkAddresses.Preferred). One that can't be reached waits longer
    /// each time (HexLinkRedial).
    /// </summary>
    private void LinkRedialDue()
    {
        if (linkTransport is not { } transport || linkTrust is not { } trust || link is null)
            return;
        IReadOnlyList<HexLinkKnown> knownDevices = trust.Known;
        if (knownDevices.Count == 0)
            return;

        DateTime now = DateTime.UtcNow;
        IReadOnlyList<HexLinkNearby> nearby = linkDiscovery?.Found ?? [];
        CancellationToken stop = SafeLinkCancelToken();
        for (int i = 0; i < knownDevices.Count; i++)
        {
            HexLinkKnown known = knownDevices[i];
            string id = known.Device.Id;
            if (linkDialling.Contains(id) || linkHeldOff.Contains(id) || linkManualDials.GetValueOrDefault(id)?.Connecting == true || link.PeerOf(id) is not null || transport.LinkTo(id) is not null || !linkRedial.Due(id, now))
                continue;

            HexLinkEndpoint[] tries = LinkDialRoutes(known, nearby, linkRedial.Addresses(id), linkRedial.LastLinked(id));
            if (tries.Length == 0)
            {
                linkRedial.Failed(id, now, "no_address", "No listening address is known for this device.");
                linkDirty = true;
                continue;
            }

            HexLinkEndpoint? expectedRoute = known.PreferredRoute;
            linkDialling.Add(id);
            linkDirty = true;
            _ = Task.Run(async () =>
            {
                string? why = null;
                string? detail = null;
                foreach (var (host, port) in tries)
                {
                    if (stop.IsCancellationRequested || trust.Find(id)?.PreferredRoute != expectedRoute)
                        break;
                    PostLink(() => linkRedial.Trying(id, new HexLinkEndpoint(host, port)));
                    try
                    {
                        // A short connect, so a dead address ahead of the live one costs seconds and not the handshake's ten
                        HexLinkConnection connection = await transport.Dial(host, port, id, stop, HexLinkRedial.CONNECT);
                        HexLinkPeer? peer = await LinkAdd(connection, stop);
                        PostLink(() =>
                        {
                            if (linkTransport != transport)
                                return;
                            linkDialling.Remove(id);
                            if (peer is null)
                            {
                                if (!stop.IsCancellationRequested)
                                    linkRedial.Failed(id, DateTime.UtcNow, "hello", "The device connected, then Link could not say hello.");
                            }
                            else if (HexLinkRedial.Endpoint(connection.Address, port) is { } worked)
                                linkRedial.Linked(id, worked);
                            linkDirty = true;
                        });
                        return;
                    }
                    catch (HexLinkRefused e) when (e.Reason == "busy")
                    {
                        // Linked meanwhile the other way, nothing to do
                        PostLink(() =>
                        {
                            if (linkTransport != transport)
                                return;
                            linkDialling.Remove(id);
                            if (link?.PeerOf(id) is null)
                                linkRedial.Failed(id, DateTime.UtcNow, "busy", e.Message);
                            linkDirty = true;
                        });
                        return;
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        PostLink(() =>
                        {
                            if (linkTransport == transport)
                                linkDialling.Remove(id);
                        });
                        return;
                    }
                    catch (Exception e)
                    {
                        why = e is HexLinkRefused refused ? refused.Reason : e.Message;
                        detail = e.Message;
                    }
                }

                if (stop.IsCancellationRequested)
                {
                    PostLink(() =>
                    {
                        if (linkTransport == transport)
                            linkDialling.Remove(id);
                    });
                    return;
                }

                string said = why ?? "unreachable";
                PostLink(() =>
                {
                    if (linkTransport != transport)
                        return;
                    linkDialling.Remove(id);
                    if (trust.Find(id)?.PreferredRoute == expectedRoute)
                        linkRedial.Failed(id, DateTime.UtcNow, said, detail);
                    linkDirty = true;
                    LinkRedialRefused?.Invoke(id, said);
                });
            }, stop);
        }
    }

    /// <summary>A redial that didn't link, the device and why in a word (unknown when the other end has forgotten this one), for a self test to see.</summary>
    internal Action<string, string>? LinkRedialRefused { get; set; }

    /// <summary>
    /// Where a known device can be dialled: the address and port it was last at, and every address the LAN says it's at
    /// now (matched by the start of its id), then what that device advertised over its authenticated connection.
    /// </summary>
    internal static List<(string Host, int Port)> LinkAddressesOf(HexLinkKnown known, IReadOnlyList<HexLinkNearby> nearby,
        IReadOnlyList<HexLinkEndpoint>? remembered = null)
    {
        var tries = new List<(string Host, int Port)>();
        foreach (HexLinkNearby heard in nearby)
        {
            if (heard.Port <= 0 || !known.Device.Id.StartsWith(heard.Id8, StringComparison.OrdinalIgnoreCase) || heard.Id8.Length < 8)
                continue;
            foreach (IPAddress address in HexLinkAddresses.Preferred(heard.Addresses))
                tries.Add((address.ToString(), heard.Port));
        }

        if (known.Address.Length > 0 && known.Port > 0 && !tries.Contains((known.Address, known.Port)))
            tries.Add((known.Address, known.Port));
        if (remembered is not null)
        {
            foreach (HexLinkEndpoint endpoint in remembered)
                if (!tries.Contains((endpoint.Host, endpoint.Port)))
                    tries.Add((endpoint.Host, endpoint.Port));
        }
        return tries;
    }

    /* The LAN */

    // Looked at while Link is on, told about this device while link_discoverable is on as well
    private void LinkAnnounce(bool discover)
    {
        if (!discover || linkTransport is null || linkIdentity is null)
        {
            linkDiscovery?.StopAnnouncing();
            return;
        }

        if (linkDiscovery is null)
        {
            linkDiscovery = new HexLinkDiscovery { Changed = LinkNearbyMoved };
            if (!linkDiscovery.Browse() && linkDiscovery.Off is { } off)
                Console.WriteLine($"[Hex] Link can't look for Hexes on the LAN, {off}");
        }

        LinkTailnetStart();

        if (settings.LinkDiscoverable && HexHost.Listens && linkTransport.Port > 0)
            linkDiscovery.Announce(linkIdentity.Name, linkIdentity.Id, linkTransport.Port);
        else
            linkDiscovery.StopAnnouncing();
    }

    // Somebody heard on the LAN: a known device among them is dialled at once rather than when its wait is up
    private void LinkNearbyMoved() => PostLink(() =>
    {
        if (linkTrust is not { } trust || linkDiscovery is not { } discovery)
            return;
        IReadOnlyList<HexLinkNearby> found = discovery.Found;
        if (found.Count == 0)
        {
            if (linkNearbyAddresses.Count > 0)
                linkNearbyAddresses.Clear();
            linkDirty = true;
            return;
        }

        IReadOnlyList<HexLinkKnown> knownDevices = trust.Known;
        var stillNearby = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < found.Count; i++)
        {
            HexLinkNearby heard = found[i];
            if (heard.Id8.Length < 8 || FindKnownByIdPrefix(knownDevices, heard.Id8) is not { } known)
                continue;
            string id = known.Device.Id;
            string address = $"{heard.Port}/{string.Join(",", HexLinkAddresses.Preferred(heard.Addresses))}";
            if (!linkNearbyAddresses.TryGetValue(id, out string? was) || was != address)
                linkRedial.Soon(id);
            linkNearbyAddresses[id] = address;
            stillNearby.Add(id);
        }

        if (linkNearbyAddresses.Count > stillNearby.Count)
        {
            List<string>? gone = null;
            foreach (string id in linkNearbyAddresses.Keys)
                if (!stillNearby.Contains(id))
                    (gone ??= []).Add(id);
            if (gone is not null)
                for (int i = 0; i < gone.Count; i++)
                    linkNearbyAddresses.Remove(gone[i]);
        }

        linkDirty = true;
    });

    private static HexLinkKnown? FindKnownByIdPrefix(IReadOnlyList<HexLinkKnown> knownDevices, string prefix)
    {
        for (int i = 0; i < knownDevices.Count; i++)
            if (knownDevices[i].Device.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return knownDevices[i];
        return null;
    }

    /* The workspace as the links describe it */

    /// <summary>
    /// The workspace's folders looked at, and when they changed (or <paramref name="force"/>) the description the links
    /// give made again off the editor's thread, with git asked where each folder's repository is and what it's on.
    /// </summary>
    private void LinkLookAtWorkspace(bool force)
    {
        if (linkServices is not { } services)
            return;
        List<string> workspaceFolders = explorer.workspace.Folders;
        string[] extraFolders = linkTestExtraFolders;

        // The repositories are asked again only while somebody is linked to see them: git is not spawned for an idle, unlinked Link
        // (a device linking sets the wait to nothing, so its first look is the next tick)
        if (force && LinkPeers.Count == 0)
            force = false;
        if (!force && LinkFoldersMatch(workspaceFolders, extraFolders, linkFoldersSeen))
            return;
        if (linkWorkspaceAsking)
            return;

        string[] folders = [.. workspaceFolders, .. extraFolders];

        // Linked index tools also run when this Hex's local MCP pipe is disabled.
        McpFolders();
        linkFoldersSeen = folders;
        linkGitWait = LINK_GIT_EVERY;
        linkWorkspaceAsking = true;
        string name = explorer.workspace.FilePath is { } file ? Path.GetFileNameWithoutExtension(file) : string.Empty;

        // The folders at once, so a hello said before git has answered says them; their repositories when it has
        HexLinkWorkspace current = services.Workspace;
        if (!LinkWorkspaceFoldersMatch(current.Folders, folders))
            services.Workspace = LinkDescribeWorkspace(name, folders, _ => null) with { Repositories = current.Repositories };

        int generation = linkGeneration;
        CancellationToken stop = SafeLinkCancelToken();
        _ = Task.Run(() =>
        {
            if (stop.IsCancellationRequested || generation != Volatile.Read(ref linkGeneration))
                return;
            HexLinkWorkspace described;
            try
            {
                described = LinkDescribeWorkspace(name, folders, HexLinkWorkspaces.RepositoryOf);
            }
            catch (Exception e)
            {
                Console.WriteLine($"[Hex] Link couldn't describe the workspace, {e.Message}");
                described = LinkDescribeWorkspace(name, folders, _ => null);
            }

            if (stop.IsCancellationRequested || generation != Volatile.Read(ref linkGeneration) || !ReferenceEquals(linkServices, services))
                return;
            services.Workspace = described;
            PostLink(() =>
            {
                if (generation == linkGeneration)
                    linkWorkspaceAsking = false;
            });
        }, stop);
    }

    private static bool LinkFoldersMatch(List<string> workspaceFolders, string[] extraFolders, string[] seen)
    {
        int count = workspaceFolders.Count;
        if (seen.Length != count + extraFolders.Length)
            return false;
        StringComparer cmp = PlatformPaths.Comparer;
        for (int i = 0; i < count; i++)
            if (!cmp.Equals(workspaceFolders[i], seen[i]))
                return false;
        for (int i = 0; i < extraFolders.Length; i++)
            if (!cmp.Equals(extraFolders[i], seen[count + i]))
                return false;
        return true;
    }

    private static bool LinkWorkspaceFoldersMatch(IReadOnlyList<HexLinkFolder> current, string[] folders)
    {
        if (current.Count != folders.Length)
            return false;
        StringComparer cmp = PlatformPaths.Comparer;
        for (int i = 0; i < folders.Length; i++)
            if (!cmp.Equals(current[i].Path, folders[i]))
                return false;
        return true;
    }

    /// <summary>
    /// The hub pumped and something moved (DawnScene.McpAgents): what the fleet's rows carry besides made again, the
    /// devices watching the fleet told, and each chat whose version moved said to have to the devices that have it open.
    /// </summary>
    private void LinkHubMoved()
    {
        if (link is null || linkServices is null)
            return;

        HexHubSnapshot snapshot = host.AgentHubSnapshot;
        var extras = new Dictionary<int, HexLinkChatExtra>();
        foreach (HexHubRow row in snapshot.Rows.Values)
        {
            HexAgentChat chat = row.Chat;
            bool waiting = chat.FirstPending(HexAgentEntryKind.Question) is not null || HexAgentChat.Approvals(chat).Any();
            string? step = chat.Plan is { Unfinished: true, Doing: { } doing } ? doing.Text : null;
            if (waiting || step is not null)
                extras[row.Id] = new HexLinkChatExtra(waiting, step);
        }

        linkServices.FleetExtras = extras;
        link.FleetMoved();
        foreach (HexHubRow row in snapshot.Rows.Values)
        {
            if (linkChatVersions.TryGetValue(row.Id, out int was) && was == row.Version)
                continue;
            linkChatVersions[row.Id] = row.Version;
            link.ChatMoved(row.Id);
        }
    }
}

/// <summary>Where a device's person is in a file, as they last said, and when that was (UTC).</summary>
internal sealed record LinkPresenceSeen(HexLinkDevice Device, HexLinkPresence? Presence, DateTime When);
