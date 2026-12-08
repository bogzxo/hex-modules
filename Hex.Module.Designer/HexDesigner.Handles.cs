using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Skinning;

namespace Hex.Dawn;

// What is selected in the canvas dragged bigger by its edges, and moves landing on the grid.
internal sealed partial class HexDesigner
{
    // How near an edge of what is selected in the canvas the pointer has hold of it, inside and out, in the layout's units
    private const float HANDLE_INSIDE = 7.0f, HANDLE_OUTSIDE = 5.0f;

    // What is being dragged bigger in the canvas, null for nothing
    private UIComponent? resizing;
    private UIRect resizeGuideBounds, resizeStartBounds;
    private Vector2 resizeFromPoint;
    private bool resizeGuideX, resizeGuideY;

    /// <summary>
    /// Helper method to let the one thing that is selected be dragged bigger by its edges, the tabs on them are the
    /// compositor's to draw. Returns whether the pointer is busy with that, in which case it is nobody else's.
    /// </summary>
    private bool UpdateCanvasHandles(UIPointer pointer, Vector2 inLayout, bool overCanvas, bool pressed)
    {
        if (resizing is { } held)
        {
            if (pointer.Down)
            {
                bool lockAspect = IsShiftDown();
                bool fromCenter = IsAltDown();
                Vector2 prevPos = held.Position;
                Vector2 prevSize = held.Size;

                // Evaluate unsnapped size/bounds first so smart guides read projected bounds rather than 1-frame-stale Bounds
                held.DragResizeAnchored(inLayout, 0.0f, lockAspect: lockAspect, fromCenter: fromCenter);
                UIRect projectedUnsnapped = ProjectResizedBounds(resizeStartBounds, held.Size, held.ActiveGrip, fromCenter);

                bool snapX = false, snapY = false;
                Vector2 guideSnap = Vector2.Zero;
                if (smartGuidesEnabled)
                    guideSnap = ComputeSmartGuidesAndSnap(projectedUnsnapped, held, AlignmentTolerance(true), activeGuides, held.ActiveGrip, out snapX, out snapY);
                else
                    activeGuides.Clear();

                if (snapX || snapY)
                {
                    Vector2 adjusted = ComputeSnappedResizePoint(inLayout, resizeFromPoint, resizeStartBounds.Size, held.ActiveGrip, guideSnap, snapX, snapY, settings.Snap, fromCenter);
                    held.DragResizeAnchored(adjusted, snap: 0.0f, lockAspect: lockAspect, fromCenter: fromCenter);
                }
                else if (settings.Snap > 0.0f)
                {
                    held.DragResizeAnchored(inLayout, settings.Snap, lockAspect: lockAspect, fromCenter: fromCenter);
                }

                if (held.Position != prevPos || held.Size != prevSize)
                {
                    // The pointer is wherever the zoom put it, the code shouldn't read 318.39996 for it
                    held.Position = Tenths(held.Position);
                    held.Size = Tenths(held.Size);
                    codeDirty = true;
                }

                UIRect projectedFinal = ProjectResizedBounds(resizeStartBounds, held.Size, held.ActiveGrip, fromCenter);
                TapOnGuideEntry(held, projectedFinal, ref resizeGuideBounds, ref resizeGuideX, ref resizeGuideY, held.ActiveGrip);
            }
            else
            {
                held.EndResize();
                resizing = null;
                activeGuides.Clear();

                // The numbers in the inspector are from before the drag
                inspectorDirty = true;
                stage.HighlightLitGrips = UIResize.None;
            }

            return true;
        }

        UIComponent? only = settings.CanvasHandles && document.Selection.Count == 1 ? document.Selected : null;
        stage.HighlightGrips = only is null ? UIResize.None : UIResize.All;

        // Zoom-invariant screen-space grip tolerance so corner/edge handles feel identical at 25% and 400% zoom
        float invScale = 1.0f / MathF.Max(0.05f, document.Module.Scale.X * document.Module.UnitScale);
        UIResize on = only is not null && overCanvas
            ? only.EdgesAt(inLayout, UIResize.All, HANDLE_INSIDE * invScale, HANDLE_OUTSIDE * invScale)
            : UIResize.None;
        stage.HighlightLitGrips = on;

        if (!pressed || on == UIResize.None)
            return false;

        resizeStartBounds = only!.Bounds;
        resizeFromPoint = inLayout;
        only.BeginResize(on, inLayout);
        stage.HighlightLitGrips = on;
        resizing = only;
        SeedGuides(only, out resizeGuideBounds, out resizeGuideX, out resizeGuideY, on);
        return true;
    }

