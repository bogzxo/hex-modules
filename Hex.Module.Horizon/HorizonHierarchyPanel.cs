using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json.Nodes;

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
    private readonly HorizonUndoStack? undoStack;
    private readonly Func<string?>? workspaceRootProvider;
    private readonly Action<string>? notifyStatus;

    private readonly TextBox filterBox;
    private readonly TextBox renameBox;
    private readonly TreeView tree;
    private readonly Label emptyLabel;
    private DockPane? dockPane;
    private DockPaneAction? toggleEnabledAction;

    private readonly HashSet<long> expandedIds = [];
    private readonly ConcurrentQueue<Action> pendingUiActions = new();
    private readonly List<string> tempUndoPrefabPaths = [];
    private HorizonSceneTreeSnapshot? latestTree;
    private HorizonSceneTreeSnapshot? pendingTree;
    private long selectedId;
    private bool selectedEnabled;
    private string selectedKind = string.Empty;
    private long renamingId;
    private string renamingOriginal = string.Empty;
    private float pollTimer;
    private int refreshInFlight;
    private int mutationInFlight;
    private int sessionEpoch;
    private bool needsRebuild;

    /// <summary>Invoked when the user selects a Scene, Entity, or Component row (<c>id</c>, <c>name</c>, <c>type</c>).</summary>
    public event Action<long, string, string>? SelectionChanged;

    /// <summary>Invoked whenever the hierarchy creates, renames, duplicates, reparents, or removes an entity/component.</summary>
    public event Action? SceneModified;

    public HorizonHierarchyPanel(
        HorizonSessionHost host,
        Func<string, string> said,
        Action wakeUi,
        Action<Menu, Vector2> showContextMenu,
        HorizonUndoStack? undoStack = null,
        Func<string?>? workspaceRootProvider = null,
        Action<string>? notifyStatus = null)
    {
        this.host = host;
        this.said = said;
        this.wakeUi = wakeUi;
        this.showContextMenu = showContextMenu;
        this.undoStack = undoStack;
        this.workspaceRootProvider = workspaceRootProvider;
        this.notifyStatus = notifyStatus;

        Fill = UIFill.Vertical;
        Size = new Vector2(276.0f, 0.0f);
        Padding = new UIEdges(6.0f, 6.0f, 6.0f, 6.0f);
        Clip = true;
        Visible = false;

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

        renameBox = Add(new TextBox
        {
            Fill = UIFill.Horizontal,
            Size = new Vector2(0.0f, 24.0f),
            Visible = false,
            Placeholder = "Rename entity (Enter to apply)...",
            OnSubmitted = CommitInlineRename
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
            OnItemContextMenu = OnTreeContextMenu,
            DropAt = ResolveHierarchyDrop,
            OnDrop = HandleHierarchyDrop
        });

        emptyLabel = Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Center,
            Wrap = true,
            TextScale = 0.125f,
            Dim = true,
            Text = said("horizon.no_scene"),
            Size = new Vector2(0.0f, 26.0f)
        });
    }

    internal void AttachDockPane(DockPane pane)
    {
        dockPane = pane;
        toggleEnabledAction = new DockPaneAction(
            icon: selectedEnabled || selectedId <= 0 ? "eye" : "eye-closed",
            onPressed: ToggleSelectedEnabled,
            tooltip: said("horizon.toggle_enabled"),
            tone: UITone.Accent,
            isEnabled: () => selectedId > 0);
        pane.TitleActions =
        [
            new DockPaneAction("add", ShowCreatePresetMenu, "Create Entity Preset", tone: UITone.Success),
            toggleEnabledAction,
            new DockPaneAction("refresh", RefreshNow, said("horizon.refresh"), tone: UITone.Info)
        ];
        SyncDockHeader();
    }

    private void SyncDockHeader()
    {
        if (toggleEnabledAction is not null)
            toggleEnabledAction.Icon = selectedEnabled || selectedId <= 0 ? "eye" : "eye-closed";
        if (dockPane is not null)
        {
            dockPane.Context = latestTree?.SceneName?.Trim() ?? string.Empty;
            dockPane.Invalidate();
        }
    }

    public HorizonSceneNode? FindNodeById(long id) =>
        latestTree?.Root is { } root ? FindNodeRecursive(root, id) : null;

    public long ActiveSceneOrSelectedEntityId
    {
        get
        {
            if (selectedId > 0 && selectedKind != "component")
                return selectedId;
            return FindDefaultSceneId(latestTree?.Root);
        }
    }

    private static bool IsAncestorOf(HorizonSceneNode root, long ancestorId, long descendantId)
    {
        if (ancestorId == descendantId) return true;
        HorizonSceneNode? anc = FindNodeRecursive(root, ancestorId);
        return anc is not null && FindNodeRecursive(anc, descendantId) is not null;
    }

    private UITreeDrop? ResolveHierarchyDrop(IReadOnlyList<UITreeItem> dragged, UITreeItem? over)
    {
        if (dragged.Count == 0 || over is null || latestTree?.Root is not { } root)
            return null;
        if (dragged[0].Tag is not HierarchyTag srcTag || srcTag.IsComponent || srcTag.Id == root.Id)
            return null;
        if (over.Tag is not HierarchyTag dstTag || dstTag.IsComponent)
            return null;
        if (srcTag.Id == dstTag.Id || IsAncestorOf(root, srcTag.Id, dstTag.Id))
            return null;
        return new UITreeDrop(over, null);
    }

    private void HandleHierarchyDrop(IReadOnlyList<UITreeItem> dragged, UITreeDrop drop, bool copy)
    {
        if (dragged.Count == 0 || latestTree?.Root is not { } root)
            return;
        if (dragged[0].Tag is not HierarchyTag srcTag || srcTag.IsComponent)
            return;
        if (drop.Into.Tag is not HierarchyTag dstTag || dstTag.IsComponent)
            return;
        if (srcTag.Id == dstTag.Id || IsAncestorOf(root, srcTag.Id, dstTag.Id))
            return;

        if (!TryFindParentAndIndex(root, srcTag.Id, out long oldParentId, out int oldIndex, out _))
            return;

        HorizonSceneNode? dstNode = FindNodeRecursive(root, dstTag.Id);
        int newIndex = dstNode?.Children.Count ?? 0;
        expandedIds.Add(dstTag.Id);
        ReparentEntity(srcTag.Id, dstTag.Id, newIndex, oldParentId, oldIndex);
    }

    private static HorizonSceneNode? FindNodeRecursive(HorizonSceneNode node, long id)
    {
        if (node.Id == id) return node;
        for (int i = 0; i < node.Children.Count; i++)
        {
            if (FindNodeRecursive(node.Children[i], id) is { } found)
                return found;
        }
        return null;
    }

    private static bool TryFindParentAndIndex(HorizonSceneNode root, long childId, out long parentId, out int index, out int siblingCount)
    {
        for (int i = 0; i < root.Children.Count; i++)
        {
            if (root.Children[i].Id == childId)
            {
                parentId = root.Id;
                index = i;
                siblingCount = root.Children.Count;
                return true;
            }
            if (TryFindParentAndIndex(root.Children[i], childId, out parentId, out index, out siblingCount))
                return true;
        }
        parentId = 0;
        index = -1;
        siblingCount = 0;
        return false;
    }

    private static long FindDefaultSceneId(HorizonSceneNode? node)
    {
        if (node is null) return 0;
        if (string.Equals(node.Kind, "scene", StringComparison.OrdinalIgnoreCase))
            return node.Id;
        for (int i = 0; i < node.Children.Count; i++)
        {
            long found = FindDefaultSceneId(node.Children[i]);
            if (found > 0) return found;
        }
        return node.Id;
    }

    protected override Vector2 Measure(UISkin skin) => new Vector2(276.0f, 220.0f);

    protected override void Arrange(UIRect content)
    {
        const float gap = 4.0f;
        float top = content.Max.Y;

        float filterH = MathF.Min(24.0f, MathF.Max(0.0f, top - content.Min.Y));
        filterBox.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - filterH), new Vector2(content.Max.X, top)));
        top = MathF.Max(content.Min.Y, top - filterH - gap);

        if (renameBox.Visible)
        {
            float renameH = MathF.Min(24.0f, MathF.Max(0.0f, top - content.Min.Y));
            renameBox.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - renameH), new Vector2(content.Max.X, top)));
            top = MathF.Max(content.Min.Y, top - renameH - gap);
        }
        else
        {
            renameBox.ArrangeTree(default);
        }

        var bodyRect = new UIRect(content.Min, new Vector2(content.Max.X, top));
        tree.ArrangeTree(bodyRect);
        emptyLabel.ArrangeTree(bodyRect);
    }

    private void EnqueueUi(Action action)
    {
        pendingUiActions.Enqueue(action);
        wakeUi();
    }

    internal void DrainUiActions()
    {
        while (pendingUiActions.TryDequeue(out Action? action))
            action();
    }

    public void UpdatePanel(float dt)
    {
        DrainUiActions();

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
        if (id <= 0)
        {
            tree.Selected = null;
            SyncDockHeader();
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
            }
            SyncDockHeader();
            tree.Refresh();
        }
        else if (latestTree is null)
        {
            SyncDockHeader();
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
        Interlocked.Increment(ref sessionEpoch);
        while (pendingUiActions.TryDequeue(out _)) { }
        CleanupTempUndoPrefabs();
        latestTree = null;
        pendingTree = null;
        selectedId = 0;
        expandedIds.Clear();
        needsRebuild = true;
        RebuildIfDirty();
    }

    private void CleanupTempUndoPrefabs()
    {
        for (int i = 0; i < tempUndoPrefabPaths.Count; i++)
        {
            try { if (File.Exists(tempUndoPrefabPaths[i])) File.Delete(tempUndoPrefabPaths[i]); } catch { }
        }
        tempUndoPrefabPaths.Clear();
    }

    private void RequestRefreshAsync(HorizonBridgeServer bridge)
    {
        if (Interlocked.CompareExchange(ref refreshInFlight, 1, 0) != 0)
            return;

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch == Volatile.Read(ref sessionEpoch))
                {
                    Volatile.Write(ref pendingTree, snapshot);
                    wakeUi();
                }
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
            SyncDockHeader();
            tree.Refresh();
            return;
        }

        tree.Visible = true;
        emptyLabel.Visible = false;

        string filter = filterBox.Text.Trim();
        bool filtering = filter.Length > 0;
        UITreeItem? rootItem = BuildNodeItem(snapshot.Root, filter, filtering, depth: 0);
        if (rootItem is not null)
            tree.Items.Add(rootItem);

        SyncDockHeader();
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
        SyncDockHeader();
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

    private void ShowCreatePresetMenu()
    {
        if (host.Bridge is not { IsConnected: true }) return;
        long targetParent = ActiveSceneOrSelectedEntityId;
        var menu = BuildPresetMenu("Create Entity", targetParent);
        Vector2 anchor = Module is { } mod
            ? mod.ToLocal(mod.Compositor.Pointer.Position)
            : new Vector2(Bounds.Max.X - 80.0f, Bounds.Max.Y);
        showContextMenu(menu, anchor);
    }

    private Menu BuildPresetMenu(string title, long parentId)
    {
        var menu = new Menu(title);
        menu.Add("Empty Entity", () => CreatePresetEntity(parentId, "Empty"), icon: "symbol-class");
        menu.Add("Sprite 2D", () => CreatePresetEntity(parentId, "Sprite2D"), icon: "file-media");
        menu.Add("Animated Sprite 2D", () => CreatePresetEntity(parentId, "AnimatedSprite2D"), icon: "play-circle");
        menu.Add("Camera 2D", () => CreatePresetEntity(parentId, "Camera2D"), icon: "device-camera-video");
        menu.Add("Physics Body 2D", () => CreatePresetEntity(parentId, "PhysicsBody2D"), icon: "symbol-interface");
        menu.Add("Audio Source 2D", () => CreatePresetEntity(parentId, "AudioSource2D"), icon: "unmute");
        menu.Add("Text 2D", () => CreatePresetEntity(parentId, "Text2D"), icon: "symbol-string");
        return menu;
    }

    public void BeginRenameSelected()
    {
        if (selectedId <= 0 || FindNodeById(selectedId) is not { } node) return;
        renamingId = node.Id;
        renamingOriginal = node.Name;
        renameBox.Text = node.Name;
        renameBox.Visible = true;
        renameBox.Focus();
    }

    public void DuplicateSelected()
    {
        if (selectedId > 0 && selectedKind != "component")
            DuplicateEntity(selectedId);
    }

    public void DeleteSelected()
    {
        if (selectedId <= 0) return;
        if (selectedKind == "component") RemoveComponent(selectedId);
        else DestroyEntity(selectedId);
    }

    private void CommitInlineRename(string value)
    {
        renameBox.Visible = false;
        long id = renamingId;
        string prev = renamingOriginal;
        renamingId = 0;
        string trimmed = (value ?? string.Empty).Trim();
        if (id <= 0 || trimmed.Length == 0 || string.Equals(trimmed, prev, StringComparison.Ordinal))
            return;

        if (host.Bridge is not { IsConnected: true } bridge) return;
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.RenameEntityAsync(id, trimmed).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch != Volatile.Read(ref sessionEpoch))
                    return;

                Volatile.Write(ref pendingTree, snapshot);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    if (res.Ok)
                    {
                        SceneModified?.Invoke();
                        undoStack?.Push(
                            $"Rename to {trimmed}",
                            async () =>
                            {
                                long targetId = undoStack.ResolveId(id);
                                await bridge.RenameEntityAsync(targetId, prev).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            },
                            async () =>
                            {
                                long targetId = undoStack.ResolveId(id);
                                await bridge.RenameEntityAsync(targetId, trimmed).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            });
                    }
                });
            }
            catch { }
        });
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
            menu.Add(new MenuItem { Label = "Create Child", Icon = "add", Submenu = BuildPresetMenu("Create Child", tag.Id) });
            menu.Add("Duplicate", () => DuplicateEntity(tag.Id), icon: "files");
            menu.Add("Rename", BeginRenameSelected, icon: "edit");

            if (latestTree?.Root is { } root && TryFindParentAndIndex(root, tag.Id, out long parentId, out int idx, out int sibCount))
            {
                if (idx > 0)
                    menu.Add("Move Up", () => ReparentEntity(tag.Id, parentId, idx - 1, parentId, idx), icon: "arrow-up");
                if (idx + 1 < sibCount)
                    menu.Add("Move Down", () => ReparentEntity(tag.Id, parentId, idx + 1, parentId, idx), icon: "arrow-down");
            }

            menu.Add("Save as Prefab (.prefab.hor)", () => SaveEntityAsPrefab(tag.Id, tag.Name), icon: "package");
            menu.Add(said("horizon.destroy_entity"), () => DestroyEntity(tag.Id), icon: "trash", tone: UITone.Danger);
        }
        else
        {
            menu.Add("Remove Component", () => RemoveComponent(tag.Id), icon: "trash", tone: UITone.Danger);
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

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.SetEntityEnabledAsync(id, enabled).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch != Volatile.Read(ref sessionEpoch))
                    return;

                Volatile.Write(ref pendingTree, snapshot);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    if (res.Ok)
                    {
                        undoStack?.Push(
                            enabled ? "Enable Entity" : "Disable Entity",
                            async () =>
                            {
                                long targetId = undoStack.ResolveId(id);
                                await bridge.SetEntityEnabledAsync(targetId, !enabled).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            },
                            async () =>
                            {
                                long targetId = undoStack.ResolveId(id);
                                await bridge.SetEntityEnabledAsync(targetId, enabled).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            });
                    }
                });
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

    private void CreatePresetEntity(long parentId, string preset)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                long? pid = parentId > 0 ? parentId : null;
                HorizonEntityMutationResult res = await bridge.CreateEntityPresetAsync(pid, preset).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch != Volatile.Read(ref sessionEpoch))
                    return;

                Volatile.Write(ref pendingTree, snapshot);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    if (res.Ok && res.Id > 0)
                    {
                        SceneModified?.Invoke();
                        if (parentId > 0) expandedIds.Add(parentId);
                        selectedId = res.Id;
                        long currentId = res.Id;
                        undoStack?.Push(
                            $"Create {preset}",
                            async () =>
                            {
                                long idToDestroy = undoStack.ResolveId(Volatile.Read(ref currentId));
                                await bridge.DestroyEntityAsync(idToDestroy).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            },
                            async () =>
                            {
                                long? resolvedPid = pid is { } p ? undoStack.ResolveId(p) : null;
                                HorizonEntityMutationResult redoRes = await bridge.CreateEntityPresetAsync(resolvedPid, preset, res.Name).ConfigureAwait(false);
                                if (redoRes.Ok && redoRes.Id > 0)
                                {
                                    long prev = Interlocked.Exchange(ref currentId, redoRes.Id);
                                    undoStack.RemapId(prev, redoRes.Id);
                                    EnqueueUi(() =>
                                    {
                                        if (epoch != Volatile.Read(ref sessionEpoch)) return;
                                        selectedId = redoRes.Id;
                                        RefreshNow();
                                    });
                                }
                            });
                        SelectionChanged?.Invoke(res.Id, res.Name ?? preset, preset);
                    }
                });
            }
            catch { }
        });
    }

    private void DuplicateEntity(long id)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.DuplicateEntityAsync(id).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch != Volatile.Read(ref sessionEpoch))
                    return;

                Volatile.Write(ref pendingTree, snapshot);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    if (res.Ok && res.Id > 0)
                    {
                        SceneModified?.Invoke();
                        selectedId = res.Id;
                        long currentCloneId = res.Id;
                        undoStack?.Push(
                            $"Duplicate {res.Name ?? "Entity"}",
                            async () =>
                            {
                                long idToDestroy = undoStack.ResolveId(Volatile.Read(ref currentCloneId));
                                await bridge.DestroyEntityAsync(idToDestroy).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            },
                            async () =>
                            {
                                long sourceId = undoStack.ResolveId(id);
                                HorizonEntityMutationResult redoRes = await bridge.DuplicateEntityAsync(sourceId).ConfigureAwait(false);
                                if (redoRes.Ok && redoRes.Id > 0)
                                {
                                    long prev = Interlocked.Exchange(ref currentCloneId, redoRes.Id);
                                    undoStack.RemapId(prev, redoRes.Id);
                                    EnqueueUi(() =>
                                    {
                                        if (epoch != Volatile.Read(ref sessionEpoch)) return;
                                        selectedId = redoRes.Id;
                                        RefreshNow();
                                    });
                                }
                            });
                        SelectionChanged?.Invoke(res.Id, res.Name ?? "Entity", "Entity");
                    }
                });
            }
            catch { }
        });
    }

    private void ReparentEntity(long id, long newParentId, int newIndex, long oldParentId, int oldIndex)
    {
        if (host.Bridge is not { IsConnected: true } bridge) return;
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.ReparentEntityAsync(id, newParentId, newIndex).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch != Volatile.Read(ref sessionEpoch))
                    return;

                Volatile.Write(ref pendingTree, snapshot);
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    if (res.Ok)
                    {
                        SceneModified?.Invoke();
                        undoStack?.Push(
                            "Reorder Entity",
                            async () =>
                            {
                                await bridge.ReparentEntityAsync(undoStack.ResolveId(id), undoStack.ResolveId(oldParentId), oldIndex).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            },
                            async () =>
                            {
                                await bridge.ReparentEntityAsync(undoStack.ResolveId(id), undoStack.ResolveId(newParentId), newIndex).ConfigureAwait(false);
                                EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                            });
                    }
                });
            }
            catch { }
        });
    }

    private static bool TryFindComponentOwner(HorizonSceneNode root, long componentId, out long ownerEntityId, out HorizonSceneComponent? component)
    {
        for (int i = 0; i < root.Components.Count; i++)
        {
            if (root.Components[i].Id == componentId)
            {
                ownerEntityId = root.Id;
                component = root.Components[i];
                return true;
            }
        }
        for (int i = 0; i < root.Children.Count; i++)
        {
            if (TryFindComponentOwner(root.Children[i], componentId, out ownerEntityId, out component))
                return true;
        }
        ownerEntityId = 0;
        component = null;
        return false;
    }

    private void RemoveComponent(long componentId)
    {
        if (host.Bridge is not { IsConnected: true } bridge) return;
        int epoch = Volatile.Read(ref sessionEpoch);
        long ownerEntityId = 0;
        string compDisplayName = "Component";
        string fallbackType = string.Empty;
        if (latestTree?.Root is { } root && TryFindComponentOwner(root, componentId, out long foundOwnerId, out HorizonSceneComponent? compNode) && compNode is not null)
        {
            ownerEntityId = foundOwnerId;
            compDisplayName = string.IsNullOrWhiteSpace(compNode.Name) ? compNode.Type : compNode.Name;
            fallbackType = compNode.Type;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                HorizonInspectedObject? compSnap = null;
                try
                {
                    HorizonInspectedObject inspected = await bridge.InspectObjectAsync(componentId, []).ConfigureAwait(false);
                    if (inspected.Found)
                        compSnap = inspected;
                }
                catch { }

                HorizonEntityMutationResult res = await bridge.RemoveComponentAsync(componentId).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch != Volatile.Read(ref sessionEpoch))
                    return;

                Volatile.Write(ref pendingTree, snapshot);

                string compTypeName = compSnap is not null
                    ? (string.IsNullOrEmpty(compSnap.Namespace) ? compSnap.ObjectType : $"{compSnap.Namespace}.{compSnap.ObjectType}")
                    : fallbackType;
                List<(string Name, JsonNode? Value)>? memberSnapshots = null;
                if (compSnap is not null)
                {
                    if (!string.IsNullOrWhiteSpace(compSnap.Name))
                        compDisplayName = compSnap.Name;
                    memberSnapshots = [];
                    for (int i = 0; i < compSnap.Members.Count; i++)
                    {
                        HorizonInspectedMember m = compSnap.Members[i];
                        if (m.Writable && m.Kind is not ("object" or "collection" or "readonly"))
                            memberSnapshots.Add((m.Name, m.Value?.DeepClone()));
                    }
                }

                long currentCompId = componentId;
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;
                    if (res.Ok)
                    {
                        SceneModified?.Invoke();
                        if (selectedId == componentId)
                            selectedId = 0;
                        if (undoStack is not null && ownerEntityId > 0 && !string.IsNullOrEmpty(compTypeName))
                        {
                            undoStack.Push(
                                $"Remove {compDisplayName}",
                                async () =>
                                {
                                    long resolvedOwner = undoStack.ResolveId(ownerEntityId);
                                    HorizonEntityMutationResult added = await bridge.AddComponentAsync(resolvedOwner, compTypeName).ConfigureAwait(false);
                                    if (added.Ok && added.Id > 0)
                                    {
                                        if (memberSnapshots is not null)
                                        {
                                            for (int i = 0; i < memberSnapshots.Count; i++)
                                            {
                                                try
                                                {
                                                    await bridge.SetMemberAsync(added.Id, null, memberSnapshots[i].Name, memberSnapshots[i].Value?.DeepClone()).ConfigureAwait(false);
                                                }
                                                catch { }
                                            }
                                        }
                                        long prev = Interlocked.Exchange(ref currentCompId, added.Id);
                                        undoStack.RemapId(prev, added.Id);
                                        EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                                    }
                                },
                                async () =>
                                {
                                    long idToRemove = undoStack.ResolveId(Volatile.Read(ref currentCompId));
                                    await bridge.RemoveComponentAsync(idToRemove).ConfigureAwait(false);
                                    EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                                });
                        }
                    }
                });
            }
            catch { }
        });
    }

    private void SaveEntityAsPrefab(long entityId, string name)
    {
        if (host.Bridge is not { IsConnected: true } bridge) return;
        string? root = workspaceRootProvider?.Invoke();
        if (string.IsNullOrWhiteSpace(root))
        {
            notifyStatus?.Invoke("No workspace folder available to save prefab.");
            return;
        }
        string safe = string.Concat((string.IsNullOrWhiteSpace(name) ? "Entity" : name).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string path = Path.Combine(root, "Assets", "prefabs", $"{safe}.prefab.hor");

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonPrefabSavedResult res = await bridge.SavePrefabHorAsync(entityId, path).ConfigureAwait(false);
                EnqueueUi(() =>
                {
                    if (epoch == Volatile.Read(ref sessionEpoch))
                        notifyStatus?.Invoke(res.Ok ? $"Saved prefab: {Path.GetFileName(res.Path)}" : $"Prefab save failed: {res.Error}");
                });
            }
            catch (Exception ex)
            {
                EnqueueUi(() =>
                {
                    if (epoch == Volatile.Read(ref sessionEpoch))
                        notifyStatus?.Invoke($"Prefab save error: {ex.Message}");
                });
            }
        });
    }

    private void AddChildEntity(long parentId) => CreatePresetEntity(parentId, "Empty");

    private void DestroyEntity(long id)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        int epoch = Volatile.Read(ref sessionEpoch);
        long parentId = 0;
        int childIndex = -1;
        if (latestTree?.Root is { } root)
            TryFindParentAndIndex(root, id, out parentId, out childIndex, out _);
        string entityName = FindNodeById(id)?.Name ?? "Entity";
        string tempPrefabPath = Path.Combine(Path.GetTempPath(), "hex-horizon-undo", $"{Guid.NewGuid():N}.prefab.hor");

        _ = Task.Run(async () =>
        {
            try
            {
                bool savedSnapshot = false;
                try
                {
                    HorizonPrefabSavedResult saved = await bridge.SavePrefabHorAsync(id, tempPrefabPath).ConfigureAwait(false);
                    savedSnapshot = saved.Ok;
                }
                catch { }

                HorizonEntityMutationResult res = await bridge.DestroyEntityAsync(id).ConfigureAwait(false);
                HorizonSceneTreeSnapshot snapshot = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                if (epoch != Volatile.Read(ref sessionEpoch))
                {
                    if (savedSnapshot)
                        try { if (File.Exists(tempPrefabPath)) File.Delete(tempPrefabPath); } catch { }
                    return;
                }

                Volatile.Write(ref pendingTree, snapshot);
                long currentId = id;
                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                    {
                        if (savedSnapshot)
                            try { if (File.Exists(tempPrefabPath)) File.Delete(tempPrefabPath); } catch { }
                        return;
                    }

                    if (res.Ok)
                    {
                        SceneModified?.Invoke();
                        if (selectedId == id)
                            selectedId = 0;

                        if (savedSnapshot && undoStack is not null)
                        {
                            tempUndoPrefabPaths.Add(tempPrefabPath);
                            undoStack.Push(
                                $"Delete {entityName}",
                                async () =>
                                {
                                    long resolvedParent = undoStack.ResolveId(parentId);
                                    HorizonEntityMutationResult restored = await bridge.InstantiatePrefabHorAsync(
                                        resolvedParent > 0 ? resolvedParent : null,
                                        tempPrefabPath).ConfigureAwait(false);
                                    if (restored.Ok && restored.Id > 0)
                                    {
                                        if (childIndex >= 0 && resolvedParent > 0)
                                            await bridge.ReparentEntityAsync(restored.Id, resolvedParent, childIndex).ConfigureAwait(false);
                                        long prev = Interlocked.Exchange(ref currentId, restored.Id);
                                        undoStack.RemapId(prev, restored.Id);
                                        EnqueueUi(() =>
                                        {
                                            if (epoch != Volatile.Read(ref sessionEpoch)) return;
                                            selectedId = restored.Id;
                                            RefreshNow();
                                        });
                                    }
                                },
                                async () =>
                                {
                                    long idToDestroy = undoStack.ResolveId(Volatile.Read(ref currentId));
                                    await bridge.DestroyEntityAsync(idToDestroy).ConfigureAwait(false);
                                    EnqueueUi(() => { if (epoch == Volatile.Read(ref sessionEpoch)) RefreshNow(); });
                                });
                        }
                    }
                    else if (savedSnapshot)
                    {
                        try { if (File.Exists(tempPrefabPath)) File.Delete(tempPrefabPath); } catch { }
                    }
                });
            }
            catch
            {
                try { if (File.Exists(tempPrefabPath)) File.Delete(tempPrefabPath); } catch { }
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
}
