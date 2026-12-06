using System.Numerics;

using Hex.Core;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Dawn;

/// <summary>
/// Live Scene / Entity / GameComponent tree docked beside the Horizon viewport.
/// Polls <c>get_scene_tree</c> only while visible and connected (~0.5s interval), preserves expansion,
/// filters interactively, supports <c>Enabled</c> toggling and entity create/destroy context actions.
/// </summary>
internal sealed class HorizonHierarchyPanel : Panel
{
    private const float POLL_INTERVAL = 0.5f;

    private readonly HorizonSessionHost host;
    private readonly Func<string, string> said;
    private readonly Action wakeUi;
    private readonly Action<Menu, Vector2> showContextMenu;

    private readonly HierarchyHeader header;
    private readonly Label titleLabel;
    private readonly Button toggleEnabledButton;
    private readonly Button refreshButton;
    private readonly TextBox filterBox;
    private readonly TreeView tree;
    private readonly Label emptyLabel;

    private readonly HashSet<long> expandedIds = [];
    private HorizonSceneTreeSnapshot? latestTree;
    private HorizonSceneTreeSnapshot? pendingTree;
    private long selectedId;
    private bool selectedEnabled;
    private string selectedKind = string.Empty;
    private float pollTimer;
    private int refreshInFlight;
    private int mutationInFlight;
    private bool needsRebuild;

    /// <summary>Invoked when the user selects a Scene, Entity, or Component row (<c>id</c>, <c>name</c>, <c>type</c>).</summary>
    public event Action<long, string, string>? SelectionChanged;