    internal static UIRect ProjectResizedBounds(UIRect startBounds, Vector2 newSize, UIResize edges, bool fromCenter)
    {
        if (fromCenter)
            return UIRect.FromCenter(startBounds.Center, newSize);

        float minX = (edges & UIResize.Left) != 0 ? startBounds.Max.X - newSize.X : startBounds.Min.X;
        float maxX = (edges & UIResize.Right) != 0 ? startBounds.Min.X + newSize.X : startBounds.Max.X;
        if ((edges & UIResize.Horizontal) == 0)
        {
            minX = startBounds.Min.X;
            maxX = startBounds.Max.X;
        }

        float minY = (edges & UIResize.Bottom) != 0 ? startBounds.Max.Y - newSize.Y : startBounds.Min.Y;
        float maxY = (edges & UIResize.Top) != 0 ? startBounds.Min.Y + newSize.Y : startBounds.Max.Y;
        if ((edges & UIResize.Vertical) == 0)
        {
            minY = startBounds.Min.Y;
            maxY = startBounds.Max.Y;
        }

        return new UIRect(new Vector2(minX, minY), new Vector2(maxX, maxY));
    }

    internal static Vector2 ComputeSnappedResizePoint(
        Vector2 inLayout,
        Vector2 resizeFrom,
        Vector2 startSize,
        UIResize edges,
        Vector2 guideSnap,
        bool snapX,
        bool snapY,
        float gridSnap,
        bool fromCenter)
    {
        float mult = fromCenter ? 2.0f : 1.0f;
        float px = inLayout.X;
        float py = inLayout.Y;

        if ((edges & UIResize.Horizontal) != 0)
        {
            if (snapX)
            {
                px = inLayout.X + guideSnap.X / mult;
            }
            else if (gridSnap > 0.0f)
            {
                bool isRight = (edges & UIResize.Right) != 0;
                float movedX = inLayout.X - resizeFrom.X;
                float rawWide = startSize.X + (isRight ? movedX : -movedX) * mult;
                float snappedWide = MathF.Round(rawWide / gridSnap) * gridSnap;
                float dw = snappedWide - rawWide;
                px = inLayout.X + (isRight ? dw : -dw) / mult;
            }
        }

        if ((edges & UIResize.Vertical) != 0)
        {
            if (snapY)
            {
                py = inLayout.Y + guideSnap.Y / mult;
            }
            else if (gridSnap > 0.0f)
            {
                bool isTop = (edges & UIResize.Top) != 0;
                float movedY = inLayout.Y - resizeFrom.Y;
                float rawTall = startSize.Y + (isTop ? movedY : -movedY) * mult;
                float snappedTall = MathF.Round(rawTall / gridSnap) * gridSnap;
                float dh = snappedTall - rawTall;
                py = inLayout.Y + (isTop ? dh : -dh) / mult;
            }
        }

        return new Vector2(px, py);
    }

    /// <summary>
    /// Helper method to have a move land on the grid, if there is one, and on tenths of a pixel if there isn't (the
    /// pointer is wherever the zoom put it, and a position of 26.770752 in the code helps nobody). What is left over
    /// stays with the pointer.
    /// </summary>
    private Vector2 Snapped(Vector2 moved)
    {
        if (settings.Snap <= 0.0f)
            return Tenths(moved);

        return new Vector2(MathF.Truncate(moved.X / settings.Snap), MathF.Truncate(moved.Y / settings.Snap)) * settings.Snap;
    }

    private static Vector2 Tenths(Vector2 value) => new(MathF.Round(value.X, 1), MathF.Round(value.Y, 1));
}
