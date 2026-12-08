using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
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
/// Live property/field inspector docked on the right side of the Horizon viewport.
/// Supports drill-down via nested <c>path</c> or <c>targetId</c> links with breadcrumb Back navigation,
/// renders native Horizon.UI editors for all member kinds, and periodically refreshes values (~0.2s)
/// without clobbering actively edited or dragged controls.
/// </summary>
internal sealed class HorizonInspectorPanel : Panel
{
    private const float POLL_INTERVAL = 0.2f;

    private readonly HorizonSessionHost host;
    private readonly Func<string, string> said;
    private readonly Action wakeUi;
    private readonly Action<string>? onMutationError;
    private readonly HorizonUndoStack? undoStack;
    private readonly Func<long, HorizonSceneNode?>? sceneNodeLookup;
    private readonly Action<Menu, Vector2>? showContextMenu;
    private readonly Action? onStructureChanged;

    /// <summary>Invoked whenever a component property or component list is mutated in the inspector.</summary>
    public event Action? SceneModified;

    private readonly ScrollPanel scroll;
    private readonly StackPanel body;
    private readonly Label emptyLabel;
    private DockPane? dockPane;

    private readonly Stack<InspectTarget> history = [];
    private readonly Dictionary<string, MemberBinding> memberBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode?> lastKnownValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> recentMutationUntilTicks = new(StringComparer.Ordinal);
    private readonly Lock mutationChainLock = new();
    private Task mutationChain = Task.CompletedTask;

    private InspectTarget? currentTarget;
    private HorizonInspectedObject? currentObject;
    private List<HorizonInspectedObject> currentComponents = [];
    private InspectedBundle? pendingBundle;
    private readonly ConcurrentQueue<Action> pendingUiActions = new();
    private string schemaSignature = string.Empty;
    private float pollTimer;
    private int inspectInFlight;
    private int sessionEpoch;

    private sealed record InspectedBundle(HorizonInspectedObject Root, List<HorizonInspectedObject> Components);

