using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

using Hex.Core;
using Hex.Core.Modules;
using Hex.Core.Projects;

using Horizon.Engine.Bridge;
using Horizon.Graphics;
using Horizon.Input;
using Horizon.UI.Components;

namespace Hex.Dawn;

/// <summary>
/// Coordinates the optional <see cref="HexModuleId.Horizon"/> engine preview workflow inside <see cref="DawnScene"/>:
/// detects runnable Horizon game projects, hosts <see cref="HorizonSessionHost"/> and <see cref="HorizonViewportView"/>,
/// wires <see cref="HexDebugging"/> attach/launch hooks, and exposes <see cref="Host"/>/<see cref="Bridge"/> for Phase 3 &amp; 4.
/// </summary>
internal sealed partial class HorizonPreviewController : IHorizonPreviewService
{
    private readonly DawnContext context;
    private readonly HexDebugging debugger;
    private readonly HorizonSessionHost host;
    private readonly HorizonAssetReloader reloader;
    private readonly HorizonViewportView viewport;
    private readonly Func<IReadOnlyList<string>> workspaceProjects;
    private readonly Action applyView;
    private readonly Action? onShowGizmosChanged;
    private readonly Func<UIModule, UIRect, System.Numerics.Vector4>? mcpBox;
    private readonly Func<Task<ImagePixels>>? captureWindowPixels;
    private readonly ConcurrentQueue<HorizonLogEntry> logQueue = new();
    private readonly ConcurrentQueue<(string Text, bool Error)> noticeQueue = new();
    private readonly ConcurrentQueue<(string Path, DotnetHotReloadOutcome Outcome)> csharpOutcomeQueue = new();
    private readonly ConcurrentQueue<HorizonHotReloadAppliedEvent> appliedEventQueue = new();
    private readonly ConcurrentQueue<HorizonStateRestoredResult> restoredStateQueue = new();
    private readonly Lock queuedCSharpLock = new();
    private readonly List<(string Path, string? UnsavedText)> queuedCSharpEdits = [];
    private readonly Dictionary<string, long> recentCSharpSaveTicks = new(Horizon.Core.Platform.PlatformPaths.Comparer);
    private readonly Dictionary<string, long> pendingDiskCSharpByPath = new(Horizon.Core.Platform.PlatformPaths.Comparer);
    private readonly Action<HexDocument> savedHandler;
    private readonly Action<IReadOnlyList<(string Path, LanguageServerFileChange Change)>> filesChangedHandler;
    private readonly Action debuggerResumedHandler;
    private readonly Dictionary<string, (DateTime LastWriteUtc, bool IsHorizon)> projectDetectCache = new(Horizon.Core.Platform.PlatformPaths.Comparer);
    private readonly Lock projectCacheLock = new();

    private HorizonGameProject? selectedProject;
    private string? lastEditedCSharpPath;
    private bool lastLaunchWasDebug;
    private HorizonSessionState lastNotifiedState = HorizonSessionState.Stopped;
    private HorizonSceneSavedResult? pendingSceneSaved;
    private volatile bool chromeDirty;
    private readonly HorizonPreviewTabState tabState = new();
    private bool? cachedHasWorkspaceHorizonProject;
    private bool syncingShowGizmos;
    private int rudeEditRestarting;
    private bool disposed;

    public HorizonSessionHost Host => host;
    public HorizonBridgeServer? Bridge => host.Bridge;
    public HorizonAssetReloader Reloader => reloader;
    public HorizonViewportView Viewport => viewport;
    public bool IsTabOpen => tabState.IsTabOpen;
    public bool IsPreviewShown => tabState.IsPreviewShown;
    public bool IsSessionActive => host.State is HorizonSessionState.Building or HorizonSessionState.Starting or HorizonSessionState.Running or HorizonSessionState.Paused;
    public bool HasWorkspaceHorizonProject
    {
        get
        {
            if (selectedProject is not null)
                return true;
            if (cachedHasWorkspaceHorizonProject is { } cached)
                return cached;

            bool found = FindGameProjects().Count > 0;
            cachedHasWorkspaceHorizonProject = found;
            return found;
        }
    }

