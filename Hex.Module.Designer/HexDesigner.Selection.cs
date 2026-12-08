using System.Numerics;

using Horizon.UI;
using Horizon.UI.Components;

using Key = Horizon.Input.Key;

namespace Hex.Dawn;

// Selecting more than one thing, groups, copies, what goes on top of what, and the right click menu for all of it.
internal sealed partial class HexDesigner
{
    // The menu a right click opened last, for the self-test to find its items

    // Ctrl or shift held, as far as clicks go. The self-test can't hold keys, so it says so here instead
    internal bool fakeModifier;

    /// <summary>Whether a click adds to what is selected (ctrl, command on a Mac, or shift held) rather than replacing it.</summary>
    private bool Modifier()
    {
        var keyboard = context.Keyboard;
        return fakeModifier
            || keyboard.Primary
            || keyboard.IsDown(Key.ShiftLeft) || keyboard.IsDown(Key.ShiftRight);
    }

    /// <summary>
    /// Helper method to have the UI mark out everything that's selected, and open the pages of any tabs the selection
    /// is hidden away on so it can be seen.
    /// </summary>
    internal void MarkSelection()
    {
        FlushSplitCodeIfDocumentChanged();

        stage.Highlighted = document.Selected;
        stage.Highlights = [.. document.Selection];

        foreach (var component in document.Selection)
            RevealTabs(component);

        treeDirty = inspectorDirty = true;
        treeReveal = true;
    }

    // The tree is to scroll to what was selected, once its rows have been laid out
    internal bool treeReveal;

    /// <summary>
    /// Helper method to scroll the tree so the row of what is selected is in sight, whichever way it was selected (the
    /// canvas, the arrange menu, an undo). The rows are made again when the selection changes and have nowhere to be
    /// until the UI has laid them out at the end of the tick, so it waits for that and does it on the tick after.
    /// </summary>
    internal void RevealInTree()
    {
        if (!treeReveal || treeDirty)
            return;

        if (document.Selected is { } selected && treeRows.TryGetValue(selected, out var row) && row.Bounds.IsEmpty)
            return;

        treeReveal = false;

        if (document.Selected is { } shown && treeRows.TryGetValue(shown, out var found))
            treeScroll.ScrollIntoView(found);
    }

    private static void RevealTabs(UIComponent component)
    {
        for (UIComponent? at = component; at?.Parent is { } parent; at = parent)
        {
            if (parent is TabPanel tabs)
                tabs.Reveal(at);
        }
    }

    /// <summary>Selects a component, on top of the rest with ctrl or shift held, on its own without.</summary>
    private void Pick(UIComponent? component)
    {
        if (component is not null && Modifier())
        {
            document.ToggleSelected(component);
            MarkSelection();
            return;
        }

        Select(component);
    }

    /// <summary>
    /// Helper method to work out what a click on a component picks. A component inside a group picks the group (that's
    /// what a group is for); clicking again goes a level in, the way every drawing program does it. Alt goes straight
    /// to what's under the pointer.
    /// </summary>
    private UIComponent? ResolveClick(UIComponent? hit)
    {
        var keyboard = context.Keyboard;
        if (hit is null || keyboard.IsDown(Key.AltLeft) || keyboard.IsDown(Key.AltRight))
            return hit;

        // The groups it's in, the outermost first
        var groups = new List<UIComponent>();
        for (UIComponent? at = hit.Parent; at is not null && at != document.Module.Root; at = at.Parent)
        {
            if (at is Group)
                groups.Insert(0, at);
        }

        if (groups.Count == 0)
            return hit;

        // A group that's selected (or has the selection inside of it) is open: the click goes a level in
        for (int i = groups.Count - 1; i >= 0; i--)
        {
            if (document.Selected is { } selected && IsInside(selected, groups[i]))
                return i + 1 < groups.Count ? groups[i + 1] : hit;
        }

        return groups[0];
    }

