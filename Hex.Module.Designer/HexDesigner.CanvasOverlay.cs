using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Dawn;

/// <summary>
/// Renders designer-only vector overlays directly on the stage compositor in layout space:
/// adaptive background grid, hover outline, magnetic smart alignment guides, Alt-hover redline distances,
/// anchor pin indicator, and marquee rubber-band selection box.
/// </summary>
internal sealed partial class HexDesigner
{
    internal readonly record struct SmartGuideLine(bool Vertical, float Position, float SpanMin, float SpanMax);

    internal bool showCanvasGrid = true;
    internal bool smartGuidesEnabled = true;

    private readonly List<SmartGuideLine> activeGuides = [];
    private UIComponent? hoveredOnCanvas;
    private bool marqueeActive;
    private Vector2 marqueeStart, marqueeCurrent;

    private const int DESIGNER_OVERLAY_PART = -7010;

    internal void PaintDesignerOverlay(UIDrawList list, UIModule module)
    {
        if (!LayoutTools || !canvas.IsShownInHierarchy || !ReferenceEquals(module, document.Module))
            return;

        UISkin skin = compositor.Skin ?? list.Skin;
        float invScale = 1.0f / MathF.Max(0.05f, module.Scale.X * module.UnitScale);
        float px = MathF.Max(0.5f, invScale);

        // 1. Adaptive dot/line layout grid inside the module viewport
        if (showCanvasGrid)
            PaintLayoutGrid(list, module, skin, px);

        // 1b. Optional wireframe bounds outlines for every visible component (Layout Debugger)
        if (showWireframeBounds)
        {
            Vector4 wireCol = skin.Tokens.ResolveInk(UIInkRole.Info) with { W = 0.42f };
            foreach (var (comp, _) in document.Walk())
            {
                if (!comp.Visible || comp.IsHiddenByLayer || comp.Bounds.IsEmpty) continue;
                list.Outline(comp.Bounds, px, wireCol);
            }
        }

        // 1c. Palette drag-to-canvas drop ghost preview
        if (paletteDragKind is not null && paletteDragOverCanvas)
        {
            Vector4 ghostFill = skin.Tokens.ResolveInk(UIInkRole.Accent) with { W = 0.18f };
            Vector4 ghostBorder = skin.Tokens.ResolveInk(UIInkRole.Accent) with { W = 0.92f };
            UIRect ghostBox = UIRect.FromCenter(paletteDragLayoutPos, new Vector2(120.0f, 34.0f));
            list.Rect(ghostBox, ghostFill);
            list.Outline(ghostBox, px * 1.5f, ghostBorder);
            PaintDistancePill(list, paletteDragLayoutPos, $"+ {paletteDragKind.Replace('_', ' ')}", MathF.Max(0.11f, 0.14f * px), px, ghostBorder, new Vector4(1, 1, 1, 1));
        }

        // 2. Subtle hover outline before clicking
        if (!dragging && resizing is null && !marqueeActive && hoveredOnCanvas is { Visible: true } hov
            && !document.IsSelected(hov) && !hov.Bounds.IsEmpty)
        {
            Vector4 hoverCol = skin.Tokens.ResolveInk(UIInkRole.Accent) with { W = 0.55f };
            list.Outline(hov.Bounds, px * 1.25f, hoverCol);
        }

        // 3. Anchor pin on the selected component's parent
        if (document.Selection.Count == 1 && document.Selected is { Parent: { } par } sel && !sel.Bounds.IsEmpty)
            PaintAnchorPin(list, sel, par, skin, px);

        // 4. Magnetic Smart Guides while dragging or resizing
        if (activeGuides.Count > 0)
        {
            Vector4 guideCol = new(1.0f, 0.28f, 0.62f, 0.92f);
            float lineW = px * 1.25f;
            for (int i = 0; i < activeGuides.Count; i++)
            {
                SmartGuideLine g = activeGuides[i];
                UIRect rect = g.Vertical
                    ? new UIRect(new Vector2(g.Position - lineW * 0.5f, g.SpanMin), new Vector2(g.Position + lineW * 0.5f, g.SpanMax))
                    : new UIRect(new Vector2(g.SpanMin, g.Position - lineW * 0.5f), new Vector2(g.SpanMax, g.Position + lineW * 0.5f));
                list.Rect(rect, guideCol);
            }
        }

        // 5. Alt-hover redline distance measurements between selected and hovered component
        if (IsAltDown() && document.Selected is { } selRef && hoveredOnCanvas is { } hovRef
            && !ReferenceEquals(selRef, hovRef) && !selRef.Bounds.IsEmpty && !hovRef.Bounds.IsEmpty)
        {
            PaintRedlineDistances(list, selRef.Bounds, hovRef.Bounds, skin, px);
        }

        // 6. Marquee rubber-band selection rectangle
        if (marqueeActive)
        {
            UIRect box = MarqueeRect();
            if (box.Width > 0.5f && box.Height > 0.5f)
            {
                Vector4 accent = skin.Tokens.ResolveInk(UIInkRole.Accent);
                list.Rect(box, accent with { W = 0.14f });
                list.Outline(box, px * 1.25f, accent with { W = 0.92f });
            }
        }
    }

