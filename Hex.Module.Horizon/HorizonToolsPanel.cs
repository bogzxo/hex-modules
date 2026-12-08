using System.Collections.Concurrent;
using System.Numerics;

using Hex.Core;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

namespace Hex.Dawn;

/// <summary>
/// Bottom drawer tabbed between Profiler (CPU/GPU/Memory + <c>gpuScopes</c>), Content (Textures,
/// RenderTargets, Shaders, Buffers selectable into <see cref="HorizonInspectorPanel"/>), and live Engine Console.
/// </summary>
internal sealed class HorizonToolsPanel : Panel
{
    public enum ToolsTab { Profiler, Content, Console }
    private enum ConsoleFilter { All, Warn, Error }

    private const float METRICS_INTERVAL = 0.25f;
    private const float CONTENT_INTERVAL = 1.0f;
    private const int MAX_CONSOLE_LINES = 250;

    private readonly HorizonSessionHost host;
    private readonly Func<string, string> said;
    private readonly Action wakeUi;
    private readonly Action<string>? onOpenFile;

    private readonly TabStrip tabStrip;
    private readonly Button refreshContentBtn;
    private readonly TextBox consoleSearchBox;
    private readonly Button filterAllBtn;
    private readonly Button filterWarnBtn;
    private readonly Button filterErrorBtn;
    private readonly Divider consoleClearDivider;
    private readonly Button clearConsoleBtn;
    private readonly UIComponent[] rightBarControls;

    private readonly ScrollPanel profilerScroll;
    private readonly StackPanel profilerBody;
    private readonly Label metricsEmptyLabel;
    private readonly FrameTimeSparkline frameSparkline;
    private readonly Label renderLine;
    private readonly Label simLine;
    private readonly Label gpuLine;
    private readonly Label memoryLine;
    private readonly Label countsLine;
    private readonly StackPanel scopesList;

    private readonly ScrollPanel contentScroll;
    private readonly StackPanel contentBody;
    private readonly Label contentEmptyLabel;

    private readonly ScrollPanel consoleScroll;
    private readonly StackPanel consoleBody;
    private readonly Label consoleEmptyLabel;
    private readonly ConcurrentQueue<HorizonLogEntry> logQueue = new();
    private readonly List<HorizonLogEntry> consoleEntries = [];
    private readonly List<(HorizonLogEntry Entry, Label Row, int Count)> consoleRows = [];
    private UISkin? activeSkin;

    private HorizonMetricsSnapshot? pendingMetrics;
    private HorizonContentSnapshot? pendingContent;
    private ToolsTab activeTab = ToolsTab.Profiler;
    private ConsoleFilter consoleFilter = ConsoleFilter.All;
    private string consoleSearch = string.Empty;
    private float pollTimer;
    private int requestInFlight;
    private bool consoleFullRebuildNeeded;

    /// <summary>Invoked when a GPU asset in the Content tab is clicked (<c>id</c>, <c>name</c>, <c>type</c>).</summary>
    public event Action<long, string, string>? ResourceSelected;

