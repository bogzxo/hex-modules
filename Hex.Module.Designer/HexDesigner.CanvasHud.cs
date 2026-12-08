using System.Numerics;
using System.Runtime.CompilerServices;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Dawn;

/// <summary>
/// Floating, skin-tokenized Canvas HUD toolbar positioned along the top of the Designer canvas.
/// Provides one-click Interactive Preview toggle, Responsive Viewport presets + orientation flip,
/// Zoom strip (- / % / + / Fit), Grid / Snap / Smart Guides / Layout Debugger toggles,
/// and contextual Multi-Select Alignment buttons.
/// </summary>
internal sealed partial class HexDesigner
{
    private CanvasHudBar? canvasHud;
    private SplitCodePane? splitCodePane;
    private readonly ConditionalWeakTable<HexDocument, StrongBox<bool>> livePreviewDocs = new();
    internal bool splitCodeMode;
    internal float splitCodeRatio = 0.42f;
    internal bool showWireframeBounds;

    internal bool LivePreviewMode => IsLivePreview(document);
    internal bool SplitCodeMode => splitCodeMode;

    private bool IsLivePreview(HexDocument doc) => livePreviewDocs.TryGetValue(doc, out StrongBox<bool>? state) && state.Value;

    private void SetLivePreview(HexDocument doc, bool enabled)
    {
        if (livePreviewDocs.TryGetValue(doc, out StrongBox<bool>? state))
            state.Value = enabled;
        else if (enabled)
            livePreviewDocs.Add(doc, new StrongBox<bool>(true));
        doc.Module.Interactive = enabled;
    }

    internal static float HudZoomPercent(float moduleScaleX, float compositorScale) =>
        moduleScaleX / MathF.Max(0.01f, compositorScale) * 100.0f;

    private void EnsureCanvasHud()
    {
        if (canvasHud is null)
        {
            canvasHud = new CanvasHudBar(this);
            canvas.Add(canvasHud);
        }
        if (splitCodePane is null)
        {
            splitCodePane = new SplitCodePane(this);
            canvas.Add(splitCodePane);
        }
    }

    internal float ActiveSplitCodeWidth(UIRect canvasBounds) =>
        splitCodeMode && canvasBounds.Width > 360.0f
            ? Math.Clamp(MathF.Round(canvasBounds.Width * splitCodeRatio), 220.0f, MathF.Max(220.0f, canvasBounds.Width - 180.0f))
            : 0.0f;

    private void UpdateCanvasHud()
    {
        EnsureCanvasHud();
        if (canvasHud is null)
            return;

        bool live = LivePreviewMode;
        if (document.Module.Interactive != live)
            document.Module.Interactive = live;

        bool visible = LayoutTools && canvas.IsShownInHierarchy && canvas.Bounds.Width > 180.0f && canvas.Bounds.Height > 80.0f;
        canvasHud.Visible = visible;
        if (visible)
        {
            float splitW = ActiveSplitCodeWidth(canvas.Bounds);
            float availW = MathF.Max(160.0f, canvas.Bounds.Width - splitW);
            canvasHud.Position = new Vector2(-splitW * 0.5f, -8.0f);
            canvasHud.SyncState(availW);
        }

        if (splitCodePane is not null)
        {
            float splitW = visible ? ActiveSplitCodeWidth(canvas.Bounds) : 0.0f;
            bool showSplit = splitW > 0.0f;
            if (!showSplit)
                FlushSplitCodeIfDocumentChanged();
            splitCodePane.Visible = showSplit;
            if (showSplit)
            {
                splitCodePane.Size = new Vector2(splitW, canvas.Bounds.Height);
                splitCodePane.SyncCodeIfUnfocused();
            }
        }
    }

    internal void FlushSplitCodeIfDocumentChanged()
    {
        if (splitCodePane is { HasPendingEdits: true, LastSyncedDoc: { } prev } && !ReferenceEquals(prev, document))
            splitCodePane.FlushToDocument(prev, silent: true);
    }

    internal void FlushSplitCodeBeforeSave()
    {
        if (splitCodePane is { HasPendingEdits: true, LastSyncedDoc: { } target } && ReferenceEquals(target, document))
            splitCodePane.FlushToDocument(target, silent: true);
    }

