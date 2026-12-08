using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Hex.Core.Notebooks;

/// <summary>Where a kernel is, starting, waiting for work, busy with it, or gone (it ended, or never started).</summary>
internal enum KernelState
{
    Starting,
    Idle,
    Busy,
    Dead
}

/// <summary>What a kernel said, on which of its channels, for whoever's drawing it to take in on its own thread.</summary>
internal sealed record KernelEvent(string Channel, JupyterMessage Message);

/// <summary>
/// A Jupyter kernel started from its spec and talked to natively. Its ports picked and written to a connection file with
/// a fresh key, the kernel started with that file, then a socket on each of its channels (shell and control for asking,
/// iopub for everything it says as it works, stdin for when the code asks for input). What comes back is queued
/// (<see cref="Events"/>) for the editor's thread to take in a tick at a time, nothing is called back from the sockets'
/// threads. The kernel goes with Hex however Hex goes, see ChildProcesses.
/// </summary>
internal sealed partial class Kernel : IAsyncDisposable
{
    public const string SHELL = "shell", IOPUB = "iopub", CONTROL = "control", STDIN = "stdin";

    private readonly KernelSpec spec;
    private readonly string folder;
    private readonly string session = Guid.NewGuid().ToString("N");
    private readonly byte[] key = Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationToken stopToken;
    private readonly Lock socketLock = new();
    private readonly List<Task> listenTasks = [];

    private Process? process;
    private string? connectionFile;
    private ZmtpSocket? shell, iopub, control, stdin;
    private bool disposed;
    private Task? disposeTask;
    private int state = (int)KernelState.Starting;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JupyterMessage>> waiting = new();

    /// <summary>Everything the kernel said, oldest first, for the editor's thread to take a tick at a time.</summary>
    public ConcurrentQueue<KernelEvent> Events { get; } = new();

    /// <summary>Where it is, as its last status said.</summary>
    public KernelState State => (KernelState)Volatile.Read(ref state);

    /// <summary>What it's called, and its language.</summary>
    public KernelSpec Spec => spec;

    /// <summary>What it said about itself once it was up (its language_info), empty until then.</summary>
    public JsonObject Info { get; private set; } = [];

    private readonly StringBuilder log = new();
    private readonly Lock logLock = new();

    /// <summary>What the kernel wrote to its own output as it started and since, for when it never comes up.</summary>
    public string Log
    {
        get
        {
            lock (logLock)
                return log.ToString();
        }
    }

    public Kernel(KernelSpec spec, string folder)
    {
        this.spec = spec;
        this.folder = folder;
        stopToken = stop.Token;
    }

