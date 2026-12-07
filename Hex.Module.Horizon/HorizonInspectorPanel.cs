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

    private readonly InspectorHeader header;
    private readonly Button backButton;
    private readonly Label titleLabel;
    private readonly Label subtitleLabel;
    private readonly ScrollPanel scroll;
    private readonly StackPanel body;
    private readonly Label emptyLabel;

    private readonly Stack<InspectTarget> history = [];
    private readonly Dictionary<string, MemberBinding> memberBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> recentMutationUntilTicks = new(StringComparer.Ordinal);
    private readonly Lock mutationChainLock = new();
    private Task mutationChain = Task.CompletedTask;

    private InspectTarget? currentTarget;
    private HorizonInspectedObject? currentObject;
    private HorizonInspectedObject? pendingObject;
    private string schemaSignature = string.Empty;
    private float pollTimer;
    private int inspectInFlight;

    public HorizonInspectorPanel(
        HorizonSessionHost host,
        Func<string, string> said,
        Action wakeUi,
        Action<string>? onMutationError = null)
    {
        this.host = host;
        this.said = said;
        this.wakeUi = wakeUi;
        this.onMutationError = onMutationError;

        Fill = UIFill.Vertical;
        Size = new Vector2(312.0f, 0.0f);
        Padding = new UIEdges(6.0f, 6.0f, 6.0f, 6.0f);
        Clip = true;
        Visible = false;

        header = Add(new InspectorHeader { Size = new Vector2(0.0f, 26.0f) });

        backButton = header.Add(new Button
        {
            Icon = "arrow-left",
            Style = "button_flat",
            Tone = UITone.Info,
            Animated = false,
            Tooltip = said("horizon.back"),
            Size = new Vector2(24.0f, 24.0f),
            Visible = false,
            OnPressed = NavigateBack
        });

        titleLabel = header.Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.135f,
            Bold = true,
            InkRole = UIInkRole.Primary,
            Text = said("horizon.inspector"),
            Size = new Vector2(0.0f, 24.0f)
        });

        subtitleLabel = Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.115f,
            InkRole = UIInkRole.Secondary,
            Visible = false,
            Size = new Vector2(0.0f, 18.0f)
        });

        emptyLabel = Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Center,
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

        header.Configure(backButton, titleLabel);
    }

    protected override Vector2 Measure(UISkin skin) => new Vector2(312.0f, 220.0f);

    protected override void Arrange(UIRect content)
    {
        const float gap = 4.0f;
        float top = content.Max.Y;

        float headerH = MathF.Min(26.0f, MathF.Max(0.0f, top - content.Min.Y));
        header.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - headerH), new Vector2(content.Max.X, top)));
        top = MathF.Max(content.Min.Y, top - headerH - gap);

        if (subtitleLabel.Visible)
        {
            float subH = MathF.Min(18.0f, MathF.Max(0.0f, top - content.Min.Y));
            subtitleLabel.ArrangeTree(new UIRect(new Vector2(content.Min.X, top - subH), new Vector2(content.Max.X, top)));
            top = MathF.Max(content.Min.Y, top - subH - gap);
        }
        else
        {
            subtitleLabel.ArrangeTree(default);
        }

        var bodyRect = new UIRect(content.Min, new Vector2(content.Max.X, top));
        scroll.ArrangeTree(bodyRect);
        emptyLabel.ArrangeTree(bodyRect);
    }

    protected override void Paint(UIDrawList list)
    {
        list.Rect(Bounds, HorizonViewportView.PanelFillColor(list.Skin));
        list.Rect(new UIRect(Bounds.Min, new Vector2(Bounds.Min.X + 1.0f, Bounds.Max.Y)), HorizonViewportView.DividerLineColor(list.Skin));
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

    public void ClearSessionState(bool crashed = false)
    {
        history.Clear();
        currentTarget = null;
        currentObject = null;
        pendingObject = null;
        schemaSignature = string.Empty;
        memberBindings.Clear();
        ClearChildren(body);
        backButton.Visible = false;
        subtitleLabel.Visible = false;
        scroll.Visible = false;
        emptyLabel.Text = crashed
            ? "Process ended — restart to inspect live entities"
            : said("horizon.select_to_inspect");
        emptyLabel.Visible = true;
        titleLabel.Text = said("horizon.inspector");
    }

    public void UpdatePanel(float dt)
    {
        FlushFocusLossCommits();

        if (!Visible || !IsShownInHierarchy)
            return;

        if (Volatile.Read(ref pendingObject) is { } next)
        {
            pendingObject = null;
            ApplyInspectedObject(next);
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

        _ = Task.Run(async () =>
        {
            try
            {
                HorizonInspectedObject result = await bridge.InspectObjectAsync(target.Id, target.Path).ConfigureAwait(false);
                Volatile.Write(ref pendingObject, result);
                wakeUi();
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

    internal Label SubtitleLabel => subtitleLabel;
    internal StackPanel BodyPanel => body;

    internal void ApplyInspectedObject(HorizonInspectedObject obj)
    {
        currentObject = obj;
        backButton.Visible = history.Count > 0;

        if (!obj.Found)
        {
            scroll.Visible = false;
            emptyLabel.Visible = true;
            emptyLabel.Text = obj.Error ?? said("horizon.select_to_inspect");
            subtitleLabel.Visible = false;
            return;
        }

        emptyLabel.Visible = false;
        scroll.Visible = true;
        titleLabel.Text = string.IsNullOrWhiteSpace(obj.Name) ? obj.ObjectType : obj.Name;

        string pathSuffix = obj.Path.Count > 0 ? "  ·  " + string.Join(".", obj.Path) : string.Empty;
        subtitleLabel.Color = null;
        subtitleLabel.InkRole = UIInkRole.Secondary;
        subtitleLabel.Text = string.IsNullOrEmpty(obj.Namespace)
            ? $"{obj.ObjectType}{pathSuffix}"
            : $"{obj.ObjectType} ({obj.Namespace}){pathSuffix}";
        subtitleLabel.Visible = true;

        string nextSig = ComputeSignature(obj);
        if (!string.Equals(nextSig, schemaSignature, StringComparison.Ordinal))
        {
            schemaSignature = nextSig;
            RebuildMemberRows(obj);
        }
        else
        {
            UpdateExistingRows(obj);
        }
    }

    private void RebuildMemberRows(HorizonInspectedObject obj)
    {
        ClearChildren(body);
        memberBindings.Clear();

        for (int i = 0; i < obj.Members.Count; i++)
        {
            HorizonInspectedMember member = obj.Members[i];
            if (BuildMemberControl(obj.Id, obj.Path, member) is { } binding)
            {
                body.Add(binding.Container);
                memberBindings[member.Name] = binding;
            }
        }
    }

    private void UpdateExistingRows(HorizonInspectedObject obj)
    {
        long now = Stopwatch.GetTimestamp();
        for (int i = 0; i < obj.Members.Count; i++)
        {
            HorizonInspectedMember member = obj.Members[i];
            if (recentMutationUntilTicks.TryGetValue(member.Name, out long holdUntil) && now < holdUntil)
                continue;
            if (memberBindings.TryGetValue(member.Name, out MemberBinding? binding))
                binding.Sync(member);
        }
    }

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
                float boxWidth = MathF.Floor((284.0f - 4.0f * (count - 1)) / count);
                for (int i = 0; i < count; i++)
                {
                    float initial = TryReadJsonObjectFloat(member.Value, keys[i]);
                    boxes[i] = line.Add(new NumberBox(initial)
                    {
                        Size = new Vector2(boxWidth, 22.0f),
                        DragStep = 0.1f
                    });
                    boxes[i].OnValueChanged = _ =>
                    {
                        var payload = new JsonObject();
                        for (int k = 0; k < count; k++)
                            payload[keys[k]] = boxes[k].Value;
                        SendMutation(objId, basePath, member.Name, payload);
                    };
                }
                return new MemberBinding(row, updated =>
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (boxes[i].IsFocused) return;
                    }
                    for (int i = 0; i < count; i++)
                        boxes[i].Value = TryReadJsonObjectFloat(updated.Value, keys[i]);
                });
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
                for (int i = 0; i < count; i++)
                {
                    boxes[i].OnValueChanged = _ =>
                    {
                        if (syncing) return;
                        syncing = true;
                        var c = new Vector4(
                            boxes[0].Value,
                            boxes[1].Value,
                            boxes[2].Value,
                            count == 4 ? boxes[3].Value : 1.0f);
                        picker.Color = c;
                        syncing = false;
                        EmitColor(c);
                    };
                }

                picker.OnChanged = c =>
                {
                    if (syncing) return;
                    syncing = true;
                    boxes[0].Value = c.X;
                    boxes[1].Value = c.Y;
                    boxes[2].Value = c.Z;
                    if (count == 4)
                        boxes[3].Value = c.W;
                    syncing = false;
                    EmitColor(c);
                };

                return new MemberBinding(row, updated =>
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (boxes[i].IsFocused) return;
                    }
                    if (picker.Visible && picker.IsHovered && Module?.Compositor.Pointer.Down == true)
                        return;

                    Vector4 nc = ReadColorVector(updated.Value, usesRgbaKeys, count);
                    syncing = true;
                    boxes[0].Value = nc.X;
                    boxes[1].Value = nc.Y;
                    boxes[2].Value = nc.Z;
                    if (count == 4)
                        boxes[3].Value = nc.W;
                    picker.Color = nc;
                    syncing = false;
                });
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

        recentMutationUntilTicks[member] = Stopwatch.GetTimestamp() + (long)(0.75 * Stopwatch.Frequency);
        IReadOnlyList<string>? pathCopy = path.Count > 0 ? [.. path] : null;
        lock (mutationChainLock)
        {
            mutationChain = mutationChain.ContinueWith(
                async _ =>
                {
                    try
                    {
                        HorizonSetMemberResult res = await bridge.SetMemberAsync(id, pathCopy, member, value).ConfigureAwait(false);
                        if (!res.Ok)
                        {
                            onMutationError?.Invoke(res.Error ?? $"Could not set {member}.");
                            pollTimer = 0.0f;
                            wakeUi();
                        }
                    }
                    catch (Exception ex)
                    {
                        onMutationError?.Invoke($"Could not set {member}: {ex.Message}");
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
        titleLabel.InkRole = UIInkRole.Primary;
        subtitleLabel.InkRole = UIInkRole.Secondary;
        subtitleLabel.Color = null;
        emptyLabel.InkRole = UIInkRole.Muted;
        wakeUi();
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

    private sealed class InspectorHeader : Panel
    {
        private Button? back;
        private Label? title;

        public void Configure(Button backBtn, Label titleLabel)
        {
            back = backBtn;
            title = titleLabel;
        }

        protected override Vector2 Measure(UISkin skin) => new(300.0f, 26.0f);

        protected override void Arrange(UIRect content)
        {
            const float gap = 4.0f;
            float leftCursor = content.Min.X;

            if (back is { Visible: true })
            {
                float w = MathF.Min(24.0f, MathF.Max(0.0f, content.Max.X - leftCursor));
                float h = MathF.Min(24.0f, content.Height);
                back.ArrangeTree(UIRect.FromCenter(new Vector2(leftCursor + w * 0.5f, content.Center.Y), new Vector2(w, h)));
                leftCursor += w + gap;
            }
            else
            {
                back?.ArrangeTree(default);
            }

            if (title is not null)
            {
                float titleW = MathF.Max(0.0f, content.Max.X - leftCursor);
                float titleH = MathF.Min(24.0f, content.Height);
                title.ArrangeTree(UIRect.FromCenter(new Vector2(leftCursor + titleW * 0.5f, content.Center.Y), new Vector2(titleW, titleH)));
            }
        }
    }
}
