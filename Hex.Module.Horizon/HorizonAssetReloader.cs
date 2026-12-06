using System.Collections.Concurrent;
using System.Diagnostics;

using Hex.Core;
using Hex.Core.Modules;
using Hex.Core.Projects;

using Horizon.UI.Components;

namespace Hex.Dawn;

/// <summary>
/// Tracks workspace saves and disk changes for Horizon-reloadable assets (.slang, .hlsl, textures, .hor, .tmx/.tsx, audio),
/// debounces rapid bursts (~80 ms), obeys <see cref="HorizonModule.HotReload"/>, dispatches <c>reload_asset</c>,
/// and routes structured shader compilation errors to Hex's Problems panel and CodeEditor squiggles.
/// </summary>
internal sealed class HorizonAssetReloader
{
    public const double DEBOUNCE_MS = 80.0;

    private static readonly HashSet<string> ReloadableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".slang", ".hlsl", ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".hor", ".tmx", ".tsx", ".wav", ".ogg"
    };

    private static readonly HashSet<string> ShaderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".slang", ".hlsl"
    };

    private readonly DawnContext? context;
    private readonly HorizonSessionHost host;
    private readonly Dictionary<string, long> pendingByPath = new(PlatformPaths.Comparer);
    private readonly Dictionary<string, List<HorizonShaderDiagnostic>> diagnosticsByFile = new(PlatformPaths.Comparer);
    private readonly ConcurrentQueue<HorizonReloadResult> completedResults = new();
    private readonly ConcurrentQueue<(string File, List<HorizonShaderDiagnostic> Diagnostics)> pendingCSharpDiagnostics = new();
    private readonly Lock diagLock = new();
    private readonly List<string> trackedPaths = [];

    private string? lastReloadablePath;

    public HorizonAssetReloader(DawnContext? context, HorizonSessionHost host)
    {
        this.context = context;
        this.host = host;
    }

    public static bool IsReloadableAsset(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.EndsWith(".scene.hor", StringComparison.OrdinalIgnoreCase))
            return false;

        string ext = Path.GetExtension(path);
        return ReloadableExtensions.Contains(ext);
    }

    public static bool IsShaderFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) && ShaderExtensions.Contains(Path.GetExtension(path));

    public string CurrentPolicy => context?.Settings.Values.Get(HorizonModule.HotReload) ?? "on_save";

    /// <summary>Queues an auto-reload when a document is saved in Hex, if policy is <c>on_save</c>.</summary>
    public void OnDocumentSaved(string? path) =>
        QueueAutoReload(path, Stopwatch.GetTimestamp());

    /// <summary>Queues auto-reloads for workspace file-watcher events, if policy is <c>on_save</c>.</summary>
    public void OnWorkspaceFilesChanged(IReadOnlyList<(string Path, LanguageServerFileChange Change)> changes)
    {
        if (changes.Count == 0 || !ShouldAutoReload(CurrentPolicy))
            return;

        long now = Stopwatch.GetTimestamp();
        for (int i = 0; i < changes.Count; i++)
        {
            var (path, change) = changes[i];
            if (change == LanguageServerFileChange.Deleted || IsIgnoredBuildPath(path))
                continue;

            QueueAutoReload(path, now);
        }
    }

    internal static bool ShouldAutoReload(string policy) =>
        policy.Equals("on_save", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHotReloadEnabled(string policy) =>
        !policy.Equals("off", StringComparison.OrdinalIgnoreCase);

    internal bool QueueAutoReload(string? path, long timestampTicks, bool requireConnected = true)
    {
        if (!ShouldAutoReload(CurrentPolicy) || (requireConnected && host.Bridge?.IsConnected != true) || !IsReloadableAsset(path))
            return false;

        string fullPath;
        try { fullPath = Path.GetFullPath(path!); }
        catch { return false; }

        lastReloadablePath = fullPath;
        pendingByPath[fullPath] = timestampTicks + (long)(DEBOUNCE_MS * Stopwatch.Frequency / 1000.0);
        return true;
    }

    /// <summary>Triggers an explicit manual reload (command palette / shortcut / toolbar button).</summary>
    public void TriggerManualReload(string? preferredPath = null)
    {
        string policy = CurrentPolicy;
        if (!IsHotReloadEnabled(policy))
        {
            context?.Notices.Say(context.Strings.Said("horizon.reload_disabled"));
            return;
        }

        if (host.Bridge?.IsConnected != true)
        {
            context?.Notices.Say(context.Strings.Said("horizon.not_running"));
            return;
        }

        string? target = IsReloadableAsset(preferredPath) ? preferredPath : lastReloadablePath;
        if (string.IsNullOrWhiteSpace(target))
        {
            context?.Notices.Say(context.Strings.Said("horizon.reload_nothing"));
            return;
        }

        string fullPath = Path.GetFullPath(target);
        lastReloadablePath = fullPath;
        pendingByPath.Remove(fullPath);
        _ = DispatchReloadAsync(fullPath);
    }

    /// <summary>Zero-allocation idle check; flushes completed reload results and debounced reload requests.</summary>
    public void Update()
    {
        while (completedResults.TryDequeue(out HorizonReloadResult? result))
            ApplyReloadResult(result);

        while (pendingCSharpDiagnostics.TryDequeue(out var diagUpdate))
            ApplyCSharpDiagnosticsNow(diagUpdate.File, diagUpdate.Diagnostics);

        if (pendingByPath.Count == 0)
            return;

        if (host.Bridge?.IsConnected != true || !ShouldAutoReload(CurrentPolicy))
        {
            pendingByPath.Clear();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        List<string>? ready = null;
        foreach (KeyValuePair<string, long> pair in pendingByPath)
        {
            if (now >= pair.Value)
                (ready ??= []).Add(pair.Key);
        }

        if (ready is null)
            return;

        for (int i = 0; i < ready.Count; i++)
        {
            pendingByPath.Remove(ready[i]);
            _ = DispatchReloadAsync(ready[i]);
        }
    }

    /// <summary>Queues an externally received <see cref="HorizonReloadResult"/> to be applied on the next UI tick.</summary>
    public void EnqueueResult(HorizonReloadResult result)
    {
        if (context is not null)
        {
            completedResults.Enqueue(result);
            context.Wake();
            context.Redraw();
        }
        else
        {
            ApplyReloadResult(result);
        }
    }

    /// <summary>Applies a <see cref="HorizonReloadResult"/> to shader diagnostics &amp; surfaces user status.</summary>
    public void ApplyReloadResult(HorizonReloadResult result)
    {
        string primaryPath = NormalizePathOrEmpty(result.Path);
        var affectedFiles = new HashSet<string>(PlatformPaths.Comparer);
        if (primaryPath.Length > 0)
            affectedFiles.Add(primaryPath);

        lock (diagLock)
        {
            if (primaryPath.Length > 0 && diagnosticsByFile.Remove(primaryPath))
                affectedFiles.Add(primaryPath);

            // Collect files explicitly mentioned in diagnostics before rewriting entries.
            for (int i = 0; i < result.Diagnostics.Count; i++)
            {
                string diagPath = ResolveDiagnosticFile(primaryPath, result.Diagnostics[i].File);
                if (diagPath.Length > 0 && diagnosticsByFile.Remove(diagPath))
                    affectedFiles.Add(diagPath);
            }

            if (!result.Ok)
            {
                if (result.Diagnostics.Count > 0)
                {
                    for (int i = 0; i < result.Diagnostics.Count; i++)
                    {
                        HorizonShaderDiagnostic d = result.Diagnostics[i];
                        string diagPath = ResolveDiagnosticFile(primaryPath, d.File);
                        if (diagPath.Length == 0)
                            continue;

                        if (!diagnosticsByFile.TryGetValue(diagPath, out List<HorizonShaderDiagnostic>? list))
                            diagnosticsByFile[diagPath] = list = [];
                        list.Add(d);
                        affectedFiles.Add(diagPath);
                    }
                }
                else if (primaryPath.Length > 0)
                {
                    diagnosticsByFile[primaryPath] =
                    [
                        new HorizonShaderDiagnostic(primaryPath, 1, 1, result.Error ?? "Reload failed.")
                    ];
                }
            }
        }

        NotifyDiagnosticsChanged(affectedFiles);

        if (context is not null)
        {
            string fileName = primaryPath.Length > 0 ? Path.GetFileName(primaryPath) : result.Path;
            if (result.Ok)
            {
                context.Notices.Say(context.Strings.Said("horizon.reload_ok", ("name", fileName), ("kind", result.Kind)));
            }
            else
            {
                string reason = result.Diagnostics.Count > 0
                    ? result.Diagnostics[0].Message
                    : result.Error ?? "Unknown error";
                context.Notices.Say(context.Strings.Said("horizon.reload_failed", ("name", fileName), ("why", reason)), error: true);
            }
        }
    }

    public void ClearDiagnostics()
    {
        HashSet<string> affected;
        lock (diagLock)
        {
            if (diagnosticsByFile.Count == 0)
                return;
            affected = new HashSet<string>(diagnosticsByFile.Keys, PlatformPaths.Comparer);
            diagnosticsByFile.Clear();
        }
        NotifyDiagnosticsChanged(affected);
    }

    public void EnqueueCSharpDiagnostics(string filePath, IReadOnlyList<DotnetHotReloadDiagnostic> diagnostics)
    {
        var mapped = new List<HorizonShaderDiagnostic>(diagnostics.Count);
        for (int i = 0; i < diagnostics.Count; i++)
        {
            DotnetHotReloadDiagnostic d = diagnostics[i];
            mapped.Add(new HorizonShaderDiagnostic(
                string.IsNullOrWhiteSpace(d.File) ? filePath : d.File,
                d.Line,
                d.Column,
                string.IsNullOrEmpty(d.Id) ? d.Message : $"{d.Id}: {d.Message}"));
        }

        if (context is not null)
        {
            pendingCSharpDiagnostics.Enqueue((NormalizePathOrEmpty(filePath), mapped));
            context.Wake();
            context.Redraw();
        }
        else
        {
            ApplyCSharpDiagnosticsNow(NormalizePathOrEmpty(filePath), mapped);
        }
    }

    private void ApplyCSharpDiagnosticsNow(string normalizedFile, List<HorizonShaderDiagnostic> mapped)
    {
        if (string.IsNullOrEmpty(normalizedFile))
            return;

        var affected = new HashSet<string>(PlatformPaths.Comparer) { normalizedFile };
        lock (diagLock)
        {
            diagnosticsByFile.Remove(normalizedFile);
            if (mapped.Count > 0)
            {
                for (int i = 0; i < mapped.Count; i++)
                {
                    string target = ResolveDiagnosticFile(normalizedFile, mapped[i].File);
                    if (target.Length == 0)
                        continue;
                    if (!diagnosticsByFile.TryGetValue(target, out List<HorizonShaderDiagnostic>? list))
                        diagnosticsByFile[target] = list = [];
                    list.Add(mapped[i]);
                    affected.Add(target);
                }
            }
        }
        NotifyDiagnosticsChanged(affected);
    }

    public IReadOnlyList<UICodeDiagnostic>? DiagnosticsForDocument(HexDocument document)
    {
        if (document.Path is not { Length: > 0 } docPath)
            return null;

        string full = NormalizePathOrEmpty(docPath);
        lock (diagLock)
        {
            if (!diagnosticsByFile.TryGetValue(full, out List<HorizonShaderDiagnostic>? diags) || diags.Count == 0)
                return null;

            var list = new List<UICodeDiagnostic>(diags.Count);
            for (int i = 0; i < diags.Count; i++)
            {
                HorizonShaderDiagnostic d = diags[i];
                list.Add(new UICodeDiagnostic(
                    Math.Max(0, d.Line - 1),
                    Math.Max(0, d.Column - 1),
                    1,
                    d.Message,
                    false));
            }
            return list;
        }
    }

    public IReadOnlyList<HexProblem> ProblemsElsewhere(IReadOnlyList<HexDocument> openDocs)
    {
        lock (diagLock)
        {
            if (diagnosticsByFile.Count == 0)
                return [];

            var openSet = new HashSet<string>(PlatformPaths.Comparer);
            for (int i = 0; i < openDocs.Count; i++)
            {
                if (openDocs[i].Path is { Length: > 0 } p)
                    openSet.Add(NormalizePathOrEmpty(p));
            }

            var problems = new List<HexProblem>();
            foreach (KeyValuePair<string, List<HorizonShaderDiagnostic>> pair in diagnosticsByFile)
            {
                if (openSet.Contains(pair.Key))
                    continue;

                for (int i = 0; i < pair.Value.Count; i++)
                {
                    HorizonShaderDiagnostic d = pair.Value[i];
                    problems.Add(new HexProblem(
                        pair.Key,
                        Math.Max(0, d.Line - 1),
                        Math.Max(0, d.Column - 1),
                        d.Message,
                        Warning: false));
                }
            }
            return problems;
        }
    }

    internal IReadOnlyList<string> DrainDueForTests(long nowTicks)
    {
        trackedPaths.Clear();
        if (pendingByPath.Count == 0)
            return trackedPaths;

        foreach (KeyValuePair<string, long> pair in pendingByPath)
        {
            if (nowTicks >= pair.Value)
                trackedPaths.Add(pair.Key);
        }

        for (int i = 0; i < trackedPaths.Count; i++)
            pendingByPath.Remove(trackedPaths[i]);
        return trackedPaths;
    }

    private async Task DispatchReloadAsync(string fullPath)
    {
        HorizonBridgeServer? bridge = host.Bridge;
        if (bridge is null || !bridge.IsConnected)
            return;

        try
        {
            HorizonReloadResult result = await bridge.ReloadAssetAsync(fullPath).ConfigureAwait(false);
            if (context is not null)
            {
                completedResults.Enqueue(result);
                context.Wake();
                context.Redraw();
            }
            else
            {
                ApplyReloadResult(result);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            context?.Notices.Note($"[HorizonReload] {fullPath}: {ex.Message}", error: true);
        }
    }

    private void NotifyDiagnosticsChanged(HashSet<string> affectedFiles)
    {
        if (context is null || affectedFiles.Count == 0)
            return;

        foreach (HexDocument doc in context.Documents.All)
        {
            if (doc.Path is { Length: > 0 } p && affectedFiles.Contains(NormalizePathOrEmpty(p)))
                context.Documents.DiagnosticsChanged(doc);
        }
        context.Panels.RefreshProblems();
        context.Wake();
        context.Redraw();
    }

    private static string ResolveDiagnosticFile(string fallbackPath, string? diagFile)
    {
        if (string.IsNullOrWhiteSpace(diagFile))
            return fallbackPath;

        if (!Path.IsPathRooted(diagFile) && fallbackPath.Length > 0)
        {
            string? dir = Path.GetDirectoryName(fallbackPath);
            if (!string.IsNullOrEmpty(dir))
                return NormalizePathOrEmpty(Path.Combine(dir, diagFile));
        }

        return NormalizePathOrEmpty(diagFile);
    }

    private static string NormalizePathOrEmpty(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private static bool IsIgnoredBuildPath(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
}
