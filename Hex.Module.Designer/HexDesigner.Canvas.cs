using System.Numerics;

using Horizon.UI;
using Horizon.UI.Components;

using Key = Horizon.Input.Key;
using MouseButton = Horizon.Input.MouseButton;

namespace Hex.Dawn;

// The canvas: zooming and panning about the layout, the screen it's previewed on, and what the layout says it's made for.
internal sealed partial class HexDesigner
{
    // How much a notch of the wheel zooms by, and how far in and out it goes
    internal const float ZOOM_STEP = 1.15f;
    private const float MIN_ZOOM = 0.1f, MAX_ZOOM = 16.0f;

    // The edges of the layout, and of the screen it's previewed on when that's another shape
    private static readonly Vector4 FrameColor = new(0.38f, 0.62f, 1.0f, 0.9f);

    // Screens a layout can be made for: desktop, ultrawide, tablet, phone
    private static readonly Vector2[] Designs = [new(1600, 900), new(1920, 1080), new(1280, 720), new(2560, 1080), new(768, 1024), new(390, 844), new(1080, 1920)];

    // Shapes of screen to try a layout out on: its own, and the ones that break layouts made for 16:9
    private static readonly (string Menu, string Notice, float Aspect)[] Previews =
    [
        ("designer_canvas.preview_on_its_own_shape", "designer_canvas.previewing_on_its_own_shape", 0.0f),
        ("designer_canvas.preview_on_16_9", "designer_canvas.previewing_on_16_9", 16.0f / 9.0f),
        ("designer_canvas.preview_on_21_9", "designer_canvas.previewing_on_21_9", 21.0f / 9.0f),
        ("designer_canvas.preview_on_32_9", "designer_canvas.previewing_on_32_9", 32.0f / 9.0f),
        ("designer_canvas.preview_on_4_3", "designer_canvas.previewing_on_4_3", 4.0f / 3.0f),
        ("designer_canvas.preview_on_9_16", "designer_canvas.previewing_on_9_16", 9.0f / 16.0f)
    ];

    // How far past fitting the screen into the canvas it's zoomed in, and how far it's been dragged about (in the editor's units)
    internal float canvasZoom = 1.0f;
    private Vector2 canvasPan;
    private float previousCanvasFit;
    private float previewAspect;

    // Content-fitted baseline frame latched per opened document (null fits the full preview screen)
    private HexDocument? fitDocument;
    private UIRect? fitTarget;

    // Tracks whether componentCount reflects the current document so status bar never shows stale 0 components
    private HexDocument? countedDocument;
    private bool countSynced;

    // Maximum automatic zoom-to-fit scale on initial open so compact HUDs open comfortably readable without over-zooming tiny controls
    private const float MAX_INITIAL_FIT_SCALE = 1.25f;

    // Dragging the canvas about with the middle button, Space+left, or Hand Pan tool
    private bool panning;
    private bool middleWasDown;
    internal bool handPanMode;
    private Vector2 panLast;

    /// <summary>Keeps <see cref="componentCount"/> synchronized even before the Design sidebar tree is opened.</summary>
    internal void SyncComponentCount()
    {
        bool hasRootChildren = document.Module.Root.Children.Count > 0;
        if (countedDocument == document && countSynced && !treeDirty && !codeDirty && !(componentCount == 0 && hasRootChildren))
            return;

        int count = 0;
        foreach (var _ in document.Walk())
            count++;
        componentCount = count;
        countedDocument = document;
        countSynced = true;
    }

    private bool TryGetContentBounds(out UIRect bounds)
    {
        bounds = default;
        bool any = false;
        foreach (var (component, _) in document.Walk())
        {
            if (!component.Visible || component.IsHiddenByLayer)
                continue;
            UIRect item = component.Bounds;
            if (item.Width <= 0.0f || item.Height <= 0.0f)
                continue;

            bounds = any
                ? new UIRect(Vector2.Min(bounds.Min, item.Min), Vector2.Max(bounds.Max, item.Max))
                : item;
            any = true;
        }

        return any;
    }

