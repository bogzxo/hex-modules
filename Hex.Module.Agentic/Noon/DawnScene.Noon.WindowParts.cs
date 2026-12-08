using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Skinning;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// The pieces the agents' windows are made of, the family's conversation and what the harness saved, so both read the
// same. A summary at the top in large type with what it's made of under it, chips to filter by, cards with a stripe in
// the colour of whoever they're about, a bar for a share, and an empty state that says what to do.
internal sealed partial class AgenticController
{
    private const float CHIP_TALL = 24.0f, WINDOW_CARD_ROUND = 8.0f;

    /// <summary>A summary over a window, a large figure and its words beside it, what it's made of in a dim line under.</summary>
    private static StackPanel WindowSummary(string figure, string words, string under, Vector4? tint = null)
    {
        var summary = new StackPanel { Fill = UIFill.Horizontal, Spacing = 2 };
        string coloured = tint is { } colour ? $"[color:{HexColour(colour)}]{UIRichText.Literal(figure)}[/color]" : UIRichText.Literal(figure);
        summary.Add(new Label { Text = $"{coloured}  {UIRichText.Literal(words)}", TextScale = 0.2f, Bold = true, Align = Origin.Left, Fill = UIFill.Horizontal });
        if (under.Length > 0)
            summary.Add(new Label { Text = UIRichText.Literal(under), TextScale = 0.125f, Dim = true, Align = Origin.Left, Fill = UIFill.Horizontal, Wrap = true });
        return summary;
    }

    /// <summary>
    /// A chip to filter by, rounded, filled with the accent when it's the one picked, a dot of a colour in front when it
    /// stands for an agent, how many it lets through after its name.
    /// </summary>
    private Chip Chip(StackPanel row, string label, int? count, bool picked, Action pick, Vector4? dot = null) =>
        row.Add(new Chip
        {
            Text = label,
            Count = count,
            DotColor = dot,
            Selected = picked,
            Tone = UITone.Accent,
            Size = new Vector2(0.0f, CHIP_TALL),
            OnPressed = pick
        });

    /// <summary>A window's list with nothing in it, an icon, what's missing and a button to the way out.</summary>
    private static StackPanel WindowEmpty(string icon, string text, string? action = null, Action? then = null) =>
        new EmptyState(icon: icon, body: text, actionLabel: action, onAction: then);

    /// <summary>The colour of whoever sent or was sent something, an agent's system's, the person's the accent.</summary>
    private Vector4 WhoTint(int? chat) => chat is { } id && ChatById(id) is { } found
        ? AgentTint(found.Agent, Skin)
        : Skin?.Palette.Accent ?? new Vector4(0.85f, 0.42f, 0.3f, 1.0f);
}
