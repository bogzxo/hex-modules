using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading.Channels;

using Horizon.Engine.Bridge;
using Horizon.Graphics;
using Horizon.Input;

namespace Hex.Core;

/// <summary>Snapshot of peer info sent in the game's initial <c>hello</c> message.</summary>
public sealed record HorizonBridgeHelloInfo(
    int Pid,
    string ProjectName,
    string SceneName,
    int Width,
    int Height,
    int ProtocolVersion,
    ExternalMemoryTransportKind ExternalMemoryKind = ExternalMemoryTransportKind.None,
    bool HdrSupported = false,
    string NegotiatedTransport = "shared_memory",
    string Debugger = "none");

/// <summary>Snapshot of the game's live execution state sent via <c>state</c> messages.</summary>
public readonly record struct HorizonBridgeStateInfo(
    bool Paused,
    float TimeScale,
    string SceneName,
    bool Muted);

/// <summary>Metadata + pixel buffer delivered from <c>frame_ready</c> via shared memory.</summary>
public readonly record struct HorizonFrameReadyData(
    int Width,
    int Height,
    ReadOnlyMemory<byte> RgbaPixels,
    double FrameTimeMs,
    double Fps,
    long Sequence);

/// <summary>
/// Editor-side duplex IPC server implementing <see cref="HorizonBridgeProtocol"/> (version 1).
/// Uses a Windows <see cref="NamedPipeServerStream"/> on Windows and a Unix domain socket on macOS/Linux.
/// Safe for NativeAOT (<see cref="JsonObject"/> DOM only).
/// </summary>
public sealed class HorizonBridgeServer : IDisposable
{
    private const int MAX_INPUT_QUEUE = 256;