    public HorizonPreviewController(
        DawnContext context,
        StackPanel centerContainer,
        int insertIndex,
        HexDebugging debugger,
        Func<IReadOnlyList<string>> workspaceProjects,
        Action requestExclusive,
        Action applyView,
        Action? onShowGizmosChanged = null,
        Func<UIModule, UIRect, System.Numerics.Vector4>? mcpBox = null,
        Func<Task<ImagePixels>>? captureWindowPixels = null,
        IDawnExternalDockHost? externalDockHost = null)
    {
        this.context = context;
        this.debugger = debugger;
        this.workspaceProjects = workspaceProjects;
        this.applyView = applyView;
        this.onShowGizmosChanged = onShowGizmosChanged;
        this.mcpBox = mcpBox;
        this.captureWindowPixels = captureWindowPixels;

        host = new HorizonSessionHost
        {
            Woken = () =>
            {
                context.Wake();
                context.Redraw();
            },
            StartWithDebuggerHandler = (projectPath, _, extraEnv) =>
            {
                debugger.StartDebugging(projectPath, run: null, runFolder: null, extraEnvironment: extraEnv);
                return debugger.Debugging;
            },
            AttachDebuggerHandler = (pid, label, onDone) =>
            {
                debugger.RequestAttachToProcessId(pid, label, terminateOnStop: false, onDone: onDone);
                return true;
            },
            AroundHotReloadApplyHandler = debugger.RunWithTemporaryDetachAsync
        };

        host.StateChanged += OnHostStateChanged;
        host.LogAdded += OnHostLogAdded;
        host.StateRestored += HandleStateRestored;
        HexModules.RegisterHost(host);
        if (HexModules.IsEnabled(HexModuleId.Horizon))
            host.Activate();

        reloader = new HorizonAssetReloader(context, host);
        savedHandler = OnDocumentSaved;
        filesChangedHandler = OnWorkspaceFilesChanged;
        debuggerResumedHandler = FlushQueuedCSharpEditsOnResume;
        context.Documents.Saved += savedHandler;
        context.Workspace.FilesChanged += filesChangedHandler;
        debugger.Resumed += debuggerResumedHandler;
        debugger.HotReloadDetachChanged += OnDebuggerHotReloadDetached;
        context.Documents.AddDiagnostics(reloader.DiagnosticsForDocument);
        context.Panels.AddProblems(() => reloader.ProblemsElsewhere(context.Documents.All));

        viewport = new HorizonViewportView(
            host,
            key => context.Strings.Said(key),
            context.Wake,
            context.Redraw,
            requestExclusive,
            () => PlayInPreview(debug: lastLaunchWasDebug),
            PopOutStandalone,
            () => HotReloadAssets(),
            SaveSceneToHor,
            (menu, _) => context.Windows.Menu(menu),
            context.Settings.Values.Get(HorizonModule.ShowGizmos),
            () => HotReloadCSharp(),
            dockLayoutPath: !context.Options.SelfTest ? HorizonViewportView.DefaultDockLayoutPath : null,
            loadSavedDockLayout: !context.Options.SelfTest && !context.Options.Fresh,
            externalDockHost: externalDockHost,
            workspaceRootProvider: () => context.Workspace.Folders.Count > 0 ? context.Workspace.Folders[0] : null,
            onOpenFile: path => context.Documents.Open(path),
            notifyStatus: msg => context.Notices.Say(msg))
        {
            OverlayUpdated = res =>
            {
                if (!res.Ok && res.Error is { Length: > 0 } err)
                    noticeQueue.Enqueue((err, true));
                else if (res.Message is { Length: > 0 } msg)
                    noticeQueue.Enqueue((msg, false));
                context.Wake();
            },
            InspectorError = err =>
            {
                noticeQueue.Enqueue((err, true));
                context.Wake();
            },
            GizmoModeChanged = mode =>
            {
                if (syncingShowGizmos)
                    return;
                context.Settings.Values.TryApply(
                    HorizonModule.ShowGizmos.Key,
                    Horizon.HIDL.Runtime.Values.Bool(mode != HorizonGizmoMode.Off));
                this.onShowGizmosChanged?.Invoke();
            }
        };

        if (insertIndex >= 0 && insertIndex <= centerContainer.Children.Count)
            centerContainer.Insert(insertIndex, viewport);
        else
            centerContainer.Add(viewport);
    }

    internal void ForwardRawInput(in InputEvent ev)
    {
        if (!disposed)
            viewport.EnqueueRawPlatformInput(in ev);
    }

    /// <summary>Detects runnable Horizon game projects across open workspace folders.</summary>
    public List<HorizonGameProject> FindGameProjects() =>
        HorizonProjectDetector.FindInWorkspace(
            context.Workspace.Folders,
            workspaceProjects(),
            context.Documents.Current.Path);

    /// <summary>Cached check whether <paramref name="projectPath"/> is a runnable Horizon game project.</summary>
    public bool IsHorizonGameProject(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !File.Exists(projectPath))
            return false;

        string full;
        DateTime mtime;
        try
        {
            full = Path.GetFullPath(projectPath);
            mtime = File.GetLastWriteTimeUtc(full);
        }
        catch
        {
            return false;
        }

        lock (projectCacheLock)
        {
            if (projectDetectCache.TryGetValue(full, out var entry) && entry.LastWriteUtc == mtime)
                return entry.IsHorizon;
        }