    internal void TickSplitCodeAutoApply(float dt)
    {
        if (splitCodeMode && splitCodePane is { Visible: true })
            splitCodePane.TickAutoApply(dt);
    }

    internal void ToggleSplitCodeMode()
    {
        splitCodeMode = !splitCodeMode;
        EnsureCanvasHud();
        if (splitCodeMode && splitCodePane is not null)
        {
            splitCodePane.Visible = true;
            splitCodePane.SyncCode(force: true);
        }
        canvasHud?.SyncState();
        context.Redraw();
    }

    internal void ToggleWireframeBounds()
    {
        showWireframeBounds = !showWireframeBounds;
        canvasHud?.SyncState();
        context.Redraw();
    }

    internal void ToggleLivePreviewMode()
    {
        bool live = !LivePreviewMode;
        SetLivePreview(document, live);
        if (live)
        {
            dragging = false;
            marqueeActive = false;
            activeGuides.Clear();
            hoveredOnCanvas = null;
            stage.HighlightGrips = UIResize.None;
            stage.HighlightLitGrips = UIResize.None;
            context.Notices.Say("Interactive Preview ON — test buttons, toggles, dropdowns & scrolling live");
        }
        else
        {
            context.Notices.Say("Edit Mode — click to select, drag to move & resize");
        }
        canvasHud?.SyncState();
        context.Redraw();
    }

    internal void FlipDesignOrientation()
    {
        Vector2 cur = document.Module.DesignSize ?? DesignSize;
        if (cur.X <= 0.0f || cur.Y <= 0.0f)
            cur = DesignSize;
        SetDesign(new Vector2(cur.Y, cur.X), document.Module.Fit);
        canvasHud?.SyncState();
    }

    private void CycleGridSnap()
    {
        int next = settings.Snap switch
        {
            <= 0 => 4,
            <= 4 => 8,
            <= 8 => 16,
            _ => 0
        };
        settings.Snap = next;
        context.Notices.Say(next > 0 ? $"Snap: {next}px" : "Snap: Off");
        canvasHud?.SyncState();
        context.Redraw();
    }

    private bool IsPointerOverCanvasHud(Vector2 world)
    {
        Vector2 inChrome = chrome.ToLocal(world);
        if (canvasHud is { Visible: true } && canvasHud.Bounds.Contains(inChrome))
            return true;
        if (splitCodePane is { Visible: true } && splitCodePane.Bounds.Contains(inChrome))
            return true;
        return false;
    }

    private sealed class CanvasHudBar : Panel
    {
        private readonly HexDesigner owner;
        private readonly Button interactBtn;
        private readonly Button handBtn;
        private readonly Button screenBtn;
        private readonly Button flipBtn;
        private readonly Button zoomOutBtn;
        private readonly Button zoomPctBtn;
        private readonly Button zoomInBtn;
        private readonly Button zoomFitBtn;
        private readonly Button gridBtn;
        private readonly Button snapBtn;
        private readonly Button guidesBtn;
        private readonly Button boundsBtn;
        private readonly Button splitBtn;
        private readonly Button propsBtn;
        private readonly StackPanel alignStrip;