    /// <summary>
    /// Computes a comfortable padded content frame inside <paramref name="screen"/> when the layout's components
    /// occupy a small fraction of a large virtual screen (e.g. a HUD on a Retina display), or null to fit the full screen.
    /// </summary>
    private UIRect? ComputeContentFitTarget(UIRect area, UIRect screen)
    {
        float screenFit = CanvasFit(area, screen);
        if (screenFit <= 0.0f || !TryGetContentBounds(out UIRect content))
            return null;

        float padX = MathF.Max(48.0f, content.Width * 0.24f);
        float padY = MathF.Max(48.0f, content.Height * 0.24f);
        var padded = new UIRect(content.Min - new Vector2(padX, padY), content.Max + new Vector2(padX, padY));

        float rawFit = CanvasFit(area, padded);
        if (rawFit <= screenFit * 1.15f)
            return null;

        float maxScale = MathF.Max(screenFit, MathF.Min(MAX_INITIAL_FIT_SCALE * MathF.Max(1.0f, compositor.Scale), 2.0f));
        float targetScale = Math.Clamp(rawFit, screenFit, maxScale);
        var targetSize = new Vector2(
            MathF.Min(screen.Width, area.Width / targetScale),
            MathF.Min(screen.Height, area.Height / targetScale));

        Vector2 center = content.Center;
        float halfW = targetSize.X * 0.5f, halfH = targetSize.Y * 0.5f;
        if (targetSize.X < screen.Width)
            center.X = Math.Clamp(center.X, screen.Min.X + halfW, screen.Max.X - halfW);
        else
            center.X = screen.Center.X;
        if (targetSize.Y < screen.Height)
            center.Y = Math.Clamp(center.Y, screen.Min.Y + halfH, screen.Max.Y - halfH);
        else
            center.Y = screen.Center.Y;

        return UIRect.FromCenter(center, targetSize);
    }

    /// <summary>
    /// Helper method to work out the screen the layout is previewed on, in the layout's own units: the one it's made for,
    /// or that stretched into the shape that's being tried out (as tall as it, or as wide, whichever keeps it whole).
    /// </summary>
    private UIRect PreviewScreen()
    {
        Vector2 design = document.Design ?? DesignSize;
        if (previewAspect <= 0.0f)
            return UIRect.FromCenter(Vector2.Zero, design);

        float own = design.X / design.Y;
        Vector2 size = previewAspect >= own
            ? new Vector2(design.Y * previewAspect, design.Y)
            : new Vector2(design.X, design.X / previewAspect);

        return UIRect.FromCenter(Vector2.Zero, size);
    }

    /// <summary>
    /// Helper method to put the layout in the canvas: the preview screen fitted into it, then zoomed and panned however
    /// it's been, and cut off at the edges of the canvas.
    /// </summary>
    internal static UIRect EffectiveCanvasArea(UIRect canvasBounds, float splitWidth) =>
        splitWidth > 0.0f
            ? new UIRect(canvasBounds.Min, new Vector2(MathF.Max(canvasBounds.Min.X, canvasBounds.Max.X - splitWidth), canvasBounds.Max.Y))
            : canvasBounds;

    private UIRect CanvasDesignArea() => EffectiveCanvasArea(canvas.Bounds, ActiveSplitCodeWidth(canvas.Bounds));

    internal void PlaceCanvas()
    {
        SyncComponentCount();

        UIRect area = CanvasDesignArea();
        if (!canvas.Visible || area.IsEmpty)
            return;

        UIRect screen = PreviewScreen();
        if (fitDocument != document)
        {
            fitTarget = document.Module.Root.Children.Count == 0 ? null : ComputeContentFitTarget(area, screen);
            fitDocument = document;
            canvasZoom = 1.0f;
            canvasPan = Vector2.Zero;
            previousCanvasFit = 0.0f;
        }

        UIRect frameRect = fitTarget ?? screen;
        float fit = CanvasFit(area, frameRect);
        // Pan is stored in viewport units. Keep its corresponding layout point
        // at the viewport centre when resizing changes the fit scale.
        if (previousCanvasFit > 0 && fit > 0)
            canvasPan = ResizeCanvasPan(canvasPan, previousCanvasFit, fit);
        previousCanvasFit = fit;
        float scale = fit * canvasZoom;

        // In the units of the editor's layout, the UI scales the two of them together
        var module = document.Module;
        module.Interactive = LivePreviewMode;
        module.Viewport = screen;
        module.Scale = new Vector2(scale);
        module.Position = area.Center - frameRect.Center * scale + canvasPan;
        module.Clip = new UIRect((area.Min - module.Position) / scale, (area.Max - module.Position) / scale);
        // The look's accent, the one colour that says where you are, not a blue of the designer's own beside it
        module.FrameColor = compositor.Skin?.Tokens.ResolveInk(Horizon.UI.Skinning.UIInkRole.Accent) is { } accent ? accent with { W = 0.9f } : FrameColor;
        module.FrameBackground = compositor.Skin?.Tokens.ResolveSurface(Horizon.UI.Skinning.UISurfaceRole.Raised).Fill;
        UpdateCanvasHud();
    }

    internal static Vector2 ResizeCanvasPan(Vector2 pan, float before, float after) =>
        before > 0 && after > 0 ? pan * (after / before) : pan;

