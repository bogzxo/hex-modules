using System.Numerics;

using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Photos;

/// <summary>
/// The room its children have, the stage under the title bar the picture's on: painted in <see cref="Color"/> (the stage
/// setting's dark or black), or nothing at all for the window's own material through it.
/// </summary>
internal sealed class PhotoRoom : UIComponent
{
    /// <summary>What's under the picture, see-through for none.</summary>
    public Vector4 Color { get; set; }

    protected override Vector2 Measure(UISkin skin) => Vector2.Zero;

    protected override void Paint(UIDrawList list)
    {
        if (Color.W > 0.0f && !Stage.IsEmpty)
            list.Rect(Stage, Color);
    }

    /// <summary>
    /// The room itself: the bounds less the padding, the title bar's and the strip's, which are theirs to dress (painting
    /// the whole bounds put an opaque stage under the glass bars and nothing of the window's material showed anywhere).
    /// The drawing's y goes up, the top padding is at its top.
    /// </summary>
    public UIRect Stage => Bounds.IsEmpty ? default : new UIRect(
        new Vector2(Bounds.Min.X + Padding.Left, Bounds.Min.Y + Padding.Bottom),
        new Vector2(Bounds.Max.X - Padding.Right, Bounds.Max.Y - Padding.Top));
}