    public HorizonToolsPanel(
        HorizonSessionHost host,
        Func<string, string> said,
        Action wakeUi,
        Action<string>? onOpenFile = null)
    {
        this.host = host;
        this.said = said;
        this.wakeUi = wakeUi;
        this.onOpenFile = onOpenFile;

        Fill = UIFill.Horizontal;
        Size = new Vector2(0.0f, 210.0f);
        Padding = new UIEdges(6.0f, 4.0f, 6.0f, 4.0f);
        Clip = true;
        Visible = false;

        tabStrip = Add(new TabStrip
        {
            Closable = false,
            ShowAccentBar = false,
            TextScale = 0.125f,
            Size = new Vector2(220.0f, 26.0f),
            OnSelected = i => SelectTab((ToolsTab)Math.Clamp(i, 0, 2))
        });
        tabStrip.Tabs.Add(new StripTab { Title = said("horizon.profiler_tab") });
        tabStrip.Tabs.Add(new StripTab { Title = said("horizon.content_tab") });
        tabStrip.Tabs.Add(new StripTab { Title = said("horizon.console_tab") });

        refreshContentBtn = Add(new Button
        {
            Icon = "refresh",
            Style = "button_flat",
            Tone = UITone.Info,
            Animated = false,
            Tooltip = said("horizon.refresh"),
            Size = new Vector2(24.0f, 24.0f),
            Visible = false,
            OnPressed = () => pollTimer = 0.0f
        });

        filterAllBtn = Add(new Button(said("horizon.filter_all"))
        {
            Style = "button_flat",
            Tone = UITone.Accent,
            Animated = false,
            Size = new Vector2(44.0f, 24.0f),
            Visible = false,
            OnPressed = () => SetConsoleFilter(ConsoleFilter.All)
        });

        filterWarnBtn = Add(new Button("Warn+")
        {
            Style = "button_flat",
            Tone = UITone.Warning,
            Tooltip = "Show warnings and errors",
            Animated = false,
            Size = new Vector2(58.0f, 24.0f),
            Visible = false,
            OnPressed = () => SetConsoleFilter(ConsoleFilter.Warn)
        });

        filterErrorBtn = Add(new Button(said("horizon.filter_error"))
        {
            Style = "button_flat",
            Tone = UITone.Danger,
            Tooltip = "Show errors only",
            Animated = false,
            Size = new Vector2(54.0f, 24.0f),
            Visible = false,
            OnPressed = () => SetConsoleFilter(ConsoleFilter.Error)
        });

        consoleClearDivider = Add(new Divider
        {
            Size = new Vector2(1.0f, 16.0f),
            Visible = false
        });

        clearConsoleBtn = Add(new Button(said("horizon.clear"))
        {
            Icon = "trash",
            Style = "button_flat",
            Tone = UITone.Danger,
            Tooltip = "Clear console logs",
            Animated = false,
            Size = new Vector2(64.0f, 24.0f),
            Visible = false,
            OnPressed = ClearConsole
        });

        consoleSearchBox = Add(new TextBox
        {
            Placeholder = "Search console…",
            Size = new Vector2(150.0f, 24.0f),
            Visible = false,
            OnChanged = txt =>
            {
                consoleSearch = txt.Trim();
                RebuildConsole();
            }
        });
        rightBarControls = [clearConsoleBtn, consoleClearDivider, filterErrorBtn, filterWarnBtn, filterAllBtn, consoleSearchBox, refreshContentBtn];

        // 1. Profiler Page
        profilerScroll = Add(new ScrollPanel { Fill = UIFill.Both });
        profilerBody = profilerScroll.Add(new StackPanel
        {
            Direction = UIDirection.Vertical,
            Fill = UIFill.Horizontal,
            Spacing = 3.0f,
            Padding = new UIEdges(4.0f, 2.0f, 8.0f, 4.0f)
        });
        metricsEmptyLabel = profilerBody.Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.125f,
            InkRole = UIInkRole.Muted,
            Text = said("horizon.no_metrics"),
            Size = new Vector2(0.0f, 20.0f)
        });
        frameSparkline = profilerBody.Add(new FrameTimeSparkline
        {
            Fill = UIFill.Horizontal,
            Visible = false,
            Size = new Vector2(0.0f, 44.0f)
        });
        renderLine = profilerBody.Add(new Label { Fill = UIFill.Horizontal, Align = Origin.Left, TextScale = 0.125f, InkRole = UIInkRole.Primary, Visible = false, Size = new Vector2(0.0f, 18.0f) });
        simLine = profilerBody.Add(new Label { Fill = UIFill.Horizontal, Align = Origin.Left, TextScale = 0.125f, InkRole = UIInkRole.Primary, Visible = false, Size = new Vector2(0.0f, 18.0f) });
        gpuLine = profilerBody.Add(new Label { Fill = UIFill.Horizontal, Align = Origin.Left, TextScale = 0.125f, InkRole = UIInkRole.Primary, Visible = false, Size = new Vector2(0.0f, 18.0f) });
        memoryLine = profilerBody.Add(new Label { Fill = UIFill.Horizontal, Align = Origin.Left, TextScale = 0.125f, InkRole = UIInkRole.Primary, Visible = false, Size = new Vector2(0.0f, 18.0f) });
        countsLine = profilerBody.Add(new Label { Fill = UIFill.Horizontal, Align = Origin.Left, TextScale = 0.125f, InkRole = UIInkRole.Secondary, Visible = false, Size = new Vector2(0.0f, 18.0f) });
        scopesList = profilerBody.Add(new StackPanel
        {
            Direction = UIDirection.Vertical,
            Fill = UIFill.Horizontal,
            Spacing = 1.0f,
            Visible = false
        });

        // 2. Content Page
        contentScroll = Add(new ScrollPanel { Fill = UIFill.Both, Visible = false });
        contentBody = contentScroll.Add(new StackPanel
        {
            Direction = UIDirection.Vertical,
            Fill = UIFill.Horizontal,
            Spacing = 2.0f,
            Padding = new UIEdges(4.0f, 2.0f, 8.0f, 4.0f)
        });
        contentEmptyLabel = contentBody.Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.125f,
            InkRole = UIInkRole.Muted,
            Text = said("horizon.no_content"),
            Size = new Vector2(0.0f, 20.0f)
        });

        // 3. Console Page
        consoleScroll = Add(new ScrollPanel { Fill = UIFill.Both, Visible = false, StickToEnd = true });
        consoleBody = consoleScroll.Add(new StackPanel
        {
            Direction = UIDirection.Vertical,
            Fill = UIFill.Horizontal,
            Spacing = 1.0f,
            Padding = new UIEdges(4.0f, 2.0f, 8.0f, 4.0f)
        });
        consoleEmptyLabel = consoleBody.Add(new Label
        {
            Fill = UIFill.Horizontal,
            Align = Origin.Left,
            TextScale = 0.125f,
            InkRole = UIInkRole.Muted,
            Text = "No log entries yet.",
            Size = new Vector2(0.0f, 20.0f)
        });

        foreach (HorizonLogEntry existing in host.SnapshotLogs())
        {
            consoleEntries.Add(existing);
            if (consoleEntries.Count > MAX_CONSOLE_LINES)
                consoleEntries.RemoveAt(0);
        }
        host.LogAdded += OnHostLogAdded;
        SelectTab(ToolsTab.Profiler);
    }

    protected override Vector2 Measure(UISkin skin) => new Vector2(300.0f, 210.0f);

    protected override void Arrange(UIRect content)
    {
        const float gap = 4.0f;
        float top = content.Max.Y;

        float barH = MathF.Min(26.0f, MathF.Max(0.0f, top - content.Min.Y));
        var barRect = new UIRect(new Vector2(content.Min.X, top - barH), new Vector2(content.Max.X, top));

        float rightCursor = barRect.Max.X;
        for (int i = 0; i < rightBarControls.Length; i++)
        {
            UIComponent btn = rightBarControls[i];
            if (!btn.Visible)
            {
                btn.ArrangeTree(default);
                continue;
            }
            float w = btn.DesiredSize.X > 0.0f ? btn.DesiredSize.X : btn.Size.X;
            float h = btn.DesiredSize.Y > 0.0f ? MathF.Min(btn.DesiredSize.Y, barRect.Height) : barRect.Height;
            float clampedW = MathF.Min(w, MathF.Max(0.0f, rightCursor - barRect.Min.X - 80.0f));
            rightCursor -= clampedW;
            btn.ArrangeTree(UIRect.FromCenter(new Vector2(rightCursor + clampedW * 0.5f, barRect.Center.Y), new Vector2(clampedW, h)));
            rightCursor -= gap;
        }

        float tabsMaxX = MathF.Max(barRect.Min.X, rightCursor);
        tabStrip.ArrangeTree(new UIRect(barRect.Min, new Vector2(tabsMaxX, barRect.Max.Y)));
        top = MathF.Max(content.Min.Y, top - barH - 2.0f);

        var bodyRect = new UIRect(content.Min, new Vector2(content.Max.X, top));
        profilerScroll.ArrangeTree(bodyRect);
        contentScroll.ArrangeTree(bodyRect);
        consoleScroll.ArrangeTree(bodyRect);
    }

    public void UpdatePanel(float dt)
    {
        if (!logQueue.IsEmpty)
        {
            int trimmed = 0;
            var added = new List<HorizonLogEntry>();
            while (logQueue.TryDequeue(out HorizonLogEntry entry))
            {
                consoleEntries.Add(entry);
                added.Add(entry);
                if (consoleEntries.Count > MAX_CONSOLE_LINES)
                {
                    consoleEntries.RemoveAt(0);
                    trimmed++;
                }
            }

            if (activeTab == ToolsTab.Console && !consoleFullRebuildNeeded && trimmed == 0)
            {
                AppendConsoleEntries(added);
            }
            else
            {
                consoleFullRebuildNeeded = true;
            }
        }

        if (!Visible || !IsShownInHierarchy)
            return;

        if (Volatile.Read(ref pendingMetrics) is { } metrics)
        {
            pendingMetrics = null;
            ApplyMetrics(metrics);
        }

        if (Volatile.Read(ref pendingContent) is { } content)
        {
            pendingContent = null;
            ApplyContent(content);
        }

        if (activeTab == ToolsTab.Console && consoleFullRebuildNeeded)
        {
            consoleFullRebuildNeeded = false;
            RebuildConsole();
        }

        if (host.Bridge is not { IsConnected: true } bridge)
            return;

        if (activeTab is ToolsTab.Profiler or ToolsTab.Content)
        {
            pollTimer -= dt;
            if (pollTimer <= 0.0f)
            {
                pollTimer = activeTab == ToolsTab.Profiler ? METRICS_INTERVAL : CONTENT_INTERVAL;
                PollActiveTabAsync(bridge, activeTab);
            }
        }
    }

    public void ClearSessionState()
    {
        pendingMetrics = null;
        pendingContent = null;
        frameSparkline.Clear();
        frameSparkline.Visible = false;
        metricsEmptyLabel.Visible = true;
        renderLine.Visible = simLine.Visible = gpuLine.Visible = memoryLine.Visible = countsLine.Visible = scopesList.Visible = false;
        ClearChildren(contentBody);
        contentBody.Add(contentEmptyLabel);
        contentEmptyLabel.Visible = true;
    }

    public void OpenConsoleTab()
    {
        SelectTab(ToolsTab.Console);
        consoleScroll.ScrollToEnd();
    }

    private void SelectTab(ToolsTab tab)
    {
        activeTab = tab;
        tabStrip.Selected = (int)tab;

        profilerScroll.Visible = tab == ToolsTab.Profiler;
        contentScroll.Visible = tab == ToolsTab.Content;
        consoleScroll.Visible = tab == ToolsTab.Console;

        refreshContentBtn.Visible = tab == ToolsTab.Content;
        bool isConsole = tab == ToolsTab.Console;
        consoleSearchBox.Visible = isConsole;
        filterAllBtn.Visible = isConsole;
        filterWarnBtn.Visible = isConsole;
        filterErrorBtn.Visible = isConsole;
        consoleClearDivider.Visible = isConsole;
        clearConsoleBtn.Visible = isConsole;

        if (isConsole)
        {
            consoleFullRebuildNeeded = false;
            SetConsoleFilter(consoleFilter);
        }
        else
        {
            pollTimer = 0.0f;
        }
    }

    private void SetConsoleFilter(ConsoleFilter filter)
    {
        consoleFilter = filter;
        filterAllBtn.Selected = filter == ConsoleFilter.All;
        filterWarnBtn.Selected = filter == ConsoleFilter.Warn;
        filterErrorBtn.Selected = filter == ConsoleFilter.Error;
        RebuildConsole();
    }

    private void ClearConsole()
    {
        while (logQueue.TryDequeue(out _)) { }
        consoleEntries.Clear();
        consoleFullRebuildNeeded = false;
        RebuildConsole();
    }

    private void OnHostLogAdded(HorizonLogEntry entry)
    {
        logQueue.Enqueue(entry);
        if (Visible && activeTab == ToolsTab.Console)
            wakeUi();
    }

    private void PollActiveTabAsync(HorizonBridgeServer bridge, ToolsTab tab)
    {
        if (Interlocked.CompareExchange(ref requestInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (tab == ToolsTab.Profiler)
                {
                    HorizonMetricsSnapshot metrics = await bridge.RequestMetricsAsync().ConfigureAwait(false);
                    Volatile.Write(ref pendingMetrics, metrics);
                }
                else if (tab == ToolsTab.Content)
                {
                    HorizonContentSnapshot content = await bridge.RequestContentAsync().ConfigureAwait(false);
                    Volatile.Write(ref pendingContent, content);
                }
                wakeUi();
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref requestInFlight, 0);
            }
        });
    }

    private void ApplyMetrics(HorizonMetricsSnapshot m)
    {
        metricsEmptyLabel.Visible = false;
        frameSparkline.Visible = true;
        float frameMs = m.RenderFps > 0.1 ? (float)(1000.0 / m.RenderFps) : (float)Math.Max(m.RenderCpuMs, m.GpuFrameMs);
        frameSparkline.PushSample(frameMs, (float)m.GpuFrameMs);
        renderLine.Visible = simLine.Visible = gpuLine.Visible = memoryLine.Visible = countsLine.Visible = true;

        renderLine.Text = $"Render {m.RenderFps:F1} FPS ({m.RenderCpuMs:F2} ms CPU)";
        simLine.Text = $"Sim {m.SimRate:F1}/{m.SimTargetRate:F0} Hz ({m.SimCpuMs:F2} ms · Logic {m.LogicCpuMs:F2} ms · Physics {m.PhysicsCpuMs:F2} ms)";
        gpuLine.Text = $"GPU {m.GpuFrameMs:F2} ms · {m.DrawCalls} draws · {m.Instances} inst · {m.Dispatches} disp";
        double gpuMb = m.MemoryInUseBytes / (1024.0 * 1024.0);
        double gcMb = m.GcHeapBytes / (1024.0 * 1024.0);
        memoryLine.Text = $"GPU Mem {gpuMb:F1} MB ({m.MemoryBlocks} blocks) · GC {gcMb:F1} MB";
        countsLine.Text = $"Textures {m.Textures} · Targets {m.RenderTargets} · Shaders {m.Shaders} · Buffers {m.Buffers} · Pipelines {m.Pipelines}";

        ClearChildren(scopesList);
        scopesList.Visible = m.GpuScopes.Count > 0;
        if (m.GpuScopes.Count > 0)
        {
            scopesList.Add(new Label
            {
                Fill = UIFill.Horizontal,
                Align = Origin.Left,
                TextScale = 0.12f,
                Bold = true,
                Text = said("horizon.gpu_passes"),
                Size = new Vector2(0.0f, 18.0f)
            });

            double maxScopeMs = Math.Max(0.1, m.GpuFrameMs);
            for (int i = 0; i < m.GpuScopes.Count; i++)
                maxScopeMs = Math.Max(maxScopeMs, m.GpuScopes[i].Ms);

            for (int i = 0; i < m.GpuScopes.Count; i++)
            {
                HorizonGpuScopeMetric scope = m.GpuScopes[i];
                string indent = new(' ', Math.Clamp(scope.Depth, 0, 8) * 2);
                float ratio = (float)Math.Clamp(scope.Ms / maxScopeMs, 0.0, 1.0);
                scopesList.Add(new GpuScopeBar($"{indent}{scope.Name}: {scope.Ms:F3} ms", ratio)
                {
                    Fill = UIFill.Horizontal,
                    Size = new Vector2(0.0f, 18.0f)
                });
            }
        }
    }

    private void ApplyContent(HorizonContentSnapshot content)
    {
        ClearChildren(contentBody);
        int total = content.Textures.Count + content.RenderTargets.Count + content.Shaders.Count + content.Buffers.Count;
        if (total == 0)
        {
            contentBody.Add(contentEmptyLabel);
            contentEmptyLabel.Visible = true;
            return;
        }
        contentEmptyLabel.Visible = false;

        for (int i = 0; i < content.Textures.Count; i++)
        {
            HorizonContentTexture tex = content.Textures[i];
            AddContentRow(
                tex.Id,
                string.IsNullOrEmpty(tex.Name) ? $"Texture #{tex.Id}" : tex.Name,
                "Texture",
                $"{tex.Width}×{tex.Height} · {tex.Format} · {(tex.Valid ? "valid" : "invalid")}");
        }

        for (int i = 0; i < content.RenderTargets.Count; i++)
        {
            HorizonContentRenderTarget rt = content.RenderTargets[i];
            AddContentRow(
                rt.Id,
                string.IsNullOrEmpty(rt.Name) ? $"RenderTarget #{rt.Id}" : rt.Name,
                "RenderTarget",
                $"{rt.Width}×{rt.Height} · {rt.Format} · {rt.Attachments} att");
        }

        for (int i = 0; i < content.Shaders.Count; i++)
        {
            HorizonContentShader sh = content.Shaders[i];
            AddContentRow(
                sh.Id,
                string.IsNullOrEmpty(sh.Name) ? $"Shader #{sh.Id}" : sh.Name,
                "Shader",
                $"gen {sh.Generation} · {(sh.IsCompute ? "compute" : "graphics")} · {(sh.Valid ? "valid" : "error")}");
        }

        for (int i = 0; i < content.Buffers.Count; i++)
        {
            HorizonContentBuffer buf = content.Buffers[i];
            AddContentRow(
                buf.Id,
                string.IsNullOrEmpty(buf.Name) ? $"Buffer #{buf.Id}" : buf.Name,
                "Buffer",
                $"{buf.Usage} · {buf.SizeBytes}/{buf.CapacityBytes} B");
        }
    }

    private void AddContentRow(long id, string name, string kind, string detail)
    {
        contentBody.Add(new Button($"{kind}: {name}   [{detail}]")
        {
            Style = "button_flat",
            Animated = false,
            Align = Origin.Left,
            LabelScale = 0.12f,
            Fill = UIFill.Horizontal,
            Size = new Vector2(0.0f, 22.0f),
            OnPressed = () => ResourceSelected?.Invoke(id, name, kind)
        });
    }

    protected override void OnSkinChanged(UISkin skin)
    {
        base.OnSkinChanged(skin);
        RefreshConsoleTheme(skin);
    }

    internal StackPanel ConsoleBody => consoleBody;

    internal void AddConsoleEntriesForTests(IEnumerable<HorizonLogEntry> entries)
    {
        var added = new List<HorizonLogEntry>();
        foreach (HorizonLogEntry entry in entries)
        {
            consoleEntries.Add(entry);
            added.Add(entry);
        }
        if (added.Count > 0)
            AppendConsoleEntries(added);
    }

    internal void RefreshConsoleTheme(UISkin skin)
    {
        activeSkin = skin;
        for (int i = 0; i < consoleRows.Count; i++)
            ApplyConsoleRowStyle(consoleRows[i].Entry, consoleRows[i].Row, skin, consoleRows[i].Count);
        wakeUi();
    }

    private void AppendConsoleEntries(List<HorizonLogEntry> entries)
    {
        bool addedAny = false;
        for (int i = 0; i < entries.Count; i++)
        {
            HorizonLogEntry entry = entries[i];
            if (consoleRows.Count > 0)
            {
                var last = consoleRows[^1];
                if (string.Equals(last.Entry.Level, entry.Level, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(last.Entry.Message, entry.Message, StringComparison.Ordinal))
                {
                    int nextCount = last.Count + 1;
                    consoleRows[^1] = (entry, last.Row, nextCount);
                    ApplyConsoleRowStyle(entry, last.Row, activeSkin ?? Module?.Compositor.Skin, nextCount);
                    addedAny = true;
                    continue;
                }
            }

            if (TryBuildConsoleLabel(entry, count: 1) is { } row)
            {
                if (consoleEmptyLabel.Parent is not null)
                    consoleBody.Remove(consoleEmptyLabel);
                consoleBody.Add(row);
                consoleRows.Add((entry, row, 1));
                addedAny = true;
            }
        }
        if (addedAny)
            wakeUi();
    }

    private void RebuildConsole()
    {
        ClearChildren(consoleBody);
        consoleRows.Clear();
        int shown = 0;
        for (int i = 0; i < consoleEntries.Count; i++)
        {
            HorizonLogEntry entry = consoleEntries[i];
            if (consoleRows.Count > 0)
            {
                var last = consoleRows[^1];
                if (string.Equals(last.Entry.Level, entry.Level, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(last.Entry.Message, entry.Message, StringComparison.Ordinal))
                {
                    int nextCount = last.Count + 1;
                    consoleRows[^1] = (entry, last.Row, nextCount);
                    ApplyConsoleRowStyle(entry, last.Row, activeSkin ?? Module?.Compositor.Skin, nextCount);
                    continue;
                }
            }

            if (TryBuildConsoleLabel(entry, count: 1) is { } row)
            {
                consoleBody.Add(row);
                consoleRows.Add((entry, row, 1));
                shown++;
            }
        }
        if (shown == 0)
        {
            consoleEmptyLabel.Text = consoleEntries.Count > 0
                ? "No matching log entries."
                : "No log entries yet.";
            consoleBody.Add(consoleEmptyLabel);
        }
    }

    private Label? TryBuildConsoleLabel(HorizonLogEntry entry, int count = 1)
    {
        bool isSep = entry.Level.Equals("separator", StringComparison.OrdinalIgnoreCase);
        bool isErr = entry.Level.Equals("error", StringComparison.OrdinalIgnoreCase);
        bool isWarn = entry.Level.Equals("warn", StringComparison.OrdinalIgnoreCase)
            || entry.Level.Equals("warning", StringComparison.OrdinalIgnoreCase);

        if (isSep && (consoleFilter != ConsoleFilter.All || consoleSearch.Length > 0))
            return null;
        if (consoleFilter == ConsoleFilter.Error && !isErr)
            return null;
        if (consoleFilter == ConsoleFilter.Warn && !isErr && !isWarn)
            return null;
        if (consoleSearch.Length > 0
            && !entry.Message.Contains(consoleSearch, StringComparison.OrdinalIgnoreCase)
            && !entry.Level.Contains(consoleSearch, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? fileTarget = TryExtractFileReference(entry.Message);
        Label row = fileTarget is not null && onOpenFile is not null
            ? new ClickableLogLabel(() => onOpenFile(fileTarget))
            {
                Fill = UIFill.Horizontal,
                Align = Origin.Left,
                TextScale = 0.12f,
                Tooltip = $"Click to open {Path.GetFileName(fileTarget)}",
                Size = new Vector2(0.0f, 17.0f)
            }
            : new Label
            {
                Fill = UIFill.Horizontal,
                Align = Origin.Left,
                TextScale = 0.12f,
                Size = new Vector2(0.0f, 17.0f)
            };
        ApplyConsoleRowStyle(entry, row, activeSkin ?? Module?.Compositor.Skin, count);
        return row;
    }

    internal static string? TryExtractFileReference(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        // Match C:\...\File.cs:line or /.../File.cs(line,col)
        var m = System.Text.RegularExpressions.Regex.Match(
            message,
            @"(?<path>(?:[A-Za-z]:\\|/)[^\s:*?""<>|()]+?\.(?:cs|hor|slang|json))(?::\d+|\(\d+,\d+\))?");
        if (m.Success)
        {
            string candidate = m.Groups["path"].Value;
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private sealed class ClickableLogLabel(Action onClick) : Label
    {
        protected override bool HitTestVisible => true;
        protected override void OnPointerDown(Vector2 point) => onClick();
    }

    private void ApplyConsoleRowStyle(HorizonLogEntry entry, Label label, UISkin? skin, int count = 1)
    {
        bool isSep = entry.Level.Equals("separator", StringComparison.OrdinalIgnoreCase);
        bool isErr = entry.Level.Equals("error", StringComparison.OrdinalIgnoreCase);
        bool isWarn = entry.Level.Equals("warn", StringComparison.OrdinalIgnoreCase)
            || entry.Level.Equals("warning", StringComparison.OrdinalIgnoreCase);

        string stamp = entry.Timestamp.ToString("HH:mm:ss");
        string countSuffix = count > 1 ? $" [x{count}]" : string.Empty;
        label.Color = null;
        label.Dim = false;

        if (isSep)
        {
            label.Text = $"[{stamp}] {entry.Message}";
            label.InkRole = UIInkRole.Info;
            if (skin is not null)
                label.Color = skin.Tokens.ResolveInk(UIInkRole.Info) with { W = 0.80f };
        }
        else if (isErr || isWarn)
        {
            Vector4 badgeColor = skin is not null
                ? skin.Tokens.ResolveInk(isErr ? UIInkRole.Danger : UIInkRole.Warning)
                : (isErr ? new Vector4(1.0f, 0.48f, 0.50f, 1.0f) : new Vector4(1.0f, 0.80f, 0.34f, 1.0f));
            Vector4 textColor = skin is not null
                ? skin.Tokens.ResolveInk(UIInkRole.Primary)
                : new Vector4(0.92f, 0.94f, 0.97f, 1.0f);
            Vector4 stampColor = skin is not null
                ? skin.Tokens.ResolveInk(UIInkRole.Muted)
                : new Vector4(0.70f, 0.73f, 0.78f, 1.0f);
            label.InkRole = UIInkRole.Default;
            label.Text = $"[color:{HexColour(stampColor)}][{stamp}][/color] [color:{HexColour(badgeColor)}][{entry.Level}]{UIRichText.Literal(countSuffix)}[/color] [color:{HexColour(textColor)}]{UIRichText.Literal(entry.Message)}[/color]";
        }
        else
        {
            label.InkRole = UIInkRole.Primary;
            label.Text = $"[{stamp}] [{entry.Level}]{countSuffix} {entry.Message}";
        }
    }

    private static string HexColour(Vector4 c) => UIPalette.ToHex(c);

    public void Unhook() => host.LogAdded -= OnHostLogAdded;

    private static void ClearChildren(UIComponent container)
    {
        while (container.Children.Count > 0)
            container.Remove(container.Children[^1]);
    }

    private sealed class FrameTimeSparkline : UIComponent
    {
        private const int CAPACITY = 120;
        private readonly float[] samples = new float[CAPACITY];
        private int count;
        private int cursor;

        public void Clear()
        {
            Array.Clear(samples);
            count = 0;
            cursor = 0;
        }

        public void PushSample(float frameMs, float gpuMs)
        {
            float ms = MathF.Max(0.1f, frameMs > 0.0f ? frameMs : gpuMs);
            samples[cursor] = ms;
            cursor = (cursor + 1) % CAPACITY;
            if (count < CAPACITY) count++;
        }

        protected override Vector2 Measure(UISkin skin) => new(200.0f, 44.0f);

        protected override void Paint(UIDrawList list)
        {
            UISkin skin = list.Skin;
            UIRect r = Bounds;
            if (r.Width <= 4.0f || r.Height <= 4.0f) return;

            var bg = skin.Tokens.ResolveSurface(UISurfaceRole.Field);
            list.RoundRect(r, 4.0f, bg.Fill);
            list.RoundOutline(r, 4.0f, 1.0f, bg.Border);

            const float maxMs = 40.0f;
            float y16 = r.Min.Y + Math.Clamp(16.67f / maxMs, 0.0f, 1.0f) * (r.Height - 4.0f) + 2.0f;
            float y33 = r.Min.Y + Math.Clamp(33.33f / maxMs, 0.0f, 1.0f) * (r.Height - 4.0f) + 2.0f;
            Vector4 lineCol = skin.Tokens.ResolveInk(UIInkRole.Muted) with { W = 0.25f };
            list.Rect(new UIRect(new Vector2(r.Min.X + 2.0f, y16), new Vector2(r.Max.X - 2.0f, y16 + 1.0f)), lineCol);
            list.Rect(new UIRect(new Vector2(r.Min.X + 2.0f, y33), new Vector2(r.Max.X - 2.0f, y33 + 1.0f)), lineCol);

            if (count == 0) return;

            float innerW = r.Width - 4.0f;
            float innerH = r.Height - 4.0f;
            float barW = MathF.Max(1.5f, innerW / CAPACITY);
            int start = (cursor - count + CAPACITY) % CAPACITY;

            Vector4 okCol = skin.Tokens.ResolveInk(UIInkRole.Success);
            Vector4 warnCol = skin.Tokens.ResolveInk(UIInkRole.Warning);
            Vector4 badCol = skin.Tokens.ResolveInk(UIInkRole.Danger);

            for (int i = 0; i < count; i++)
            {
                float ms = samples[(start + i) % CAPACITY];
                float h = Math.Clamp(ms / maxMs, 0.04f, 1.0f) * innerH;
                float x = r.Min.X + 2.0f + (CAPACITY - count + i) * barW;
                Vector4 col = ms <= 18.0f ? okCol : ms <= 34.0f ? warnCol : badCol;
                list.Rect(new UIRect(new Vector2(x, r.Min.Y + 2.0f), new Vector2(MathF.Min(r.Max.X - 2.0f, x + MathF.Max(1.0f, barW - 0.5f)), r.Min.Y + 2.0f + h)), col);
            }
        }
    }

    private sealed class GpuScopeBar : UIComponent
    {
        private readonly string text;
        private readonly float ratio;

        public GpuScopeBar(string text, float ratio)
        {
            this.text = text;
            this.ratio = Math.Clamp(ratio, 0.0f, 1.0f);
        }

        protected override Vector2 Measure(UISkin skin) => new(160.0f, 18.0f);

        protected override void Paint(UIDrawList list)
        {
            UISkin skin = list.Skin;
            UIRect r = Bounds;
            if (r.Width <= 4.0f || r.Height <= 4.0f) return;

            var accent = skin.Tokens.ResolveTone(UITone.Info, tinted: true);
            float fillW = r.Width * ratio;
            if (fillW > 1.0f)
                list.RoundRect(new UIRect(r.Min, new Vector2(r.Min.X + fillW, r.Max.Y)), 2.0f, accent.Fill with { W = 0.35f });

            Vector4 ink = skin.Tokens.ResolveInk(UIInkRole.Secondary);
            list.Text(text, new Vector2(r.Min.X + 4.0f, r.Center.Y - 6.0f), 0.115f, ink);
        }
    }
}