        bool isHorizon = HorizonProjectDetector.IsHorizonGameProject(full);
        lock (projectCacheLock)
            projectDetectCache[full] = (mtime, isHorizon);
        return isHorizon;
    }

    /// <summary>Opens the persistent Game Preview tab, optionally activating it in the center host.</summary>
    public void OpenPreviewTab(bool activate = true)
    {
        if (disposed)
            return;

        if (activate)
        {
            var transition = tabState.Open(activate: true);
            if (transition.PreviewChanged)
                ApplyPreviewShownState(true);
            else if (transition.TabChanged)
                applyView();
        }
        else if (tabState.Open(activate: false).TabChanged)
        {
            applyView();
        }
        context.Redraw();
    }

    /// <summary>Stops any active preview session and closes the persistent Game Preview tab.</summary>
    public void ClosePreviewTab()
    {
        if (disposed)
            return;

        if (IsSessionActive)
            StopPreview();

        var transition = tabState.Close();
        if (!transition.TabChanged && !transition.PreviewChanged)
            return;

        viewport.Visible = false;
        applyView();
        context.Redraw();
    }

    /// <summary>Opens or closes the docked Game Preview viewport in the center editor area (tab stays open until explicitly closed).</summary>
    public void ShowPreview(bool show = true)
    {
        if (disposed)
            return;
        if (!tabState.SetPreviewShown(show).PreviewChanged)
            return;

        ApplyPreviewShownState(show);
        context.Redraw();
    }

    private void ApplyPreviewShownState(bool show)
    {
        viewport.Visible = show;
        viewport.RefreshChrome();
        applyView();
        if (show)
        {
            if (viewport.GizmoMode == HorizonGizmoMode.Off)
            {
                viewport.Surface.Focus();
                host.SetViewportFocus(true);
            }
            else
            {
                if (viewport.Surface.IsFocused)
                    viewport.Surface.Unfocus();
                host.SetViewportFocus(false);
            }
            viewport.RefreshChrome();
        }
    }

    public void TogglePreview() => ShowPreview(!tabState.IsPreviewShown);

    /// <summary>Builds and launches a Horizon game project inside the embedded preview viewport.</summary>
    public void PlayInPreview(bool debug = false, string? projectPath = null)
    {
        if (disposed)
            return;

        lastLaunchWasDebug = debug;
        tabState.Open(activate: false);

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            List<HorizonGameProject> all = FindGameProjects();
            HorizonGameProject? exact = all.FirstOrDefault(p => Horizon.Core.Platform.PlatformPaths.Same(p.ProjectPath, projectPath));
            if (exact is null && HorizonProjectDetector.TryInspect(projectPath, out HorizonGameProject? inspected))
                exact = inspected;

            if (exact is not null)
            {
                LaunchProject(exact, debug);
                return;
            }
        }

        List<HorizonGameProject> projects = FindGameProjects();
        if (projects.Count == 0)
        {
            context.Notices.Say(context.Strings.Said("horizon.no_project"), error: true);
            ShowPreview(true);
            return;
        }

        if (projects.Count == 1 || (selectedProject is not null && projects.Any(p => p.ProjectPath == selectedProject.ProjectPath)))
        {
            HorizonGameProject chosen = selectedProject is not null
                ? projects.FirstOrDefault(p => p.ProjectPath == selectedProject.ProjectPath) ?? projects[0]
                : projects[0];
            LaunchProject(chosen, debug);
            return;
        }

        context.Windows.Choose(
            context.Strings.Said("horizon.title"),
            context.Strings.Said("horizon.empty_help"),
            [.. projects.Select(project => (context.Workspace.Relative(project.ProjectPath), (Action)(() => LaunchProject(project, debug))))]);
    }

    public void StopPreview()
    {
        ClearQueuedCSharpEdits();
        lock (queuedCSharpLock)
            pendingDiskCSharpByPath.Clear();
        host.Stop();
        viewport.ClearTextureOnSessionEnd();
        applyView();
    }

    public void TogglePause() => host.TogglePause();

    public void StepFrame() => host.StepFrame();

    public void ToggleMute() => host.SetMuted(!host.Muted);

    public void ToggleDebugOverlay(string overlay)
    {
        _ = Task.Run(async () =>
        {
            HorizonDebugOverlayResult result = await host.SetDebugOverlayAsync(overlay).ConfigureAwait(false);
            if (!result.Ok && result.Error is { Length: > 0 } err)
            {
                logQueue.Enqueue(new HorizonLogEntry("warn", err, DateTimeOffset.Now));
                context.Wake();
            }
            else
            {
                chromeDirty = true;
                context.Wake();
                context.Redraw();
            }
        });
    }

    public void AttachDebugger()
    {
        if (!host.AttachDebugger())
            context.Notices.Say(context.Strings.Said("debugging.attach_none"), error: true);
    }

    public void HotReloadCSharp()
    {
        if (host.HotReload is not { } hr)
        {
            reloader.TriggerManualReload(context.Documents.Current.Path);
            return;
        }

        if (!HorizonAssetReloader.IsHotReloadEnabled(reloader.CurrentPolicy))
        {
            context.Notices.Say(context.Strings.Said("horizon.reload_disabled"));
            return;
        }

        if (TryResolveCSharpHotReloadTarget(hr, out string? targetPath, out string? unsavedText) && targetPath is not null)
        {
            lastEditedCSharpPath = targetPath;
            if (debugger.DebugStopped)
            {
                QueueCSharpHotReload(targetPath, unsavedText);
                return;
            }
            _ = ApplyCSharpHotReloadAsync(hr, targetPath, unsavedText);
            return;
        }

        context.Notices.Say(context.Strings.Said("debugging.hot_reload_noop"));
    }

    public void HotReloadAssets()
    {
        HexDocument current = context.Documents.Current;
        if (current.Path is { Length: > 0 } currentPath
            && currentPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            && host.HotReload is { } hr
            && hr.OwnsSourceFile(currentPath))
        {
            HotReloadCSharp();
            return;
        }

        if (HorizonAssetReloader.IsReloadableAsset(current.Path))
        {
            reloader.TriggerManualReload(current.Path);
            return;
        }

        if (host.HotReload is { } activeHr && TryResolveCSharpHotReloadTarget(activeHr, out _, out _))
        {
            HotReloadCSharp();
            return;
        }

        reloader.TriggerManualReload(current.Path);
    }

    private bool TryResolveCSharpHotReloadTarget(DotnetHotReloadSession hr, out string? path, out string? unsavedText)
    {
        HexDocument current = context.Documents.Current;
        if (current.Path is { Length: > 0 } currentPath && hr.OwnsSourceFile(currentPath))
        {
            path = currentPath;
            unsavedText = current.Modified ? current.Editor.Document.Text : null;
            return true;
        }

        // Prefer open modified C# documents owned by this project (e.g. when the user switched to Game Preview).
        HexDocument? bestOpen = null;
        DateTime bestOpenStamp = DateTime.MinValue;
        foreach (HexDocument doc in context.Documents.All)
        {
            if (doc.Path is not { Length: > 0 } docPath || !hr.OwnsSourceFile(docPath))
                continue;
            if (doc.Modified)
            {
                path = docPath;
                unsavedText = doc.Editor.Document.Text;
                return true;
            }
            DateTime stamp = DateTime.MinValue;
            try { stamp = File.GetLastWriteTimeUtc(docPath); } catch { }
            if (bestOpen is null || stamp > bestOpenStamp)
            {
                bestOpen = doc;
                bestOpenStamp = stamp;
            }
        }
        if (bestOpen?.Path is { Length: > 0 } openPath)
        {
            path = openPath;
            unsavedText = null;
            return true;
        }

        if (lastEditedCSharpPath is { Length: > 0 } lastPath && File.Exists(lastPath) && hr.OwnsSourceFile(lastPath))
        {
            path = lastPath;
            unsavedText = null;
            return true;
        }

        IReadOnlyList<string> dirs = hr.ProjectDirectories;
        if (dirs.Count > 0)
        {
            string? newestDisk = null;
            DateTime newestDiskStamp = DateTime.MinValue;
            try
            {
                for (int i = 0; i < dirs.Count; i++)
                {
                    string projDir = dirs[i];
                    if (string.IsNullOrEmpty(projDir) || !Directory.Exists(projDir))
                        continue;

                    foreach (string candidate in Directory.EnumerateFiles(projDir, "*.cs", SearchOption.AllDirectories))
                    {
                        if (!hr.OwnsSourceFile(candidate))
                            continue;
                        DateTime stamp = File.GetLastWriteTimeUtc(candidate);
                        if (newestDisk is null || stamp > newestDiskStamp)
                        {
                            newestDisk = candidate;
                            newestDiskStamp = stamp;
                        }
                    }
                }
            }
            catch
            {
            }
            if (newestDisk is not null)
            {
                path = newestDisk;
                unsavedText = null;
                return true;
            }
        }

        path = null;
        unsavedText = null;
        return false;
    }

    internal void HandleExternalReloadResult(HorizonReloadResult result)
    {
        reloader.EnqueueResult(result);
    }

    private void OnDocumentSaved(HexDocument doc)
    {
        if (doc.Path is { Length: > 0 } path
            && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            && host.HotReload is { } hr
            && hr.OwnsSourceFile(path))
        {
            string full = Path.GetFullPath(path);
            lastEditedCSharpPath = full;
            lock (queuedCSharpLock)
            {
                recentCSharpSaveTicks[full] = Stopwatch.GetTimestamp();
                pendingDiskCSharpByPath.Remove(full);
            }
            if (!HorizonAssetReloader.ShouldAutoReload(reloader.CurrentPolicy))
                return;
            if (debugger.DebugStopped)
            {
                QueueCSharpHotReload(full, null);
                return;
            }
            _ = ApplyCSharpHotReloadAsync(hr, full, null);
            return;
        }

        reloader.OnDocumentSaved(doc.Path);
    }

    private void OnWorkspaceFilesChanged(IReadOnlyList<(string Path, LanguageServerFileChange Change)> changes)
    {
        reloader.OnWorkspaceFilesChanged(changes);

        for (int i = 0; i < changes.Count; i++)
        {
            if (changes[i].Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                lock (projectCacheLock)
                    projectDetectCache.Remove(changes[i].Path);
                cachedHasWorkspaceHorizonProject = null;
                break;
            }
        }

        if (disposed || changes.Count == 0 || !HorizonAssetReloader.ShouldAutoReload(reloader.CurrentPolicy))
            return;
        if (host.HotReload is not { } hr)
            return;

        long now = Stopwatch.GetTimestamp();
        long dedupWindow = (long)(400.0 * Stopwatch.Frequency / 1000.0);
        long dueAt = now + (long)(HorizonAssetReloader.DEBOUNCE_MS * Stopwatch.Frequency / 1000.0);
        bool queuedAny = false;
        bool queuedImmediateNotice = false;

        lock (queuedCSharpLock)
        {
            bool stoppedAtBreakpoint = debugger.DebugStopped;
            for (int i = 0; i < changes.Count; i++)
            {
                var (rawPath, change) = changes[i];
                if (change == LanguageServerFileChange.Deleted || !hr.OwnsSourceFile(rawPath))
                    continue;

                string full = Path.GetFullPath(rawPath);
                if (recentCSharpSaveTicks.TryGetValue(full, out long savedAt) && (now - savedAt) < dedupWindow)
                    continue;

                lastEditedCSharpPath = full;
                if (stoppedAtBreakpoint)
                {
                    recentCSharpSaveTicks[full] = now;
                    pendingDiskCSharpByPath.Remove(full);
                    AddOrUpdateQueuedCSharpEditLocked(full, null);
                    queuedImmediateNotice = true;
                    queuedAny = true;
                    continue;
                }

                pendingDiskCSharpByPath[full] = dueAt;
                queuedAny = true;
            }
        }

        if (queuedImmediateNotice)
            noticeQueue.Enqueue((context.Strings.Said("debugging.hot_reload_queued"), false));

        if (queuedAny)
            context.Wake();
    }

    private void AddOrUpdateQueuedCSharpEditLocked(string fullPath, string? unsavedText)
    {
        for (int i = 0; i < queuedCSharpEdits.Count; i++)
        {
            if (Horizon.Core.Platform.PlatformPaths.Same(queuedCSharpEdits[i].Path, fullPath))
            {
                queuedCSharpEdits[i] = (fullPath, unsavedText);
                return;
            }
        }
        queuedCSharpEdits.Add((fullPath, unsavedText));
    }

    private void QueueCSharpHotReload(string filePath, string? unsavedText)
    {
        string full = Path.GetFullPath(filePath);
        lock (queuedCSharpLock)
            AddOrUpdateQueuedCSharpEditLocked(full, unsavedText);

        context.Notices.Say(context.Strings.Said("debugging.hot_reload_queued"));
    }

    private void FlushQueuedCSharpEditsOnResume()
    {
        if (disposed || host.HotReload is not { } hr)
        {
            ClearQueuedCSharpEdits();
            return;
        }

        List<(string Path, string? UnsavedText)> batch;
        lock (queuedCSharpLock)
        {
            if (queuedCSharpEdits.Count == 0)
                return;
            batch = [.. queuedCSharpEdits];
            queuedCSharpEdits.Clear();
        }

        _ = ApplyQueuedCSharpEditsSequentialAsync(hr, batch);
    }

    private async Task ApplyQueuedCSharpEditsSequentialAsync(
        DotnetHotReloadSession hr,
        List<(string Path, string? UnsavedText)> batch)
    {
        for (int i = 0; i < batch.Count; i++)
        {
            var (path, text) = batch[i];
            await ApplyCSharpHotReloadAsync(hr, path, text).ConfigureAwait(false);
        }
    }

    private void ClearQueuedCSharpEdits()
    {
        lock (queuedCSharpLock)
            queuedCSharpEdits.Clear();
    }

    private async Task ApplyCSharpHotReloadAsync(DotnetHotReloadSession hr, string filePath, string? unsavedText)
    {
        DotnetHotReloadOutcome outcome = await hr.ApplyFileEditAsync(filePath, unsavedText).ConfigureAwait(false);
        csharpOutcomeQueue.Enqueue((filePath, outcome));
        context.Wake();
        context.Redraw();
    }

    private void HandleHotReloadApplied(HorizonHotReloadAppliedEvent ev)
    {
        appliedEventQueue.Enqueue(ev);
        context.Wake();
        context.Redraw();
    }

    private void HandleStateRestored(HorizonStateRestoredResult result)
    {
        restoredStateQueue.Enqueue(result);
        context.Wake();
    }

    public void ToggleHierarchy()
    {
        if (!tabState.IsPreviewShown && viewport.DockWorkspace.GetExternalZone(HorizonViewportView.PANE_HIERARCHY) is null)
            ShowPreview(true);
        viewport.ToggleHierarchy();
    }

    public void ToggleInspector()
    {
        if (!tabState.IsPreviewShown && viewport.DockWorkspace.GetExternalZone(HorizonViewportView.PANE_INSPECTOR) is null)
            ShowPreview(true);
        viewport.ToggleInspector();
    }

    public void ToggleTools()
    {
        if (!tabState.IsPreviewShown && viewport.DockWorkspace.GetExternalZone(HorizonViewportView.PANE_TOOLS) is null)
            ShowPreview(true);
        viewport.ToggleTools();
    }

    public void ResetDockLayout() => viewport.ResetDockLayout();

    public void SaveSceneToHor()
    {
        HorizonGameProject? project = selectedProject ?? host.ActiveProject;
        if (project is null || host.Bridge is not { IsConnected: true } bridge)
        {
            context.Notices.Say(context.Strings.Said("horizon.not_running"));
            return;
        }

        string sceneStem = !string.IsNullOrWhiteSpace(host.SceneName) ? host.SceneName : project.Name;
        foreach (char invalid in Path.GetInvalidFileNameChars())
            sceneStem = sceneStem.Replace(invalid, '_');
        string savePath = Path.Combine(project.WorkingDirectory, "Assets", "scenes", $"{sceneStem}.scene.hor");
        _ = SaveSceneHorInternalAsync(bridge, savePath);
    }

    private async Task SaveSceneHorInternalAsync(HorizonBridgeServer bridge, string savePath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
            HorizonSceneSavedResult result = await bridge.SaveSceneHorAsync(savePath).ConfigureAwait(false);
            Volatile.Write(ref pendingSceneSaved, result);
            context.Wake();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref pendingSceneSaved, new HorizonSceneSavedResult(false, savePath, 0, ex.Message));
            context.Wake();
        }
    }

    public void PopOutStandalone()
    {
        HorizonGameProject? project = selectedProject ?? FindGameProjects().FirstOrDefault();
        if (project is null)
        {
            context.Notices.Say(context.Strings.Said("horizon.no_project"), error: true);
            return;
        }

        host.Stop();
        viewport.ClearTextureOnSessionEnd();

        // Launch without HORIZON_EDITOR_BRIDGE so the game opens in its own native OS window.
        _ = Task.Run(() => LaunchStandaloneAsync(project));
    }

    /// <summary>Runs once per DawnScene tick while active.</summary>
    public void Update(float dt)
    {
        if (disposed)
            return;

        while (logQueue.TryDequeue(out HorizonLogEntry entry))
        {
            bool isError = entry.Level.Equals("error", StringComparison.OrdinalIgnoreCase);
            context.Notices.Note(entry.Message, isError);
        }

        while (noticeQueue.TryDequeue(out var notice))
            context.Notices.Say(notice.Text, error: notice.Error);

        while (csharpOutcomeQueue.TryDequeue(out var csEdit))
            ProcessCSharpOutcome(csEdit.Path, csEdit.Outcome);

        while (appliedEventQueue.TryDequeue(out _))
        {
            viewport.HierarchyPanel.RefreshNow();
        }

        while (restoredStateQueue.TryDequeue(out HorizonStateRestoredResult restored))
        {
            if (restored.Ok)
                context.Notices.Say(context.Strings.Said("horizon.state_restored", ("count", restored.RestoredCount.ToString())));
        }

        if (pendingRestoredLaunchProject is { } restartProj)
        {
            JsonObject? snap = pendingRestoredLaunchSnapshot;
            pendingRestoredLaunchProject = null;
            pendingRestoredLaunchSnapshot = null;
            LaunchProject(restartProj, debug: lastLaunchWasDebug, restoreSnapshot: snap);
        }

        if (Volatile.Read(ref pendingSceneSaved) is { } saved)
        {
            pendingSceneSaved = null;
            if (saved.Ok)
            {
                viewport.ClearSceneDirty();
                context.Notices.Say(context.Strings.Said("horizon.scene_saved", ("path", Path.GetFileName(saved.Path)), ("count", saved.EntityCount.ToString())));
            }
            else
            {
                context.Notices.Say(context.Strings.Said("horizon.scene_save_failed", ("why", saved.Error ?? "error")), error: true);
            }
        }

        if (!debugger.DebugStopped)
        {
            bool hasQueued;
            lock (queuedCSharpLock)
                hasQueued = queuedCSharpEdits.Count > 0;
            if (hasQueued)
                FlushQueuedCSharpEditsOnResume();
        }

        DrainPendingDiskCSharpHotReloads();

        if (chromeDirty)
        {
            chromeDirty = false;
            HorizonSessionState next = host.State;
            bool stateChanged = next != lastNotifiedState;
            if (next is HorizonSessionState.Stopped or HorizonSessionState.Crashed && stateChanged)
                viewport.ClearTextureOnSessionEnd(crashed: next == HorizonSessionState.Crashed);
            lastNotifiedState = next;
            viewport.RefreshChrome();
            if (stateChanged)
                applyView();
            context.Redraw();
        }

        if (tabState.IsPreviewShown)
            viewport.UpdateViewport(dt);
        else if (viewport.HasExternalDockedPanes)
            viewport.UpdateExternalPanels(dt);
        else
            viewport.DrainUiActions();

        reloader.Update();
    }

    private void DrainPendingDiskCSharpHotReloads()
    {
        if (host.HotReload is not { } hr || !HorizonAssetReloader.ShouldAutoReload(reloader.CurrentPolicy))
        {
            lock (queuedCSharpLock)
                pendingDiskCSharpByPath.Clear();
            return;
        }

        List<string>? ready = null;
        long now = Stopwatch.GetTimestamp();
        lock (queuedCSharpLock)
        {
            if (pendingDiskCSharpByPath.Count == 0)
                return;

            foreach (KeyValuePair<string, long> pair in pendingDiskCSharpByPath)
            {
                if (now >= pair.Value)
                    (ready ??= []).Add(pair.Key);
            }

            if (ready is not null)
            {
                for (int i = 0; i < ready.Count; i++)
                    pendingDiskCSharpByPath.Remove(ready[i]);
            }
        }

        if (ready is null)
            return;

        for (int i = 0; i < ready.Count; i++)
        {
            string path = ready[i];
            if (debugger.DebugStopped)
                QueueCSharpHotReload(path, null);
            else
                _ = ApplyCSharpHotReloadAsync(hr, path, null);
        }
    }

    /// <summary>Called on the render thread during <see cref="Horizon.Engine.WindowManager.Exclusive"/>.</summary>
    public void OnRenderExclusive()
    {
        if (!disposed)
            viewport.ProcessRenderThreadExclusive();
    }

    private void LaunchProject(HorizonGameProject project, bool debug, JsonObject? restoreSnapshot = null)
    {
        selectedProject = project;
        lastLaunchWasDebug = debug;
        if (!host.IsActive && HexModules.IsEnabled(HexModuleId.Horizon))
            host.Activate();
        reloader.ClearDiagnostics();
        viewport.ClearTextureOnSessionEnd();
        ShowPreview(true);
        var surfaceBounds = viewport.Surface.Bounds;
        float scale = viewport.Module?.Compositor.UIScale is { } s and > 0.0f ? s : 1.0f;
        HorizonViewportView.FitViewportRect(
            surfaceBounds,
            HorizonViewportView.ParseAspectChoice(null),
            0,
            0,
            scale,
            out int initialW,
            out int initialH);

        bool enableHr = HorizonAssetReloader.IsHotReloadEnabled(reloader.CurrentPolicy);
        string transportPref = context.Settings.Values.Get(HorizonModule.PreviewTransport);
        bool supportsImport = GraphicsDevice.IsAvailable && GraphicsDevice.Current.SupportsExternalMemoryImport;
        bool preferHdr = !string.Equals(context.Settings.Values.Hdr, "off", StringComparison.OrdinalIgnoreCase);
        bool initialMuted = !context.Settings.Values.Get(HorizonModule.AudioInPreview);
        host.Start(
            project,
            initialW > 1 ? initialW : 1280,
            initialH > 1 ? initialH : 720,
            scale,
            debug,
            enableHotReload: enableHr,
            restoreSnapshot: restoreSnapshot,
            transportPreference: transportPref,
            supportsExternalMemoryImport: supportsImport,
            preferHdr: preferHdr,
            initialMuted: initialMuted);
        if (host.Bridge is { } startedBridge)
        {
            startedBridge.ReloadCompleted += HandleExternalReloadResult;
            startedBridge.HotReloadApplied += HandleHotReloadApplied;
        }
        if (viewport.GizmoMode == HorizonGizmoMode.Off)
        {
            viewport.Surface.Focus();
            host.SetViewportFocus(true);
        }
        else
        {
            if (viewport.Surface.IsFocused)
                viewport.Surface.Unfocus();
            host.SetViewportFocus(false);
        }
        viewport.RefreshChrome();
    }

    private void ProcessCSharpOutcome(string filePath, DotnetHotReloadOutcome outcome)
    {
        switch (outcome.Kind)
        {
            case DotnetHotReloadOutcomeKind.Applied:
                reloader.EnqueueCSharpDiagnostics(filePath, []);
                if (outcome.UpdatedTypes.Count > 0 || outcome.ApplyMs > 0.0)
                    context.Notices.Say(context.Strings.Said("debugging.hot_reload_applied", ("ms", $"{outcome.TotalMs:F0}")));
                else
                    context.Notices.Say(context.Strings.Said("debugging.hot_reload_noop"));
                viewport.HierarchyPanel.RefreshNow();
                break;

            case DotnetHotReloadOutcomeKind.CompileError:
                reloader.EnqueueCSharpDiagnostics(filePath, outcome.Diagnostics);
                context.Notices.Say(context.Strings.Said("debugging.hot_reload_compile_error", ("why", outcome.Reason ?? "syntax error")), error: true);
                break;

            case DotnetHotReloadOutcomeKind.RudeEdit:
                TriggerRudeEditRestart(outcome.Reason ?? "structural edit");
                break;

            case DotnetHotReloadOutcomeKind.Unavailable:
                context.Notices.Say(context.Strings.Said("debugging.hot_reload_unavailable", ("why", outcome.Reason ?? "unavailable")), error: true);
                break;
        }
    }

    private void TriggerRudeEditRestart(string reason)
    {
        if (selectedProject is not { } project || Interlocked.CompareExchange(ref rudeEditRestarting, 1, 0) != 0)
            return;

        context.Notices.Say(context.Strings.Said("horizon.rude_edit_restoring", ("why", reason)));
        HorizonBridgeServer? activeBridge = host.Bridge;

        _ = Task.Run(async () =>
        {
            JsonObject? snapshot = null;
            try
            {
                if (activeBridge is { IsConnected: true })
                    snapshot = await activeBridge.CaptureStateSnapshotAsync().ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref rudeEditRestarting, 0);
            }

            pendingRestoredLaunchSnapshot = snapshot;
            pendingRestoredLaunchProject = project;
            context.Wake();
            context.Redraw();
        });
    }

    private HorizonGameProject? pendingRestoredLaunchProject;
    private JsonObject? pendingRestoredLaunchSnapshot;

    private void OnHostStateChanged()
    {
        chromeDirty = true;
        context.Wake();
        context.Redraw();
    }

    private void OnHostLogAdded(HorizonLogEntry entry)
    {
        logQueue.Enqueue(entry);
        context.Wake();
    }

    private async Task LaunchStandaloneAsync(HorizonGameProject project)
    {
        try
        {
            List<string> args = DotnetDebugTarget.BuildWithPropertiesArguments(
                project.ProjectPath,
                "Debug",
                project.TargetFramework,
                "TargetPath,OutDir,RunCommand,RunArguments");

            var buildPsi = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = project.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            for (int i = 0; i < args.Count; i++)
                buildPsi.ArgumentList.Add(args[i]);

            using var buildProc = Process.Start(buildPsi);
            if (buildProc is null)
                return;

            string stdout = await buildProc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            string stderr = await buildProc.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await buildProc.WaitForExitAsync().ConfigureAwait(false);

            if (buildProc.ExitCode != 0)
            {
                if (!string.IsNullOrWhiteSpace(stderr))
                    logQueue.Enqueue(new HorizonLogEntry("error", stderr.Trim(), DateTimeOffset.Now));
                context.Wake();
                return;
            }

            DotnetDebugTarget.SplitBuildProperties(project.ProjectPath, stdout, out DotnetEvaluation? eval);
            if (eval is null)
                return;

            string runCommand = eval.Properties.GetValueOrDefault("RunCommand") ?? string.Empty;
            string runArgs = eval.Properties.GetValueOrDefault("RunArguments") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(runCommand))
            {
                string exe = Path.ChangeExtension(eval.TargetPath, OperatingSystem.IsWindows() ? ".exe" : null);
                if (File.Exists(exe))
                {
                    runCommand = exe;
                }
                else
                {
                    runCommand = "dotnet";
                    runArgs = $"\"{eval.TargetPath}\"";
                }
            }

            var psi = new ProcessStartInfo(runCommand)
            {
                WorkingDirectory = eval.OutputFolder.Length > 0 && Directory.Exists(eval.OutputFolder)
                    ? eval.OutputFolder
                    : project.WorkingDirectory,
                Arguments = runArgs,
                UseShellExecute = false
            };
            psi.Environment.Remove(HorizonBridgeProtocol.ENVIRONMENT_VARIABLE);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            logQueue.Enqueue(new HorizonLogEntry("error", ex.Message, DateTimeOffset.Now));
            context.Wake();
        }
    }

    public void SyncShowGizmosSetting()
    {
        if (disposed)
            return;

        bool enabled = context.Settings.Values.Get(HorizonModule.ShowGizmos);
        syncingShowGizmos = true;
        try
        {
            if (enabled && viewport.GizmoMode == HorizonGizmoMode.Off)
                viewport.SetGizmoMode(HorizonGizmoMode.Move, notifySetting: false);
            else if (!enabled && viewport.GizmoMode != HorizonGizmoMode.Off)
                viewport.SetGizmoMode(HorizonGizmoMode.Off, notifySetting: false);
        }
        finally
        {
            syncingShowGizmos = false;
        }
        context.Redraw();
    }

    private void OnDebuggerHotReloadDetached(bool detached)
    {
        if (disposed || !detached || !IsSessionActive)
            return;

        host.SetDetachedByHotReload(true);
        chromeDirty = true;
        context.Wake();
        context.Redraw();
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        context.Documents.Saved -= savedHandler;
        context.Workspace.FilesChanged -= filesChangedHandler;
        debugger.Resumed -= debuggerResumedHandler;
        debugger.HotReloadDetachChanged -= OnDebuggerHotReloadDetached;
        ClearQueuedCSharpEdits();
        host.StateChanged -= OnHostStateChanged;
        host.LogAdded -= OnHostLogAdded;
        host.StateRestored -= HandleStateRestored;
        reloader.ClearDiagnostics();
        host.Dispose();
        viewport.Dispose();
    }

    UIComponent IHorizonPreviewService.ViewportComponent => viewport;
    bool IHorizonPreviewService.IsPaused => host.State == HorizonSessionState.Paused;
    bool IHorizonPreviewService.IsMuted => host.Muted;
    int IHorizonPreviewService.GameProcessId => host.GameProcessId;
    bool IHorizonPreviewService.LayoutOutlines => host.LayoutOutlines;
    bool IHorizonPreviewService.PhysicsOutlines => host.PhysicsOutlines;
    int IHorizonPreviewService.PerformanceOverlayDetail => host.PerformanceOverlayDetail;
    bool IHorizonPreviewService.HierarchyVisible => viewport.HierarchyVisible;
    bool IHorizonPreviewService.InspectorVisible => viewport.InspectorVisible;
    bool IHorizonPreviewService.ToolsVisible => viewport.ToolsVisible;
    void IHorizonPreviewService.ResetDockLayout() => ResetDockLayout();
    bool IHorizonPreviewService.CanExternalHotReload => IsSessionActive && host.HotReload is not null;
    bool IHorizonPreviewService.IsSurfaceFocused => viewport.Surface.IsFocused;
    int IHorizonPreviewService.GizmoModeIndex => (int)viewport.GizmoMode;
    string? IHorizonPreviewService.ActiveProjectDisplayName => host.ActiveProject?.Name;

    void IHorizonPreviewService.TriggerExternalHotReload() => HotReloadCSharp();
    void IHorizonPreviewService.SaveScene() => SaveSceneToHor();
    void IHorizonPreviewService.SetGizmoMode(int mode) => viewport.SetGizmoMode((HorizonGizmoMode)mode);
    bool IHorizonPreviewService.OwnsHotReloadSourceFile(string path) => host.HotReload is { } hr && hr.OwnsSourceFile(path);
    void IHorizonPreviewService.ForwardRawInput(in InputEvent ev) => ForwardRawInput(in ev);
    void IHorizonPreviewService.OnDocumentSaved(HexDocument document) => OnDocumentSaved(document);
    void IHorizonPreviewService.OnFolderChanged()
    {
        selectedProject = null;
        cachedHasWorkspaceHorizonProject = null;
        lock (projectCacheLock)
            projectDetectCache.Clear();
    }
    void IHorizonPreviewService.OnSkinChanged() => chromeDirty = true;
}

/// <summary>Tracks persistent Game Preview tab open/active state separately so switching documents keeps the tab open.</summary>
internal sealed class HorizonPreviewTabState
{
    public bool IsTabOpen { get; private set; }
    public bool IsPreviewShown { get; private set; }

    public (bool TabChanged, bool PreviewChanged) Open(bool activate = true)
    {
        bool tabChanged = !IsTabOpen;
        bool previewChanged = activate && !IsPreviewShown;
        IsTabOpen = true;
        if (activate)
            IsPreviewShown = true;
        return (tabChanged, previewChanged);
    }

    public (bool TabChanged, bool PreviewChanged) SetPreviewShown(bool show)
    {
        bool tabChanged = false;
        if (show && !IsTabOpen)
        {
            IsTabOpen = true;
            tabChanged = true;
        }
        bool previewChanged = IsPreviewShown != show;
        IsPreviewShown = show;
        return (tabChanged, previewChanged);
    }

    public (bool TabChanged, bool PreviewChanged) Close()
    {
        bool tabChanged = IsTabOpen;
        bool previewChanged = IsPreviewShown;
        IsTabOpen = false;
        IsPreviewShown = false;
        return (tabChanged, previewChanged);
    }
}