        public CanvasHudBar(HexDesigner owner)
        {
            this.owner = owner;
            Anchor = Origin.Top;
            Pivot = Origin.Top;
            Position = new Vector2(0.0f, -8.0f);
            Size = new Vector2(520.0f, 30.0f);
            Padding = new UIEdges(6.0f, 3.0f, 6.0f, 3.0f);
            Visible = false;

            var row = Add(new StackPanel
            {
                Direction = UIDirection.Horizontal,
                Fill = UIFill.Both,
                Spacing = 3.0f
            });

            interactBtn = row.Add(new Button("Edit")
            {
                Icon = "edit",
                Style = "button_flat",
                Tone = UITone.Accent,
                Animated = false,
                Tooltip = "Toggle Interactive Live Preview (test clicks, hover & scrolling)",
                Size = new Vector2(68.0f, 24.0f),
                OnPressed = owner.ToggleLivePreviewMode
            });

            handBtn = row.Add(new Button
            {
                Icon = "move",
                Style = "button_flat",
                Tone = UITone.Neutral,
                Animated = false,
                Tooltip = "Hand Pan Tool (drag canvas to pan; or hold Space+Drag / Middle-Drag)",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = () =>
                {
                    owner.handPanMode = !owner.handPanMode;
                    if (owner.handPanMode && owner.LivePreviewMode)
                        owner.ToggleLivePreviewMode();
                    SyncState(owner.canvas.Bounds.Width - owner.ActiveSplitCodeWidth(owner.canvas.Bounds));
                    owner.context.Redraw();
                }
            });

            screenBtn = row.Add(new Button("Screen")
            {
                Icon = "device-desktop",
                Style = "button_flat",
                Tone = UITone.Neutral,
                Animated = false,
                Tooltip = "Viewport & Device Presets",
                Size = new Vector2(88.0f, 24.0f),
                OnPressed = () =>
                {
                    if (screenBtn is not null)
                        owner.ShowScreenMenu(owner.chrome, new Vector2(screenBtn.Bounds.Min.X, screenBtn.Bounds.Min.Y));
                }
            });

            flipBtn = row.Add(new Button
            {
                Icon = "arrow-swap",
                Style = "button_flat",
                Tone = UITone.Neutral,
                Animated = false,
                Tooltip = "Flip Portrait / Landscape orientation",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = owner.FlipDesignOrientation
            });

            zoomOutBtn = row.Add(new Button
            {
                Icon = "zoom-out",
                Style = "button_flat",
                Tone = UITone.Neutral,
                Animated = false,
                Tooltip = "Zoom Out",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = owner.ZoomCanvasOut
            });

            zoomPctBtn = row.Add(new Button("100%")
            {
                Style = "button_flat",
                Tone = UITone.Neutral,
                Animated = false,
                Tooltip = "Reset zoom to 100%",
                Size = new Vector2(46.0f, 24.0f),
                OnPressed = owner.ZoomToActualSize
            });

            zoomInBtn = row.Add(new Button
            {
                Icon = "zoom-in",
                Style = "button_flat",
                Tone = UITone.Neutral,
                Animated = false,
                Tooltip = "Zoom In",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = owner.ZoomCanvasIn
            });

            zoomFitBtn = row.Add(new Button("Fit")
            {
                Style = "button_flat",
                Tone = UITone.Info,
                Animated = false,
                Tooltip = "Zoom to Fit",
                Size = new Vector2(34.0f, 24.0f),
                OnPressed = owner.ZoomToFit
            });

            gridBtn = row.Add(new Button
            {
                Icon = "symbol-ruler",
                Style = "button_flat",
                Animated = false,
                Tooltip = "Toggle Layout Grid",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = () =>
                {
                    owner.showCanvasGrid = !owner.showCanvasGrid;
                    SyncState();
                    owner.context.Redraw();
                }
            });

            snapBtn = row.Add(new Button("8px")
            {
                Style = "button_flat",
                Animated = false,
                Tooltip = "Cycle Snap Step (Off / 4px / 8px / 16px)",
                Size = new Vector2(40.0f, 24.0f),
                OnPressed = owner.CycleGridSnap
            });

            guidesBtn = row.Add(new Button
            {
                Icon = "magnet",
                Style = "button_flat",
                Animated = false,
                Tooltip = "Toggle Magnetic Smart Guides",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = () =>
                {
                    owner.smartGuidesEnabled = !owner.smartGuidesEnabled;
                    owner.activeGuides.Clear();
                    SyncState();
                    owner.context.Redraw();
                }
            });

            boundsBtn = row.Add(new Button
            {
                Icon = "layout",
                Style = "button_flat",
                Animated = false,
                Tooltip = "Toggle Component Bounds Outlines",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = owner.ToggleWireframeBounds
            });

            splitBtn = row.Add(new Button("Split")
            {
                Icon = "split-horizontal",
                Style = "button_flat",
                Animated = false,
                Tooltip = "Toggle Side-by-Side Split Design + Live .hor Code View",
                Size = new Vector2(62.0f, 24.0f),
                OnPressed = owner.ToggleSplitCodeMode
            });

            propsBtn = row.Add(new Button
            {
                Icon = "layout-sidebar-right",
                Style = "button_flat",
                Animated = false,
                Tooltip = "Toggle Properties Inspector Panel",
                Size = new Vector2(24.0f, 24.0f),
                OnPressed = () =>
                {
                    owner.context.Panels.PropertiesShown = !owner.context.Panels.PropertiesShown;
                    SyncState();
                    owner.context.Redraw();
                }
            });

            alignStrip = row.Add(new StackPanel
            {
                Direction = UIDirection.Horizontal,
                Spacing = 2.0f,
                Visible = false,
                Size = new Vector2(156.0f, 24.0f)
            });

            alignStrip.Add(MakeAlignBtn("layout-sidebar-left", "Align Left", () => owner.Align(Edge.Left)));
            alignStrip.Add(MakeAlignBtn("horizontal-align-center", "Align Center H", () => owner.Align(Edge.Center)));
            alignStrip.Add(MakeAlignBtn("layout-sidebar-right", "Align Right", () => owner.Align(Edge.Right)));
            alignStrip.Add(MakeAlignBtn("layout-panel-top", "Align Top", () => owner.Align(Edge.Top)));
            alignStrip.Add(MakeAlignBtn("vertical-align-center", "Align Center V", () => owner.Align(Edge.Middle)));
            alignStrip.Add(MakeAlignBtn("layout-panel-bottom", "Align Bottom", () => owner.Align(Edge.Bottom)));
        }