    private readonly CancellationTokenSource cts = new();
    // Keep high-frequency input frames on a bounded DropOldest channel while control/RPC messages
    // live on an unbounded queue so pointer/key floods can never evict Pause/Stop or RPC replies.
    private readonly ConcurrentQueue<JsonObject> controlOutbound = new();
    private readonly Channel<JsonObject> inputOutbound = Channel.CreateBounded<JsonObject>(
        new BoundedChannelOptions(MAX_INPUT_QUEUE)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly SemaphoreSlim outboundSignal = new(0);
    private int outboundSignalPending;
    private readonly TaskCompletionSource<HorizonBridgeHelloInfo> helloTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource connectedTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> pendingRequests = new();
    private long nextRequestId;

    private readonly int? initialWidth;
    private readonly int? initialHeight;
    private readonly float? initialScale;
    private readonly string transportPreference;
    private readonly bool supportsExternalMemoryImport;
    private readonly bool preferHdr;
    private readonly bool ownsUnixSocketFile;

    private string activeTransport = "shared_memory";
    private bool activeHdr;
    private ExternalMemoryTransportKind peerExternalMemoryKind = ExternalMemoryTransportKind.None;

    private PreviewFrameRingReader? ringReader;
    private string? activeMappingName;
    private long activeGeneration = -1;
    private byte[] frameScratch = [];
    private Task? serverTask;
    private int started;
    private int disposed;

    /// <summary>Unique IPC endpoint identifier passed via <see cref="HorizonBridgeProtocol.ENVIRONMENT_VARIABLE"/>.</summary>
    public string Endpoint { get; }

    /// <summary>Completes once the child game process connects to the IPC transport.</summary>
    public Task ConnectedTask => connectedTcs.Task;

    /// <summary>Completes once the initial <c>hello</c> handshake completes.</summary>
    public Task<HorizonBridgeHelloInfo> HelloTask => helloTcs.Task;

    /// <summary>Whether the initial <c>hello</c> handshake has succeeded.</summary>
    public bool IsConnected => helloTcs.Task.IsCompletedSuccessfully;

    /// <summary>Negotiated frame transport (<c>vulkan_shared</c> or <c>shared_memory</c>).</summary>
    public string ActiveTransport => activeTransport;

    /// <summary>Whether HDR frames (<c>Rgba16F</c>) are negotiated for the active transport.</summary>
    public bool ActiveHdr => activeHdr;

    /// <summary>Peer's reported external memory transport capability.</summary>
    public ExternalMemoryTransportKind PeerExternalMemoryKind => peerExternalMemoryKind;

    /// <summary>Fired when the game sends a <c>hello</c> message.</summary>
    public event Action<HorizonBridgeHelloInfo>? HelloReceived;

    /// <summary>Fired on the reader thread when a rendered frame has been copied out of the ring buffer.</summary>
    public event Action<HorizonFrameReadyData>? FrameReady;

    /// <summary>Fired on the reader thread when a zero-copy external Vulkan texture handle arrives.</summary>
    public event Action<HorizonExternalFrameReadyData>? ExternalFrameReady;

    /// <summary>Fired when the game sends a <c>state</c> message.</summary>
    public event Action<HorizonBridgeStateInfo>? StateReceived;

    /// <summary>Fired when the game sends a <c>log</c> message (<c>level</c>, <c>message</c>).</summary>
    public event Action<string, string>? LogReceived;

    /// <summary>Fired when the game sends an <c>error</c> message (<c>message</c>, <c>stack</c>).</summary>
    public event Action<string, string?>? ErrorReceived;

    /// <summary>Fired when the game completes a <c>reload_asset</c> operation.</summary>
    public event Action<HorizonReloadResult>? ReloadCompleted;

    /// <summary>Fired when <c>HorizonHotReload</c> finishes updating runtime metadata.</summary>
    public event Action<HorizonHotReloadAppliedEvent>? HotReloadApplied;

    /// <summary>Fired when Skyline reports a selection change (<c>selection_changed</c>).</summary>
    public event Action<HorizonSelectionChangedEvent>? SelectionChanged;

    /// <summary>Fired when Skyline reports updated debug overlay flags (<c>debug_state</c>).</summary>
    public event Action<HorizonDebugState>? DebugStateChanged;

    /// <summary>
    /// Extensibility hook invoked for any message type not handled directly by Phase 2
    /// (for example Phase 3 live inspector / hierarchy snapshots and Phase 4 hot-reload / metrics replies),
    /// as well as all raw inbound messages.
    /// </summary>
    public event Action<string, JsonObject>? MessageReceived;

    /// <summary>Fired when the IPC loop terminates.</summary>
    public event Action<Exception?>? Disconnected;

    public HorizonBridgeServer(
        string? endpoint = null,
        int? initialWidth = null,
        int? initialHeight = null,
        float? initialScale = null,
        string transportPreference = "auto",
        bool supportsExternalMemoryImport = false,
        bool preferHdr = false)
    {
        this.initialWidth = initialWidth is > 0 ? initialWidth : null;
        this.initialHeight = initialHeight is > 0 ? initialHeight : null;
        this.initialScale = initialScale is > 0.0f ? initialScale : null;
        this.transportPreference = string.IsNullOrWhiteSpace(transportPreference) ? "auto" : transportPreference.Trim().ToLowerInvariant();
        this.supportsExternalMemoryImport = supportsExternalMemoryImport;
        this.preferHdr = preferHdr;

        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            Endpoint = endpoint;
            ownsUnixSocketFile = false;
        }
        else if (OperatingSystem.IsWindows())
        {
            Endpoint = $"hex-preview-{Environment.ProcessId}-{Guid.NewGuid():N}";
            ownsUnixSocketFile = false;
        }
        else
        {
            // Short on purpose: a socket's path is at most 103 bytes on a Mac, whose temp folder is 49 of them already.
            // With the whole of the id on the end it was 104 or more, and the preview never opened there
            Endpoint = Path.Combine(Path.GetTempPath(), $"hex-preview-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}.sock");
            ownsUnixSocketFile = true;
        }
    }

    /// <summary>Starts listening for the child game process connection.</summary>
    public void Start()
    {
        if (Volatile.Read(ref disposed) != 0)
            throw new ObjectDisposedException(nameof(HorizonBridgeServer));
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;

        serverTask = Task.Run(() => RunServerAsync(cts.Token));
    }

    /// <summary>Queues a raw <see cref="HorizonBridgeProtocol"/> control/RPC message to the connected game process.</summary>
    public bool SendMessage(JsonObject message)
    {
        if (Volatile.Read(ref disposed) != 0)
            return false;

        controlOutbound.Enqueue(message);
        SignalOutbound();
        return true;
    }

