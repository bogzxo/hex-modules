using System.Text.Json.Nodes;

namespace Hex.Core;

/// <summary>
/// The links of a running Hex. A connection the transport hands over (dialled or taken in) becomes a session with both
/// halves over it, the host answering what the device asks here and the peer asking what this machine wants there,
/// and says hello. What the editor tells it (the hub moved, a chat moved, a device's rights changed) goes to every
/// link; where a device's person is goes on to the other devices that may see here. At most <see cref="MOST"/> at once.
/// </summary>
internal sealed partial class HexLink(IHexLinkServices services) : IDisposable
{
    /// <summary>The most links at once.</summary>
    public const int MOST = 64;

    internal HexLinkClaimExchange Claims { get; } = new(services);

    // A link up, its session and its two halves, and whether hello has been said both ways (Peers lists it from then)
    private sealed record Joined(HexLinkSession Session, HexLinkHost Host, HexLinkPeer Peer)
    {
        public bool Hello { get; set; }
        public int Gone;
        public TalkRate TalkRate { get; } = new();
    }

    private readonly List<Joined> links = [];

    /// <summary>How often a link is pinged, 20 seconds unless a test wants it sooner.</summary>
    public TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How often a watched file is looked at, a second unless a test wants it sooner.</summary>
    public TimeSpan WatchEvery { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>A link came or went, or something shown of one moved. On whatever thread it happened on.</summary>
    public Action? Changed { get; set; }

    /// <summary>A link went, with the device and why, for the audit log and a notice.</summary>
    public Action<HexLinkDevice, string>? Closed { get; set; }

    private IReadOnlyList<HexLinkPeer> peers = [];

    /// <summary>The other machines linked now, those that said hello.</summary>
    public IReadOnlyList<HexLinkPeer> Peers => Volatile.Read(ref peers);

    // Called under the links lock, only when the set of public peers changes.
    private void PublishPeers() =>
        Volatile.Write(ref peers, Array.AsReadOnly(links.Where(link => link.Hello).Select(link => link.Peer).ToArray()));

    /// <summary>The linked device of an id, null when it isn't linked.</summary>
    public HexLinkPeer? PeerOf(string deviceId)
    {
        lock (links)
            return links.FirstOrDefault(link => link.Peer.Device.Id == deviceId)?.Peer;
    }

    /// <summary>
    /// A connection taken on: the session made and started, hello said both ways. The peer once it's up; throws (and
    /// closes the connection) when there are <see cref="MOST"/> already, the device is linked already, or hello failed.
    /// </summary>
    public async Task<HexLinkPeer> Add(HexLinkConnection connection, CancellationToken cancel = default)
    {
        if (HexLinkSession.IsConnectionClosed(connection))
        {
            connection.Dispose();
            throw new HexLinkException(HexLinkErrors.CLOSED, $"{connection.Device.Name} wasn't linked, the connection closed.");
        }

        var session = new HexLinkSession(connection) { PingEvery = PingEvery };
        var host = new HexLinkHost(session, services) { WatchEvery = WatchEvery, ClaimExchange = Claims, ClaimChanged = () => Changed?.Invoke() };
        var peer = new HexLinkPeer(session, services.Device);
        host.GitFollowPeer = peer;
        peer.Tunnels = host.Tunnels;
        WatchShares();
        var joined = new Joined(session, host, peer);
        Joined? replaced = null;
        lock (links)
        {
            Joined? existing = links.FirstOrDefault(link => link.Session.Connection.Device.Id == connection.Device.Id);
            // Two devices that dial each other at once each hold a different connection. Both keep the one dialled by the
            // lower id, so neither refuses the other's and both ends of the link die and redial in a loop.
            // A connection already displaced or closed by the transport is always replaced so its async close never races BUSY.
            bool existingDead = existing is not null && (existing.Session.IsClosed || HexLinkSession.IsConnectionClosed(existing.Session.Connection));
            bool replaces = existing is not null && (existingDead || (Preferred(connection) && !Preferred(existing.Session.Connection)));
            string? refused = existing is not null && !replaces ? "it's linked already"
                : links.Count - (replaces ? 1 : 0) >= MOST ? $"this Hex has {MOST} links already" : null;
            if (refused is not null)
            {
                connection.Dispose();
                throw new HexLinkException(HexLinkErrors.BUSY, $"{connection.Device.Name} wasn't linked, {refused}.");
            }

            if (replaces)
            {
                replaced = existing;
                links.Remove(existing!);
                everyLink = null;
                if (existing!.Hello)
                    PublishPeers();
            }
            links.Add(joined);
            everyLink = null;
        }
        replaced?.Session.Close("replaced by the connection both ends keep");

        session.Requested = host.Handle;
        session.ToldAsync = (method, parameters) => method == HexLinkTalk.METHOD
            ? HearTalk(joined, parameters)
            : host.Told(method, parameters) ? ValueTask.CompletedTask : peer.ToldAsync(method, parameters);
        host.DirectlyLinked = id =>
        {
            lock (links)
                return links.Any(link => link.Session.Connection.Device.Id == id);
        };
        host.PresenceSaid = Said;
        host.PortsChanged = () => services.Ports?.PeerUp(peer);
        peer.RightsChanged += () => services.Ports?.PeerUp(peer);
        peer.Changed = () => Changed?.Invoke();
        session.Closed += (_, why) => Gone(joined, why);
        if (session.IsClosed || HexLinkSession.IsConnectionClosed(connection))
        {
            session.Close("replaced before hello");
            Gone(joined, session.Why ?? "replaced before hello");
            throw new HexLinkException(HexLinkErrors.CLOSED, $"{connection.Device.Name} wasn't linked, the connection closed.");
        }
        session.Start();

        try
        {
            await peer.Hello(cancel);
        }
        catch (Exception)
        {
            session.Close("hello failed");
            throw;
        }

        lock (links)
        {
            joined.Hello = true;
            PublishPeers();
        }
        Claims.Join(peer);
        services.Ports?.PeerUp(peer);
        Changed?.Invoke();
        return peer;
    }

    private int watchingShares;

    // Shares moving is told to every link: it closes what's no longer shared with its device and says so
    private void WatchShares()
    {
        if (services.Ports is not { } ports || Interlocked.Exchange(ref watchingShares, 1) != 0)
            return;
        ports.Audit ??= services.Audit;
        ports.SharesChanged += SharesMoved;
    }

    private void SharesMoved()
    {
        foreach (Joined link in All())
            link.Host.Tunnels.Revalidate();
    }

    // Where a device's person is, heard by its link's host half: its peer told, and the other devices that may see here
    private void Said(HexLinkHost from, HexLinkPresence? presence)
    {
        Joined[] all;
        lock (links)
            all = [.. links];
        foreach (Joined link in all)
        {
            if (link.Host == from)
                link.Peer.Heard(presence);
            else
                link.Host.PassOn(from.Device, presence);
        }
    }

    private void Gone(Joined joined, string why)
    {
        if (Interlocked.Exchange(ref joined.Gone, 1) != 0)
            return;
        bool stillLinked;
        lock (links)
        {
            if (links.Remove(joined))
            {
                everyLink = null;
                if (joined.Hello)
                    PublishPeers();
            }
            // A connection replaced by the one both ends keep goes without the device going, so nothing is told it went
            stillLinked = links.Any(link => link.Session.Connection.Device.Id == joined.Session.Connection.Device.Id);
        }
        Claims.Left(joined.Peer);
        joined.Host.Dispose();
        joined.Peer.Dispose();
        if (!stillLinked)
        {
            if (joined.Session.PeerSaidBye)
                ByeHeard?.Invoke(joined.Session.Connection.Device);
            services.Ports?.PeerDown(joined.Session.Connection.Device.Id);
            Closed?.Invoke(joined.Session.Connection.Device, why);
        }
        Changed?.Invoke();
    }

    /// <summary>Whether a connection is the one both ends keep when a device is connected twice: the one the lower device id dialled.</summary>
    internal bool Preferred(HexLinkConnection connection)
    {
        int order = string.CompareOrdinal(services.Device.Id, connection.Device.Id);
        return connection.Dialled ? order < 0 : order > 0;
    }

    /// <summary>A device's link cut (forgotten, or the person said so), false when it wasn't linked.</summary>
    public bool Remove(string deviceId, string why = "it was cut here", bool bye = false)
    {
        Joined? found;
        lock (links)
            found = links.FirstOrDefault(link => link.Session.Connection.Device.Id == deviceId);
        if (found is null)
            return false;
        if (!bye)
        {
            found.Session.Close(why);
            return true;
        }

        // Told first that this was by hand, so the other end holds off dialling and says who cut it
        HexLinkSession session = found.Session;
        _ = Task.Run(async () =>
        {
            try
            {
                await session.TellAsync(HexLinkSession.BYE).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
                await Task.Delay(150);
            }
            catch (Exception) { }
            finally { session.Close(why); }
        });
        return true;
    }

    /// <summary>A device whose person cut the link by hand (it said so before closing): not to be dialled again until it connects.</summary>
    public Action<HexLinkDevice>? ByeHeard { get; set; }

    // The links as an array, made again only after one came or went, so the editor's every-tick pump copies nothing
    private Joined[]? everyLink;

    private Joined[] All()
    {
        lock (links)
            return everyLink ??= [.. links];
    }

    /// <summary>The hub's snapshot moved, the fleet sent on to the devices watching it.</summary>
    public void FleetMoved()
    {
        foreach (Joined link in All())
            link.Host.FleetMoved();
    }

    /// <summary>A chat moved, what changed sent on to the devices that have it open.</summary>
    public void ChatMoved(int id)
    {
        foreach (Joined link in All())
            link.Host.ChatMoved(id);
    }

    /// <summary>What a device may do here changed, told to it; with nothing left the link stays, it just can't do anything.</summary>
    public void RightsMoved(string deviceId)
    {
        foreach (Joined link in All())
        {
            if (link.Session.Connection.Device.Id == deviceId)
            {
                link.Host.RightsMoved();
                link.Peer.RefreshSyncReport();
            }
        }
    }

    /// <summary>
    /// Whether this machine shares its predictions may have changed (the setting, or the model here), each device that
    /// may ask told when what it's served changed (link/serves).
    /// </summary>
    public void PredictionsMoved()
    {
        foreach (Joined link in All())
            link.Host.ServesMoved();
    }

    /// <summary>Where this machine's person is, told to every linked device (each at most twice a second).</summary>
    public void SetPresence(HexLinkPresence? presence)
    {
        foreach (Joined link in All())
            link.Peer.SetPresence(presence);
    }

    /// <summary>The mirrored chats of every link patched, on the editor's thread every tick. True when one moved.</summary>
    public bool Pump()
    {
        bool moved = false;
        lock (links)
        {
            if (links.Count == 0)
                return false;
        }

        foreach (Joined link in All())
            moved |= link.Peer.Pump();
        return moved;
    }

    /// <summary>Every link closed.</summary>
    public void Dispose()
    {
        workspaceNotices?.Dispose();
        if (Volatile.Read(ref watchingShares) != 0 && services.Ports is { } ports)
            ports.SharesChanged -= SharesMoved;
        foreach (Joined link in All())
            link.Session.Close("Link was turned off");
    }
}