    private static float CanvasFit(UIRect area, UIRect screen) => MathF.Min(area.Width / screen.Width, area.Height / screen.Height);

    /// <summary>
    /// Helper method to zoom the canvas by a factor, keeping whatever is under a point (in the editor's units) where it is.
    /// </summary>
    internal void ZoomCanvas(float factor, Vector2 around)
    {
        var module = document.Module;
        float before = module.Scale.X;
        if (before <= 0.0f)
            return;

        float zoom = Math.Clamp(canvasZoom * factor, MIN_ZOOM, MAX_ZOOM);
        float after = before / canvasZoom * zoom;

        // What's under the point stays under it: the layout moves the other way as it grows
        UIRect area = CanvasDesignArea();
        Vector2 focus = (fitTarget ?? PreviewScreen()).Center;
        Vector2 local = (around - module.Position) / before;
        canvasPan = around - area.Center + (focus - local) * after;
        canvasZoom = zoom;

        context.Notices.Say(context.Strings.Said("designer_canvas.zoomed_to", ("percent", (after * 100.0f / compositor.Scale).ToString("0"))));
    }

    internal void ZoomToFit()
    {
        UIRect area = CanvasDesignArea();
        if (!area.IsEmpty && (fitTarget is not null || fitDocument != document))
        {
            fitTarget = ComputeContentFitTarget(area, PreviewScreen());
            fitDocument = document;
            previousCanvasFit = 0.0f;
        }

        canvasZoom = 1.0f;
        canvasPan = Vector2.Zero;
        context.Notices.Say(context.Strings.Said("designer_canvas.zoomed_to_fit"));
    }

    internal void ZoomToActualSize()
    {
        // A unit of the layout a unit of the editor, which is a pixel at the editor's own scale of 1
        float fit = CanvasFit(CanvasDesignArea(), fitTarget ?? PreviewScreen());
        canvasZoom = fit > 0.0f ? 1.0f / fit : 1.0f;
        canvasPan = Vector2.Zero;
        context.Notices.Say(context.Strings.Said("designer_canvas.actual_size"));
    }

    /// <summary>Pans with precise scrolling and zooms around the pointer with a wheel or pinch.</summary>
    internal void UpdateCanvasGestures()
    {
        var mouse = window.Mouse;
        float unitsPerPoint = compositor.UIScale > 0.0f ? compositor.DisplayScale / compositor.UIScale : 1.0f;
        Vector2 pan = mouse.PreciseScrollNotchesAt(unitsPerPoint);
        float wheel = pan == Vector2.Zero ? mouse.ScrollNotches : 0.0f;
        if (pan == Vector2.Zero && wheel == 0.0f && mouse.Magnify == 0.0f)
            return;

        Vector2 pointer = compositor.Pointer.Position;
        if (!PointerOnCanvas(pointer) || artPicker is { IsOpen: true } || canvas.ActiveGrip != UIResize.None || canvas.IsResizing)
            return;

        canvasPan += new Vector2(pan.X, -pan.Y) * Horizon.Input.PreciseScroll.NotchPoints;
        Vector2 inChrome = chrome.ToLocal(pointer);
        if (wheel != 0.0f)
            ZoomCanvas(MathF.Pow(ZOOM_STEP, wheel), inChrome);
        if (mouse.Magnify != 0.0f)
            ZoomCanvas(Horizon.Input.PreciseScroll.PinchFactor(mouse.Magnify), inChrome);
    }

    /// <summary>Pans the canvas with the middle button, Space+left drag, or Hand Pan mode. True while panning.</summary>
    private bool UpdateCanvasPan(Vector2 inChrome, bool overCanvas, bool pressed)
    {
        var mouse = window.Mouse;
        var keyboard = context.Keyboard;
        bool middleDown = mouse.IsDown(MouseButton.Middle);
        bool middlePressed = middleDown && !middleWasDown;
        middleWasDown = middleDown;

        bool spaceDrag = keyboard.IsDown(Key.Space)
            && compositor.Focus is not (TextBox or CodeEditor or NumberBox)
            && stage.Focus is not (TextBox or CodeEditor or NumberBox);
        bool leftPan = (spaceDrag || handPanMode) && compositor.Pointer.Down;
        bool held = middleDown || leftPan;

        if (panning)
        {
            if (!held)
            {
                panning = false;
                return false;
            }

            Vector2 delta = inChrome - panLast;
            if (delta != Vector2.Zero)
            {
                canvasPan += delta;
                panLast = inChrome;
                context.Redraw();
            }
            return true;
        }

        if (overCanvas && held && (middlePressed || pressed || (spaceDrag && !dragging)))
        {
            panning = true;
            panLast = inChrome;
            return true;
        }

        return false;
    }

