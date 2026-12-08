using System.Numerics;

using Horizon.Platform;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Dawn;

// The pointer on the canvas. A click selects what's under it, a drag moves what's selected, and where it is in the layout
// is in the status bar. The edges of what's selected are Handles, zooming and panning Canvas, a double click Texts.
internal sealed partial class HexDesigner
{
    // Give an entry a visible tolerance even when the canvas is zoomed far out. A larger exit tolerance
    // filters pointer jitter at the edge of an existing alignment.
    private float AlignmentTolerance(bool held) =>
        (held ? 3.0f : 1.5f) / MathF.Max(0.01f, document.Module.Scale.X * document.Module.UnitScale);

    // Dragging a component around the canvas
    private bool pointerWasDown;
    internal bool dragging, dragMoved;
    private Vector2 dragLast, dragUnsnappedDelta, dragAppliedDelta, dragStartPrimaryPos;
    private UIRect dragGuideBounds, dragStartPrimaryBounds;
    private readonly List<(UIComponent Component, Vector2 StartPos)> dragStartPositions = [];
    private bool wasSnappedX, wasSnappedY;

    // Something that was selected already and pressed on, it's all that's selected if it isn't dragged
    private UIComponent? clickedSelected;

    /// <summary>
    /// Clicking in the canvas selects what is there (on top of what already is with ctrl or shift), dragging moves all
    /// of it. The wheel zooms, the middle button (or space) pans, and a click on a tab opens its page.
    /// </summary>
    internal void UpdateCanvasPointer()
    {
        UIPointer pointer = compositor.Pointer;

        // The code has no canvas to point at; Interactive Live Preview or another face (Agentic/Dusk) must never receive canvas pointer edits
        if (!LayoutTools || !canvas.IsShownInHierarchy || LivePreviewMode)
        {
            pointerWasDown = pointer.Down;
            dragging = false;
            dragStartPositions.Clear();
            marqueeActive = false;
            activeGuides.Clear();
            hoveredOnCanvas = null;
            wasSnappedX = wasSnappedY = false;
            ShowCoords(false, default);
            return;
        }

        bool pressed = pointer.Down && !pointerWasDown;
        bool released = !pointer.Down && pointerWasDown;
        pointerWasDown = pointer.Down;

        // Where the pointer is in the editor, and in the layout that is being edited however big that is drawn
        Vector2 inChrome = chrome.ToLocal(pointer.Position);
        Vector2 inLayout = document.Module.ToLocal(pointer.Position);

        // Not over the canvas if a menu of the editor is in the way of it
        // Nor if a question or the menu of art is up over it, a click on those is not a click on the layout
        // Nor on the bottom edge of the canvas itself, which is dragged to make it taller
        bool overCanvas = PointerOnCanvas(pointer.Position) && chrome.Popup is null && chrome.Dialog is null && artPicker is not { IsOpen: true }
            && canvas.ActiveGrip == UIResize.None && !canvas.IsResizing;

        // Palette drag-to-canvas gesture: pressing on a palette button and dragging onto canvas drops widget at cursor
        UpdatePaletteDrag(pointer, pressed, released, overCanvas, inLayout);

        // Where the pointer is in the layout, in its own units, for lining things up by number
        ShowCoords(overCanvas, inLayout);

        // A double click edits the text of what's under it, worked out alongside everything below (see Texts)
        TrackClicks(pointer, pressed, released, overCanvas, inLayout);

        // The hover of what is pointed at, so it can be seen while it is set up. Not while it is being dragged about
        UIComponent? hoveredRaw = overCanvas && !dragging && !marqueeActive ? document.Module.FindAt(pointer.Position) : null;
        hoveredOnCanvas = hoveredRaw is not null ? ResolveClick(document.OwnerOf(hoveredRaw)) : null;
        HoldHover(hoveredRaw);

        if (UpdateCanvasPan(inChrome, overCanvas, pressed))
        {
            dragging = false;
            marqueeActive = false;
            activeGuides.Clear();
            wasSnappedX = wasSnappedY = false;
            return;
        }

        // An edge of what is selected, dragged to make it bigger, before the press is taken for anything else
        if (!dragging && !marqueeActive && UpdateCanvasHandles(pointer, inLayout, overCanvas, pressed))
            return;

        if (pressed && overCanvas)
        {
            if (compositor.Focus is not null)
                compositor.Focus = null;
            UIComponent? under = document.Module.FindAt(pointer.Position);

            // A tab in the canvas opens its page, the way it would in a game, and selects the tabs
            if (TabUnder(under, inLayout) is var (tabs, index))
            {
                tabs.Selected = index;
                Select(document.OwnerOf(tabs) ?? tabs);
                return;
            }

            // What stands in for the items of a container is the container as far as selecting goes
            UIComponent? hit = ResolveClick(document.OwnerOf(under));

            // Dragging on empty canvas starts rubber-band marquee selection
            if (hit is null)
            {
                if (!Modifier())
                    Select(null);
                marqueeActive = true;
                marqueeStart = marqueeCurrent = inLayout;
                dragging = false;
                activeGuides.Clear();
                return;
            }

            // Alt+drag clones the selected item(s) immediately before moving
            if (IsAltDown() && document.IsSelected(hit))
            {
                DuplicateSelected();
                hit = document.Selected ?? hit;
            }

            // Pressing on something that's selected already drags all of the selection, a click without a drag
            // selects only it (see below)
            clickedSelected = hit is not null && document.IsSelected(hit) && !Modifier() ? hit : null;
            if (clickedSelected is null)
                Pick(hit);

            dragging = document.Selection.Count > 0 && (hit is null || document.IsSelected(hit));
            dragMoved = false;
            dragLast = inLayout;
            dragUnsnappedDelta = Vector2.Zero;
            dragAppliedDelta = Vector2.Zero;
            dragStartPositions.Clear();
            foreach (var moving in document.TopSelection())
                dragStartPositions.Add((moving, moving.Position));
            activeGuides.Clear();
            // Pressing an already-aligned element starts inside the guide.
            if (document.Selected is { } selected)
            {
                dragStartPrimaryBounds = selected.Bounds;
                dragStartPrimaryPos = selected.Position;
                SeedGuides(selected, out dragGuideBounds, out wasSnappedX, out wasSnappedY);
            }
            else
            {
                dragStartPrimaryBounds = default;
                dragStartPrimaryPos = Vector2.Zero;
            }
        }
        else if (marqueeActive && pointer.Down)
        {
            marqueeCurrent = inLayout;
        }
        else if (marqueeActive && released)
        {
            UIRect box = MarqueeRect();
            marqueeActive = false;
            if (box.Width > 3.0f || box.Height > 3.0f)
            {
                if (!Modifier())
                    Select(null);
                foreach (var (comp, _) in document.Walk())
                {
                    if (!comp.Visible || comp.IsHiddenByLayer || comp.Bounds.IsEmpty)
                        continue;
                    if (RectsOverlap(box, comp.Bounds) && !document.IsSelected(comp))
                        document.ToggleSelected(comp);
                }
                MarkSelection();
            }
        }
        else if (dragging && pointer.Down)
        {
            Vector2 frameDelta = inLayout - dragLast;
            dragLast = inLayout;
            dragUnsnappedDelta += frameDelta;

            if (document.Selected is { } primary)
            {
                UIRect? parentBounds = primary.Parent is { } parent ? parent.Bounds : null;
                if (primary.Parent is { } p)
                    CollectSiblingGuideBounds(p, primary, siblingGuideBuffer);
                else
                    siblingGuideBuffer.Clear();

                DragMoveResult result = ComputeDragMove(
                    dragStartPrimaryBounds,
                    dragUnsnappedDelta,
                    parentBounds,
                    siblingGuideBuffer,
                    settings.Snap,
                    smartGuidesEnabled,
                    AlignmentTolerance(true),
                    IsShiftDown(),
                    activeGuides);

                if (result.AppliedDelta != dragAppliedDelta)
                {
                    for (int i = 0; i < dragStartPositions.Count; i++)
                    {
                        var (moving, startPos) = dragStartPositions[i];
                        moving.Position = Tenths(startPos + result.AppliedDelta);
                    }

                    dragAppliedDelta = result.AppliedDelta;
                    if (result.AppliedDelta != Vector2.Zero)
                        dragMoved = true;
                    codeDirty = true;
                }

                Vector2 actualDelta = primary.Position - dragStartPrimaryPos;
                UIRect projectedFinal = ShiftRect(dragStartPrimaryBounds, actualDelta);
                TapOnGuideEntry(primary, projectedFinal, ref dragGuideBounds, ref wasSnappedX, ref wasSnappedY);
            }
        }

        if (released && dragging)
        {
            dragging = false;
            dragStartPositions.Clear();
            activeGuides.Clear();
            wasSnappedX = wasSnappedY = false;

            if (!dragMoved && clickedSelected is { } only)
                Select(only);
            clickedSelected = null;

            // Refresh inspector live values without resetting scroll position
            SyncInspectorValuesInPlace();
        }
    }

