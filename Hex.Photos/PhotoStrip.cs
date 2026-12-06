using System.Numerics;

using Horizon.Graphics;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Photos;

/// <summary>
/// The filmstrip along the bottom: the folder's pictures small, the one shown in the middle with the accent round it,
/// the others either side as far as there's room. A click shows one, the wheel over it walks. It draws what it's given
/// (<see cref="Thumb"/> by index, null for one not decoded yet, a grey cell then) and says which it would like
/// (<see cref="InSight"/>).
/// </summary>
internal sealed class PhotoStrip : UIComponent
{
    /// <summary>How tall the strip is, and how big a cell and the gap between them.</summary>
    public const float HEIGHT = 84.0f, CELL = 64.0f, GAP = 8.0f;

    /// <summary>The strip's ground, the window's bar tint over its material.</summary>
    public Vector4 Ground { get; set; } = new(0.04f, 0.04f, 0.05f, 0.82f);

    /// <summary>The picture shown, the middle cell.</summary>
    public int Current { get; set; } = -1;

    /// <summary>How many pictures there are.</summary>
    public int Count { get; set; }

    /// <summary>A picture's small texture by its index, null for none yet.</summary>
    public Func<int, Texture?>? Thumb { get; set; }

    /// <summary>Told of a picture clicked, by index.</summary>
    public Action<int>? OnPick { get; set; }

    /// <summary>Told of a walk by the wheel, -1 or 1.</summary>
    public Action<int>? OnWalk { get; set; }

    protected override bool HitTestVisible => true;

    protected override Vector2 Measure(UISkin skin) => new(0.0f, HEIGHT);

    /// <summary>The first and last index that fit in the strip as it's laid out now, with one more either side.</summary>
    public (int First, int Last) InSight
    {
        get
        {
            if (Current < 0 || Count == 0)
                return (0, -1);
            int either = (int)MathF.Ceiling(MathF.Max(Bounds.Width, 640.0f) / 2.0f / (CELL + GAP)) + 1;
            return (Math.Max(0, Current - either), Math.Min(Count - 1, Current + either));
        }
    }

    private Vector2 CellCenter(int index) =>
        new(Bounds.Center.X + (index - Current) * (CELL + GAP), Bounds.Center.Y);

    protected override void Paint(UIDrawList list)
    {
        UISkin skin = list.Skin;
        list.Rect(Bounds, Ground);
        if (Current < 0)
            return;

        list.PushClip(Bounds);
        var (first, last) = InSight;
        for (int index = first; index <= last; index++)
        {
            Vector2 center = CellCenter(index);
            UIRect cell = UIRect.FromCenter(center, new Vector2(CELL, CELL));
            if (cell.Max.X < Bounds.Min.X || cell.Min.X > Bounds.Max.X)
                continue;

            if (Thumb?.Invoke(index) is { IsValid: true } texture)
            {
                float scale = MathF.Min(CELL / texture.Width, CELL / texture.Height);
                list.Image(texture, UIRect.FromCenter(center, new Vector2(texture.Width * scale, texture.Height * scale)),
                    index == Current ? Vector4.One : new Vector4(0.72f, 0.72f, 0.72f, 1.0f));
            }
            else
            {
                list.Rect(UIRect.FromCenter(center, new Vector2(CELL * 0.8f, CELL * 0.6f)), new Vector4(1.0f, 1.0f, 1.0f, 0.06f));
            }

            if (index == Current)
            {
                UIRect ring = UIRect.FromCenter(center, new Vector2(CELL + 6.0f, CELL + 6.0f));
                Vector4 accent = skin.AccentColor with { W = 1.0f };
                list.Rect(new UIRect(ring.Min, new Vector2(ring.Max.X, ring.Min.Y + 2.0f)), accent);
                list.Rect(new UIRect(new Vector2(ring.Min.X, ring.Max.Y - 2.0f), ring.Max), accent);
                list.Rect(new UIRect(ring.Min, new Vector2(ring.Min.X + 2.0f, ring.Max.Y)), accent);
                list.Rect(new UIRect(new Vector2(ring.Max.X - 2.0f, ring.Min.Y), ring.Max), accent);
            }
        }
        list.PopClip();
    }

    protected override void OnPointerDown(Vector2 point)
    {
        if (Current < 0 || Count == 0)
            return;
        int index = Current + (int)MathF.Round((point.X - Bounds.Center.X) / (CELL + GAP));
        if (index >= 0 && index < Count && index != Current)
            OnPick?.Invoke(index);
    }

    protected override bool OnScroll(float delta)
    {
        if (delta != 0.0f)
            OnWalk?.Invoke(delta > 0.0f ? -1 : 1);
        return true;
    }
}