    internal static bool IsInside(UIComponent component, UIComponent container)
    {
        for (UIComponent? at = component; at is not null; at = at.Parent)
        {
            if (at == container)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Helper method to find the tab of a tabs panel under a point of the layout, so a click on one in the canvas opens
    /// its page (the canvas isn't clickable the way a running UI is, it's being edited).
    /// </summary>
    private static (TabPanel Tabs, int Index)? TabUnder(UIComponent? hit, Vector2 inLayout)
    {
        for (UIComponent? at = hit; at is not null; at = at.Parent)
        {
            if (at is TabPanel tabs && tabs.TabAt(inLayout) is >= 0 and var index)
                return (tabs, index);
        }

        return null;
    }

    /* Doing things to all of the selection */

    private void DeleteAll()
    {
        var gone = document.TopSelection();
        if (gone.Count == 0)
            return;

        foreach (var component in gone)
            document.Remove(component);

        Select(null);
        treeDirty = codeDirty = true;
        context.Notices.Say(gone.Count == 1 ? context.Strings.Said("designer_selection.deleted_one") : context.Strings.Said("designer_selection.deleted_many", ("count", gone.Count.ToString())));
    }

    private void GroupSelected()
    {
        if (document.Group(document.TopSelection(), out string problem) is not { } group)
        {
            context.Notices.Say(problem, error: true);
            return;
        }

        Select(group);
        treeDirty = codeDirty = true;
        context.Notices.Say(context.Strings.Said("designer_selection.grouped", ("count", group.Children.Count.ToString()), ("name", document.NameOf(group))));
    }

    // Whether Ungroup has something to take apart, a group among what's selected that isn't inside something else
    // selected, the ones UngroupSelected goes by
    private bool CanUngroup() => document.TopSelection().OfType<Group>().Any();

    private void UngroupSelected()
    {
        var groups = document.TopSelection().OfType<Group>().ToList();
        if (groups.Count == 0)
        {
            context.Notices.Say(context.Strings.Said("designer_selection.no_group"), error: true);
            return;
        }

        var freed = new List<UIComponent>();
        foreach (var group in groups)
            freed.AddRange(document.Ungroup(group));

        Select(null);
        foreach (var component in freed)
            document.ToggleSelected(component);

        MarkSelection();
        treeDirty = codeDirty = true;
        context.Notices.Say(context.Strings.Said(groups.Count == 1 ? "designer_selection.ungrouped_one" : "designer_selection.ungrouped_many", ("count", groups.Count.ToString())));
    }

    // What a container can be changed into, the kind, whether a stack runs across, and the key of what the menu calls it
    private static readonly (string Kind, bool Across, string Label)[] Containers =
    [
        ("stack", false, "designer_selection.stack_down"),
        ("stack", true, "designer_selection.stack_across"),
        ("grid", false, "designer_selection.grid"),
        ("panel", false, "designer_selection.panel"),
        ("scroll", false, "designer_selection.scroll"),
        ("collapsible", false, "designer_selection.collapsible"),
        ("tabs", false, "designer_selection.tabs"),
        ("group", false, "designer_selection.group")
    ];

    /// <summary>Whether the one selected is a container that is already this kind, which isn't offered as a change.</summary>
    private bool IsAlready(string kind, bool across) =>
        document.Selected is { } selected && UIModule.KindOf(selected) == kind
        && (selected is not StackPanel stack || selected is Collapsible || (stack.Direction == UIDirection.Horizontal) == across);

    /// <summary>A menu of what the container selected can be changed into, for its right click and the Layout menu.</summary>
    private void AddConvertMenu(Menu into)
    {
        foreach (var (kind, across, label) in Containers)
        {
            into.Add(context.Strings.Said(label), () => ConvertSelected(kind, across), icon: KindIcon(kind)).IsEnabled =
                () => document.Selected is { } selected && HexDocument.IsContainer(selected) && !IsAlready(kind, across);
        }
    }

    /// <summary>Changes the container selected into another kind of container, everything in it with it.</summary>
    internal void ConvertSelected(string kind, bool across)
    {
        if (document.Selected is not { } selected)
            return;

        string was = UIModule.KindOf(selected) ?? "container";
        if (document.Convert(selected, kind, across, out string problem) is not { } made)
        {
            context.Notices.Say(problem, error: true);
            return;
        }

        Select(made);
        treeDirty = codeDirty = inspectorDirty = true;
        string converted = kind == "stack" ? (across ? "designer_selection.converted_across" : "designer_selection.converted_down") : "designer_selection.converted";
        context.Notices.Say(context.Strings.Said(converted, ("name", document.NameOf(made)), ("kind", kind), ("was", was)));
    }

    private void DuplicateSelected()
    {
        var originals = document.TopSelection();
        if (originals.Count == 0)
            return;

        var copies = new List<UIComponent>();
        foreach (var original in originals)
        {
            if (document.Duplicate(original, out string problem) is { } copy)
                copies.Add(copy);
            else
                context.Notices.Say(context.Strings.Said("designer_selection.copy_failed", ("name", document.NameOf(original)), ("problem", problem)), error: true);
        }

        if (copies.Count == 0)
            return;

        Select(null);
        foreach (var copy in copies)
            document.ToggleSelected(copy);

        MarkSelection();
        treeDirty = codeDirty = true;
        context.Notices.Say(copies.Count == 1 ? context.Strings.Said("designer_selection.copied_one", ("name", document.NameOf(copies[0]))) : context.Strings.Said("designer_selection.copied_many", ("count", copies.Count.ToString())));
    }

    private void ReorderSelected(HexDocument.Order order)
    {
        var moving = document.TopSelection();

        // Going to the front the last one goes last, to the back the first one goes first: they keep their order
        if (order is HexDocument.Order.Back or HexDocument.Order.Forward)
            moving.Reverse();

        foreach (var component in moving)
            document.Reorder(component, order);

        treeDirty = codeDirty = true;
    }

    private void SelectAll()
    {
        // Everything next to what's selected, or everything at the top of the layout
        UIComponent container = document.Selected?.Parent ?? document.Module.Root;

        Select(null);

        // What the designer counts as the layout's, walked once rather than once for every child
        var walked = new HashSet<UIComponent>(ReferenceEqualityComparer.Instance);
        foreach (var (component, _) in document.Walk())
            walked.Add(component);

        foreach (var component in container.Children)
        {
            if (walked.Contains(component))
                document.ToggleSelected(component);
        }

        MarkSelection();
        context.Notices.Say(context.Strings.Said("designer_selection.selected_count", ("count", document.Selection.Count.ToString())));
    }

    private void SelectParent()
    {
        if (document.Selected?.Parent is { } parent && parent != document.Module.Root)
            Select(parent);
    }

    private void AddPage()
    {
        if (document.Selected is not TabPanel tabs)
            return;

        if (document.Add("stack", tabs) is { } page)
        {
            tabs.Tabs = [.. tabs.Tabs, context.Strings.Said("designer_selection.page", ("number", tabs.Children.Count.ToString()))];
            tabs.Selected = tabs.Children.Count - 1;
            Select(page);
            treeDirty = codeDirty = true;
        }
    }

    /* The right click menu */

    /// <summary>The file an include names, opened to edit, what's inside the include isn't edited here.</summary>
    private void OpenIncluded()
    {
        if (document.Selected is not Include { File.Length: > 0 } include)
            return;

        string directory = document.Path is { } path ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? string.Empty : document.FallbackDirectory;
        string file = System.IO.Path.Combine(directory, include.File);
        if (File.Exists(file))
            context.Documents.Open(file);
        else
            context.Notices.Say(context.Strings.Said("designer_selection.no_include", ("file", include.File)), error: true);
    }

    private Menu ComponentMenu()
    {
        var shown = new Menu("component");
        Func<bool> any = () => document.Selection.Count > 0;

        shown.Add(context.Strings.Said("designer_selection.cut"), CutSelected, "Ctrl+X", "diff-removed").IsEnabled = any;
        shown.Add(context.Strings.Said("designer_selection.copy"), CopySelected, "Ctrl+C", "copy").IsEnabled = any;
        shown.Add(context.Strings.Said("designer_selection.paste"), Paste, "Ctrl+V", "clippy").IsEnabled = () => clipboard.Length > 0;
        shown.Add(context.Strings.Said("designer_selection.duplicate"), DuplicateSelected, "Ctrl+D", "clone").IsEnabled = any;
        shown.AddSeparator();

        // What goes inside of the one selected, a menu of the kinds
        Menu inside = shown.AddMenu(context.Strings.Said("designer_selection.add_inside"), "add");
        foreach (string kind in Palette)
            inside.Add(kind.Replace('_', ' '), () => AddComponentOf(kind), icon: KindIcon(kind));

        AddMoveMenu(shown.AddMenu(context.Strings.Said("designer_selection.move"), "move"), any);
        AddArrangeMenu(shown.AddMenu(context.Strings.Said("designer_selection.arrange"), "layers"), any);
        AddAlignMenu(shown.AddMenu(context.Strings.Said("designer_selection.align"), "symbol-ruler"), any);
        shown.AddSeparator();
        shown.Add(context.Strings.Said("designer_selection.open_included"), OpenIncluded, icon: "go-to-file").IsVisible = () => document.Selected is Include;
        shown.Add(context.Strings.Said("designer_selection.group"), GroupSelected, "Ctrl+G", "group-by-ref-type").IsEnabled = any;
        shown.Add(context.Strings.Said("designer_selection.ungroup"), UngroupSelected, "Ctrl+Shift+G", "ungroup-by-ref-type").IsEnabled = CanUngroup;

        // A container, a group above all, can be had as any other kind of container, what is in it and all
        if (document.Selected is { } container && HexDocument.IsContainer(container))
            AddConvertMenu(shown.AddMenu(context.Strings.Said("designer_selection.change_into"), "arrow-swap"));
        shown.AddSeparator();
        shown.Add(context.Strings.Said("designer_selection.select_parent"), SelectParent, icon: "arrow-up").IsEnabled = () => document.Selected?.Parent is { } parent && parent != document.Module.Root;
        shown.Add(context.Strings.Said("designer_selection.select_all_short"), SelectAll, "Ctrl+A", "selection");
        shown.Add(context.Strings.Said("designer_selection.its_code"), ShowSelectedCode, "F12", "code").IsEnabled = any;

        // What it says, edited over it on the canvas, and the key of the language that says it when it's one
        shown.Add(context.Strings.Said("designer_texts.its_text"), GoToSelectedText, "Ctrl+F12", "symbol-key").IsVisible = () => SelectedKey() is not null;
        shown.Add(context.Strings.Said("designer_texts.edit_text_short"), EditSelectedText, "Enter", "edit").IsVisible =
            () => document.Selected is { } selected && TextOf(selected) is not null;

        if (document.Selected is TabPanel)
            shown.Add(context.Strings.Said("designer_selection.add_page"), AddPage, icon: "add");

        // Taking them away goes last, on its own and in the error colour
        shown.AddSeparator();
        shown.Add(context.Strings.Said("designer_selection.delete"), DeleteAll, "Del", "trash", destructive: true).IsEnabled = any;
        return shown;
    }

    /// <summary>Helper method to show the menu of what's selected where the pointer is, in the editor's own UI.</summary>
    private void ShowComponentMenu(Vector2 world) => context.Windows.MenuAt(ComponentMenu(), world);

    /// <summary>
    /// Helper method for a right click in the editor that nothing in its UI wanted: on the canvas it picks what's under the
    /// pointer (unless that's selected already, so a menu can be had for all of the selection) and shows the menu.
    /// </summary>
    internal void OnContextRequested(UIComponent? over, Vector2 world)
    {
        if (!PointerOnCanvas(world))
            return;

        var hit = ResolveClick(document.OwnerOf(document.Module.FindAt(world)));
        if (hit is null || !document.IsSelected(hit))
            Pick(hit);

        ShowComponentMenu(world);
    }

    /// <summary>
    /// The designer's commands, the clipboard of components, its zoom, the Layout menu and the keys that move what is
    /// selected about, which keep out of the way while something is being typed.
    /// </summary>
    internal void AddDesignerCommands()
    {
        Func<bool> design = () => window.InDawnDesigner;
        Func<bool> some = () => window.InDawnDesigner && document.Selected is not null;

        // The clipboard, which a text box keeps for itself while it is being typed into
        commands.Add("Edit/clipboard", context.Strings.Said("designer_selection.cut"), CutSelected, "Ctrl+X", "diff-removed", UIKeyUse.Bound).IsVisible = design;
        commands.Add("Edit/clipboard", context.Strings.Said("designer_selection.copy"), CopySelected, "Ctrl+C", "copy", UIKeyUse.Bound).IsVisible = design;
        commands.Add("Edit/clipboard", context.Strings.Said("designer_selection.paste"), Paste, "Ctrl+V", "clippy", UIKeyUse.Bound).IsVisible = design;
        commands.Add("Edit/clipboard", context.Strings.Said("designer_selection.duplicate"), DuplicateSelected, "Ctrl+D", "clone", UIKeyUse.Bound).IsVisible = design;
        commands.Add("Edit/clipboard", context.Strings.Said("designer_selection.delete"), DeleteAll, "Del", "trash", UIKeyUse.Bound).IsVisible = design;

        commands.Add("View/appearance/look:zoom", context.Strings.Said("designer_selection.zoom_in"), () => ZoomCanvas(ZOOM_STEP * ZOOM_STEP, CanvasDesignArea().Center), "Ctrl+=", "zoom-in").IsVisible = design;
        commands.Add("View/appearance/look:zoom", context.Strings.Said("designer_selection.zoom_out"), () => ZoomCanvas(1.0f / (ZOOM_STEP * ZOOM_STEP), CanvasDesignArea().Center), "Ctrl+-", "zoom-out").IsVisible = design;
        commands.Add("View/appearance/look:zoom", context.Strings.Said("designer_selection.zoom_to_fit"), ZoomToFit, "Ctrl+0", "screen-full").IsVisible = design;
        commands.Add("View/appearance/look:zoom", context.Strings.Said("designer_selection.actual_size"), ZoomToActualSize, "Ctrl+1", "screen-normal", UIKeyUse.Bound).IsVisible = design;

        commands.Add("Run/run", context.Strings.Said("designer_selection.play_entrances"), PlayIntros, "F5", "play").IsVisible = design;

        commands.ShowMenuWhen("Layout", design);
        Menu add = commands.AddMenu("Layout/add", context.Strings.Said("designer_selection.add"), "add");
        foreach (var (key, kinds) in PaletteGroups)
        {
            Menu group = add.AddMenu(context.Strings.Said(key));
            foreach (string kind in kinds)
                group.Add(kind.Replace('_', ' '), () => AddComponentOf(kind), icon: KindIcon(kind));
        }

        commands.Add("Layout/group", context.Strings.Said("designer_selection.group"), GroupSelected, "Ctrl+G", "group-by-ref-type", UIKeyUse.Bound).IsEnabled = some;
        // Only there to be picked with a group selected, so its key is Source Control's the rest of the time rather than
        // an Ungroup saying there's no group (UICommands passes a key on from a command that can't be picked)
        commands.Add("Layout/group", context.Strings.Said("designer_selection.ungroup"), UngroupSelected, "Ctrl+Shift+G", "ungroup-by-ref-type", UIKeyUse.Bound).IsEnabled = CanUngroup;
        AddConvertMenu(commands.AddMenu("Layout/group", context.Strings.Said("designer_selection.convert_to"), "arrow-swap"));
        AddMoveMenu(commands.AddMenu("Layout/move", context.Strings.Said("designer_selection.move"), "move"), some);
        AddArrangeMenu(commands.AddMenu("Layout/move", context.Strings.Said("designer_selection.arrange"), "layers"), some);
        AddAlignMenu(commands.AddMenu("Layout/move", context.Strings.Said("designer_selection.align"), "symbol-ruler"), some);
        commands.Add("Layout/select", context.Strings.Said("designer_selection.select_all"), SelectAll, "Ctrl+A", "selection", UIKeyUse.Bound);
        commands.Add("Layout/select", context.Strings.Said("designer_selection.deselect_all"), () => Select(null), "Esc", "circle-slash").IsEnabled = some;
        commands.Add("Layout/select", context.Strings.Said("designer_selection.show_all_layers"), ShowAllLayers, icon: "eye").IsEnabled = () => document.Module.HiddenLayers.Count > 0;
        // F12 goes to where what's selected is declared, the way it goes from a name in the code, and Ctrl+F12 to the key
        // of the language its text names. Enter edits that text on the canvas, as a double click does
        commands.Add("Layout/select", context.Strings.Said("designer_selection.show_code"), ShowSelectedCode, "F12", "code", UIKeyUse.Bound).IsEnabled = some;
        commands.Add("Layout/select", context.Strings.Said("designer_texts.go_to_text"), GoToSelectedText, "Ctrl+F12", "symbol-key", UIKeyUse.Bound).IsEnabled = some;
        commands.Add("Layout/select", context.Strings.Said("designer_texts.edit_text"), EditSelectedText, "Enter", "edit", UIKeyUse.Bound).IsEnabled =
            () => window.InDawnDesigner && document.Selected is { } selected && TextOf(selected) is not null;
        FillScreenMenu(commands.AddMenu("Layout/screen", context.Strings.Said("designer_selection.screen"), "device-desktop"));

        // Flush pending split-code edits right before Save / Save All executes
        commands.Keys.Add(Key.S, () => { FlushSplitCodeBeforeSave(); return false; }, control: true, whileTyping: true, shift: false, first: true);
        commands.Keys.Add(Key.S, () => { FlushSplitCodeBeforeSave(); return false; }, control: true, whileTyping: true, shift: true, first: true);

        void BindDesigner(Key key, Action action, bool control = false) =>
            commands.Bind(key, () => { if (CanUseDesignerShortcut()) action(); }, control: control);

        // Escape puts away the little window on top first (the settings, a page of help), then what is selected
        commands.Bind(Key.Escape, () => { if (!window.CloseTopWindow() && CanUseDesignerShortcut()) Select(null); });
        BindDesigner(Key.RightBracket, () => ReorderSelected(HexDocument.Order.Front), control: true);
        BindDesigner(Key.LeftBracket, () => ReorderSelected(HexDocument.Order.Back), control: true);
        BindDesigner(Key.RightBracket, () => ReorderSelected(HexDocument.Order.Forward));
        BindDesigner(Key.LeftBracket, () => ReorderSelected(HexDocument.Order.Backward));

        // With control the arrows move it about the tree instead of about the canvas
        BindDesigner(Key.Up, () => MoveSelected(-1), control: true);
        BindDesigner(Key.Down, () => MoveSelected(1), control: true);
        BindDesigner(Key.Left, () => MoveSelectedAcross(inwards: false), control: true);
        BindDesigner(Key.Right, () => MoveSelectedAcross(inwards: true), control: true);

        // The arrows move whatever is selected a pixel at a time, for lining things up by eye
        BindDesigner(Key.Left, () => Nudge(-1, 0));
        BindDesigner(Key.Right, () => Nudge(1, 0));
        BindDesigner(Key.Up, () => Nudge(0, 1));
        BindDesigner(Key.Down, () => Nudge(0, -1));
    }

    private bool CanUseDesignerShortcut() =>
        window.InDawnDesigner
        && !LivePreviewMode
        && compositor.Focus is not (TreeView or TextBox or NumberBox or CodeEditor)
        && stage.Focus is not (TextBox or NumberBox or CodeEditor);

    /// <summary>The ways to move what is selected about the tree, for the Layout menu and the menu of a component.</summary>
    private void AddMoveMenu(Menu into, Func<bool> some)
    {
        into.Add(context.Strings.Said("designer_selection.move_up"), () => MoveSelected(-1), "Ctrl+Up", "arrow-up").IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.move_down"), () => MoveSelected(1), "Ctrl+Down", "arrow-down").IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.move_out"), () => MoveSelectedAcross(inwards: false), "Ctrl+Left", "arrow-left").IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.move_in"), () => MoveSelectedAcross(inwards: true), "Ctrl+Right", "arrow-right").IsEnabled = some;
    }

