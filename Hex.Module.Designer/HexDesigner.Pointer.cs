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
    private Vector2 dragLast;
    private UIRect dragGuideBounds;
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

        // The code has no canvas to point at
        if (!LayoutTools)
        {
            pointerWasDown = pointer.Down;
            dragging = false;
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

        // Where the pointer is in the layout, in its own units, for lining things up by number
        ShowCoords(overCanvas, inLayout);

        // A double click edits the text of what's under it, worked out alongside everything below (see Texts)
        TrackClicks(pointer, pressed, released, overCanvas, inLayout);

        // The hover of what is pointed at, so it can be seen while it is set up. Not while it is being dragged about
        HoldHover(overCanvas && !dragging ? document.Module.FindAt(pointer.Position) : null);

        if (UpdateCanvasPan(inChrome, overCanvas, pressed))
        {
            dragging = false;
            wasSnappedX = wasSnappedY = false;
            return;
        }

        // An edge of what is selected, dragged to make it bigger, before the press is taken for anything else
        if (!dragging && UpdateCanvasHandles(pointer, inLayout, overCanvas, pressed))
            return;

        if (pressed && overCanvas)
        {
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

            // Pressing on something that's selected already drags all of the selection, a click without a drag
            // selects only it (see below)
            clickedSelected = hit is not null && document.IsSelected(hit) && !Modifier() ? hit : null;
            if (clickedSelected is null)
                Pick(hit);

            dragging = document.Selection.Count > 0 && (hit is null || document.IsSelected(hit));
            dragMoved = false;
            dragLast = inLayout;
            // Pressing an already-aligned element starts inside the guide.
            if (document.Selected is { } selected)
                SeedGuides(selected, out dragGuideBounds, out wasSnappedX, out wasSnappedY);
        }
        else if (dragging && pointer.Down)
        {
            // On the grid if there is one, what the pointer moved past the last line of it waits for the next
            Vector2 moved = Snapped(inLayout - dragLast);
            if (moved != Vector2.Zero)
            {
                foreach (var moving in document.TopSelection())
                    moving.Position += moved;

                dragLast += moved;
                dragMoved = true;
                codeDirty = true;
            }

            if (document.Selected is { } selected)
                TapOnGuideEntry(selected, ref dragGuideBounds, ref wasSnappedX, ref wasSnappedY);
        }

        if (released && dragging)
        {
            dragging = false;
            wasSnappedX = wasSnappedY = false;

            if (!dragMoved && clickedSelected is { } only)
                Select(only);
            clickedSelected = null;

            // The numbers in the inspector are from before the drag
            inspectorDirty = true;
        }
    }

    private void SeedGuides(UIComponent component, out UIRect bounds, out bool alignedX, out bool alignedY, UIResize edge = UIResize.None)
    {
        bounds = component.Bounds;
        float tolerance = AlignmentTolerance(false);
        alignedX = IsAlignedToGuide(component, bounds, true, tolerance, edge);
        alignedY = IsAlignedToGuide(component, bounds, false, tolerance, edge);
    }

    private void TapOnGuideEntry(UIComponent component, ref UIRect previous, ref bool alignedX, ref bool alignedY, UIResize edge = UIResize.None)
    {
        bool enteredX = EnteredGuide(component, previous, true, ref alignedX, edge);
        bool enteredY = EnteredGuide(component, previous, false, ref alignedY, edge);
        if (enteredX || enteredY)
            PlatformHaptics.Perform(HapticPattern.Alignment);

        previous = component.Bounds;
    }

    private bool EnteredGuide(UIComponent component, UIRect previous, bool horizontal, ref bool aligned, UIResize edge)
    {
        UIRect current = component.Bounds;
        bool wasAligned = aligned;
        float tolerance = AlignmentTolerance(wasAligned);
        aligned = IsAlignedToGuide(component, current, horizontal, tolerance, edge);

        // A whole sample can skip across a guide. Sweep the painted bounds to catch it, and only keep
        // the guide latched if the element actually ended the sample inside it.
        return !wasAligned && (aligned || previous != current && IsAlignedToGuide(component, previous, horizontal, 0.0f, edge));
    }

    private bool IsAlignedToGuide(UIComponent component, UIRect previous, bool horizontal, float tolerance, UIResize edge)
    {
        UIRect bounds = component.Bounds;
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
        float parentCenter = horizontal ? parentBounds.Center.X : parentBounds.Center.Y;
        if (edge == UIResize.None && Touches(previousCenter, center, parentCenter))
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
    private bool PointerOnCanvas(Vector2 world)
    {
        if (!canvas.Bounds.Contains(chrome.ToLocal(world)))
            return false;

        UIComponent? over = chrome.FindAt(world);
        return over is null || over == canvas;
    }
}
