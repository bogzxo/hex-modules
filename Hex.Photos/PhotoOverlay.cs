using System.Diagnostics;
using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Photos;

/// <summary>
/// What's said over the picture: the information about it (I) in the top left corner, and a line that comes and goes
/// at the bottom (copied, deleted, the end of the folder). Nothing it draws takes the pointer, the picture under it
/// still pans and zooms.
/// </summary>
internal sealed class PhotoOverlay : UIComponent
{
    private const float TEXT_SCALE = 0.13f, MARGIN = 14.0f, PAD = 10.0f, LINE_GAP = 4.0f;
    private const double SAID_FOR = 2.2;

    /// <summary>The information's lines, empty for none shown.</summary>
    public IReadOnlyList<string> Lines { get; set; } = [];

    /// <summary>How far up from the bottom the passing line sits, above the filmstrip when it's there.</summary>
    public float BottomInset { get; set; }

    private string? said;
    private long saidAt;

    /// <summary>A line said for a couple of seconds at the bottom.</summary>
    public void Say(string text)
    {
        said = text;
        saidAt = Stopwatch.GetTimestamp();
    }

    /// <summary>Whether a passing line is still up, so the program keeps ticking to take it away.</summary>
    public bool Saying => said is not null && Stopwatch.GetElapsedTime(saidAt).TotalSeconds < SAID_FOR;

    protected override bool HitTestVisible => false;

    protected override Vector2 Measure(UISkin skin) => Vector2.Zero;

    /// <summary>The ground of what's said, the window's bar tint.</summary>
    public Vector4 Ground { get; set; } = new(0.04f, 0.04f, 0.05f, 0.82f);

    /// <summary>The colour of what's said, the theme's text.</summary>
    public Vector4 TextColor { get; set; } = new(0.94f, 0.94f, 0.95f, 1.0f);

    protected override void Paint(UIDrawList list)
    {
        UISkin skin = list.Skin;
        Vector4 back = Ground;
        Vector4 text = TextColor;

        UISkinTokens tokens = skin.Tokens;
        IReadOnlyList<string> lines = Lines;
        if (lines.Count > 0)
        {
            float lineHeight = skin.Font.Measure("Hg", TEXT_SCALE, markup: false).Y;
            float width = 0.0f;
            for (int i = 0; i < lines.Count; i++)
                width = MathF.Max(width, skin.Font.Measure(lines[i], TEXT_SCALE, markup: false).X);
            float height = lines.Count * lineHeight + (lines.Count - 1) * LINE_GAP;
            // The top left corner, y going up in the drawing's units, the first line at the top
            float top = Bounds.Max.Y - MARGIN;
            var box = new UIRect(new Vector2(Bounds.Min.X + MARGIN, top - height - PAD * 2), new Vector2(Bounds.Min.X + MARGIN + width + PAD * 2, top));
            float radius = tokens.Metrics.RadiusMd;
            list.RoundRect(box, radius, back);
            list.RoundOutline(box, radius, tokens.Metrics.BorderWidth, tokens.GlassEdge);
            float y = box.Max.Y - PAD;
            for (int i = 0; i < lines.Count; i++)
            {
                list.Text(lines[i], new UIRect(new Vector2(box.Min.X + PAD, y - lineHeight), new Vector2(box.Max.X - PAD, y)), Origin.Left, TEXT_SCALE, text, markup: false);
                y -= lineHeight + LINE_GAP;
            }
        }

        if (said is { } words && Saying)
        {
            Vector2 size = skin.Font.Measure(words, TEXT_SCALE, markup: false) + new Vector2(PAD * 3, PAD * 1.6f);
            var at = new Vector2(Bounds.Center.X, Bounds.Min.Y + BottomInset + MARGIN + size.Y / 2);
            UIRect pill = UIRect.FromCenter(at, size);
            float pillRadius = tokens.IsSquare ? 0.0f : pill.Height * 0.5f;
            list.RoundRect(pill, pillRadius, back);
            list.RoundOutline(pill, pillRadius, tokens.Metrics.BorderWidth, tokens.GlassEdge);
            list.Text(words, pill, Origin.Center, TEXT_SCALE, text, markup: false);
        }
    }
}