    /// <summary>
    /// Starts it and waits until it answers, up to so long (a first start of a Python can take a while). Throws with what
    /// it wrote when it never does.
    /// </summary>
    public async Task StartAsync(TimeSpan patience)
    {
        lock (socketLock)
        {
            if (disposed || stopToken.IsCancellationRequested)
                throw new OperationCanceledException(stopToken);
        }

        int[] ports = FreePorts(5);
        connectionFile = Path.Combine(Path.GetTempPath(), $"hex-kernel-{session}.json");
        var connection = new JsonObject
        {
            ["shell_port"] = ports[0],
            ["iopub_port"] = ports[1],
            ["stdin_port"] = ports[2],
            ["control_port"] = ports[3],
            ["hb_port"] = ports[4],
            ["ip"] = "127.0.0.1",
            ["key"] = Encoding.ASCII.GetString(key),
            ["transport"] = "tcp",
            ["signature_scheme"] = "hmac-sha256",
            ["kernel_name"] = spec.Name
        };
        await File.WriteAllTextAsync(connectionFile, connection.ToJsonString(), stopToken).ConfigureAwait(false);

        var start = new ProcessStartInfo(spec.Argv[0])
        {
            WorkingDirectory = Directory.Exists(folder) ? folder : Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        foreach (string part in spec.Argv.Skip(1))
            start.ArgumentList.Add(part.Replace("{connection_file}", connectionFile, StringComparison.Ordinal).Replace("{resource_dir}", spec.Folder, StringComparison.Ordinal));
        foreach (var (name, value) in spec.Env)
            start.Environment[name] = value;
        start.Environment["PYTHONUNBUFFERED"] = "1";
        ApplyDefaultEnvironment(start.Environment);
        PrepareInterrupt(start);

        stopToken.ThrowIfCancellationRequested();
        process = Process.Start(start) ?? throw new IOException($"{spec.Argv[0]} didn't start");
        ChildProcesses.Adopt(process);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => Died();
        process.OutputDataReceived += (_, said) => Note(said.Data);
        process.ErrorDataReceived += (_, said) => Note(said.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        timeout.CancelAfter(patience);
        try
        {
            ZmtpSocket shellSocket = await Connect(ZmtpKind.Dealer, ports[0], timeout.Token).ConfigureAwait(false);
            if (!TrySetSocket(ref shell, shellSocket))
            {
                await shellSocket.DisposeAsync().ConfigureAwait(false);
                throw new OperationCanceledException(stopToken);
            }

            ZmtpSocket iopubSocket = await Connect(ZmtpKind.Sub, ports[1], timeout.Token).ConfigureAwait(false);
            if (!TrySetSocket(ref iopub, iopubSocket))
            {
                await iopubSocket.DisposeAsync().ConfigureAwait(false);
                throw new OperationCanceledException(stopToken);
            }
            await iopubSocket.SubscribeAsync(string.Empty, timeout.Token).ConfigureAwait(false);

            ZmtpSocket stdinSocket = await Connect(ZmtpKind.Dealer, ports[2], timeout.Token).ConfigureAwait(false);
            if (!TrySetSocket(ref stdin, stdinSocket))
            {
                await stdinSocket.DisposeAsync().ConfigureAwait(false);
                throw new OperationCanceledException(stopToken);
            }

            ZmtpSocket controlSocket = await Connect(ZmtpKind.Dealer, ports[3], timeout.Token).ConfigureAwait(false);
            if (!TrySetSocket(ref control, controlSocket))
            {
                await controlSocket.DisposeAsync().ConfigureAwait(false);
                throw new OperationCanceledException(stopToken);
            }

            Listen(shellSocket, SHELL);
            Listen(iopubSocket, IOPUB);
            Listen(stdinSocket, STDIN);
            Listen(controlSocket, CONTROL);

            // Asked until it answers, cancelling each timed-out probe so waiting entries do not accumulate.
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                Task<JupyterMessage> asked = RequestAsync(SHELL, "kernel_info_request", [], attempt.Token);
                if (await Task.WhenAny(asked, Task.Delay(1000, timeout.Token)).ConfigureAwait(false) == asked)
                {
                    JupyterMessage reply = await asked.ConfigureAwait(false);
                    Info = reply.Content["language_info"] as JsonObject ?? [];
                    break;
                }

                attempt.Cancel();
                try
                {
                    JupyterMessage late = await asked.ConfigureAwait(false);
                    Info = late.Content["language_info"] as JsonObject ?? [];
                    break;
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                }
            }

            Interlocked.CompareExchange(ref state, (int)KernelState.Idle, (int)KernelState.Starting);
        }
        catch (OperationCanceledException) when (!stopToken.IsCancellationRequested)
        {
            if (!timeout.IsCancellationRequested && (process is { HasExited: true } || State == KernelState.Dead))
            {
                Died();
                throw new IOException($"{spec.DisplayName} ended as it started. {Log}".Trim());
            }
            Died();
            throw new TimeoutException($"{spec.DisplayName} didn't answer in {patience.TotalSeconds:0} seconds. {Log}".Trim());
        }
    }

    private bool TrySetSocket(ref ZmtpSocket? field, ZmtpSocket socket)
    {
        lock (socketLock)
        {
            if (disposed)
                return false;
            field = socket;
            return true;
        }
    }

    // Helper method for a socket on one of the kernel's ports, tried again until the kernel's listening on it
    private async Task<ZmtpSocket> Connect(ZmtpKind kind, int port, CancellationToken cancel)
    {
        while (true)
        {
            if (process is { HasExited: true })
                throw new IOException($"{spec.DisplayName} ended as it started. {Log}".Trim());

            var socket = new ZmtpSocket(kind, kind == ZmtpKind.Dealer ? System.Text.Encoding.ASCII.GetBytes(session) : null);
            try
            {
                await socket.ConnectAsync("127.0.0.1", port, cancel).ConfigureAwait(false);
                return socket;
            }
            catch (Exception e) when (e is SocketException or IOException)
            {
                await socket.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(100, cancel).ConfigureAwait(false);
            }
            catch
            {
                await socket.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    // Helper method for ports nobody's listening on, asked of the system one at a time and let go of again
    private static int[] FreePorts(int count)
    {
        var listeners = new List<TcpListener>();
        try
        {
            for (int i = 0; i < count; i++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                listeners.Add(listener);
            }

            return [.. listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port)];
        }
        finally
        {
            foreach (TcpListener listener in listeners)
                listener.Stop();
        }
    }

    internal static void ApplyDefaultEnvironment(IDictionary<string, string?> environment)
    {
        if (!environment.TryGetValue("PYDEVD_DISABLE_FILE_VALIDATION", out string? existing) || existing is null)
            environment["PYDEVD_DISABLE_FILE_VALIDATION"] = "1";
    }

    internal void Note(string? line)
    {
        if (line is null)
            return;
        const int cap = 64 * 1024;
        lock (logLock)
        {
            if (line.Length >= cap)
            {
                log.Clear();
                log.Append(line.AsSpan(line.Length - (cap / 2))).AppendLine();
                return;
            }
            log.AppendLine(line);
            if (log.Length > cap)
                log.Remove(0, log.Length - (cap / 2));
        }
    }

    private void SetLiveState(KernelState next)
    {
        while (true)
        {
            int current = Volatile.Read(ref state);
            if (current == (int)KernelState.Dead)
                return;
            if (Interlocked.CompareExchange(ref state, (int)next, current) == current)
                return;
        }
    }

    private void Died()
    {
        if (Interlocked.Exchange(ref state, (int)KernelState.Dead) == (int)KernelState.Dead)
            return;
        Events.Enqueue(new KernelEvent(IOPUB, JupyterMessage.Make(session, "status", new JsonObject { ["execution_state"] = "dead" })));
        foreach (var asked in waiting.Values)
            asked.TrySetCanceled();
        waiting.Clear();
    }

    /// <summary>Asks it to stop, waits a moment for it to, then ends it whatever it said.</summary>
    public async Task ShutdownAsync()
    {
        ZmtpSocket? ctrl;
        lock (socketLock)
            ctrl = disposed ? null : control;
        if (process is { HasExited: false } && ctrl is { Ready: true })
        {
            try
            {
                using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await RequestAsync(CONTROL, "shutdown_request", new JsonObject { ["restart"] = false }, patience.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(patience.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // It didn't, it's ended below
            }
        }

        await DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        Task task;
        lock (socketLock)
        {
            disposed = true;
            disposeTask ??= DisposeCoreAsync();
            task = disposeTask;
        }
        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync()
    {
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
        try
        {
            if (process is { HasExited: false })
                process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone already
        }

        Died();
        ZmtpSocket?[] sockets;
        Task[] listeners;
        lock (socketLock)
        {
            sockets = [shell, iopub, control, stdin];
            shell = iopub = control = stdin = null;
            listeners = [.. listenTasks];
            listenTasks.Clear();
        }
        foreach (ZmtpSocket? socket in sockets)
        {
            if (socket is not null)
                await socket.DisposeAsync().ConfigureAwait(false);
        }

        if (listeners.Length > 0)
        {
            try { await Task.WhenAll(listeners).ConfigureAwait(false); }
            catch (Exception) { }
        }

        ReleaseInterrupt();
        try
        {
            if (connectionFile is not null)
                File.Delete(connectionFile);
        }
        catch (IOException)
        {
        }
        process?.Dispose();
        stop.Dispose();
    }
}
