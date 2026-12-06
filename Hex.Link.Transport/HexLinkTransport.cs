using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace Hex.Core;

/// <summary>
/// Link's door (docs/hex-link-plan.md, 3.2 and 3.5): the listener, the dialling, and the few lines either end says after
/// the TLS handshake before a connection is handed to the protocol as a <see cref="HexLinkConnection"/>.
/// <para>
/// Nothing listens before <see cref="Start"/>. A connection from an address that isn't private is closed before TLS
/// starts. TLS 1.2 or 1.3, both ends present their certificate, and neither is checked against a CA or a host name: the
/// validation callback only notes the SHA-256 of the other's public key, its pin, and lets the handshake finish. Who's
/// let in is decided after it, by the first lines, because on TLS 1.3 a client only learns that the server didn't like
/// its certificate when it next reads, so a refusal made inside the handshake can't be told from a broken network.
/// </para>
/// <para>
/// The lines, each ending with a line feed:
/// <code>
/// dialler:  HEX-LINK 1 link {"name":"Mac","os":"macos","arch":"arm64","version":"3.3.0"}
/// listener: NO unknown                       (and closes) or its own HEX-LINK 1 link {...}
/// dialler:  OK                               or NO busy, and both hand the connection on
/// </code>
/// The listener only ever says <c>NO unknown</c> to a pin it doesn't know, which is all an unpaired device is shown.
/// A pairing starts the same with <c>pair</c> for <c>link</c> and carries on with the exchange in HexLinkTransport.Pairing.
/// </para>
/// <para>
/// One link a device. A second to a device already linked is refused (<c>NO busy</c>) unless the first is dead. When two
/// machines dial each other at the same moment both connections reach the last line together, and the one dialled by the
/// device with the lower id is kept on both sides (<see cref="Claim"/>), so they agree without a further word.
/// </para>
/// </summary>
internal sealed partial class HexLinkTransport : IDisposable
{
    /// <summary>The port Link listens on unless the <c>link_port</c> setting says another.</summary>
    public const int DEFAULT_PORT = HexSettings.DefaultLinkPort;

    // How long the handshake and the first lines may take, from the connection coming in or going out
    private const int HANDSHAKE_MS = 10000;

    // How many connections may be in the handshake at once, more are closed straight away
    // (a joiner holding an invite dials every address the invite names, so one source may hold several of them)
    private const int MOST_HANDSHAKES = 12;

    // How many of those one address may hold, so one joiner's parallel dials aren't counted against everybody else
    private const int MOST_HANDSHAKES_PER_SOURCE = 6;

    // How long a connection that has said nothing at all may sit before it's let go
    private const int FIRST_BYTES_MS = 3000;

    // How many links at once
    private const int MOST_LINKS = HexLinkLimits.MOST;

    // The longest first line, the device's name is the most of it
    private const int LINE_MOST = 4096;

    // The longest name a device may give itself
    private const int NAME_MOST = 64;

    private readonly HexLinkIdentity identity;
    private readonly HexLinkTrust trust;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Slot> slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Socket> handshaking = [];
    private readonly SemaphoreSlim handshakes = new(MOST_HANDSHAKES, MOST_HANDSHAKES);
    private Socket? listener;
    private CancellationTokenSource? listening;

    // A device's place in the links: a link up, or one the listener said yes to and waits on the dialler's OK for
    private sealed class Slot(Socket socket, bool dialledByMe, string device)
    {
        public Socket Socket { get; } = socket;
        public bool DialledByMe { get; } = dialledByMe;
        public string Device { get; } = device;
        public bool Up { get; set; }
        public HexLinkConnection? Connection { get; set; }
    }

    /// <param name="identity">This device, what it presents.</param>
    /// <param name="trust">The devices it knows, which it lets in and dials, and whose forgetting cuts their link.</param>
    public HexLinkTransport(HexLinkIdentity identity, HexLinkTrust trust)
    {
        this.identity = identity;
        this.trust = trust;
        Admits = address => AllowPublic || HexLinkAddresses.IsPrivate(address);
        trust.Changed += TrustChanged;
    }

    /// <summary>The port it listens on, the one picked when Start was given 0, 0 while it isn't listening.</summary>
    public int Port { get; private set; }

    /// <summary>The address the listener is bound to, if it is running.</summary>
    internal IPAddress? ListeningAddress
    {
        get
        {
            lock (gate)
                return (listener?.LocalEndPoint as IPEndPoint)?.Address;
        }
    }

    /// <summary>Whether it's listening.</summary>
    public bool Listening
    {
        get
        {
            lock (gate)
                return listener is not null;
        }
    }

    /// <summary>Allow connections to and from public addresses when the user enables them in Devices.</summary>
    public bool AllowPublic { get => Volatile.Read(ref allowPublic); set => Volatile.Write(ref allowPublic, value); }
    private bool allowPublic;

    /// <summary>
    /// Whether a connection from an address is let as far as TLS, private ones unless <see cref="AllowPublic"/>. A test
    /// changes it to see a refused address refused, there being no public address to connect from in one.
    /// </summary>
    public Func<IPAddress, bool> Admits { get; set; }

    /// <summary>A known device linked in, on a background thread. Whoever takes it owns it and disposes it when done.</summary>
    public Action<HexLinkConnection>? Accepted { get; set; }

