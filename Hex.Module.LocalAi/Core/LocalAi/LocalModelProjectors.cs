using System.Text.RegularExpressions;

namespace Hex.Core;

/// <summary>
/// Matches multimodal projector files (<c>mmproj*.gguf</c>) on disk to their model GGUFs and generates collision-free
/// local filenames when downloading generic projectors (such as <c>mmproj-F16.gguf</c>) into a shared models folder.
/// </summary>
internal static partial class LocalModelProjectors
{
    private static readonly HashSet<string> NoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "mmproj", "model", "gguf", "vision", "projector", "clip", "mtmd", "ud", "i1", "instruct", "chat", "it",
        "f16", "bf16", "f32", "fp16", "fp32", "q8", "q6", "q5", "q4", "q3", "q2", "iq4", "iq3", "iq2", "iq1",
        "k", "m", "s", "l", "xl", "xs", "xxs", "nl", "0", "1", "abliterated", "uncensored",
    };

    [GeneratedRegex(@"(?:^|[-_.])(iq\d_[a-z0-9_]+|q\d(?:_[a-z0-9]+)*|bf16|f16|f32|fp16|fp32)(?=$|[-_.])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuantToken();

    /// <summary>True when a filename is a multimodal projector rather than a standalone language model.</summary>
    public static bool IsProjectorFile(string pathOrName)
    {
        string name = Path.GetFileName(pathOrName);
        if (!name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            return false;
        return name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)
            || name.Contains("-mmproj", StringComparison.OrdinalIgnoreCase)
            || name.Contains("_mmproj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Picks a collision-free local filename for a projector downloaded from a repo (e.g. <c>mmproj-F16.gguf</c> from
    /// <c>unsloth/Qwen3.5-9B-GGUF</c> becomes <c>mmproj-Qwen3.5-9B-F16.gguf</c>). Already model-scoped filenames are kept.
    /// </summary>
    public static string ScopedFileName(string repoOrModelName, string remoteFileName)
    {
        string cleanRemote = Path.GetFileName(remoteFileName);
        if (!cleanRemote.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            return cleanRemote;
        if (IdentityTokens(Path.GetFileNameWithoutExtension(cleanRemote)).Count > 0)
            return cleanRemote;

        string repo = repoOrModelName.Trim();
        int slash = repo.LastIndexOf('/');
        if (slash >= 0 && slash < repo.Length - 1)
            repo = repo[(slash + 1)..];
        if (repo.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase))
            repo = repo[..^5];
        else if (repo.EndsWith("_GGUF", StringComparison.OrdinalIgnoreCase))
            repo = repo[..^5];

        var safe = new string([.. repo.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-')]).Trim('-', '_', '.');
        if (safe.Length == 0)
            return cleanRemote;

        string stem = Path.GetFileNameWithoutExtension(cleanRemote);
        string suffix = stem.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase) ? stem[6..].TrimStart('-', '_', '.') : stem;
        return suffix.Length > 0 ? $"mmproj-{safe}-{suffix}.gguf" : $"mmproj-{safe}.gguf";
    }

    /// <summary>Finds a matching <c>mmproj*.gguf</c> on disk for <paramref name="modelPath"/>, or null when none applies.</summary>
    public static string? Find(string modelPath, LlamaCppModel? catalog = null, GgufInfo? gguf = null, string? extraFolder = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            return null;
        string? dir = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrEmpty(dir))
            return null;

        // 1. Exact catalog projector file (scoped name first, beside the model or in the configured models folder)
        if (catalog is { HasMmproj: true })
        {
            string local = Path.Combine(dir, catalog.MmprojLocalName);
            if (File.Exists(local))
                return Path.GetFullPath(local);
            if (!string.IsNullOrEmpty(extraFolder))
            {
                string inModels = Path.Combine(extraFolder, catalog.MmprojLocalName);
                if (File.Exists(inModels))
                    return Path.GetFullPath(inModels);
            }
        }

        if (!Directory.Exists(dir))
            return null;

        string[] allGgufs;
        try { allGgufs = Directory.GetFiles(dir, "*.gguf"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        List<string> projectors = [.. allGgufs.Where(IsProjectorFile).OrderBy(ProjectorRank).ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)];
        if (projectors.Count == 0)
            return null;

        string modelStem = Path.GetFileNameWithoutExtension(modelPath);
        HashSet<string> modelTokens = IdentityTokens(modelStem);
        if (gguf?.Name is { Length: > 0 } ggufName)
            foreach (string t in IdentityTokens(ggufName))
                modelTokens.Add(t);
        if (catalog is not null)
            foreach (string t in IdentityTokens(catalog.Title + " " + catalog.Id))
                modelTokens.Add(t);

        // 2. Model-scoped projector filenames whose identity tokens all belong to this model
        foreach (string projector in projectors)
        {
            HashSet<string> projTokens = IdentityTokens(Path.GetFileNameWithoutExtension(projector));
            if (projTokens.Count > 0 && projTokens.IsSubsetOf(modelTokens))
                return Path.GetFullPath(projector);
        }

        // 3. Generic projector files (e.g. mmproj-F16.gguf) with no model name in their filename
        List<string> generic = [.. projectors.Where(p => IdentityTokens(Path.GetFileNameWithoutExtension(p)).Count == 0)];
        if (generic.Count == 0)
            return null;

        // Count distinct non-projector model families in this folder
        List<string> siblings = [.. allGgufs.Where(f => !IsProjectorFile(f))];
        bool singleFamilyFolder = siblings.Count <= 1 || SameFamily(siblings);
        if (singleFamilyFolder)
            return Path.GetFullPath(generic[0]);

        // Shared flat folder with multiple different models: inspect projector GGUF metadata to avoid mismatching
        foreach (string projector in generic)
        {
            GgufInfo? projInfo = GgufReader.Read(projector);
            if (projInfo is null)
                continue;
            if (projInfo.Name is { Length: > 0 } projName)
            {
                HashSet<string> metaTokens = IdentityTokens(projName);
                if (metaTokens.Count > 0 && metaTokens.IsSubsetOf(modelTokens))
                    return Path.GetFullPath(projector);
            }
        }

        return null;
    }

    /// <summary>Ranks projector files so F16/BF16 are preferred over heavier F32 or quantized projectors.</summary>
    public static int ProjectorRank(string pathOrName)
    {
        string name = Path.GetFileNameWithoutExtension(pathOrName).ToLowerInvariant();
        if (name.Contains("f16") && !name.Contains("bf16")) return 0;
        if (name.Contains("bf16")) return 1;
        if (name.Contains("q8")) return 2;
        if (name.Contains("f32")) return 3;
        return 4;
    }

    private static bool SameFamily(List<string> modelFiles)
    {
        HashSet<string>? first = null;
        foreach (string file in modelFiles)
        {
            HashSet<string> tokens = IdentityTokens(Path.GetFileNameWithoutExtension(file));
            if (tokens.Count == 0)
                continue;
            if (first is null)
                first = tokens;
            else if (!first.Overlaps(tokens))
                return false;
        }
        return true;
    }

    internal static HashSet<string> IdentityTokens(string stem)
    {
        string stripped = QuantToken().Replace(stem, " ");
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in stripped.Split(['-', '_', ' ', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            string token = raw.Trim('.').ToLowerInvariant();
            if (token.Length == 0 || NoiseTokens.Contains(token))
                continue;
            // Skip split part indices like 00001 / of / 00003
            if (token == "of" || (token.Length == 5 && token.All(char.IsDigit)))
                continue;
            tokens.Add(token);
        }
        return tokens;
    }
}
