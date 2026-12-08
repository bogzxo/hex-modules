using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

using Hex.Core;

using Horizon.Content;
using Horizon.Engine;
using Horizon.Graphics;
using Horizon.Input;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

using InputKey = Horizon.Input.Key;
using InputKeyModifiers = Horizon.Input.KeyModifiers;
using InputMouseButton = Horizon.Input.MouseButton;

namespace Hex.Dawn;

internal enum HorizonGizmoMode
{
    Off,
    Move,
    Rotate,
    Scale,
    Rect
}

internal enum HorizonGizmoHandle
{
    None,
    Center,
    AxisX,
    AxisY,
    AxisZ,
    RotateRing,
    RotatePitch,
    RotateRoll,
    ScaleX,
    ScaleY,
    ScaleZ,
    ScaleUniform,
    RectNW,
    RectNE,
    RectSW,
    RectSE,
    RectN,
    RectS,
    RectE,
    RectW
}

/// <summary>
/// Docked Horizon game preview viewport panel (explicit <see cref="Arrange"/> layout across toolbar,
/// hierarchy, inspector, tools drawer, and <see cref="HorizonViewportSurface"/>).
/// Imports external Vulkan handles or uploads CPU RGBA8 frames strictly on the render thread during
/// <see cref="WindowManager.Exclusive"/> and forwards pointer, wheel, and raw keyboard input to the child game.
/// </summary>
internal sealed class HorizonViewportView : Panel, IDisposable
{
    public const string ASPECT_FREE = "Free";
    public const string ASPECT_16_9 = "16:9";
    public const string ASPECT_21_9 = "21:9";
    public const string ASPECT_4_3 = "4:3";
    public const string ASPECT_9_16 = "9:16";

    public const string GIZMO_OFF = "Off";
    public const string GIZMO_MOVE = "Move";
    public const string GIZMO_ROTATE = "Rotate";
    public const string GIZMO_SCALE = "Scale";
    public const string GIZMO_RECT = "Rect";

    private static readonly string[] TimeScaleChoices = ["0.1x", "0.25x", "0.5x", "1x", "2x"];
    private static readonly float[] TimeScaleValues = [0.1f, 0.25f, 0.5f, 1.0f, 2.0f];
    private static readonly string[] AspectChoices = [ASPECT_FREE, ASPECT_16_9, ASPECT_21_9, ASPECT_4_3, ASPECT_9_16];
    private static readonly string[] GizmoChoices = [GIZMO_OFF, GIZMO_MOVE, GIZMO_ROTATE, GIZMO_SCALE, GIZMO_RECT];
    private static readonly float[] GridSnapSteps = [0.0f, 8.0f, 16.0f, 32.0f, 64.0f];

    private const float TOOLBAR_HEIGHT = 34.0f;
    private const float RESIZE_DEBOUNCE_SECONDS = 0.05f;
    private const int FREE_AFTER_FRAMES = 4;

    public const string PANE_HIERARCHY = "hierarchy";
    public const string PANE_INSPECTOR = "inspector";
    public const string PANE_TOOLS = "tools";
    public const string PANE_ASSETS = "assets";

    public static string DefaultDockLayoutPath => Path.Combine(HexData.Root, "layouts", "horizon_preview_dock.json");

    private readonly HorizonSessionHost host;
    private readonly Func<string, string> said;
    private readonly Action wakeUi;
    private readonly Action requestRedraw;
    private readonly Action requestExclusive;
    private readonly Action onPlayPressed;
    private readonly Action onPopOutPressed;
    private readonly Action onReloadPressed;
    private readonly Action? onHotReloadCSharpPressed;
    private readonly Action onSaveScenePressed;

    private readonly ViewportToolbar toolbar;
    private readonly Button playStopButton;
    private readonly Button pauseResumeButton;
    private readonly Button stepButton;
    private readonly Dropdown timeScaleDropdown;
    private readonly Dropdown aspectDropdown;
    private readonly Dropdown gizmoDropdown;
    private readonly Button saveSceneButton;
    private readonly Button sceneSwitcherButton;
    private readonly Button sceneCameraButton;
    private readonly Button undoButton;
    private readonly Button redoButton;
    private readonly Button gridSnapButton;
    private readonly Func<string?> workspaceRootGetter;
    private readonly Action<Menu, Vector2> showContextMenuAction;
    private readonly Action<string>? notifyStatusAction;
    private System.Text.Json.Nodes.JsonObject? lastEditSnapshot;
    private bool sceneDirty;
    private bool sceneCameraActive;
    private double sceneCameraWorldX;
    private double sceneCameraWorldY;
    private double sceneCameraZoom = 1.0;
    private int gridSnapStepIndex;
    private readonly Button attachButton;
    private readonly Button muteButton;
    private readonly Button reloadAssetsButton;
    private readonly Button hotReloadCSharpButton;
    private readonly Button popOutButton;
    private readonly Button hierarchyToggleBtn;
    private readonly Button inspectorToggleBtn;
    private readonly Button toolsToggleBtn;
    private readonly Button assetsToggleBtn;
    private readonly Button layoutOutlinesBtn;
    private readonly Button physicsOutlinesBtn;
    private readonly Button perfOverlayBtn;
    private readonly Label statusLabel;
    private readonly DockWorkspace dockWorkspace;
    private readonly HorizonUndoStack undoStack;
    private readonly HorizonHierarchyPanel hierarchyPanel;
    private readonly HorizonViewportSurface surface;
    private readonly HorizonInspectorPanel inspectorPanel;
    private readonly HorizonToolsPanel toolsPanel;
    private readonly HorizonAssetsPanel assetsPanel;
    private readonly IDawnExternalDockHost? externalDockHost;
    private readonly string? dockLayoutPath;
    private bool suppressDockPersist;
    private bool gridSnapEnabled;
    private float gridSize = 16.0f;
    private float angleSnapDegrees = 15.0f;

    private readonly Lock uploadLock = new();
    private readonly List<(Texture Texture, int Frames)> retiredTextures = [];
    private readonly Dictionary<(long Generation, nint Handle), Texture> externalCache = [];

    private byte[]? stagingPixels;
    private int stagingWidth;
    private int stagingHeight;
    private byte[]? pendingUploadPixels;
    private byte[]? renderScratchPixels;
    private int pendingUploadWidth;
    private int pendingUploadHeight;
    private bool hasPendingUpload;
    private int copiedGeneration;

    private long seenExternalGeneration;
    private ExternalTextureHandle pendingExternalHandle;
    private bool hasPendingExternalImport;
    private bool pendingClearExternalCache;
    private int consecutiveExternalImportFailures;
    private volatile bool activeTextureIsExternal;
    private bool loggedExternalImportFailure;
    private volatile bool chromeNeedsRefresh;

    private HorizonGizmoMode gizmoMode = HorizonGizmoMode.Off;
    private long selectedEntityId;
    private HorizonGizmoStateResult? latestGizmoState;
    private HorizonGizmoStateResult? pendingGizmoState;
    private HorizonPickEntityResult? pendingPickResult;
    private HorizonSelectionChangedEvent? pendingExternalSelection;
    private float gizmoPollTimer;
    private int gizmoRequestInFlight;
    private readonly Lock gizmoDispatchLock = new();
    private readonly ConcurrentQueue<Action> pendingUiActions = new();
    private int gizmoApplyInFlight;
    private int sessionEpoch;
    private int cachedAlivePid;
    private volatile bool cachedPidAlive;
    private long lastPidCheckTicks;
    private int pidCheckInFlight;
    private (HorizonBridgeServer Bridge, long EntityId, int Epoch, float? Wx, float? Wy, float? Wz, float? Yaw, float? Pitch, float? Roll, float? Sx, float? Sy, float? Sz, long TransformId, Quaternion ParentRot)? pendingGizmoApply;

    private Texture? activeTexture;
    private float? selectedAspect;
    private int lastSentWidth;
    private int lastSentHeight;
    private float lastSentScale = 1.0f;
    private int pendingResizeW;
    private int pendingResizeH;
    private float pendingResizeScale = 1.0f;
    private float resizeDebounceTimer = -1.0f;
    private bool disposed;

    /// <summary>Latest raw RGBA8 frame copy (<c>Pixels</c>, <c>Width</c>, <c>Height</c>) if available from shared memory.</summary>
    public bool TryCopyCachedFramePixels(out byte[] pixels, out int width, out int height)
    {
        lock (uploadLock)
        {
            if (activeTextureIsExternal || string.Equals(host.ActiveTransport, "vulkan_shared", StringComparison.OrdinalIgnoreCase))
            {
                pixels = [];
                width = 0;
                height = 0;
                return false;
            }

            int w = stagingWidth;
            int h = stagingHeight;
            int bytes = w * h * 4;
            if (stagingPixels is { Length: > 0 } && w > 0 && h > 0 && stagingPixels.Length >= bytes)
            {
                pixels = new byte[bytes];
                Buffer.BlockCopy(stagingPixels, 0, pixels, 0, bytes);
                width = w;
                height = h;
                return true;
            }
        }
        pixels = [];
        width = 0;
        height = 0;
        return false;
    }

    public DockWorkspace DockWorkspace => dockWorkspace;
    public HorizonUndoStack UndoStack => undoStack;
    public HorizonViewportSurface Surface => surface;
    public HorizonHierarchyPanel HierarchyPanel => hierarchyPanel;
    public HorizonInspectorPanel InspectorPanel => inspectorPanel;
    public HorizonToolsPanel ToolsPanel => toolsPanel;
    public HorizonAssetsPanel AssetsPanel => assetsPanel;
    public bool HierarchyVisible => dockWorkspace.IsPaneVisible(PANE_HIERARCHY);
    public bool InspectorVisible => dockWorkspace.IsPaneVisible(PANE_INSPECTOR);
    public bool ToolsVisible => dockWorkspace.IsPaneVisible(PANE_TOOLS);
    public bool AssetsVisible => dockWorkspace.IsPaneVisible(PANE_ASSETS);
    public bool GridSnapEnabled
    {
        get => gridSnapEnabled;
        set
        {
            gridSnapEnabled = value;
            gridSnapButton.Selected = value;
            gridSnapButton.Tone = value ? UITone.Accent : UITone.Neutral;
            surface.OnTextureUpdated();
            requestRedraw();
        }
    }
    public bool HasExternalDockedPanes =>
        dockWorkspace.GetExternalZone(PANE_HIERARCHY) is not null
        || dockWorkspace.GetExternalZone(PANE_INSPECTOR) is not null
        || dockWorkspace.GetExternalZone(PANE_TOOLS) is not null
        || dockWorkspace.GetExternalZone(PANE_ASSETS) is not null;

    public event Action<long, string, string>? EntityPicked;