        private static Button MakeAlignBtn(string icon, string tip, Action action) => new()
        {
            Icon = icon,
            Style = "button_flat",
            Tone = UITone.Accent,
            Animated = false,
            Tooltip = tip,
            Size = new Vector2(24.0f, 24.0f),
            OnPressed = action
        };

        public void SyncState(float availableWidth = 900.0f)
        {
            bool compact = availableWidth < 590.0f;
            bool tight = availableWidth < 460.0f;

            bool live = owner.LivePreviewMode;
            interactBtn.Label = tight ? string.Empty : (live ? "Live" : "Edit");
            interactBtn.Icon = live ? "play" : "edit";
            interactBtn.Tone = live ? UITone.Success : UITone.Accent;
            interactBtn.Tinted = live;
            interactBtn.Size = new Vector2(tight ? 26.0f : compact ? 54.0f : 68.0f, 24.0f);

            handBtn.Selected = owner.handPanMode;
            handBtn.Tone = owner.handPanMode ? UITone.Accent : UITone.Neutral;
            handBtn.Tinted = owner.handPanMode;

            string screenLabel = owner.document.Module.DesignSize is { X: > 0, Y: > 0 } ds ? $"{ds.X:0}x{ds.Y:0}" : (compact ? "Auto" : "Responsive");
            screenBtn.Label = tight ? string.Empty : screenLabel;
            screenBtn.Size = new Vector2(tight ? 26.0f : compact ? 62.0f : 88.0f, 24.0f);

            flipBtn.Visible = !tight;
            zoomOutBtn.Visible = !compact;
            zoomInBtn.Visible = !compact;

            float effectiveZoom = HudZoomPercent(owner.document.Module.Scale.X, owner.compositor.Scale);
            zoomPctBtn.Label = $"{MathF.Round(effectiveZoom):0}%";
            zoomPctBtn.Size = new Vector2(compact ? 40.0f : 46.0f, 24.0f);
            zoomFitBtn.Size = new Vector2(compact ? 30.0f : 34.0f, 24.0f);

            gridBtn.Selected = owner.showCanvasGrid;
            gridBtn.Tone = owner.showCanvasGrid ? UITone.Accent : UITone.Neutral;

            snapBtn.Visible = !tight;
            snapBtn.Label = owner.settings.Snap > 0 ? $"{owner.settings.Snap:0}px" : "Off";
            snapBtn.Tone = owner.settings.Snap > 0 ? UITone.Info : UITone.Neutral;
            snapBtn.Size = new Vector2(compact ? 34.0f : 40.0f, 24.0f);

            guidesBtn.Selected = owner.smartGuidesEnabled;
            guidesBtn.Tone = owner.smartGuidesEnabled ? UITone.Accent : UITone.Neutral;

            boundsBtn.Selected = owner.showWireframeBounds;
            boundsBtn.Tone = owner.showWireframeBounds ? UITone.Info : UITone.Neutral;

            splitBtn.Label = tight ? string.Empty : "Split";
            splitBtn.Selected = owner.splitCodeMode;
            splitBtn.Tone = owner.splitCodeMode ? UITone.Accent : UITone.Neutral;
            splitBtn.Tinted = owner.splitCodeMode;
            splitBtn.Size = new Vector2(tight ? 26.0f : compact ? 54.0f : 62.0f, 24.0f);

            bool propsOpen = owner.context.Panels.PropertiesShown;
            propsBtn.Selected = propsOpen;
            propsBtn.Tone = propsOpen ? UITone.Accent : UITone.Neutral;

            bool multi = owner.document.Selection.Count >= 2 && availableWidth >= 620.0f;
            alignStrip.Visible = multi;

            float needed = 12.0f;
            IReadOnlyList<UIComponent> kids = ((StackPanel)Children[0]).Children;
            int visCount = 0;
            for (int i = 0; i < kids.Count; i++)
            {
                if (!kids[i].Visible) continue;
                needed += kids[i].Size.X;
                visCount++;
            }
            if (visCount > 1) needed += (visCount - 1) * 3.0f;
            Size = new Vector2(MathF.Min(needed, MathF.Max(140.0f, availableWidth - 12.0f)), 30.0f);
        }

