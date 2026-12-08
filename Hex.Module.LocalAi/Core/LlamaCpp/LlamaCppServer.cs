using System.Diagnostics;

namespace Hex.Core;

/// <summary>The JSON llama.cpp's code writes by itself, made ahead of time (Hex is published trimmed and native).</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class LlamaCppJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>One model of a router's /v1/models: its id, its state (loaded, unloaded, loading) and the file name its args load.</summary>
internal sealed record LlamaCppRouterModel(string Id, string State, string? File);

/// <summary>How fast a model answered: its prompt read and its answer written, in tokens a second, and what it wrote.</summary>
internal sealed record LlamaCppSpeed(double PromptPerSecond, double AnswerPerSecond, int Tokens, string Text);

/// <summary>
/// The llama-server Hex starts and stops: started with the settings' arguments (never through a shell), its output kept
/// (the last few hundred lines), ready once /health says ok, which takes as long as loading the model does. One already
/// answering on the port with the same model is used as it is and left running when Hex is done; one Hex started ends
/// with Hex, on Windows in a job that the system ends with Hex however Hex ends, elsewhere as Hex exits. Its state is
/// read from any thread; <see cref="Changed"/> is raised on the thread that changed it.
/// </summary>
internal sealed partial class LlamaCppServer : IDisposable
{
    private const int MOST_LOG = 400, MOST_LINE = 400;

    private readonly Lock gate = new();
    private readonly List<string> log = [];
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly EventHandler onProcessExit;
    private readonly SemaphoreSlim launching = new(1, 1);
    private Process? process;
    private HexAgentJob? job;
    private CancellationTokenSource? starting;
    private Task<bool>? activeStart;
    private LlamaCppServerConfig? activeStartConfig;
    private int tries;
    private int logVersion;

    public LlamaCppServer(HttpClient? http = null)
    {
        ownsHttp = http is null;
        this.http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        onProcessExit = (_, _) => Kill();
        AppDomain.CurrentDomain.ProcessExit += onProcessExit;
    }

    /// <summary>Where the router's preset is written, null for the file in Hex's data folder.</summary>
    internal string? PresetPath { get; init; }

    /// <summary>How it stands.</summary>
    public LlamaCppServerState State { get; private set; }

    /// <summary>What went wrong the last time it failed, in a sentence, null otherwise.</summary>
    public string? Problem { get; private set; }

    /// <summary>What it was started with, or found running with; null while it's stopped.</summary>
    public LlamaCppServerConfig? Config { get; private set; }

    /// <summary>Whether it was running before Hex asked for it, so Hex leaves it running.</summary>
    public bool Adopted { get; private set; }

    /// <summary>Raised whenever the state, the problem or the log changed.</summary>
    public event Action? Changed;

    /// <summary>The last lines it printed, oldest first.</summary>
    public string[] Log
    {
        get { lock (gate) return [.. log]; }
    }

    /// <summary>Counts every line written, so a reader of the log can tell nothing new came without copying it.</summary>
    public int LogVersion => Volatile.Read(ref logVersion);

    /// <summary>The last <paramref name="count"/> lines that aren't blank, each cut to <paramref name="width"/> characters (with "…"), oldest first. No copy of the whole ring.</summary>
    public string[] LogTail(int count, int width)
    {
        lock (gate)
        {
            var tail = new List<string>(count);
            for (int i = log.Count - 1; i >= 0 && tail.Count < count; i--)
            {
                string line = log[i];
                if (!string.IsNullOrWhiteSpace(line))
                    tail.Add(line.Length > width ? line[..width] + "…" : line);
            }
            tail.Reverse();
            return [.. tail];
        }
    }

    /// <summary>
    /// Starts it, or carries on with the one going when it's the same. A server already answering on the port with the
    /// model's name is used as it is; anything else there is a problem. Ready once /health says so, failed when the
    /// program ends first or doesn't answer within <paramref name="loading"/>.
    /// </summary>
    public Task<bool> Start(LlamaCppServerConfig config, TimeSpan? loading = null, CancellationToken cancel = default)
    {
        int mine;
        Task<bool> join;
        lock (gate)
        {
            if (Config == config && State == LlamaCppServerState.Ready)
                return Task.FromResult(true);
            if (activeStart is { } running && (State == LlamaCppServerState.Starting && Config == config || activeStartConfig == config))
            {
                join = running;
            }
            else
            {
                mine = ++tries;
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                activeStart = tcs.Task;
                activeStartConfig = config;
                _ = RunStartAsync(config, loading, cancel, mine, tcs);
                return tcs.Task;
            }
        }
        return cancel.CanBeCanceled ? WaitForStartAsync(join, cancel) : join;
    }