    public HorizonHierarchyPanel(
        HorizonSessionHost host,
        Func<string, string> said,
        Action wakeUi,
        Action<Menu, Vector2> showContextMenu)
    {
        this.host = host;
        this.said = said;
        this.wakeUi = wakeUi;
        this.showContextMenu = showContextMenu;

        Fill = UIFill.Vertical;
        Size = new Vector2(276.0f, 0.0f);
        Padding = new UIEdges(6.0f, 6.0f, 6.0f, 6.0f);
        Clip = true;
        Visible = false;

        header = Add(new HierarchyHeader { Size = new Vector2(0.0f, 26.0f) });

        titleLabel = header.Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.135f,
            Bold = true,
            Text = said("horizon.hierarchy"),
            Size = new Vector2(0.0f, 24.0f)
        });

        toggleEnabledButton = header.Add(new Button
        {
            Icon = "eye",
            Style = "button_flat",
            Tone = UITone.Accent,
            Animated = false,
            Tooltip = said("horizon.toggle_enabled"),
            Size = new Vector2(24.0f, 24.0f),
            Enabled = false,
            OnPressed = ToggleSelectedEnabled
        });

        refreshButton = header.Add(new Button
        {
            Icon = "refresh",
            Style = "button_flat",
            Tone = UITone.Info,
            Animated = false,
            Tooltip = said("horizon.refresh"),
            Size = new Vector2(24.0f, 24.0f),
            OnPressed = RefreshNow
        });

        filterBox = Add(new TextBox
        {
            Fill = UIFill.Horizontal,
            Size = new Vector2(0.0f, 24.0f),
            Placeholder = said("horizon.filter_hierarchy"),
            OnChanged = _ =>
            {
                needsRebuild = true;
                RebuildIfDirty();
            }
        });

        tree = Add(new TreeView
        {
            Fill = UIFill.Both,
            RowHeight = 22.0f,
            TextScale = 0.13f,
            TakesKeys = true,
            ToggleOnClick = false,
            OnPressed = OnTreePressed,
            OnToggled = OnTreeToggled,
            OnItemContextMenu = OnTreeContextMenu
        });

        emptyLabel = Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Center,
            TextScale = 0.125f,
            Dim = true,
            Text = said("horizon.no_scene"),
            Size = new Vector2(0.0f, 26.0f)
        });
        header.Configure(titleLabel, toggleEnabledButton, refreshButton);
    }

    protected override Vector2 Measure(UISkin skin) => new Vector2(276.0f, 220.0f);

    protected override void Arrange(UIRect content)
    {
        const float gap = 4.0f;
        float top = content.Max.Y;

        float headerH = MathF.Min(26.0f, MathF.Max(0.0f, top - content.Min.Y));
        header.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - headerH), new Vector2(content.Max.X, top)));
        top = MathF.Max(content.Min.Y, top - headerH - gap);

        float filterH = MathF.Min(24.0f, MathF.Max(0.0f, top - content.Min.Y));
        filterBox.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - filterH), new Vector2(content.Max.X, top)));
        top = MathF.Max(content.Min.Y, top - filterH - gap);

        var bodyRect = new UIRect(content.Min, new Vector2(content.Max.X, top));
        tree.ArrangeTree(bodyRect);
        emptyLabel.ArrangeTree(bodyRect);
    }

    protected override void Paint(UIDrawList list)
    {
        list.Rect(Bounds, HorizonViewportView.PanelFillColor(list.Skin));
        list.Rect(new UIRect(new Vector2(Bounds.Max.X - 1.0f, Bounds.Min.Y), Bounds.Max), HorizonViewportView.DividerLineColor(list.Skin));
    }

    public void UpdatePanel(float dt)
    {
        if (!Visible || !IsShownInHierarchy)
            return;

        if (Volatile.Read(ref pendingTree) is { } next)
        {
            pendingTree = null;
            if (!TreesEqual(latestTree, next))
            {
                latestTree = next;
                needsRebuild = true;
            }
        }

        if (needsRebuild)
            RebuildIfDirty();

        HorizonBridgeServer? bridge = host.Bridge;
        if (bridge is not { IsConnected: true })
        {
            if (latestTree is not null)
            {
                latestTree = null;
                selectedId = 0;
                needsRebuild = true;
                RebuildIfDirty();
            }
            return;
        }

        pollTimer -= dt;
        if (pollTimer <= 0.0f)
        {
            pollTimer = POLL_INTERVAL;
            RequestRefreshAsync(bridge);
        }
    }

    public void RefreshNow()
    {
        pollTimer = POLL_INTERVAL;
        if (host.Bridge is { IsConnected: true } bridge)
            RequestRefreshAsync(bridge);
    }

    /// <summary>Synchronizes selection from Skyline or viewport picking without firing <see cref="SelectionChanged"/>.</summary>
    public void SelectFromExternal(long id)
    {
        selectedId = id;
        toggleEnabledButton.Enabled = id > 0;
        if (id <= 0)
        {
            tree.Selected = null;
            return;
        }

        UITreeItem? found = FindTreeItemById(tree.Items, id);
        if (found is not null)
        {
            tree.Selected = found;
            if (found.Tag is HierarchyTag tag)
            {
                selectedEnabled = tag.Enabled;
                selectedKind = tag.IsComponent ? "component" : "entity";
                toggleEnabledButton.Icon = selectedEnabled ? "eye" : "eye-closed";
            }
            tree.Refresh();
        }
        else if (latestTree is null)
        {
            RefreshNow();
        }
    }

    private static UITreeItem? FindTreeItemById(IReadOnlyList<UITreeItem>? items, long id)
    {
        if (items is null)
            return null;
        for (int i = 0; i < items.Count; i++)
        {
            UITreeItem item = items[i];
            if (item.Tag is HierarchyTag tag && tag.Id == id)
                return item;
            if (FindTreeItemById(item.Children, id) is { } nested)
                return nested;
        }
        return null;
    }

    public void ClearSessionState()
    {
        latestTree = null;
        pendingTree = null;
        selectedId = 0;
        expandedIds.Clear();
        needsRebuild = true;
        RebuildIfDirty();
    }

    private void RequestRefreshAsync(HorizonBridgeServer bridge)
    {
        if (Interlocked.CompareExchange(ref refreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                Volatile.Write(ref pendingTree, snapshot);
                wakeUi();
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref refreshInFlight, 0);
            }
        });
    }

    private void RebuildIfDirty()
    {
        needsRebuild = false;
        tree.Items.Clear();

        HorizonSceneTreeSnapshot? snapshot = latestTree;
        if (snapshot?.Root is null)
        {
            tree.Visible = false;
            emptyLabel.Visible = true;
            toggleEnabledButton.Enabled = false;
            titleLabel.Text = said("horizon.hierarchy");
            tree.Refresh();
            return;
        }

        tree.Visible = true;
        emptyLabel.Visible = false;
        titleLabel.Text = string.IsNullOrWhiteSpace(snapshot.SceneName)
            ? said("horizon.hierarchy")
            : $"{said("horizon.hierarchy")} · {snapshot.SceneName}";

        string filter = filterBox.Text.Trim();
        bool filtering = filter.Length > 0;
        UITreeItem? rootItem = BuildNodeItem(snapshot.Root, filter, filtering, depth: 0);
        if (rootItem is not null)
            tree.Items.Add(rootItem);

        toggleEnabledButton.Enabled = selectedId > 0;
        toggleEnabledButton.Icon = selectedEnabled ? "eye" : "eye-closed";
        tree.Refresh();
    }

    private UITreeItem? BuildNodeItem(HorizonSceneNode node, string filter, bool filtering, int depth)
    {
        bool nodeMatches = !filtering
            || node.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || node.Type.Contains(filter, StringComparison.OrdinalIgnoreCase);

        var matchingComponents = new List<HorizonSceneComponent>(node.Components.Count);
        for (int i = 0; i < node.Components.Count; i++)
        {
            HorizonSceneComponent comp = node.Components[i];
            if (!filtering
                || nodeMatches
                || comp.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || comp.Type.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                matchingComponents.Add(comp);
            }
        }

        var matchingChildren = new List<UITreeItem>(node.Children.Count);
        for (int i = 0; i < node.Children.Count; i++)
        {
            if (BuildNodeItem(node.Children[i], filter, filtering, depth + 1) is { } childItem)
                matchingChildren.Add(childItem);
        }

        if (filtering && !nodeMatches && matchingComponents.Count == 0 && matchingChildren.Count == 0)
            return null;

        bool expanded = filtering || depth < 2 || node.Kind is "scene_manager" or "scene" || expandedIds.Contains(node.Id);
        if (!filtering && expanded)
            expandedIds.Add(node.Id);

        string icon = node.Kind switch
        {
            "engine" => "globe",
            "scene" or "scene_manager" => "layers",
            _ => "symbol-class"
        };

        var tag = new HierarchyTag(node.Id, node.Name, node.Type, node.Enabled, IsComponent: false);
        var item = new UITreeItem(node.Name, icon, tag)
        {
            Expanded = expanded,
            Detail = node.Type != node.Name ? node.Type : string.Empty,
            Pip = node.Enabled ? new Vector4(0.35f, 0.85f, 0.55f, 1.0f) : new Vector4(0.45f, 0.48f, 0.55f, 0.7f),
            Color = node.Enabled ? null : new Vector4(0.6f, 0.63f, 0.7f, 0.65f)
        };

        if (node.Id == selectedId)
        {
            selectedEnabled = node.Enabled;
            selectedKind = node.Kind;
            tree.Selected = item;
        }

        for (int i = 0; i < matchingComponents.Count; i++)
        {
            HorizonSceneComponent comp = matchingComponents[i];
            var compTag = new HierarchyTag(comp.Id, comp.Name, comp.Type, comp.Enabled, IsComponent: true);
            var compItem = new UITreeItem(comp.Name, "symbol-property", compTag)
            {
                Detail = "component",
                Pip = comp.Enabled ? new Vector4(0.45f, 0.72f, 0.96f, 1.0f) : new Vector4(0.45f, 0.48f, 0.55f, 0.7f),
                Color = comp.Enabled ? null : new Vector4(0.6f, 0.63f, 0.7f, 0.65f)
            };
            if (comp.Id == selectedId)
            {
                selectedEnabled = comp.Enabled;
                selectedKind = "component";
                tree.Selected = compItem;
            }
            item.Add(compItem);
        }

        for (int i = 0; i < matchingChildren.Count; i++)
            item.Add(matchingChildren[i]);

        return item;
    }

    private void OnTreePressed(UITreeItem item)
    {
        if (item.Tag is not HierarchyTag tag)
            return;

        selectedId = tag.Id;
        selectedEnabled = tag.Enabled;
        selectedKind = tag.IsComponent ? "component" : "entity";
        toggleEnabledButton.Enabled = true;
        toggleEnabledButton.Icon = selectedEnabled ? "eye" : "eye-closed";
        SelectionChanged?.Invoke(tag.Id, tag.Name, tag.Type);
    }

    private void OnTreeToggled(UITreeItem item)
    {
        if (item.Tag is not HierarchyTag tag || tag.IsComponent)
            return;

        if (item.Expanded)
            expandedIds.Add(tag.Id);
        else
            expandedIds.Remove(tag.Id);
    }

    private void OnTreeContextMenu(UITreeItem item, Vector2 at)
    {
        if (item.Tag is not HierarchyTag tag || host.Bridge is not { IsConnected: true })
            return;

        selectedId = tag.Id;
        selectedEnabled = tag.Enabled;
        selectedKind = tag.IsComponent ? "component" : "entity";
        SelectionChanged?.Invoke(tag.Id, tag.Name, tag.Type);

        var menu = new Menu(tag.Name);
        menu.Add(said("horizon.toggle_enabled"), () => ToggleEntityEnabled(tag.Id, !tag.Enabled), icon: tag.Enabled ? "eye-closed" : "eye");
        if (!tag.IsComponent)
        {
            menu.Add(said("horizon.add_child"), () => AddChildEntity(tag.Id), icon: "add");
            menu.Add(said("horizon.destroy_entity"), () => DestroyEntity(tag.Id), icon: "trash");
        }
        showContextMenu(menu, at);
    }

    private void ToggleSelectedEnabled()
    {
        if (selectedId > 0)
            ToggleEntityEnabled(selectedId, !selectedEnabled);
    }

    private void ToggleEntityEnabled(long id, bool enabled)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;
        if (Interlocked.CompareExchange(ref mutationInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await bridge.SetEntityEnabledAsync(id, enabled).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                Volatile.Write(ref pendingTree, snapshot);
                wakeUi();
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref mutationInFlight, 0);
            }
        });
    }

    private void AddChildEntity(long parentId)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.CreateEntityAsync(parentId, "Entity").ConfigureAwait(false);
                if (res.Ok && res.Id > 0)
                {
                    expandedIds.Add(parentId);
                    selectedId = res.Id;
                }
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                Volatile.Write(ref pendingTree, snapshot);
                wakeUi();
                if (res.Ok && res.Id > 0)
                    SelectionChanged?.Invoke(res.Id, res.Name ?? "Entity", "Entity");
            }
            catch
            {
            }
        });
    }

    private void DestroyEntity(long id)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.DestroyEntityAsync(id).ConfigureAwait(false);
                if (res.Ok && selectedId == id)
                    selectedId = 0;
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                Volatile.Write(ref pendingTree, snapshot);
                wakeUi();
            }
            catch
            {
            }
        });
    }

    private static bool TreesEqual(HorizonSceneTreeSnapshot? a, HorizonSceneTreeSnapshot? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;
        if (!string.Equals(a.SceneName, b.SceneName, StringComparison.Ordinal))
            return false;
        return NodesEqual(a.Root, b.Root);
    }

    private static bool NodesEqual(HorizonSceneNode? a, HorizonSceneNode? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null)
            return false;
        if (a.Id != b.Id || a.Enabled != b.Enabled
            || !string.Equals(a.Name, b.Name, StringComparison.Ordinal)
            || !string.Equals(a.Type, b.Type, StringComparison.Ordinal)
            || !string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
            || a.Components.Count != b.Components.Count
            || a.Children.Count != b.Children.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Components.Count; i++)
        {
            HorizonSceneComponent ca = a.Components[i];
            HorizonSceneComponent cb = b.Components[i];
            if (ca.Id != cb.Id || ca.Enabled != cb.Enabled
                || !string.Equals(ca.Name, cb.Name, StringComparison.Ordinal)
                || !string.Equals(ca.Type, cb.Type, StringComparison.Ordinal))
            {
                return false;
            }
        }

        for (int i = 0; i < a.Children.Count; i++)
        {
            if (!NodesEqual(a.Children[i], b.Children[i]))
                return false;
        }

        return true;
    }

    private sealed record HierarchyTag(long Id, string Name, string Type, bool Enabled, bool IsComponent);

    private sealed class HierarchyHeader : Panel
    {
        private Label? title;
        private Button? toggle;
        private Button? refresh;

        public void Configure(Label titleLabel, Button toggleBtn, Button refreshBtn)
        {
            title = titleLabel;
            toggle = toggleBtn;
            refresh = refreshBtn;
        }

        protected override Vector2 Measure(UISkin skin) => new(244.0f, 26.0f);

        protected override void Arrange(UIRect content)
        {
            const float gap = 4.0f;
            float rightCursor = content.Max.X;

            if (refresh is { Visible: true })
            {
                float w = MathF.Min(24.0f, MathF.Max(0.0f, rightCursor - content.Min.X));
                float h = MathF.Min(24.0f, content.Height);
                rightCursor -= w;
                refresh.ArrangeTree(UIRect.FromCenter(new Vector2(rightCursor + w * 0.5f, content.Center.Y), new Vector2(w, h)));
                rightCursor -= gap;
            }

            if (toggle is { Visible: true })
            {
                float w = MathF.Min(24.0f, MathF.Max(0.0f, rightCursor - content.Min.X));
                float h = MathF.Min(24.0f, content.Height);
                rightCursor -= w;
                toggle.ArrangeTree(UIRect.FromCenter(new Vector2(rightCursor + w * 0.5f, content.Center.Y), new Vector2(w, h)));
                rightCursor -= gap;
            }

            if (title is not null)
            {
                float titleW = MathF.Max(0.0f, rightCursor - content.Min.X);
                float titleH = MathF.Min(24.0f, content.Height);
                title.ArrangeTree(UIRect.FromCenter(new Vector2(content.Min.X + titleW * 0.5f, content.Center.Y), new Vector2(titleW, titleH)));
            }
        }
    }
}