    private void PaintLayoutGrid(UIDrawList list, UIModule module, UISkin skin, float px)
    {
        if (module.Viewport is not { } vp || vp.Width <= 0.0f || vp.Height <= 0.0f) return;

        float baseStep = settings.Snap >= 4.0f ? settings.Snap : 16.0f;
        // Scale step up automatically when zoomed far out so grid never becomes visual noise
        float step = baseStep;
        while (step / px < 14.0f && step < 512.0f)
            step *= 2.0f;

        Vector4 minorCol = skin.Tokens.ResolveInk(UIInkRole.Muted) with { W = 0.09f };
        Vector4 majorCol = skin.Tokens.ResolveInk(UIInkRole.Muted) with { W = 0.18f };
        float majorStep = step * 4.0f;

        float startX = MathF.Ceiling(vp.Min.X / step) * step;
        for (float x = startX; x <= vp.Max.X; x += step)
        {
            bool major = MathF.Abs(MathF.Round(x / majorStep) * majorStep - x) < 0.01f;
            list.Rect(new UIRect(new Vector2(x, vp.Min.Y), new Vector2(x + px, vp.Max.Y)), major ? majorCol : minorCol);
        }

        float startY = MathF.Ceiling(vp.Min.Y / step) * step;
        for (float y = startY; y <= vp.Max.Y; y += step)
        {
            bool major = MathF.Abs(MathF.Round(y / majorStep) * majorStep - y) < 0.01f;
            list.Rect(new UIRect(new Vector2(vp.Min.X, y), new Vector2(vp.Max.X, y + px)), major ? majorCol : minorCol);
        }
    }

    private static void PaintAnchorPin(UIDrawList list, UIComponent selected, UIComponent parent, UISkin skin, float px)
    {
        UIRect content = parent.Bounds.Shrink(parent.Padding);
        float ax = selected.Anchor switch
        {
            Origin.Left or Origin.TopLeft or Origin.BottomLeft => content.Min.X,
            Origin.Right or Origin.TopRight or Origin.BottomRight => content.Max.X,
            _ => content.Center.X
        };
        float ay = selected.Anchor switch
        {
            Origin.Bottom or Origin.BottomLeft or Origin.BottomRight => content.Min.Y,
            Origin.Top or Origin.TopLeft or Origin.TopRight => content.Max.Y,
            _ => content.Center.Y
        };

        var pin = new Vector2(ax, ay);
        float arm = 5.0f * px;
        float thick = 1.5f * px;
        Vector4 pinCol = skin.Tokens.ResolveInk(UIInkRole.Info) with { W = 0.85f };
        list.Rect(new UIRect(new Vector2(pin.X - arm, pin.Y - thick * 0.5f), new Vector2(pin.X + arm, pin.Y + thick * 0.5f)), pinCol);
        list.Rect(new UIRect(new Vector2(pin.X - thick * 0.5f, pin.Y - arm), new Vector2(pin.X + thick * 0.5f, pin.Y + arm)), pinCol);
    }

    private static void PaintRedlineDistances(UIDrawList list, UIRect a, UIRect b, UISkin skin, float px)
    {
        Vector4 red = new(1.0f, 0.30f, 0.42f, 0.95f);
        Vector4 pillBg = new(0.92f, 0.22f, 0.36f, 0.96f);
        Vector4 pillText = new(1.0f, 1.0f, 1.0f, 1.0f);
        float lineW = px * 1.25f;
        float textScale = MathF.Max(0.11f, 0.14f * px);

        // Horizontal distance between A and B
        float gapX = 0.0f;
        float x0 = 0.0f, x1 = 0.0f;
        if (b.Min.X > a.Max.X) { x0 = a.Max.X; x1 = b.Min.X; gapX = x1 - x0; }
        else if (a.Min.X > b.Max.X) { x0 = b.Max.X; x1 = a.Min.X; gapX = x1 - x0; }
        if (gapX >= 1.0f)
        {
            float midY = a.Center.Y;
            list.Rect(new UIRect(new Vector2(x0, midY - lineW * 0.5f), new Vector2(x1, midY + lineW * 0.5f)), red);
            PaintDistancePill(list, new Vector2((x0 + x1) * 0.5f, midY + 8.0f * px), $"{MathF.Round(gapX):0}", textScale, px, pillBg, pillText);
        }

        // Vertical distance between A and B
        float gapY = 0.0f;
        float y0 = 0.0f, y1 = 0.0f;
        if (b.Min.Y > a.Max.Y) { y0 = a.Max.Y; y1 = b.Min.Y; gapY = y1 - y0; }
        else if (a.Min.Y > b.Max.Y) { y0 = b.Max.Y; y1 = a.Min.Y; gapY = y1 - y0; }
        if (gapY >= 1.0f)
        {
            float midX = a.Center.X;
            list.Rect(new UIRect(new Vector2(midX - lineW * 0.5f, y0), new Vector2(midX + lineW * 0.5f, y1)), red);
            PaintDistancePill(list, new Vector2(midX + 14.0f * px, (y0 + y1) * 0.5f), $"{MathF.Round(gapY):0}", textScale, px, pillBg, pillText);
        }
    }

