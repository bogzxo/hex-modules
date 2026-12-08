using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Horizon.Core.Platform;

namespace Hex.Core;

internal sealed record LocalAiMoveItem(string Source, string Destination, long Bytes, bool CopyOnly = false);

internal sealed record LocalAiMovePlan(
    string SourceFolder,
    string DestinationFolder,
    IReadOnlyList<LocalAiMoveItem> Items,
    long TotalBytes,
    bool SameVolume,
    string? Error = null)
{
    public bool Ok => Error is null;
}

/// <summary>
/// Safely moves llama.cpp binaries, the models folder, or an individual GGUF model (with its split parts and vision
/// projector) to a custom folder — supporting same-volume atomic renames and cross-volume streaming copies with
/// verification, plus automatic rewriting of Hex settings, role assignments and model preset keys.
/// </summary>
internal static partial class LocalAiStorageMover
{
    private const long SPACE_HEADROOM_BYTES = 64L << 20;

    [GeneratedRegex(@"-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitPartRegex();

    public static string NormalizeFolder(string path)
    {
        string full = Path.GetFullPath(path.Trim());
        string? root = Path.GetPathRoot(full);
        return string.Equals(full, root, PlatformPaths.Comparison)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(NormalizeFolder(a), NormalizeFolder(b), PlatformPaths.Comparison);

    public static bool IsInsideFolder(string candidatePath, string folderPath)
    {
        string candidate = NormalizeFolder(candidatePath);
        string folder = NormalizeFolder(folderPath);
        if (string.Equals(candidate, folder, PlatformPaths.Comparison))
            return true;
        string prefix = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, PlatformPaths.Comparison);
    }

    public static bool SameVolume(string a, string b)
    {
        string? rootA = Path.GetPathRoot(Path.GetFullPath(a));
        string? rootB = Path.GetPathRoot(Path.GetFullPath(b));
        return !string.IsNullOrEmpty(rootA) && string.Equals(rootA, rootB, PlatformPaths.Comparison);
    }

    /// <summary>Plans moving llama.cpp binaries from <paramref name="sourceFolder"/> to <paramref name="destinationFolder"/> (leaving a nested models/ folder untouched).</summary>
    public static LocalAiMovePlan PlanMoveLlamaCpp(string sourceFolder, string destinationFolder, string? modelsFolderToExclude = null)
    {
        string src = NormalizeFolder(sourceFolder);
        string dst = NormalizeFolder(destinationFolder);
        if (SamePath(src, dst))
            return new LocalAiMovePlan(src, dst, [], 0, true, "The chosen folder is already where llama.cpp is stored.");
        if (IsInsideFolder(dst, src))
            return new LocalAiMovePlan(src, dst, [], 0, true, "Choose a folder outside the current llama.cpp folder.");

        string? exclude = string.IsNullOrWhiteSpace(modelsFolderToExclude) ? null : NormalizeFolder(modelsFolderToExclude);
        var items = new List<LocalAiMoveItem>();
        if (Directory.Exists(src))
        {
            foreach (string file in EnumerateSafe(src))
            {
                if (exclude is not null && IsInsideFolder(file, exclude))
                    continue;
                string rel = Path.GetRelativePath(src, file);
                long size = FileSize(file);
                items.Add(new LocalAiMoveItem(file, Path.Combine(dst, rel), size));
            }
        }
        return ValidatePlan(src, dst, items);
    }

    /// <summary>Plans moving all GGUF models, vision projectors and partial downloads from <paramref name="sourceFolder"/> to <paramref name="destinationFolder"/>.</summary>
    public static LocalAiMovePlan PlanMoveModelsFolder(string sourceFolder, string destinationFolder)
    {
        string src = NormalizeFolder(sourceFolder);
        string dst = NormalizeFolder(destinationFolder);
        if (SamePath(src, dst))
            return new LocalAiMovePlan(src, dst, [], 0, true, "The chosen folder is already your models folder.");
        if (IsInsideFolder(dst, src))
            return new LocalAiMovePlan(src, dst, [], 0, true, "Choose a folder outside the current models folder.");

        var items = new List<LocalAiMoveItem>();
        if (Directory.Exists(src))
        {
            foreach (string file in EnumerateSafe(src))
            {
                if (!file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".gguf.part", StringComparison.OrdinalIgnoreCase))
                    continue;
                string rel = Path.GetRelativePath(src, file);
                items.Add(new LocalAiMoveItem(file, Path.Combine(dst, rel), FileSize(file)));
            }
        }
        return ValidatePlan(src, dst, items);
    }

    /// <summary>Plans moving a single model GGUF (plus any split parts and its paired vision projector) to <paramref name="destinationFolder"/>.</summary>
    public static LocalAiMovePlan PlanMoveModel(string modelFilePath, string destinationFolder, string? modelsFolder = null)
    {
        string fullModel = Path.GetFullPath(modelFilePath);
        string srcDir = NormalizeFolder(Path.GetDirectoryName(fullModel) ?? string.Empty);
        string dstDir = NormalizeFolder(destinationFolder);
        if (!File.Exists(fullModel))
            return new LocalAiMovePlan(srcDir, dstDir, [], 0, true, "That model file no longer exists on disk.");
        if (SamePath(srcDir, dstDir))
            return new LocalAiMovePlan(srcDir, dstDir, [], 0, true, "This model is already in that folder.");

        var items = new List<LocalAiMoveItem>();
        var seen = new HashSet<string>(PlatformPaths.Comparer);
        void Add(string source, bool copyOnly = false)
        {
            string full = Path.GetFullPath(source);
            if (!File.Exists(full) || !seen.Add(full))
                return;
            items.Add(new LocalAiMoveItem(full, Path.Combine(dstDir, Path.GetFileName(full)), FileSize(full), copyOnly));
        }

        // 1. Main file and any split parts (*-00001-of-0000N.gguf)
        string fileName = Path.GetFileName(fullModel);
        Match split = SplitPartRegex().Match(fileName);
        if (split.Success)
        {
            string stemPrefix = fileName[..split.Index];
            string[] candidates = [];
            try { candidates = Directory.GetFiles(srcDir, stemPrefix + "-*-of-*.gguf"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (string part in candidates.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                Add(part);
        }
        Add(fullModel);

        // 2. Paired vision projector (mmproj): move it if no other model in srcDir uses it; copy it if shared
        LlamaCppModel? catalog = LlamaCppModels.OfFile(fullModel);
        string? mmproj = LocalModelProjectors.Find(fullModel, catalog, null, modelsFolder);
        if (mmproj is not null && File.Exists(mmproj))
        {
            bool sharedWithAnother = false;
            if (Directory.Exists(srcDir))
            {
                string[] otherModels = [];
                try { otherModels = Directory.GetFiles(srcDir, "*.gguf"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                foreach (string other in otherModels)
                {
                    if (LocalModelProjectors.IsProjectorFile(other) || seen.Contains(Path.GetFullPath(other)))
                        continue;
                    string? otherProj = LocalModelProjectors.Find(other, LlamaCppModels.OfFile(other), null, modelsFolder);
                    if (otherProj is not null && SamePath(otherProj, mmproj))
                    {
                        sharedWithAnother = true;
                        break;
                    }
                }
            }
            // If the projector lives outside srcDir (e.g. in LlamaCppModelsInForce), copy only if destination doesn't already have it
            bool livesInSrc = SamePath(Path.GetDirectoryName(mmproj) ?? string.Empty, srcDir);
            string destProj = Path.Combine(dstDir, Path.GetFileName(mmproj));
            if (!File.Exists(destProj))
                Add(mmproj, copyOnly: sharedWithAnother || !livesInSrc);
        }

        return ValidatePlan(srcDir, dstDir, items);
    }

    /// <summary>Executes a move plan, reporting (fileName, bytesDone, totalBytes) as files move or copy across volumes.</summary>
    public static async Task ExecuteAsync(LocalAiMovePlan plan, Action<string, long, long>? progress, CancellationToken cancel)
    {
        if (!plan.Ok)
            throw new InvalidOperationException(plan.Error);

        Directory.CreateDirectory(plan.DestinationFolder);
        long total = plan.TotalBytes;
        long done = 0;

        foreach (LocalAiMoveItem item in plan.Items)
        {
            cancel.ThrowIfCancellationRequested();
            if (!File.Exists(item.Source) || SamePath(item.Source, item.Destination))
                continue;

            string destDir = Path.GetDirectoryName(item.Destination)!;
            Directory.CreateDirectory(destDir);
            string name = Path.GetFileName(item.Source);

            if (!item.CopyOnly && SameVolume(item.Source, item.Destination))
            {
                File.Move(item.Source, item.Destination, overwrite: true);
                done += item.Bytes;
                progress?.Invoke(name, done, total);
            }
            else
            {
                await StreamCopyAsync(item.Source, item.Destination, item.Bytes, chunk =>
                {
                    done += chunk;
                    progress?.Invoke(name, done, total);
                }, cancel).ConfigureAwait(false);
                if (!item.CopyOnly)
                    File.Delete(item.Source);
            }
        }

        PruneEmptyDirectories(plan.SourceFolder);
    }

    /// <summary>Updates Hex settings after moving the llama.cpp binaries folder.</summary>
    public static void RewriteLlamaCppSettings(HexSettings settings, string oldFolder, string newFolder)
    {
        string oldNorm = NormalizeFolder(oldFolder);
        string newNorm = NormalizeFolder(newFolder);

        // Preserve an existing nested models folder if the user hadn't set a separate LlamaCppModels folder yet
        if (string.IsNullOrEmpty(settings.LlamaCppModels))
        {
            string oldNestedModels = Path.Combine(oldNorm, "models");
            if (Directory.Exists(oldNestedModels) && Directory.EnumerateFiles(oldNestedModels, "*.gguf", SearchOption.AllDirectories).Any())
                settings.LlamaCppModels = oldNestedModels;
        }

        settings.LlamaCppFolder = newNorm;
        if (!string.IsNullOrEmpty(settings.LlamaCppServer) && IsInsideFolder(settings.LlamaCppServer, oldNorm))
        {
            string rel = Path.GetRelativePath(oldNorm, settings.LlamaCppServer);
            settings.LlamaCppServer = Path.Combine(newNorm, rel);
        }
        else if (LlamaCppDownload.FindServer(newNorm) is { } found)
            settings.LlamaCppServer = found;

        settings.ForgetLlamaCppDisk();
    }

    /// <summary>Updates Hex settings, role assignments and model presets after moving the models folder.</summary>
    public static void RewriteModelsFolderSettings(HexSettings settings, string oldFolder, string newFolder)
    {
        string oldNorm = NormalizeFolder(oldFolder);
        string newNorm = NormalizeFolder(newFolder);
        settings.LlamaCppModels = newNorm;

        string Remap(string path) =>
            !string.IsNullOrEmpty(path) && IsInsideFolder(path, oldNorm)
                ? Path.Combine(newNorm, Path.GetRelativePath(oldNorm, path))
                : path;

        RewriteModelPaths(settings, Remap);
        settings.ForgetLlamaCppDisk();
    }

    /// <summary>Updates Hex settings, role assignments, presets and extra scan folders after moving a single model.</summary>
    public static void RewriteSingleModelSettings(HexSettings settings, string oldModelPath, string newModelPath)
    {
        string oldFull = Path.GetFullPath(oldModelPath);
        string newFull = Path.GetFullPath(newModelPath);
        string destFolder = NormalizeFolder(Path.GetDirectoryName(newFull) ?? string.Empty);

        RewriteModelPaths(settings, path =>
            !string.IsNullOrEmpty(path) && SamePath(path, oldFull) ? newFull : path);

        // Ensure the destination folder is scanned by LocalModelLibrary
        bool alreadyCovered = SamePath(destFolder, settings.LlamaCppModelsInForce)
            || LocalModelLibrary.SplitFolders(settings.LocalAiModelFolders).Any(f => SamePath(f, destFolder));
        if (!alreadyCovered)
        {
            string existing = settings.LocalAiModelFolders.Trim();
            settings.LocalAiModelFolders = existing.Length == 0 ? destFolder : existing + ";" + destFolder;
        }

        settings.ForgetLlamaCppDisk();
    }

    private static void RewriteModelPaths(HexSettings settings, Func<string, string> remap)
    {
        if (!string.IsNullOrEmpty(settings.LlamaCppModel))
            settings.LlamaCppModel = remap(settings.LlamaCppModel);
        if (!string.IsNullOrEmpty(settings.AiEditModel) && Path.IsPathRooted(settings.AiEditModel))
            settings.AiEditModel = remap(settings.AiEditModel);

        settings.LocalAiPredictModel = RemapModelId(settings.LocalAiPredictModel, remap);
        settings.LocalAiChatModel = RemapModelId(settings.LocalAiChatModel, remap);

        if (!string.IsNullOrWhiteSpace(settings.LocalAiPresets))
        {
            try
            {
                if (JsonNode.Parse(settings.LocalAiPresets) is JsonObject presets)
                {
                    var updated = new JsonObject();
                    bool changed = false;
                    foreach (var (key, value) in presets)
                    {
                        string newKey = RemapModelId(key, remap);
                        if (!string.Equals(newKey, key, StringComparison.Ordinal))
                            changed = true;
                        updated[newKey] = value?.DeepClone();
                    }
                    if (changed)
                        settings.LocalAiPresets = updated.ToJsonString();
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { }
        }
    }

    private static string RemapModelId(string id, Func<string, string> remap)
    {
        if (string.IsNullOrEmpty(id) || !id.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return id;
        string path = id[5..];
        string mapped = remap(path);
        return SamePath(path, mapped) ? id : LocalModelLibrary.FileId(mapped);
    }

    private static LocalAiMovePlan ValidatePlan(string src, string dst, List<LocalAiMoveItem> items)
    {
        long total = items.Sum(i => i.Bytes);
        bool sameVol = SameVolume(src, dst);
        long needBytes = sameVol ? items.Where(i => i.CopyOnly).Sum(i => i.Bytes) : total;
        if (needBytes > 0)
        {
            try
            {
                string? root = Path.GetPathRoot(dst);
                if (!string.IsNullOrEmpty(root))
                {
                    long free = new DriveInfo(root).AvailableFreeSpace;
                    if (free < needBytes + SPACE_HEADROOM_BYTES)
                        return new LocalAiMovePlan(src, dst, items, total, sameVol,
                            $"Not enough free space on {root} ({LocalAiSetupFlow.SizeText(free)} free, {LocalAiSetupFlow.SizeText(needBytes)} needed).");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return new LocalAiMovePlan(src, dst, items, total, sameVol);
    }

    private static async Task StreamCopyAsync(string source, string destination, long expectedBytes, Action<long> onChunk, CancellationToken cancel)
    {
        string temp = destination + ".moving";
        try
        {
            await using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
            await using (var into = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                byte[] buffer = new byte[1 << 20];
                int read;
                long reported = 0;
                while ((read = await from.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
                {
                    await into.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
                    reported += read;
                    if (reported >= 4 << 20)
                    {
                        onChunk(reported);
                        reported = 0;
                    }
                }
                if (reported > 0)
                    onChunk(reported);
            }
            if (expectedBytes > 0 && new FileInfo(temp).Length != expectedBytes)
                throw new IOException($"Copy of {Path.GetFileName(source)} did not finish completely.");
            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    private static IEnumerable<string> EnumerateSafe(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            string[] files = [];
            try { files = Directory.GetFiles(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (string f in files)
                yield return f;
            string[] subs = [];
            try { subs = Directory.GetDirectories(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (string s in subs)
                pending.Push(s);
        }
    }

    private static long FileSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static void PruneEmptyDirectories(string root)
    {
        if (!Directory.Exists(root))
            return;
        try
        {
            foreach (string sub in Directory.GetDirectories(root))
            {
                PruneEmptyDirectories(sub);
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                    Directory.Delete(sub);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
