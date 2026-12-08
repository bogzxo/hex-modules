using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace Hex.Core;

internal sealed partial class HexLinkTransport
{
    private readonly Lock sourceGate = new();
    private readonly Dictionary<IPAddress, int> handshakesBySource = [];
    private int heldGlobalHandshakes;
    private bool handshakesDisposed;

    /// <summary>How many handshakes are in progress now, for tests.</summary>
    internal int HandshakesHeld
    {
        get
        {
            lock (sourceGate)
                return handshakesDisposed ? 0 : MOST_HANDSHAKES - handshakes.CurrentCount;
        }
    }

    private static IPAddress NormalizeSource(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal bool IsKnownSource(IPAddress from)
    {
        IPAddress normalized = NormalizeSource(from);
        try
        {
            return trust.Known.Any(known => IPAddress.TryParse(known.Address, out IPAddress? at) && NormalizeSource(at).Equals(normalized));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private bool TakeHandshake(IPAddress from, bool global, out string? refusal)
    {
        from = NormalizeSource(from);
        lock (sourceGate)
        {
            if (handshakesDisposed)
            {
                refusal = null;
                return false;
            }

            int held = handshakesBySource.GetValueOrDefault(from);
            if (held >= MOST_HANDSHAKES_PER_SOURCE)
            {
                refusal = "too many handshakes at once from there";
                return false;
            }

            if (global && !handshakes.Wait(0))
            {
                refusal = "too many handshakes at once";
                return false;
            }

            handshakesBySource[from] = held + 1;
            if (global)
                heldGlobalHandshakes++;
            refusal = null;
            return true;
        }
    }

    private void ReleaseHandshake(IPAddress from, bool global)
    {
        from = NormalizeSource(from);
        lock (sourceGate)
        {
            if (handshakesBySource.TryGetValue(from, out int held) && held > 1)
                handshakesBySource[from] = held - 1;
            else
                handshakesBySource.Remove(from);

            if (global)
            {
                handshakes.Release();
                heldGlobalHandshakes--;
                if (handshakesDisposed && heldGlobalHandshakes == 0)
                    handshakes.Dispose();
            }
        }
    }

    private async Task AcceptAll(Socket socket, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            Socket taken;
            try
            {
                taken = await socket.AcceptAsync(stop);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // A connection that went before it was taken, the next
                continue;
            }

            _ = Task.Run(() => Admit(taken, stop));
        }
    }

    /// <summary>
    /// Takes a connection that came in through the door: the address, the handshake, the first line, then a link handed
    /// to <see cref="Accepted"/>, a pairing, or a refusal.
    /// </summary>
    private async Task Admit(Socket socket, CancellationToken stop)
    {
        IPAddress from = (socket.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        string address = HexLinkAddresses.Show(from);
        if (!Admits(from))
        {
            Audit?.Write("refused", "", $"{address}, not a private address");
            socket.Dispose();
            return;
        }

        // A device already paired with, dialling from the address it was last at, isn't kept out by strangers holding
        // every slot (it still counts against its own address's few)
        bool global = !IsKnownSource(from);
        if (!TakeHandshake(from, global, out string? refusal))
        {
            if (refusal is not null)
                Audit?.Write("refused", "", $"{address}, {refusal}");
            socket.Dispose();
            return;
        }

        bool handshakeHeld = true;
        bool kept = false;
        bool shook = false;
        Track(socket, true);
        SslStream? ssl = null;
        try
        {
            socket.NoDelay = true;
            // A connection that sends nothing at all is let go quickly: four idle sockets held every slot for the whole
            // handshake time. The wait is for the first bytes only, the handshake proper has its own.
            using (var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                quiet.CancelAfter(FIRST_BYTES_MS);
                try
                {
                    await socket.ReceiveAsync(Memory<byte>.Empty, SocketFlags.None, quiet.Token);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    return;
                }
            }

            ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(HANDSHAKE_MS);

            string? pin = null;
            await ssl.AuthenticateAsServerAsync(ServerOptions(seen => pin = seen), timeout.Token);
            shook = true;
            if (pin is null)
                return;

            string? line = await ReadLine(ssl, timeout.Token);
            Hello? hello = ParseHello(line, pin);
            if (hello is null)
            {
                Audit?.Write("refused", pin, $"{address}, said something that isn't Link's first line");
                return;
            }

            if (hello.Version != 1)
            {
                await Say(ssl, "NO version", timeout.Token);
                Audit?.Write("refused", pin, $"{address}, protocol version {hello.Version}");
                return;
            }

            if (hello.Mode == "invite")
            {
                kept = await HostInvite(ssl, socket, hello.Device, address, stop, timeout.Token, NegotiateBulk(hello.Bulk), () =>
                {
                    ReleaseHandshake(from, global);
                    handshakeHeld = false;
                });
                return;
            }

            if (hello.Mode == "pair")
            {
                // The person takes as long as they take, this connection stops counting against the handshakes
                ReleaseHandshake(from, global);
                handshakeHeld = false;
                kept = await HostPairing(ssl, socket, hello.Device, address, stop, NegotiateBulk(hello.Bulk));
                return;
            }

            if (hello.Mode != "link" || trust.Find(pin) is null)
            {
                await Say(ssl, "NO unknown", timeout.Token);
                Audit?.Write("refused", pin, $"{address}, unknown device \"{hello.Device.Name}\"");
                return;
            }

            kept = await ListenerSettlesKnown(ssl, socket, hello, address, timeout.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException or ObjectDisposedException or SocketException or InvalidOperationException)
        {
            // A connection closed cleanly before a single TLS byte is the Tailscale browser (HexLinkTailscale) asking whether
            // anything listens here, which isn't a refusal worth a line in the audit; a reset or a half-said handshake still is
            if (shook || e is not IOException { InnerException: null })
                Audit?.Write("refused", "", $"{address}, {Describe(e)}");
        }
        finally
        {
            if (handshakeHeld)
                ReleaseHandshake(from, global);
            Track(socket, false);
            if (!kept)
            {
                if (ssl is not null)
                    await ssl.DisposeAsync();
                else
                    socket.Dispose();
            }
        }
    }

    /// <summary>
    /// The listener's end of the last two lines: a place for the device, its own first line (or <c>NO busy</c>), then the
    /// dialler's OK, after which the link is up and handed to <see cref="Accepted"/>. Whether the connection was kept.
    /// </summary>
    private async Task<bool> ListenerSettles(SslStream ssl, Socket socket, HexLinkDevice device, string address, int port, CancellationToken cancel, string yes = "",
        HexLinkBulkSupport bulk = HexLinkBulkSupport.None)
    {
        Slot? slot = Claim(device.Id, socket, dialledByMe: false, out string refusal);
        if (slot is null)
        {
            await Say(ssl, "NO " + refusal, cancel);
            Audit?.Write("refused", device.Id, $"{address}, {refusal}");
            return false;
        }

        try
        {
            await Say(ssl, yes.Length > 0 ? yes : HelloLine("link"), cancel);
            string? answer = await ReadLine(ssl, cancel);
            if (answer != "OK" || !Raise(slot))
            {
                Release(slot);
                Audit?.Write("refused", device.Id, $"{address}, the other end said {answer ?? "nothing"}");
                return false;
            }
        }
        catch
        {
            Release(slot);
            throw;
        }

        HexLinkConnection connection = Up(slot, ssl, device, address, port, dialled: false, bulk);
        try
        {
            Accepted?.Invoke(connection);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[Hex] taking a link in failed, {e.Message}");
        }

        return true;
    }

    /// <summary>
    /// A place for a device's link, or null with the word to refuse it with. A device with a link up keeps it (busy)
    /// unless that link's socket is closed; more than <see cref="MOST_LINKS"/> are full. Two connections between the same
    /// two devices at once, one each way, keep the one dialled by the lower device id, which both sides work out alike.
    /// The listener's place is taken before it says yes and only raised once the dialler said OK; the dialler's is
    /// taken and raised at once, just before it says OK.
    /// </summary>
    private Slot? Claim(string device, Socket socket, bool dialledByMe, out string refusal)
    {
        HexLinkConnection? dead = null;
        Socket? superseded = null;
        try
        {
            lock (gate)
            {
                if (slots.TryGetValue(device, out Slot? held))
                {
                    if (held.Up && Alive(held.Socket))
                    {
                        refusal = "busy";
                        return null;
                    }

                    if (!held.Up)
                    {
                        // Waiting on its dialler's OK: a dial of ours beats it when ours is the lower id's, anything else waits its turn
                        bool oursWins = dialledByMe && string.CompareOrdinal(identity.Id, device) < 0;
                        if (!oursWins)
                        {
                            refusal = "busy";
                            return null;
                        }

                        superseded = held.Socket;
                    }
                    else
                    {
                        dead = held.Connection;
                    }

                    slots.Remove(device);
                }

                if (slots.Count >= MOST_LINKS)
                {
                    refusal = "full";
                    return null;
                }

                var slot = new Slot(socket, dialledByMe, device) { Up = dialledByMe };
                slots[device] = slot;
                refusal = "";
                return slot;
            }
        }
        finally
        {
            if (dead is not null)
            {
                HexLinkSession.MarkConnectionClosed(dead, "replaced by a newer link");
                dead.Dispose();
            }
            superseded?.Dispose();
        }
    }

    // The listener's place made a link, false when it was taken by a winning dial meanwhile
    private bool Raise(Slot slot)
    {
        lock (gate)
        {
            if (!slots.TryGetValue(slot.Device, out Slot? held) || held != slot)
                return false;
            slot.Up = true;
            return true;
        }
    }

    private void Release(Slot slot)
    {
        lock (gate)
        {
            if (slots.TryGetValue(slot.Device, out Slot? held) && held == slot)
                slots.Remove(slot.Device);
        }
    }

    // Whether a socket's other end is still there, as far as can be told without reading: readable with nothing to read is closed
    private static bool Alive(Socket socket)
    {
        try
        {
            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void Track(Socket socket, bool add)
    {
        lock (gate)
        {
            if (add)
                handshaking.Add(socket);
            else
                handshaking.Remove(socket);
        }
    }
}