    internal readonly record struct DragMoveResult(Vector2 AppliedDelta, UIRect ProjectedBounds, bool SnappedX, bool SnappedY);

    internal static UIRect ShiftRect(UIRect rect, Vector2 delta) =>
        new(rect.Min + delta, rect.Max + delta);

    internal static DragMoveResult ComputeDragMove(
        UIRect startPrimaryBounds,
        Vector2 unsnappedDelta,
        UIRect? parentBounds,
        IReadOnlyList<UIRect> siblingBounds,
        float gridSnap,
        bool smartGuides,
        float tolerance,
        bool shiftAxisLock,
        List<SmartGuideLine> outGuides)
    {
        Vector2 rawDelta = unsnappedDelta;
        if (shiftAxisLock)
        {
            if (MathF.Abs(rawDelta.X) >= MathF.Abs(rawDelta.Y)) rawDelta.Y = 0.0f;
            else rawDelta.X = 0.0f;
        }

        UIRect projectedUnsnapped = ShiftRect(startPrimaryBounds, rawDelta);
        bool snapX = false, snapY = false;
        Vector2 guideSnap = Vector2.Zero;
        if (smartGuides)
            guideSnap = ComputeSmartGuideSnap(projectedUnsnapped, parentBounds, siblingBounds, tolerance, outGuides, UIResize.None, out snapX, out snapY);
        else
            outGuides.Clear();

        float SnapGrid(float v) => gridSnap > 0.0f ? MathF.Truncate(v / gridSnap) * gridSnap : v;
        float finalX = snapX ? rawDelta.X + guideSnap.X : SnapGrid(rawDelta.X);
        float finalY = snapY ? rawDelta.Y + guideSnap.Y : SnapGrid(rawDelta.Y);
        Vector2 appliedDelta = Tenths(new Vector2(finalX, finalY));
        return new DragMoveResult(appliedDelta, ShiftRect(startPrimaryBounds, appliedDelta), snapX, snapY);
    }

