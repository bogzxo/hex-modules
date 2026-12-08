using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

using Hex.Core.Modules;
using Hex.Core.Projects;
using Horizon.Engine.Bridge;
using Horizon.Graphics;
using Horizon.Input;

namespace Hex.Core;

/// <summary>Lifecycle state of the child Horizon game preview session.</summary>
public enum HorizonSessionState
{
    Stopped,
    Building,
    Starting,
    Running,
    Paused,
    Crashed
}

/// <summary>One log line emitted by the Horizon game session or its build/launch pipeline.</summary>
public readonly record struct HorizonLogEntry(string Level, string Message, DateTimeOffset Timestamp);

/// <summary>
/// Manages building, launching, supervising, and streaming frames from a child Horizon game process.
/// Registered as an <see cref="IHexModuleHost"/> for <see cref="HexModuleId.Horizon"/>.
/// </summary>
public sealed class HorizonSessionHost : IHexModuleHost, IDisposable
{
    private const int MAX_LOG_ENTRIES = 500;

    private readonly object frameLock = new();
    private readonly object sessionLock = new();
    private readonly ConcurrentQueue<HorizonLogEntry> pendingLogs = new();
    private readonly Lock logLock = new();
    private readonly List<HorizonLogEntry> recentLogs = [];
    private readonly List<(long Ticks, bool FromBridge, string Level, string Message)> recentLogDedup = [];

    private byte[]? frameBuffer;
    private int frameWidth;
    private int frameHeight;
    private volatile int frameGeneration;

    private ExternalTextureHandle externalHandle;
    private long externalGeneration;
    private string activeTransport = "shared_memory";
    private bool activeHdr;
    private string activeDebugger = "none";
    private bool layoutOutlines;
    private bool physicsOutlines;
    private int performanceOverlayDetail;

    private CancellationTokenSource? launchCts;
    private HorizonBridgeServer? bridge;
    private DotnetHotReloadSession? hotReload;
    private JsonObject? pendingRestoreSnapshot;
    private Process? buildProcess;
    private Process? gameProcess;
    private volatile int gameProcessId;
    private volatile bool userStopping;
    private volatile bool detachedByHotReload;
    private int sessionGeneration;
    private volatile HorizonSessionState state = HorizonSessionState.Stopped;

    private double latestFps;
    private double latestFrameTimeMs;
    private float latestTimeScale = 1.0f;
    private bool latestMuted;
    private string latestSceneName = string.Empty;
    private string? crashMessage;
    private string? lastErrorLogLine;
    private HorizonGameProject? activeProject;

    public string Id => HexModuleId.Horizon;
    public bool IsActive { get; private set; }

    public HorizonSessionState State => state;
    public HorizonGameProject? ActiveProject => activeProject;
    public HorizonBridgeServer? Bridge => bridge;
    public DotnetHotReloadSession? HotReload => hotReload;
    public int GameProcessId => gameProcessId;
    public int FrameGeneration => frameGeneration;
    public long ExternalFrameGeneration => Volatile.Read(ref externalGeneration);
    public string ActiveTransport => activeTransport;
    public bool ActiveHdr => activeHdr;
    public string ActiveDebugger => activeDebugger;
    public bool LayoutOutlines => layoutOutlines;
    public bool PhysicsOutlines => physicsOutlines;
    public int PerformanceOverlayDetail => performanceOverlayDetail;
    public int FrameWidth => frameWidth;
    public int FrameHeight => frameHeight;
    public double Fps => Volatile.Read(ref latestFps);
    public double FrameTimeMs => Volatile.Read(ref latestFrameTimeMs);
    public float TimeScale => Volatile.Read(ref latestTimeScale);
    public bool Muted => latestMuted;
    public string SceneName => latestSceneName;
    public string? CrashMessage => crashMessage;
    public bool DetachedByHotReload => detachedByHotReload;

    public void SetDetachedByHotReload(bool detached)
    {
        detachedByHotReload = detached;
        NotifyChanged();
    }

    /// <summary>Invoked when frame or state updates arrive so the UI can wake cleanly without idle polling.</summary>
    public Action? Woken { get; set; }

    /// <summary>Fired when <see cref="State"/>, metadata, or errors change.</summary>
    public event Action? StateChanged;

    /// <summary>Fired on new log output from build/game stdout/bridge.</summary>
    public event Action<HorizonLogEntry>? LogAdded;

    /// <summary>Fired when captured state has been re-applied after a rude-edit restart.</summary>
    public event Action<HorizonStateRestoredResult>? StateRestored;

    /// <summary>Fired when Skyline reports a selection change inside the running game.</summary>
    public event Action<HorizonSelectionChangedEvent>? SelectionChanged;

    /// <summary>Fired when Skyline reports updated debug overlay flags.</summary>
    public event Action<HorizonDebugState>? DebugStateChanged;

    /// <summary>
    /// Optional IDE hook wired by <c>Hex.Dawn</c> to start a project under the .NET debugger
    /// with <paramref name="extraEnvironment"/> injected.
    /// </summary>
    public Func<string, string?, IReadOnlyDictionary<string, string>, bool>? StartWithDebuggerHandler { get; set; }