    private bool SendInputMessage(JsonObject message)
    {
        if (Volatile.Read(ref disposed) != 0)
            return false;

        if (!inputOutbound.Writer.TryWrite(message))
            return false;

        SignalOutbound();
        return true;
    }

    private void SignalOutbound()
    {
        if (Interlocked.Exchange(ref outboundSignalPending, 1) == 0)
        {
            try
            {
                outboundSignal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public bool SendResize(int width, int height, float scale = 1.0f) =>
        width > 0 && height > 0 && SendMessage(HorizonBridgeProtocol.CreateResize(width, height, scale));

    public bool SendFocus(bool focused) =>
        SendMessage(HorizonBridgeProtocol.CreateFocus(focused));

    public bool SendInput(ReadOnlySpan<InputEvent> events) =>
        events.Length > 0 && SendInputMessage(HorizonBridgeProtocol.CreateInputBatch(events));

    public bool SendInput(IReadOnlyList<InputEvent> events)
    {
        if (events.Count == 0)
            return false;
        if (events is List<InputEvent> list)
            return SendInputMessage(HorizonBridgeProtocol.CreateInputBatch(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list)));
        if (events is InputEvent[] array)
            return SendInputMessage(HorizonBridgeProtocol.CreateInputBatch(array.AsSpan()));

        InputEvent[] copy = [.. events];
        return SendInputMessage(HorizonBridgeProtocol.CreateInputBatch(copy.AsSpan()));
    }

    public bool SendInput(in InputEvent ev) =>
        SendInputMessage(HorizonBridgeProtocol.CreateInputBatch([ev]));

    public bool SendControl(BridgeControlAction action, double? numericValue = null, bool? boolValue = null) =>
        SendMessage(HorizonBridgeProtocol.CreateControl(action, numericValue, boolValue));

    public bool SendPing(long? id = null) =>
        SendMessage(HorizonBridgeProtocol.CreatePing(id));

    public bool SelectScene(string sceneType) =>
        !string.IsNullOrWhiteSpace(sceneType) && SendMessage(new JsonObject
        {
            ["type"] = "select_scene",
            ["sceneType"] = sceneType
        });

    /// <summary>Sends a correlated request and awaits the response carrying the matching <c>requestId</c>.</summary>
    public async Task<JsonObject> SendRequestAsync(
        Func<long, JsonObject> buildMessage,
        CancellationToken ct = default,
        int timeoutMs = 5000)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        long reqId = Interlocked.Increment(ref nextRequestId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingRequests[reqId] = tcs;

        if (!SendMessage(buildMessage(reqId)))
        {
            pendingRequests.TryRemove(reqId, out _);
            throw new InvalidOperationException("Horizon bridge is not connected.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);
        if (timeoutMs > 0)
            timeoutCts.CancelAfter(timeoutMs);

        await using CancellationTokenRegistration reg = timeoutCts.Token.Register(() =>
        {
            if (pendingRequests.TryRemove(reqId, out TaskCompletionSource<JsonObject>? waiting))
                waiting.TrySetCanceled(timeoutCts.Token);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task<HorizonSceneTreeSnapshot> RequestSceneTreeAsync(CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(id => HorizonBridgeProtocol.CreateGetSceneTree(id), ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseSceneTree(reply);
    }

    public async Task<HorizonInspectedObject> InspectObjectAsync(
        long id,
        IReadOnlyList<string>? path = null,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateInspectObject(id, path, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseInspectedObject(reply);
    }

    public async Task<HorizonSetMemberResult> SetMemberAsync(
        long id,
        IReadOnlyList<string>? path,
        string member,
        JsonNode? value,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateSetMember(id, member, value, path, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseSetMemberResult(reply);
    }

    public async Task<HorizonEntityMutationResult> SetEntityEnabledAsync(
        long id,
        bool enabled,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateSetEntityEnabled(id, enabled, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> CreateEntityAsync(
        long parentId,
        string? name = null,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateEntity(parentId, name, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> DestroyEntityAsync(
        long id,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateDestroyEntity(id, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> CreateEntityPresetAsync(
        long? parentId,
        string preset,
        string? name = null,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateEntityPreset(parentId, preset, name, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> RenameEntityAsync(
        long id,
        string name,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateRenameEntity(id, name, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> DuplicateEntityAsync(
        long id,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateDuplicateEntity(id, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> ReparentEntityAsync(
        long id,
        long newParentId,
        int? index = null,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateReparentEntity(id, newParentId, index, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> AddComponentAsync(
        long entityId,
        string componentType,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateAddComponent(entityId, componentType, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonEntityMutationResult> RemoveComponentAsync(
        long componentId,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateRemoveComponent(componentId, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<List<HorizonComponentTypeItem>> ListComponentTypesAsync(CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateListComponentTypes(reqId),
            ct).ConfigureAwait(false);
        var items = new List<HorizonComponentTypeItem>();
        if (reply["components"] is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject obj) continue;
                string full = HorizonBridgeProtocol.TryGetString(obj, "fullName") ?? string.Empty;
                string shortName = HorizonBridgeProtocol.TryGetString(obj, "shortName") ?? full;
                string cat = HorizonBridgeProtocol.TryGetString(obj, "category") ?? "Gameplay";
                if (!string.IsNullOrEmpty(full))
                    items.Add(new HorizonComponentTypeItem(full, shortName, cat));
            }
        }
        return items;
    }

    public async Task<HorizonPrefabSavedResult> SavePrefabHorAsync(long entityId, string path, CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateSavePrefabHor(entityId, path, reqId),
            ct,
            timeoutMs: 10000).ConfigureAwait(false);
        return new HorizonPrefabSavedResult(
            HorizonBridgeProtocol.TryGetBool(reply, "ok", false),
            HorizonBridgeProtocol.TryGetString(reply, "path") ?? path,
            HorizonBridgeProtocol.TryGetString(reply, "error"));
    }

    public async Task<HorizonEntityMutationResult> InstantiatePrefabHorAsync(
        long? parentId,
        string path,
        double? worldX = null,
        double? worldY = null,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateInstantiatePrefabHor(parentId, path, worldX, worldY, reqId),
            ct,
            timeoutMs: 10000).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseEntityMutationResult(reply);
    }

    public async Task<HorizonSceneLoadedResult> LoadSceneHorAsync(string path, CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateLoadSceneHor(path, reqId),
            ct,
            timeoutMs: 10000).ConfigureAwait(false);
        return new HorizonSceneLoadedResult(
            HorizonBridgeProtocol.TryGetBool(reply, "ok", false),
            HorizonBridgeProtocol.TryGetString(reply, "path") ?? path,
            HorizonBridgeProtocol.TryGetString(reply, "sceneName") ?? string.Empty,
            HorizonBridgeProtocol.TryGetInt32(reply, "entityCount") ?? 0,
            HorizonBridgeProtocol.TryGetString(reply, "error"));
    }

    public async Task<HorizonEditorCameraResult> SetEditorCameraAsync(
        bool enabled,
        double? x = null,
        double? y = null,
        double? zoom = null,
        double? deltaX = null,
        double? deltaY = null,
        long? frameEntityId = null,
        bool reset = false,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateSetEditorCamera(enabled, x, y, zoom, deltaX, deltaY, frameEntityId, reset, reqId),
            ct).ConfigureAwait(false);
        return new HorizonEditorCameraResult(
            HorizonBridgeProtocol.TryGetBool(reply, "ok", false),
            HorizonBridgeProtocol.TryGetBool(reply, "enabled", false),
            HorizonBridgeProtocol.TryGetDouble(reply, "x") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(reply, "y") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(reply, "zoom") ?? 1.0,
            HorizonBridgeProtocol.TryGetString(reply, "error"));
    }

    public async Task<HorizonMetricsSnapshot> RequestMetricsAsync(CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(reqId => HorizonBridgeProtocol.CreateGetMetrics(reqId), ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseMetrics(reply);
    }

    public async Task<HorizonContentSnapshot> RequestContentAsync(CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(reqId => HorizonBridgeProtocol.CreateGetContent(reqId), ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseContent(reply);
    }

    public async Task<HorizonReloadResult> ReloadAssetAsync(string path, CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateReloadAsset(path, reqId),
            ct,
            timeoutMs: 15000).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseReloadResult(reply);
    }

    public async Task<JsonObject?> CaptureStateSnapshotAsync(CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateCaptureStateSnapshot(reqId),
            ct).ConfigureAwait(false);
        return reply["snapshot"] is JsonObject snap ? snap.DeepClone() as JsonObject : null;
    }

    public async Task<HorizonStateRestoredResult> RestoreStateSnapshotAsync(JsonObject snapshot, CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateRestoreStateSnapshot(snapshot, reqId),
            ct).ConfigureAwait(false);
        return new HorizonStateRestoredResult(
            HorizonBridgeProtocol.TryGetBool(reply, "ok", false),
            HorizonBridgeProtocol.TryGetInt32(reply, "restoredCount") ?? 0,
            HorizonBridgeProtocol.TryGetString(reply, "error"));
    }

    public async Task<HorizonPickEntityResult> PickEntityAsync(
        double x,
        double y,
        double viewportWidth,
        double viewportHeight,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreatePickEntity(x, y, viewportWidth, viewportHeight, reqId),
            ct).ConfigureAwait(false);
        return new HorizonPickEntityResult(
            HorizonBridgeProtocol.TryGetBool(reply, "found", false),
            HorizonBridgeProtocol.TryGetInt64(reply, "id") ?? 0,
            HorizonBridgeProtocol.TryGetString(reply, "name") ?? string.Empty,
            HorizonBridgeProtocol.TryGetString(reply, "entityType") ?? string.Empty,
            HorizonBridgeProtocol.TryGetDouble(reply, "worldX") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(reply, "worldY") ?? 0.0,
            HorizonBridgeProtocol.TryGetDouble(reply, "worldZ") ?? 0.0);
    }

    public async Task<HorizonGizmoStateResult> GetGizmoStateAsync(
        long entityId,
        double viewportWidth,
        double viewportHeight,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateGetGizmoState(entityId, viewportWidth, viewportHeight, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseGizmoStateResult(reply, entityId);
    }

    public async Task<HorizonGizmoAppliedResult> ApplyGizmoTransformAsync(
        long entityId,
        float? worldX = null,
        float? worldY = null,
        float? worldZ = null,
        float? rotation = null,
        float? scaleX = null,
        float? scaleY = null,
        float? scaleZ = null,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateApplyGizmoTransform(
                entityId, worldX, worldY, worldZ, rotation, scaleX, scaleY, scaleZ, reqId),
            ct).ConfigureAwait(false);
        return new HorizonGizmoAppliedResult(
            HorizonBridgeProtocol.TryGetBool(reply, "ok", false),
            HorizonBridgeProtocol.TryGetString(reply, "error"));
    }

    public async Task<HorizonSceneSavedResult> SaveSceneHorAsync(string path, CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateSaveSceneHor(path, reqId),
            ct,
            timeoutMs: 10000).ConfigureAwait(false);
        return new HorizonSceneSavedResult(
            HorizonBridgeProtocol.TryGetBool(reply, "ok", false),
            HorizonBridgeProtocol.TryGetString(reply, "path") ?? path,
            HorizonBridgeProtocol.TryGetInt32(reply, "entityCount") ?? 0,
            HorizonBridgeProtocol.TryGetString(reply, "error"));
    }

    public async Task<HorizonDebugOverlayResult> SetDebugOverlayAsync(
        string overlay,
        bool? enabled = null,
        int? detail = null,
        CancellationToken ct = default)
    {
        JsonObject reply = await SendRequestAsync(
            reqId => HorizonBridgeProtocol.CreateSetDebugOverlay(overlay, enabled, detail, reqId),
            ct).ConfigureAwait(false);
        return HorizonBridgeJsonParsers.ParseDebugOverlayResult(reply);
    }

    public Task<JsonObject> SelectObjectAsync(long id, CancellationToken ct = default) =>
        SendRequestAsync(reqId => HorizonBridgeProtocol.CreateSelectObject(id, reqId), ct);

    private async Task RunServerAsync(CancellationToken ct)
    {
        Exception? disconnectError = null;
        Stream? stream = null;
        Socket? listenSocket = null;

        try
        {
            if (IsUnixSocketEndpoint(Endpoint, out string socketPath))
            {
                try { if (File.Exists(socketPath)) File.Delete(socketPath); } catch { }

                listenSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listenSocket.Bind(new UnixDomainSocketEndPoint(socketPath));
                listenSocket.Listen(1);

                Socket accepted = await listenSocket.AcceptAsync(ct).ConfigureAwait(false);
                stream = new NetworkStream(accepted, ownsSocket: true);
            }
            else
            {
                string pipeName = NormalizePipeName(Endpoint);
                var pipe = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                stream = pipe;
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }

            connectedTcs.TrySetResult();

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task readTask = ReaderLoopAsync(stream, linkedCts.Token);
            Task writeTask = WriterLoopAsync(stream, linkedCts.Token);

            Task finished = await Task.WhenAny(readTask, writeTask).ConfigureAwait(false);
            linkedCts.Cancel();
            try
            {
                await Task.WhenAll(readTask, writeTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception) when (!finished.IsFaulted)
            {
                // Clean peer EOF in ReaderLoopAsync can race with an in-flight write teardown;
                // do not turn a normal disconnect into a crash error.
            }

            if (finished.IsFaulted && finished.Exception?.InnerException is { } inner && !ct.IsCancellationRequested)
                disconnectError = inner;
        }
        catch (OperationCanceledException)
        {
            connectedTcs.TrySetCanceled(ct);
            helloTcs.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            disconnectError = ex;
            connectedTcs.TrySetException(ex);
            helloTcs.TrySetException(ex);
        }
        finally
        {
            if (stream is not null)
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
            if (listenSocket is not null)
                try { listenSocket.Dispose(); } catch { }
            DisposeRingReader();
            CancelPendingRequests();
            if (ownsUnixSocketFile && IsUnixSocketEndpoint(Endpoint, out string cleanupPath))
                try { if (File.Exists(cleanupPath)) File.Delete(cleanupPath); } catch { }

            Disconnected?.Invoke(disconnectError);
        }
    }

    private async Task ReaderLoopAsync(Stream stream, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            JsonObject? msg = await HorizonBridgeProtocol.ReadFrameAsync(stream, ct).ConfigureAwait(false);
            if (msg is null)
                break;

            HandleInboundMessage(msg);
        }
    }

    private async Task WriterLoopAsync(Stream stream, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Always drain control/RPC commands ahead of bounded input batches.
            if (controlOutbound.TryDequeue(out JsonObject? controlMsg))
            {
                await HorizonBridgeProtocol.WriteFrameAsync(stream, controlMsg, ct).ConfigureAwait(false);
                continue;
            }

            if (inputOutbound.Reader.TryRead(out JsonObject? inputMsg))
            {
                await HorizonBridgeProtocol.WriteFrameAsync(stream, inputMsg, ct).ConfigureAwait(false);
                continue;
            }

            Interlocked.Exchange(ref outboundSignalPending, 0);
            if (!controlOutbound.IsEmpty || inputOutbound.Reader.TryPeek(out _))
                continue;

            if (inputOutbound.Reader.Completion.IsCompleted)
                break;

            await outboundSignal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void HandleInboundMessage(JsonObject msg)
    {
        string? type = HorizonBridgeProtocol.TryGetString(msg, "type");
        if (string.IsNullOrWhiteSpace(type))
            return;

        switch (type)
        {
            case "hello":
                HandleHello(msg);
                break;
            case "frame_ready":
                HandleFrameReady(msg);
                break;
            case "state":
                HandleState(msg);
                break;
            case "log":
                HandleLog(msg);
                break;
            case "error":
                HandleError(msg);
                break;
            case "ping":
                SendMessage(HorizonBridgeProtocol.CreatePong(HorizonBridgeProtocol.TryGetInt64(msg, "id")));
                break;
            case "pong":
                break;
            case "reload_result":
                ReloadCompleted?.Invoke(HorizonBridgeJsonParsers.ParseReloadResult(msg));
                break;
            case "hot_reload_applied":
                HotReloadApplied?.Invoke(new HorizonHotReloadAppliedEvent(
                    HorizonBridgeProtocol.ReadStringArray(msg, "updatedTypes"),
                    HorizonBridgeProtocol.TryGetDouble(msg, "elapsedMs") ?? 0.0));
                break;
            case "selection_changed":
                SelectionChanged?.Invoke(HorizonBridgeJsonParsers.ParseSelectionChanged(msg));
                break;
            case "debug_state":
                DebugStateChanged?.Invoke(HorizonBridgeJsonParsers.ParseDebugState(msg));
                break;
        }

        long? requestId = HorizonBridgeProtocol.TryGetInt64(msg, "requestId");
        if (requestId is { } rid && pendingRequests.TryRemove(rid, out TaskCompletionSource<JsonObject>? waiter))
            waiter.TrySetResult(msg);

        MessageReceived?.Invoke(type, msg);
    }

    private void HandleHello(JsonObject msg)
    {
        int version = HorizonBridgeProtocol.TryGetInt32(msg, "protocolVersion") ?? 0;
        bool accepted = version == HorizonBridgeProtocol.PROTOCOL_VERSION;
        peerExternalMemoryKind = HorizonBridgeProtocol.ParseExternalMemoryKind(HorizonBridgeProtocol.TryGetString(msg, "externalMemoryKind"));
        bool peerHdr = HorizonBridgeProtocol.TryGetBool(msg, "hdr", false);

        bool allowVulkan = supportsExternalMemoryImport
            && peerExternalMemoryKind != ExternalMemoryTransportKind.None
            && !string.Equals(transportPreference, "shared_memory", StringComparison.OrdinalIgnoreCase);
        activeTransport = allowVulkan ? "vulkan_shared" : "shared_memory";
        activeHdr = allowVulkan && preferHdr && peerHdr;

        string debugger = HorizonBridgeProtocol.TryGetString(msg, "debugger") is { Length: > 0 } dbg ? dbg : "none";

        var info = new HorizonBridgeHelloInfo(
            HorizonBridgeProtocol.TryGetInt32(msg, "pid") ?? 0,
            HorizonBridgeProtocol.TryGetString(msg, "processName") ?? HorizonBridgeProtocol.TryGetString(msg, "projectName") ?? string.Empty,
            HorizonBridgeProtocol.TryGetString(msg, "sceneName") ?? string.Empty,
            HorizonBridgeProtocol.TryGetInt32(msg, "width") ?? 0,
            HorizonBridgeProtocol.TryGetInt32(msg, "height") ?? 0,
            version,
            peerExternalMemoryKind,
            peerHdr,
            activeTransport,
            debugger);

        SendMessage(HorizonBridgeProtocol.CreateHelloAck(
            accepted,
            initialWidth,
            initialHeight,
            initialScale,
            transport: activeTransport,
            hdr: activeHdr));
        if (accepted)
        {
            helloTcs.TrySetResult(info);
            HelloReceived?.Invoke(info);
        }
        else
        {
            helloTcs.TrySetException(new InvalidOperationException(
                $"Unsupported Horizon bridge protocol version {version}; expected {HorizonBridgeProtocol.PROTOCOL_VERSION}."));
        }
    }

    private void HandleFrameReady(JsonObject msg)
    {
        double frameTimeMs = HorizonBridgeProtocol.TryGetDouble(msg, "frameTimeMs") ?? 0.0;
        double fps = HorizonBridgeProtocol.TryGetDouble(msg, "fps") ?? 0.0;
        long seq = HorizonBridgeProtocol.TryGetInt64(msg, "seq") ?? 0;
        string? transport = HorizonBridgeProtocol.TryGetString(msg, "transport");

        if (string.Equals(transport, "vulkan_shared", StringComparison.OrdinalIgnoreCase)
            && HorizonBridgeProtocol.TryDeserializeExternalHandle(msg["externalHandle"] as JsonObject, out ExternalTextureHandle extHandle))
        {
            activeTransport = "vulkan_shared";
            activeHdr = extHandle.Format == PixelFormat.Rgba16F;
            ExternalFrameReady?.Invoke(new HorizonExternalFrameReadyData(extHandle, frameTimeMs, fps, seq));
            return;
        }

        string? mappingName = HorizonBridgeProtocol.TryGetString(msg, "mappingName");
        if (string.IsNullOrWhiteSpace(mappingName))
            return;

        activeTransport = "shared_memory";
        activeHdr = false;
        long generation = HorizonBridgeProtocol.TryGetInt64(msg, "generation") ?? 0;
        int slot = HorizonBridgeProtocol.TryGetInt32(msg, "slot") ?? 0;
        int width = HorizonBridgeProtocol.TryGetInt32(msg, "width") ?? 0;
        int height = HorizonBridgeProtocol.TryGetInt32(msg, "height") ?? 0;

        if (width <= 0 || height <= 0)
            return;

        EnsureRingReader(mappingName, generation);
        if (ringReader is null)
            return;

        int requiredBytes = width * height * 4;
        if (frameScratch.Length < requiredBytes)
            frameScratch = new byte[requiredBytes];

        Span<byte> dst = frameScratch.AsSpan(0, requiredBytes);
        if (!ringReader.TryReadSlot(slot, seq, dst, out PreviewFrameMetadata meta))
            return;

        int readWidth = meta.Width > 0 ? meta.Width : width;
        int readHeight = meta.Height > 0 ? meta.Height : height;
        int actualBytes = readWidth * readHeight * 4;
        if (actualBytes <= 0 || actualBytes > frameScratch.Length)
            return;

        FrameReady?.Invoke(new HorizonFrameReadyData(
            readWidth,
            readHeight,
            frameScratch.AsMemory(0, actualBytes),
            frameTimeMs,
            fps,
            meta.Sequence));
    }

    private void HandleState(JsonObject msg)
    {
        bool paused = HorizonBridgeProtocol.TryGetBool(msg, "paused", false);
        float timeScale = HorizonBridgeProtocol.TryGetSingle(msg, "timeScale") ?? 1.0f;
        string sceneName = HorizonBridgeProtocol.TryGetString(msg, "sceneName") ?? string.Empty;
        bool muted = HorizonBridgeProtocol.TryGetBool(msg, "muted", false);
        StateReceived?.Invoke(new HorizonBridgeStateInfo(paused, timeScale, sceneName, muted));
    }

    private void HandleLog(JsonObject msg)
    {
        string level = HorizonBridgeProtocol.TryGetString(msg, "level") ?? "info";
        string message = HorizonBridgeProtocol.TryGetString(msg, "message") ?? string.Empty;
        LogReceived?.Invoke(level, message);
    }

    private void HandleError(JsonObject msg)
    {
        string message = HorizonBridgeProtocol.TryGetString(msg, "message") ?? "Game process error.";
        string? stack = HorizonBridgeProtocol.TryGetString(msg, "stack");
        ErrorReceived?.Invoke(message, stack);
    }

    private void EnsureRingReader(string mappingName, long generation)
    {
        if (ringReader is not null &&
            activeGeneration == generation &&
            string.Equals(activeMappingName, mappingName, StringComparison.Ordinal))
            return;

        DisposeRingReader();
        try
        {
            ringReader = PreviewFrameRingReader.Open(mappingName);
            activeMappingName = mappingName;
            activeGeneration = generation;
        }
        catch
        {
            ringReader = null;
            activeMappingName = null;
            activeGeneration = -1;
        }
    }

    private void DisposeRingReader()
    {
        ringReader?.Dispose();
        ringReader = null;
        activeMappingName = null;
        activeGeneration = -1;
    }

    internal static bool IsUnixSocketEndpoint(string endpoint, out string socketPath) =>
        Hex.Core.Projects.PipeEndpointHelper.IsUnixSocketEndpoint(endpoint, out socketPath);

    internal static string NormalizePipeName(string endpoint) =>
        Hex.Core.Projects.PipeEndpointHelper.NormalizePipeName(endpoint);

    private void CancelPendingRequests()
    {
        foreach (KeyValuePair<long, TaskCompletionSource<JsonObject>> pair in pendingRequests)
        {
            if (pendingRequests.TryRemove(pair.Key, out TaskCompletionSource<JsonObject>? waiter))
                waiter.TrySetCanceled();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        inputOutbound.Writer.TryComplete();
        try { cts.Cancel(); } catch { }
        CancelPendingRequests();

        Task? runningServerTask = serverTask;
        if (runningServerTask is null || runningServerTask.IsCompleted)
        {
            CleanupNativeResources();
            return;
        }

        _ = runningServerTask.ContinueWith(
            static (_, state) => ((HorizonBridgeServer)state!).CleanupNativeResources(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CleanupNativeResources()
    {
        DisposeRingReader();
        try { outboundSignal.Dispose(); } catch { }
        try { cts.Dispose(); } catch { }
    }
}
