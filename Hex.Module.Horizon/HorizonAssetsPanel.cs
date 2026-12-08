using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json.Nodes;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Dawn;

/// <summary>
/// Dockable workspace Asset Browser pane for the Horizon 2D game engine module.
/// Scans project assets (sprites, scenes, prefabs, tilemaps, audio, shaders, UI layouts),
/// supports instant type filtering and search, spawns prefabs/sprites directly into the running scene,
/// loads <c>.scene.hor</c> files, and opens source/UI assets in Hex.
/// </summary>
internal sealed class HorizonAssetsPanel : Panel
{
    public enum AssetFilter { All, Sprites, Scenes, Prefabs, Audio, Shaders, Layouts }

    private sealed record AssetEntry(string FullPath, string RelativePath, string Name, string Extension, AssetFilter Category, string Icon);

    private readonly HorizonSessionHost host;
    private readonly Func<string?> workspaceRootProvider;
    private readonly Func<long> targetParentIdProvider;
    private readonly Action wakeUi;
    private readonly Action<Menu, Vector2> showContextMenu;
    private readonly Action<string>? onOpenFile;
    private readonly Action<string>? notifyStatus;
    private readonly Action? onSceneMutated;

    private readonly StackPanel header;
    private readonly TextBox searchBox;
    private readonly Button refreshBtn;
    private readonly StackPanel filterBar;
    private readonly Dictionary<AssetFilter, Chip> filterButtons = [];
    private readonly ScrollPanel scroll;
    private readonly StackPanel listBody;
    private readonly Label emptyLabel;

    private readonly List<AssetEntry> allAssets = [];
    private readonly ConcurrentQueue<Action> pendingUiActions = new();
    private AssetFilter activeFilter = AssetFilter.All;
    private string searchText = string.Empty;
    private bool loadedOnce;

    public HorizonAssetsPanel(
        HorizonSessionHost host,
        Func<string?> workspaceRootProvider,
        Func<long> targetParentIdProvider,
        Action wakeUi,
        Action<Menu, Vector2> showContextMenu,
        Action<string>? onOpenFile = null,
        Action<string>? notifyStatus = null,
        Action? onSceneMutated = null)
    {
        this.host = host;
        this.workspaceRootProvider = workspaceRootProvider;
        this.targetParentIdProvider = targetParentIdProvider;
        this.wakeUi = wakeUi;
        this.showContextMenu = showContextMenu;
        this.onOpenFile = onOpenFile;
        this.notifyStatus = notifyStatus;
        this.onSceneMutated = onSceneMutated;

        Fill = UIFill.Both;
        Size = new Vector2(300.0f, 210.0f);
        Padding = new UIEdges(6.0f, 4.0f, 6.0f, 6.0f);
        Clip = true;
        Visible = false;

        header = Add(new StackPanel
        {
            Direction = UIDirection.Horizontal,
            Fill = UIFill.Horizontal,
            Size = new Vector2(0.0f, 26.0f),
            Spacing = 4.0f
        });

        searchBox = header.Add(new TextBox
        {
            Fill = UIFill.Horizontal,
            Placeholder = "Search assets...",
            Size = new Vector2(140.0f, 24.0f),
            OnChanged = txt =>
            {
                searchText = (txt ?? string.Empty).Trim();
                RebuildList();
            }
        });

        refreshBtn = header.Add(new Button
        {
            Icon = "refresh",
            Style = "button_flat",
            Tone = UITone.Info,
            Animated = false,
            Tooltip = "Rescan workspace assets",
            Size = new Vector2(24.0f, 24.0f),
            Visible = false,
            OnPressed = RefreshAssets
        });

        filterBar = Add(new StackPanel
        {
            Direction = UIDirection.Horizontal,
            Fill = UIFill.Horizontal,
            Size = new Vector2(0.0f, 24.0f),
            Spacing = 2.0f
        });

        AddFilterChip(AssetFilter.All, "All");
        AddFilterChip(AssetFilter.Sprites, "Sprites");
        AddFilterChip(AssetFilter.Scenes, "Scenes");
        AddFilterChip(AssetFilter.Prefabs, "Prefabs");
        AddFilterChip(AssetFilter.Audio, "Audio");
        AddFilterChip(AssetFilter.Shaders, "Shaders");
        AddFilterChip(AssetFilter.Layouts, "UI");

        scroll = Add(new ScrollPanel { Fill = UIFill.Both, Fade = 22.0f });
        listBody = scroll.Add(new StackPanel
        {
            Direction = UIDirection.Vertical,
            Fill = UIFill.Horizontal,
            Spacing = 2.0f,
            Padding = new UIEdges(2.0f, 2.0f, 6.0f, 10.0f)
        });

        emptyLabel = Add(new Label("No matching project assets found.")
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Center,
            Wrap = true,
            TextScale = 0.125f,
            InkRole = UIInkRole.Muted,
            Size = new Vector2(0.0f, 26.0f)
        });