    /// <summary>
    /// Optional IDE hook wired by <c>Hex.Dawn</c> to attach the .NET debugger to a running child PID.
    /// </summary>
    public Func<int, string, Action<bool>?, bool>? AttachDebuggerHandler { get; set; }

    /// <summary>
    /// Optional IDE hook wrapping metadata delta dispatch so an attached .NET debugger can detach temporarily
    /// before <c>MetadataUpdater.ApplyUpdate</c> and re-attach afterward.
    /// </summary>
    public Func<Func<Task<JsonObject>>, Task<JsonObject>>? AroundHotReloadApplyHandler { get; set; }

    public void Activate() => IsActive = true;

    public void Deactivate()
    {
        IsActive = false;
        Stop();
    }

    public void Tick(float dt)
    {
        if (!IsActive)
            return;

        while (pendingLogs.TryDequeue(out HorizonLogEntry entry))
        {
            lock (logLock)
            {
                recentLogs.Add(entry);
                if (recentLogs.Count > MAX_LOG_ENTRIES)
                    recentLogs.RemoveAt(0);
            }
            LogAdded?.Invoke(entry);
        }
    }

    /// <summary>Returns the latest zero-copy external Vulkan handle when newer than <paramref name="seenGeneration"/>.</summary>
    public bool TryGetLatestExternalHandle(ref long seenGeneration, out ExternalTextureHandle handle)
    {
        long current = Volatile.Read(ref externalGeneration);
        if (current == seenGeneration || current == 0)
        {
            handle = default;
            return false;
        }

        lock (frameLock)
        {
            current = externalGeneration;
            if (current == seenGeneration || !externalHandle.IsValid)
            {
                handle = default;
                return false;
            }

            handle = externalHandle;
            seenGeneration = current;
            return true;
        }
    }

    /// <summary>Copies the most recent RGBA8 frame pixels if newer than <paramref name="seenGeneration"/>.</summary>
    public bool TryCopyLatestFrame(ref byte[]? destination, ref int seenGeneration, out int width, out int height)
    {
        int current = frameGeneration;
        if (current == seenGeneration || current == 0)
        {
            width = 0;
            height = 0;
            return false;
        }

        lock (frameLock)
        {
            current = frameGeneration;
            if (current == seenGeneration || frameBuffer is null || frameWidth <= 0 || frameHeight <= 0)
            {
                width = 0;
                height = 0;
                return false;
            }

            width = frameWidth;
            height = frameHeight;
            int required = width * height * 4;
            if (frameBuffer.Length < required)
            {
                width = 0;
                height = 0;
                return false;
            }

            if (destination is null || destination.Length < required)
                destination = new byte[required];

            Buffer.BlockCopy(frameBuffer, 0, destination, 0, required);
            seenGeneration = current;
            return true;
        }
    }

    /// <summary>Returns a thread-safe snapshot of recent session log entries.</summary>
    public List<HorizonLogEntry> SnapshotLogs()
    {
        lock (logLock)
            return [.. recentLogs];
    }

    /// <summary>Builds (if needed) and starts <paramref name="project"/> inside the embedded Horizon preview bridge.</summary>
    public void Start(
        HorizonGameProject project,
        int initialWidth = 0,
        int initialHeight = 0,
        float displayScale = 1.0f,
        bool debug = false,
        bool enableHotReload = true,
        JsonObject? restoreSnapshot = null,
        string transportPreference = "auto",
        bool supportsExternalMemoryImport = false,
        bool preferHdr = false,
        bool initialMuted = false)
    {
        Stop();

        CancellationTokenSource cts;
        HorizonBridgeServer server;
        DotnetHotReloadSession? hr = enableHotReload ? DotnetHotReloadSession.TryCreateDefault() : null;
        if (hr is not null)
        {
            if (AroundHotReloadApplyHandler is { } aroundApply)
                hr.AroundApplyDeltaAsync = aroundApply;
            hr.StartPipeServer();
        }

        lock (sessionLock)
        {
            sessionGeneration++;
            userStopping = false;
            detachedByHotReload = false;
            crashMessage = null;
            lastErrorLogLine = null;
            activeProject = project;
            pendingRestoreSnapshot = restoreSnapshot;
            hotReload = hr;
            Volatile.Write(ref latestFps, 0.0);
            Volatile.Write(ref latestFrameTimeMs, 0.0);
            latestTimeScale = 1.0f;
            latestMuted = initialMuted;
            latestSceneName = string.Empty;
            activeTransport = "shared_memory";
            activeHdr = false;
            activeDebugger = "none";
            layoutOutlines = false;
            physicsOutlines = false;
            performanceOverlayDetail = 0;
            gameProcessId = 0;
            lock (frameLock)
            {
                frameWidth = 0;
                frameHeight = 0;
                frameGeneration = 0;
                externalHandle = default;
                externalGeneration = 0;
            }
            lock (logLock)
                recentLogDedup.Clear();

            cts = new CancellationTokenSource();
            launchCts = cts;
            server = new HorizonBridgeServer(
                initialWidth: initialWidth > 0 ? initialWidth : null,
                initialHeight: initialHeight > 0 ? initialHeight : null,
                initialScale: displayScale > 0.0f ? displayScale : null,
                transportPreference: transportPreference,
                supportsExternalMemoryImport: supportsExternalMemoryImport,
                preferHdr: preferHdr);
            server.HelloReceived += OnHelloReceived;
            server.FrameReady += OnFrameReady;
            server.ExternalFrameReady += OnExternalFrameReady;
            server.StateReceived += OnBridgeStateReceived;
            server.LogReceived += OnBridgeLogReceived;
            server.ErrorReceived += OnBridgeErrorReceived;
            server.SelectionChanged += OnBridgeSelectionChanged;
            server.DebugStateChanged += OnBridgeDebugStateChanged;
            server.Disconnected += OnBridgeDisconnected;
            bridge = server;
        }

        EnqueueLogInternal("separator", $"--- Session started ({project.Name}) ---", fromBridge: false, skipDedup: true);

        if (debug && AttachDebuggerHandler is not null)
        {
            SetState(HorizonSessionState.Building);
            server.Start();
            _ = Task.Run(() => BuildAndLaunchAsync(project, server, hr, attachDebugger: true, cts.Token));
            return;
        }

        if (debug && StartWithDebuggerHandler is { } startDebugger)
        {
            SetState(HorizonSessionState.Starting);
            server.Start();
            hr?.PrepareBaselineFromCsproj(project.ProjectPath);
            Dictionary<string, string> env = hr is not null
                ? hr.BuildEnvironment()
                : new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            env[HorizonBridgeProtocol.ENVIRONMENT_VARIABLE] = server.Endpoint;

            if (hr is not null)
                _ = Task.Run(() => WarmLoadProjectUnderDebuggerAsync(project, hr, cts.Token), cts.Token);

            bool accepted = startDebugger(project.ProjectPath, project.TargetFramework, env);
            if (!accepted)
            {
                FailSession("Failed to start debugger session for Horizon game.");
            }
            return;
        }

        SetState(HorizonSessionState.Building);
        server.Start();
        _ = Task.Run(() => BuildAndLaunchAsync(project, server, hr, attachDebugger: false, cts.Token));
    }

