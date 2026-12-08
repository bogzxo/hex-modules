using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Hex.Core;

/// <summary>
/// JSON-RPC 2.0 over one link's stream, a message a line of UTF-8 JSON, in both directions at once: either end asks
/// (<see cref="Ask"/>), tells (<see cref="Tell"/>) and answers. Built the way <see cref="McpSession"/> is, with what a
/// connection to another machine needs on top of what a pipe to this one does: the other end is somebody else's, so a
/// line it sends is read with a limit (one past <see cref="MOST_LINE"/> cuts the link), requests come at most
/// <see cref="MOST_REQUESTS"/> a second (the rest are told busy), and a link that goes quiet is noticed by pinging it.
/// <para>
/// Each request is answered on a task of its own, so a slow one (a file read, a tool that waits) never holds up a ping.
/// Notifications are dispatched in arrival order by a separate task. One writer prioritizes control between messages.
/// </para>
/// </summary>
internal sealed partial class HexLinkSession : IDisposable
{
    /// <summary>
    /// The longest line either end may send, in bytes. A file read is up to 8 MB (HexLinkFiles.MOST_READ), which as
    /// base64 is nearly 11, so the line is a little more than that; anything longer is somebody trying it on.
    /// </summary>
    public const int MOST_LINE = 16 * 1024 * 1024;

    /// <summary>How many requests a second the other end may make, past that they're answered busy.</summary>
    public const int MOST_REQUESTS = 60;

    /// <summary>How many pings may go unanswered before the link is taken as dead.</summary>
    public const int PINGS_MISSED = 3;

    // How long an ask waits for its answer unless the asker says otherwise, long enough for a tool that waits
    private static readonly TimeSpan PATIENCE = TimeSpan.FromMinutes(2);

    private static readonly ConditionalWeakTable<HexLinkConnection, HexLinkSession> sessions = new();
    private static readonly ConditionalWeakTable<HexLinkConnection, object?> closedConnections = new();
    private static readonly object closedMarker = new();

    private readonly Stream stream;
    private readonly Channel<Notice> notices = Bounded<Notice>(32);
    private readonly SemaphoreSlim noticeSpace = new(0, 1);
    private readonly SemaphoreSlim handlers = new(MOST_REQUESTS);
    private int requestBytes;
    private int noticeBytes;
    private int started;
    private int receivingBackpressure;
    private int pinging;

    private readonly record struct Notice(string? Method, JsonObject Message, int Bytes, TaskCompletionSource<JsonNode?>? Answer = null);
    private readonly record struct PendingAsk(TaskCompletionSource<JsonNode?> Answer, bool Priority);