    public HorizonViewportView(
        HorizonSessionHost host,
        Func<string, string> said,
        Action wakeUi,
        Action requestRedraw,
        Action requestExclusive,
        Action onPlayPressed,
        Action onPopOutPressed,
        Action onReloadPressed,
        Action onSaveScenePressed,
        Action<Menu, Vector2> showContextMenu,
        bool showGizmosDefault = false,
        Action? onHotReloadCSharpPressed = null,
        string? dockLayoutPath = null,
        bool loadSavedDockLayout = true,
        IDawnExternalDockHost? externalDockHost = null,
        Func<string?>? workspaceRootProvider = null,
        Action<string>? onOpenFile = null,
        Action<string>? notifyStatus = null)
    {
        this.host = host;
        this.said = said;
        this.wakeUi = wakeUi;
        this.requestRedraw = requestRedraw;
        this.requestExclusive = requestExclusive;
        this.onPlayPressed = onPlayPressed;
        this.onPopOutPressed = onPopOutPressed;
        this.onReloadPressed = onReloadPressed;
        this.onHotReloadCSharpPressed = onHotReloadCSharpPressed;
        this.onSaveScenePressed = onSaveScenePressed;
        this.externalDockHost = externalDockHost;
        this.dockLayoutPath = dockLayoutPath;
        gizmoMode = showGizmosDefault ? HorizonGizmoMode.Move : HorizonGizmoMode.Off;

        Fill = UIFill.Both;
        Clip = true;
        Visible = false;

        toolbar = Add(new ViewportToolbar
        {
            Size = new Vector2(0.0f, TOOLBAR_HEIGHT),
            Padding = new UIEdges(8.0f, 4.0f, 8.0f, 4.0f)
        });

        playStopButton = toolbar.Add(new Button
        {
            Label = "Play",
            Icon = "play",
            Style = "button_flat",
            Tone = UITone.Success,
            Tinted = true,
            Animated = false,
            Tooltip = said("horizon.play"),
            Size = new Vector2(68.0f, 26.0f),
            OnPressed = OnPlayOrStopClicked
        });

        pauseResumeButton = toolbar.Add(new Button
        {
            Icon = "debug-pause",
            Style = "button_flat",
            Tone = UITone.Warning,
            Animated = false,
            Tooltip = $"{said("horizon.pause")} (F8)",
            Size = new Vector2(28.0f, 26.0f),
            OnPressed = () => host.TogglePause()
        });

        stepButton = toolbar.Add(new Button
        {
            Icon = "debug-step-over",
            Style = "button_flat",
            Tone = UITone.Info,
            Animated = false,
            Tooltip = $"{said("horizon.step")} (F9)",
            Size = new Vector2(28.0f, 26.0f),
            OnPressed = () => host.StepFrame()
        });

        timeScaleDropdown = toolbar.Add(new Dropdown(TimeScaleChoices)
        {
            Index = 3, // "1x"
            Tooltip = "Simulation time scale",
            Size = new Vector2(64.0f, 26.0f),
            OnChanged = OnTimeScaleSelected
        });

        muteButton = toolbar.Add(new Button
        {
            Icon = "unmute",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = said("horizon.mute"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () => host.SetMuted(!host.Muted)
        });

        toolbar.Add(new ToolbarDivider());

        aspectDropdown = toolbar.Add(new Dropdown(AspectChoices)
        {
            Index = 0, // "Free"
            Tooltip = "Viewport aspect ratio",
            Size = new Vector2(72.0f, 26.0f),
            OnChanged = OnAspectSelected
        });

        gizmoDropdown = toolbar.Add(new Dropdown(GizmoChoices)
        {
            Index = showGizmosDefault ? 1 : 0,
            Tooltip = "Gizmo & picking mode (Off = Play Mode, Q/W/E/R/T)",
            Size = new Vector2(78.0f, 26.0f),
            OnChanged = OnGizmoModeSelected
        });

        sceneCameraButton = toolbar.Add(new Button
        {
            Icon = "compass",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = "Toggle Detached 2D Scene Camera (Pan: Middle/Space+Drag, Zoom: Wheel, Frame: F)",
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = ToggleSceneCamera
        });

        popOutButton = toolbar.Add(new Button
        {
            Icon = "link-external",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = said("horizon.pop_out"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () => this.onPopOutPressed()
        });

        toolbar.Add(new ToolbarDivider());

        hotReloadCSharpButton = toolbar.Add(new Button
        {
            Icon = "flame",
            Label = "Reload",
            Style = "button_flat",
            Tone = UITone.Warning,
            Tinted = true,
            Animated = false,
            Tooltip = "C# Hot Reload (Alt+F10)",
            Size = new Vector2(76.0f, 26.0f),
            OnPressed = () => (this.onHotReloadCSharpPressed ?? this.onReloadPressed)()
        });

        reloadAssetsButton = toolbar.Add(new Button
        {
            Icon = "refresh",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = $"{said("horizon.reload_now")} (Ctrl+Alt+R)",
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () => this.onReloadPressed()
        });

        attachButton = toolbar.Add(new Button
        {
            Icon = "plug",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = said("horizon.attach"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () =>
            {
                if (!host.DetachedByHotReload)
                    host.AttachDebugger();
            }
        });

        saveSceneButton = toolbar.Add(new Button
        {
            Icon = "save",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = said("horizon.save_scene"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () => this.onSaveScenePressed()
        });

        sceneSwitcherButton = toolbar.Add(new Button
        {
            Icon = "files",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = "Scenes & Edit/Play Snapshots",
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = ShowSceneSwitcherMenu
        });

        undoButton = toolbar.Add(new Button
        {
            Icon = "discard",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = "Undo scene edit (Ctrl+Z)",
            Size = new Vector2(26.0f, 26.0f),
            Enabled = false,
            OnPressed = () => _ = undoStack?.UndoAsync()
        });

        redoButton = toolbar.Add(new Button
        {
            Icon = "redo",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = "Redo scene edit (Ctrl+Y)",
            Size = new Vector2(26.0f, 26.0f),
            Enabled = false,
            OnPressed = () => _ = undoStack?.RedoAsync()
        });

        gridSnapButton = toolbar.Add(new Button
        {
            Icon = "symbol-ruler",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = "Cycle 2D Grid & Snap (Off / 8u / 16u / 32u / 64u)",
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = CycleGridSnap
        });

        toolbar.Add(new ToolbarDivider());

        hierarchyToggleBtn = toolbar.Add(new Button
        {
            Icon = "list-tree",
            Style = "button_flat",
            Tone = UITone.Accent,
            Animated = false,
            Tooltip = said("horizon.hierarchy"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = ToggleHierarchy
        });

        inspectorToggleBtn = toolbar.Add(new Button
        {
            Icon = "settings",
            Style = "button_flat",
            Tone = UITone.Accent,
            Animated = false,
            Tooltip = said("horizon.inspector"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = ToggleInspector
        });

        toolsToggleBtn = toolbar.Add(new Button
        {
            Icon = "debug-console",
            Style = "button_flat",
            Tone = UITone.Accent,
            Animated = false,
            Tooltip = said("horizon.tools"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = ToggleTools
        });

        assetsToggleBtn = toolbar.Add(new Button
        {
            Icon = "folder-library",
            Style = "button_flat",
            Tone = UITone.Accent,
            Animated = false,
            Tooltip = "Project Assets Browser",
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = ToggleAssets
        });

        toolbar.Add(new ToolbarDivider(17.0f));

        layoutOutlinesBtn = toolbar.Add(new Button
        {
            Icon = "layout",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = said("horizon.layout_outlines"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () => ToggleOverlay("layout_outlines")
        });

        physicsOutlinesBtn = toolbar.Add(new Button
        {
            Icon = "layers",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = said("horizon.physics_outlines"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () => ToggleOverlay("physics_outlines")
        });

        perfOverlayBtn = toolbar.Add(new Button
        {
            Icon = "dashboard",
            Style = "button_flat",
            Tone = UITone.Neutral,
            Animated = false,
            Tooltip = said("horizon.perf_overlay"),
            Size = new Vector2(26.0f, 26.0f),
            OnPressed = () => ToggleOverlay("performance_overlay")
        });

        statusLabel = toolbar.Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.13f,
            Dim = true,
            Text = said("horizon.status_stopped"),
            Size = new Vector2(0.0f, 26.0f)
        });

        toolbar.Configure(statusLabel, FormatToolbarStatusText, [timeScaleDropdown, aspectDropdown]);

        Func<string?> resolvedRoot = workspaceRootProvider ?? new Func<string?>(() => null);
        workspaceRootGetter = resolvedRoot;
        showContextMenuAction = showContextMenu;
        notifyStatusAction = notifyStatus;

        undoStack = new HorizonUndoStack(EnqueueUi);
        hierarchyPanel = new HorizonHierarchyPanel(host, said, wakeUi, showContextMenu, undoStack, resolvedRoot, notifyStatus)
        {
            Fill = UIFill.Both,
            Size = Vector2.Zero
        };
        hierarchyPanel.SceneModified += MarkSceneDirty;
        surface = new HorizonViewportSurface(this, said)
        {
            Fill = UIFill.Both,
            MinSize = new Vector2(240.0f, 140.0f)
        };
        inspectorPanel = new HorizonInspectorPanel(
            host,
            said,
            wakeUi,
            err => InspectorError?.Invoke(err),
            undoStack,
            id => hierarchyPanel.FindNodeById(id),
            showContextMenu,
            onStructureChanged: () => hierarchyPanel.RefreshNow())
        {
            Fill = UIFill.Both,
            Size = Vector2.Zero
        };
        inspectorPanel.SceneModified += MarkSceneDirty;
        toolsPanel = new HorizonToolsPanel(host, said, wakeUi, onOpenFile)
        {
            Fill = UIFill.Both,
            Size = Vector2.Zero
        };
        assetsPanel = new HorizonAssetsPanel(
            host,
            resolvedRoot,
            () => hierarchyPanel.ActiveSceneOrSelectedEntityId,
            wakeUi,
            showContextMenu,
            onOpenFile,
            notifyStatus,
            onSceneMutated: () => { MarkSceneDirty(); hierarchyPanel.RefreshNow(); })
        {
            Fill = UIFill.Both,
            Size = Vector2.Zero
        };

        undoStack.Changed += () =>
        {
            undoButton.Enabled = undoStack.CanUndo;
            redoButton.Enabled = undoStack.CanRedo;
            undoButton.Tooltip = undoStack.CanUndo ? $"Undo {undoStack.UndoLabel} (Ctrl+Z)" : "Undo (Ctrl+Z)";
            redoButton.Tooltip = undoStack.CanRedo ? $"Redo {undoStack.RedoLabel} (Ctrl+Y)" : "Redo (Ctrl+Y)";
            wakeUi();
        };

        dockWorkspace = Add(new DockWorkspace
        {
            Fill = UIFill.Both,
            CenterContent = surface,
            DragOverlayHost = externalDockHost?.OverlayRoot
        });
        if (externalDockHost is not null)
        {
            IReadOnlyList<DockZoneHost> zones = externalDockHost.Zones;
            for (int i = 0; i < zones.Count; i++)
                dockWorkspace.AttachZone(zones[i]);
        }
        dockWorkspace.OnPaneVisibilityChanged = (id, visible) =>
        {
            SyncPaneContentVisibility(id, visible);
            UpdateWorkspaceToggleButtons();
            PersistDockLayout();
            requestRedraw();
        };
        dockWorkspace.OnLayoutChanged = _ =>
        {
            SyncAllPaneContentVisibility();
            UpdateWorkspaceToggleButtons();
            PersistDockLayout();
            requestRedraw();
        };

        suppressDockPersist = true;
        try
        {
            var hierarchyPane = new DockPane(PANE_HIERARCHY, LocalizeOrFallback("horizon.hierarchy", "Hierarchy"), hierarchyPanel)
            {
                Icon = "list-tree",
                DefaultSide = DockSide.Left,
                DefaultRatio = 0.21f,
                MinSize = new Vector2(170.0f, 110.0f),
                DefaultVisible = false
            };
            hierarchyPanel.AttachDockPane(hierarchyPane);
            dockWorkspace.RegisterPane(hierarchyPane);

            var inspectorPane = new DockPane(PANE_INSPECTOR, LocalizeOrFallback("horizon.inspector", "Inspector"), inspectorPanel)
            {
                Icon = "settings",
                DefaultSide = DockSide.Right,
                DefaultRatio = 0.24f,
                MinSize = new Vector2(190.0f, 110.0f),
                DefaultVisible = false
            };
            inspectorPanel.AttachDockPane(inspectorPane);
            dockWorkspace.RegisterPane(inspectorPane);

            dockWorkspace.RegisterPane(new DockPane(PANE_TOOLS, LocalizeOrFallback("horizon.tools", "Tools"), toolsPanel)
            {
                Icon = "debug-console",
                DefaultSide = DockSide.Bottom,
                DefaultRatio = 0.26f,
                MinSize = new Vector2(220.0f, 110.0f),
                DefaultVisible = false
            });

            var assetsPane = new DockPane(PANE_ASSETS, LocalizeOrFallback("horizon.assets", "Assets"), assetsPanel)
            {
                Icon = "folder-library",
                DefaultSide = DockSide.Bottom,
                DefaultRatio = 0.26f,
                // Room for the search row, the filter chips and three whole rows, so the list's fade has a row to work over
                MinSize = new Vector2(220.0f, 150.0f),
                DefaultVisible = false
            };
            assetsPanel.AttachDockPane(assetsPane);
            dockWorkspace.RegisterPane(assetsPane);

            if (loadSavedDockLayout
                && !string.IsNullOrWhiteSpace(this.dockLayoutPath)
                && DockLayoutSerializer.LoadFromFile(this.dockLayoutPath) is { } savedLayout)
            {
                dockWorkspace.ApplyLayout(savedLayout);
            }

            SyncAllPaneContentVisibility();
            UpdateWorkspaceToggleButtons();
        }
        finally
        {
            suppressDockPersist = false;
        }

        hierarchyPanel.SelectionChanged += (id, name, type) =>
        {
            selectedEntityId = id;
            gizmoPollTimer = 0.0f;
            if (!InspectorVisible)
                dockWorkspace.SetPaneVisible(PANE_INSPECTOR, true);
            inspectorPanel.SelectRoot(id, name, type);
            if (id > 0)
                _ = host.SelectObjectAsync(id);
        };

        toolsPanel.ResourceSelected += (id, name, type) =>
        {
            if (!InspectorVisible)
                dockWorkspace.SetPaneVisible(PANE_INSPECTOR, true);
            inspectorPanel.SelectRoot(id, name, type);
        };

        host.SelectionChanged += OnHostSelectionChanged;
        host.DebugStateChanged += OnHostDebugStateChanged;

        RefreshChrome();
    }

    private string LocalizeOrFallback(string key, string fallback)
    {
        string value = said(key);
        return string.IsNullOrWhiteSpace(value)
            || string.Equals(value, key, StringComparison.Ordinal)
            || value.StartsWith('@')
            ? fallback
            : value;
    }

    protected override Vector2 Measure(UISkin skin)
    {
        Vector2 dockMin = dockWorkspace.DesiredSize;
        float minW = MathF.Max(toolbar.DesiredSize.X, MathF.Max(dockMin.X, 240.0f));
        return new Vector2(minW, TOOLBAR_HEIGHT + MathF.Max(dockMin.Y, 140.0f)) + Padding.Total;
    }

    protected override void Arrange(UIRect content)
    {
        float toolbarH = MathF.Min(TOOLBAR_HEIGHT, content.Height);
        var toolbarRect = new UIRect(new Vector2(content.Min.X, content.Max.Y - toolbarH), content.Max);
        toolbar.ArrangeTree(toolbarRect);

        var dockRect = new UIRect(content.Min, new Vector2(content.Max.X, toolbarRect.Min.Y));
        dockWorkspace.ArrangeTree(dockRect);
    }

    internal void EnqueueUi(Action action)
    {
        if (disposed)
            return;
        pendingUiActions.Enqueue(action);
        wakeUi();
    }

    internal void DrainUiActions()
    {
        while (pendingUiActions.TryDequeue(out Action? action))
            action();
        hierarchyPanel.DrainUiActions();
        inspectorPanel.DrainUiActions();
        assetsPanel.DrainUiActions();
    }

    public void UpdateExternalPanels(float dt)
    {
        if (disposed)
            return;

        DrainUiActions();

        if (chromeNeedsRefresh)
        {
            chromeNeedsRefresh = false;
            RefreshChrome();
        }

        if (dockWorkspace.GetExternalZone(PANE_HIERARCHY) is not null && HierarchyVisible)
            hierarchyPanel.UpdatePanel(dt);
        if (dockWorkspace.GetExternalZone(PANE_INSPECTOR) is not null && InspectorVisible)
            inspectorPanel.UpdatePanel(dt);
        if (dockWorkspace.GetExternalZone(PANE_TOOLS) is not null && ToolsVisible)
            toolsPanel.UpdatePanel(dt);
        if (dockWorkspace.GetExternalZone(PANE_ASSETS) is not null && AssetsVisible)
            assetsPanel.UpdatePanel();
    }

    public void ToggleHierarchy() => dockWorkspace.TogglePane(PANE_HIERARCHY);

    public void ToggleInspector() => dockWorkspace.TogglePane(PANE_INSPECTOR);

    public void ToggleTools() => dockWorkspace.TogglePane(PANE_TOOLS);

    public void ToggleAssets() => dockWorkspace.TogglePane(PANE_ASSETS);

    public void ResetDockLayout()
    {
        dockWorkspace.ResetLayout();
        SyncAllPaneContentVisibility();
        UpdateWorkspaceToggleButtons();
        PersistDockLayout();
        requestRedraw();
    }

    private void SyncPaneContentVisibility(string id, bool visible)
    {
        if (id == PANE_ASSETS && visible)
            assetsPanel.UpdatePanel();
    }

    private void SyncAllPaneContentVisibility()
    {
        hierarchyPanel.Visible = HierarchyVisible;
        inspectorPanel.Visible = InspectorVisible;
        toolsPanel.Visible = ToolsVisible;
        assetsPanel.Visible = AssetsVisible;
    }

    private void PersistDockLayout()
    {
        if (suppressDockPersist || disposed || string.IsNullOrWhiteSpace(dockLayoutPath))
            return;

        try
        {
            DockLayoutSerializer.SaveToFile(dockLayoutPath, dockWorkspace.CaptureLayout());
        }
        catch
        {
            // Layout persistence must never interrupt interactive docking or preview shutdown.
        }
    }

    private void UpdateWorkspaceToggleButtons()
    {
        hierarchyToggleBtn.Selected = HierarchyVisible;
        inspectorToggleBtn.Selected = InspectorVisible;
        toolsToggleBtn.Selected = ToolsVisible;
        assetsToggleBtn.Selected = AssetsVisible;
    }

    /// <summary>Updates toolbar chrome, copies newly produced RGBA frames, and flushes debounced resize/input.</summary>
    public void UpdateViewport(float dt)
    {
        if (disposed || !Visible)
            return;

        DrainUiActions();

        if (chromeNeedsRefresh)
        {
            chromeNeedsRefresh = false;
            RefreshChrome();
        }

        RefreshProcessAliveThrottled();

        if (host.State is HorizonSessionState.Running or HorizonSessionState.Paused)
        {
            if (host.TryGetLatestExternalHandle(ref seenExternalGeneration, out ExternalTextureHandle extHandle))
            {
                lock (uploadLock)
                {
                    pendingExternalHandle = extHandle;
                    hasPendingExternalImport = true;
                    stagingPixels = null;
                    stagingWidth = 0;
                    stagingHeight = 0;
                }
                requestExclusive();
            }
            else if (host.TryCopyLatestFrame(ref stagingPixels, ref copiedGeneration, out int w, out int h) && stagingPixels is not null)
            {
                int required = w * h * 4;
                lock (uploadLock)
                {
                    stagingWidth = w;
                    stagingHeight = h;
                    if (pendingUploadPixels is null || pendingUploadPixels.Length < required)
                        pendingUploadPixels = new byte[required];
                    Buffer.BlockCopy(stagingPixels, 0, pendingUploadPixels, 0, required);
                    pendingUploadWidth = w;
                    pendingUploadHeight = h;
                    hasPendingUpload = true;
                }
                requestExclusive();
            }
        }

        if (Volatile.Read(ref pendingPickResult) is { } pick)
        {
            pendingPickResult = null;
            if (pick.Found && pick.Id > 0)
            {
                selectedEntityId = pick.Id;
                gizmoPollTimer = 0.0f;
                hierarchyPanel.SelectFromExternal(pick.Id);
                EntityPicked?.Invoke(pick.Id, pick.Name, pick.EntityType);
                if (!InspectorVisible)
                    dockWorkspace.SetPaneVisible(PANE_INSPECTOR, true);
                inspectorPanel.SelectRoot(pick.Id, pick.Name, pick.EntityType);
                _ = host.SelectObjectAsync(pick.Id);
            }
        }

        if (Interlocked.Exchange(ref pendingExternalSelection, null) is { } extSel && extSel.Id > 0)
        {
            if (selectedEntityId != extSel.Id)
            {
                selectedEntityId = extSel.Id;
                gizmoPollTimer = 0.0f;
                hierarchyPanel.SelectFromExternal(extSel.Id);
                if (!InspectorVisible)
                    dockWorkspace.SetPaneVisible(PANE_INSPECTOR, true);
                inspectorPanel.SelectRoot(extSel.Id, extSel.Name, extSel.ObjectType);
            }
        }

        if (Volatile.Read(ref pendingGizmoState) is { } gz)
        {
            pendingGizmoState = null;
            latestGizmoState = gz.Found ? gz : null;
            surface.OnTextureUpdated();
            requestRedraw();
        }

        // Track debounced viewport size changes when connected to the game process
        float scale = DisplayScale();
        UIRect drawRect = FitViewportRect(surface.Bounds, selectedAspect, host.FrameWidth, host.FrameHeight, scale, out int sendW, out int sendH);
        surface.UpdateDrawRect(drawRect);

        if (host.Bridge?.IsConnected == true && sendW > 0 && sendH > 0)
        {
            if (sendW != lastSentWidth || sendH != lastSentHeight || MathF.Abs(scale - lastSentScale) > 0.01f)
            {
                if (sendW != pendingResizeW || sendH != pendingResizeH || MathF.Abs(scale - pendingResizeScale) > 0.01f)
                {
                    pendingResizeW = sendW;
                    pendingResizeH = sendH;
                    pendingResizeScale = scale;
                    resizeDebounceTimer = RESIZE_DEBOUNCE_SECONDS;
                }
            }

            if (resizeDebounceTimer >= 0.0f)
            {
                resizeDebounceTimer -= dt;
                if (resizeDebounceTimer <= 0.0f)
                {
                    resizeDebounceTimer = -1.0f;
                    lastSentWidth = pendingResizeW;
                    lastSentHeight = pendingResizeH;
                    lastSentScale = pendingResizeScale;
                    host.ResizeViewport(pendingResizeW, pendingResizeH, pendingResizeScale);
                }
            }
        }
        else
        {
            resizeDebounceTimer = -1.0f;
        }

        surface.FlushQueuedInput(host);
        surface.UpdateHoveredHandle();
        hierarchyPanel.UpdatePanel(dt);
        inspectorPanel.UpdatePanel(dt);
        toolsPanel.UpdatePanel(dt);
        assetsPanel.UpdatePanel();

        if (gizmoMode != HorizonGizmoMode.Off
            && selectedEntityId > 0
            && host.Bridge is { IsConnected: true } gzBridge
            && !surface.IsDraggingGizmo)
        {
            gizmoPollTimer -= dt;
            if (gizmoPollTimer <= 0.0f)
            {
                gizmoPollTimer = 0.1f;
                int gw = host.FrameWidth > 0 ? host.FrameWidth : Math.Max(1, sendW);
                int gh = host.FrameHeight > 0 ? host.FrameHeight : Math.Max(1, sendH);
                RequestGizmoStateAsync(gzBridge, selectedEntityId, gw, gh);
            }
        }
        else if (gizmoMode == HorizonGizmoMode.Off && latestGizmoState is not null)
        {
            latestGizmoState = null;
            surface.OnTextureUpdated();
        }
    }

    /// <summary>Refreshes button icons, enabled states, and live status readout without idle polling overhead.</summary>
    public void RefreshChrome()
    {
        HorizonSessionState current = host.State;
        if (current is HorizonSessionState.Stopped or HorizonSessionState.Crashed
            && (activeTexture is not null || hasPendingExternalImport || hasPendingUpload || externalCache.Count > 0))
        {
            ClearFrameTexturesOnly();
        }
        if (current is HorizonSessionState.Stopped or HorizonSessionState.Crashed && inspectorPanel.HasTarget)
            inspectorPanel.ClearSessionState(crashed: current == HorizonSessionState.Crashed);

        bool active = current is HorizonSessionState.Building or HorizonSessionState.Starting or HorizonSessionState.Running or HorizonSessionState.Paused;
        bool runningOrPaused = current is HorizonSessionState.Running or HorizonSessionState.Paused;
        bool paused = current == HorizonSessionState.Paused;

        playStopButton.Label = active ? "Stop" : "Play";
        playStopButton.Icon = active ? "debug-stop" : "play";
        playStopButton.Tone = active ? UITone.Danger : UITone.Success;
        playStopButton.Tinted = true;
        playStopButton.Tooltip = active ? said("horizon.stop") : said("horizon.play");

        pauseResumeButton.Enabled = runningOrPaused;
        pauseResumeButton.Icon = paused ? "debug-continue" : "debug-pause";
        pauseResumeButton.Tone = paused ? UITone.Success : UITone.Warning;
        pauseResumeButton.Tinted = paused;
        pauseResumeButton.Tooltip = $"{(paused ? said("horizon.resume") : said("horizon.pause"))} (F8)";

        stepButton.Enabled = paused;
        popOutButton.Enabled = runningOrPaused;
        popOutButton.Tone = UITone.Neutral;
        bool canAttach = runningOrPaused && host.GameProcessId > 0 && host.AttachDebuggerHandler is not null && !host.DetachedByHotReload;
        attachButton.Enabled = canAttach;
        attachButton.Tone = runningOrPaused && host.DetachedByHotReload ? UITone.Warning : UITone.Neutral;
        attachButton.Tinted = runningOrPaused && host.DetachedByHotReload;
        attachButton.Tooltip = runningOrPaused && host.DetachedByHotReload
            ? "Debugger detached by Hot Reload (Restart in Debug for breakpoints)"
            : said("horizon.attach");
        muteButton.Enabled = runningOrPaused;
        muteButton.Icon = host.Muted ? "mute" : "unmute";
        muteButton.Tone = host.Muted ? UITone.Warning : UITone.Neutral;
        muteButton.Tinted = runningOrPaused && host.Muted;
        muteButton.Tooltip = host.Muted ? said("horizon.unmute") : said("horizon.mute");
        reloadAssetsButton.Enabled = runningOrPaused;
        reloadAssetsButton.Tone = UITone.Neutral;
        hotReloadCSharpButton.Enabled = runningOrPaused && host.HotReload is not null;
        saveSceneButton.Enabled = runningOrPaused;
        saveSceneButton.Tone = runningOrPaused && sceneDirty ? UITone.Warning : UITone.Neutral;
        saveSceneButton.Tinted = runningOrPaused && sceneDirty;
        saveSceneButton.Tooltip = sceneDirty
            ? $"{said("horizon.save_scene")} * (unsaved changes)"
            : said("horizon.save_scene");

        sceneSwitcherButton.Enabled = runningOrPaused;
        sceneSwitcherButton.Tone = runningOrPaused && lastEditSnapshot is not null ? UITone.Info : UITone.Neutral;
        sceneSwitcherButton.Tinted = runningOrPaused && lastEditSnapshot is not null;

        bool sceneCamOn = runningOrPaused && sceneCameraActive;
        sceneCameraButton.Enabled = runningOrPaused;
        sceneCameraButton.Selected = sceneCamOn;
        sceneCameraButton.Tone = sceneCamOn ? UITone.Accent : UITone.Neutral;
        sceneCameraButton.Tinted = sceneCamOn;
        int zoomPct = sceneCameraZoom > 1e-4 ? (int)Math.Round(100.0 / sceneCameraZoom) : 100;
        sceneCameraButton.Tooltip = sceneCamOn
            ? $"Scene View Camera ({zoomPct}%) — Pan: Space+Drag, Zoom: Wheel, Frame: F (click to return to Game Camera)"
            : "Toggle Detached 2D Scene Camera (Pan: Space+Drag, Zoom: Wheel, Frame: F)";

        bool layoutOn = runningOrPaused && host.LayoutOutlines;
        layoutOutlinesBtn.Enabled = runningOrPaused;
        layoutOutlinesBtn.Selected = layoutOn;
        layoutOutlinesBtn.Tone = layoutOn ? UITone.Info : UITone.Neutral;
        layoutOutlinesBtn.Tinted = layoutOn;

        bool physicsOn = runningOrPaused && host.PhysicsOutlines;
        physicsOutlinesBtn.Enabled = runningOrPaused;
        physicsOutlinesBtn.Selected = physicsOn;
        physicsOutlinesBtn.Tone = physicsOn ? UITone.Info : UITone.Neutral;
        physicsOutlinesBtn.Tinted = physicsOn;

        bool perfOn = runningOrPaused && host.PerformanceOverlayDetail > 0;
        perfOverlayBtn.Enabled = runningOrPaused;
        perfOverlayBtn.Selected = perfOn;
        perfOverlayBtn.Tone = perfOn ? UITone.Info : UITone.Neutral;
        perfOverlayBtn.Tinted = perfOn;
        UpdateWorkspaceToggleButtons();

        statusLabel.Text = BuildStatusText(current);
        surface.UpdateOverlayState(current, host.CrashMessage, activeTexture is not null);
    }

    /// <summary>Must run on the render thread during <see cref="WindowManager.Exclusive"/>.</summary>
    public void ProcessRenderThreadExclusive()
    {
        if (disposed)
            return;

        using var shared = AssetScope.EnterGlobal();

        bool clearCache;
        ExternalTextureHandle importHandle = default;
        bool tryImport = false;
        int w = 0, h = 0, bytes = 0;

        lock (uploadLock)
        {
            clearCache = pendingClearExternalCache;
            pendingClearExternalCache = false;

            // Tick down deferred disposal of prior textures (in-flight swapchain frames may still reference them).
            for (int i = retiredTextures.Count - 1; i >= 0; i--)
            {
                var (tex, frames) = retiredTextures[i];
                if (frames > 0)
                {
                    retiredTextures[i] = (tex, frames - 1);
                    continue;
                }
                if (tex.IsValid)
                    tex.Dispose();
                retiredTextures.RemoveAt(i);
            }

            if (hasPendingExternalImport && pendingExternalHandle.IsValid)
            {
                importHandle = pendingExternalHandle;
                hasPendingExternalImport = false;
                tryImport = true;
            }

            if (hasPendingUpload && pendingUploadPixels is not null && pendingUploadWidth > 0 && pendingUploadHeight > 0)
            {
                w = pendingUploadWidth;
                h = pendingUploadHeight;
                bytes = w * h * 4;
                if (renderScratchPixels is null || renderScratchPixels.Length < bytes)
                    renderScratchPixels = new byte[bytes];
                Buffer.BlockCopy(pendingUploadPixels, 0, renderScratchPixels, 0, bytes);
                hasPendingUpload = false;
            }

            if (retiredTextures.Count > 0)
                requestExclusive();
        }

        if (clearCache)
            RetireAllExternalCached();

        if (tryImport)
        {
            int hostPid = host.GameProcessId;
            HorizonSessionState hostState = host.State;
            if (hostState is not (HorizonSessionState.Running or HorizonSessionState.Paused)
                || importHandle.SourceProcessId <= 0
                || (hostPid > 0 && importHandle.SourceProcessId != hostPid)
                || !IsCachedProcessAlive(importHandle.SourceProcessId))
            {
                return;
            }

            var cacheKey = (importHandle.Generation, importHandle.Handle);
            if (externalCache.TryGetValue(cacheKey, out Texture? cached) && cached.IsValid)
            {
                if (!ReferenceEquals(activeTexture, cached))
                {
                    if (!activeTextureIsExternal && activeTexture is { } prevNonExt)
                        RetireTexture(prevNonExt);
                    activeTexture = cached;
                }
                activeTextureIsExternal = true;
                consecutiveExternalImportFailures = 0;
                loggedExternalImportFailure = false;
                RetireStaleExternalCached(in importHandle);
                surface.OnTextureUpdated();
                chromeNeedsRefresh = true;
                wakeUi();
                requestRedraw();
                return;
            }

            string? importError = null;
            if (GraphicsDevice.IsAvailable
                && GraphicsDevice.Current.TryImportExternalTexture(in importHandle, out Texture? imported, out importError)
                && imported is not null)
            {
                externalCache[cacheKey] = imported;
                if (!activeTextureIsExternal && activeTexture is { } prevNonExt)
                    RetireTexture(prevNonExt);
                activeTexture = imported;
                activeTextureIsExternal = true;
                consecutiveExternalImportFailures = 0;
                loggedExternalImportFailure = false;
                RetireStaleExternalCached(in importHandle);
                surface.OnTextureUpdated();
                chromeNeedsRefresh = true;
                wakeUi();
                requestRedraw();
                return;
            }
            else
            {
                consecutiveExternalImportFailures++;
                if (importHandle.Generation > 2
                    && host.State == HorizonSessionState.Running
                    && consecutiveExternalImportFailures >= 5
                    && !loggedExternalImportFailure)
                {
                    loggedExternalImportFailure = true;
                    Horizon.Logging.Log.Warning($"[HorizonViewport] External texture import failed (gen={importHandle.Generation}, handle=0x{importHandle.Handle:X}, {importHandle.Width}x{importHandle.Height}): {importError ?? "GraphicsDevice unavailable"}");
                }
            }
        }

        if (bytes <= 0 || renderScratchPixels is null)
            return;

        RetireAllExternalCached();

        ReadOnlySpan<byte> pixelSpan = renderScratchPixels.AsSpan(0, bytes);
        if (!activeTextureIsExternal
            && activeTexture is { IsValid: true } existing
            && existing.Width == (uint)w
            && existing.Height == (uint)h
            && GraphicsDevice.IsAvailable)
        {
            var device = GraphicsDevice.Current;
            device.UploadTexels(existing, 0, 0, (uint)w, (uint)h, TexelFormat.Rgba8, pixelSpan);
            device.Transition(
                existing,
                Silk.NET.Vulkan.ImageLayout.ShaderReadOnlyOptimal,
                Silk.NET.Vulkan.PipelineStageFlags2.AllGraphicsBit | Silk.NET.Vulkan.PipelineStageFlags2.ComputeShaderBit,
                Silk.NET.Vulkan.AccessFlags2.ShaderSampledReadBit);
        }
        else
        {
            if (!activeTextureIsExternal && activeTexture is { } previousSw)
                RetireTexture(previousSw);
            activeTexture = Texture.FromPixels((uint)w, (uint)h, pixelSpan, TextureDefinition.RgbaUnsignedByte);
            activeTextureIsExternal = false;
        }

        surface.OnTextureUpdated();
        chromeNeedsRefresh = true;
        wakeUi();
        requestRedraw();
    }

    private void RetireTexture(Texture texture)
    {
        lock (uploadLock)
        {
            retiredTextures.Add((texture, FREE_AFTER_FRAMES));
            requestExclusive();
        }
    }

    private void RetireAllExternalCached()
    {
        if (externalCache.Count == 0)
            return;

        lock (uploadLock)
        {
            foreach (Texture tex in externalCache.Values)
                retiredTextures.Add((tex, FREE_AFTER_FRAMES));
            externalCache.Clear();
            requestExclusive();
        }
    }

    private void RetireStaleExternalCached(in ExternalTextureHandle current)
    {
        if (externalCache.Count == 0)
            return;

        // Keep all active ring-buffer slots matching the current resolution/format (up to 8 generations back)
        // so double/quad-buffered external textures stay cached instead of being destroyed and re-imported every frame.
        const long KEEP_GENERATIONS = 8;
        List<(long Generation, nint Handle)>? staleKeys = null;
        foreach (var kv in externalCache)
        {
            if (ReferenceEquals(kv.Value, activeTexture))
                continue;

            bool wrongSizeOrFormat = !kv.Value.IsValid
                || kv.Value.Width != current.Width
                || kv.Value.Height != current.Height;
            bool tooOld = current.Generation - kv.Key.Generation >= KEEP_GENERATIONS;
            if (wrongSizeOrFormat || tooOld)
            {
                staleKeys ??= [];
                staleKeys.Add(kv.Key);
            }
        }

        if (staleKeys is null)
            return;

        lock (uploadLock)
        {
            for (int i = 0; i < staleKeys.Count; i++)
            {
                var key = staleKeys[i];
                if (externalCache.Remove(key, out Texture? old))
                    retiredTextures.Add((old, FREE_AFTER_FRAMES));
            }
            requestExclusive();
        }
    }

    private bool IsCachedProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;
        int cachedPid = Volatile.Read(ref cachedAlivePid);
        if (cachedPid == pid)
            return cachedPidAlive;
        return host.State is HorizonSessionState.Running or HorizonSessionState.Paused
            && (host.GameProcessId == 0 || host.GameProcessId == pid);
    }

    private void RefreshProcessAliveThrottled()
    {
        int pid = host.GameProcessId;
        if (pid <= 0 || host.State is not (HorizonSessionState.Running or HorizonSessionState.Paused))
        {
            Volatile.Write(ref cachedAlivePid, 0);
            cachedPidAlive = false;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (Volatile.Read(ref cachedAlivePid) == pid && (now - lastPidCheckTicks) < Stopwatch.Frequency)
            return;

        if (Interlocked.CompareExchange(ref pidCheckInFlight, 1, 0) != 0)
            return;

        lastPidCheckTicks = now;
        _ = Task.Run(() =>
        {
            try
            {
                bool alive = CheckProcessAliveOffThread(pid);
                cachedPidAlive = alive;
                Volatile.Write(ref cachedAlivePid, pid);
            }
            finally
            {
                Interlocked.Exchange(ref pidCheckInFlight, 0);
            }
        });
    }

    private static bool CheckProcessAliveOffThread(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using Process proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    internal void ClearFrameTexturesOnly()
    {
        lock (uploadLock)
        {
            hasPendingUpload = false;
            hasPendingExternalImport = false;
            pendingExternalHandle = default;
            pendingClearExternalCache = true;
            stagingPixels = null;
            stagingWidth = 0;
            stagingHeight = 0;
            if (!activeTextureIsExternal && activeTexture is { } old)
                retiredTextures.Add((old, FREE_AFTER_FRAMES));
            activeTexture = null;
            activeTextureIsExternal = false;
            requestExclusive();
        }

        copiedGeneration = 0;
        seenExternalGeneration = 0;
        consecutiveExternalImportFailures = 0;
        loggedExternalImportFailure = false;
        surface.OnTextureUpdated();
    }

    internal void ClearTextureOnSessionEnd(bool crashed = false)
    {
        Interlocked.Increment(ref sessionEpoch);
        lock (gizmoDispatchLock)
            pendingGizmoApply = null;
        ClearFrameTexturesOnly();
        chromeNeedsRefresh = false;
        selectedEntityId = 0;
        latestGizmoState = null;
        pendingGizmoState = null;
        pendingPickResult = null;
        pendingExternalSelection = null;
        lastSentWidth = 0;
        lastSentHeight = 0;
        lastEditSnapshot = null;
        sceneDirty = false;
        sceneCameraActive = false;
        sceneCameraWorldX = 0.0;
        sceneCameraWorldY = 0.0;
        sceneCameraZoom = 1.0;
        Volatile.Write(ref cachedAlivePid, 0);
        cachedPidAlive = false;
        undoStack.Clear();
        hierarchyPanel.ClearSessionState();
        inspectorPanel.ClearSessionState(crashed);
        toolsPanel.ClearSessionState();
        RefreshChrome();
    }

    internal Texture? ActiveTexture => activeTexture;

    internal void EnqueueRawPlatformInput(in InputEvent ev)
    {
        if (!disposed && Visible && surface.IsShownInHierarchy && host.Bridge?.IsConnected == true)
            surface.EnqueuePlatformInput(in ev, selectedAspect, host.FrameWidth, host.FrameHeight);
    }

    /// <summary>Computes the centered aspect-fitted rectangle in UI units and desired game resolution in device pixels.</summary>
    internal static UIRect FitViewportRect(
        UIRect surfaceBounds,
        float? targetAspect,
        int gameWidth,
        int gameHeight,
        float displayScale,
        out int targetPixelWidth,
        out int targetPixelHeight)
    {
        float availW = MathF.Max(1.0f, surfaceBounds.Width);
        float availH = MathF.Max(1.0f, surfaceBounds.Height);
        float scale = displayScale > 0.0f ? displayScale : 1.0f;

        UIRect fit;
        if (targetAspect is { } aspect && aspect > 0.0f)
        {
            float w = availW;
            float h = w / aspect;
            if (h > availH)
            {
                h = availH;
                w = h * aspect;
            }
            fit = UIRect.FromCenter(surfaceBounds.Center, new Vector2(w, h));
        }
        else
        {
            fit = surfaceBounds;
        }

        targetPixelWidth = Math.Max(1, (int)MathF.Round(fit.Width * scale));
        targetPixelHeight = Math.Max(1, (int)MathF.Round(fit.Height * scale));
        return fit;
    }

    /// <summary>
    /// Maps a local UI-space point (Y going up) inside <paramref name="drawRect"/> into top-down game pixel coordinates
    /// <c>[0..gameWidth, 0..gameHeight]</c>.
    /// </summary>
    internal static bool TryRemapPointerToGame(
        Vector2 uiPoint,
        UIRect drawRect,
        int gameWidth,
        int gameHeight,
        out Vector2 gamePoint,
        out bool inside)
    {
        gamePoint = Vector2.Zero;
        inside = false;
        if (drawRect.Width <= 0.0f || drawRect.Height <= 0.0f || gameWidth <= 0 || gameHeight <= 0)
            return false;

        inside = drawRect.Contains(uiPoint);
        float nx = Math.Clamp((uiPoint.X - drawRect.Min.X) / drawRect.Width, 0.0f, 1.0f);
        // Horizon UI Y grows upward (Min.Y bottom, Max.Y top), while Horizon InputEvent Y grows downward from top.
        float ny = Math.Clamp((drawRect.Max.Y - uiPoint.Y) / drawRect.Height, 0.0f, 1.0f);
        gamePoint = new Vector2(nx * gameWidth, ny * gameHeight);
        return true;
    }

    internal static float? ParseAspectChoice(string? choice) => choice switch
    {
        ASPECT_16_9 => 16.0f / 9.0f,
        ASPECT_21_9 => 21.0f / 9.0f,
        ASPECT_4_3 => 4.0f / 3.0f,
        ASPECT_9_16 => 9.0f / 16.0f,
        _ => null
    };

    public void MarkSceneDirty()
    {
        if (sceneDirty) return;
        sceneDirty = true;
        chromeNeedsRefresh = true;
        wakeUi();
    }

    public void ClearSceneDirty()
    {
        if (!sceneDirty) return;
        sceneDirty = false;
        chromeNeedsRefresh = true;
        wakeUi();
    }

    private void CycleGridSnap()
    {
        gridSnapStepIndex = (gridSnapStepIndex + 1) % GridSnapSteps.Length;
        float step = GridSnapSteps[gridSnapStepIndex];
        gridSize = step > 0.0f ? step : 16.0f;
        GridSnapEnabled = step > 0.0f;
        gridSnapButton.Tooltip = step > 0.0f
            ? $"2D Grid & Snap: {step:0}u / {angleSnapDegrees:0} deg (click to cycle)"
            : "2D Grid & Snap: Off (click to cycle 8 / 16 / 32 / 64)";
    }

    public void ToggleSceneCamera()
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        bool next = !sceneCameraActive;
        sceneCameraActive = next;
        if (!next)
        {
            sceneCameraWorldX = 0.0;
            sceneCameraWorldY = 0.0;
            sceneCameraZoom = 1.0;
        }
        chromeNeedsRefresh = true;
        requestRedraw();

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEditorCameraResult res = await bridge.SetEditorCameraAsync(enabled: next, reset: !next).ConfigureAwait(false);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    if (res.Ok)
                    {
                        sceneCameraActive = res.Enabled;
                        sceneCameraWorldX = res.X;
                        sceneCameraWorldY = res.Y;
                        sceneCameraZoom = res.Zoom > 0.0 ? res.Zoom : 1.0;
                    }
                    else
                    {
                        sceneCameraActive = false;
                        notifyStatusAction?.Invoke(res.Error ?? "Scene Camera requires a 2D camera.");
                    }
                    chromeNeedsRefresh = true;
                    requestRedraw();
                });
            }
            catch { }
        });
    }

    public void FrameSelectedEntity()
    {
        if (selectedEntityId <= 0 || host.Bridge is not { IsConnected: true } bridge)
            return;

        long targetId = selectedEntityId;
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEditorCameraResult res = await bridge.SetEditorCameraAsync(enabled: true, frameEntityId: targetId).ConfigureAwait(false);
                if (res.Ok)
                {
                    EnqueueUi(() =>
                    {
                        if (epoch != Volatile.Read(ref sessionEpoch))
                            return;
                        sceneCameraActive = res.Enabled;
                        sceneCameraWorldX = res.X;
                        sceneCameraWorldY = res.Y;
                        sceneCameraZoom = res.Zoom > 0.0 ? res.Zoom : 1.0;
                        gizmoPollTimer = 0.0f;
                        chromeNeedsRefresh = true;
                        requestRedraw();
                    });
                }
            }
            catch { }
        });
    }

    private void PanSceneCameraByWorld(double dxWorld, double dyWorld)
    {
        if (!sceneCameraActive || host.Bridge is not { IsConnected: true } bridge)
            return;

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEditorCameraResult res = await bridge.SetEditorCameraAsync(enabled: true, deltaX: dxWorld, deltaY: dyWorld).ConfigureAwait(false);
                if (res.Ok)
                {
                    EnqueueUi(() =>
                    {
                        if (epoch != Volatile.Read(ref sessionEpoch))
                            return;
                        sceneCameraWorldX = res.X;
                        sceneCameraWorldY = res.Y;
                        sceneCameraZoom = res.Zoom > 0.0 ? res.Zoom : sceneCameraZoom;
                        gizmoPollTimer = 0.0f;
                        requestRedraw();
                    });
                }
            }
            catch { }
        });
    }

    private void ZoomSceneCamera(double factor)
    {
        if (!sceneCameraActive || host.Bridge is not { IsConnected: true } bridge)
            return;

        double nextZoom = Math.Clamp(sceneCameraZoom * factor, 0.08, 12.0);
        sceneCameraZoom = nextZoom;
        chromeNeedsRefresh = true;
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEditorCameraResult res = await bridge.SetEditorCameraAsync(enabled: true, zoom: nextZoom).ConfigureAwait(false);
                if (res.Ok)
                {
                    EnqueueUi(() =>
                    {
                        if (epoch != Volatile.Read(ref sessionEpoch))
                            return;
                        sceneCameraWorldX = res.X;
                        sceneCameraWorldY = res.Y;
                        sceneCameraZoom = res.Zoom > 0.0 ? res.Zoom : nextZoom;
                        gizmoPollTimer = 0.0f;
                        chromeNeedsRefresh = true;
                        requestRedraw();
                    });
                }
            }
            catch { }
        });
    }

    private void CaptureEditSnapshot()
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                System.Text.Json.Nodes.JsonObject? snap = await bridge.CaptureStateSnapshotAsync().ConfigureAwait(false);
                if (snap is not null)
                {
                    EnqueueUi(() =>
                    {
                        if (epoch != Volatile.Read(ref sessionEpoch))
                            return;
                        lastEditSnapshot = snap;
                        notifyStatusAction?.Invoke("Captured scene edit snapshot.");
                        chromeNeedsRefresh = true;
                    });
                }
            }
            catch { }
        });
    }

    private void RevertToEditSnapshot()
    {
        if (lastEditSnapshot is not { } snap || host.Bridge is not { IsConnected: true } bridge)
            return;
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonStateRestoredResult res = await bridge.RestoreStateSnapshotAsync(snap).ConfigureAwait(false);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    notifyStatusAction?.Invoke(res.Ok
                        ? $"Reverted scene to snapshot ({res.RestoredCount} states restored)."
                        : $"Snapshot restore failed: {res.Error}");
                    hierarchyPanel.RefreshNow();
                    gizmoPollTimer = 0.0f;
                });
            }
            catch { }
        });
    }

    private void ShowSceneSwitcherMenu()
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        var menu = new Menu("Scenes & Snapshots");
        menu.Add("Save Active Scene (.scene.hor)", () => onSaveScenePressed(), icon: "save");
        menu.Add("Capture Edit Snapshot", CaptureEditSnapshot, icon: "bookmark");
        if (lastEditSnapshot is not null)
            menu.Add("Revert to Edit Snapshot", RevertToEditSnapshot, icon: "discard", tone: UITone.Warning);

        string? root = workspaceRootGetter();
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
        {
            var scenes = new List<string>();
            try
            {
                foreach (string file in Directory.EnumerateFiles(root, "*.scene.hor", SearchOption.AllDirectories))
                {
                    if (file.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase)
                        || file.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase)
                        || file.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                        || file.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    scenes.Add(file);
                    if (scenes.Count >= 24) break;
                }
            }
            catch { }

            if (scenes.Count > 0)
            {
                menu.AddSeparator();
                foreach (string scenePath in scenes.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string captured = scenePath;
                    string label = Path.GetFileName(captured);
                    menu.Add($"Load {label}", () =>
                    {
                        int epoch = Volatile.Read(ref sessionEpoch);
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                HorizonSceneLoadedResult res = await bridge.LoadSceneHorAsync(captured).ConfigureAwait(false);
                                EnqueueUi(() =>
                                {
                                    if (epoch != Volatile.Read(ref sessionEpoch))
                                        return;
                                    notifyStatusAction?.Invoke(res.Ok
                                        ? $"Loaded scene {label} ({res.EntityCount} entities)"
                                        : $"Scene load failed: {res.Error}");
                                    ClearSceneDirty();
                                    hierarchyPanel.RefreshNow();
                                });
                            }
                            catch { }
                        });
                    }, icon: "globe");
                }
            }
        }

        showContextMenuAction(menu, new Vector2(sceneSwitcherButton.Bounds.Min.X, sceneSwitcherButton.Bounds.Min.Y));
    }

    internal static HorizonGizmoMode ParseGizmoMode(string? choice) => choice switch
    {
        GIZMO_MOVE => HorizonGizmoMode.Move,
        GIZMO_ROTATE => HorizonGizmoMode.Rotate,
        GIZMO_SCALE => HorizonGizmoMode.Scale,
        GIZMO_RECT => HorizonGizmoMode.Rect,
        _ => HorizonGizmoMode.Off
    };

    /// <summary>Converts top-down game screen coordinates into Horizon UI coordinates inside <paramref name="drawRect"/>.</summary>
    internal static Vector2 GameScreenToUiPoint(double screenX, double screenY, UIRect drawRect, int gameWidth, int gameHeight)
    {
        if (drawRect.Width <= 0.0f || drawRect.Height <= 0.0f || gameWidth <= 0 || gameHeight <= 0)
            return drawRect.Center;

        float nx = (float)(screenX / gameWidth);
        float ny = (float)(screenY / gameHeight);
        return new Vector2(
            drawRect.Min.X + nx * drawRect.Width,
            drawRect.Max.Y - ny * drawRect.Height);
    }

    /// <summary>Projects a 2D entity's world Size around <paramref name="centerUi"/> into a UI rectangle for the Rect gizmo.</summary>
    internal static UIRect ComputeEntityRectUi(HorizonGizmoStateResult gz, Vector2 centerUi, UIRect drawRect, int gameWidth, int gameHeight)
    {
        float pxPerUiX = drawRect.Width > 0 && gameWidth > 0 ? drawRect.Width / gameWidth : 1.0f;
        float pxPerUiY = drawRect.Height > 0 && gameHeight > 0 ? drawRect.Height / gameHeight : 1.0f;
        float wUi = gz.UnitsPerPixelX > 1e-6 ? (float)(Math.Abs(gz.ScaleX) / gz.UnitsPerPixelX) * pxPerUiX : 64.0f;
        float hUi = gz.UnitsPerPixelY > 1e-6 ? (float)(Math.Abs(gz.ScaleY) / gz.UnitsPerPixelY) * pxPerUiY : 64.0f;
        wUi = Math.Clamp(wUi, 20.0f, MathF.Max(20.0f, drawRect.Width * 1.5f));
        hUi = Math.Clamp(hUi, 20.0f, MathF.Max(20.0f, drawRect.Height * 1.5f));
        return UIRect.FromCenter(centerUi, new Vector2(wUi, hUi));
    }

    internal static Vector2 ScreenAxisToUiDirection(double axisScreenX, double axisScreenY, UIRect drawRect, int gameWidth, int gameHeight, Vector2 fallback)
    {
        float scaleX = drawRect.Width > 0.0f && gameWidth > 0 ? drawRect.Width / gameWidth : 1.0f;
        float scaleY = drawRect.Height > 0.0f && gameHeight > 0 ? drawRect.Height / gameHeight : 1.0f;
        var v = new Vector2((float)axisScreenX * scaleX, -(float)axisScreenY * scaleY);
        float lenSq = v.LengthSquared();
        return lenSq > 1e-6f ? v / MathF.Sqrt(lenSq) : fallback;
    }

    internal static (Vector2 AxisX, Vector2 AxisY, Vector2 AxisZ) ComputeGizmoUiAxes(
        HorizonGizmoStateResult gz,
        UIRect drawRect,
        int gameWidth,
        int gameHeight)
    {
        if (!gz.Is3D)
            return (new Vector2(1.0f, 0.0f), new Vector2(0.0f, 1.0f), new Vector2(-0.70710678f, -0.70710678f));

        Vector2 ax = ScreenAxisToUiDirection(gz.AxisXX, gz.AxisXY, drawRect, gameWidth, gameHeight, new Vector2(1.0f, 0.0f));
        Vector2 ay = ScreenAxisToUiDirection(gz.AxisYX, gz.AxisYY, drawRect, gameWidth, gameHeight, new Vector2(0.0f, 1.0f));
        Vector2 az = ScreenAxisToUiDirection(gz.AxisZX, gz.AxisZY, drawRect, gameWidth, gameHeight, new Vector2(-0.70710678f, -0.70710678f));
        return (ax, ay, az);
    }

    private static float DistancePointToSegment(Vector2 point, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq <= 1e-6f)
            return Vector2.Distance(point, a);
        float t = Math.Clamp(Vector2.Dot(point - a, ab) / lenSq, 0.0f, 1.0f);
        return Vector2.Distance(point, a + ab * t);
    }

    /// <summary>Hit-tests transform gizmo handles around <paramref name="centerUi"/> in UI units.</summary>
    internal static HorizonGizmoHandle HitTestGizmoHandle(
        Vector2 pointUi,
        Vector2 centerUi,
        HorizonGizmoMode mode,
        float armLength = 56.0f,
        float rotateRadius = 44.0f,
        float tolerance = 11.0f,
        UIRect? rectUi = null) =>
        HitTestGizmoHandle(pointUi, centerUi, mode, is3D: false, armLength: armLength, rotateRadius: rotateRadius, tolerance: tolerance, rectUi: rectUi);

    /// <summary>Hit-tests 2D or 3D transform gizmo handles around <paramref name="centerUi"/> in UI units.</summary>
    internal static HorizonGizmoHandle HitTestGizmoHandle(
        Vector2 pointUi,
        Vector2 centerUi,
        HorizonGizmoMode mode,
        bool is3D,
        Vector2? axisXUi = null,
        Vector2? axisYUi = null,
        Vector2? axisZUi = null,
        float armLength = 56.0f,
        float rotateRadius = 44.0f,
        float tolerance = 11.0f,
        UIRect? rectUi = null)
    {
        if (mode == HorizonGizmoMode.Off)
            return HorizonGizmoHandle.None;

        if (mode == HorizonGizmoMode.Rect && rectUi is { IsEmpty: false } r)
        {
            (HorizonGizmoHandle Handle, Vector2 Pt)[] pts =
            [
                (HorizonGizmoHandle.RectNW, new Vector2(r.Min.X, r.Max.Y)),
                (HorizonGizmoHandle.RectNE, new Vector2(r.Max.X, r.Max.Y)),
                (HorizonGizmoHandle.RectSW, new Vector2(r.Min.X, r.Min.Y)),
                (HorizonGizmoHandle.RectSE, new Vector2(r.Max.X, r.Min.Y)),
                (HorizonGizmoHandle.RectN, new Vector2(r.Center.X, r.Max.Y)),
                (HorizonGizmoHandle.RectS, new Vector2(r.Center.X, r.Min.Y)),
                (HorizonGizmoHandle.RectW, new Vector2(r.Min.X, r.Center.Y)),
                (HorizonGizmoHandle.RectE, new Vector2(r.Max.X, r.Center.Y))
            ];
            for (int i = 0; i < pts.Length; i++)
            {
                if (Vector2.Distance(pointUi, pts[i].Pt) <= tolerance)
                    return pts[i].Handle;
            }
            return r.Contains(pointUi) ? HorizonGizmoHandle.Center : HorizonGizmoHandle.None;
        }

        float distCenter = Vector2.Distance(pointUi, centerUi);
        if (mode == HorizonGizmoMode.Rotate)
        {
            if (is3D)
            {
                float ringTol = MathF.Min(tolerance, 7.0f);
                float pitchRadius = rotateRadius * 0.68f; // ~30
                float rollRadius = rotateRadius * 1.32f;  // ~58
                float dYaw = MathF.Abs(distCenter - rotateRadius);
                float dPitch = MathF.Abs(distCenter - pitchRadius);
                float dRoll = MathF.Abs(distCenter - rollRadius);

                HorizonGizmoHandle bestRing = HorizonGizmoHandle.None;
                float bestRingDist = ringTol;
                if (dYaw <= bestRingDist) { bestRingDist = dYaw; bestRing = HorizonGizmoHandle.RotateRing; }
                if (dPitch <= bestRingDist) { bestRingDist = dPitch; bestRing = HorizonGizmoHandle.RotatePitch; }
                if (dRoll <= bestRingDist) { bestRing = HorizonGizmoHandle.RotateRoll; }
                return bestRing;
            }
            return MathF.Abs(distCenter - rotateRadius) <= tolerance ? HorizonGizmoHandle.RotateRing : HorizonGizmoHandle.None;
        }

        if (distCenter <= tolerance)
            return mode == HorizonGizmoMode.Scale ? HorizonGizmoHandle.ScaleUniform : HorizonGizmoHandle.Center;

        Vector2 dirX = axisXUi ?? new Vector2(1.0f, 0.0f);
        Vector2 dirY = axisYUi ?? new Vector2(0.0f, 1.0f);
        Vector2 dirZ = axisZUi ?? new Vector2(-0.70710678f, -0.70710678f);

        float dX = DistancePointToSegment(pointUi, centerUi, centerUi + dirX * armLength);
        float dY = DistancePointToSegment(pointUi, centerUi, centerUi + dirY * armLength);
        float dZ = is3D ? DistancePointToSegment(pointUi, centerUi, centerUi + dirZ * armLength) : float.MaxValue;

        HorizonGizmoHandle best = HorizonGizmoHandle.None;
        float bestDist = tolerance;
        if (dX <= bestDist)
        {
            bestDist = dX;
            best = mode == HorizonGizmoMode.Scale ? HorizonGizmoHandle.ScaleX : HorizonGizmoHandle.AxisX;
        }
        if (dY <= bestDist)
        {
            bestDist = dY;
            best = mode == HorizonGizmoMode.Scale ? HorizonGizmoHandle.ScaleY : HorizonGizmoHandle.AxisY;
        }
        if (dZ <= bestDist)
        {
            best = mode == HorizonGizmoMode.Scale ? HorizonGizmoHandle.ScaleZ : HorizonGizmoHandle.AxisZ;
        }

        return best;
    }

    internal readonly record struct GizmoDragTransformResult(
        float? WorldX = null,
        float? WorldY = null,
        float? WorldZ = null,
        float? Rotation = null,
        float? Pitch = null,
        float? Roll = null,
        float? ScaleX = null,
        float? ScaleY = null,
        float? ScaleZ = null);

    /// <summary>Computes updated entity transform values from a gizmo drag delta using camera world units per pixel and optional grid/angle snapping.</summary>
    internal static (float? WorldX, float? WorldY, float? Rotation, float? ScaleX, float? ScaleY) ComputeGizmoDragTransform(
        HorizonGizmoHandle handle,
        HorizonGizmoStateResult startState,
        Vector2 startUi,
        Vector2 currentUi,
        Vector2 centerUi,
        UIRect drawRect,
        int gameWidth,
        int gameHeight,
        float gridSnap = 0.0f,
        float angleSnap = 0.0f)
    {
        GizmoDragTransformResult full = ComputeGizmoDragTransform3D(
            handle, startState, startUi, currentUi, centerUi, drawRect, gameWidth, gameHeight, gridSnap, angleSnap);
        return (full.WorldX, full.WorldY, full.Rotation, full.ScaleX, full.ScaleY);
    }

    /// <summary>Computes updated 2D or 3D entity transform values from a gizmo drag delta including Z-axis translate/scale and Pitch/Roll rotation.</summary>
    internal static GizmoDragTransformResult ComputeGizmoDragTransform3D(
        HorizonGizmoHandle handle,
        HorizonGizmoStateResult startState,
        Vector2 startUi,
        Vector2 currentUi,
        Vector2 centerUi,
        UIRect drawRect,
        int gameWidth,
        int gameHeight,
        float gridSnap = 0.0f,
        float angleSnap = 0.0f)
    {
        float scaleXRatio = drawRect.Width > 0 && gameWidth > 0 ? gameWidth / drawRect.Width : 1.0f;
        float scaleYRatio = drawRect.Height > 0 && gameHeight > 0 ? gameHeight / drawRect.Height : 1.0f;
        Vector2 dragUi = currentUi - startUi;
        float dxGamePixels = dragUi.X * scaleXRatio;
        // Horizon UI Y grows upward while world cameras project +Y upward; keep sign aligned with UI drag direction.
        float dyGamePixels = dragUi.Y * scaleYRatio;
        float dxWorld = dxGamePixels * (float)startState.UnitsPerPixelX;
        float dyWorld = dyGamePixels * (float)startState.UnitsPerPixelY;
        var (axUi, ayUi, azUi) = ComputeGizmoUiAxes(startState, drawRect, gameWidth, gameHeight);
        float avgScaleRatio = (scaleXRatio + scaleYRatio) * 0.5f;
        double avgUpp = (startState.UnitsPerPixelX + startState.UnitsPerPixelY) * 0.5;

        static float SnapVal(float v, float step) => step > 0.0f ? MathF.Round(v / step) * step : v;

        switch (handle)
        {
            case HorizonGizmoHandle.Center:
                return new GizmoDragTransformResult(
                    WorldX: SnapVal((float)startState.WorldX + dxWorld, gridSnap),
                    WorldY: SnapVal((float)startState.WorldY + dyWorld, gridSnap));
            case HorizonGizmoHandle.AxisX:
            {
                float deltaX = startState.Is3D
                    ? Vector2.Dot(dragUi, axUi) * avgScaleRatio * (float)startState.UnitsPerPixelX
                    : dxWorld;
                return new GizmoDragTransformResult(WorldX: SnapVal((float)startState.WorldX + deltaX, gridSnap));
            }
            case HorizonGizmoHandle.AxisY:
            {
                float deltaY = startState.Is3D
                    ? Vector2.Dot(dragUi, ayUi) * avgScaleRatio * (float)startState.UnitsPerPixelY
                    : dyWorld;
                return new GizmoDragTransformResult(WorldY: SnapVal((float)startState.WorldY + deltaY, gridSnap));
            }
            case HorizonGizmoHandle.AxisZ:
            {
                float deltaZ = Vector2.Dot(dragUi, azUi) * avgScaleRatio * (float)avgUpp;
                return new GizmoDragTransformResult(WorldZ: SnapVal((float)startState.WorldZ + deltaZ, gridSnap));
            }
            case HorizonGizmoHandle.RotateRing:
            {
                float startAngle = MathF.Atan2(startUi.Y - centerUi.Y, startUi.X - centerUi.X);
                float curAngle = MathF.Atan2(currentUi.Y - centerUi.Y, currentUi.X - centerUi.X);
                float deltaDeg = (curAngle - startAngle) * (180.0f / MathF.PI);
                return new GizmoDragTransformResult(Rotation: SnapVal((float)startState.Rotation + deltaDeg, angleSnap));
            }
            case HorizonGizmoHandle.RotatePitch:
            {
                float startAngle = MathF.Atan2(startUi.Y - centerUi.Y, startUi.X - centerUi.X);
                float curAngle = MathF.Atan2(currentUi.Y - centerUi.Y, currentUi.X - centerUi.X);
                float deltaDeg = (curAngle - startAngle) * (180.0f / MathF.PI);
                return new GizmoDragTransformResult(Pitch: SnapVal((float)startState.Pitch + deltaDeg, angleSnap));
            }
            case HorizonGizmoHandle.RotateRoll:
            {
                float startAngle = MathF.Atan2(startUi.Y - centerUi.Y, startUi.X - centerUi.X);
                float curAngle = MathF.Atan2(currentUi.Y - centerUi.Y, currentUi.X - centerUi.X);
                float deltaDeg = (curAngle - startAngle) * (180.0f / MathF.PI);
                return new GizmoDragTransformResult(Roll: SnapVal((float)startState.Roll + deltaDeg, angleSnap));
            }
            case HorizonGizmoHandle.ScaleX:
            {
                float proj = startState.Is3D ? Vector2.Dot(dragUi, axUi) : dragUi.X;
                float factorX = MathF.Max(0.05f, 1.0f + proj * 0.01f);
                float sx = MathF.Max(0.005f, (float)startState.ScaleX * factorX);
                return new GizmoDragTransformResult(ScaleX: sx);
            }
            case HorizonGizmoHandle.ScaleY:
            {
                float proj = startState.Is3D ? Vector2.Dot(dragUi, ayUi) : dragUi.Y;
                float factorY = MathF.Max(0.05f, 1.0f + proj * 0.01f);
                float sy = MathF.Max(0.005f, (float)startState.ScaleY * factorY);
                return new GizmoDragTransformResult(ScaleY: sy);
            }
            case HorizonGizmoHandle.ScaleZ:
            {
                float proj = Vector2.Dot(dragUi, azUi);
                float factorZ = MathF.Max(0.05f, 1.0f + proj * 0.01f);
                float sz = MathF.Max(0.005f, (float)startState.ScaleZ * factorZ);
                return new GizmoDragTransformResult(ScaleZ: sz);
            }
            case HorizonGizmoHandle.ScaleUniform:
            {
                float factor = MathF.Max(0.05f, 1.0f + (dragUi.X + dragUi.Y) * 0.008f);
                float sx = MathF.Max(0.005f, (float)startState.ScaleX * factor);
                float sy = MathF.Max(0.005f, (float)startState.ScaleY * factor);
                float? sz = startState.Is3D ? MathF.Max(0.005f, (float)startState.ScaleZ * factor) : null;
                return new GizmoDragTransformResult(ScaleX: sx, ScaleY: sy, ScaleZ: sz);
            }
            case HorizonGizmoHandle.RectE:
            case HorizonGizmoHandle.RectW:
            case HorizonGizmoHandle.RectN:
            case HorizonGizmoHandle.RectS:
            case HorizonGizmoHandle.RectNE:
            case HorizonGizmoHandle.RectNW:
            case HorizonGizmoHandle.RectSE:
            case HorizonGizmoHandle.RectSW:
            {
                bool east = handle is HorizonGizmoHandle.RectE or HorizonGizmoHandle.RectNE or HorizonGizmoHandle.RectSE;
                bool west = handle is HorizonGizmoHandle.RectW or HorizonGizmoHandle.RectNW or HorizonGizmoHandle.RectSW;
                bool north = handle is HorizonGizmoHandle.RectN or HorizonGizmoHandle.RectNE or HorizonGizmoHandle.RectNW;
                bool south = handle is HorizonGizmoHandle.RectS or HorizonGizmoHandle.RectSE or HorizonGizmoHandle.RectSW;

                float? outX = null, outY = null, outSx = null, outSy = null;
                if (east || west)
                {
                    float deltaW = east ? dxWorld : -dxWorld;
                    float newW = MathF.Max(4.0f, SnapVal((float)startState.ScaleX + deltaW, gridSnap));
                    float actualDeltaW = newW - (float)startState.ScaleX;
                    outSx = newW;
                    outX = (float)startState.WorldX + (east ? actualDeltaW * 0.5f : -actualDeltaW * 0.5f);
                }
                if (north || south)
                {
                    float deltaH = north ? dyWorld : -dyWorld;
                    float newH = MathF.Max(4.0f, SnapVal((float)startState.ScaleY + deltaH, gridSnap));
                    float actualDeltaH = newH - (float)startState.ScaleY;
                    outSy = newH;
                    outY = (float)startState.WorldY + (north ? actualDeltaH * 0.5f : -actualDeltaH * 0.5f);
                }
                return new GizmoDragTransformResult(WorldX: outX, WorldY: outY, ScaleX: outSx, ScaleY: outSy);
            }
            default:
                return default;
        }
    }

    internal static void ComputeWorldAlignedGridLines(
        UIRect drawRect,
        int gameWidth,
        int gameHeight,
        float worldGridStep,
        double refWorldX,
        double refWorldY,
        double refScreenX,
        double refScreenY,
        double unitsPerPixelX,
        double unitsPerPixelY,
        List<(float UiX, bool IsOrigin)> verticalLines,
        List<(float UiY, bool IsOrigin)> horizontalLines)
    {
        verticalLines.Clear();
        horizontalLines.Clear();

        if (drawRect.Width <= 1.0f || drawRect.Height <= 1.0f || gameWidth <= 0 || gameHeight <= 0 || worldGridStep <= 0.0f)
            return;

        double uppX = double.IsFinite(unitsPerPixelX) && unitsPerPixelX > 1e-9 ? unitsPerPixelX : 1.0;
        double uppY = double.IsFinite(unitsPerPixelY) && unitsPerPixelY > 1e-9 ? unitsPerPixelY : 1.0;

        Vector2 refUi = GameScreenToUiPoint(refScreenX, refScreenY, drawRect, gameWidth, gameHeight);
        double worldPerUiX = uppX * (gameWidth / (double)drawRect.Width);
        double worldPerUiY = uppY * (gameHeight / (double)drawRect.Height);

        double stepX = worldGridStep;
        while (stepX / worldPerUiX < 8.0 && stepX < 1_000_000.0)
            stepX *= 2.0;

        double stepY = worldGridStep;
        while (stepY / worldPerUiY < 8.0 && stepY < 1_000_000.0)
            stepY *= 2.0;

        double minWorldX = refWorldX + (drawRect.Min.X - refUi.X) * worldPerUiX;
        double maxWorldX = refWorldX + (drawRect.Max.X - refUi.X) * worldPerUiX;
        long startIx = (long)Math.Ceiling(minWorldX / stepX);
        long endIx = (long)Math.Floor(maxWorldX / stepX);
        for (long ix = startIx; ix <= endIx && verticalLines.Count < 256; ix++)
        {
            double wx = ix * stepX;
            float uiX = refUi.X + (float)((wx - refWorldX) / worldPerUiX);
            if (uiX >= drawRect.Min.X && uiX <= drawRect.Max.X)
                verticalLines.Add((uiX, ix == 0));
        }

        double minWorldY = refWorldY + (drawRect.Min.Y - refUi.Y) * worldPerUiY;
        double maxWorldY = refWorldY + (drawRect.Max.Y - refUi.Y) * worldPerUiY;
        long startIy = (long)Math.Ceiling(minWorldY / stepY);
        long endIy = (long)Math.Floor(maxWorldY / stepY);
        for (long iy = startIy; iy <= endIy && horizontalLines.Count < 256; iy++)
        {
            double wy = iy * stepY;
            float uiY = refUi.Y + (float)((wy - refWorldY) / worldPerUiY);
            if (uiY >= drawRect.Min.Y && uiY <= drawRect.Max.Y)
                horizontalLines.Add((uiY, iy == 0));
        }
    }

    public HorizonGizmoMode GizmoMode => gizmoMode;
    public Action<HorizonGizmoMode>? GizmoModeChanged { get; set; }

    public void SetGizmoMode(HorizonGizmoMode mode, bool notifySetting = true)
    {
        bool changed = gizmoMode != mode;
        gizmoMode = mode;
        int idx = (int)mode;
        if (idx >= 0 && idx < GizmoChoices.Length && gizmoDropdown.Index != idx)
            gizmoDropdown.Index = idx;
        if (mode != HorizonGizmoMode.Off && surface.IsFocused)
        {
            surface.Unfocus();
            host.SetViewportFocus(false);
        }
        if (changed)
        {
            gizmoPollTimer = 0.0f;
            surface.OnTextureUpdated();
            RefreshChrome();
            requestRedraw();
            if (notifySetting)
                GizmoModeChanged?.Invoke(mode);
        }
    }

    private float DisplayScale() => Module?.Compositor.UIScale is { } s and > 0.0f ? s : 1.0f;

    private void OnPlayOrStopClicked()
    {
        if (host.State is HorizonSessionState.Building or HorizonSessionState.Starting or HorizonSessionState.Running or HorizonSessionState.Paused)
            host.Stop();
        else
            onPlayPressed();
    }

    private void OnTimeScaleSelected(string choice)
    {
        int idx = Array.IndexOf(TimeScaleChoices, choice);
        if (idx >= 0 && idx < TimeScaleValues.Length)
            host.SetTimeScale(TimeScaleValues[idx]);
    }

    private void OnAspectSelected(string choice)
    {
        selectedAspect = ParseAspectChoice(choice);
        surface.OnTextureUpdated();
        requestRedraw();
    }

    private void OnGizmoModeSelected(string choice) =>
        SetGizmoMode(ParseGizmoMode(choice));

    public void ShowToolsConsole() => OpenConsoleDrawer();

    public void OpenConsoleDrawer()
    {
        toolsPanel.Visible = true;
        toolsPanel.OpenConsoleTab();
        dockWorkspace.FocusPane(PANE_TOOLS);
        UpdateWorkspaceToggleButtons();
        requestRedraw();
    }

    private void RequestGizmoStateAsync(HorizonBridgeServer bridge, long entityId, int gw, int gh)
    {
        if (Interlocked.CompareExchange(ref gizmoRequestInFlight, 1, 0) != 0)
            return;

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonGizmoStateResult res = await bridge.GetGizmoStateAsync(entityId, gw, gh).ConfigureAwait(false);
                if (epoch == Volatile.Read(ref sessionEpoch))
                {
                    Volatile.Write(ref pendingGizmoState, res);
                    wakeUi();
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref gizmoRequestInFlight, 0);
            }
        });
    }

    private void RequestPickEntityAsync(HorizonBridgeServer bridge, float gx, float gy, int gw, int gh)
    {
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonPickEntityResult picked = await bridge.PickEntityAsync(gx, gy, gw, gh).ConfigureAwait(false);
                if (epoch == Volatile.Read(ref sessionEpoch))
                {
                    Volatile.Write(ref pendingPickResult, picked);
                    wakeUi();
                }
            }
            catch
            {
            }
        });
    }

    private static Quaternion ComputeLocalRotationFromWorldEuler(
        float yawDeg,
        float pitchDeg,
        float rollDeg,
        Quaternion parentWorldRot)
    {
        Quaternion qWorld = Quaternion.CreateFromYawPitchRoll(
            float.DegreesToRadians(yawDeg),
            float.DegreesToRadians(pitchDeg),
            float.DegreesToRadians(rollDeg));
        Quaternion normalizedParent = parentWorldRot.LengthSquared() > 1e-8f
            ? Quaternion.Normalize(parentWorldRot)
            : Quaternion.Identity;
        return Quaternion.Normalize(Quaternion.Concatenate(qWorld, Quaternion.Inverse(normalizedParent)));
    }

    private static System.Text.Json.Nodes.JsonObject QuaternionToJson(Quaternion q) => new()
    {
        ["x"] = q.X,
        ["y"] = q.Y,
        ["z"] = q.Z,
        ["w"] = q.W
    };

    private void RequestApplyGizmoAsync(
        HorizonBridgeServer bridge,
        HorizonGizmoStateResult startState,
        GizmoDragTransformResult delta)
    {
        int epoch = Volatile.Read(ref sessionEpoch);
        var parentRot = new Quaternion(
            (float)startState.ParentRotX,
            (float)startState.ParentRotY,
            (float)startState.ParentRotZ,
            (float)startState.ParentRotW);
        float? pitchVal = delta.Pitch.HasValue ? delta.Pitch.Value : (delta.Roll.HasValue ? (float)startState.Pitch : null);
        float? rollVal = delta.Roll.HasValue ? delta.Roll.Value : (delta.Pitch.HasValue ? (float)startState.Roll : null);
        float? yawVal = (delta.Pitch.HasValue || delta.Roll.HasValue)
            ? (delta.Rotation ?? (float)startState.Rotation)
            : delta.Rotation;

        lock (gizmoDispatchLock)
        {
            pendingGizmoApply = (
                bridge,
                startState.Id,
                epoch,
                delta.WorldX,
                delta.WorldY,
                delta.WorldZ,
                yawVal,
                pitchVal,
                rollVal,
                delta.ScaleX,
                delta.ScaleY,
                delta.ScaleZ,
                startState.TransformId,
                parentRot);
            if (gizmoApplyInFlight != 0)
                return;
            gizmoApplyInFlight = 1;
        }

        _ = Task.Run(async () =>
        {
            while (true)
            {
                (HorizonBridgeServer Bridge, long EntityId, int Epoch, float? Wx, float? Wy, float? Wz, float? Yaw, float? Pitch, float? Roll, float? Sx, float? Sy, float? Sz, long TransformId, Quaternion ParentRot) work;
                lock (gizmoDispatchLock)
                {
                    if (pendingGizmoApply is not { } next)
                    {
                        gizmoApplyInFlight = 0;
                        return;
                    }
                    work = next;
                    pendingGizmoApply = null;
                }

                if (work.Epoch != Volatile.Read(ref sessionEpoch))
                    continue;

                try
                {
                    if ((work.Pitch.HasValue || work.Roll.HasValue) && work.TransformId > 0)
                    {
                        Quaternion localQ = ComputeLocalRotationFromWorldEuler(
                            work.Yaw ?? 0.0f,
                            work.Pitch ?? 0.0f,
                            work.Roll ?? 0.0f,
                            work.ParentRot);
                        await work.Bridge.SetMemberAsync(work.TransformId, null, "Rotation", QuaternionToJson(localQ)).ConfigureAwait(false);
                    }
                    else if (work.Wx.HasValue || work.Wy.HasValue || work.Wz.HasValue || work.Yaw.HasValue || work.Sx.HasValue || work.Sy.HasValue || work.Sz.HasValue)
                    {
                        await work.Bridge.ApplyGizmoTransformAsync(
                            work.EntityId,
                            work.Wx,
                            work.Wy,
                            work.Wz,
                            work.Yaw,
                            work.Sx,
                            work.Sy,
                            work.Sz).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
        });
    }

    private const double STATUS_METRICS_UPDATE_MS = 350.0;
    private double displayedFps;
    private double displayedFrameTimeMs;
    private long lastStatusMetricsTicks;
    private HorizonSessionState lastStatusMetricsState = HorizonSessionState.Stopped;

    private string FormatToolbarStatusText(float availableWidth, Func<string, float> measureWidth)
    {
        HorizonSessionState current = host.State;
        string stateText = StateLabelText(current);
        bool isActiveRunState = current is HorizonSessionState.Running or HorizonSessionState.Paused;
        if (isActiveRunState && !host.DetachedByHotReload)
            SampleDisplayedMetrics(current);
        else if (!isActiveRunState)
        {
            displayedFps = 0.0;
            displayedFrameTimeMs = 0.0;
            lastStatusMetricsTicks = 0;
            lastStatusMetricsState = current;
        }

        string transportBadge = host.ActiveTransport == "vulkan_shared" ? "GPU" : "SHM";
        if (host.ActiveHdr)
            transportBadge += " HDR";

        return SelectStatusText(
            stateText,
            host.SceneName,
            displayedFps,
            displayedFrameTimeMs,
            transportBadge,
            isActiveRunState,
            host.DetachedByHotReload,
            availableWidth,
            measureWidth);
    }

    private string StateLabelText(HorizonSessionState state) => state switch
    {
        HorizonSessionState.Building => said("horizon.status_building"),
        HorizonSessionState.Starting => said("horizon.status_starting"),
        HorizonSessionState.Running => said("horizon.status_running"),
        HorizonSessionState.Paused => said("horizon.status_paused"),
        HorizonSessionState.Crashed => said("horizon.status_crashed"),
        _ => said("horizon.status_stopped")
    };

    private void SampleDisplayedMetrics(HorizonSessionState state)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        double elapsedMs = lastStatusMetricsTicks == 0
            ? double.MaxValue
            : (nowTicks - lastStatusMetricsTicks) * 1000.0 / Stopwatch.Frequency;
        bool stateChanged = state != lastStatusMetricsState;
        if (stateChanged || displayedFps <= 0.0 || host.Fps <= 0.0)
        {
            displayedFps = host.Fps;
            displayedFrameTimeMs = host.FrameTimeMs;
            lastStatusMetricsTicks = nowTicks;
            lastStatusMetricsState = state;
        }
        else if (elapsedMs >= STATUS_METRICS_UPDATE_MS)
        {
            // Light EMA smoothing updated ~3 Hz so the toolbar FPS/ms readout stays calm and legible.
            displayedFps = displayedFps * 0.65 + host.Fps * 0.35;
            displayedFrameTimeMs = displayedFrameTimeMs * 0.65 + host.FrameTimeMs * 0.35;
            lastStatusMetricsTicks = nowTicks;
        }
    }

    internal static string SelectStatusText(
        string stateText,
        string sceneName,
        double fps,
        double frameTimeMs,
        string transportBadge,
        bool isActiveRunState,
        bool detachedByHotReload,
        float availableWidth,
        Func<string, float> measureWidth)
    {
        if (availableWidth < 52.0f)
            return string.Empty;

        if (!isActiveRunState)
            return measureWidth(stateText) <= availableWidth ? stateText : string.Empty;

        if (detachedByHotReload)
        {
            string full = string.IsNullOrWhiteSpace(sceneName)
                ? "Hot Reload active · Debugger detached (Restart in Debug for breakpoints)"
                : $"Hot Reload active · Debugger detached · {sceneName}";
            string mid = "Hot Reload · Debugger detached";
            string shortTxt = "Hot Reload";
            if (measureWidth(full) <= availableWidth) return full;
            if (measureWidth(mid) <= availableWidth) return mid;
            return measureWidth(shortTxt) <= availableWidth ? shortTxt : string.Empty;
        }

        string fpsText = $"{fps:F0} FPS";
        string msText = $"{frameTimeMs:F1} ms";
        bool hasScene = !string.IsNullOrWhiteSpace(sceneName);

        string tier1 = hasScene
            ? $"{stateText} · {sceneName} · {fpsText} · {msText} · {transportBadge}"
            : $"{stateText} · {fpsText} · {msText} · {transportBadge}";
        if (measureWidth(tier1) <= availableWidth) return tier1;

        string tier2 = hasScene
            ? $"{stateText} · {sceneName} · {fpsText} · {msText}"
            : $"{stateText} · {fpsText} · {msText}";
        if (measureWidth(tier2) <= availableWidth) return tier2;

        string tier3 = hasScene
            ? $"{stateText} · {sceneName} · {fpsText}"
            : $"{stateText} · {fpsText}";
        if (measureWidth(tier3) <= availableWidth) return tier3;

        string tier4 = $"{stateText} · {fpsText}";
        if (measureWidth(tier4) <= availableWidth) return tier4;

        string tier5 = fps > 0.0 ? fpsText : stateText;
        return measureWidth(tier5) <= availableWidth ? tier5 : string.Empty;
    }

    private string BuildStatusText(HorizonSessionState state)
    {
        string stateText = StateLabelText(state);
        if (state is HorizonSessionState.Running or HorizonSessionState.Paused)
        {
            if (host.DetachedByHotReload)
            {
                return string.IsNullOrWhiteSpace(host.SceneName)
                    ? "Hot Reload active · Debugger detached (Restart in Debug for breakpoints)"
                    : $"Hot Reload active · Debugger detached (Restart in Debug for breakpoints) · {host.SceneName}";
            }

            SampleDisplayedMetrics(state);
            string transportBadge = host.ActiveTransport == "vulkan_shared" ? "GPU" : "SHM";
            if (host.ActiveHdr)
                transportBadge += " HDR";
            string metrics = $"{displayedFps:F0} FPS · {displayedFrameTimeMs:F1} ms · {transportBadge}";
            string scene = host.SceneName;
            return string.IsNullOrWhiteSpace(scene)
                ? $"{stateText} · {metrics}"
                : $"{stateText} · {scene} · {metrics}";
        }

        displayedFps = 0.0;
        displayedFrameTimeMs = 0.0;
        lastStatusMetricsTicks = 0;
        lastStatusMetricsState = state;
        return stateText;
    }

    internal static (Vector4 CardFill, Vector4 CardBorder) CrashCardColors(UISkin skin)
    {
        UISurfaceRecipe raised = skin.Tokens.ResolveSurface(UISurfaceRole.Raised);
        Vector4 fill = raised.Fill.W > 0.05f
            ? raised.Fill with { W = 0.96f }
            : (skin.PanelColor.W > 0.05f ? skin.PanelColor with { W = 0.96f } : skin.Palette.Raised with { W = 0.96f });
        return (fill, skin.Tokens.ResolveInk(UIInkRole.Danger));
    }

    internal static string ViewportInputHintText(bool focused) =>
        ViewportInputHintText(focused, HorizonGizmoMode.Off);

    internal static string ViewportInputHintText(bool focused, HorizonGizmoMode gizmoMode) =>
        gizmoMode != HorizonGizmoMode.Off
            ? $"Gizmo: {gizmoMode} (picking) · Click here or press Q for game input"
            : (focused ? "Input captured · Shift+Esc" : "Click viewport for input · Shift+Esc");

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        dockWorkspace.OnLayoutChanged = null;
        dockWorkspace.OnPaneVisibilityChanged = null;

        if (externalDockHost is not null)
        {
            IReadOnlyList<DockZoneHost> zones = externalDockHost.Zones;
            for (int i = 0; i < zones.Count; i++)
                dockWorkspace.DetachZone(zones[i]);
        }
        dockWorkspace.DragOverlayHost = null;

        host.SelectionChanged -= OnHostSelectionChanged;
        host.DebugStateChanged -= OnHostDebugStateChanged;
        toolsPanel.Unhook();

        using var shared = AssetScope.EnterGlobal();
        if (!activeTextureIsExternal && activeTexture is { IsValid: true })
            activeTexture.Dispose();
        activeTexture = null;
        activeTextureIsExternal = false;
        foreach (Texture cached in externalCache.Values)
        {
            if (cached.IsValid)
                cached.Dispose();
        }
        externalCache.Clear();
        lock (uploadLock)
        {
            foreach (var (tex, _) in retiredTextures)
            {
                if (tex.IsValid)
                    tex.Dispose();
            }
            retiredTextures.Clear();
        }
    }

    /// <summary>Interactive canvas rendering the live game frame and forwarding input.</summary>
    internal sealed class HorizonViewportSurface : UIComponent
    {
        private readonly HorizonViewportView owner;
        private readonly Func<string, string> said;
        private readonly StackPanel centerStack;
        private readonly Label emptyTitle;
        private readonly Label emptyBody;
        private readonly StackPanel crashActionsRow;
        private readonly Button restartOnCrashButton;
        private readonly Button openConsoleOnCrashButton;
        private readonly ConcurrentQueue<InputEvent> rawQueue = new();
        private readonly List<InputEvent> flushScratch = new(32);

        private UIRect currentDrawRect;
        private UIRect lastHintPillRect;
        private int textureRevision;
        private bool wasFocused;
        private bool pressedForEditorPicking;
        private bool isCrashedState;
        private bool wasCompactCrashBanner;
        private HorizonGizmoHandle draggingHandle = HorizonGizmoHandle.None;
        private HorizonGizmoHandle hoveredHandle = HorizonGizmoHandle.None;
        private HorizonGizmoStateResult? dragStartState;
        private Vector2 dragStartUi;
        private Vector2 dragCenterUi;
        private string? dragDeltaHudText;
        private bool panningSceneCamera;
        private Vector2 panLastUi;

        public bool IsDraggingGizmo => draggingHandle != HorizonGizmoHandle.None;
        internal StackPanel CenterStack => centerStack;
        internal Label EmptyTitleLabel => emptyTitle;
        internal Label EmptyBodyLabel => emptyBody;
        internal StackPanel CrashActionsRow => crashActionsRow;
        internal Button RestartOnCrashButton => restartOnCrashButton;
        internal Button OpenConsoleOnCrashButton => openConsoleOnCrashButton;
        internal UIRect CrashCardBounds => ComputeCrashCardBounds(Bounds);

        public HorizonViewportSurface(HorizonViewportView owner, Func<string, string> said)
        {
            this.owner = owner;
            this.said = said;

            centerStack = Add(new StackPanel
            {
                Direction = UIDirection.Vertical,
                Anchor = Origin.Center,
                Pivot = Origin.Center,
                Spacing = 8.0f,
                Size = new Vector2(560.0f, 0.0f)
            });

            emptyTitle = centerStack.Add(new Label
            {
                Align = Origin.Center,
                TextScale = 0.22f,
                Bold = true,
                Text = said("horizon.empty_title"),
                Fill = UIFill.Horizontal,
                Size = new Vector2(0.0f, 28.0f)
            });

            emptyBody = centerStack.Add(new Label
            {
                Align = Origin.Center,
                TextScale = 0.135f,
                Dim = true,
                Wrap = true,
                Text = said("horizon.empty_help"),
                Fill = UIFill.Horizontal,
                Size = new Vector2(520.0f, 0.0f)
            });

            crashActionsRow = centerStack.Add(new StackPanel
            {
                Direction = UIDirection.Horizontal,
                Anchor = Origin.Center,
                Spacing = 8.0f,
                Visible = false,
                Size = new Vector2(268.0f, 28.0f)
            });

            restartOnCrashButton = crashActionsRow.Add(new Button("Restart")
            {
                Icon = "debug-restart",
                Tone = UITone.Success,
                Tinted = true,
                Primary = true,
                Size = new Vector2(124.0f, 28.0f),
                OnPressed = () => owner.onPlayPressed()
            });

            openConsoleOnCrashButton = crashActionsRow.Add(new Button("Open Console")
            {
                Icon = "terminal",
                Tone = UITone.Info,
                Tinted = true,
                Size = new Vector2(136.0f, 28.0f),
                OnPressed = () => owner.OpenConsoleDrawer()
            });
        }

        protected override bool HitTestVisible => true;
        protected override bool Focusable => owner.gizmoMode == HorizonGizmoMode.Off;
        protected override bool TakesRawKeys => true;
        protected override bool KeepsTab => true;
        protected override bool ClipsChildren => true;

        protected override long PaintVersion => HashCode.Combine(
            HashCode.Combine(textureRevision, currentDrawRect.Min, currentDrawRect.Max, IsFocused, isCrashedState, wasCompactCrashBanner, owner.host.State),
            owner.gizmoMode,
            hoveredHandle,
            draggingHandle);

        protected override void Arrange(UIRect content)
        {
            if (content.IsEmpty)
            {
                wasCompactCrashBanner = false;
                base.Arrange(content);
                return;
            }

            if (isCrashedState && content.Height < 120.0f)
            {
                wasCompactCrashBanner = true;
                ArrangeCompactCrashBanner(content);
                return;
            }

            wasCompactCrashBanner = false;
            float padX = MathF.Min(12.0f, MathF.Max(4.0f, content.Width * 0.04f));
            float padY = MathF.Min(12.0f, MathF.Max(4.0f, content.Height * 0.04f));
            UIRect safe = content.Shrink(new UIEdges(padX, padY));
            float stackW = MathF.Min(560.0f, MathF.Max(140.0f, safe.Width - 16.0f));
            centerStack.Size = new Vector2(stackW, 0.0f);

            if (isCrashedState)
            {
                emptyTitle.Align = Origin.Center;
                emptyTitle.TextScale = 0.22f;
                emptyTitle.Size = new Vector2(0.0f, 28.0f);
                emptyTitle.Visible = true;
                emptyBody.Visible = true;
                crashActionsRow.Visible = true;
                restartOnCrashButton.Visible = true;
                openConsoleOnCrashButton.Visible = true;

                if (stackW < 280.0f)
                {
                    float btnW = MathF.Min(200.0f, stackW);
                    crashActionsRow.Direction = UIDirection.Vertical;
                    crashActionsRow.Spacing = 6.0f;
                    restartOnCrashButton.Size = new Vector2(btnW, 28.0f);
                    openConsoleOnCrashButton.Size = new Vector2(btnW, 28.0f);
                    crashActionsRow.Size = new Vector2(btnW, 62.0f);
                }
                else
                {
                    float gap = 8.0f;
                    float restartW = MathF.Min(124.0f, (stackW - gap) * 0.48f);
                    float consoleW = MathF.Min(136.0f, (stackW - gap) * 0.52f);
                    crashActionsRow.Direction = UIDirection.Horizontal;
                    crashActionsRow.Spacing = gap;
                    restartOnCrashButton.Size = new Vector2(restartW, 28.0f);
                    openConsoleOnCrashButton.Size = new Vector2(consoleW, 28.0f);
                    crashActionsRow.Size = new Vector2(restartW + gap + consoleW, 28.0f);
                }

                emptyBody.Size = new Vector2(MathF.Max(120.0f, stackW - 24.0f), 0.0f);
                base.Arrange(content);

                // If the wrapped crash details exceed available height, trim body before clamping so buttons stay visible.
                if (centerStack.Bounds.Height > safe.Height)
                {
                    float fixedH = emptyTitle.Bounds.Height + crashActionsRow.Bounds.Height + centerStack.Spacing * 2.0f;
                    float availBodyH = safe.Height - fixedH;
                    if (availBodyH < 18.0f)
                    {
                        emptyBody.Visible = false;
                        emptyBody.Size = new Vector2(emptyBody.Size.X, 0.0f);
                    }
                    else
                    {
                        emptyBody.Size = new Vector2(emptyBody.Size.X, availBodyH);
                    }
                    base.Arrange(content);
                }

                ClampCenterStackInside(safe);
                return;
            }

            emptyTitle.Align = Origin.Center;
            emptyTitle.TextScale = 0.22f;
            emptyTitle.Size = new Vector2(0.0f, 28.0f);
            emptyBody.Size = new Vector2(MathF.Max(120.0f, stackW - 40.0f), 0.0f);
            base.Arrange(content);
            ClampCenterStackInside(safe);
        }

        private void ArrangeCompactCrashBanner(UIRect content)
        {
            float padX = MathF.Min(8.0f, MathF.Max(2.0f, content.Width * 0.03f));
            float padY = MathF.Min(4.0f, MathF.Max(1.0f, content.Height * 0.08f));
            UIRect safe = content.Shrink(new UIEdges(padX, padY));
            if (safe.IsEmpty)
                safe = content;

            emptyTitle.Visible = true;
            emptyTitle.Align = Origin.Left;
            emptyTitle.TextScale = safe.Height < 44.0f ? 0.145f : 0.17f;
            emptyBody.Visible = false;
            crashActionsRow.Visible = true;
            crashActionsRow.Direction = UIDirection.Horizontal;
            restartOnCrashButton.Visible = true;
            openConsoleOnCrashButton.Visible = true;

            float availW = safe.Width;
            float gap = availW < 180.0f ? 3.0f : 6.0f;
            float titleW = MathF.Min(MathF.Max(42.0f, availW * 0.25f), MathF.Max(0.0f, availW - 2.0f * gap - 96.0f));
            float buttonsBudget = MathF.Max(0.0f, availW - titleW - 2.0f * gap);
            float restartW = MathF.Min(116.0f, buttonsBudget * 0.46f);
            float consoleW = MathF.Min(132.0f, MathF.Max(0.0f, buttonsBudget - restartW));
            float rowH = Math.Clamp(safe.Height - 2.0f, 16.0f, 26.0f);

            emptyTitle.Size = new Vector2(titleW, rowH);
            restartOnCrashButton.Size = new Vector2(restartW, rowH);
            openConsoleOnCrashButton.Size = new Vector2(consoleW, rowH);
            crashActionsRow.Spacing = gap;
            crashActionsRow.Size = new Vector2(restartW + gap + consoleW, rowH);
            centerStack.Size = safe.Size;

            base.Arrange(safe);

            float cy = safe.Center.Y;
            float x = safe.Min.X;
            float halfH = rowH * 0.5f;
            var titleRect = new UIRect(new Vector2(x, cy - halfH), new Vector2(x + titleW, cy + halfH));
            x += titleW + gap;
            var restartRect = new UIRect(new Vector2(x, cy - halfH), new Vector2(x + restartW, cy + halfH));
            x += restartW + gap;
            var consoleRect = new UIRect(new Vector2(x, cy - halfH), new Vector2(MathF.Min(safe.Max.X, x + consoleW), cy + halfH));
            var actionsRect = new UIRect(restartRect.Min, consoleRect.Max);

            centerStack.ArrangeTree(safe);
            emptyTitle.ArrangeTree(titleRect);
            emptyBody.ArrangeTree(default);
            crashActionsRow.ArrangeTree(actionsRect);
            restartOnCrashButton.ArrangeTree(restartRect);
            openConsoleOnCrashButton.ArrangeTree(consoleRect);
        }

        private void ClampCenterStackInside(UIRect safe)
        {
            UIRect cb = centerStack.Bounds;
            if (cb.IsEmpty)
                return;
            if (cb.Min.X >= safe.Min.X && cb.Max.X <= safe.Max.X && cb.Min.Y >= safe.Min.Y && cb.Max.Y <= safe.Max.Y)
                return;

            float w = MathF.Min(cb.Width, safe.Width);
            float h = MathF.Min(cb.Height, safe.Height);
            float cx = Math.Clamp(cb.Center.X, safe.Min.X + w * 0.5f, safe.Max.X - w * 0.5f);
            float cy = Math.Clamp(cb.Center.Y, safe.Min.Y + h * 0.5f, safe.Max.Y - h * 0.5f);
            centerStack.ArrangeTree(UIRect.FromCenter(new Vector2(cx, cy), new Vector2(w, h)));
        }

        internal UIRect ComputeCrashCardBounds(UIRect viewportBounds)
        {
            if (viewportBounds.IsEmpty || centerStack.Bounds.IsEmpty)
                return default;

            float padX = wasCompactCrashBanner ? 3.0f : 6.0f;
            float padY = wasCompactCrashBanner ? 2.0f : 6.0f;
            UIRect safe = viewportBounds.Shrink(new UIEdges(
                MathF.Min(padX, viewportBounds.Width * 0.05f),
                MathF.Min(padY, viewportBounds.Height * 0.05f)));
            if (safe.IsEmpty)
                safe = viewportBounds;

            UIRect cb = centerStack.Bounds;
            if (wasCompactCrashBanner)
                return safe;

            float maxCardW = MathF.Min(560.0f, safe.Width);
            float cardW = MathF.Min(maxCardW, cb.Width + 56.0f);
            float minX = Math.Clamp(cb.Center.X - cardW * 0.5f, safe.Min.X, safe.Max.X - cardW);
            float maxX = MathF.Min(safe.Max.X, minX + cardW);
            float minY = MathF.Max(safe.Min.Y, cb.Min.Y - 20.0f);
            float maxY = MathF.Min(safe.Max.Y, cb.Max.Y + 20.0f);
            return new UIRect(new Vector2(minX, minY), new Vector2(maxX, maxY));
        }

        public void OnTextureUpdated() => Interlocked.Increment(ref textureRevision);

        public void UpdateDrawRect(UIRect rect) => currentDrawRect = rect;

        public void UpdateOverlayState(HorizonSessionState state, string? crashMessage, bool hasTexture)
        {
            isCrashedState = state == HorizonSessionState.Crashed;
            bool showPlaceholder = !hasTexture || isCrashedState;
            emptyTitle.Visible = showPlaceholder;
            emptyBody.Visible = showPlaceholder && !(isCrashedState && Bounds.Height is > 0.0f and < 120.0f);
            crashActionsRow.Visible = isCrashedState;
            restartOnCrashButton.Visible = isCrashedState;
            openConsoleOnCrashButton.Visible = isCrashedState;
            if (!showPlaceholder)
                return;

            if (isCrashedState)
            {
                emptyTitle.Color = null;
                emptyTitle.InkRole = UIInkRole.Primary;
                emptyBody.Color = null;
                emptyBody.InkRole = UIInkRole.Secondary;
                emptyBody.Dim = false;
            }
            else
            {
                emptyTitle.InkRole = UIInkRole.Default;
                emptyBody.InkRole = UIInkRole.Default;
                emptyTitle.Color = new Vector4(0.95f, 0.96f, 0.98f, 1.0f);
                emptyBody.Color = new Vector4(0.76f, 0.79f, 0.84f, 1.0f);
                emptyBody.Dim = false;
            }

            emptyTitle.Text = state == HorizonSessionState.Crashed
                ? said("horizon.status_crashed")
                : said("horizon.empty_title");

            emptyBody.Text = state switch
            {
                HorizonSessionState.Building => said("horizon.status_building"),
                HorizonSessionState.Starting => said("horizon.status_starting"),
                HorizonSessionState.Crashed => string.IsNullOrWhiteSpace(crashMessage)
                    ? said("horizon.status_crashed")
                    : crashMessage,
                _ => said("horizon.empty_help")
            };
        }

        protected override void OnSkinChanged(UISkin skin)
        {
            base.OnSkinChanged(skin);
            if (isCrashedState)
            {
                emptyTitle.Color = null;
                emptyTitle.InkRole = UIInkRole.Primary;
                emptyBody.Color = null;
                emptyBody.InkRole = UIInkRole.Secondary;
                emptyBody.Dim = false;
            }
        }

        protected override void Paint(UIDrawList list)
        {
            list.PushClip(Bounds);
            try
            {
                list.Box(Bounds, new Vector4(0.03f, 0.035f, 0.045f, 1.0f));

                Texture? tex = owner.ActiveTexture;
                bool isRunningOrPaused = owner.host.State is HorizonSessionState.Running or HorizonSessionState.Paused;
                if (tex is not null && tex.Handle != 0 && !currentDrawRect.IsEmpty && !isCrashedState)
                {
                    // Preserve texture aspect ratio whenever the live render target lags a dock/viewport resize so frames never stretch.
                    UIRect imageRect = currentDrawRect;
                    if (tex.Width > 0 && tex.Height > 0 && currentDrawRect.Width > 1.0f && currentDrawRect.Height > 1.0f)
                    {
                        float texAspect = (float)tex.Width / tex.Height;
                        float rectAspect = currentDrawRect.Width / currentDrawRect.Height;
                        if (MathF.Abs(texAspect - rectAspect) / MathF.Max(texAspect, rectAspect) > 0.02f)
                        {
                            float fitW = currentDrawRect.Width;
                            float fitH = fitW / texAspect;
                            if (fitH > currentDrawRect.Height)
                            {
                                fitH = currentDrawRect.Height;
                                fitW = fitH * texAspect;
                            }
                            imageRect = UIRect.FromCenter(currentDrawRect.Center, new Vector2(fitW, fitH));
                        }
                    }
                    list.Image(tex, imageRect, Vector4.One);
                    PaintGizmoOverlay(list);
                    if (IsFocused)
                        list.Frame(imageRect, 1.5f, list.Skin.AccentColor);
                }
                else if (isCrashedState && !centerStack.Bounds.IsEmpty)
                {
                    UIRect card = ComputeCrashCardBounds(Bounds);
                    if (!card.IsEmpty)
                    {
                        var (cardFill, cardBorder) = CrashCardColors(list.Skin);
                        list.Box(card, cardFill);
                        list.RoundOutline(card, list.Skin.CornerRadius, 1.5f, cardBorder);
                    }
                }
                else if (IsFocused)
                {
                    list.Frame(Bounds, 1.5f, list.Skin.AccentColor);
                }

                if (isRunningOrPaused && !isCrashedState && Bounds.Width > 180.0f && Bounds.Height > 60.0f)
                    PaintInputHintPill(list);
                else
                    lastHintPillRect = default;
            }
            finally
            {
                list.PopClip();
            }
        }

        private void PaintInputHintPill(UIDrawList list)
        {
            UIRect canvasRect = currentDrawRect.IsEmpty ? Bounds : currentDrawRect;
            if (canvasRect.Width < 160.0f || canvasRect.Height < 48.0f)
            {
                lastHintPillRect = default;
                return;
            }

            UISkin skin = list.Skin;
            UISkinTokens tokens = skin.Tokens;
            bool gizmoPicking = owner.gizmoMode != HorizonGizmoMode.Off;
            string hint = ViewportInputHintText(IsFocused, owner.gizmoMode);
            const float textScale = 0.115f;
            float textW = skin.Font.MeasureLine(hint, textScale, UITextStyle.None, default);
            float pillW = MathF.Min(canvasRect.Width - 16.0f, textW + 20.0f);
            const float pillH = 22.0f;
            var center = new Vector2(canvasRect.Center.X, canvasRect.Min.Y + 12.0f + pillH * 0.5f);
            UIRect pill = UIRect.FromCenter(center, new Vector2(pillW, pillH));
            lastHintPillRect = pill;
            UISurfaceRecipe overlay = tokens.ResolveSurface(UISurfaceRole.Overlay);
            float pillRadius = tokens.IsSquare ? 0.0f : pillH * 0.5f;
            list.RoundRect(pill, pillRadius, overlay.Fill with { W = MathF.Max(overlay.Fill.W, 0.84f) });
            Vector4 border = gizmoPicking
                ? skin.AccentColor with { W = 0.85f }
                : tokens.GlassEdge;
            list.RoundOutline(pill, pillRadius, gizmoPicking ? 1.25f : tokens.Metrics.BorderWidth, border);
            list.Text(hint, pill, Origin.Center, textScale, tokens.ResolveInk(UIInkRole.Primary));
        }

        private readonly List<(float UiX, bool IsOrigin)> gridVerticalScratch = [];
        private readonly List<(float UiY, bool IsOrigin)> gridHorizontalScratch = [];

        public void UpdateHoveredHandle()
        {
            if (owner.gizmoMode == HorizonGizmoMode.Off || IsDraggingGizmo || Module is not { } mod || owner.latestGizmoState is not { Found: true } gz)
            {
                if (hoveredHandle != HorizonGizmoHandle.None)
                {
                    hoveredHandle = HorizonGizmoHandle.None;
                    OnTextureUpdated();
                    owner.requestRedraw();
                }
                return;
            }

            Vector2 localPt = mod.ToLocal(mod.Compositor.Pointer.Position);
            UIRect rect = currentDrawRect.IsEmpty ? Bounds : currentDrawRect;
            HorizonGizmoHandle next = HorizonGizmoHandle.None;
            if (rect.Contains(localPt))
            {
                int gw = owner.host.FrameWidth > 0 ? owner.host.FrameWidth : Math.Max(1, (int)MathF.Round(rect.Width));
                int gh = owner.host.FrameHeight > 0 ? owner.host.FrameHeight : Math.Max(1, (int)MathF.Round(rect.Height));
                Vector2 centerUi = GameScreenToUiPoint(gz.ScreenX, gz.ScreenY, rect, gw, gh);
                UIRect? rectUi = owner.gizmoMode == HorizonGizmoMode.Rect ? ComputeEntityRectUi(gz, centerUi, rect, gw, gh) : null;
                var (axUi, ayUi, azUi) = ComputeGizmoUiAxes(gz, rect, gw, gh);
                next = HitTestGizmoHandle(localPt, centerUi, owner.gizmoMode, gz.Is3D, axUi, ayUi, azUi, rectUi: rectUi);
            }

            if (next != hoveredHandle)
            {
                hoveredHandle = next;
                OnTextureUpdated();
                owner.requestRedraw();
            }
        }

        private static void DrawAxisSegment(UIDrawList list, Vector2 start, Vector2 dir, float length, float thickness, Vector4 color)
        {
            int steps = Math.Max(4, (int)MathF.Ceiling(length / 3.0f));
            for (int i = 0; i < steps; i++)
            {
                float t = (i + 0.5f) / steps;
                Vector2 pt = start + dir * (t * length);
                list.Rect(UIRect.FromCenter(pt, new Vector2(thickness, thickness)), color);
            }
        }

        private static void DrawAxisArrow(UIDrawList list, Vector2 center, Vector2 dir, float armLength, Vector4 color)
        {
            float shaftEnd = armLength - 8.0f;
            DrawAxisSegment(list, center, dir, shaftEnd, 3.0f, color);
            for (int step = 0; step < 6; step++)
            {
                float t = step / 5.0f;
                float size = 9.0f * (1.0f - t) + 2.0f;
                Vector2 tipPt = center + dir * (shaftEnd + step * 1.8f);
                list.Rect(UIRect.FromCenter(tipPt, new Vector2(size, size)), color);
            }
        }

        private void PaintGizmoOverlay(UIDrawList list)
        {
            if (owner.gizmoMode == HorizonGizmoMode.Off)
                return;

            int gw = owner.host.FrameWidth > 0 ? owner.host.FrameWidth : Math.Max(1, (int)MathF.Round(currentDrawRect.Width));
            int gh = owner.host.FrameHeight > 0 ? owner.host.FrameHeight : Math.Max(1, (int)MathF.Round(currentDrawRect.Height));

            // World-aligned 2D editor grid overlay when Grid & Snap is active
            if (owner.gridSnapEnabled && currentDrawRect.Width > 32.0f && currentDrawRect.Height > 32.0f)
            {
                double refWX = 0.0, refWY = 0.0;
                double refSX = gw * 0.5, refSY = gh * 0.5;
                double uppX = owner.sceneCameraActive && owner.sceneCameraZoom > 1e-4 ? owner.sceneCameraZoom : 1.0;
                double uppY = uppX;
                if (owner.latestGizmoState is { Found: true, Is3D: false } gridGz)
                {
                    refWX = gridGz.WorldX;
                    refWY = gridGz.WorldY;
                    refSX = gridGz.ScreenX;
                    refSY = gridGz.ScreenY;
                    uppX = gridGz.UnitsPerPixelX;
                    uppY = gridGz.UnitsPerPixelY;
                }
                else if (owner.sceneCameraActive)
                {
                    refWX = owner.sceneCameraWorldX;
                    refWY = owner.sceneCameraWorldY;
                }

                ComputeWorldAlignedGridLines(
                    currentDrawRect, gw, gh, owner.gridSize,
                    refWX, refWY, refSX, refSY, uppX, uppY,
                    gridVerticalScratch, gridHorizontalScratch);

                Vector4 minorCol = list.Skin.Tokens.ResolveInk(UIInkRole.Muted) with { W = 0.14f };
                Vector4 originCol = list.Skin.Tokens.ResolveInk(UIInkRole.Secondary) with { W = 0.30f };
                for (int i = 0; i < gridVerticalScratch.Count; i++)
                {
                    (float gx, bool isOrigin) = gridVerticalScratch[i];
                    list.Rect(new UIRect(new Vector2(gx, currentDrawRect.Min.Y), new Vector2(gx + (isOrigin ? 1.5f : 1.0f), currentDrawRect.Max.Y)), isOrigin ? originCol : minorCol);
                }
                for (int i = 0; i < gridHorizontalScratch.Count; i++)
                {
                    (float gy, bool isOrigin) = gridHorizontalScratch[i];
                    list.Rect(new UIRect(new Vector2(currentDrawRect.Min.X, gy), new Vector2(currentDrawRect.Max.X, gy + (isOrigin ? 1.5f : 1.0f))), isOrigin ? originCol : minorCol);
                }
            }

            if (owner.latestGizmoState is not { Found: true } gz)
                return;

            Vector2 c = GameScreenToUiPoint(gz.ScreenX, gz.ScreenY, currentDrawRect, gw, gh);
            if (!currentDrawRect.Contains(c))
                return;

            var colorX = hoveredHandle is HorizonGizmoHandle.AxisX or HorizonGizmoHandle.ScaleX or HorizonGizmoHandle.RotatePitch
                || draggingHandle is HorizonGizmoHandle.AxisX or HorizonGizmoHandle.ScaleX or HorizonGizmoHandle.RotatePitch
                ? new Vector4(1.0f, 0.56f, 0.56f, 1.0f) : new Vector4(0.95f, 0.28f, 0.28f, 0.95f);
            var colorY = hoveredHandle is HorizonGizmoHandle.AxisY or HorizonGizmoHandle.ScaleY
                || draggingHandle is HorizonGizmoHandle.AxisY or HorizonGizmoHandle.ScaleY
                ? new Vector4(0.55f, 1.0f, 0.60f, 1.0f) : new Vector4(0.32f, 0.90f, 0.38f, 0.95f);
            var colorZ = hoveredHandle is HorizonGizmoHandle.AxisZ or HorizonGizmoHandle.ScaleZ or HorizonGizmoHandle.RotateRoll
                || draggingHandle is HorizonGizmoHandle.AxisZ or HorizonGizmoHandle.ScaleZ or HorizonGizmoHandle.RotateRoll
                ? new Vector4(0.56f, 0.78f, 1.0f, 1.0f) : new Vector4(0.26f, 0.54f, 0.96f, 0.95f);
            var colorRing = hoveredHandle == HorizonGizmoHandle.RotateRing || draggingHandle == HorizonGizmoHandle.RotateRing
                ? new Vector4(0.62f, 0.92f, 1.0f, 1.0f) : new Vector4(0.35f, 0.72f, 1.0f, 0.92f);
            var colorCenter = hoveredHandle is HorizonGizmoHandle.Center or HorizonGizmoHandle.ScaleUniform || draggingHandle is HorizonGizmoHandle.Center or HorizonGizmoHandle.ScaleUniform
                ? new Vector4(1.0f, 0.96f, 0.55f, 1.0f) : new Vector4(1.0f, 0.88f, 0.25f, 0.95f);

            if (owner.gizmoMode == HorizonGizmoMode.Rect)
            {
                UIRect r = ComputeEntityRectUi(gz, c, currentDrawRect, gw, gh);
                Vector4 accent = list.Skin.AccentColor;
                list.Frame(r, 1.5f, accent);
                (HorizonGizmoHandle Handle, Vector2 Pt)[] pts =
                [
                    (HorizonGizmoHandle.RectNW, new Vector2(r.Min.X, r.Max.Y)),
                    (HorizonGizmoHandle.RectNE, new Vector2(r.Max.X, r.Max.Y)),
                    (HorizonGizmoHandle.RectSW, new Vector2(r.Min.X, r.Min.Y)),
                    (HorizonGizmoHandle.RectSE, new Vector2(r.Max.X, r.Min.Y)),
                    (HorizonGizmoHandle.RectN, new Vector2(r.Center.X, r.Max.Y)),
                    (HorizonGizmoHandle.RectS, new Vector2(r.Center.X, r.Min.Y)),
                    (HorizonGizmoHandle.RectW, new Vector2(r.Min.X, r.Center.Y)),
                    (HorizonGizmoHandle.RectE, new Vector2(r.Max.X, r.Center.Y))
                ];
                for (int i = 0; i < pts.Length; i++)
                {
                    bool active = draggingHandle == pts[i].Handle || hoveredHandle == pts[i].Handle;
                    float sz = active ? 10.0f : 8.0f;
                    UIRect box = UIRect.FromCenter(pts[i].Pt, new Vector2(sz, sz));
                    list.Rect(box, active ? accent : new Vector4(0.96f, 0.97f, 0.99f, 1.0f));
                    list.Frame(box, 1.25f, accent);
                }
                PaintDeltaHudPill(list, new Vector2(r.Center.X, r.Max.Y + 18.0f));
                return;
            }

            if (owner.gizmoMode == HorizonGizmoMode.Rotate)
            {
                const float r = 44.0f;
                if (gz.Is3D)
                {
                    float rPitch = r * 0.68f;
                    float rRoll = r * 1.32f;
                    list.RoundOutline(UIRect.FromCenter(c, new Vector2(rPitch * 2.0f, rPitch * 2.0f)), rPitch, 2.2f, colorX);
                    list.RoundOutline(UIRect.FromCenter(c, new Vector2(r * 2.0f, r * 2.0f)), r, 2.5f, colorRing);
                    list.RoundOutline(UIRect.FromCenter(c, new Vector2(rRoll * 2.0f, rRoll * 2.0f)), rRoll, 2.2f, colorZ);
                    PaintDeltaHudPill(list, new Vector2(c.X, c.Y + rRoll + 18.0f));
                }
                else
                {
                    list.RoundOutline(UIRect.FromCenter(c, new Vector2(r * 2.0f, r * 2.0f)), r, 2.5f, colorRing);
                    PaintDeltaHudPill(list, new Vector2(c.X, c.Y + r + 18.0f));
                }
                return;
            }

            const float arm = 56.0f;
            var (axUi, ayUi, azUi) = ComputeGizmoUiAxes(gz, currentDrawRect, gw, gh);
            if (owner.gizmoMode == HorizonGizmoMode.Move)
            {
                if (gz.Is3D)
                {
                    DrawAxisArrow(list, c, axUi, arm, colorX);
                    DrawAxisArrow(list, c, ayUi, arm, colorY);
                    DrawAxisArrow(list, c, azUi, arm, colorZ);
                }
                else
                {
                    const float shaftEnd = arm - 8.0f;
                    list.Rect(new UIRect(new Vector2(c.X, c.Y - 1.5f), new Vector2(c.X + shaftEnd, c.Y + 1.5f)), colorX);
                    list.Rect(new UIRect(new Vector2(c.X - 1.5f, c.Y), new Vector2(c.X + 1.5f, c.Y + shaftEnd)), colorY);

                    // Stepped arrowheads along +X and +Y so Move axes are unmistakably distinct from Scale end-caps.
                    for (int step = 0; step < 6; step++)
                    {
                        float t = step / 5.0f;
                        float half = 5.5f * (1.0f - t) + 0.75f;
                        float x0 = c.X + shaftEnd + step * 2.0f;
                        list.Rect(new UIRect(new Vector2(x0, c.Y - half), new Vector2(x0 + 2.2f, c.Y + half)), colorX);

                        float y0 = c.Y + shaftEnd + step * 2.0f;
                        list.Rect(new UIRect(new Vector2(c.X - half, y0), new Vector2(c.X + half, y0 + 2.2f)), colorY);
                    }
                }
            }
            else
            {
                if (gz.Is3D)
                {
                    DrawAxisSegment(list, c, axUi, arm, 3.0f, colorX);
                    DrawAxisSegment(list, c, ayUi, arm, 3.0f, colorY);
                    DrawAxisSegment(list, c, azUi, arm, 3.0f, colorZ);
                    list.Rect(UIRect.FromCenter(c + axUi * arm, new Vector2(10.0f, 10.0f)), colorX);
                    list.Rect(UIRect.FromCenter(c + ayUi * arm, new Vector2(10.0f, 10.0f)), colorY);
                    list.Rect(UIRect.FromCenter(c + azUi * arm, new Vector2(10.0f, 10.0f)), colorZ);
                }
                else
                {
                    list.Rect(new UIRect(new Vector2(c.X, c.Y - 1.5f), new Vector2(c.X + arm, c.Y + 1.5f)), colorX);
                    list.Rect(new UIRect(new Vector2(c.X - 1.5f, c.Y), new Vector2(c.X + 1.5f, c.Y + arm)), colorY);
                    list.Rect(UIRect.FromCenter(new Vector2(c.X + arm, c.Y), new Vector2(10.0f, 10.0f)), colorX);
                    list.Rect(UIRect.FromCenter(new Vector2(c.X, c.Y + arm), new Vector2(10.0f, 10.0f)), colorY);
                }
            }
            list.Rect(UIRect.FromCenter(c, new Vector2(10.0f, 10.0f)), colorCenter);
            PaintDeltaHudPill(list, new Vector2(c.X, c.Y + arm + 18.0f));
        }

        private void PaintDeltaHudPill(UIDrawList list, Vector2 anchor)
        {
            if (string.IsNullOrEmpty(dragDeltaHudText))
                return;

            const float textScale = 0.115f;
            float w = list.Skin.Font.MeasureLine(dragDeltaHudText, textScale, UITextStyle.None, default) + 14.0f;
            UIRect pill = UIRect.FromCenter(anchor, new Vector2(w, 20.0f));
            var surf = list.Skin.Tokens.ResolveSurface(UISurfaceRole.Raised);
            list.RoundRect(pill, 4.0f, surf.Fill with { W = 0.94f });
            list.RoundOutline(pill, 4.0f, 1.0f, list.Skin.AccentColor);
            list.Text(dragDeltaHudText, pill, Origin.Center, textScale, list.Skin.Tokens.ResolveInk(UIInkRole.Primary));
        }

        protected override void OnPointerDown(Vector2 point)
        {
            UIRect rect = currentDrawRect.IsEmpty ? Bounds : currentDrawRect;
            int gw = owner.host.FrameWidth > 0 ? owner.host.FrameWidth : Math.Max(1, (int)MathF.Round(rect.Width));
            int gh = owner.host.FrameHeight > 0 ? owner.host.FrameHeight : Math.Max(1, (int)MathF.Round(rect.Height));

            // Space+Left drag pans the detached 2D Scene Camera when Scene View is active
            if (owner.sceneCameraActive && GameEngine.Instance?.Input.Keyboard.IsDown(InputKey.Space) == true)
            {
                panningSceneCamera = true;
                panLastUi = point;
                return;
            }

            if (owner.gizmoMode != HorizonGizmoMode.Off)
            {
                if (!lastHintPillRect.IsEmpty && lastHintPillRect.Contains(point))
                {
                    pressedForEditorPicking = true;
                    owner.SetGizmoMode(HorizonGizmoMode.Off);
                    Focus();
                    owner.host.SetViewportFocus(true);
                    owner.RefreshChrome();
                    return;
                }

                if (IsFocused)
                {
                    Unfocus();
                    owner.host.SetViewportFocus(false);
                    owner.RefreshChrome();
                }

                pressedForEditorPicking = true;
                if (owner.latestGizmoState is { Found: true } gz && owner.host.Bridge is { IsConnected: true })
                {
                    Vector2 centerUi = GameScreenToUiPoint(gz.ScreenX, gz.ScreenY, rect, gw, gh);
                    UIRect? rectUi = owner.gizmoMode == HorizonGizmoMode.Rect ? ComputeEntityRectUi(gz, centerUi, rect, gw, gh) : null;
                    var (axUi, ayUi, azUi) = ComputeGizmoUiAxes(gz, rect, gw, gh);
                    HorizonGizmoHandle hit = HitTestGizmoHandle(point, centerUi, owner.gizmoMode, gz.Is3D, axUi, ayUi, azUi, rectUi: rectUi);
                    if (hit != HorizonGizmoHandle.None)
                    {
                        draggingHandle = hit;
                        dragStartState = gz;
                        dragStartUi = point;
                        dragCenterUi = centerUi;
                        dragDeltaHudText = null;
                        return;
                    }
                }

                if (owner.host.Bridge is { IsConnected: true } pickBridge
                    && TryMapPointer(point, out Vector2 pickPos))
                {
                    owner.RequestPickEntityAsync(pickBridge, pickPos.X, pickPos.Y, gw, gh);
                }
                return;
            }

            pressedForEditorPicking = false;
            bool gained = !IsFocused;
            Focus();
            if (gained)
            {
                owner.host.SetViewportFocus(true);
                owner.RefreshChrome();
            }

            if (TryMapPointer(point, out Vector2 gamePos))
            {
                owner.host.ForwardInput(new InputEvent
                {
                    Kind = InputEventKind.PointerDown,
                    Timestamp = Stopwatch.GetTimestamp(),
                    PointerKind = PointerKind.Mouse,
                    Button = InputMouseButton.Left,
                    Position = gamePos,
                    Modifiers = CurrentKeyModifiers(),
                    HasModifierSnapshot = true
                });
            }
        }

        protected override void OnPointerDrag(Vector2 point)
        {
            if (panningSceneCamera)
            {
                UIRect rect = currentDrawRect.IsEmpty ? Bounds : currentDrawRect;
                int gw = owner.host.FrameWidth > 0 ? owner.host.FrameWidth : Math.Max(1, (int)MathF.Round(rect.Width));
                int gh = owner.host.FrameHeight > 0 ? owner.host.FrameHeight : Math.Max(1, (int)MathF.Round(rect.Height));
                double uppX = owner.latestGizmoState?.UnitsPerPixelX is > 0.0 and var ux ? ux : owner.sceneCameraZoom;
                double uppY = owner.latestGizmoState?.UnitsPerPixelY is > 0.0 and var uy ? uy : owner.sceneCameraZoom;
                float scaleX = rect.Width > 0 ? gw / rect.Width : 1.0f;
                float scaleY = rect.Height > 0 ? gh / rect.Height : 1.0f;
                double dxWorld = -(point.X - panLastUi.X) * scaleX * uppX;
                double dyWorld = -(point.Y - panLastUi.Y) * scaleY * uppY;
                panLastUi = point;
                if (Math.Abs(dxWorld) > 1e-4 || Math.Abs(dyWorld) > 1e-4)
                    owner.PanSceneCameraByWorld(dxWorld, dyWorld);
                return;
            }

            if (draggingHandle != HorizonGizmoHandle.None && dragStartState is { Found: true } startState
                && owner.host.Bridge is { IsConnected: true } bridge)
            {
                UIRect rect = currentDrawRect.IsEmpty ? Bounds : currentDrawRect;
                int gw = owner.host.FrameWidth > 0 ? owner.host.FrameWidth : Math.Max(1, (int)MathF.Round(rect.Width));
                int gh = owner.host.FrameHeight > 0 ? owner.host.FrameHeight : Math.Max(1, (int)MathF.Round(rect.Height));
                GizmoDragTransformResult delta = ComputeGizmoDragTransform3D(
                    draggingHandle, startState, dragStartUi, point, dragCenterUi, rect, gw, gh,
                    gridSnap: owner.gridSnapEnabled ? owner.gridSize : 0.0f,
                    angleSnap: owner.gridSnapEnabled ? owner.angleSnapDegrees : 0.0f);

                dragDeltaHudText = delta.Pitch.HasValue
                    ? $"Pitch: {delta.Pitch.Value:0.#} deg"
                    : delta.Roll.HasValue
                        ? $"Roll: {delta.Roll.Value:0.#} deg"
                        : delta.Rotation.HasValue
                            ? $"Rot: {delta.Rotation.Value:0.#} deg"
                            : (delta.ScaleX.HasValue || delta.ScaleY.HasValue || delta.ScaleZ.HasValue)
                                ? (startState.Is3D
                                    ? $"Scale: {(delta.ScaleX ?? (float)startState.ScaleX):0.##}, {(delta.ScaleY ?? (float)startState.ScaleY):0.##}, {(delta.ScaleZ ?? (float)startState.ScaleZ):0.##}"
                                    : $"Size: {(delta.ScaleX ?? (float)startState.ScaleX):0.#} x {(delta.ScaleY ?? (float)startState.ScaleY):0.#}")
                                : (startState.Is3D || delta.WorldZ.HasValue
                                    ? $"Pos: {(delta.WorldX ?? (float)startState.WorldX):0.##}, {(delta.WorldY ?? (float)startState.WorldY):0.##}, {(delta.WorldZ ?? (float)startState.WorldZ):0.##}"
                                    : $"Pos: {(delta.WorldX ?? (float)startState.WorldX):0.#}, {(delta.WorldY ?? (float)startState.WorldY):0.#}");

                owner.RequestApplyGizmoAsync(bridge, startState, delta);
                owner.requestRedraw();
                return;
            }

            if (owner.gizmoMode != HorizonGizmoMode.Off)
                return;

            if (TryMapPointer(point, out Vector2 gamePos))
            {
                owner.host.ForwardInput(new InputEvent
                {
                    Kind = InputEventKind.PointerMove,
                    Timestamp = Stopwatch.GetTimestamp(),
                    PointerKind = PointerKind.Mouse,
                    Position = gamePos,
                    Modifiers = CurrentKeyModifiers(),
                    HasModifierSnapshot = true
                });
            }
        }

        protected override void OnPointerUp(Vector2 point)
        {
            if (panningSceneCamera)
            {
                panningSceneCamera = false;
                return;
            }

            if (draggingHandle != HorizonGizmoHandle.None)
            {
                if (dragStartState is { Found: true } startState && owner.host.Bridge is { IsConnected: true } bridge)
                {
                    UIRect rect = currentDrawRect.IsEmpty ? Bounds : currentDrawRect;
                    int gw = owner.host.FrameWidth > 0 ? owner.host.FrameWidth : Math.Max(1, (int)MathF.Round(rect.Width));
                    int gh = owner.host.FrameHeight > 0 ? owner.host.FrameHeight : Math.Max(1, (int)MathF.Round(rect.Height));
                    GizmoDragTransformResult delta = ComputeGizmoDragTransform3D(
                        draggingHandle, startState, dragStartUi, point, dragCenterUi, rect, gw, gh,
                        gridSnap: owner.gridSnapEnabled ? owner.gridSize : 0.0f,
                        angleSnap: owner.gridSnapEnabled ? owner.angleSnapDegrees : 0.0f);
                    long entityId = startState.Id;
                    owner.MarkSceneDirty();

                    if ((delta.Pitch.HasValue || delta.Roll.HasValue) && startState.TransformId > 0)
                    {
                        long transformId = startState.TransformId;
                        var parentRot = new Quaternion(
                            (float)startState.ParentRotX,
                            (float)startState.ParentRotY,
                            (float)startState.ParentRotZ,
                            (float)startState.ParentRotW);
                        Quaternion oldLocalQ = ComputeLocalRotationFromWorldEuler(
                            (float)startState.Rotation,
                            (float)startState.Pitch,
                            (float)startState.Roll,
                            parentRot);
                        Quaternion newLocalQ = ComputeLocalRotationFromWorldEuler(
                            delta.Rotation ?? (float)startState.Rotation,
                            delta.Pitch ?? (float)startState.Pitch,
                            delta.Roll ?? (float)startState.Roll,
                            parentRot);
                        owner.undoStack.Push(
                            $"Transform {draggingHandle}",
                            async () =>
                            {
                                long resolved = owner.undoStack.ResolveId(transformId);
                                await bridge.SetMemberAsync(resolved, null, "Rotation", QuaternionToJson(oldLocalQ)).ConfigureAwait(false);
                                owner.EnqueueUi(() => owner.gizmoPollTimer = 0.0f);
                            },
                            async () =>
                            {
                                long resolved = owner.undoStack.ResolveId(transformId);
                                await bridge.SetMemberAsync(resolved, null, "Rotation", QuaternionToJson(newLocalQ)).ConfigureAwait(false);
                                owner.EnqueueUi(() => owner.gizmoPollTimer = 0.0f);
                            });
                    }
                    else
                    {
                        float? oldX = delta.WorldX.HasValue ? (float)startState.WorldX : null;
                        float? oldY = delta.WorldY.HasValue ? (float)startState.WorldY : null;
                        float? oldZ = delta.WorldZ.HasValue ? (float)startState.WorldZ : null;
                        float? oldRot = delta.Rotation.HasValue ? (float)startState.Rotation : null;
                        float? oldSx = delta.ScaleX.HasValue ? (float)startState.ScaleX : null;
                        float? oldSy = delta.ScaleY.HasValue ? (float)startState.ScaleY : null;
                        float? oldSz = delta.ScaleZ.HasValue ? (float)startState.ScaleZ : null;
                        owner.undoStack.Push(
                            $"Transform {draggingHandle}",
                            async () =>
                            {
                                long resolved = owner.undoStack.ResolveId(entityId);
                                await bridge.ApplyGizmoTransformAsync(resolved, oldX, oldY, oldZ, oldRot, oldSx, oldSy, oldSz).ConfigureAwait(false);
                                owner.EnqueueUi(() => owner.gizmoPollTimer = 0.0f);
                            },
                            async () =>
                            {
                                long resolved = owner.undoStack.ResolveId(entityId);
                                await bridge.ApplyGizmoTransformAsync(resolved, delta.WorldX, delta.WorldY, delta.WorldZ, delta.Rotation, delta.ScaleX, delta.ScaleY, delta.ScaleZ).ConfigureAwait(false);
                                owner.EnqueueUi(() => owner.gizmoPollTimer = 0.0f);
                            });
                    }
                }

                draggingHandle = HorizonGizmoHandle.None;
                dragStartState = null;
                dragDeltaHudText = null;
                pressedForEditorPicking = false;
                owner.gizmoPollTimer = 0.0f;
                owner.requestRedraw();
                return;
            }

            if (pressedForEditorPicking || owner.gizmoMode != HorizonGizmoMode.Off)
            {
                pressedForEditorPicking = false;
                return;
            }

            if (TryMapPointer(point, out Vector2 gamePos))
            {
                owner.host.ForwardInput(new InputEvent
                {
                    Kind = InputEventKind.PointerUp,
                    Timestamp = Stopwatch.GetTimestamp(),
                    PointerKind = PointerKind.Mouse,
                    Button = InputMouseButton.Left,
                    Position = gamePos,
                    Modifiers = CurrentKeyModifiers(),
                    HasModifierSnapshot = true
                });
            }
        }

        private static InputKeyModifiers CurrentKeyModifiers()
        {
            if (GameEngine.Instance?.Input.Keyboard is not { } kb)
                return InputKeyModifiers.None;

            InputKeyModifiers mods = InputKeyModifiers.None;
            if (kb.Shift) mods |= InputKeyModifiers.Shift;
            if (kb.Control) mods |= InputKeyModifiers.Control;
            if (kb.Alt) mods |= InputKeyModifiers.Alt;
            if (kb.IsDown(InputKey.SuperLeft) || kb.IsDown(InputKey.SuperRight)) mods |= InputKeyModifiers.Super;
            return mods;
        }

        protected override bool OnScroll(float delta)
        {
            if (owner.sceneCameraActive)
            {
                owner.ZoomSceneCamera(delta > 0.0f ? 0.88 : 1.14);
                return true;
            }

            owner.host.ForwardInput(new InputEvent
            {
                Kind = InputEventKind.Scroll,
                Timestamp = Stopwatch.GetTimestamp(),
                ScrollY = delta
            });
            return true;
        }

        protected override bool OnScrollX(float delta)
        {
            owner.host.ForwardInput(new InputEvent
            {
                Kind = InputEventKind.Scroll,
                Timestamp = Stopwatch.GetTimestamp(),
                ScrollX = delta
            });
            return true;
        }

        protected override void OnKeyDown(in UIKeyPress press)
        {
            if (press.Key == InputKey.Escape && press.Shift)
            {
                Unfocus();
                owner.host.SetViewportFocus(false);
                owner.RefreshChrome();
            }
        }

        internal void EnqueuePlatformInput(in InputEvent ev, float? aspect, int gameWidth, int gameHeight)
        {
            // Left button, scroll, and Shift+Esc are handled via UIComponent / flush focus release cleanly.
            switch (ev.Kind)
            {
                case InputEventKind.KeyDown:
                case InputEventKind.KeyUp:
                    if (ev.Key == InputKey.Escape && (ev.Modifiers & InputKeyModifiers.Shift) != 0)
                    {
                        if (IsFocused)
                            rawQueue.Enqueue(ev);
                        return;
                    }
                    if (!IsFocused && owner.CanHandleEditorShortcut())
                    {
                        if (owner.gizmoMode != HorizonGizmoMode.Off
                            && ev.Key is InputKey.Q or InputKey.W or InputKey.E or InputKey.R or InputKey.T or InputKey.F
                            && (ev.Modifiers & (InputKeyModifiers.Control | InputKeyModifiers.Alt | InputKeyModifiers.Super)) == 0)
                        {
                            if (ev.Kind == InputEventKind.KeyDown)
                            {
                                if (ev.Key == InputKey.Q)
                                {
                                    owner.EnqueueUi(() =>
                                    {
                                        owner.SetGizmoMode(HorizonGizmoMode.Off);
                                        Focus();
                                        owner.host.SetViewportFocus(true);
                                        owner.RefreshChrome();
                                    });
                                }
                                else if (ev.Key == InputKey.W) owner.EnqueueUi(() => owner.SetGizmoMode(HorizonGizmoMode.Move));
                                else if (ev.Key == InputKey.E) owner.EnqueueUi(() => owner.SetGizmoMode(HorizonGizmoMode.Rotate));
                                else if (ev.Key == InputKey.R) owner.EnqueueUi(() => owner.SetGizmoMode(HorizonGizmoMode.Scale));
                                else if (ev.Key == InputKey.T) owner.EnqueueUi(() => owner.SetGizmoMode(HorizonGizmoMode.Rect));
                                else if (ev.Key == InputKey.F) owner.EnqueueUi(() => owner.FrameSelectedEntity());
                            }
                            return;
                        }
                        if (ev.Kind == InputEventKind.KeyDown)
                        {
                            bool ctrl = (ev.Modifiers & (InputKeyModifiers.Control | InputKeyModifiers.Super)) != 0;
                            if (ctrl && ev.Key == InputKey.Z && owner.undoStack.CanUndo) { _ = owner.undoStack.UndoAsync(); return; }
                            if (ctrl && ev.Key == InputKey.Y && owner.undoStack.CanRedo) { _ = owner.undoStack.RedoAsync(); return; }
                            if (ctrl && ev.Key == InputKey.D && owner.hierarchyPanel.Visible) { owner.EnqueueUi(() => owner.hierarchyPanel.DuplicateSelected()); return; }
                            if (!ctrl && ev.Key == InputKey.F2 && owner.hierarchyPanel.Visible) { owner.EnqueueUi(() => owner.hierarchyPanel.BeginRenameSelected()); return; }
                            if (!ctrl && ev.Key == InputKey.Delete && owner.hierarchyPanel.Visible) { owner.EnqueueUi(() => owner.hierarchyPanel.DeleteSelected()); return; }
                        }
                    }
                    if (IsFocused && !IsTextEditingControl(Module?.Compositor.Focus))
                        rawQueue.Enqueue(ev);
                    break;

                case InputEventKind.Text:
                case InputEventKind.Composition:
                    if (IsFocused && !IsTextEditingControl(Module?.Compositor.Focus))
                        rawQueue.Enqueue(ev);
                    break;

                case InputEventKind.PointerDown:
                case InputEventKind.PointerUp:
                    if (ev.Button != InputMouseButton.Left && IsHovered)
                        rawQueue.Enqueue(ev);
                    break;

                case InputEventKind.PointerMove:
                    if (IsHovered && !owner.ModulePointerPrimaryDown())
                        rawQueue.Enqueue(ev);
                    break;
            }
        }

        internal void FlushQueuedInput(HorizonSessionHost host)
        {
            if (owner.gizmoMode != HorizonGizmoMode.Off && IsFocused)
                Unfocus();

            bool focusedNow = IsFocused;
            if (focusedNow != wasFocused)
            {
                wasFocused = focusedNow;
                host.SetViewportFocus(focusedNow);
                owner.RefreshChrome();
            }

            if (rawQueue.IsEmpty)
                return;

            flushScratch.Clear();
            while (rawQueue.TryDequeue(out InputEvent ev))
            {
                if ((ev.Kind is InputEventKind.KeyDown or InputEventKind.KeyUp) &&
                    ev.Key == InputKey.Escape &&
                    (ev.Modifiers & InputKeyModifiers.Shift) != 0)
                {
                    if (IsFocused)
                    {
                        Unfocus();
                        wasFocused = false;
                        host.SetViewportFocus(false);
                        owner.RefreshChrome();
                    }
                    continue;
                }

                if (ev.Kind is InputEventKind.PointerDown or InputEventKind.PointerUp or InputEventKind.PointerMove)
                {
                    if (Module is not { } mod)
                        continue;

                    Vector2 local = mod.ToLocal(mod.Compositor.Pointer.Position);
                    if (!TryMapPointer(local, out Vector2 gamePos))
                        continue;

                    flushScratch.Add(ev with { Position = gamePos });
                    continue;
                }

                flushScratch.Add(ev);
            }

            if (flushScratch.Count > 0)
                host.ForwardInput(flushScratch);
        }

        private bool TryMapPointer(Vector2 uiPoint, out Vector2 gamePos)
        {
            UIRect rect = currentDrawRect.IsEmpty ? Bounds : currentDrawRect;
            int gw = owner.host.FrameWidth > 0 ? owner.host.FrameWidth : Math.Max(1, (int)MathF.Round(rect.Width));
            int gh = owner.host.FrameHeight > 0 ? owner.host.FrameHeight : Math.Max(1, (int)MathF.Round(rect.Height));
            return TryRemapPointerToGame(uiPoint, rect, gw, gh, out gamePos, out _);
        }
    }

    private void OnHostSelectionChanged(HorizonSelectionChangedEvent ev)
    {
        Volatile.Write(ref pendingExternalSelection, ev);
        wakeUi();
    }

    private void OnHostDebugStateChanged(HorizonDebugState _)
    {
        chromeNeedsRefresh = true;
        wakeUi();
        requestRedraw();
    }

    /// <summary>Optional callback to surface inspector mutation errors via Hex notices.</summary>
    public Action<string>? InspectorError { get; set; }

    /// <summary>Optional callback to display overlay status/errors via Hex notices.</summary>
    public Action<HorizonDebugOverlayResult>? OverlayUpdated { get; set; }

    internal static bool IsTextEditingControl(UIComponent? component) =>
        component is TextBox or CodeEditor || component?.TextContext is not null;

    internal static bool IsDescendantOrSelf(UIComponent? component, UIComponent? ancestor)
    {
        for (UIComponent? at = component; at is not null; at = at.Parent)
        {
            if (ReferenceEquals(at, ancestor))
                return true;
        }
        return false;
    }

    internal static bool ShouldHandleEditorShortcut(
        UIComponent? focused,
        bool keysToPopup,
        bool hasModalDialog,
        bool isSurfaceFocused,
        bool isFocusInHorizonViewportOrHierarchy,
        bool isPointerOverHorizonViewportOrHierarchy)
    {
        if (keysToPopup || hasModalDialog || isSurfaceFocused)
            return false;

        if (IsTextEditingControl(focused))
            return false;

        if (focused is not null)
            return isFocusInHorizonViewportOrHierarchy;

        return isPointerOverHorizonViewportOrHierarchy;
    }

    internal bool CanHandleEditorShortcut()
    {
        if (Module?.Compositor is not { } comp)
            return false;

        UIComponent? focused = comp.Focus;
        bool focusInScope = IsDescendantOrSelf(focused, surface)
            || IsDescendantOrSelf(focused, hierarchyPanel)
            || IsDescendantOrSelf(focused, toolbar);
        bool pointerOverScope = IsPointerOverComponent(surface)
            || IsPointerOverComponent(hierarchyPanel)
            || IsPointerOverComponent(toolbar);

        return ShouldHandleEditorShortcut(
            focused,
            comp.KeysToPopup,
            Module.Dialog is not null,
            surface.IsFocused,
            focusInScope,
            pointerOverScope);
    }

    private static bool IsPointerOverComponent(UIComponent component)
    {
        if (!component.IsShownInHierarchy || component.Module is not { } mod)
            return false;
        Vector2 local = mod.ToLocal(mod.Compositor.Pointer.Position);
        return component.Bounds.Contains(local);
    }

    private void ToggleOverlay(string overlay)
    {
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonDebugOverlayResult res = await host.SetDebugOverlayAsync(overlay).ConfigureAwait(false);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    OverlayUpdated?.Invoke(res);
                    chromeNeedsRefresh = true;
                    requestRedraw();
                });
            }
            catch
            {
            }
        });
    }

    private bool ModulePointerPrimaryDown() =>
        Module?.Compositor.Pointer.Down == true;

    private sealed class ToolbarDivider(float width = 9.0f) : UIComponent
    {
        protected override Vector2 Measure(UISkin skin) => new(width, 20.0f);

        protected override void Paint(UIDrawList list)
        {
            float cx = Bounds.Center.X;
            list.Rect(new UIRect(new Vector2(cx - 0.5f, Bounds.Min.Y + 3.0f), new Vector2(cx + 0.5f, Bounds.Max.Y - 3.0f)),
                list.Skin.Tokens.ResolveSeparator());
        }
    }

    private sealed class ViewportToolbar : Panel
    {
        private Label? status;
        private Func<float, Func<string, float>, string>? statusFormatter;
        private UIComponent[] secondaryControls = [];
        private UISkin? cachedSkin;

        public ViewportToolbar()
        {
            SurfaceRole = UISurfaceRole.PaneHeader;
        }

        public void Configure(
            Label statusLabel,
            Func<float, Func<string, float>, string> formatStatus,
            UIComponent[] secondary)
        {
            status = statusLabel;
            statusFormatter = formatStatus;
            secondaryControls = secondary;
        }

        protected override Vector2 Measure(UISkin skin)
        {
            cachedSkin = skin;
            float width = Padding.Total.X;
            int visible = 0;
            foreach (UIComponent child in ChildSpan)
            {
                if (!child.Visible || child == status || Array.IndexOf(secondaryControls, child) >= 0)
                    continue;
                width += MathF.Max(child.Size.X, child.DesiredSize.X);
                visible++;
            }
            width += Math.Max(0, visible - 1) * 4.0f;
            return new Vector2(width, TOOLBAR_HEIGHT);
        }

        protected override void Arrange(UIRect content)
        {
            const float gap = 4.0f;
            UISkin? skin = Module?.Compositor.Skin ?? cachedSkin;

            float primaryWidth = 0.0f;
            int primaryCount = 0;
            float secondaryWidth = 0.0f;
            int secondaryCount = 0;
            foreach (UIComponent child in ChildSpan)
            {
                if (child == status)
                    continue;
                bool isSec = Array.IndexOf(secondaryControls, child) >= 0;
                float w = MathF.Max(child.Size.X, child.DesiredSize.X);
                if (isSec)
                {
                    secondaryWidth += w;
                    secondaryCount++;
                }
                else
                {
                    primaryWidth += w;
                    primaryCount++;
                }
            }
            float fullNonStatusW = primaryWidth + secondaryWidth + Math.Max(0, primaryCount + secondaryCount - 1) * gap;
            bool showSecondary = fullNonStatusW <= content.Width;
            for (int i = 0; i < secondaryControls.Length; i++)
                secondaryControls[i].Visible = showSecondary;

            float leftCursor = content.Min.X;
            foreach (UIComponent child in ChildSpan)
            {
                if (child == status)
                    continue;
                if (!child.Visible)
                {
                    child.ArrangeTree(default);
                    continue;
                }

                float w = MathF.Max(child.Size.X, child.DesiredSize.X);
                float h = child.DesiredSize.Y > 0.0f ? child.DesiredSize.Y : child.Size.Y;
                h = h > 0.0f ? MathF.Min(h, content.Height) : content.Height;
                child.ArrangeTree(UIRect.FromCenter(new Vector2(leftCursor + w * 0.5f, content.Center.Y), new Vector2(w, h)));
                leftCursor += w + gap;
            }

            if (status is not null)
            {
                float statusLeft = leftCursor + 8.0f;
                float statusAvail = MathF.Max(0.0f, content.Max.X - 8.0f - statusLeft);
                float MeasureLine(string text) => skin is not null
                    ? skin.Font.MeasureLine(text, 0.13f, UITextStyle.None, default)
                    : text.Length * 6.8f;
                string fitted = statusFormatter?.Invoke(statusAvail, MeasureLine) ?? status.Text;
                if (statusAvail >= 52.0f && !string.IsNullOrEmpty(fitted))
                {
                    status.Visible = true;
                    status.Text = fitted;
                    float statusH = status.DesiredSize.Y > 0.0f ? MathF.Min(status.DesiredSize.Y, content.Height) : content.Height;
                    status.ArrangeTree(UIRect.FromCenter(new Vector2(statusLeft + statusAvail * 0.5f, content.Center.Y), new Vector2(statusAvail, statusH)));
                }
                else
                {
                    status.Visible = false;
                    status.ArrangeTree(default);
                }
            }
        }

        protected override void Paint(UIDrawList list)
        {
            UISurfaceContext host = ResolveSurfaceContext(list.Skin);
            list.Surface(Bounds, UISurfaceRole.PaneHeader, in host);
            list.Rect(new UIRect(Bounds.Min, new Vector2(Bounds.Max.X, Bounds.Min.Y + 1.0f)), list.Skin.Tokens.ResolveSeparator());
        }
    }
}