        protected override void Paint(UIDrawList list)
        {
            UISurfaceContext host = ResolveSurfaceContext(list.Skin);
            list.Surface(Bounds, UISurfaceRole.Overlay, in host);
        }
    }

    private sealed class SplitCodePane : Panel
    {
        private const float SPLITTER_WIDTH = 6.0f;
        private const float HEADER_HEIGHT = 30.0f;
        private const float AUTO_APPLY_DELAY = 0.35f;

        private readonly HexDesigner owner;
        private readonly Splitter splitter;
        private readonly SplitHeaderBar headerBar;
        private readonly Label titleLabel;
        private readonly Label statusLabel;
        private readonly Button autoBtn;
        private readonly Button applyBtn;
        private readonly Button closeBtn;
        private readonly CodeEditor editor;
        private string lastSyncedText = string.Empty;
        private HexDocument? lastSyncedDoc;
        private bool splitDirty;
        private bool autoApply = true;
        private float autoApplyTimer;

        public SplitCodePane(HexDesigner owner)
        {
            this.owner = owner;
            Anchor = Origin.Right;
            Pivot = Origin.Right;
            Visible = false;
            Clip = true;

            splitter = Add(new Splitter
            {
                Orientation = UIDirection.Vertical,
                ShowRestHairline = true,
                OnDrag = point =>
                {
                    if (owner.canvas.Bounds.Width <= 360.0f) return;
                    float width = owner.canvas.Bounds.Max.X - point.X;
                    owner.splitCodeRatio = Math.Clamp(width / owner.canvas.Bounds.Width, 0.22f, 0.68f);
                    owner.context.Redraw();
                }
            });
            headerBar = Add(new SplitHeaderBar());

            titleLabel = headerBar.Add(new Label("Live .hor Code")
            {
                Align = Origin.Left,
                Bold = true,
                TextScale = 0.125f,
                Size = new Vector2(110.0f, 22.0f)
            });

            statusLabel = headerBar.Add(new Label(string.Empty)
            {
                Align = Origin.Left,
                TextScale = 0.115f,
                Dim = true,
                Size = new Vector2(60.0f, 22.0f)
            });

            autoBtn = headerBar.Add(new Button("Auto")
            {
                Icon = "sync",
                Style = "button_flat",
                Tone = UITone.Info,
                Tinted = true,
                Selected = true,
                Animated = false,
                Tooltip = "Automatically apply valid .hor edits to the live canvas",
                Size = new Vector2(58.0f, 22.0f),
                OnPressed = () =>
                {
                    autoApply = !autoApply;
                    autoBtn!.Selected = autoApply;
                    autoBtn.Tinted = autoApply;
                    autoBtn.Tone = autoApply ? UITone.Info : UITone.Neutral;
                    if (autoApply && splitDirty)
                        autoApplyTimer = 0.05f;
                }
            });

            applyBtn = headerBar.Add(new Button("Apply")
            {
                Icon = "check",
                Style = "button_flat",
                Tone = UITone.Success,
                Tinted = true,
                Animated = false,
                Tooltip = "Apply edited .hor code back to live visual canvas",
                Size = new Vector2(66.0f, 22.0f),
                OnPressed = () => ApplyCodeToCanvas(silent: false)
            });

            closeBtn = headerBar.Add(new Button
            {
                Icon = "close",
                Style = "button_flat",
                Tone = UITone.Neutral,
                Animated = false,
                Tooltip = "Close Split Code View",
                Size = new Vector2(22.0f, 22.0f),
                OnPressed = owner.ToggleSplitCodeMode
            });

            headerBar.Configure(titleLabel, statusLabel, autoBtn, applyBtn, closeBtn);

            editor = Add(new CodeEditor
            {
                TextScale = 0.145f,
                WordWrap = true,
                Highlighter = CodeLanguages.Hidl,
                CheckSyntax = true,
                Padding = new UIEdges(6.0f, 4.0f, 6.0f, 6.0f),
                OnChanged = () =>
                {
                    if (editor is not null && !string.Equals(editor.Text, lastSyncedText, StringComparison.Ordinal))
                    {
                        splitDirty = true;
                        autoApplyTimer = AUTO_APPLY_DELAY;
                        if (applyBtn is not null)
                        {
                            applyBtn.Label = "Apply *";
                            applyBtn.Tone = UITone.Warning;
                        }
                        if (statusLabel is not null)
                            statusLabel.Text = editor.SyntaxError is { } err ? $"Ln {err.Line + 1}: error" : "Edited";
                    }
                }
            });
        }