    public HorizonInspectorPanel(
        HorizonSessionHost host,
        Func<string, string> said,
        Action wakeUi,
        Action<string>? onMutationError = null,
        HorizonUndoStack? undoStack = null,
        Func<long, HorizonSceneNode?>? sceneNodeLookup = null,
        Action<Menu, Vector2>? showContextMenu = null,
        Action? onStructureChanged = null)
    {
        this.host = host;
        this.said = said;
        this.wakeUi = wakeUi;
        this.onMutationError = onMutationError;
        this.undoStack = undoStack;
        this.sceneNodeLookup = sceneNodeLookup;
        this.showContextMenu = showContextMenu;
        this.onStructureChanged = onStructureChanged;

        Fill = UIFill.Vertical;
        Size = new Vector2(312.0f, 0.0f);
        Padding = new UIEdges(6.0f, 6.0f, 6.0f, 6.0f);
        Clip = true;
        Visible = false;

        emptyLabel = Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Center,
            Wrap = true,
            TextScale = 0.125f,
            InkRole = UIInkRole.Muted,
            Text = said("horizon.select_to_inspect"),
            Size = new Vector2(0.0f, 26.0f)
        });

        scroll = Add(new ScrollPanel
        {
            Fill = UIFill.Both,
            Visible = false
        });

        body = scroll.Add(new StackPanel
        {
            Direction = UIDirection.Vertical,
            Fill = UIFill.Horizontal,
            Spacing = 4.0f,
            Padding = new UIEdges(2.0f, 2.0f, 6.0f, 4.0f)
        });
    }

    internal void AttachDockPane(DockPane pane)
    {
        dockPane = pane;
        pane.LeadingActions =
        [
            new DockPaneAction(
                icon: "arrow-left",
                onPressed: NavigateBack,
                tooltip: said("horizon.back"),
                tone: UITone.Info,
                isVisible: () => history.Count > 0)
        ];
    }

    protected override Vector2 Measure(UISkin skin) => new Vector2(312.0f, 220.0f);

    protected override void Arrange(UIRect content)
    {
        scroll.ArrangeTree(content);
        emptyLabel.ArrangeTree(content);
    }

    public bool HasTarget => currentTarget is not null || currentObject is not null;

    public void SelectRoot(long objectId, string displayName = "", string typeName = "")
    {
        CommitAllPendingEdits();
        history.Clear();
        currentTarget = new InspectTarget(objectId, [], displayName, typeName);
        pollTimer = 0.0f;
        RequestInspect(currentTarget);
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

    public void ClearSessionState(bool crashed = false)
    {
        Interlocked.Increment(ref sessionEpoch);
        while (pendingUiActions.TryDequeue(out _)) { }
        history.Clear();
        currentTarget = null;
        currentObject = null;
        currentComponents.Clear();
        pendingBundle = null;
        schemaSignature = string.Empty;
        memberBindings.Clear();
        lastKnownValues.Clear();
        ClearChildren(body);
        scroll.Visible = false;
        emptyLabel.Text = crashed
            ? "Process ended — restart to inspect live entities"
            : said("horizon.select_to_inspect");
        emptyLabel.Visible = true;
        if (dockPane is not null)
        {
            dockPane.Context = string.Empty;
            dockPane.Subtitle = string.Empty;
            dockPane.Invalidate();
        }
    }

    public void UpdatePanel(float dt)
    {
        DrainUiActions();
        FlushFocusLossCommits();

        if (!Visible || !IsShownInHierarchy)
            return;

        if (Volatile.Read(ref pendingBundle) is { } next)
        {
            pendingBundle = null;
            ApplyInspectedBundle(next.Root, next.Components);
        }

        HorizonBridgeServer? bridge = host.Bridge;
        if (bridge is not { IsConnected: true } || currentTarget is not { } target)
            return;

        pollTimer -= dt;
        if (pollTimer <= 0.0f)
        {
            pollTimer = POLL_INTERVAL;
            RequestInspect(target);
        }
    }

    private void DrillDown(long objectId, IReadOnlyList<string> path, string displayName)
    {
        CommitAllPendingEdits();
        if (currentTarget is not null)
            history.Push(currentTarget);

        var nextTarget = new InspectTarget(objectId, [.. path], displayName, string.Empty);
        currentTarget = nextTarget;
        pollTimer = 0.0f;
        RequestInspect(nextTarget);
    }

    private void NavigateBack()
    {
        if (history.Count == 0)
            return;

        CommitAllPendingEdits();
        currentTarget = history.Pop();
        pollTimer = 0.0f;
        RequestInspect(currentTarget);
    }

    private void RequestInspect(InspectTarget target)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;
        if (Interlocked.CompareExchange(ref inspectInFlight, 1, 0) != 0)
            return;

        HorizonSceneNode? nodeSnapshot = target.Path.Count == 0 ? sceneNodeLookup?.Invoke(target.Id) : null;
        int epoch = Volatile.Read(ref sessionEpoch);

        _ = Task.Run(async () =>
        {
            try
            {
                HorizonInspectedObject result = await bridge.InspectObjectAsync(target.Id, target.Path).ConfigureAwait(false);
                var comps = new List<HorizonInspectedObject>();
                if (result.Found && nodeSnapshot is { Components.Count: > 0 })
                {
                    for (int i = 0; i < nodeSnapshot.Components.Count; i++)
                    {
                        HorizonSceneComponent compRef = nodeSnapshot.Components[i];
                        try
                        {
                            HorizonInspectedObject compObj = await bridge.InspectObjectAsync(compRef.Id, []).ConfigureAwait(false);
                            if (compObj.Found) comps.Add(compObj);
                        }
                        catch { }
                    }
                }
                if (epoch == Volatile.Read(ref sessionEpoch))
                {
                    Volatile.Write(ref pendingBundle, new InspectedBundle(result, comps));
                    wakeUi();
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref inspectInFlight, 0);
            }
        });
    }

    internal string CurrentSubtitle => dockPane?.Subtitle ?? string.Empty;
    internal StackPanel BodyPanel => body;

    internal void ApplyInspectedObject(HorizonInspectedObject obj) =>
        ApplyInspectedBundle(obj, []);

    private void ApplyInspectedBundle(HorizonInspectedObject obj, List<HorizonInspectedObject> components)
    {
        currentObject = obj;
        currentComponents = components;

        if (!obj.Found)
        {
            scroll.Visible = false;
            emptyLabel.Visible = true;
            emptyLabel.Text = obj.Error ?? said("horizon.select_to_inspect");
            if (dockPane is not null)
            {
                dockPane.Context = string.Empty;
                dockPane.Subtitle = string.Empty;
                dockPane.Invalidate();
            }
            return;
        }

        emptyLabel.Visible = false;
        scroll.Visible = true;
        string contextName = string.IsNullOrWhiteSpace(obj.Name) ? obj.ObjectType : obj.Name;
        string pathSuffix = obj.Path.Count > 0 ? "  ·  " + string.Join(".", obj.Path) : string.Empty;
        string subtitle = string.IsNullOrEmpty(obj.Namespace)
            ? $"{obj.ObjectType}{pathSuffix}"
            : $"{obj.ObjectType} ({obj.Namespace}){pathSuffix}";
        if (dockPane is not null)
        {
            dockPane.Context = contextName;
            dockPane.Subtitle = subtitle;
            dockPane.Invalidate();
        }

        string nextSig = ComputeBundleSignature(obj, components);
        if (!string.Equals(nextSig, schemaSignature, StringComparison.Ordinal))
        {
            schemaSignature = nextSig;
            RebuildBundleRows(obj, components);
        }
        else
        {
            UpdateExistingBundleRows(obj, components);
        }
    }

    private void RebuildBundleRows(HorizonInspectedObject obj, List<HorizonInspectedObject> components)
    {
        ClearChildren(body);
        memberBindings.Clear();
        lastKnownValues.Clear();

        for (int i = 0; i < obj.Members.Count; i++)
        {
            HorizonInspectedMember member = obj.Members[i];
            string key = BindingKey(obj.Id, member.Name);
            lastKnownValues[key] = member.Value?.DeepClone();
            if (BuildMemberControl(obj.Id, obj.Path, member) is { } binding)
            {
                body.Add(binding.Container);
                memberBindings[key] = binding;
            }
        }

        // Stacked Component Inspector cards when viewing an Entity at root level
        bool isRootEntity = obj.Path.Count == 0 && (components.Count > 0 || sceneNodeLookup?.Invoke(obj.Id) is not null);
        if (isRootEntity)
        {
            for (int c = 0; c < components.Count; c++)
            {
                HorizonInspectedObject comp = components[c];
                string compTitle = string.IsNullOrWhiteSpace(comp.Name) ? comp.ObjectType : comp.Name;
                bool startOpen = c < 3 || comp.ObjectType.Contains("Transform", StringComparison.OrdinalIgnoreCase);

                var card = body.Add(new Collapsible(compTitle)
                {
                    Fill = UIFill.Horizontal,
                    Expanded = startOpen,
                    HeaderHeight = 24.0f
                });

                var compStack = card.Add(new StackPanel
                {
                    Direction = UIDirection.Vertical,
                    Fill = UIFill.Horizontal,
                    Spacing = 2.0f,
                    Padding = new UIEdges(4.0f, 4.0f, 4.0f, 4.0f)
                });

                for (int m = 0; m < comp.Members.Count; m++)
                {
                    HorizonInspectedMember member = comp.Members[m];
                    string key = BindingKey(comp.Id, member.Name);
                    lastKnownValues[key] = member.Value?.DeepClone();
                    if (BuildMemberControl(comp.Id, [], member) is { } binding)
                    {
                        compStack.Add(binding.Container);
                        memberBindings[key] = binding;
                    }
                }

                if (!comp.ObjectType.Contains("Transform", StringComparison.OrdinalIgnoreCase))
                {
                    long compId = comp.Id;
                    string compName = compTitle;
                    compStack.Add(new Button($"Remove {compName}")
                    {
                        Fill = UIFill.Horizontal,
                        Size = new Vector2(0.0f, 22.0f),
                        Icon = "trash",
                        Style = "button_flat",
                        Tone = UITone.Danger,
                        Animated = false,
                        OnPressed = () => RemoveAttachedComponent(compId)
                    });
                }
            }

            if (showContextMenu is not null)
            {
                long entityId = obj.Id;
                Button addCompBtn = null!;
                addCompBtn = body.Add(new Button("Add Component")
                {
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(0.0f, 26.0f),
                    Icon = "add",
                    Tone = UITone.Accent,
                    Tinted = true,
                    Animated = false,
                    OnPressed = () => ShowAddComponentMenu(entityId, new Vector2(addCompBtn.Bounds.Min.X, addCompBtn.Bounds.Min.Y))
                });
            }
        }
    }

    private void UpdateExistingBundleRows(HorizonInspectedObject obj, List<HorizonInspectedObject> components)
    {
        long now = Stopwatch.GetTimestamp();
        SyncObjectMembers(obj, now);
        for (int c = 0; c < components.Count; c++)
            SyncObjectMembers(components[c], now);
    }

    private void SyncObjectMembers(HorizonInspectedObject obj, long now)
    {
        for (int i = 0; i < obj.Members.Count; i++)
        {
            HorizonInspectedMember member = obj.Members[i];
            string key = BindingKey(obj.Id, member.Name);
            if (recentMutationUntilTicks.TryGetValue(key, out long holdUntil) && now < holdUntil)
                continue;
            lastKnownValues[key] = member.Value?.DeepClone();
            if (memberBindings.TryGetValue(key, out MemberBinding? binding))
                binding.Sync(member);
        }
    }

    private void ShowAddComponentMenu(long entityId, Vector2 at)
    {
        if (host.Bridge is not { IsConnected: true } bridge || showContextMenu is null)
            return;

        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                List<HorizonComponentTypeItem> types = await bridge.ListComponentTypesAsync().ConfigureAwait(false);
                if (types.Count == 0 || epoch != Volatile.Read(ref sessionEpoch))
                    return;

                EnqueueUi(() =>
                {
                    if (epoch != Volatile.Read(ref sessionEpoch))
                        return;

                    var menu = new Menu("Add Component");
                    foreach (IGrouping<string, HorizonComponentTypeItem> group in types.GroupBy(t => t.Category).OrderBy(g => g.Key))
                    {
                        var sub = new Menu(group.Key);
                        foreach (HorizonComponentTypeItem item in group.OrderBy(i => i.ShortName))
                        {
                            string full = item.FullName;
                            string shortName = item.ShortName;
                            sub.Add(shortName, () => AddComponentToEntity(entityId, full, shortName), icon: "symbol-property");
                        }
                        menu.Add(new MenuItem { Label = group.Key, Icon = "extensions", Submenu = sub });
                    }
                    showContextMenu(menu, at);
                });
            }
            catch { }
        });
    }

    private void AddComponentToEntity(long entityId, string fullTypeName, string shortName)
    {
        if (host.Bridge is not { IsConnected: true } bridge) return;
        int epoch = Volatile.Read(ref sessionEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                long resolvedEntityId = undoStack?.ResolveId(entityId) ?? entityId;
                HorizonEntityMutationResult res = await bridge.AddComponentAsync(resolvedEntityId, fullTypeName).ConfigureAwait(false);
                if (res.Ok && res.Id > 0)
                {
                    long currentCompId = res.Id;
                    EnqueueUi(() =>
                    {
                        if (epoch != Volatile.Read(ref sessionEpoch))
                            return;
                        SceneModified?.Invoke();
                        undoStack?.Push(
                            $"Add {shortName}",
                            async () =>
                            {
                                long idToRemove = undoStack.ResolveId(Volatile.Read(ref currentCompId));
                                HorizonEntityMutationResult rm = await bridge.RemoveComponentAsync(idToRemove).ConfigureAwait(false);
                                if (rm.Ok)
                                {
                                    EnqueueUi(() =>
                                    {
                                        if (epoch != Volatile.Read(ref sessionEpoch)) return;
                                        SceneModified?.Invoke();
                                        onStructureChanged?.Invoke();
                                        pollTimer = 0.0f;
                                    });
                                }
                            },
                            async () =>
                            {
                                long nextEntity = undoStack.ResolveId(resolvedEntityId);
                                HorizonEntityMutationResult redoRes = await bridge.AddComponentAsync(nextEntity, fullTypeName).ConfigureAwait(false);
                                if (redoRes.Ok && redoRes.Id > 0)
                                {
                                    long prev = Interlocked.Exchange(ref currentCompId, redoRes.Id);
                                    undoStack.RemapId(prev, redoRes.Id);
                                    EnqueueUi(() =>
                                    {
                                        if (epoch != Volatile.Read(ref sessionEpoch)) return;
                                        SceneModified?.Invoke();
                                        onStructureChanged?.Invoke();
                                        pollTimer = 0.0f;
                                    });
                                }
                            });
                        onStructureChanged?.Invoke();
                        pollTimer = 0.0f;
                    });
                }
                else if (!res.Ok)
                {
                    EnqueueUi(() =>
                    {
                        if (epoch == Volatile.Read(ref sessionEpoch))
                            onMutationError?.Invoke(res.Error ?? $"Could not add {shortName}.");
                    });
                }
            }
            catch (Exception ex)
            {
                EnqueueUi(() =>
                {
                    if (epoch == Volatile.Read(ref sessionEpoch))
                        onMutationError?.Invoke($"Could not add {shortName}: {ex.Message}");
                });
            }
        });
    }

    private void RemoveAttachedComponent(long componentId)
    {
        if (host.Bridge is not { IsConnected: true } bridge) return;
        int epoch = Volatile.Read(ref sessionEpoch);
        long ownerEntityId = currentTarget?.Id ?? currentObject?.Id ?? 0;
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
                if (res.Ok)
                {
                    List<(string Name, JsonNode? Value)>? memberSnapshots = null;
                    string compTypeName = string.Empty;
                    string compDisplayName = "Component";
                    if (compSnap is not null && ownerEntityId > 0)
                    {
                        compTypeName = string.IsNullOrEmpty(compSnap.Namespace)
                            ? compSnap.ObjectType
                            : $"{compSnap.Namespace}.{compSnap.ObjectType}";
                        compDisplayName = string.IsNullOrWhiteSpace(compSnap.Name) ? compSnap.ObjectType : compSnap.Name;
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
                        SceneModified?.Invoke();
                        if (undoStack is not null && !string.IsNullOrEmpty(compTypeName) && ownerEntityId > 0)
                        {
                            undoStack.Push(
                                $"Remove {compDisplayName}",
                                async () =>
                                {
                                    long resolvedEntity = undoStack.ResolveId(ownerEntityId);
                                    HorizonEntityMutationResult added = await bridge.AddComponentAsync(resolvedEntity, compTypeName).ConfigureAwait(false);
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
                                        EnqueueUi(() =>
                                        {
                                            if (epoch != Volatile.Read(ref sessionEpoch)) return;
                                            SceneModified?.Invoke();
                                            onStructureChanged?.Invoke();
                                            pollTimer = 0.0f;
                                        });
                                    }
                                },
                                async () =>
                                {
                                    long idToRemove = undoStack.ResolveId(Volatile.Read(ref currentCompId));
                                    HorizonEntityMutationResult rm = await bridge.RemoveComponentAsync(idToRemove).ConfigureAwait(false);
                                    if (rm.Ok)
                                    {
                                        EnqueueUi(() =>
                                        {
                                            if (epoch != Volatile.Read(ref sessionEpoch)) return;
                                            SceneModified?.Invoke();
                                            onStructureChanged?.Invoke();
                                            pollTimer = 0.0f;
                                        });
                                    }
                                });
                        }
                        onStructureChanged?.Invoke();
                        pollTimer = 0.0f;
                    });
                }
            }
            catch { }
        });
    }

    private static string BindingKey(long objectId, string memberName) => $"{objectId}:{memberName}";

    private MemberBinding? BuildMemberControl(long objId, IReadOnlyList<string> basePath, HorizonInspectedMember member)
    {
        var row = new StackPanel
        {
            Direction = UIDirection.Vertical,
            Fill = UIFill.Horizontal,
            Spacing = 2.0f,
            Padding = new UIEdges(0.0f, 2.0f, 0.0f, 4.0f)
        };

        row.Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.12f,
            InkRole = UIInkRole.Secondary,
            Text = $"{member.Name}",
            Tooltip = $"{member.TypeName} ({member.DeclaredBy})",
            Size = new Vector2(0.0f, 16.0f)
        });

        if (member.Kind is "object" or "collection")
        {
            string label = $"{member.TypeName} ({member.ChildCount})";
            var button = row.Add(new Button(label)
            {
                Fill = UIFill.Horizontal,
                Size = new Vector2(0.0f, 24.0f),
                Icon = "chevron-right",
                OnPressed = () =>
                {
                    if (member.TargetId is { } tid)
                    {
                        DrillDown(tid, [], member.Name);
                    }
                    else
                    {
                        var nextPath = new List<string>(basePath.Count + 1);
                        nextPath.AddRange(basePath);
                        nextPath.Add(member.Name);
                        DrillDown(objId, nextPath, member.Name);
                    }
                }
            });
            return new MemberBinding(row, updated =>
                button.Label = $"{updated.TypeName} ({updated.ChildCount})");
        }

        if (!member.Writable || member.Kind == "readonly")
        {
            var roLabel = row.Add(new Label
            {
                Fill = UIFill.Horizontal,
                Align = Origin.Left,
                TextScale = 0.125f,
                InkRole = UIInkRole.Secondary,
                Text = FormatReadonly(member.Value),
                Size = new Vector2(0.0f, 20.0f)
            });
            return new MemberBinding(row, updated => roLabel.Text = FormatReadonly(updated.Value));
        }

        switch (member.Kind)
        {
            case "bool":
            {
                bool current = TryReadBool(member.Value);
                var toggle = row.Add(new ToggleButton(current ? "True" : "False", current)
                {
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(0.0f, 22.0f)
                });
                toggle.OnPressed = () =>
                {
                    bool next = toggle.State;
                    toggle.Label = next ? "True" : "False";
                    SendMutation(objId, basePath, member.Name, JsonValue.Create(next));
                };
                return new MemberBinding(row, updated =>
                {
                    if (toggle.IsFocused) return;
                    bool b = TryReadBool(updated.Value);
                    toggle.State = b;
                    toggle.Label = b ? "True" : "False";
                });
            }

            case "int":
            case "float":
            case "double":
            {
                bool isInt = member.Kind == "int";
                float val = TryReadFloat(member.Value);
                if (member.HasRange)
                {
                    var line = row.Add(new StackPanel
                    {
                        Direction = UIDirection.Horizontal,
                        Fill = UIFill.Horizontal,
                        Size = new Vector2(0.0f, 24.0f),
                        Spacing = 4.0f
                    });
                    var slider = line.Add(new Slider
                    {
                        Min = member.Min,
                        Max = member.Max,
                        Step = isInt ? 1.0f : 0.0f,
                        Value = val,
                        Size = new Vector2(204.0f, 22.0f)
                    });
                    var num = line.Add(new NumberBox(val)
                    {
                        Size = new Vector2(76.0f, 22.0f),
                        AllowDecimals = !isInt,
                        DragStep = isInt ? 1.0f : MathF.Max(0.01f, (member.Max - member.Min) / 100.0f)
                    });
                    bool syncing = false;
                    bool hadFocus = false;
                    float lastSent = val;
                    slider.OnChanged = v =>
                    {
                        if (syncing) return;
                        syncing = true;
                        float snapped = isInt ? MathF.Round(v) : v;
                        num.Value = snapped;
                        lastSent = snapped;
                        syncing = false;
                        SendNumericMutation(objId, basePath, member.Name, isInt, snapped);
                    };
                    num.OnValueChanged = v =>
                    {
                        if (syncing) return;
                        syncing = true;
                        float clamped = Math.Clamp(isInt ? MathF.Round(v) : v, member.Min, member.Max);
                        slider.Value = clamped;
                        lastSent = clamped;
                        syncing = false;
                        SendNumericMutation(objId, basePath, member.Name, isInt, clamped);
                    };
                    void FlushRangedNum(bool force = false)
                    {
                        if (!num.TryParseValue(num.Text, out float parsed))
                            return;
                        float clamped = Math.Clamp(isInt ? MathF.Round(parsed) : parsed, member.Min, member.Max);
                        if (!force && MathF.Abs(clamped - lastSent) <= 1e-6f)
                            return;
                        lastSent = clamped;
                        syncing = true;
                        slider.Value = clamped;
                        num.Value = clamped;
                        syncing = false;
                        SendNumericMutation(objId, basePath, member.Name, isInt, clamped);
                    }
                    return new MemberBinding(
                        row,
                        updated =>
                        {
                            if (num.IsFocused || (slider.IsHovered && Module?.Compositor.Pointer.Down == true))
                                return;
                            float nv = TryReadFloat(updated.Value);
                            lastSent = nv;
                            syncing = true;
                            slider.Value = nv;
                            num.Value = nv;
                            syncing = false;
                        },
                        onTick: () =>
                        {
                            if (num.IsFocused)
                                hadFocus = true;
                            else if (hadFocus)
                            {
                                hadFocus = false;
                                FlushRangedNum();
                            }
                        },
                        commitPending: () => FlushRangedNum());
                }
                else
                {
                    var num = row.Add(new NumberBox(val)
                    {
                        Fill = UIFill.Horizontal,
                        Size = new Vector2(0.0f, 24.0f),
                        AllowDecimals = !isInt,
                        DragStep = isInt ? 1.0f : 0.1f
                    });
                    bool hadFocus = false;
                    float lastSent = val;
                    num.OnValueChanged = v =>
                    {
                        float next = isInt ? MathF.Round(v) : v;
                        lastSent = next;
                        SendNumericMutation(objId, basePath, member.Name, isInt, next);
                    };
                    void FlushUnrangedNum()
                    {
                        if (!num.TryParseValue(num.Text, out float parsed))
                            return;
                        float next = isInt ? MathF.Round(parsed) : parsed;
                        if (MathF.Abs(next - lastSent) <= 1e-6f)
                            return;
                        lastSent = next;
                        num.Value = next;
                        SendNumericMutation(objId, basePath, member.Name, isInt, next);
                    }
                    return new MemberBinding(
                        row,
                        updated =>
                        {
                            if (num.IsFocused) return;
                            float nv = TryReadFloat(updated.Value);
                            lastSent = nv;
                            num.Value = nv;
                        },
                        onTick: () =>
                        {
                            if (num.IsFocused)
                                hadFocus = true;
                            else if (hadFocus)
                            {
                                hadFocus = false;
                                FlushUnrangedNum();
                            }
                        },
                        commitPending: FlushUnrangedNum);
                }
            }

            case "string":
            {
                string initial = member.Value is JsonValue v && v.TryGetValue<string>(out string? s) ? s : string.Empty;
                var box = row.Add(new TextBox
                {
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(0.0f, 24.0f),
                    Text = initial
                });
                bool hadFocus = false;
                string lastSent = initial;
                void Commit(bool force = false)
                {
                    if (!force && box.Text == lastSent)
                        return;
                    lastSent = box.Text;
                    SendMutation(objId, basePath, member.Name, JsonValue.Create(lastSent));
                }
                box.OnSubmitted = _ => Commit(force: true);
                return new MemberBinding(
                    row,
                    updated =>
                    {
                        if (box.IsFocused) return;
                        string next = updated.Value is JsonValue uv && uv.TryGetValue<string>(out string? us) ? us : string.Empty;
                        lastSent = next;
                        box.Text = next;
                    },
                    onTick: () =>
                    {
                        if (box.IsFocused)
                            hadFocus = true;
                        else if (hadFocus)
                        {
                            hadFocus = false;
                            Commit();
                        }
                    },
                    commitPending: () => Commit());
            }

            case "enum":
            {
                string[] options = member.EnumNames.Count > 0 ? [.. member.EnumNames] : [];
                var dropdown = row.Add(new Dropdown(options)
                {
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(0.0f, 24.0f)
                });
                if (member.Value is JsonValue ev && ev.TryGetValue<string>(out string? es))
                    dropdown.Value = es;
                dropdown.OnChanged = chosen => SendMutation(objId, basePath, member.Name, JsonValue.Create(chosen));
                return new MemberBinding(row, updated =>
                {
                    if (dropdown.IsOpen) return;
                    if (updated.Value is JsonValue uv && uv.TryGetValue<string>(out string? us))
                        dropdown.Value = us;
                });
            }

            case "vec2":
            case "vec3":
            case "vec4":
            {
                int count = member.Kind switch { "vec2" => 2, "vec3" => 3, _ => 4 };
                string[] keys = ["x", "y", "z", "w"];
                var line = row.Add(new StackPanel
                {
                    Direction = UIDirection.Horizontal,
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(0.0f, 24.0f),
                    Spacing = 4.0f
                });
                var boxes = new NumberBox[count];
                var lastSent = new float[count];
                bool hadFocus = false;
                float boxWidth = MathF.Floor((284.0f - 4.0f * (count - 1)) / count);
                void FlushVec(bool force = false)
                {
                    bool changed = force;
                    var payload = new JsonObject();
                    for (int k = 0; k < count; k++)
                    {
                        float v = boxes[k].TryParseValue(boxes[k].Text, out float parsed) ? parsed : boxes[k].Value;
                        if (MathF.Abs(v - lastSent[k]) > 1e-6f) changed = true;
                        payload[keys[k]] = v;
                    }
                    if (!changed) return;
                    for (int k = 0; k < count; k++)
                        lastSent[k] = payload[keys[k]]!.GetValue<float>();
                    SendMutation(objId, basePath, member.Name, payload);
                }
                for (int i = 0; i < count; i++)
                {
                    float initial = TryReadJsonObjectFloat(member.Value, keys[i]);
                    lastSent[i] = initial;
                    boxes[i] = line.Add(new NumberBox(initial)
                    {
                        Size = new Vector2(boxWidth, 22.0f),
                        DragStep = 0.1f
                    });
                    boxes[i].OnValueChanged = _ => FlushVec(force: true);
                }
                return new MemberBinding(
                    row,
                    updated =>
                    {
                        for (int i = 0; i < count; i++)
                        {
                            if (boxes[i].IsFocused) return;
                        }
                        for (int i = 0; i < count; i++)
                        {
                            float nv = TryReadJsonObjectFloat(updated.Value, keys[i]);
                            lastSent[i] = nv;
                            boxes[i].Value = nv;
                        }
                    },
                    onTick: () =>
                    {
                        bool anyFocused = false;
                        for (int i = 0; i < count; i++)
                            if (boxes[i].IsFocused) anyFocused = true;
                        if (anyFocused) hadFocus = true;
                        else if (hadFocus) { hadFocus = false; FlushVec(); }
                    },
                    commitPending: () => FlushVec());
            }

            case "color":
            {
                bool usesRgbaKeys = member.Value is JsonObject co && co.ContainsKey("r");
                bool has4Components = usesRgbaKeys || (member.Value is JsonObject vo && vo.ContainsKey("w"));
                string[] keys = usesRgbaKeys ? ["r", "g", "b", "a"] : ["x", "y", "z", "w"];
                int count = has4Components ? 4 : 3;

                var topLine = row.Add(new StackPanel
                {
                    Direction = UIDirection.Horizontal,
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(0.0f, 24.0f),
                    Spacing = 4.0f
                });

                Vector4 initialColor = ReadColorVector(member.Value, usesRgbaKeys, count);
                var boxes = new NumberBox[count];
                float colorBoxWidth = MathF.Floor((284.0f - 28.0f - 4.0f * count) / count);
                for (int i = 0; i < count; i++)
                {
                    float comp = i switch { 0 => initialColor.X, 1 => initialColor.Y, 2 => initialColor.Z, _ => initialColor.W };
                    boxes[i] = topLine.Add(new NumberBox(comp)
                    {
                        Size = new Vector2(colorBoxWidth, 22.0f),
                        DragStep = 0.02f
                    });
                }

                var picker = row.Add(new ColorPicker
                {
                    Fill = UIFill.Horizontal,
                    Visible = false,
                    Color = initialColor,
                    ShowAlpha = has4Components
                });

                topLine.Add(new Button
                {
                    Icon = "symbol-color",
                    Style = "button_flat",
            Animated = false,
                    Tooltip = said("horizon.color_picker"),
                    Size = new Vector2(24.0f, 22.0f),
                    OnPressed = () => picker.Visible = !picker.Visible
                });

                void EmitColor(Vector4 c)
                {
                    var payload = new JsonObject
                    {
                        [keys[0]] = c.X,
                        [keys[1]] = c.Y,
                        [keys[2]] = c.Z
                    };
                    if (count == 4)
                        payload[keys[3]] = c.W;
                    SendMutation(objId, basePath, member.Name, payload);
                }

                bool syncing = false;
                bool hadFocus = false;
                Vector4 lastSentColor = initialColor;
                void FlushColor(bool force = false)
                {
                    float r = boxes[0].TryParseValue(boxes[0].Text, out float pr) ? pr : boxes[0].Value;
                    float g = boxes[1].TryParseValue(boxes[1].Text, out float pg) ? pg : boxes[1].Value;
                    float b = boxes[2].TryParseValue(boxes[2].Text, out float pb) ? pb : boxes[2].Value;
                    float a = count == 4 ? (boxes[3].TryParseValue(boxes[3].Text, out float pa) ? pa : boxes[3].Value) : 1.0f;
                    var c = new Vector4(r, g, b, a);
                    if (!force && Vector4.DistanceSquared(c, lastSentColor) <= 1e-8f) return;
                    lastSentColor = c;
                    syncing = true;
                    picker.Color = c;
                    syncing = false;
                    EmitColor(c);
                }
                for (int i = 0; i < count; i++)
                {
                    boxes[i].OnValueChanged = _ =>
                    {
                        if (syncing) return;
                        FlushColor(force: true);
                    };
                }

                picker.OnChanged = c =>
                {
                    if (syncing) return;
                    syncing = true;
                    lastSentColor = c;
                    boxes[0].Value = c.X;
                    boxes[1].Value = c.Y;
                    boxes[2].Value = c.Z;
                    if (count == 4)
                        boxes[3].Value = c.W;
                    syncing = false;
                    EmitColor(c);
                };

                return new MemberBinding(
                    row,
                    updated =>
                    {
                        for (int i = 0; i < count; i++)
                        {
                            if (boxes[i].IsFocused) return;
                        }
                        if (picker.Visible && picker.IsHovered && Module?.Compositor.Pointer.Down == true)
                            return;

                        Vector4 nc = ReadColorVector(updated.Value, usesRgbaKeys, count);
                        lastSentColor = nc;
                        syncing = true;
                        boxes[0].Value = nc.X;
                        boxes[1].Value = nc.Y;
                        boxes[2].Value = nc.Z;
                        if (count == 4)
                            boxes[3].Value = nc.W;
                        picker.Color = nc;
                        syncing = false;
                    },
                    onTick: () =>
                    {
                        bool anyFocused = false;
                        for (int i = 0; i < count; i++)
                            if (boxes[i].IsFocused) anyFocused = true;
                        if (anyFocused) hadFocus = true;
                        else if (hadFocus) { hadFocus = false; FlushColor(); }
                    },
                    commitPending: () => FlushColor());
            }

            default:
            {
                var fallback = row.Add(new Label
                {
                    Fill = UIFill.Horizontal,
                    Align = Origin.Left,
                    TextScale = 0.12f,
                    InkRole = UIInkRole.Secondary,
                    Text = FormatReadonly(member.Value),
                    Size = new Vector2(0.0f, 18.0f)
                });
                return new MemberBinding(row, updated => fallback.Text = FormatReadonly(updated.Value));
            }
        }
    }

    private void SendNumericMutation(long id, IReadOnlyList<string> path, string member, bool isInt, float val)
    {
        JsonNode node = isInt
            ? JsonValue.Create((long)MathF.Round(val))
            : JsonValue.Create(val);
        SendMutation(id, path, member, node);
    }

    private void SendMutation(long id, IReadOnlyList<string> path, string member, JsonNode? value)
    {
        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        string key = BindingKey(id, member);
        JsonNode? previousValue = lastKnownValues.TryGetValue(key, out JsonNode? prev) ? prev?.DeepClone() : null;
        JsonNode? nextValue = value?.DeepClone();
        lastKnownValues[key] = nextValue?.DeepClone();
        recentMutationUntilTicks[key] = Stopwatch.GetTimestamp() + (long)(0.75 * Stopwatch.Frequency);
        IReadOnlyList<string>? pathCopy = path.Count > 0 ? [.. path] : null;

        int epoch = Volatile.Read(ref sessionEpoch);
        if (undoStack is not null && previousValue is not null)
        {
            string coalesceKey = $"member:{id}:{string.Join('.', path)}:{member}";
            undoStack.Push(
                $"Edit {member}",
                async () =>
                {
                    long resolvedId = undoStack.ResolveId(id);
                    await bridge.SetMemberAsync(resolvedId, pathCopy, member, previousValue.DeepClone()).ConfigureAwait(false);
                    EnqueueUi(() =>
                    {
                        if (epoch == Volatile.Read(ref sessionEpoch))
                            pollTimer = 0.0f;
                    });
                },
                async () =>
                {
                    long resolvedId = undoStack.ResolveId(id);
                    await bridge.SetMemberAsync(resolvedId, pathCopy, member, nextValue?.DeepClone()).ConfigureAwait(false);
                    EnqueueUi(() =>
                    {
                        if (epoch == Volatile.Read(ref sessionEpoch))
                            pollTimer = 0.0f;
                    });
                },
                coalesceKey);
        }

        lock (mutationChainLock)
        {
            mutationChain = mutationChain.ContinueWith(
                async _ =>
                {
                    try
                    {
                        long resolvedId = undoStack?.ResolveId(id) ?? id;
                        HorizonSetMemberResult res = await bridge.SetMemberAsync(resolvedId, pathCopy, member, value).ConfigureAwait(false);
                        EnqueueUi(() =>
                        {
                            if (epoch != Volatile.Read(ref sessionEpoch))
                                return;
                            if (res.Ok)
                            {
                                SceneModified?.Invoke();
                            }
                            else
                            {
                                onMutationError?.Invoke(res.Error ?? $"Could not set {member}.");
                                pollTimer = 0.0f;
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        EnqueueUi(() =>
                        {
                            if (epoch == Volatile.Read(ref sessionEpoch))
                                onMutationError?.Invoke($"Could not set {member}: {ex.Message}");
                        });
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private void FlushFocusLossCommits()
    {
        foreach (MemberBinding binding in memberBindings.Values)
            binding.Tick();
    }

    private void CommitAllPendingEdits()
    {
        foreach (MemberBinding binding in memberBindings.Values)
            binding.CommitPending();
    }

    protected override void OnSkinChanged(UISkin skin)
    {
        base.OnSkinChanged(skin);
        emptyLabel.InkRole = UIInkRole.Muted;
        wakeUi();
    }

    private static string ComputeBundleSignature(HorizonInspectedObject obj, List<HorizonInspectedObject> components)
    {
        if (components.Count == 0)
            return ComputeSignature(obj);

        var sb = new System.Text.StringBuilder(ComputeSignature(obj));
        for (int i = 0; i < components.Count; i++)
        {
            sb.Append("##");
            sb.Append(ComputeSignature(components[i]));
        }
        return sb.ToString();
    }

    private static string ComputeSignature(HorizonInspectedObject obj)
    {
        var parts = new string[obj.Members.Count + 2];
        parts[0] = $"{obj.Id}:{string.Join('.', obj.Path)}";
        parts[1] = obj.ObjectType;
        for (int i = 0; i < obj.Members.Count; i++)
        {
            HorizonInspectedMember m = obj.Members[i];
            parts[i + 2] = $"{m.Name}:{m.Kind}:{m.Writable}:{m.HasRange}";
        }
        return string.Join('|', parts);
    }

    private static string FormatReadonly(JsonNode? value) =>
        value is null ? "null"
        : value is JsonValue v && v.TryGetValue<string>(out string? s) ? s
        : value.ToJsonString();

    private static bool TryReadBool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out bool b) && b;

    private static float TryReadFloat(JsonNode? node)
    {
        if (node is not JsonValue v)
            return 0.0f;
        if (v.TryGetValue<float>(out float f)) return f;
        if (v.TryGetValue<double>(out double d)) return (float)d;
        if (v.TryGetValue<long>(out long l)) return l;
        if (v.TryGetValue<int>(out int i)) return i;
        return 0.0f;
    }

    private static float TryReadJsonObjectFloat(JsonNode? node, string key) =>
        node is JsonObject obj && obj.TryGetPropertyValue(key, out JsonNode? child)
            ? TryReadFloat(child)
            : 0.0f;

    private static Vector4 ReadColorVector(JsonNode? node, bool rgba, int count)
    {
        string[] keys = rgba ? ["r", "g", "b", "a"] : ["x", "y", "z", "w"];
        return new Vector4(
            TryReadJsonObjectFloat(node, keys[0]),
            TryReadJsonObjectFloat(node, keys[1]),
            TryReadJsonObjectFloat(node, keys[2]),
            count == 4 ? TryReadJsonObjectFloat(node, keys[3]) : 1.0f);
    }

    private sealed record InspectTarget(long Id, IReadOnlyList<string> Path, string Name, string TypeName);

    private sealed class MemberBinding(UIComponent container, Action<HorizonInspectedMember> sync, Action? onTick = null, Action? commitPending = null)
    {
        public UIComponent Container { get; } = container;
        public Action<HorizonInspectedMember> Sync { get; } = sync;
        public void Tick() => onTick?.Invoke();
        public void CommitPending() => commitPending?.Invoke();
    }

    private static void ClearChildren(UIComponent container)
    {
        while (container.Children.Count > 0)
            container.Remove(container.Children[^1]);
    }
}