    private void AddArrangeMenu(Menu into, Func<bool> some)
    {
        into.Add(context.Strings.Said("designer_selection.bring_to_front"), () => ReorderSelected(HexDocument.Order.Front), "Ctrl+]").IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.bring_forward"), () => ReorderSelected(HexDocument.Order.Forward), "]").IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.send_backward"), () => ReorderSelected(HexDocument.Order.Backward), "[").IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.send_to_back"), () => ReorderSelected(HexDocument.Order.Back), "Ctrl+[").IsEnabled = some;
    }

    /// <summary>Lining up is against each other with several things selected, against the container with one.</summary>
    private void AddAlignMenu(Menu into, Func<bool> some)
    {
        into.Add(context.Strings.Said("designer_selection.align_left"), () => Align(Edge.Left)).IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.align_centre"), () => Align(Edge.Center)).IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.align_right"), () => Align(Edge.Right)).IsEnabled = some;
        into.AddSeparator();
        into.Add(context.Strings.Said("designer_selection.align_top"), () => Align(Edge.Top)).IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.align_middle"), () => Align(Edge.Middle)).IsEnabled = some;
        into.Add(context.Strings.Said("designer_selection.align_bottom"), () => Align(Edge.Bottom)).IsEnabled = some;
        into.AddSeparator();
        into.Add(context.Strings.Said("designer_selection.distribute_horizontally"), () => Distribute(horizontally: true)).IsEnabled = () => window.InDawnDesigner && document.Selection.Count >= 3;
        into.Add(context.Strings.Said("designer_selection.distribute_vertically"), () => Distribute(horizontally: false)).IsEnabled = () => window.InDawnDesigner && document.Selection.Count >= 3;
    }

    /// <summary>F12 in the designer, the code of the layout with the caret on the let of what is selected.</summary>
    private void ShowSelectedCode()
    {
        if (document.Selected is { } selected)
            window.ShowDeclaration(document.NameOf(selected));
    }
}