    private void SeedGuides(UIComponent component, out UIRect bounds, out bool alignedX, out bool alignedY, UIResize edge = UIResize.None)
    {
        bounds = component.Bounds;
        float tolerance = AlignmentTolerance(false);
        alignedX = IsAlignedToGuide(component, bounds, bounds, true, tolerance, edge);
        alignedY = IsAlignedToGuide(component, bounds, bounds, false, tolerance, edge);
    }

    private void TapOnGuideEntry(UIComponent component, UIRect current, ref UIRect previous, ref bool alignedX, ref bool alignedY, UIResize edge = UIResize.None)
    {
        bool enteredX = EnteredGuide(component, current, previous, true, ref alignedX, edge);
        bool enteredY = EnteredGuide(component, current, previous, false, ref alignedY, edge);
        if (enteredX || enteredY)
            PlatformHaptics.Perform(HapticPattern.Alignment);

        previous = current;
    }

    private bool EnteredGuide(UIComponent component, UIRect current, UIRect previous, bool horizontal, ref bool aligned, UIResize edge)
    {
        bool wasAligned = aligned;
        float tolerance = AlignmentTolerance(wasAligned);
        aligned = IsAlignedToGuide(component, current, current, horizontal, tolerance, edge);

        // A whole sample can skip across a guide. Sweep the painted bounds to catch it, and only keep
        // the guide latched if the element actually ended the sample inside it.
        return !wasAligned && (aligned || previous != current && IsAlignedToGuide(component, current, previous, horizontal, 0.0f, edge));
    }

