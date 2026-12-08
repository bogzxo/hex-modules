using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Hex.Core.Notebooks;

/// <summary>Which end of ZeroMQ a socket plays, the ones a Jupyter client talks to a kernel with.</summary>
internal enum ZmtpKind
{
    /// <summary>Asks and gets answers, any number in flight (the kernel's shell, control and stdin channels).</summary>
    Dealer,

    /// <summary>Takes in whatever is published that it's subscribed to (the kernel's iopub channel).</summary>
    Sub,

    /// <summary>One question then its answer (the heartbeat).</summary>
    Req
}

/// <summary>
/// One ZeroMQ socket on the client end of a TCP connection, spoken natively. ZMTP 3.0 with the NULL mechanism, which is
/// all a kernel on this machine asks for (its messages are signed with HMAC on top). A greeting each way, a READY command
/// saying what kind of socket each is, then messages of frames, each frame a flag byte (more to come, long, command) and
/// its length. No libzmq, no NetMQ, nothing to ship next to Hex.
/// <para>
/// A Dealer sends a message as it is, a Req puts an empty frame in front and takes it off the answer, a Sub sends its
/// subscriptions as messages starting with a 1, the way ZMTP 3.0 has them (libzmq 4 takes those from a 3.0 peer).
/// </para>
/// </summary>
internal sealed class ZmtpSocket : IAsyncDisposable
{
    // The flags of a frame, more of the message to come, its length in eight bytes rather than one, a command
    private const byte MORE = 0x01, LONG = 0x02, COMMAND = 0x04;

    private static readonly byte[] GREETING = MakeGreeting();

    private readonly ZmtpKind kind;
    private readonly byte[] identity;
    private readonly TcpClient client = new() { NoDelay = true };
    private NetworkStream? stream;
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly Lock sendGate = new();
    private readonly byte[] writeHead = new byte[9];
    private readonly byte[] readHead = new byte[8];
    private int activeSenders;
    private bool disposed;
    private TaskCompletionSource? sendDrained;
    private Task? disposeTask;

    /// <summary>
    /// A socket of a kind, with an identity a ROUTER at the other end knows it by. A kernel asks for input on stdin of
    /// whoever has the identity the code was sent from on shell, so the two have to have the same one. Without, the
    /// kernel gave each a made up one and input() waited for good.
    /// </summary>
    public ZmtpSocket(ZmtpKind kind, byte[]? identity = null)
    {
        this.kind = kind;
        this.identity = identity ?? [];
    }

    /// <summary>Whether it's connected and greeted, ready for messages.</summary>
    public bool Ready { get; private set; }

    /// <summary>Connects to a kernel's port and goes through the greeting, throws when nothing answers or it says no.</summary>
    public async Task ConnectAsync(string host, int port, CancellationToken cancel)
    {
        try
        {
            await client.ConnectAsync(host, port, cancel).ConfigureAwait(false);
            stream = client.GetStream();

            await stream.WriteAsync(GREETING, cancel).ConfigureAwait(false);
            byte[] theirs = new byte[64];
            await stream.ReadExactlyAsync(theirs, cancel).ConfigureAwait(false);
            if (theirs[0] != 0xFF || theirs[9] != 0x7F || theirs[10] < 3)
                throw new IOException("the kernel didn't answer as ZeroMQ 3 does");

            await WriteFrameAsync(ReadyCommand(kind, identity), COMMAND, cancel).ConfigureAwait(false);
            await stream.FlushAsync(cancel).ConfigureAwait(false);

            // Their READY (or an ERROR), what's in it doesn't matter to a client
            var (body, flags) = await ReadFrameAsync(cancel).ConfigureAwait(false);
            if ((flags & COMMAND) == 0 || !StartsWithName(body, "READY"))
                throw new IOException("the kernel didn't say it was ready: " + Encoding.ASCII.GetString(body.AsSpan(0, Math.Min(body.Length, 32))));

            Ready = true;
        }
        catch
        {
            stream?.Dispose();
            stream = null;
            client.Dispose();
            throw;
        }
    }

    /// <summary>Subscribes to everything published with a topic starting so, an empty one for all of it. Sub only.</summary>
    public Task SubscribeAsync(string topic, CancellationToken cancel)
    {
        byte[] wanted = Encoding.UTF8.GetBytes(topic);
        byte[] message = new byte[wanted.Length + 1];
        message[0] = 1;
        wanted.CopyTo(message, 1);
        return SendAsync([message], cancel, raw: true);
    }

    /// <summary>Sends a message of frames. Safe from more than one thread, one message goes whole before the next.</summary>
    public Task SendAsync(IReadOnlyList<byte[]> frames, CancellationToken cancel, bool raw = false) =>
        SendCoreAsync(async (_, token) =>
        {
            if (kind == ZmtpKind.Req && !raw)
                await WriteFrameAsync([], MORE, token).ConfigureAwait(false);
            for (int i = 0; i < frames.Count; i++)
                await WriteFrameAsync(frames[i], i < frames.Count - 1 ? MORE : (byte)0, token).ConfigureAwait(false);
        }, cancel);

    private Task SendCommandAsync(byte[] command, CancellationToken cancel) =>
        SendCoreAsync((_, token) => WriteFrameAsync(command, COMMAND, token), cancel);

