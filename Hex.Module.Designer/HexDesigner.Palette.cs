using System.Numerics;

using Horizon.Engine;
using Horizon.HIDL.Runtime;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Skinning;

using Key = Horizon.Input.Key;

namespace Hex.Dawn;

// The palette of components on the left of the designer, a button a kind with its icon and what it is, pressed to add one.
internal sealed partial class HexDesigner
{
    private bool paletteBuilt;
    private TextBox? paletteFilterBox;
    private string paletteFilterQuery = string.Empty;
    private string paletteCategory = "All";
    private readonly List<(string Category, Button Chip)> paletteCategoryChips = [];
    internal string? paletteDragKind;
    internal bool paletteDragOverCanvas;
    internal Vector2 paletteDragLayoutPos;
    private Vector2 palettePressStart;
    private string? palettePressCandidate;

    private static string CategoryOfKind(string kind) => kind switch
    {
        "stack" or "collapsible" or "grid" or "panel" or "scroll" or "tabs" or "dock_workspace" or "window" or "include" or "divider" or "spacer" => "Layout",
        "button" or "toggle" or "textbox" or "number_box" or "selector" or "dropdown" or "list" or "slider" or "color_picker" or "segments" => "Input",
        "label" or "progress_bar" or "image" or "symbol" or "readout" or "meter" or "graph" or "table" or "tree_view" => "Display",
        "tab_strip" or "breadcrumbs" or "status_bar" or "menu_bar" => "Nav",
        _ => "Layout"
    };

    /// <summary>Populates the designer component palette once on first Design view.</summary>
    internal void EnsurePalette()
    {
        if (paletteBuilt)
            return;
        BuildPalette();
    }

    internal void BuildPalette()
    {
        if (paletteBuilt)
            return;
        paletteBuilt = true;

        // Inject a compact live search box + category filter chips at the top of the toolbox collapsible
        if (paletteScroll.Parent is UIComponent toolboxHost && paletteFilterBox is null)
        {
            toolboxHost.Fill = UIFill.Horizontal;
            paletteFilterBox = new TextBox
            {
                Fill = UIFill.Horizontal,
                Size = new Vector2(80.0f, 24.0f),
                Placeholder = "Filter widgets...",
                OnChanged = FilterPalette
            };
            toolboxHost.Insert(0, paletteFilterBox);

            var chipRow = new StackPanel
            {
                Direction = UIDirection.Horizontal,
                Fill = UIFill.Horizontal,
                Size = new Vector2(80.0f, 22.0f),
                Spacing = 2.0f
            };
            string[] categories = ["All", "Layout", "Input", "Display", "Nav"];
            foreach (string cat in categories)
            {
                string captured = cat;
                var chip = chipRow.Add(new Button(captured)
                {
                    Style = "button_flat",
                    Animated = false,
                    LabelScale = 0.115f,
                    Size = new Vector2(captured == "All" ? 32.0f : captured == "Nav" ? 34.0f : 48.0f, 20.0f),
                    Selected = captured == paletteCategory,
                    Tone = captured == paletteCategory ? UITone.Accent : UITone.Neutral,
                    Tinted = captured == paletteCategory,
                    OnPressed = () => SelectPaletteCategory(captured)
                });
                paletteCategoryChips.Add((captured, chip));
            }
            toolboxHost.Insert(1, chipRow);
        }

        // One button per kind of component, each made from the template the palette names
        var items = layout.Populate("palette", Palette.Length);

        for (int i = 0; i < items.Count; i++)
        {
            string kind = Palette[i];
            var button = items[i].Get<Button>("button");

            button.Label = kind.Replace('_', ' ');
            button.Icon = KindIcon(kind);
            button.Tooltip = $"{Describe(kind)} (click to add or drag onto canvas)";
            button.OnPressed = () => AddComponentOf(kind);
            paletteButtons.Add(button);
        }

        // The buttons over the tree, the things done to it most without going up to a menu for them
        void Tool(string name, string tip, Action pressed)
        {
            var button = layout.Get<Button>(name);
            button.Tooltip = tip;
            button.OnPressed = pressed;
        }

        // Their tooltips in the strings with the rest of Hex's words
        string Tip(string key) => context.Strings.Said("designer_tools." + key);
        Tool("move_up", Tip("move_up"), () => MoveSelected(-1));
        Tool("move_down", Tip("move_down"), () => MoveSelected(1));
        Tool("move_out", Tip("move_out"), () => MoveSelectedAcross(inwards: false));
        Tool("move_in", Tip("move_in"), () => MoveSelectedAcross(inwards: true));
        Tool("duplicate", Tip("duplicate"), DuplicateSelected);
        Tool("remove", Tip("remove"), DeleteAll);
    }

    private void SelectPaletteCategory(string category)
    {
        paletteCategory = category;
        for (int i = 0; i < paletteCategoryChips.Count; i++)
        {
            bool on = paletteCategoryChips[i].Category == category;
            paletteCategoryChips[i].Chip.Selected = on;
            paletteCategoryChips[i].Chip.Tone = on ? UITone.Accent : UITone.Neutral;
            paletteCategoryChips[i].Chip.Tinted = on;
        }
        ApplyPaletteFilter();
    }

    internal void FilterPalette(string text)
    {
        paletteFilterQuery = (text ?? string.Empty).Trim();
        ApplyPaletteFilter();
    }

    private void ApplyPaletteFilter()
    {
        for (int i = 0; i < paletteButtons.Count && i < Palette.Length; i++)
        {
            string kind = Palette[i];
            bool catOk = paletteCategory == "All" || CategoryOfKind(kind) == paletteCategory;
            string label = kind.Replace('_', ' ');
            bool queryOk = paletteFilterQuery.Length == 0
                || kind.Contains(paletteFilterQuery, StringComparison.OrdinalIgnoreCase)
                || label.Contains(paletteFilterQuery, StringComparison.OrdinalIgnoreCase)
                || Describe(kind).Contains(paletteFilterQuery, StringComparison.OrdinalIgnoreCase);
            paletteButtons[i].Visible = catOk && queryOk;
        }
    }

    /// <summary>What the file on screen can do, at the right end of the tabs.</summary>

    /// <summary>What a kind of component is for, see HidlComponents.</summary>
    internal static string Describe(string kind) => HidlComponents.Describe(kind);

    /// <summary>The icon of a kind of component, see HidlComponents.</summary>
    internal static string KindIcon(string kind) => HidlComponents.KindIcon(kind);
}