    private static Channel<T> Bounded<T>(int capacity) => Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
    {
        SingleReader = true
    });
    private readonly ConcurrentDictionary<long, PendingAsk> asked = new();
    private readonly CancellationTokenSource closing = new();
    private long lastId;
    private int ended;

    // The requests counted in the second going on, for the rate limit, and when it started
    private long rateSecond;
    private int rateCount;
    private int legacyNoticeCount;
    private int noticeCount;
    private int controlCount;

    // When anything was last heard from the other end, Environment.TickCount64 (initialized in Start)
    private long heard;
    private Timer? pinger;

    public HexLinkSession(HexLinkConnection connection)
    {
        Connection = connection;
        stream = connection.Stream;
        sessions.AddOrUpdate(connection, this);
    }

    internal static void MarkConnectionClosed(HexLinkConnection connection, string why)
    {
        closedConnections.AddOrUpdate(connection, closedMarker);
        if (sessions.TryGetValue(connection, out HexLinkSession? session))
            session.Close(why);
    }

    internal static bool IsConnectionClosed(HexLinkConnection connection) =>
        closedConnections.TryGetValue(connection, out _);

    /// <summary>The connection it talks over, who's at the other end and what they may do here.</summary>
    public HexLinkConnection Connection { get; }

    /// <summary>
    /// What answers a request from the other end, by its method, its params (an empty object when it sent none) and a
    /// token cancelled when the link goes. Its result is the answer; a <see cref="HexLinkException"/> it throws is the
    /// error. Called on a task of its own. Null answers every request with method not found.
    /// </summary>
    public Func<string, JsonObject, CancellationToken, Task<JsonNode?>>? Requested { get; set; }

    /// <summary>What takes a notification from the other end, on a dispatch task, in the order they came.</summary>
    public Action<string, JsonObject>? Told { get; set; }

    /// <summary>A dispatch handler that can propagate its own consumer's backpressure through the session.</summary>
    internal Func<string, JsonObject, ValueTask>? ToldAsync { get; set; }

    /// <summary>Called once when the link goes, for whatever reason, with the reason.</summary>
    public event Action<HexLinkSession, string>? Closed;

    /// <summary>How often the other end is pinged, 20 seconds unless a test wants it sooner.</summary>
    public TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Whether it's gone.</summary>
    public bool IsClosed => Volatile.Read(ref ended) != 0;

    /// <summary>Why it went, null while it's up. Set before <see cref="IsClosed"/> is, so whoever sees it closed can say why.</summary>
    public string? Why => Volatile.Read(ref closedWhy);

    private string? closedWhy;

    /// <summary>The token cancelled as it goes, for what runs as long as the link does.</summary>
    public CancellationToken Closing => closing.Token;

    internal bool ReceivingBackpressure => Volatile.Read(ref receivingBackpressure) != 0;

    /// <summary>Starts reading and pinging, once the handlers are set.</summary>
    public HexLinkSession Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0 || IsClosed)
            return this;

        Volatile.Write(ref heard, Environment.TickCount64);
        pinger = new Timer(_ => Ping(), null, PingEvery, PingEvery);
        if (IsClosed)
            pinger.Dispose();
        _ = Task.Run(Write);
        _ = Task.Run(Dispatch);
        _ = Task.Run(Read);
        return this;
    }

    /// <summary>
    /// Asks the other end something and waits for its answer, the result as it was sent. An error it answered with is
    /// thrown as a <see cref="HexLinkException"/> with its code and data, as is the link going before the answer came
    /// (<see cref="HexLinkErrors.CLOSED"/>) or no answer in time (<see cref="HexLinkErrors.TIMED_OUT"/>).
    /// </summary>
    public async Task<JsonNode?> Ask(string method, JsonObject? parameters = null, CancellationToken cancel = default, TimeSpan? timeout = null)
    {
        if (IsClosed)
            throw new HexLinkException(HexLinkErrors.CLOSED, $"The link is closed, {Why}");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel, closing.Token);
        limit.CancelAfter(timeout ?? PATIENCE);
        long id = Interlocked.Increment(ref lastId);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool priority = IsControl(method);
        asked[id] = new PendingAsk(answer, priority);
        try
        {
            JsonObject message = Message(method, parameters);
            message["id"] = id;
            if (!await SendAsync(message, priority, limit.Token))
                throw new HexLinkException(HexLinkErrors.TOO_BIG, $"{method} is too much to send over a link.");
            return await answer.Task.WaitAsync(limit.Token);
        }
        catch (Exception e) when (IsClosed && !cancel.IsCancellationRequested && e is OperationCanceledException or ChannelClosedException)
        {
            throw new HexLinkException(HexLinkErrors.CLOSED, $"The link closed, {Why}");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new HexLinkException(HexLinkErrors.TIMED_OUT, $"{method} had no answer in {(timeout ?? PATIENCE).TotalSeconds:0} seconds.");
        }
        finally
        {
            asked.TryRemove(id, out _);
        }
    }

    /// <summary>Waits for notification delivery. Use on a synchronous producer that owns the ordering of its stream.</summary>
    public bool Tell(string method, JsonObject? parameters = null)
    {
        if (SynchronizationContext.Current is not null)
            return Task.Run(() => TellAsync(method, parameters).AsTask()).GetAwaiter().GetResult();
        return TellAsync(method, parameters).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Waits for send capacity and writes a notification without losing it when the writer is busy.</summary>
    public async ValueTask<bool> TellAsync(string method, JsonObject? parameters = null, CancellationToken cancel = default)
    {
        if (IsClosed)
            return false;

        using CancellationTokenSource? limit = cancel.CanBeCanceled && cancel != closing.Token
            ? CancellationTokenSource.CreateLinkedTokenSource(cancel, closing.Token)
            : null;
        CancellationToken stop = limit?.Token ?? closing.Token;
        try
        {
            return await SendAsync(Message(method, parameters), IsControl(method), stop).ConfigureAwait(false);
        }
        catch (Exception) when (IsClosed && !cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    private static JsonObject Message(string method, JsonObject? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
            message["params"] = parameters;
        return message;
    }

    private static bool IsLegacyStreamNotice(string method) =>
        method is "git/chunk" or "git/done" or "predict/chunk" or "predict/done" or "ai/chunk" or "ai/done";

    /// <summary>The notice a device sends when its person cut the link by hand: the other end doesn't dial it again until it connects.</summary>
    public const string BYE = "link/bye";

    private int byeHeard;

    /// <summary>Whether the other end said, before it closed, that its person cut this link and it is not to be dialled again.</summary>
    public bool PeerSaidBye => Volatile.Read(ref byeHeard) != 0;

    private static bool IsControl(string method) =>
        method is "link/ping" or BYE or "link/rights" or "predict/cancel" or "ai/cancel" or "git/cancel" or "link/bulk/open" or "link/bulk/complete";

    /// <summary>Closes the link, saying why. The asks still waiting fail, <see cref="Closed"/> is called once.</summary>
    public void Close(string why)
    {
        // The first to close says why, and the reason is there before anybody can see the link closed
        if (Interlocked.CompareExchange(ref closedWhy, why, null) is not null)
            return;
        Volatile.Write(ref ended, 1);
        try { pinger?.Dispose(); } catch (Exception) { }
        try { closing.Cancel(); } catch (Exception) { }
        control.Writer.TryComplete();
        replies.Writer.TryComplete();
        outgoing.Writer.TryComplete();
        bulkControl.Writer.TryComplete();
        bulkOutgoing.Writer.TryComplete();
        notices.Writer.TryComplete();
        Connection.Dispose();
        Closed?.Invoke(this, why);
    }

    public void Dispose() => Close("it was closed here");

    // Every while, a ping, and the link closed when nothing at all has been heard for the pings it may miss
    private void Ping()
    {
        if (IsClosed)
            return;

        long quiet = Environment.TickCount64 - Volatile.Read(ref heard);
        if (!ReceivingBackpressure && quiet > PingEvery.TotalMilliseconds * PINGS_MISSED)
        {
            Close("the other end stopped answering");
            return;
        }

        if (ReceivingBackpressure || Interlocked.CompareExchange(ref pinging, 1, 0) != 0)
            return;

        _ = SendPingAsync();
    }

    private async Task SendPingAsync()
    {
        try
        {
            await Ask("link/ping", null, CancellationToken.None, PingEvery * PINGS_MISSED);
        }
        catch (Exception)
        {
        }
        finally
        {
            Volatile.Write(ref pinging, 0);
        }
    }
}