    /// <summary>Stops the active child game session cleanly without blocking the caller thread.</summary>
    public void Stop()
    {
        HorizonBridgeServer? oldBridge;
        DotnetHotReloadSession? oldHotReload;
        Process? oldBuildProc;
        Process? oldProc;
        CancellationTokenSource? oldCts;
        bool notifyStop;

        lock (sessionLock)
        {
            sessionGeneration++;
            userStopping = true;
            detachedByHotReload = false;
            pendingRestoreSnapshot = null;
            oldCts = launchCts;
            launchCts = null;
            oldBridge = bridge;
            bridge = null;
            oldHotReload = hotReload;
            hotReload = null;
            oldBuildProc = buildProcess;
            buildProcess = null;
            oldProc = gameProcess;
            gameProcess = null;
            gameProcessId = 0;
            activeDebugger = "none";
            layoutOutlines = false;
            physicsOutlines = false;
            performanceOverlayDetail = 0;
            Volatile.Write(ref latestFps, 0.0);
            Volatile.Write(ref latestFrameTimeMs, 0.0);
            latestSceneName = string.Empty;
            latestTimeScale = 1.0f;
            notifyStop = state != HorizonSessionState.Stopped;
            state = HorizonSessionState.Stopped;
        }

        lock (frameLock)
        {
            frameWidth = 0;
            frameHeight = 0;
            frameGeneration = 0;
            externalHandle = default;
            externalGeneration = 0;
        }

        try { oldCts?.Cancel(); } catch { }
        try { oldBridge?.SendControl(BridgeControlAction.Stop); } catch { }

        if (oldBridge is not null)
            UnhookBridge(oldBridge);

        // Give bridge writer loop a brief window to flush Stop when stopping a debugger-launched
        // target with no owned Process handle, without ever blocking the UI thread.
        DisposeSessionResourcesAsync(
            oldBuildProc,
            oldProc,
            oldBridge,
            oldHotReload,
            oldCts,
            bridgeGraceDelayMs: oldProc is null ? 50 : 0);

        if (notifyStop)
            NotifyChanged();
    }

    public bool TogglePause()
    {
        if (bridge is null)
            return false;
        BridgeControlAction action = state == HorizonSessionState.Paused
            ? BridgeControlAction.Resume
            : BridgeControlAction.Pause;
        return bridge.SendControl(action);
    }

    public bool StepFrame() => bridge?.SendControl(BridgeControlAction.Step) ?? false;

    public bool SetTimeScale(float scale)
    {
        float clamped = Math.Clamp(float.IsFinite(scale) ? scale : 1.0f, 0.0f, 16.0f);
        latestTimeScale = clamped;
        return bridge?.SendControl(BridgeControlAction.TimeScale, numericValue: clamped) ?? false;
    }

    public bool SetMuted(bool muted)
    {
        latestMuted = muted;
        return bridge?.SendControl(BridgeControlAction.Mute, boolValue: muted) ?? false;
    }

    public bool ResizeViewport(int width, int height, float scale = 1.0f) =>
        bridge?.SendResize(width, height, scale) ?? false;

    public bool SetViewportFocus(bool focused) =>
        bridge?.SendFocus(focused) ?? false;

    public bool ForwardInput(ReadOnlySpan<InputEvent> events) =>
        bridge?.SendInput(events) ?? false;

