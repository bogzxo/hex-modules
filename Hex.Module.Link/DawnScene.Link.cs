using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Text;

using Hex.Core.Modules;

using Horizon.UI.Components;

namespace Hex.Module.Link;

// Hex Link in the running editor (docs/hex-link-plan.md, phase 2). Hex.Core's Link has the door, the devices this one
// knows, the protocol and both halves of a link; this is where they're made, put up and taken down with the link
// setting (or --link), given the editor to answer from (DawnScene.Link.Services), and pumped a tick at a time. Off,
// nothing is made and nothing listens, and all a tick costs is a null check and a look at an empty queue.
//
// The listener, each link's reader and the pairing all run on threads of their own. Whatever they have for the editor
// (a link up, a link gone, a pairing to ask the person about, a notice) is posted to a queue the tick drains, and the
// window loop is woken for it, so a sleeping Hex answers at once. The UI (the Link window, the pairing dialog and
// Agentic's sections, which another part draws) reads the scene's Link* members below, on the editor's thread, and
// redraws when LinkChanged says so.
internal sealed partial class LinkController
{
    // The folder of the settings folder the device's key and the known devices are kept in, and of the data folder
    // the audit log, remote file copies and patches offered go in. HEX_HOME moves both, so two Hexes of one build
    // started with homes of their own (the link self test) are two devices
    private const string LINK_FOLDER = "link";

    // How long the pairing window stays open once it's opened
    internal static readonly TimeSpan LINK_PAIRING_WINDOW = TimeSpan.FromMinutes(5);

    // How often, in seconds, the known devices that aren't linked are looked at for a redial and the workspace's
    // folders for a change, and how often the repositories' branches and heads are asked again whatever happened
    private const float LINK_LOOK_EVERY = 1.0f, LINK_GIT_EVERY = 10.0f;

    // The one Hex scene in the process that has Link up, as with the MCP server
    private static LinkController? linkOwner;

    private HexLinkIdentity? linkIdentity;
    private HexLinkTrust? linkTrust;
    private HexLinkTransport? linkTransport;
    private HexLinkDiscovery? linkDiscovery;
    private HexLink? link;
    private HexLinkAudit? linkAudit;
    private LinkServices? linkServices;
    private CancellationTokenSource? linkCancel;
    private int linkGeneration;
    private string linkData = string.Empty;
    private StatusItem linkItem = null!;

    // Started by a self test with a port and folders of its own, which the settings changing mustn't take down
    private bool linkByTest;

    // What arrived off the editor's thread for it, run by the next tick
    private ConcurrentQueue<Action>? pendingLinkPosts;
    private ConcurrentQueue<Action> linkPosted => LazyInitializer.EnsureInitialized(ref pendingLinkPosts);
    private volatile bool linkDirty;

    // Pending OnEditorForLink completions tracked so StopLink/Unload can cancel them instead of hanging.
    private readonly Lock linkEditorPostsGate = new();
    private readonly HashSet<Action> linkPendingEditorPosts = [];

    // The redials: when each known device is next dialled, those being dialled now, and those the person cut, which
    // aren't dialled again until they're connected by hand or Hex starts again
    private HexLinkRedial linkRedial { get => LazyInitializer.EnsureInitialized(ref field, static () => new()); }
    private HashSet<string> linkDialling { get => LazyInitializer.EnsureInitialized(ref field, static () => new(StringComparer.OrdinalIgnoreCase)); }
    // Those among them the other device cut (it said so before it closed), by the name it had
    private Dictionary<string, string> linkHeldOffBy { get => LazyInitializer.EnsureInitialized(ref field, static () => new(StringComparer.OrdinalIgnoreCase)); }
    private HashSet<string> linkHeldOff { get => LazyInitializer.EnsureInitialized(ref field, static () => new(StringComparer.OrdinalIgnoreCase)); }
    private Dictionary<string, string> linkNearbyAddresses { get => LazyInitializer.EnsureInitialized(ref field, static () => new(StringComparer.OrdinalIgnoreCase)); }
    private volatile IReadOnlyList<string> linkListenAddresses = [];
    private bool linkListeningForAddressChanges;

    public HexLinkRedialState? LinkRedialState(string deviceId) => linkHeldOff.Contains(deviceId) || link?.PeerOf(deviceId) is not null
        ? null : linkRedial.State(deviceId, linkDialling.Contains(deviceId));