    /// <summary>A link came or went, or pairing opened or closed, on whichever thread it happened on.</summary>
    public Action? Changed { get; set; }

    /// <summary>Where refusals, links and pairings are written, none when null.</summary>
    public HexLinkAudit? Audit { get; set; }

    internal HexLinkBulkSupport BulkSupport { get; init; } = HexLinkBulkSupport.Zstandard;

    /// <summary>The links up now.</summary>
    public IReadOnlyList<HexLinkConnection> Links
    {
        get
        {
            lock (gate)
                return [.. slots.Values.Where(slot => slot.Up && slot.Connection is not null).Select(slot => slot.Connection!)];
        }
    }

    /// <summary>The link to a device, null when there's none up.</summary>
    public HexLinkConnection? LinkTo(string id)
    {
        lock (gate)
            return slots.TryGetValue(id, out Slot? slot) && slot.Up ? slot.Connection : null;
    }

    /// <summary>
    /// Starts listening on a port, 0 for any free one (<see cref="Port"/> says which). The default listens on every
    /// address, dual-stack where available. Local tests can bind only to IPv4 loopback.
    /// </summary>
    public void Start(int port, bool loopbackOnly = false)
    {
        lock (gate)
        {
            if (listener is not null)
                return;

            Socket socket = Bind(port, loopbackOnly);
            socket.Listen(16);
            listener = socket;
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            listening = new CancellationTokenSource();
            CancellationToken stop = listening.Token;
            _ = Task.Run(() => AcceptAll(socket, stop));
        }

        Audit?.Write("listening", "", $"port {Port}");
        Changed?.Invoke();
    }

    private static Socket Bind(int port, bool loopbackOnly)
    {
        if (!loopbackOnly && Socket.OSSupportsIPv6)
        {
            var dual = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                dual.DualMode = true;
                dual.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                return dual;
            }
            catch (SocketException e) when (e.SocketErrorCode is not (SocketError.AddressAlreadyInUse or SocketError.AccessDenied))
            {
                dual.Dispose();
            }
        }

        var four = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            four.Bind(new IPEndPoint(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port));
            return four;
        }
        catch
        {
            four.Dispose();
            throw;
        }
    }

    /// <summary>Stops listening and closes every link and every connection still in its handshake. Pairing closes too.</summary>
    public void Stop()
    {
        List<HexLinkConnection> connections;
        List<Socket> sockets;
        bool was;
        lock (gate)
        {
            was = listener is not null;
            listening?.Cancel();
            listening?.Dispose();
            listening = null;
            listener?.Dispose();
            listener = null;
            Port = 0;
            connections = [.. slots.Values.Select(slot => slot.Connection).OfType<HexLinkConnection>()];
            sockets = [.. handshaking, .. slots.Values.Where(slot => slot.Connection is null).Select(slot => slot.Socket)];
            slots.Clear();
            handshaking.Clear();
        }

        ClosePairing();
        foreach (HexLinkConnection connection in connections)
            connection.Dispose();
        foreach (Socket socket in sockets)
            socket.Dispose();

        if (was)
        {
            Audit?.Write("stopped");
            Changed?.Invoke();
        }
    }

    // The connection for a place that's up, which gives its place back when it's disposed
    private HexLinkConnection Up(Slot slot, SslStream ssl, HexLinkDevice said, string address, int port, bool dialled,
        HexLinkBulkSupport bulk, string? savedHost = null)
    {
        string id = said.Id;
        try { trust.Seen(id, said, savedHost ?? address, port); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Audit?.Write("link metadata", id, $"Can't save the address for {said.Name}: {error.Message}");
        }
        HexLinkDevice device = trust.Find(id)?.Device ?? said;
        HexLinkConnection? connection = null;
        connection = new HexLinkConnection(ssl, device, address, dialled, () => trust.Find(id)?.Rights ?? HexLinkRights.None, () =>
        {
            bool gone = false;
            lock (gate)
            {
                if (slots.TryGetValue(id, out Slot? held) && held == slot)
                {
                    slots.Remove(id);
                    gone = true;
                }
            }

            HexLinkSession.MarkConnectionClosed(connection!, "the connection closed");
            if (gone)
            {
                Audit?.Write("link down", id, address);
                Changed?.Invoke();
            }
        }, bulk, Audit);

        bool cut;
        lock (gate)
        {
            slot.Connection = connection;
            cut = !slots.TryGetValue(id, out Slot? held) || held != slot;
        }

        // Stopped or forgotten while it was coming up
        if (cut)
            connection.Dispose();
        else
        {
            Audit?.Write("link up", id, $"{address}, {(dialled ? "dialled" : "came in")}, {ssl.SslProtocol}");
            Changed?.Invoke();
        }

        return connection;
    }

    // A device forgotten is cut the moment it is, whatever it was doing
    private void TrustChanged(string id)
    {
        if (trust.Find(id) is not null)
            return;

        Slot? slot;
        lock (gate)
        {
            if (slots.Remove(id, out slot) is false)
                return;
        }

        Audit?.Write("forgotten", id, "its link cut");
        if (slot.Connection is { } connection)
            connection.Dispose();
        else
            slot.Socket.Dispose();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        trust.Changed -= TrustChanged;
        Stop();
        lock (sourceGate)
        {
            handshakesDisposed = true;
            if (heldGlobalHandshakes == 0)
                handshakes.Dispose();
        }
    }
}