        UpdateFilterButtonVisuals();
    }

    internal void AttachDockPane(DockPane pane)
    {
        pane.TitleActions =
        [
            new DockPaneAction("refresh", RefreshAssets, "Rescan workspace assets", tone: UITone.Info)
        ];
    }

    private void AddFilterChip(AssetFilter filter, string label)
    {
        var chip = filterBar.Add(new Chip
        {
            Text = label,
            PaddingX = 6.0f,
            Size = new Vector2(0.0f, 22.0f),
            Tone = UITone.Accent,
            OnPressed = () =>
            {
                activeFilter = filter;
                UpdateFilterButtonVisuals();
                RebuildList();
            }
        });
        filterButtons[filter] = chip;
    }

    private void UpdateFilterButtonVisuals()
    {
        foreach (KeyValuePair<AssetFilter, Chip> kvp in filterButtons)
            kvp.Value.Selected = kvp.Key == activeFilter;
    }

    protected override Vector2 Measure(UISkin skin) => new(300.0f, 200.0f);

    protected override void Arrange(UIRect content)
    {
        const float gap = 4.0f;
        float top = content.Max.Y;

        float headerH = MathF.Min(26.0f, MathF.Max(0.0f, top - content.Min.Y));
        header.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - headerH), new Vector2(content.Max.X, top)));
        top = MathF.Max(content.Min.Y, top - headerH - gap);

        float filterH = MathF.Min(24.0f, MathF.Max(0.0f, top - content.Min.Y));
        filterBar.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - filterH), new Vector2(content.Max.X, top)));
        top = MathF.Max(content.Min.Y, top - filterH - gap);

        var bodyRect = new UIRect(content.Min, new Vector2(content.Max.X, top));
        scroll.ArrangeTree(bodyRect);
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

    public void UpdatePanel()
    {
        DrainUiActions();

        if (!Visible || !IsShownInHierarchy)
            return;
        if (!loadedOnce)
        {
            loadedOnce = true;
            RefreshAssets();
        }
    }

    public void RefreshAssets()
    {
        allAssets.Clear();
        string? root = workspaceRootProvider();
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            ScanDirectory(root, root, depth: 0);

        allAssets.Sort(static (a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        RebuildList();
    }

    private void ScanDirectory(string root, string dir, int depth)
    {
        if (depth > 8 || allAssets.Count >= 400)
            return;

        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                if (allAssets.Count >= 400) break;
                if (TryClassifyAsset(root, file) is { } entry)
                    allAssets.Add(entry);
            }

            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                ScanDirectory(root, sub, depth + 1);
            }
        }
        catch
        {
        }
    }

    private static AssetEntry? TryClassifyAsset(string root, string fullPath)
    {
        string name = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        string rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');

        if (name.EndsWith(".scene.hor", StringComparison.OrdinalIgnoreCase))
            return new AssetEntry(fullPath, rel, name, ".scene.hor", AssetFilter.Scenes, "layers");
        if (name.EndsWith(".prefab.hor", StringComparison.OrdinalIgnoreCase))
            return new AssetEntry(fullPath, rel, name, ".prefab.hor", AssetFilter.Prefabs, "package");

        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".ase" or ".aseprite" or ".tmx" or ".tsx" =>
                new AssetEntry(fullPath, rel, name, ext, AssetFilter.Sprites, ext is ".tmx" or ".tsx" ? "map" : "file-media"),
            ".wav" or ".ogg" =>
                new AssetEntry(fullPath, rel, name, ext, AssetFilter.Audio, "unmute"),
            ".slang" or ".hlsl" =>
                new AssetEntry(fullPath, rel, name, ext, AssetFilter.Shaders, "sparkle"),
            ".hor" =>
                new AssetEntry(fullPath, rel, name, ext, AssetFilter.Layouts, "layout"),
            _ => null
        };
    }

    private void RebuildList()
    {
        while (listBody.Children.Count > 0)
            listBody.Remove(listBody.Children[^1]);

        int shown = 0;
        for (int i = 0; i < allAssets.Count; i++)
        {
            AssetEntry entry = allAssets[i];
            if (activeFilter != AssetFilter.All && entry.Category != activeFilter)
                continue;
            if (searchText.Length > 0 &&
                !entry.Name.Contains(searchText, StringComparison.OrdinalIgnoreCase) &&
                !entry.RelativePath.Contains(searchText, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AssetEntry captured = entry;
            var btn = listBody.Add(new Button($"{entry.Name}   ({entry.RelativePath})")
            {
                Icon = entry.Icon,
                Style = "button_flat",
                Animated = false,
                Fill = UIFill.Horizontal,
                Align = Origin.Left,
                Size = new Vector2(0.0f, 24.0f),
                Tooltip = entry.FullPath,
                OnPressed = () => ActivateAsset(captured),
                OnContextMenu = at => ShowAssetContextMenu(captured, at)
            });
            _ = btn;
            shown++;
        }

        scroll.Visible = shown > 0;
        emptyLabel.Visible = shown == 0;
    }

    private void ActivateAsset(AssetEntry entry)
    {
        switch (entry.Category)
        {
            case AssetFilter.Prefabs:
                InstantiatePrefab(entry);
                break;
            case AssetFilter.Scenes:
                if (host.Bridge is { IsConnected: true }) LoadScene(entry);
                else onOpenFile?.Invoke(entry.FullPath);
                break;
            case AssetFilter.Sprites:
                if (host.Bridge is { IsConnected: true }) SpawnSpriteEntity(entry);
                else onOpenFile?.Invoke(entry.FullPath);
                break;
            default:
                onOpenFile?.Invoke(entry.FullPath);
                break;
        }
    }

    private void ShowAssetContextMenu(AssetEntry entry, Vector2 at)
    {
        var menu = new Menu(entry.Name);
        if (entry.Category == AssetFilter.Prefabs)
            menu.Add("Instantiate in Scene", () => InstantiatePrefab(entry), icon: "add");
        else if (entry.Category == AssetFilter.Scenes)
            menu.Add("Load Scene in Preview", () => LoadScene(entry), icon: "play");
        else if (entry.Category == AssetFilter.Sprites)
            menu.Add("Spawn Sprite2D in Scene", () => SpawnSpriteEntity(entry), icon: "add");

        menu.Add("Open in Hex Editor", () => onOpenFile?.Invoke(entry.FullPath), icon: "go-to-file");
        showContextMenu(menu, at);
    }

    private void InstantiatePrefab(AssetEntry entry)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
        {
            notifyStatus?.Invoke("Start Game Preview to instantiate prefabs.");
            return;
        }
        long parentId = targetParentIdProvider();
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.InstantiatePrefabHorAsync(parentId > 0 ? parentId : null, entry.FullPath).ConfigureAwait(false);
                EnqueueUi(() =>
                {
                    notifyStatus?.Invoke(res.Ok ? $"Instantiated prefab: {entry.Name}" : $"Prefab error: {res.Error}");
                    if (res.Ok) onSceneMutated?.Invoke();
                });
            }
            catch (Exception ex)
            {
                EnqueueUi(() => notifyStatus?.Invoke($"Prefab error: {ex.Message}"));
            }
        });
    }

    private void LoadScene(AssetEntry entry)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
        {
            onOpenFile?.Invoke(entry.FullPath);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonSceneLoadedResult res = await bridge.LoadSceneHorAsync(entry.FullPath).ConfigureAwait(false);
                EnqueueUi(() =>
                {
                    notifyStatus?.Invoke(res.Ok ? $"Loaded scene: {entry.Name} ({res.EntityCount} entities)" : $"Scene load failed: {res.Error}");
                    if (res.Ok) onSceneMutated?.Invoke();
                });
            }
            catch (Exception ex)
            {
                EnqueueUi(() => notifyStatus?.Invoke($"Scene load error: {ex.Message}"));
            }
        });
    }

    private static HorizonSceneNode? FindSceneNodeById(HorizonSceneNode? node, long id)
    {
        if (node is null)
            return null;
        if (node.Id == id)
            return node;
        for (int i = 0; i < node.Children.Count; i++)
        {
            if (FindSceneNodeById(node.Children[i], id) is { } found)
                return found;
        }
        return null;
    }

    private void SpawnSpriteEntity(AssetEntry entry)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
        {
            notifyStatus?.Invoke("Start Game Preview to spawn sprites.");
            return;
        }
        long parentId = targetParentIdProvider();
        string baseName = Path.GetFileNameWithoutExtension(entry.Name);
        string assetPath = entry.RelativePath;
        _ = Task.Run(async () =>
        {
            try
            {
                HorizonEntityMutationResult res = await bridge.CreateEntityPresetAsync(parentId > 0 ? parentId : null, "Sprite2D", baseName).ConfigureAwait(false);
                if (res.Ok && res.Id > 0)
                {
                    bool assigned = false;
                    string? assignError = null;
                    try
                    {
                        HorizonSceneTreeSnapshot tree = await bridge.RequestSceneTreeAsync().ConfigureAwait(false);
                        HorizonSceneNode? spawnedNode = FindSceneNodeById(tree.Root, res.Id);
                        HorizonSceneComponent? spriteComp = spawnedNode?.Components
                            .FirstOrDefault(c => c.Type.Contains("SpriteRenderer", StringComparison.OrdinalIgnoreCase));
                        if (spriteComp is not null)
                        {
                            HorizonSetMemberResult setRes = await bridge.SetMemberAsync(
                                spriteComp.Id,
                                null,
                                "AssetPath",
                                JsonValue.Create(assetPath)).ConfigureAwait(false);
                            assigned = setRes.Ok;
                            assignError = setRes.Error;
                        }
                        else
                        {
                            assignError = "SpriteRendererComponent not found on spawned entity.";
                        }
                    }
                    catch (Exception ex)
                    {
                        assignError = ex.Message;
                    }

                    EnqueueUi(() =>
                    {
                        notifyStatus?.Invoke(assigned
                            ? $"Spawned Sprite2D '{baseName}' ({assetPath})"
                            : $"Spawned Sprite2D '{baseName}', texture assignment warning: {assignError}");
                        onSceneMutated?.Invoke();
                    });
                }
                else
                {
                    EnqueueUi(() => notifyStatus?.Invoke($"Spawn failed: {res.Error ?? "unknown error"}"));
                }
            }
            catch (Exception ex)
            {
                EnqueueUi(() => notifyStatus?.Invoke($"Spawn failed: {ex.Message}"));
            }
        });
    }
}