    private static void PaintDistancePill(UIDrawList list, Vector2 center, string text, float scale, float px, Vector4 bg, Vector4 fg)
    {
        Vector2 measured = list.Skin.Font.Measure(text, scale, markup: false);
        Vector2 pad = new(4.0f * px, 2.0f * px);
        UIRect pill = UIRect.FromCenter(center, measured + pad * 2.0f);
        list.Rect(pill, bg);
        list.Text(text, new Vector2(pill.Min.X + pad.X, pill.Max.Y - pad.Y), scale, fg, markup: false);
    }

    private UIRect MarqueeRect() =>
        new(Vector2.Min(marqueeStart, marqueeCurrent), Vector2.Max(marqueeStart, marqueeCurrent));

    private bool IsShiftDown() =>
        context.Keyboard.IsDown(Horizon.Input.Key.ShiftLeft) || context.Keyboard.IsDown(Horizon.Input.Key.ShiftRight);

    private bool IsAltDown() =>
        context.Keyboard.IsDown(Horizon.Input.Key.AltLeft) || context.Keyboard.IsDown(Horizon.Input.Key.AltRight);

    private readonly List<UIRect> siblingGuideBuffer = [];

    /// <summary>Computes smart-guide snap delta and active guide lines for <paramref name="moving"/> against its parent &amp; siblings.</summary>
    internal Vector2 ComputeSmartGuidesAndSnap(UIComponent moving, float tolerance, List<SmartGuideLine> outGuides) =>
        ComputeSmartGuidesAndSnap(moving.Bounds, moving, tolerance, outGuides, UIResize.None, out _, out _);

    /// <summary>Computes smart-guide snap delta and active guide lines for projected <paramref name="projectedBounds"/> of <paramref name="moving"/>.</summary>
    internal Vector2 ComputeSmartGuidesAndSnap(
        UIRect projectedBounds,
        UIComponent moving,
        float tolerance,
        List<SmartGuideLine> outGuides,
        UIResize edges,
        out bool snappedX,
        out bool snappedY)
    {
        if (moving.Parent is not { } parent)
        {
            outGuides.Clear();
            snappedX = snappedY = false;
            return Vector2.Zero;
        }

        CollectSiblingGuideBounds(parent, moving, siblingGuideBuffer);
        return ComputeSmartGuideSnap(projectedBounds, parent.Bounds, siblingGuideBuffer, tolerance, outGuides, edges, out snappedX, out snappedY);
    }

    private void CollectSiblingGuideBounds(UIComponent parent, UIComponent moving, List<UIRect> into)
    {
        into.Clear();
        IReadOnlyList<UIComponent> siblings = parent.Children;
        for (int i = 0; i < siblings.Count; i++)
        {
            UIComponent sib = siblings[i];
            if (ReferenceEquals(sib, moving) || !sib.Visible || document.IsSelected(sib))
                continue;
            UIRect sb = sib.Bounds;
            if (!sb.IsEmpty)
                into.Add(sb);
        }
    }