        protected override void Arrange(UIRect content)
        {
            if (content.IsEmpty)
                return;

            var splitRect = new UIRect(content.Min, new Vector2(MathF.Min(content.Max.X, content.Min.X + SPLITTER_WIDTH), content.Max.Y));
            splitter.ArrangeTree(splitRect);

            float bodyLeft = splitRect.Max.X;
            float headerBottom = MathF.Max(content.Min.Y, content.Max.Y - HEADER_HEIGHT);
            headerBar.ArrangeTree(new UIRect(new Vector2(bodyLeft, headerBottom), content.Max));

            var editorRect = new UIRect(new Vector2(bodyLeft, content.Min.Y), new Vector2(content.Max.X, headerBottom));
            if (owner.document.Editor.Font is { } codeFont && !ReferenceEquals(editor.Font, codeFont))
                editor.Font = codeFont;
            editor.ArrangeTree(editorRect);
        }

        public void TickAutoApply(float dt)
        {
            if (!autoApply || !splitDirty)
                return;

            autoApplyTimer -= dt;
            if (autoApplyTimer > 0.0f)
                return;

            if (editor.SyntaxError is { } err)
            {
                statusLabel.Text = $"Ln {err.Line + 1}: syntax";
                return;
            }

            ApplyCodeToCanvas(silent: true);
        }

        public bool HasPendingEdits => splitDirty;
        public HexDocument? LastSyncedDoc => lastSyncedDoc;

        public void SyncCodeIfUnfocused()
        {
            if (lastSyncedDoc is not null && !ReferenceEquals(lastSyncedDoc, owner.document))
            {
                if (splitDirty)
                    FlushToDocument(lastSyncedDoc, silent: true);
                SyncCode(force: true);
                return;
            }

            if (editor.IsFocused || (splitDirty && lastSyncedDoc == owner.document))
                return;
            SyncCode(force: false);
        }

        public void SyncCode(bool force)
        {
            string generated = owner.document.GenerateCode();
            if (!force && lastSyncedDoc == owner.document && string.Equals(generated, lastSyncedText, StringComparison.Ordinal))
                return;

            lastSyncedDoc = owner.document;
            lastSyncedText = generated;
            splitDirty = false;
            editor.Text = generated;
            applyBtn.Label = "Apply";
            applyBtn.Tone = UITone.Success;
            statusLabel.Text = "Synced";
        }

