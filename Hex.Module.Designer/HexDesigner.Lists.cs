using System.Numerics;

using Horizon.Engine;
using Horizon.HIDL.Runtime;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Dawn;

// The designer's lists, the collapsible hierarchy tree of the layout and its layers.
internal sealed partial class HexDesigner
{
    private readonly HashSet<UIComponent> collapsedContainers = [];
    private string treeFilterText = string.Empty;
    private TextBox? treeFilterBox;
    private TextBox? treeRenameBox;
    private UIComponent? treeRenamingTarget;

    internal void BeginRenameSelectedComponent()
    {
        if (document.Selected is not { } target || treeRenameBox is null)
            return;
        treeRenamingTarget = target;
        treeRenameBox.Text = document.NameOf(target);
        treeRenameBox.Visible = true;
        treeRenameBox.Focus();
    }

    private void CommitComponentRename(string typed)
    {
        if (treeRenameBox is not null)
            treeRenameBox.Visible = false;
        UIComponent? target = treeRenamingTarget;
        treeRenamingTarget = null;
        string trimmed = (typed ?? string.Empty).Trim();
        if (target is null || trimmed.Length == 0)
            return;

        if (document.Rename(target, trimmed))
        {
            treeDirty = inspectorDirty = codeDirty = true;
            recordPending = true;
            settleTimer = 0.0f;
        }
        else
        {
            context.Notices.Say($"Could not rename to '{trimmed}'", error: true);
        }
    }

    private void EnsureTreeFilterBox()
    {
        if (treeFilterBox is not null || treeScroll.Parent is not UIComponent host)
            return;

        int scrollIndex = IndexOf(host.Children, treeScroll);
        if (scrollIndex < 0)
            return;

        treeFilterBox = new TextBox
        {
            Layer = treeScroll.Layer,
            Fill = UIFill.Horizontal,
            Size = new Vector2(80.0f, 24.0f),
            Placeholder = "Filter components...",
            OnChanged = txt =>
            {
                treeFilterText = (txt ?? string.Empty).Trim();
                RebuildComponentTree();
            }
        };
        host.Insert(scrollIndex, treeFilterBox);

        treeRenameBox = new TextBox
        {
            Layer = treeScroll.Layer,
            Fill = UIFill.Horizontal,
            Size = new Vector2(80.0f, 24.0f),
            Visible = false,
            Placeholder = "Rename component (Enter)...",
            OnSubmitted = CommitComponentRename
        };
        host.Insert(scrollIndex + 1, treeRenameBox);
    }

    private bool HasVisibleDesignerChildren(UIComponent component)
    {
        foreach (UIComponent child in component.Children)
        {
            if (document.OwnerOf(child) == child)
                return true;
        }
        return false;
    }

    private bool IsHiddenByCollapsedAncestor(UIComponent component)
    {
        for (UIComponent? p = component.Parent; p is not null; p = p.Parent)
        {
            if (collapsedContainers.Contains(p))
                return true;
        }
        return false;
    }

    internal void ToggleTreeNodeCollapsed(UIComponent container)
    {
        if (!collapsedContainers.Add(container))
            collapsedContainers.Remove(container);
        RebuildComponentTree();
    }