    private async Task RunStartAsync(LlamaCppServerConfig config, TimeSpan? loading, CancellationToken cancel, int mine, TaskCompletionSource<bool> tcs)
    {
        bool result = false;
        try
        {
            result = await StartNew(config, loading, cancel, mine).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(activeStart, tcs.Task))
                {
                    activeStart = null;
                    activeStartConfig = null;
                }
            }
            tcs.TrySetResult(result);
        }
    }

    private static async Task<bool> WaitForStartAsync(Task<bool> join, CancellationToken cancel)
    {
        try
        {
            return await join.WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> StartNew(LlamaCppServerConfig config, TimeSpan? loading, CancellationToken cancel, int mine)
    {
        // One start at a time up to its process being held: two at once would each start one, and the first be lost
        try
        {
            await launching.WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        Process started;
        CancellationTokenSource waiting;
        string root = LlamaCppServerArgs.Root(config.Port);
        try
        {
            if (Superseded(mine))
                return false;
            if (await Launch(config, root, mine, cancel).ConfigureAwait(false) is not { } launched)
            {
                lock (gate)
                    return mine == tries && State == LlamaCppServerState.Ready
                        && Config is { } active && (active == config || (Adopted && active with { Alias = config.Alias } == config));
            }
            (started, waiting) = launched;
        }
        finally
        {
            launching.Release();
        }

        // Ready when /health says ok; it says 503 while the model loads
        var until = Stopwatch.StartNew();
        TimeSpan most = loading ?? TimeSpan.FromMinutes(10);
        try
        {
            while (until.Elapsed < most)
            {
                if (started.HasExited)
                {
                    Ended(started);
                    return false;
                }
                if (await Healthy(root, waiting.Token).ConfigureAwait(false)
                    && (!config.Routed || await LoadsCodeModel(root, config.Alias, until, most, waiting.Token).ConfigureAwait(false)))
                {
                    lock (gate)
                    {
                        if (process != started)
                            return false;
                        State = LlamaCppServerState.Ready;
                    }
                    Write($"Ready at {root}, loaded in {until.Elapsed.TotalSeconds:0.0} s.");
                    return true;
                }
                await Task.Delay(500, waiting.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Abandon(started);
            return false;
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(starting, waiting))
                    starting = null;
            }
            waiting.Dispose();
        }

        if (Abandon(started))
            Set(LlamaCppServerState.Failed, $"llama-server didn't answer within {most.TotalMinutes:0} minutes. Its log says why.", null);
        return false;
    }

    // Whether a later start came along: it's the one that counts
    private bool Superseded(int mine)
    {
        lock (gate)
            return mine != tries;
    }

    // Ends a process a start began: through Stop while it's still the one held, else by itself, never touching a later one's
    private bool Abandon(Process started)
    {
        bool held;
        lock (gate)
            held = process == started;
        if (held)
        {
            StopHeld();
            return true;
        }
        try
        {
            if (!started.HasExited)
                started.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException) { }
        started.Dispose();
        return false;
    }

    // Stops what ran, then adopts one already answering or starts the program and holds it; null when nothing was started
    private async Task<(Process, CancellationTokenSource)?> Launch(LlamaCppServerConfig config, string root, int mine, CancellationToken cancel)
    {
        StopHeld();

        if (await Answers(root, cancel).ConfigureAwait(false) is { } running)
        {
            if (running.Contains(config.Alias))
            {
                Set(LlamaCppServerState.Ready, null, config, adopted: true);
                WriteOnce($"Using the llama-server already running at {root} ({config.Alias}).");
                return null;
            }
            // A router that calls the same model file by another name is used under its name
            if (running.Count > 0 && await AliasOfFile(root, config.Model, cancel).ConfigureAwait(false) is { } theirs)
            {
                Set(LlamaCppServerState.Ready, null, config with { Alias = theirs }, adopted: true);
                WriteOnce($"Using the llama-server already running at {root}, which serves {Path.GetFileName(config.Model)} as {theirs}.");
                return null;
            }
            Set(LlamaCppServerState.Failed, running.Count == 0
                ? $"Something is answering on port {config.Port} but it lists no models. Stop it, or pick another port."
                : $"A llama-server on port {config.Port} serves other models ({string.Join(", ", running)}). Stop it, or pick another port.", null);
            return null;
        }

        if (!File.Exists(config.Server))
        {
            Set(LlamaCppServerState.Failed, $"llama-server isn't at {config.Server}. Run Set Up llama.cpp again.", null);
            return null;
        }
        if (!File.Exists(config.Model))
        {
            Set(LlamaCppServerState.Failed, $"The model isn't at {config.Model}. Run Set Up llama.cpp again, or pick the file.", null);
            return null;
        }
        string? preset = null;
        if (config.Routed)
        {
            if (config.Router && !File.Exists(config.EditModel))
            {
                Set(LlamaCppServerState.Failed, $"The edit model isn't at {config.EditModel}. Pick its file again, or leave it empty.", null);
                return null;
            }
            try
            {
                preset = PresetPath ?? Path.Combine(HexData.Root, "llama.cpp", "hex-models.ini");
                Directory.CreateDirectory(Path.GetDirectoryName(preset)!);
                File.WriteAllText(preset, LlamaCppServerArgs.Preset(config));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Set(LlamaCppServerState.Failed, $"The models preset couldn't be written: {e.Message}", null);
                return null;
            }
        }
        List<string> args = LlamaCppServerArgs.Build(config, preset);
        var info = new ProcessStartInfo(config.Server)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(config.Server)!,
        };
        foreach (string arg in args)
            info.ArgumentList.Add(arg);
        // A CUDA build is quicker for it, and it costs nothing elsewhere
        info.Environment["GGML_CUDA_GRAPH_OPT"] = "1";

        if (Superseded(mine))
            return null;
        Set(LlamaCppServerState.Starting, null, config);
        Write("> " + LlamaCppServerArgs.Show(config.Server, args));
        Process started;
        try
        {
            started = Process.Start(info) ?? throw new InvalidOperationException("the system didn't start it");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Set(LlamaCppServerState.Failed, $"llama-server couldn't be started: {e.Message}", null);
            return null;
        }

        var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Process? before = null;
        HexAgentJob? beforeJob = null;
        bool stopped;
        lock (gate)
        {
            // Stopped while it was starting: it never runs
            stopped = mine != tries;
            if (!stopped)
            {
                before = process;
                beforeJob = job;
                process = started;
                job = HexAgentJob.Hold(started);
                starting = waiting;
            }
        }
        if (stopped)
        {
            try { started.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            started.Dispose();
            waiting.Dispose();
            bool idle;
            lock (gate)
                idle = process is null && State == LlamaCppServerState.Starting;
            if (idle)
                Set(LlamaCppServerState.Stopped, null, null);
            return null;
        }
        // Never two: one still held (it shouldn't be, Stop ran) goes now
        if (before is not null)
        {
            beforeJob?.Dispose();
            try { if (!before.HasExited) before.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            before.Dispose();
        }
        started.OutputDataReceived += (_, said) => Write(said.Data);
        started.ErrorDataReceived += (_, said) => Write(said.Data);
        started.EnableRaisingEvents = true;
        started.Exited += (_, _) => Ended(started);
        started.BeginOutputReadLine();
        started.BeginErrorReadLine();
        return (started, waiting);
    }

    /// <summary>Stops the one Hex started (one it found running is left to whoever started it). Nothing when it's stopped.</summary>
    public void Stop()
    {
        // A start still waiting its turn, or between starting the program and holding it, is no longer wanted
        lock (gate)
        {
            tries++;
            activeStartConfig = null;
        }
        StopHeld();
    }

    // Stops what's held without ending the starts that are queued (Launch and Abandon use it on their own)
    private void StopHeld()
    {
        lock (gate)
        {
            starting?.Cancel();
            starting = null;
        }
        Kill();
        Set(LlamaCppServerState.Stopped, null, null);
    }

    // Ends the process Hex started, and everything in its job
    private void Kill()
    {
        Process? going;
        HexAgentJob? held;
        lock (gate)
        {
            going = process;
            held = job;
            process = null;
            job = null;
        }
        held?.Dispose();
        try
        {
            if (going is { HasExited: false })
                going.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        going?.Dispose();
    }

    // It ended by itself: a failure, with the last thing it said as the reason
    private void Ended(Process ended)
    {
        lock (gate)
        {
            if (process != ended)
                return;
            process = null;
            job?.Dispose();
            job = null;
        }
        string last = Log.LastOrDefault(line => line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("failed", StringComparison.OrdinalIgnoreCase))
            ?? Log.LastOrDefault() ?? string.Empty;
        int code = 0;
        try { code = ended.ExitCode; } catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { }
        ended.Dispose();
        Set(LlamaCppServerState.Failed, $"llama-server ended (code {code}). {last}".Trim(), null);
    }

    private void Set(LlamaCppServerState state, string? problem, LlamaCppServerConfig? config, bool adopted = false)
    {
        lock (gate)
        {
            State = state;
            Problem = problem;
            Config = state == LlamaCppServerState.Failed ? Config : config;
            Adopted = adopted;
        }
        if (problem is not null)
            Write(problem);
        else
            Changed?.Invoke();
    }

    // A line that isn't said again when the log has it already (adopting the same server twice)
    private void WriteOnce(string line)
    {
        bool same;
        lock (gate)
            same = log.Contains(line);
        if (same)
            Changed?.Invoke();
        else
            Write(line);
    }

    private void Write(string? line)
    {
        if (line is null)
            return;
        lock (gate)
        {
            // A line is kept to what a screen can show: llama-server's progress lines can run to kilobytes, times four hundred
            log.Add(line.Length > MOST_LINE ? line[..MOST_LINE] : line);
            logVersion++;
            if (log.Count > MOST_LOG)
                log.RemoveRange(0, log.Count - MOST_LOG);
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
        if (!Adopted)
            Stop();
        if (ownsHttp)
            http.Dispose();
    }
}