    public bool ForwardInput(IReadOnlyList<InputEvent> events) =>
        bridge?.SendInput(events) ?? false;

    public bool ForwardInput(in InputEvent ev) =>
        bridge?.SendInput(in ev) ?? false;

    /// <summary>Attaches Hex's managed debugger to the live child Horizon game process.</summary>
    public bool AttachDebugger(Action<bool>? onDone = null)
    {
        int pid = gameProcessId;
        if (pid <= 0 || AttachDebuggerHandler is null)
            return false;

        string label = activeProject?.Name ?? "Horizon Game";
        return AttachDebuggerHandler(pid, label, onDone);
    }

    /// <summary>Toggles or updates a visual Skyline debug overlay on the running game preview.</summary>
    public async Task<HorizonDebugOverlayResult> SetDebugOverlayAsync(
        string overlay,
        bool? enabled = null,
        int? detail = null,
        CancellationToken ct = default)
    {
        if (bridge is not { IsConnected: true } activeBridge)
            return new HorizonDebugOverlayResult(false, layoutOutlines, physicsOutlines, performanceOverlayDetail, null, "No active Horizon game preview is connected.");

        HorizonDebugOverlayResult result = await activeBridge.SetDebugOverlayAsync(overlay, enabled, detail, ct).ConfigureAwait(false);
        if (result.Ok)
        {
            layoutOutlines = result.LayoutOutlines;
            physicsOutlines = result.PhysicsOutlines;
            performanceOverlayDetail = result.PerformanceOverlayDetail;
            DebugStateChanged?.Invoke(new HorizonDebugState(result.LayoutOutlines, result.PhysicsOutlines, result.PerformanceOverlayDetail));
            NotifyChanged();
        }
        return result;
    }