    private async Task SendCoreAsync(Func<NetworkStream, CancellationToken, Task> write, CancellationToken cancel)
    {
        NetworkStream? to;
        lock (sendGate)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(ZmtpSocket));
            to = stream ?? throw new InvalidOperationException("not connected");
            activeSenders++;
        }

        bool entered = false;
        try
        {
            await sending.WaitAsync(cancel).ConfigureAwait(false);
            entered = true;
            if (disposed)
                throw new ObjectDisposedException(nameof(ZmtpSocket));

            await write(to, cancel).ConfigureAwait(false);
            await to.FlushAsync(cancel).ConfigureAwait(false);
        }
        finally
        {
            if (entered)
                sending.Release();
            TaskCompletionSource? drained = null;
            lock (sendGate)
            {
                if (--activeSenders == 0 && disposed)
                    drained = sendDrained;
            }
            drained?.TrySetResult();
        }
    }

    /// <summary>
    /// The next message, every frame of it, replying PONG to any ZMTP PING command along the way. A Req's empty frame in
    /// front is taken off. Throws once the connection's gone.
    /// </summary>
    public async Task<List<byte[]>> ReceiveAsync(CancellationToken cancel)
    {
        var frames = new List<byte[]>();
        while (true)
        {
            var (body, flags) = await ReadFrameAsync(cancel).ConfigureAwait(false);
            if ((flags & COMMAND) != 0)
            {
                if (StartsWithName(body, "PING"))
                    await SendCommandAsync(MakePong(body), cancel).ConfigureAwait(false);
                continue;
            }

            frames.Add(body);
            if ((flags & MORE) == 0)
                break;
        }

        if (kind == ZmtpKind.Req && frames.Count > 0 && frames[0].Length == 0)
            frames.RemoveAt(0);
        return frames;
    }

    internal static byte[] MakePong(byte[] pingBody)
    {
        int contextOffset = pingBody.Length >= 7 ? 7 : pingBody.Length;
        int contextLength = pingBody.Length - contextOffset;
        byte[] pong = new byte[5 + contextLength];
        pong[0] = 4;
        "PONG"u8.CopyTo(pong.AsSpan(1));
        if (contextLength > 0)
            pingBody.AsSpan(contextOffset, contextLength).CopyTo(pong.AsSpan(5));
        return pong;
    }

    // Helper method for the 64 bytes each end starts with, version 3.0, the NULL mechanism, as the client
    private static byte[] MakeGreeting()
    {
        byte[] greeting = new byte[64];
        greeting[0] = 0xFF;
        greeting[9] = 0x7F;
        greeting[10] = 3;
        greeting[11] = 0;
        "NULL"u8.CopyTo(greeting.AsSpan(12));
        return greeting;
    }

    // Helper method for the READY command, its name and the one property that matters, what kind of socket this is
    private static byte[] ReadyCommand(ZmtpKind kind, byte[] identity)
    {
        ReadOnlySpan<byte> type = kind switch { ZmtpKind.Sub => "SUB"u8, ZmtpKind.Req => "REQ"u8, _ => "DEALER"u8 };
        using var body = new MemoryStream();
        body.WriteByte(5);
        body.Write("READY"u8);
        Property(body, "Socket-Type"u8, type);
        if (kind != ZmtpKind.Sub)
            Property(body, "Identity"u8, identity);
        return body.ToArray();
    }

    private static void Property(MemoryStream into, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        into.WriteByte((byte)name.Length);
        into.Write(name);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
        into.Write(length);
        into.Write(value);
    }

    private static bool StartsWithName(byte[] command, string name) =>
        command.Length > name.Length && command[0] == name.Length && Encoding.ASCII.GetString(command, 1, name.Length) == name;

    internal static int ValidateFrameLength(ulong size)
    {
        if (size > int.MaxValue)
            throw new IOException("a frame too big to take in");
        return (int)size;
    }

    private async Task WriteFrameAsync(byte[] body, byte flags, CancellationToken cancel)
    {
        NetworkStream to = stream!;
        int headLength;
        if (body.Length > 255)
        {
            writeHead[0] = (byte)(flags | LONG);
            BinaryPrimitives.WriteUInt64BigEndian(writeHead.AsSpan(1, 8), (ulong)body.Length);
            headLength = 9;
        }
        else
        {
            writeHead[0] = flags;
            writeHead[1] = (byte)body.Length;
            headLength = 2;
        }

        await to.WriteAsync(writeHead.AsMemory(0, headLength), cancel).ConfigureAwait(false);
        if (body.Length > 0)
            await to.WriteAsync(body, cancel).ConfigureAwait(false);
    }

    private async Task<(byte[] Body, byte Flags)> ReadFrameAsync(CancellationToken cancel)
    {
        NetworkStream from = stream ?? throw new InvalidOperationException("not connected");
        await from.ReadExactlyAsync(readHead.AsMemory(0, 1), cancel).ConfigureAwait(false);
        byte flags = readHead[0];
        ulong size;
        if ((flags & LONG) != 0)
        {
            await from.ReadExactlyAsync(readHead.AsMemory(0, 8), cancel).ConfigureAwait(false);
            size = BinaryPrimitives.ReadUInt64BigEndian(readHead);
        }
        else
        {
            await from.ReadExactlyAsync(readHead.AsMemory(0, 1), cancel).ConfigureAwait(false);
            size = readHead[0];
        }

        int length = ValidateFrameLength(size);
        byte[] body = length == 0 ? [] : new byte[length];
        if (length > 0)
            await from.ReadExactlyAsync(body, cancel).ConfigureAwait(false);
        return (body, flags);
    }

    public ValueTask DisposeAsync()
    {
        Task task;
        lock (sendGate)
        {
            disposed = true;
            disposeTask ??= DisposeCoreAsync();
            task = disposeTask;
        }
        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync()
    {
        Ready = false;
        Task? waitDrain = null;
        lock (sendGate)
        {
            if (activeSenders > 0)
            {
                sendDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitDrain = sendDrained.Task;
            }
        }

        try
        {
            if (stream is { } toClose)
            {
                stream = null;
                await toClose.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            client.Dispose();
            if (waitDrain is not null)
                await waitDrain.ConfigureAwait(false);
            sending.Dispose();
        }
    }
}