    internal void RebuildComponentTree()
    {
        window.UseSideTree(false);
        treeTitle.Text = context.Strings.Said("side.designer");
        EnsureTreeFilterBox();
        if (treeFilterBox is not null)
            treeFilterBox.Visible = LayoutTools;

        var all = document.Walk().ToList();
        componentCount = all.Count;
        countedDocument = document;
        countSynced = true;

        bool filtering = treeFilterText.Length > 0;
        var shown = new List<(UIComponent Component, int Depth)>(all.Count);
        for (int i = 0; i < all.Count; i++)
        {
            var (component, depth) = all[i];
            if (!filtering && IsHiddenByCollapsedAncestor(component))
                continue;

            string kind = UIModule.KindOf(component) ?? "component";
            string name = document.NameOf(component);
            if (filtering
                && !name.Contains(treeFilterText, StringComparison.OrdinalIgnoreCase)
                && !kind.Contains(treeFilterText, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            shown.Add((component, depth));
        }

        treeRows.Clear();
        var items = layout.Populate(tree, shown.Count);

        for (int i = 0; i < items.Count; i++)
        {
            var (component, depth) = shown[i];
            var row = items[i].Get<Button>("row");
            var caption = items[i].Get<Label>("caption");

            string kind = UIModule.KindOf(component) ?? "component";
            bool hasChildren = HasVisibleDesignerChildren(component);
            bool collapsed = collapsedContainers.Contains(component);
            string disclosure = hasChildren ? (collapsed ? "$(chevron-right) " : "$(chevron-down) ") : "   ";
            string visBadge = component.Visible && !component.IsHiddenByLayer ? string.Empty : " $(eye-closed)";

            caption.Text = $"{disclosure}$({KindIcon(kind)}) {document.NameOf(component)}  [color:#7f8a9e]{kind}[/color]{visBadge}";
            caption.Position = new Vector2(6 + depth * 12, 0);
            caption.Color = component.Visible && !component.IsHiddenByLayer ? null : context.Panels.Dim;

            // Clicking the disclosure arrow region collapses/expands containers; clicking anywhere else picks the component
            UIComponent target = component;
            row.Selected = document.IsSelected(target);
            row.OnPressed = () =>
            {
                if (hasChildren)
                {
                    float localClickX = chrome.ToLocal(compositor.Pointer.Position).X - row.Bounds.Min.X;
                    float chevronMaxX = 6 + depth * 12 + 18;
                    if (localClickX <= chevronMaxX)
                    {
                        ToggleTreeNodeCollapsed(target);
                        return;
                    }
                }
                Pick(target);
            };
            row.OnContextMenu = _ =>
            {
                if (!document.IsSelected(target))
                    Select(target);
                var menu = new Menu(document.NameOf(target));
                menu.Add("Rename", BeginRenameSelectedComponent, icon: "edit");
                menu.Add("Duplicate", DuplicateSelected, icon: "files");
                menu.Add("Move Up", () => MoveSelected(-1), icon: "arrow-up");
                menu.Add("Move Down", () => MoveSelected(1), icon: "arrow-down");
                menu.Add("Move Into Previous Container", () => MoveSelectedAcross(inwards: true), icon: "arrow-right");
                menu.Add("Move Out of Container", () => MoveSelectedAcross(inwards: false), icon: "arrow-left");
                menu.AddSeparator();
                menu.Add("Delete", DeleteAll, icon: "trash", tone: Horizon.UI.Skinning.UITone.Danger);
                ContextMenu.Show(chrome, compositor.Pointer.Position, menu);
            };
            treeRows[target] = row;
        }

        if (shown.Count == 0)
            window.Hint(tree, filtering ? "No matching components." : "Nothing here yet. Add something\nfrom the toolbox above.");

        RebuildLayers();
    }

    /* Layers: parts of a layout that are shown and hidden together, so what is laid over something else can be put
       out of the way while that is worked on. Which layer a component is on is one of its properties and goes into
       the file, and so do the ones that are hidden, as the layers the layout starts with hidden (compositor.hidden_layers),
       the screens of a menu that aren't the first, the views of Hex that take turns. */

    internal void RebuildLayers()
    {
        layerRows.Clear();

        var names = document.Module.Layers;
        var items = layout.Populate(layers, names.Count);

        for (int i = 0; i < items.Count; i++)
        {
            string name = names[i];
            bool hidden = document.Module.IsLayerHidden(name);

            var row = items[i].Get<Button>("row");
            var caption = items[i].Get<Label>("caption");

            caption.Text = hidden ? $"$(eye-closed) {UIRichText.Plain(name)}  (hidden)" : $"$(eye) {UIRichText.Plain(name)}";
            caption.Color = hidden ? context.Panels.Dim : null;

            row.OnPressed = () => ToggleLayer(name);
            row.OnContextMenu = at =>
            {
                var menu = new Menu(name);
                menu.Add(hidden ? "Show Layer" : "Hide Layer", () => ToggleLayer(name), icon: hidden ? "eye" : "eye-closed");
                menu.Add("Solo Layer", () => SoloLayer(name), icon: "layers");
                menu.Add("Show All Layers", ShowAllLayers, icon: "eye");
                if (document.Selected is { } sel)
                    menu.Add($"Move '{document.NameOf(sel)}' to Layer", () => Set(sel, "layer", new StringValue(name)), icon: "arrow-right");
                ContextMenu.Show(chrome, at, menu);
            };
            layerRows[name] = row;
        }

        if (names.Count == 0)
        {
            window.Hint(layers, "No layers yet. A component gets one\nin its properties, under Layer.");
        }
    }

    private void SoloLayer(string targetLayer)
    {
        foreach (string layer in document.Module.Layers)
            document.Module.SetLayerVisible(layer, string.Equals(layer, targetLayer, StringComparison.Ordinal));
        treeDirty = codeDirty = true;
        context.Notices.Say($"Soloing layer '{targetLayer}'");
    }

    private void ToggleLayer(string name)
    {
        bool show = document.Module.IsLayerHidden(name);
        document.Module.SetLayerVisible(name, show);

        // The tree greys out what is out of sight, and the code says which layers the layout starts with hidden
        treeDirty = codeDirty = true;
        context.Notices.Say(show ? $"showing the layer {name}" : $"hid the layer {name}, the layout starts with it hidden, everything on it is still in the file");
    }

    private void ShowAllLayers()
    {
        document.Module.ShowAllLayers();
        treeDirty = codeDirty = true;
    }
}