    internal static Vector2 ComputeSmartGuideSnap(
        UIRect me,
        UIRect? parentBounds,
        IReadOnlyList<UIRect> siblingBounds,
        float tolerance,
        List<SmartGuideLine> outGuides,
        UIResize edges,
        out bool snappedX,
        out bool snappedY)
    {
        outGuides.Clear();
        snappedX = snappedY = false;
        if (me.IsEmpty)
            return Vector2.Zero;

        float bestDx = float.MaxValue;
        SmartGuideLine? bestV = null;
        float bestDy = float.MaxValue;
        SmartGuideLine? bestH = null;

        void TryVertical(float myCoord, float targetCoord, float spanMin, float spanMax)
        {
            float d = targetCoord - myCoord;
            if (MathF.Abs(d) <= tolerance && MathF.Abs(d) < MathF.Abs(bestDx))
            {
                bestDx = d;
                bestV = new SmartGuideLine(true, targetCoord, MathF.Min(me.Min.Y, spanMin), MathF.Max(me.Max.Y, spanMax));
            }
        }

        void TryHorizontal(float myCoord, float targetCoord, float spanMin, float spanMax)
        {
            float d = targetCoord - myCoord;
            if (MathF.Abs(d) <= tolerance && MathF.Abs(d) < MathF.Abs(bestDy))
            {
                bestDy = d;
                bestH = new SmartGuideLine(false, targetCoord, MathF.Min(me.Min.X, spanMin), MathF.Max(me.Max.X, spanMax));
            }
        }

        bool isResize = edges != UIResize.None;
        bool checkLeft = (edges & UIResize.Left) != 0;
        bool checkRight = (edges & UIResize.Right) != 0;
        bool checkBottom = (edges & UIResize.Bottom) != 0;
        bool checkTop = (edges & UIResize.Top) != 0;

        if (parentBounds is { } pb && !pb.IsEmpty)
        {
            if (!isResize)
            {
                TryVertical(me.Center.X, pb.Center.X, pb.Min.Y, pb.Max.Y);
                TryHorizontal(me.Center.Y, pb.Center.Y, pb.Min.X, pb.Max.X);
            }
            else
            {
                if (checkLeft)
                {
                    TryVertical(me.Min.X, pb.Min.X, pb.Min.Y, pb.Max.Y);
                    TryVertical(me.Min.X, pb.Center.X, pb.Min.Y, pb.Max.Y);
                }
                if (checkRight)
                {
                    TryVertical(me.Max.X, pb.Max.X, pb.Min.Y, pb.Max.Y);
                    TryVertical(me.Max.X, pb.Center.X, pb.Min.Y, pb.Max.Y);
                }
                if (checkBottom)
                {
                    TryHorizontal(me.Min.Y, pb.Min.Y, pb.Min.X, pb.Max.X);
                    TryHorizontal(me.Min.Y, pb.Center.Y, pb.Min.X, pb.Max.X);
                }
                if (checkTop)
                {
                    TryHorizontal(me.Max.Y, pb.Max.Y, pb.Min.X, pb.Max.X);
                    TryHorizontal(me.Max.Y, pb.Center.Y, pb.Min.X, pb.Max.X);
                }
            }
        }

        for (int i = 0; i < siblingBounds.Count; i++)
        {
            UIRect sb = siblingBounds[i];
            if (sb.IsEmpty)
                continue;

            if (!isResize)
            {
                TryVertical(me.Min.X, sb.Min.X, sb.Min.Y, sb.Max.Y);
                TryVertical(me.Min.X, sb.Max.X, sb.Min.Y, sb.Max.Y);
                TryVertical(me.Max.X, sb.Max.X, sb.Min.Y, sb.Max.Y);
                TryVertical(me.Max.X, sb.Min.X, sb.Min.Y, sb.Max.Y);
                TryVertical(me.Center.X, sb.Center.X, sb.Min.Y, sb.Max.Y);

                TryHorizontal(me.Min.Y, sb.Min.Y, sb.Min.X, sb.Max.X);
                TryHorizontal(me.Min.Y, sb.Max.Y, sb.Min.X, sb.Max.X);
                TryHorizontal(me.Max.Y, sb.Max.Y, sb.Min.X, sb.Max.X);
                TryHorizontal(me.Max.Y, sb.Min.Y, sb.Min.X, sb.Max.X);
                TryHorizontal(me.Center.Y, sb.Center.Y, sb.Min.X, sb.Max.X);
            }
            else
            {
                if (checkLeft)
                {
                    TryVertical(me.Min.X, sb.Min.X, sb.Min.Y, sb.Max.Y);
                    TryVertical(me.Min.X, sb.Max.X, sb.Min.Y, sb.Max.Y);
                }
                if (checkRight)
                {
                    TryVertical(me.Max.X, sb.Max.X, sb.Min.Y, sb.Max.Y);
                    TryVertical(me.Max.X, sb.Min.X, sb.Min.Y, sb.Max.Y);
                }
                if (checkBottom)
                {
                    TryHorizontal(me.Min.Y, sb.Min.Y, sb.Min.X, sb.Max.X);
                    TryHorizontal(me.Min.Y, sb.Max.Y, sb.Min.X, sb.Max.X);
                }
                if (checkTop)
                {
                    TryHorizontal(me.Max.Y, sb.Max.Y, sb.Min.X, sb.Max.X);
                    TryHorizontal(me.Max.Y, sb.Min.Y, sb.Min.X, sb.Max.X);
                }
            }
        }

        Vector2 snap = Vector2.Zero;
        if (bestV is { } vg)
        {
            snap.X = bestDx;
            snappedX = true;
            outGuides.Add(vg);
        }
        if (bestH is { } hg)
        {
            snap.Y = bestDy;
            snappedY = true;
            outGuides.Add(hg);
        }

        return snap;
    }
}