        public void FlushToDocument(HexDocument target, bool silent)
        {
            if (!splitDirty)
                return;
            ApplyCodeToDocument(target, silent, preserveTextOnError: true);
        }

        private void ApplyCodeToCanvas(bool silent) => ApplyCodeToDocument(owner.document, silent, preserveTextOnError: false);

        private void ApplyCodeToDocument(HexDocument target, bool silent, bool preserveTextOnError)
        {
            string source = editor.Text;
            var selectedNames = new List<string>(target.Selection.Count);
            foreach (UIComponent comp in target.Selection)
                selectedNames.Add(target.NameOf(comp));

            var (success, message) = target.Load(source, target.Path, keepHistory: true);
            if (!success)
            {
                statusLabel.Text = "Invalid";
                if (preserveTextOnError)
                {
                    target.Editor.Document.Replace(source);
                    target.CodeEdited = true;
                    target.Modified = true;
                    if (!ReferenceEquals(target, owner.document))
                        splitDirty = false;
                    owner.tabsDirty = true;
                }
                if (!silent)
                    owner.context.Notices.Say($"Layout code error: {message}", error: true);
                return;
            }

            foreach (string name in selectedNames)
            {
                if (target.Find(name) is { } found && !target.IsSelected(found))
                    target.ToggleSelected(found);
            }

            target.Module.Interactive = owner.IsLivePreview(target);
            target.CodeEdited = false;
            target.Record();
            target.Modified = target.GenerateCode() != target.SavedCode;
            if (ReferenceEquals(target, owner.document))
            {
                owner.MarkSelection();
                owner.tabsDirty = owner.treeDirty = owner.inspectorDirty = owner.codeDirty = true;
            }
            else
            {
                owner.tabsDirty = true;
            }
            lastSyncedDoc = target;
            lastSyncedText = source;
            splitDirty = false;
            applyBtn.Label = "Apply";
            applyBtn.Tone = UITone.Success;
            statusLabel.Text = "Synced";
            if (!silent)
                owner.context.Notices.Say("Applied live .hor code to canvas");
            owner.context.Redraw();
        }

        protected override void Paint(UIDrawList list)
        {
            UISkin skin = list.Skin;
            var surf = skin.Tokens.ResolveSurface(UISurfaceRole.Panel);
            list.Rect(Bounds, surf.Fill);
            float headerBottom = MathF.Max(Bounds.Min.Y, Bounds.Max.Y - HEADER_HEIGHT);
            list.Rect(new UIRect(new Vector2(Bounds.Min.X + SPLITTER_WIDTH, headerBottom), new Vector2(Bounds.Max.X, headerBottom + 1.0f)), surf.Border);
        }

        private sealed class SplitHeaderBar : Panel
        {
            private Label? title, status;
            private Button? auto, apply, close;

            public void Configure(Label t, Label s, Button a, Button ap, Button c)
            {
                title = t; status = s; auto = a; apply = ap; close = c;
            }

            protected override void Arrange(UIRect content)
            {
                const float padX = 8.0f;
                const float gap = 4.0f;
                float left = content.Min.X + padX;
                float right = content.Max.X - padX;
                float cy = content.Center.Y;

                void PlaceRight(UIComponent? comp, float w)
                {
                    if (comp is null) return;
                    right -= w;
                    comp.ArrangeTree(UIRect.FromCenter(new Vector2(right + w * 0.5f, cy), new Vector2(w, 22.0f)));
                    right -= gap;
                }

                PlaceRight(close, 22.0f);
                PlaceRight(apply, 66.0f);
                PlaceRight(auto, 58.0f);

                if (title is not null)
                {
                    float tw = MathF.Min(108.0f, MathF.Max(0.0f, right - left));
                    title.ArrangeTree(UIRect.FromCenter(new Vector2(left + tw * 0.5f, cy), new Vector2(tw, 22.0f)));
                    left += tw + gap;
                }

                if (status is not null)
                {
                    float sw = MathF.Max(0.0f, right - left);
                    status.ArrangeTree(UIRect.FromCenter(new Vector2(left + sw * 0.5f, cy), new Vector2(sw, 22.0f)));
                }
            }
        }
    }
}