    // The versions of the chats as the hub last had them, so only the chats that moved are said to have
    private Dictionary<int, int> linkChatVersions { get => LazyInitializer.EnsureInitialized(ref field, static () => []); }

    private float linkLookWait, linkGitWait;
    private string[] linkFoldersSeen = [];
    private bool linkWorkspaceAsking;

    // Where each device's person is, the latest said, by device id, for the UI to draw
    private Dictionary<string, LinkPresenceSeen> linkPresence { get => LazyInitializer.EnsureInitialized(ref field, static () => new(StringComparer.OrdinalIgnoreCase)); }

    // Moves with every change to linkPresence (made, replaced, removed, cleared), so what is drawn from it is looked at only when it moved
    private int linkPresenceVersion;

    // The pairing waiting on the person here, and the dialog asking them
    private LinkPairingAsk? linkPairingPending;
    private UIDialog? linkPairingDialog;

    /// <summary>The status bar's item and Link itself, when the Link module and the settings or command line say so.</summary>
    private void BuildLink()
    {
        if (!HexModules.IsEnabled(HexModuleId.Link)) return;
        BuildLinkUi();
        if (LinkWanted) StartLink();
    }

    /// <summary>
    /// Whether Link should be up, the Link module plus setting or --link, never for a run of checks. A self test goes by --link alone,
    /// the link suites put it up themselves with folders and a port of their own.
    /// </summary>
    private bool LinkWanted => HexModules.IsEnabled(HexModuleId.Link)
        && ((settings.Link && !options.SelfTest) || (options.Link && !linkFlagTurnedOff))
        && options.Check.Length == 0;

    // Link switched off by hand while the --link flag had it on: the flag no longer holds it up, until it's switched on again
    private bool linkFlagTurnedOff;

    /// <summary>
    /// Link put up or taken down to match the settings, as a row changes or the file is read again; the name and
    /// whether it's found on the LAN changed while it's up taken at once, a new port by starting again.
    /// </summary>
    internal void ApplyLink(bool restart = false)
    {
        if (!HexModules.IsEnabled(HexModuleId.Link))
        {
            if (linkTransport is not null) StopLink();
            return;
        }
        if (linkByTest)
        {
            if (linkTransport is not null) linkTransport.AllowPublic = settings.LinkAllowPublic;
            ApplyLinkMapping();
            return;
        }

        if (LinkWanted && linkTransport is null)
            StartLink(); // Asked at the first share or sync of a folder (see OfferLinkIgnoreFiles' callers), not as Link starts
        else if (!LinkWanted && linkTransport is not null) { StopLink(); Say(Said("link.stopped")); }
        else if (linkTransport is not null && ((linkTransport.AllowPublic && !settings.LinkAllowPublic)
            || (restart && HexHost.Listens && linkTransport.Port != (options.LinkPort ?? settings.LinkPort))))
        { StopLink(); StartLink(); }
        else if (linkTransport is not null)
        {
            linkTransport.AllowPublic = settings.LinkAllowPublic;
            ApplyLinkMapping();
            LinkTakeName();
            LinkAnnounce(!options.SelfTest);
            linkDirty = true;
        }
    }

    /// <summary>
    /// The name link_name says taken while Link is up (a self test's Link too): told to the devices linked now at once
    /// rather than at the next link, the old one said goodbye to on the network and the new one announced.
    /// </summary>
    internal void LinkTakeName()
    {
        if (linkIdentity is null || linkIdentity.Name == LinkNameWanted) return;
        linkIdentity.Name = LinkNameWanted;
        foreach (HexLinkPeer peer in LinkPeers) peer.SayName(linkIdentity.Name);
        linkDiscovery?.StopAnnouncing();
        LinkAnnounce(!options.SelfTest && !linkByTest);
        linkDirty = true;
    }

    /// <summary>What this device is called, the link_name setting or the machine's name.</summary>
    private string LinkNameWanted => HexLinkNames.Clean(settings.LinkName) ?? DefaultLinkName(settings.LinkPort);

    /// <summary>
    /// The machine's name, with the port after it when the port isn't the usual one: two Hexes on one machine have two
    /// ports, so that is what tells them apart in a list.
    /// </summary>
    internal static string DefaultLinkName(int port)
    {
        string machine = HexLinkNames.Clean(System.Environment.MachineName) ?? "Hex";
        return port is > 0 && port != HexSettings.DefaultLinkPort ? HexLinkNames.Clean($"{machine} :{port}") ?? machine : machine;
    }