    /// <summary>Synchronizes the selected object ID with SkylineDebugger inside the running game preview.</summary>
    public async Task<JsonObject?> SelectObjectAsync(long id, CancellationToken ct = default)
    {
        if (id <= 0 || bridge is not { IsConnected: true } activeBridge)
            return null;

        try
        {
            return await activeBridge.SelectObjectAsync(id, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task BuildAndLaunchAsync(HorizonGameProject project, HorizonBridgeServer server, DotnetHotReloadSession? hr, bool attachDebugger, CancellationToken ct)
    {
        try
        {
            string props = "TargetPath,OutDir,RunCommand,RunArguments";
            List<string> args = DotnetDebugTarget.BuildWithPropertiesArguments(
                project.ProjectPath,
                "Debug",
                project.TargetFramework,
                props);

            var buildPsi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = project.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            for (int i = 0; i < args.Count; i++)
                buildPsi.ArgumentList.Add(args[i]);

            Process buildProc = Process.Start(buildPsi)
                ?? throw new InvalidOperationException("Could not start 'dotnet build'.");
            bool registeredBuildProc = false;
            CancellationTokenRegistration buildCancelReg = default;
            string cleanedOut;
            DotnetEvaluation? eval;
            string errorText;
            int buildExitCode;
            try
            {
                lock (sessionLock)
                {
                    if (!userStopping && !ct.IsCancellationRequested && ReferenceEquals(bridge, server))
                    {
                        buildProcess = buildProc;
                        registeredBuildProc = true;
                    }
                }

                if (!registeredBuildProc)
                {
                    try { if (!buildProc.HasExited) buildProc.Kill(entireProcessTree: true); } catch { }
                    buildProc.Dispose();
                    return;
                }

                buildCancelReg = ct.Register(() =>
                {
                    try { if (!buildProc.HasExited) buildProc.Kill(entireProcessTree: true); } catch { }
                });

                var output = new StringBuilder();
                var error = new StringBuilder();
                Task readOut = ReadStreamLinesAsync(buildProc.StandardOutput, "info", output, ct);
                Task readErr = ReadStreamLinesAsync(buildProc.StandardError, "error", error, ct);

                await buildProc.WaitForExitAsync(ct).ConfigureAwait(false);
                await Task.WhenAll(readOut, readErr).ConfigureAwait(false);

                if (ct.IsCancellationRequested || userStopping)
                    return;

                cleanedOut = DotnetDebugTarget.SplitBuildProperties(project.ProjectPath, output.ToString(), out eval);
                buildExitCode = buildProc.ExitCode;
                errorText = error.ToString().Trim();
            }
            finally
            {
                buildCancelReg.Dispose();
                bool ownedByThisFrame;
                lock (sessionLock)
                {
                    ownedByThisFrame = ReferenceEquals(buildProcess, buildProc);
                    if (ownedByThisFrame)
                        buildProcess = null;
                }
                if (ownedByThisFrame)
                {
                    try { if (!buildProc.HasExited) buildProc.Kill(entireProcessTree: true); } catch { }
                    try { buildProc.Dispose(); } catch { }
                }
            }

            if (!string.IsNullOrWhiteSpace(cleanedOut))
                EnqueueLog("info", cleanedOut.Trim());

            if (buildExitCode != 0)
            {
                FailSession(string.IsNullOrEmpty(errorText)
                    ? $"Build failed with exit code {buildExitCode}."
                    : errorText);
                return;
            }

            if (eval is null)
            {
                FailSession("Could not determine build output path from MSBuild.");
                return;
            }

            string targetPath = eval.TargetPath;
            string runCommand = eval.Properties.GetValueOrDefault("RunCommand") ?? string.Empty;
            string runArgs = eval.Properties.GetValueOrDefault("RunArguments") ?? string.Empty;

            if (string.IsNullOrWhiteSpace(runCommand))
            {
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    FailSession("Build did not produce a TargetPath.");
                    return;
                }
                string hostExe = Path.ChangeExtension(targetPath, OperatingSystem.IsWindows() ? ".exe" : null);
                if (File.Exists(hostExe))
                {
                    runCommand = hostExe;
                }
                else
                {
                    runCommand = "dotnet";
                    runArgs = $"\"{targetPath}\"";
                }
            }

            string launchDir = eval.OutputFolder.Length > 0 && Directory.Exists(eval.OutputFolder)
                ? eval.OutputFolder
                : project.WorkingDirectory;

            var runPsi = new ProcessStartInfo(runCommand)
            {
                WorkingDirectory = launchDir,
                Arguments = runArgs,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            runPsi.Environment[HorizonBridgeProtocol.ENVIRONMENT_VARIABLE] = server.Endpoint;
            if (hr is not null)
            {
                hr.PrepareBaselineFromCsproj(project.ProjectPath);
                foreach (KeyValuePair<string, string> pair in hr.BuildEnvironment())
                    runPsi.Environment[pair.Key] = pair.Value;
                if (attachDebugger && AttachDebuggerHandler is not null)
                    runPsi.Environment[DotnetHotReloadPaths.WAIT_FOR_DEBUGGER_ENV] = "1";

                if (!string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath))
                    _ = hr.LoadProjectFromCsprojAsync(project.ProjectPath, targetPath, "Debug", project.TargetFramework, ct);
            }

            var child = Process.Start(runPsi)
                ?? throw new InvalidOperationException($"Could not launch '{runCommand}'.");

            ChildProcesses.Adopt(child);
            lock (sessionLock)
            {
                if (userStopping || ct.IsCancellationRequested || !ReferenceEquals(bridge, server))
                {
                    try { child.Kill(entireProcessTree: true); } catch { }
                    child.Dispose();
                    return;
                }

                gameProcess = child;
                gameProcessId = child.Id;
                child.EnableRaisingEvents = true;
                child.Exited += (_, _) => OnChildProcessExited(child, server);
            }

            SetState(HorizonSessionState.Starting);

            // A game built with an engine from before the preview bridge never says hello: it opens a window of its own and
            // the preview sat on Starting for as long as it ran, with nothing said. Under a debugger it waits to be attached
            // to first, which can take as long as it takes
            if (!attachDebugger)
                _ = Task.Run(() => FailWhenNeverConnectedAsync(project, server, child, ct), ct);

            _ = Task.Run(() => PumpProcessLinesAsync(child.StandardOutput, "info", ct), ct);
            _ = Task.Run(() => PumpProcessLinesAsync(child.StandardError, "error", ct), ct);

            if (attachDebugger && AttachDebuggerHandler is { } attachHandler)
            {
                bool accepted = attachHandler(child.Id, project.Name, attached => { _ = hr?.SendContinueStartupAsync(); });
                if (!accepted)
                    _ = hr?.SendContinueStartupAsync();
                Woken?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!userStopping)
                FailSession(ex.Message);
        }
    }

    private static async Task WarmLoadProjectUnderDebuggerAsync(HorizonGameProject project, DotnetHotReloadSession hr, CancellationToken ct)
    {
        try
        {
            // Wait until the target process connects its startup hook (post-build), then read TargetPath once and load Roslyn baseline.
            await hr.HookConnectedTask.WaitAsync(ct).ConfigureAwait(false);
            var (exit, output) = await DotnetCli.Run(
                project.WorkingDirectory,
                DotnetDebugTarget.PropertyArguments(project.ProjectPath, "Debug", project.TargetFramework, "TargetPath,OutDir"),
                TimeSpan.FromSeconds(30),
                ct).ConfigureAwait(false);
            if (exit != 0)
                return;

            DotnetEvaluation eval = DotnetEvaluation.Parse(project.ProjectPath, output);
            if (File.Exists(eval.TargetPath))
                await hr.LoadProjectFromCsprojAsync(project.ProjectPath, eval.TargetPath, "Debug", project.TargetFramework, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    // How long a started game has to say hello over the bridge before it's taken for one that has no bridge
    private const int BRIDGE_HELLO_TIMEOUT_MS = 30_000;

    /// <summary>
    /// Fails the session, with the reason said, when the game is still running after <see cref="BRIDGE_HELLO_TIMEOUT_MS"/>
    /// and has never connected to the preview.
    /// </summary>
    private async Task FailWhenNeverConnectedAsync(HorizonGameProject project, HorizonBridgeServer server, Process child, CancellationToken ct)
    {
        try
        {
            await Task.Delay(BRIDGE_HELLO_TIMEOUT_MS, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (sessionLock)
        {
            if (userStopping || !ReferenceEquals(bridge, server) || !ReferenceEquals(gameProcess, child) || state != HorizonSessionState.Starting)
                return;
        }

        FailSession($"'{project.Name}' started but never connected to the Game Preview, so it ran in a window of its own and was stopped. " +
            "Its Horizon engine has no preview bridge: build the game with a Horizon engine newer than 2.3.1, or with the engine's source.");
    }

    private void OnHelloReceived(HorizonBridgeHelloInfo info)
    {
        HorizonBridgeServer? activeBridge;
        bool shouldMute;
        lock (sessionLock)
        {
            if (userStopping || bridge is null || state is HorizonSessionState.Stopped or HorizonSessionState.Crashed)
                return;

            if (info.Pid > 0)
                gameProcessId = info.Pid;
            if (!string.IsNullOrWhiteSpace(info.SceneName))
                latestSceneName = info.SceneName;
            activeTransport = info.NegotiatedTransport;
            activeHdr = info.NegotiatedTransport == "vulkan_shared" && info.HdrSupported;
            activeDebugger = info.Debugger;
            activeBridge = bridge;
            shouldMute = latestMuted;
            if (state == HorizonSessionState.Building || state == HorizonSessionState.Starting)
                state = HorizonSessionState.Running;
        }

        if (shouldMute && activeBridge is not null)
            activeBridge.SendControl(BridgeControlAction.Mute, boolValue: true);
        NotifyChanged();

        if (Interlocked.Exchange(ref pendingRestoreSnapshot, null) is { } snap && activeBridge is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    HorizonStateRestoredResult restored = await activeBridge.RestoreStateSnapshotAsync(snap).ConfigureAwait(false);
                    StateRestored?.Invoke(restored);
                }
                catch
                {
                }
            });
        }
    }

    private void OnFrameReady(HorizonFrameReadyData frame)
    {
        if (userStopping || bridge is null || state is HorizonSessionState.Stopped or HorizonSessionState.Crashed)
            return;

        int required = frame.Width * frame.Height * 4;
        lock (frameLock)
        {
            if (userStopping || bridge is null || state is HorizonSessionState.Stopped or HorizonSessionState.Crashed)
                return;

            if (frameBuffer is null || frameBuffer.Length < required)
                frameBuffer = new byte[required];

            frame.RgbaPixels.Span[..required].CopyTo(frameBuffer);
            frameWidth = frame.Width;
            frameHeight = frame.Height;
            activeTransport = "shared_memory";
            activeHdr = false;
            Volatile.Write(ref latestFps, frame.Fps);
            Volatile.Write(ref latestFrameTimeMs, frame.FrameTimeMs);
            Interlocked.Increment(ref frameGeneration);
        }

        Woken?.Invoke();
    }

    private void OnExternalFrameReady(HorizonExternalFrameReadyData frame)
    {
        if (userStopping || bridge is null || state is HorizonSessionState.Stopped or HorizonSessionState.Crashed)
            return;

        lock (frameLock)
        {
            if (userStopping || bridge is null || state is HorizonSessionState.Stopped or HorizonSessionState.Crashed)
                return;

            externalHandle = frame.Handle;
            frameWidth = (int)frame.Handle.Width;
            frameHeight = (int)frame.Handle.Height;
            activeTransport = "vulkan_shared";
            activeHdr = frame.Handle.Format == PixelFormat.Rgba16F;
            Volatile.Write(ref latestFps, frame.Fps);
            Volatile.Write(ref latestFrameTimeMs, frame.FrameTimeMs);
            Volatile.Write(ref externalGeneration, externalGeneration + 1);
        }

        Woken?.Invoke();
    }

    private void OnBridgeStateReceived(HorizonBridgeStateInfo info)
    {
        lock (sessionLock)
        {
            if (userStopping || bridge is null || state is HorizonSessionState.Stopped or HorizonSessionState.Crashed)
                return;

            latestTimeScale = info.TimeScale;
            latestMuted = info.Muted;
            if (!string.IsNullOrWhiteSpace(info.SceneName))
                latestSceneName = info.SceneName;

            state = info.Paused ? HorizonSessionState.Paused : HorizonSessionState.Running;
        }
        NotifyChanged();
    }

    private void OnBridgeLogReceived(string level, string message) =>
        EnqueueLogInternal(level, message, fromBridge: true);

    private void OnBridgeErrorReceived(string message, string? stack)
    {
        string text = string.IsNullOrWhiteSpace(stack) ? message : $"{message}\n{stack}";
        EnqueueLogInternal("error", text, fromBridge: true);
        FailSession(message);
    }

    private void OnBridgeSelectionChanged(HorizonSelectionChangedEvent ev)
    {
        SelectionChanged?.Invoke(ev);
        Woken?.Invoke();
    }

    private void OnBridgeDebugStateChanged(HorizonDebugState debugState)
    {
        layoutOutlines = debugState.LayoutOutlines;
        physicsOutlines = debugState.PhysicsOutlines;
        performanceOverlayDetail = debugState.PerformanceOverlayDetail;
        DebugStateChanged?.Invoke(debugState);
        NotifyChanged();
    }

    private void OnBridgeDisconnected(Exception? error)
    {
        if (userStopping)
            return;

        if (error is not null)
        {
            FailSession(error.Message);
            return;
        }

        // For normal child launches, OnChildProcessExited handles transition + exit-code reporting.
        // For debugger-launched sessions where HorizonSessionHost owns no Process handle, clean pipe
        // EOF means the debuggee exited normally and we must tear down & transition to Stopped here.
        HorizonBridgeServer? staleBridge;
        DotnetHotReloadSession? staleHotReload;
        CancellationTokenSource? staleCts;
        bool notifyStop;
        lock (sessionLock)
        {
            if (userStopping || gameProcess is not null)
                return;

            staleBridge = bridge;
            bridge = null;
            staleHotReload = hotReload;
            hotReload = null;
            staleCts = launchCts;
            launchCts = null;
            buildProcess = null;
            detachedByHotReload = false;
            pendingRestoreSnapshot = null;
            gameProcessId = 0;
            activeDebugger = "none";
            layoutOutlines = false;
            physicsOutlines = false;
            performanceOverlayDetail = 0;
            Volatile.Write(ref latestFps, 0.0);
            Volatile.Write(ref latestFrameTimeMs, 0.0);
            latestSceneName = string.Empty;
            latestTimeScale = 1.0f;
            notifyStop = state != HorizonSessionState.Stopped;
            state = HorizonSessionState.Stopped;
        }

        lock (frameLock)
        {
            frameWidth = 0;
            frameHeight = 0;
            frameGeneration = 0;
            externalHandle = default;
            externalGeneration = 0;
        }

        if (staleBridge is not null)
            UnhookBridge(staleBridge);
        try { staleCts?.Cancel(); } catch { }
        DisposeSessionResourcesAsync(null, null, staleBridge, staleHotReload, staleCts);

        if (notifyStop)
            NotifyChanged();
    }

    private void OnChildProcessExited(Process child, HorizonBridgeServer server)
    {
        int exitCode = 0;
        try { exitCode = child.ExitCode; } catch { }

        HorizonBridgeServer? staleBridge;
        DotnetHotReloadSession? staleHotReload;
        CancellationTokenSource? staleCts;
        string? errDetail;
        lock (sessionLock)
        {
            if (!ReferenceEquals(gameProcess, child) && !ReferenceEquals(bridge, server))
                return;
            if (userStopping)
                return;

            staleBridge = bridge;
            bridge = null;
            staleHotReload = hotReload;
            hotReload = null;
            staleCts = launchCts;
            launchCts = null;
            gameProcess = null;
            gameProcessId = 0;
            activeDebugger = "none";
            Volatile.Write(ref latestFps, 0.0);
            Volatile.Write(ref latestFrameTimeMs, 0.0);
            errDetail = lastErrorLogLine;
            if (exitCode == 0)
            {
                latestSceneName = string.Empty;
                state = HorizonSessionState.Stopped;
            }
        }

        if (staleBridge is not null)
            UnhookBridge(staleBridge);
        try { staleCts?.Cancel(); } catch { }
        DisposeSessionResourcesAsync(null, child, staleBridge, staleHotReload, staleCts);

        if (exitCode != 0)
        {
            string msg = string.IsNullOrWhiteSpace(errDetail)
                ? $"Exited with code {exitCode}."
                : $"Exited with code {exitCode}: {errDetail}";
            FailSession(msg);
        }
        else
        {
            NotifyChanged();
        }
    }

    private void FailSession(string message)
    {
        HorizonBridgeServer? staleBridge;
        DotnetHotReloadSession? staleHotReload;
        Process? staleProc;
        Process? staleBuildProc;
        CancellationTokenSource? staleCts;
        lock (sessionLock)
        {
            if (userStopping || state == HorizonSessionState.Stopped)
                return;
            staleBridge = bridge;
            bridge = null;
            staleHotReload = hotReload;
            hotReload = null;
            staleProc = gameProcess;
            gameProcess = null;
            staleBuildProc = buildProcess;
            buildProcess = null;
            staleCts = launchCts;
            launchCts = null;
            gameProcessId = 0;
            activeDebugger = "none";
            Volatile.Write(ref latestFps, 0.0);
            Volatile.Write(ref latestFrameTimeMs, 0.0);
            latestSceneName = string.Empty;
            crashMessage = message;
            state = HorizonSessionState.Crashed;
        }
        if (staleBridge is not null)
            UnhookBridge(staleBridge);
        try { staleCts?.Cancel(); } catch { }
        DisposeSessionResourcesAsync(staleBuildProc, staleProc, staleBridge, staleHotReload, staleCts);
        EnqueueLogInternal("error", message, fromBridge: false, skipDedup: true);
        NotifyChanged();
    }

    private static void DisposeSessionResourcesAsync(
        Process? buildProc,
        Process? childProc,
        HorizonBridgeServer? server,
        DotnetHotReloadSession? hr,
        CancellationTokenSource? cts,
        int bridgeGraceDelayMs = 0)
    {
        if (buildProc is null && childProc is null && server is null && hr is null && cts is null)
            return;

        _ = Task.Run(async () =>
        {
            if (buildProc is not null)
            {
                try
                {
                    if (!buildProc.HasExited)
                        buildProc.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                finally
                {
                    try { buildProc.Dispose(); } catch { }
                }
            }

            if (childProc is not null)
            {
                try
                {
                    if (!childProc.HasExited && !childProc.WaitForExit(350))
                        childProc.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                finally
                {
                    try { childProc.Dispose(); } catch { }
                }
            }
            else if (bridgeGraceDelayMs > 0 && server is not null)
            {
                try { await Task.Delay(bridgeGraceDelayMs).ConfigureAwait(false); } catch { }
            }

            try { server?.Dispose(); } catch { }
            try { hr?.Dispose(); } catch { }
            try { cts?.Dispose(); } catch { }
        });
    }

    private void SetState(HorizonSessionState next)
    {
        state = next;
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        StateChanged?.Invoke();
        Woken?.Invoke();
    }

    private void EnqueueLog(string level, string message) =>
        EnqueueLogInternal(level, message, fromBridge: false);

    private void EnqueueLogInternal(string rawLevel, string rawMessage, bool fromBridge, bool skipDedup = false)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
            return;

        (string level, string msg) = NormalizeLogLine(rawLevel, rawMessage);
        if (string.IsNullOrWhiteSpace(msg))
            return;

        if (!skipDedup)
        {
            long now = Stopwatch.GetTimestamp();
            long windowTicks = (long)(0.5 * Stopwatch.Frequency);
            lock (logLock)
            {
                for (int i = recentLogDedup.Count - 1; i >= 0; i--)
                {
                    if (now - recentLogDedup[i].Ticks > windowTicks)
                        recentLogDedup.RemoveAt(i);
                }

                for (int i = 0; i < recentLogDedup.Count; i++)
                {
                    var seen = recentLogDedup[i];
                    if (seen.FromBridge != fromBridge
                        && string.Equals(seen.Message, msg, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                recentLogDedup.Add((now, fromBridge, level, msg));
                if (recentLogDedup.Count > 32)
                    recentLogDedup.RemoveAt(0);
            }
        }

        if (level == "error")
        {
            string? firstLine = msg.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Length > 0);
            if (!string.IsNullOrEmpty(firstLine))
                lastErrorLogLine = PreferCrashHeadline(lastErrorLogLine, firstLine);
        }

        pendingLogs.Enqueue(new HorizonLogEntry(level, msg, DateTimeOffset.Now));
        Woken?.Invoke();
    }

    internal static string? PreferCrashHeadline(string? current, string candidate)
    {
        bool isStackFrame = candidate.StartsWith("at ", StringComparison.Ordinal)
            || candidate.StartsWith("--- ", StringComparison.Ordinal);
        bool isExceptionHeader = candidate.StartsWith("Unhandled exception", StringComparison.OrdinalIgnoreCase)
            || candidate.Contains("Exception:", StringComparison.Ordinal);

        if (isExceptionHeader)
        {
            // Keep the first root exception headline of a crash rather than an inner/trailing frame.
            if (string.IsNullOrEmpty(current)
                || current.StartsWith("at ", StringComparison.Ordinal)
                || current.StartsWith("--- ", StringComparison.Ordinal)
                || (!current.Contains("Exception:", StringComparison.Ordinal)
                    && !current.StartsWith("Unhandled exception", StringComparison.OrdinalIgnoreCase)))
            {
                return candidate;
            }
            return current;
        }

        if (isStackFrame)
            return current ?? candidate;

        if (string.IsNullOrEmpty(current)
            || (!current.Contains("Exception:", StringComparison.Ordinal)
                && !current.StartsWith("Unhandled exception", StringComparison.OrdinalIgnoreCase)))
        {
            return candidate;
        }

        return current;
    }

    internal static (string Level, string Message) NormalizeLogLine(string rawLevel, string rawMessage)
    {
        string level = string.IsNullOrWhiteSpace(rawLevel) ? "info" : rawLevel.Trim().ToLowerInvariant();
        string msg = rawMessage.TrimEnd('\r', '\n');

        ReadOnlySpan<(string Prefix, string Level)> known =
        [
            ("[Info]", "info"),
            ("[Warn]", "warn"),
            ("[Warning]", "warn"),
            ("[Error]", "error"),
            ("[Debug]", "debug"),
            ("[Trace]", "debug")
        ];
        for (int i = 0; i < known.Length; i++)
        {
            if (msg.StartsWith(known[i].Prefix, StringComparison.OrdinalIgnoreCase))
            {
                level = known[i].Level;
                msg = msg[known[i].Prefix.Length..].TrimStart();
                break;
            }
        }
        return (level, msg);
    }

    private static async Task ReadStreamLinesAsync(StreamReader reader, string level, StringBuilder capture, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                break;
            capture.AppendLine(line);
        }
    }

    private async Task PumpProcessLinesAsync(StreamReader reader, string level, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                EnqueueLog(level, line);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void UnhookBridge(HorizonBridgeServer server)
    {
        server.HelloReceived -= OnHelloReceived;
        server.FrameReady -= OnFrameReady;
        server.ExternalFrameReady -= OnExternalFrameReady;
        server.StateReceived -= OnBridgeStateReceived;
        server.LogReceived -= OnBridgeLogReceived;
        server.ErrorReceived -= OnBridgeErrorReceived;
        server.SelectionChanged -= OnBridgeSelectionChanged;
        server.DebugStateChanged -= OnBridgeDebugStateChanged;
        server.Disconnected -= OnBridgeDisconnected;
    }

    public void Dispose()
    {
        Stop();
    }
}