    private bool IsAlignedToGuide(UIComponent component, UIRect bounds, UIRect previous, bool horizontal, float tolerance, UIResize edge)
    {
        float min = horizontal ? bounds.Min.X : bounds.Min.Y;
        float center = horizontal ? bounds.Center.X : bounds.Center.Y;
        float max = horizontal ? bounds.Max.X : bounds.Max.Y;
        float previousMin = horizontal ? previous.Min.X : previous.Min.Y;
        float previousCenter = horizontal ? previous.Center.X : previous.Center.Y;
        float previousMax = horizontal ? previous.Max.X : previous.Max.Y;

        bool Touches(float from, float to, float guide) =>
            guide >= MathF.Min(from, to) - tolerance && guide <= MathF.Max(from, to) + tolerance;

        bool checkMin = edge == UIResize.None || (edge & (horizontal ? UIResize.Left : UIResize.Bottom)) != 0;
        bool checkMax = edge == UIResize.None || (edge & (horizontal ? UIResize.Right : UIResize.Top)) != 0;

        if (edge == UIResize.None && Touches(previousCenter, center, 0.0f))
            return true;

        if (component.Parent is not { } parent)
            return false;

        UIRect parentBounds = parent.Bounds;
        float parentMin = horizontal ? parentBounds.Min.X : parentBounds.Min.Y;
        float parentCenter = horizontal ? parentBounds.Center.X : parentBounds.Center.Y;
        float parentMax = horizontal ? parentBounds.Max.X : parentBounds.Max.Y;
        if (edge == UIResize.None && Touches(previousCenter, center, parentCenter))
            return true;
        if (edge != UIResize.None
            && ((checkMin && (Touches(previousMin, min, parentMin) || Touches(previousMin, min, parentCenter)))
                || (checkMax && (Touches(previousMax, max, parentMax) || Touches(previousMax, max, parentCenter)))))
            return true;

        var siblings = parent.Children;
        for (int i = 0; i < siblings.Count; i++)
        {
            UIComponent sibling = siblings[i];
            if (ReferenceEquals(sibling, component) || !sibling.Visible || edge == UIResize.None && document.IsSelected(sibling))
                continue;

            UIRect other = sibling.Bounds;
            float otherMin = horizontal ? other.Min.X : other.Min.Y;
            float otherCenter = horizontal ? other.Center.X : other.Center.Y;
            float otherMax = horizontal ? other.Max.X : other.Max.Y;

            if (checkMin && (Touches(previousMin, min, otherMin) || Touches(previousMin, min, otherMax))
                || checkMax && (Touches(previousMax, max, otherMax) || Touches(previousMax, max, otherMin))
                || edge == UIResize.None && Touches(previousCenter, center, otherCenter))
            {
                return true;
            }
        }

        return false;
    }

    // Where the pointer was last said to be, in whole units of the layout, null for off the canvas
    private (int X, int Y)? coordsShown;
    private readonly Dictionary<(int X, int Y), string> coordsCache = [];
    private const int MAX_COORDS_CACHE = 512;

    /// <summary>Says where the pointer is in the layout, made into text only when it has moved a whole unit.</summary>
    private void ShowCoords(bool over, Vector2 at)
    {
        (int X, int Y)? now = over ? ((int)MathF.Round(at.X), (int)MathF.Round(at.Y)) : null;
        if (now == coordsShown)
            return;

        coordsShown = now;
        if (now is not var (x, y))
        {
            coordsItem.Text = string.Empty;
            return;
        }

        if (!coordsCache.TryGetValue((x, y), out string? text))
        {
            if (coordsCache.Count >= MAX_COORDS_CACHE)
                coordsCache.Clear();
            coordsCache[(x, y)] = text = $"$(location) {x}, {y}";
        }

        coordsItem.Text = text;
    }

