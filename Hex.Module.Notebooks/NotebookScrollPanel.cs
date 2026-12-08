using Horizon.UI.Components;

namespace Hex.Module.Notebooks;

/// <summary>Document zoom belongs to notebook content; the surrounding IDE keeps its own scale.</summary>
internal sealed class NotebookScrollPanel : ScrollPanel
{
    private bool anchored;

    public NotebookScrollPanel()
    {
        OnZoom = delta =>
        {
            if (Zoom is not { } zoom)
                return false;
            zoom(Horizon.Input.PreciseScroll.ZoomSteps(delta, PreciseWheel));
            return true;
        };
        OnPinch = amount =>
        {
            if (Pinch is not { } pinch)
                return false;
            pinch(Horizon.Input.PreciseScroll.PinchFactor(amount));
            return true;
        };
        OnSmartZoom = () =>
        {
            if (SmartZoom is not { } smart)
                return false;
            smart();
            return true;
        };
    }

    // Capture before changing content sizes. Several wheel notches before the next
    // layout share this anchor rather than recapturing stale cell bounds.
    public void PreserveCentre(IEnumerable<UIComponent> cells)
    {
        if (anchored || Bounds.Height <= 0) return;
        float y = Bounds.Shrink(Padding).Center.Y;
        UIComponent? nearest = null;
        float distance = float.MaxValue;
        foreach (UIComponent cell in cells)
        {
            if (!cell.Visible || cell.Bounds.Height <= 0) continue;
            float gap = MathF.Abs(y - Math.Clamp(y, cell.Bounds.Min.Y, cell.Bounds.Max.Y));
            if (gap >= distance) continue;
            nearest = cell;
            distance = gap;
        }
        if (nearest is not null)
        {
            anchored = true;
            AnchorTo(nearest, (nearest.Bounds.Max.Y - y) / nearest.Bounds.Height, viewportFraction: 0.5f);
        }
    }

    protected override void Arrange(Horizon.UI.UIRect content)
    {
        anchored = false;
        base.Arrange(content);
    }

    public Action<float>? Zoom { get; set; }

    /// <summary>A pinch zooms by this factor, a smart zoom goes between the usual size and a bigger one.</summary>
    public Action<float>? Pinch { get; set; }
    public Action? SmartZoom { get; set; }
}