    public HexLinkIdentityFailure? LinkIdentityFailure { get; private set; }

    /// <summary>Sets aside the old key so the next start can create a new identity.</summary>
    internal bool ResetLinkIdentity(out string? backup, out string? reason)
    {
        backup = null;
        reason = null;
        if (linkTransport is not null || linkKeys is not { } keys) { reason = "Turn Link off before resetting its identity."; return false; }
        try
        {
            backup = HexLinkIdentity.Reset(keys);
            LinkIdentityFailure = null;
            linkAudit?.Write("identity reset", string.Empty, $"Saved the previous identity as {Path.GetFileName(backup)}.");
            linkDirty = true;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            reason = e.Message;
            linkAudit?.Write("identity reset failed", string.Empty, reason);
            return false;
        }
    }

    private void OnLinkPortsChanged() => linkWindowStale = true;

    private CancellationToken SafeLinkCancelToken()
    {
        CancellationTokenSource? cts = linkCancel;
        if (cts is null) return CancellationToken.None;
        try { return cts.Token; }
        catch (ObjectDisposedException) { return new CancellationToken(canceled: true); }
    }

    /// <summary>
    /// Puts Link up: the device's key read (made the first time), the known devices read, the listener on its port
    /// (none on a tablet, which only dials) and the LAN looked at. True when it's up.
    /// </summary>
    /// <param name="port">The port, the setting's (or --link-port's) when null, 0 for any free one.</param>
    /// <param name="home">A folder the key and the known devices go in, and data/ under it the audit log, for a self test; the settings and data folders when null.</param>
    /// <param name="discover">Whether to look for devices on the LAN. Defaults to off in self-tests.</param>
    /// <param name="loopbackOnly">Bind to IPv4 loopback and skip LAN discovery for local-only self-tests.</param>
    internal bool StartLink(int? port = null, string? home = null, bool? discover = null, bool loopbackOnly = false)
    {
        if (!HexModules.IsEnabled(HexModuleId.Link)) return false;
        if (linkTransport is not null) return true;
        if (linkOwner is not null && linkOwner != this) return false;

        try
        {
            string keys = home ?? Path.Combine(TerminalFiles.UserFolder, LINK_FOLDER);
            linkKeys = keys;
            linkData = home is not null ? Path.Combine(home, "data") : Path.Combine(HexData.Root, LINK_FOLDER);
            Directory.CreateDirectory(linkData);
            linkAudit = new HexLinkAudit(Path.Combine(linkData, "audit.log"));
            // A self test's key is never put in the person's Keychain or secret service, the file alone keeps it
            linkIdentity = HexLinkIdentity.LoadOrCreate(keys, LinkNameWanted, fileOnly: options.SelfTest);
            LinkIdentityFailure = null;
            linkTrust = new HexLinkTrust(keys);
            linkRedial.Open(keys, linkTrust.Known.Select(known => known.Device.Id).ToArray());
            linkServices = new LinkServices(this);
            linkServices.Ports.Changed += OnLinkPortsChanged;
            int unpinned = linkServices.FolderAuthorities.MigrateLegacy(
                LinkReadProvisionedFolders().Select(binding => (binding.Folder, binding.DeviceId)));
            if (unpinned > 0)
                linkAudit.Write("authority migration", string.Empty, $"Cleared {unpinned} unverified first-epoch folder binding(s).");
            linkCancel = new CancellationTokenSource();
            CancellationToken stop = linkCancel.Token;
            var started = new HexLink(linkServices)
            {
                Changed = LinkMoved,
                Closed = (device, why) => PostLink(() => LinkClosed(device, why)),
                ByeHeard = device => PostLink(() =>
                {
                    // Cut by hand over there: not dialled again until it connects, and the card says who cut it
                    linkHeldOff.Add(device.Id);
                    linkHeldOffBy[device.Id] = device.Name;
                    linkRedial.Soon(device.Id);
                    linkDirty = true;
                })
            };
            started.TalkHeard += message => PostLink(() => { if (link == started) HearLinkTalk(message); });
            StartLinkAssistant(started);
            link = started;
            LinkTalkRestore();
            linkTransport = new HexLinkTransport(linkIdentity, linkTrust)
            {
                AllowPublic = settings.LinkAllowPublic,
                Audit = linkAudit,
                Accepted = connection => _ = LinkAdd(connection, stop),
                Changed = LinkMoved,
                Paired = result => PostLink(() => LinkPairEnded(result))
            };
            linkTrust.Changed += LinkTrustChanged;
            if (HexHost.Listens)
            {
                linkListenAddresses = HexLinkRedial.LocalAddresses(loopbackOnly);
                linkTransport.Start(port ?? options.LinkPort ?? settings.LinkPort, loopbackOnly);
                if (!loopbackOnly)
                {
                    try { NetworkChange.NetworkAddressChanged += LinkNetworkAddressChanged; linkListeningForAddressChanges = true; }
                    catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
                    { Console.WriteLine($"[Hex] Link can't monitor network address changes, {e.Message}"); }
                }
            }
            ApplyLinkMapping();
            linkOwner = this;
            LinkOn = true;
            if (linkItem is null)
            {
                linkItem = statusBar.Add("$(link)", right: true, pressed: ShowLinkWindow, tooltip: Said("link.status_tip_none"));
                linkItem.IsVisible = () => linkTransport is not null;
                linkItem.ContextMenuBuilder = LinkStatusMenu;
            }
            if (linkEditorNotices is null) BuildLinkEditorNotices();
            if (linkTalkPanel is null) BuildLinkTalk();
            ApplyLinkPredictions();
            RefreshMcpTools();
            AppDomain.CurrentDomain.ProcessExit += StopLinkAtExit;
            linkFoldersSeen = [];
            linkLookWait = 0.0f;
            LinkLookAtWorkspace(force: true);
            LinkAnnounce(!loopbackOnly && (discover ?? !options.SelfTest));

            Say(HexHost.Listens ? Said("link.started", ("port", linkTransport.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))) : Said("link.started_dialling"));
            Console.WriteLine($"[Hex] Link is up as {linkIdentity.Name} ({linkIdentity.Device.Fingerprint}){(HexHost.Listens ? $" on port {linkTransport.Port}" : ", dialling only")}");
            linkDirty = true;
            return true;
        }
        catch (Exception e)
        {
            if (e is HexLinkIdentityLoadException identity)
            {
                LinkIdentityFailure = identity.Failure;
                linkAudit?.Write("identity load failed", string.Empty, $"{identity.Failure.Problem}: {identity.Message}");
            }
            Say(Said("link.failed", ("why", e is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }
                ? Said("link.port_taken", ("port", (port ?? options.LinkPort ?? settings.LinkPort).ToString(System.Globalization.CultureInfo.InvariantCulture)))
                : e.Message)), error: true);
            StopLink();
            linkDirty = false;
            return false;
        }
    }

    /// <summary>Takes Link down: the listener closed, every link cut, the LAN told goodbye and a pairing asked about answered no.</summary>
    internal void StopLink()
    {
        AppDomain.CurrentDomain.ProcessExit -= StopLinkAtExit;
        _ = linkPortMapping?.SetPort(0);
        Interlocked.Increment(ref linkGeneration);
        CancellationTokenSource? cancel = linkCancel;
        linkCancel = null;
        cancel?.Cancel();
        CancelPendingEditorForLink();

        if (linkListeningForAddressChanges) { NetworkChange.NetworkAddressChanged -= LinkNetworkAddressChanged; linkListeningForAddressChanges = false; }
        linkListenAddresses = [];
        if (linkDiscovery is not null) { linkDiscovery.StopAnnouncing(); linkDiscovery.Dispose(); linkDiscovery = null; }
        LinkTailnetStop();

        // What's shared over the links let go of before they go (DawnScene.LinkSync, LinkFiles, LinkPresence)
        LinkLiveStopAll();
        LinkDocumentStop();
        LinkShareStopAll();
        LinkDevicesRowsStop();
        StopLinkAssistant();
        LinkTalkFlush();
        link?.Dispose(); link = null;
        ResetLinkTalk();
        SetLinkClaimSession(null);
        if (linkTrust is not null) linkTrust.Changed -= LinkTrustChanged;
        linkTransport?.Dispose(); linkTransport = null;
        LinkOn = false;
        ApplyLinkPredictions();
        RefreshMcpTools();
        linkIdentity?.Dispose(); linkIdentity = null;
        linkTrust = null;
        if (linkServices is not null) { linkServices.Ports.Changed -= OnLinkPortsChanged; linkServices.Dispose(); linkServices = null; }
        while (pendingLinkPosts?.TryDequeue(out _) == true) { }
        linkWorkspaceAsking = false;
        linkFoldersSeen = [];
        cancel?.Dispose();
        if (linkOwner == this) linkOwner = null;

        linkPairingPending?.Decide(null);
        CloseLinkPairingDialog();
        linkPairingPending = null;
        linkRedial.Clear(); linkDialling.Clear(); linkNearbyAddresses.Clear();
        linkPresence.Clear(); linkPresenceVersion++;
        LinkUpdateExplorerPresence();
        linkChatVersions.Clear();

        // What Link kept per file or folder goes with it: the MCP edit stamps and the private-worktree followers with their timers
        linkMcpEdits.Clear();
        foreach (HexLinkCoalesce follower in privateFollow.Values) follower.Dispose();
        privateFollow.Clear();
        linkByTest = false;
        linkDirty = true;
    }

    private void StopLinkAtExit(object? sender, EventArgs e)
    {
        try { LinkTalkFlush(); linkTransport?.Stop(); linkPortMapping?.SetPort(0).Wait(TimeSpan.FromSeconds(2)); }
        catch (Exception) { } // Going anyway, the sockets close with the process
    }

    /// <summary>Something of Link's moved on another thread, the UI redrawn on the next tick and the window woken for it.</summary>
    private void LinkMoved()
    {
        if (unloaded) return;
        linkDirty = true;
        try { Engine.WindowManager?.Wake(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Something for the editor's thread from one of Link's, run by the next tick, the window woken for it.</summary>
    private void PostLink(Action action)
    {
        if (unloaded) return;
        linkPosted.Enqueue(action);
        try { Engine.WindowManager?.Wake(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Something done on the editor's thread for one of Link's, what it made handed back.</summary>
    private Task<T> OnEditorForLink<T>(Func<T> run, CancellationToken cancel = default)
    {
        if (unloaded || cancel.IsCancellationRequested)
            return Task.FromCanceled<T>(cancel.IsCancellationRequested ? cancel : new CancellationToken(true));

        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration reg = default;
        Action? cancelPost = null;
        cancelPost = () =>
        {
            lock (linkEditorPostsGate) linkPendingEditorPosts.Remove(cancelPost!);
            reg.Dispose();
            done.TrySetCanceled(cancel.IsCancellationRequested ? cancel : new CancellationToken(true));
        };
        lock (linkEditorPostsGate)
        {
            if (unloaded) return Task.FromCanceled<T>(new CancellationToken(true));
            linkPendingEditorPosts.Add(cancelPost);
        }
        if (cancel.CanBeCanceled) { reg = cancel.Register(cancelPost); if (done.Task.IsCompleted) reg.Dispose(); }
        PostLink(() =>
        {
            lock (linkEditorPostsGate) linkPendingEditorPosts.Remove(cancelPost);
            reg.Dispose();
            if (unloaded || cancel.IsCancellationRequested) { done.TrySetCanceled(cancel.IsCancellationRequested ? cancel : new CancellationToken(true)); return; }
            try { done.TrySetResult(run()); }
            catch (Exception e) { done.TrySetException(e); }
        });
        if (unloaded) CancelPendingEditorForLink();
        return done.Task;
    }

    private void CancelPendingEditorForLink()
    {
        Action[] pending;
        lock (linkEditorPostsGate) { if (linkPendingEditorPosts.Count == 0) return; pending = [.. linkPendingEditorPosts]; linkPendingEditorPosts.Clear(); }
        foreach (Action cancel in pending) cancel();
    }

    /// <summary>
    /// Every tick: what arrived for the editor run, the mirrored chats patched, the redials and the workspace looked at
    /// once a second, and the status bar and whoever draws Link told when something moved. Nothing at all while Link is
    /// off and nothing is waiting.
    /// </summary>
    private void UpdateLink(float dt)
    {
        if (!HexModules.IsEnabled(HexModuleId.Link)) return;
        if (LinkOn || linkWindow is not null || linkDirty || pendingLinkPosts is { IsEmpty: false }) PumpLink(dt);
    }

    private void PumpLink(float dt)
    {
        UpdateLinkUi();
        while (pendingLinkPosts?.TryDequeue(out Action? posted) == true)
        {
            try { posted(); }
            catch (Exception e) { Console.WriteLine($"[Hex] something of Link's failed on the editor's thread, {e.Message}"); }
        }
        if (link is not null && link.Pump()) linkDirty = true;
        if (link is not null)
        {
            // Where the person is here told, and where the others are drawn (DawnScene.LinkPresence)
            UpdateLinkClaims(dt);
            UpdateLinkDocument(dt);
            UpdateLinkLiveDocuments(dt);
            UpdateLinkPresence();
        }
        if (linkPairingPending is { IsDecided: true } decided && decided != linkPairAwaitingPeer)
        {
            // One that ended on the other side stays a moment to say so, and closes itself (DawnScene.LinkPairing)
            if (!decided.Ended.IsCancellationRequested || linkPairCloseAt == 0) CloseLinkPairingDialog();
            linkPairingPending = null;
            linkDirty = true;
        }
        if (linkTransport is not null && (linkLookWait -= dt) <= 0.0f)
        {
            linkLookWait = LINK_LOOK_EVERY;
            // A second that took far longer was the machine asleep: whatever was waiting for its minute is tried now
            DateTime ticked = DateTime.UtcNow;
            bool woke = ticked - linkTickedAt > HexLinkRedial.SLEPT;
            linkTickedAt = ticked;
            if (woke) LinkRedialNow(); else LinkRedialDue();
            LinkTailnetLook();
            linkGitWait -= LINK_LOOK_EVERY;
            LinkLookAtWorkspace(force: linkGitWait <= 0.0f);
            ApplyLinkPredictions();
            LinkPredictLookServing();
            LinkAiLookServing();
            CheckLinkHoldAge();
        }
        if (linkDirty)
        {
            linkDirty = false;
            CaptureLinkChatDevices(LinkPeers);
            LinkPredictLookSource();
            LinkAiLookSource();
            LinkRedraw();
        }
    }

    /// <summary>The status bar's item said again and whoever draws Link told.</summary>
    private void LinkRedraw()
    {
        IReadOnlyList<HexLinkPeer> peers = LinkPeers;
        RouteLinkAgentApprovals(peers);
        if (linkItem is not null)
        {
            // Breathing while a device steers something here, so it's seen from across the room
            linkSteeringShown = LinkSteeringNow;
            string glyph = linkSteeringShown ? "$(link~breathe)" : "$(link)";
            int needing = LinkConflicts.Count;
            string who = peers.Count switch
            {
                0 => string.Empty,
                1 => " " + Said("link.status_linked", ("what", OneLine(LinkNameOf(peers[0].Device.Id, peers[0].Device.Name), 18))),
                _ => " " + Said("link.status_linked", ("what", Said("link.status_count", ("count", peers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)))))
            };
            string need = needing > 0 ? " · " + Said("link.status_conflicts", ("count", needing.ToString(System.Globalization.CultureInfo.InvariantCulture))) : string.Empty;
            linkItem.Text = glyph + who + need;
            linkItem.Color = needing > 0 ? LinkWarning : null;
            linkItem.Tooltip = LinkStatusTooltip(peers);
        }
        LinkVersion++;
        LinkChanged?.Invoke();
    }

    private string LinkStatusTooltip(IReadOnlyList<HexLinkPeer> peers)
    {
        if (peers.Count == 0) return Said(linkTransport?.PairingOpen == true ? "link.status_tip_pairing" : "link.status_tip_none");
        if (peers.Count == 1) return Said("link.status_tip", ("devices", FormatLinkDeviceTip(peers[0])));
        var sb = new StringBuilder();
        for (int i = 0; i < peers.Count; i++) { if (i > 0) sb.Append('\n'); sb.Append(FormatLinkDeviceTip(peers[i])); }
        return Said("link.status_tip", ("devices", sb.ToString()));
    }

    private string FormatLinkDeviceTip(HexLinkPeer peer) => Said("link.status_tip_device",
        ("device", LinkNameOf(peer.Device.Id, peer.Device.Name)),
        ("there", LinkRightsSaid(peer.Granted)),
        ("here", LinkRightsSaid(linkTrust?.Find(peer.Device.Id)?.Rights ?? HexLinkRights.None)));

    /// <summary>What a set of rights is, in words, "nothing" when there are none.</summary>
    internal static string LinkRightsSaid(HexLinkRights rights) => rights == HexLinkRights.None
        ? Said("link.rights_none")
        : string.Join(", ", HexLinkTrust.RightsNames(rights).Select(name => Said("link.right_" + name)));
}