    /// <summary>
    /// Whether a point is on the canvas with nothing of the editor's own over it. The canvas is a hole in the editor its
    /// layouts are seen through, the innermost thing of the editor there is the canvas itself, and anything else found
    /// there (a little window like the settings, what is in it) is in front of it and has the pointer, not the layout under it.
    /// </summary>
    private static bool RectsOverlap(UIRect a, UIRect b) =>
        a.Min.X <= b.Max.X && a.Max.X >= b.Min.X && a.Min.Y <= b.Max.Y && a.Max.Y >= b.Min.Y;

    internal static bool HitTestPaletteButton(UIRect viewportBounds, UIRect buttonBounds, Vector2 point, bool viewportVisible, bool buttonVisible) =>
        viewportVisible && buttonVisible && viewportBounds.Contains(point) && buttonBounds.Contains(point);

    private void UpdatePaletteDrag(UIPointer pointer, bool pressed, bool released, bool overCanvas, Vector2 inLayout)
    {
        if (pressed && !overCanvas)
        {
            palettePressCandidate = null;
            bool paletteShown = paletteScroll.VisibleInHierarchy
                && !paletteScroll.IsHiddenByLayer
                && chrome.Popup is null
                && chrome.Dialog is null
                && artPicker is not { IsOpen: true };
            if (paletteShown)
            {
                Vector2 inChrome = chrome.ToLocal(pointer.Position);
                UIRect viewport = paletteScroll.Bounds.Shrink(paletteScroll.Padding);
                for (int i = 0; i < paletteButtons.Count && i < Palette.Length; i++)
                {
                    if (HitTestPaletteButton(viewport, paletteButtons[i].Bounds, inChrome, viewportVisible: true, paletteButtons[i].Visible))
                    {
                        palettePressCandidate = Palette[i];
                        palettePressStart = pointer.Position;
                        break;
                    }
                }
            }
        }

        if (palettePressCandidate is not null && pointer.Down)
        {
            if (paletteDragKind is null && Vector2.Distance(pointer.Position, palettePressStart) > 8.0f)
                paletteDragKind = palettePressCandidate;

            if (paletteDragKind is not null)
            {
                paletteDragOverCanvas = overCanvas;
                paletteDragLayoutPos = inLayout;
            }
        }

        if (released)
        {
            if (paletteDragKind is { } kind && overCanvas)
            {
                UIComponent? under = document.Module.FindAt(pointer.Position);
                UIComponent? hit = ResolveClick(document.OwnerOf(under));
                UIComponent? container = hit switch
                {
                    TabPanel { Selected: var page } tabs when page >= 0 && page < tabs.Children.Count => tabs.Children[page],
                    TabPanel tabs => tabs,
                    Panel panel => panel,
                    _ => null
                };
                if (kind == "include")
                {
                    PromptAddInclude(container, inLayout);
                }
                else if (document.Add(kind, container) is { } added)
                {
                    Vector2 targetPos = container is not null ? inLayout - container.Bounds.Center : inLayout;
                    if (settings.Snap > 0.0f)
                        targetPos = new Vector2(MathF.Round(targetPos.X / settings.Snap) * settings.Snap, MathF.Round(targetPos.Y / settings.Snap) * settings.Snap);
                    added.Position = targetPos;
                    browsing = false;
                    Select(added);
                    treeDirty = codeDirty = inspectorDirty = true;
                    recordPending = true;
                    settleTimer = 0.0f;
                    context.Notices.Say($"Dropped {kind.Replace('_', ' ')} onto canvas");
                }
            }
            palettePressCandidate = null;
            paletteDragKind = null;
            paletteDragOverCanvas = false;
        }
    }

    private bool PointerOnCanvas(Vector2 world)
    {
        if (IsPointerOverCanvasHud(world))
            return false;

        if (!canvas.Bounds.Contains(chrome.ToLocal(world)))
            return false;

        UIComponent? over = chrome.FindAt(world);
        return over is null || over == canvas;
    }
}