    /* What the layout is made for */

    private void SetDesign(Vector2? size, UIFit fit)
    {
        document.SetDesign(size, fit);
        fitTarget = null;
        fitDocument = null;
        previousCanvasFit = 0.0f;
        codeDirty = inspectorDirty = true;

        context.Notices.Say(size is { } made
            ? context.Strings.Said(fit == UIFit.Contain ? "designer_canvas.made_for_contain" : "designer_canvas.made_for_stretch",
                ("width", made.X.ToString("0")), ("height", made.Y.ToString("0")))
            : context.Strings.Said("designer_canvas.made_for_any_screen"));
    }

    internal static string DescribeDesign(Vector2 size) =>
        Hex.Shell.HexText.Get("designer_canvas.design_for", ("width", size.X.ToString("0")), ("height", size.Y.ToString("0")));

    private (Vector2 Shown, bool Any, string? Language) screenTextFor;
    private string screenTextCached = string.Empty;

    /// <summary>What the status bar says about the screen, the one the layout says it's made for or the one it's previewed on.</summary>
    internal string ScreenText()
    {
        Vector2 shown = document.Design ?? DesignSize;
        bool any = document.Design is null;
        string? language = Horizon.Content.Localisation.Language;
        var key = (shown, any, language);
        if (screenTextCached.Length > 0 && screenTextFor == key)
            return screenTextCached;

        screenTextFor = key;
        string size = $"{shown.X:0} × {shown.Y:0}";
        return screenTextCached = any ? context.Strings.Said("designer_canvas.screen_any", ("size", size)) : size;
    }

    /// <summary>The Layout menu's Screen at the pointer, for the status bar's screen item.</summary>
    internal void ShowScreenMenu(UIModule at, Vector2 point)
    {
        var shown = new Menu("screen");
        FillScreenMenu(shown);
        ContextMenu.ShowAt(at, point, shown);
    }

    /// <summary>What screen the layout is made for, how it goes on another one, and what it is previewed on, the Layout menu's Screen.</summary>
    private void FillScreenMenu(Menu made)
    {
        made.Add(context.Strings.Said("designer_canvas.any_screen"), () => SetDesign(null, document.Fit)).IsChecked = () => document.Design is null;
        foreach (Vector2 size in Designs)
            made.Add(DescribeDesign(size), () => SetDesign(size, document.Fit)).IsChecked = () => document.Design == size;

        made.AddSeparator();
        made.Add(context.Strings.Said("designer_canvas.contain"), () => SetDesign(document.Design ?? DesignSize, UIFit.Contain)).IsChecked =
            () => document.Design is not null && document.Fit == UIFit.Contain;
        made.Add(context.Strings.Said("designer_canvas.stretch"), () => SetDesign(document.Design ?? DesignSize, UIFit.Stretch)).IsChecked =
            () => document.Design is not null && document.Fit == UIFit.Stretch;

        made.AddSeparator();
        foreach (var (menu, notice, aspect) in Previews)
        {
            made.Add(context.Strings.Said(menu), () =>
            {
                previewAspect = aspect;
                context.Notices.Say(context.Strings.Said(notice));
            }).IsChecked = () => previewAspect == aspect;
        }
    }

    // What the hover is being shown on in the canvas, what is under the pointer and everything it is inside of
    private readonly List<UIComponent> heldHovers = [];

    /// <summary>
    /// Helper method to show the hover of whatever is under the pointer in the canvas. The layout being edited is never
    /// handed the pointer, it is being edited and not used, so the hover wouldn't come on by itself. A card that lights
    /// up when one of its buttons is pointed at does here too, everything the thing is inside of is held with it.
    /// </summary>
    private void HoldHover(UIComponent? under)
    {
        // The same thing under a pointer that stood still, every tick, nothing to let go of and take again
        if (under is null ? heldHovers.Count == 0 : heldHovers.Count > 0 && heldHovers[0] == under && heldHovers[^1].Parent is null)
            return;

        foreach (var held in heldHovers)
            held.HoverHeld = false;
        heldHovers.Clear();

        for (UIComponent? at = under; at is not null; at = at.Parent)
        {
            at.HoverHeld = true;
            heldHovers.Add(at);
        }
    }

    /// <summary>The canvas a step closer, or further, round its middle.</summary>
    internal void ZoomCanvasIn() => ZoomCanvas(ZOOM_STEP * ZOOM_STEP, CanvasDesignArea().Center);
    internal void ZoomCanvasOut() => ZoomCanvas(1.0f / (ZOOM_STEP * ZOOM_STEP), CanvasDesignArea().Center);
}
