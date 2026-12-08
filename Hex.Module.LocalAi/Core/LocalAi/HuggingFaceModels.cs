using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Hex.Core;

internal enum HuggingFaceOptionKind { Gguf, Ollama }

internal sealed record HuggingFaceFilePart(
    string RemotePath,
    string LocalFileName,
    long Size,
    string? Sha256,
    string Url);

internal sealed record HuggingFaceInstallOption(
    HuggingFaceOptionKind Kind,
    string Id,
    string Title,
    string Repository,
    string? Quant,
    long TotalSize,
    bool HasVision,
    string? Note,
    IReadOnlyList<HuggingFaceFilePart> Parts,
    HuggingFaceFilePart? Projector = null,
    string? OllamaModel = null)
{
    public long TotalWithProjector => TotalSize + (Projector?.Size ?? 0);
}

internal sealed record HuggingFaceInspection(
    string Source,
    string Title,
    string? BaseModel,
    bool SupportsVision,
    IReadOnlyList<HuggingFaceInstallOption> Options,
    IReadOnlyList<string> InspectedRepos);

internal sealed record HuggingFaceParsedInput(
    string? Repository,
    string? SelectedFile,
    string? OllamaModel);

internal sealed record HuggingFaceReadmeFindings(
    IReadOnlyList<string> LinkedRepos,
    IReadOnlyList<(string Model, bool HasVision, long ApproxBytes, string? Note)> OllamaModels,
    IReadOnlyDictionary<string, (bool HasVision, string? Note)> FileNotes);

/// <summary>
/// Resolves a pasted Hugging Face URL (model card, GGUF repository, direct file link, or <c>ollama run</c> command)
/// into selectable GGUF and Ollama models ready to install into Hex Local AI.
/// </summary>
internal static partial class HuggingFaceModels
{
    private static readonly HttpClient SharedHttp = MakeClient();

    private static HttpClient MakeClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0";
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Hex", version));
        return client;
    }

    [GeneratedRegex(@"(?i)\bollama\s+(?:run|pull)\s+([a-z0-9._-]+(?:/[a-z0-9._-]+){0,2}(?::[a-z0-9._-]+)?)")]
    private static partial Regex OllamaCommandRegex();

    [GeneratedRegex(@"(?i)https?://(?:huggingface\.co|hf\.co)/([A-Za-z0-9._-]+/[A-Za-z0-9._-]+)(?:/[^\s\)""'<>]*)?")]
    private static partial Regex HfUrlRegex();

    [GeneratedRegex(@"-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SplitPartRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])((?:UD-)?(?:IQ|Q|TQ)\d(?:_[A-Z0-9]+)+|BF16|F16|F32|MXFP4(?:_MOE)?)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuantRegex();

    [GeneratedRegex(@"(?i)~?\s*(\d+(?:\.\d+)?)\s*(GB|GiB|MB|MiB)")]
    private static partial Regex ApproxSizeRegex();

    [GeneratedRegex(@"`([^`\r\n]+\.gguf)`", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BacktickGgufRegex();

    /// <summary>Parses a Hugging Face URL, <c>owner/repo</c>, or <c>ollama run ...</c> input.</summary>
    public static HuggingFaceParsedInput? ParseInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string text = raw.Trim();

        // Direct "ollama run ..." or "ollama pull ..." or "ollama:..."
        if (text.StartsWith("ollama:", StringComparison.OrdinalIgnoreCase))
        {
            string tag = text[7..].Trim();
            return tag.Length > 0 ? new HuggingFaceParsedInput(null, null, tag) : null;
        }
        Match ollamaMatch = OllamaCommandRegex().Match(text);
        if (ollamaMatch.Success && text.StartsWith("ollama", StringComparison.OrdinalIgnoreCase))
            return new HuggingFaceParsedInput(null, null, ollamaMatch.Groups[1].Value.Trim());

        // URL form: https://huggingface.co/owner/repo[/tree|blob|resolve/branch/...]
        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? uri)
            && (uri.Host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("www.huggingface.co", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("hf.co", StringComparison.OrdinalIgnoreCase)))
        {
            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // Skip /models/ prefix if someone pastes an API URL
            int start = segments.Length > 0 && segments[0].Equals("models", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (segments.Length - start < 2)
                return null;
            string owner = segments[start];
            string repo = segments[start + 1];
            if (owner is "datasets" or "spaces" or "docs" or "blog" or "api")
                return null;
            string? file = null;
            if (segments.Length - start >= 5 && segments[start + 2] is "blob" or "resolve" or "raw")
                file = Uri.UnescapeDataString(string.Join('/', segments[(start + 4)..]));
            return new HuggingFaceParsedInput($"{owner}/{repo}", file, null);
        }

        // Bare owner/repo (optionally with trailing slash or query)
        string bare = text.Split(['?', '#'], 2)[0].Trim('/');
        string[] parts = bare.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0].All(IsRepoChar) && parts[1].All(IsRepoChar))
            return new HuggingFaceParsedInput($"{parts[0]}/{parts[1]}", null, null);

        return null;
    }

    private static bool IsRepoChar(char c) => char.IsLetterOrDigit(c) || c is '.' or '-' or '_';

    /// <summary>Inspects a Hugging Face URL (or repo / Ollama command) and returns all installable models found.</summary>
    public static async Task<HuggingFaceInspection> InspectAsync(string input, HttpClient? http = null, CancellationToken cancel = default)
    {
        HuggingFaceParsedInput parsed = ParseInput(input)
            ?? throw new ArgumentException("Paste a Hugging Face URL (like https://huggingface.co/owner/repo), owner/repo, or ollama run command.");

        if (parsed.OllamaModel is { Length: > 0 } directOllama)
        {
            bool vision = LooksVision(directOllama);
            var option = new HuggingFaceInstallOption(
                HuggingFaceOptionKind.Ollama,
                "ollama:" + directOllama,
                directOllama,
                directOllama,
                null,
                0,
                vision,
                vision ? "Ollama model (vision)" : "Ollama model",
                [],
                OllamaModel: directOllama);
            return new HuggingFaceInspection(directOllama, directOllama, null, vision, [option], []);
        }

        HttpClient client = http ?? SharedHttp;
        string primaryRepo = parsed.Repository!;
        var inspectedRepos = new List<string> { primaryRepo };
        var options = new List<HuggingFaceInstallOption>();
        var seenOptionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        JsonObject? meta = await GetJsonObjectAsync(client, $"https://huggingface.co/api/models/{primaryRepo}", cancel).ConfigureAwait(false);
        string? baseModel = ExtractBaseModel(meta);
        bool repoSupportsVision = ExtractVisionFromMeta(meta) || LooksVision(primaryRepo);
        string? readme = await GetTextAsync(client, $"https://huggingface.co/{primaryRepo}/raw/main/README.md", cancel).ConfigureAwait(false);
        HuggingFaceReadmeFindings findings = ParseReadme(readme ?? string.Empty, primaryRepo);

        // 1. Inspect the pasted repo's own GGUF files
        List<HuggingFaceInstallOption> primaryGgufs = await InspectGgufRepoAsync(client, primaryRepo, baseModel, repoSupportsVision, findings.FileNotes, cancel).ConfigureAwait(false);
        AddUnique(options, seenOptionIds, primaryGgufs);

        // 2. Follow linked GGUF repositories mentioned on the model card (e.g. lukey03/Qwen3.5-9B-abliterated -> lukey03/Qwen3.5-9B-abliterated-GGUF)
        var candidateRepos = new List<string>();
        foreach (string linked in findings.LinkedRepos)
        {
            if (linked.Contains("gguf", StringComparison.OrdinalIgnoreCase)
                && !linked.Equals(primaryRepo, StringComparison.OrdinalIgnoreCase)
                && !candidateRepos.Contains(linked, StringComparer.OrdinalIgnoreCase))
                candidateRepos.Add(linked);
        }

        // If the pasted repo had no GGUFs and no GGUF link in its README, probe "{repo}-GGUF" first;
        // only fall back to community search if neither the repo nor its author's -GGUF repo has any GGUF files.
        if (primaryGgufs.Count == 0 && candidateRepos.Count == 0)
        {
            string directGuess = primaryRepo.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase) ? primaryRepo : primaryRepo + "-GGUF";
            if (!directGuess.Equals(primaryRepo, StringComparison.OrdinalIgnoreCase))
                candidateRepos.Add(directGuess);
        }

        var ollamaFound = new List<(string Model, bool HasVision, long ApproxBytes, string? Note)>(findings.OllamaModels);
        async Task InspectSubRepoAsync(string repo)
        {
            JsonObject? subMeta = await GetJsonObjectAsync(client, $"https://huggingface.co/api/models/{repo}", cancel).ConfigureAwait(false);
            if (subMeta is null)
                return;
            inspectedRepos.Add(repo);
            string? subBase = ExtractBaseModel(subMeta) ?? baseModel;
            bool subVision = repoSupportsVision || ExtractVisionFromMeta(subMeta) || LooksVision(repo);
            string? subReadme = await GetTextAsync(client, $"https://huggingface.co/{repo}/raw/main/README.md", cancel).ConfigureAwait(false);
            HuggingFaceReadmeFindings subFindings = ParseReadme(subReadme ?? string.Empty, repo);
            foreach (var om in subFindings.OllamaModels)
            {
                if (!ollamaFound.Any(existing => existing.Model.Equals(om.Model, StringComparison.OrdinalIgnoreCase)))
                    ollamaFound.Add(om);
            }

            List<HuggingFaceInstallOption> subGgufs = await InspectGgufRepoAsync(client, repo, subBase, subVision, subFindings.FileNotes, cancel).ConfigureAwait(false);
            AddUnique(options, seenOptionIds, subGgufs);
        }

        foreach (string repo in candidateRepos.Take(3))
            await InspectSubRepoAsync(repo).ConfigureAwait(false);

        if (options.Count == 0)
        {
            string shortName = primaryRepo.Contains('/') ? primaryRepo[(primaryRepo.IndexOf('/') + 1)..] : primaryRepo;
            List<string> searched = await SearchGgufReposAsync(client, shortName, cancel).ConfigureAwait(false);
            foreach (string found in searched.Take(3))
            {
                if (!found.Equals(primaryRepo, StringComparison.OrdinalIgnoreCase)
                    && !inspectedRepos.Contains(found, StringComparer.OrdinalIgnoreCase))
                    await InspectSubRepoAsync(found).ConfigureAwait(false);
            }
        }

        // 3. Add Ollama models discovered on the model page / GGUF page
        foreach (var (model, vision, approxBytes, note) in ollamaFound)
        {
            string id = "ollama:" + model;
            if (!seenOptionIds.Add(id))
                continue;
            options.Add(new HuggingFaceInstallOption(
                HuggingFaceOptionKind.Ollama,
                id,
                model,
                primaryRepo,
                null,
                approxBytes,
                vision,
                note ?? (vision ? "Ollama (vision)" : "Ollama"),
                [],
                OllamaModel: model));
        }

        // 4. Sort: selected file first, then GGUF vision/recommended quants, then Ollama
        string? selectedFile = parsed.SelectedFile;
        options.Sort((a, b) => CompareOptions(a, b, selectedFile));

        bool anyVision = repoSupportsVision || options.Any(o => o.HasVision);
        string title = primaryRepo.Contains('/') ? primaryRepo[(primaryRepo.IndexOf('/') + 1)..] : primaryRepo;
        return new HuggingFaceInspection(primaryRepo, title, baseModel, anyVision, options, inspectedRepos);
    }

    private static void AddUnique(List<HuggingFaceInstallOption> into, HashSet<string> seen, IEnumerable<HuggingFaceInstallOption> items)
    {
        foreach (HuggingFaceInstallOption item in items)
        {
            if (seen.Add(item.Id))
                into.Add(item);
        }
    }

    private static int CompareOptions(HuggingFaceInstallOption a, HuggingFaceInstallOption b, string? selectedFile)
    {
        if (!string.IsNullOrEmpty(selectedFile))
        {
            bool aSel = a.Parts.Any(p => p.RemotePath.Equals(selectedFile, StringComparison.OrdinalIgnoreCase));
            bool bSel = b.Parts.Any(p => p.RemotePath.Equals(selectedFile, StringComparison.OrdinalIgnoreCase));
            if (aSel != bSel) return aSel ? -1 : 1;
        }
        if (a.Kind != b.Kind)
            return a.Kind == HuggingFaceOptionKind.Gguf ? -1 : 1;
        if (a.HasVision != b.HasVision)
            return a.HasVision ? -1 : 1;
        int qa = QuantPriority(a.Quant), qb = QuantPriority(b.Quant);
        if (qa != qb)
            return qa.CompareTo(qb);
        return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
    }

    private static int QuantPriority(string? quant)
    {
        if (string.IsNullOrEmpty(quant)) return 50;
        string q = quant.ToUpperInvariant();
        if (q.Contains("Q4_K_XL") || q.Contains("Q4_K_M")) return 1;
        if (q.Contains("Q5_K_M") || q.Contains("Q5_K_XL")) return 2;
        if (q.Contains("Q6_K")) return 3;
        if (q.Contains("Q8_0")) return 4;
        if (q.Contains("Q4_K_S") || q.Contains("IQ4")) return 5;
        if (q.Contains("Q3_K")) return 6;
        if (q.Contains("Q2_K")) return 7;
        if (q is "BF16" or "F16") return 20;
        if (q == "F32") return 30;
        return 10;
    }

    /// <summary>Parses a Hugging Face model card README for linked repos, Ollama commands, and per-file vision notes.</summary>
    internal static HuggingFaceReadmeFindings ParseReadme(string markdown, string sourceRepo)
    {
        var linkedRepos = new List<string>();
        var seenRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sourceRepo };
        var ollama = new List<(string Model, bool HasVision, long ApproxBytes, string? Note)>();
        var seenOllama = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileNotes = new Dictionary<string, (bool HasVision, string? Note)>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(markdown))
            return new HuggingFaceReadmeFindings(linkedRepos, ollama, fileNotes);

        foreach (Match m in HfUrlRegex().Matches(markdown))
        {
            string repo = m.Groups[1].Value.TrimEnd('.', ',', ';', ')');
            string owner = repo.Split('/')[0];
            if (owner is "datasets" or "spaces" or "docs" or "blog" or "api")
                continue;
            if (seenRepos.Add(repo))
                linkedRepos.Add(repo);
        }

        string[] lines = markdown.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string prev = i > 0 ? lines[i - 1] : string.Empty;

            // Detect ollama run / pull commands on this line
            foreach (Match m in OllamaCommandRegex().Matches(line))
            {
                string model = m.Groups[1].Value.Trim().TrimEnd('`', '.', ',', ';', ')');
                if (model.Length == 0 || !seenOllama.Add(model))
                    continue;
                string context = prev + " " + line;
                bool vision = LooksVision(model) || context.Contains("vision", StringComparison.OrdinalIgnoreCase);
                long approx = ParseApproxBytes(line);
                string? note = ExtractTableBestFor(line) ?? (vision ? "Ollama with vision" : "Ollama text-only");
                ollama.Add((model, vision, approx, note));
            }

            // Detect GGUF filename descriptions in markdown tables / bullet lists
            foreach (Match gm in BacktickGgufRegex().Matches(line))
            {
                string file = Path.GetFileName(gm.Groups[1].Value.Trim());
                if (file.Length == 0 || fileNotes.ContainsKey(file))
                    continue;
                bool vision = LooksVision(file) || (line.Contains("vision", StringComparison.OrdinalIgnoreCase) && !line.Contains("no vision", StringComparison.OrdinalIgnoreCase) && !line.Contains("text-only", StringComparison.OrdinalIgnoreCase));
                string? desc = ExtractTableBestFor(line);
                fileNotes[file] = (vision, desc);
            }
        }

        return new HuggingFaceReadmeFindings(linkedRepos, ollama, fileNotes);
    }

    private static string? ExtractTableBestFor(string line)
    {
        if (!line.Contains('|'))
            return null;
        string[] cells = [.. line.Split('|', StringSplitOptions.TrimEntries).Where(c => c.Length > 0)];
        if (cells.Length < 2)
            return null;
        string last = cells[^1].Replace("**", "").Replace("`", "").Trim();
        return last.Length is > 0 and <= 120 ? last : null;
    }

    private static long ParseApproxBytes(string line)
    {
        Match m = ApproxSizeRegex().Match(line);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            return 0;
        string unit = m.Groups[2].Value.ToUpperInvariant();
        return unit switch
        {
            "GB" or "GIB" => (long)(value * 1e9),
            "MB" or "MIB" => (long)(value * 1e6),
            _ => 0,
        };
    }

    private static async Task<List<HuggingFaceInstallOption>> InspectGgufRepoAsync(
        HttpClient client,
        string repo,
        string? baseModel,
        bool repoVision,
        IReadOnlyDictionary<string, (bool HasVision, string? Note)> fileNotes,
        CancellationToken cancel)
    {
        JsonArray? tree = await GetJsonArrayAsync(client, $"https://huggingface.co/api/models/{repo}/tree/main?recursive=true", cancel).ConfigureAwait(false);
        if (tree is null)
            return [];
        return ParseTree(repo, tree, baseModel, repoVision, fileNotes);
    }

    /// <summary>Turns a Hugging Face <c>/tree/main</c> JSON array into grouped GGUF install options with optional mmproj projectors.</summary>
    internal static List<HuggingFaceInstallOption> ParseTree(
        string repo,
        JsonArray tree,
        string? baseModel,
        bool repoVision,
        IReadOnlyDictionary<string, (bool HasVision, string? Note)>? fileNotes = null)
    {
        var rawFiles = new List<(string Path, long Size, string? Sha256)>();
        foreach (JsonNode? entry in tree)
        {
            if (entry is not JsonObject obj)
                continue;
            string? path = obj["path"]?.GetValue<string>();
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                continue;
            long size = obj["lfs"]?["size"]?.GetValue<long>() ?? obj["size"]?.GetValue<long>() ?? 0;
            string? sha = obj["lfs"]?["oid"]?.GetValue<string>();
            rawFiles.Add((path, size, sha));
        }

        if (rawFiles.Count == 0)
            return [];

        // Separate mmproj vision projectors from language model GGUFs; skip standalone MTP speculative draft heads (mtp-*.gguf)
        List<(string Path, long Size, string? Sha256)> projectors =
            [.. rawFiles.Where(f => LocalModelProjectors.IsProjectorFile(f.Path)).OrderBy(f => LocalModelProjectors.ProjectorRank(f.Path)).ThenBy(f => f.Size)];
        List<(string Path, long Size, string? Sha256)> modelFiles =
            [.. rawFiles.Where(f => !LocalModelProjectors.IsProjectorFile(f.Path)
                && !Path.GetFileName(f.Path).StartsWith("mtp-", StringComparison.OrdinalIgnoreCase))];

        HuggingFaceFilePart? repoProjector = projectors.Count > 0
            ? new HuggingFaceFilePart(
                projectors[0].Path,
                LocalModelProjectors.ScopedFileName(repo, projectors[0].Path),
                projectors[0].Size,
                projectors[0].Sha256,
                ResolveUrl(repo, projectors[0].Path))
            : null;

        // Known catalog fallback projector for multimodal base models whose GGUF repo omits mmproj (e.g. Qwen3.5-9B derivatives)
        HuggingFaceFilePart? baseFallbackProjector = repoProjector is null ? KnownBaseProjector(repo, baseModel) : null;

        // Group split files (foo-00001-of-00003.gguf, foo-00002-of-00003.gguf) into one installable entry
        var groups = new Dictionary<string, List<(string Path, long Size, string? Sha256, int PartNum)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in modelFiles)
        {
            Match split = SplitPartRegex().Match(file.Path);
            string groupKey = split.Success ? file.Path[..split.Index] + ".gguf" : file.Path;
            int partNum = split.Success ? int.Parse(split.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
            if (!groups.TryGetValue(groupKey, out var list))
                groups[groupKey] = list = [];
            list.Add((file.Path, file.Size, file.Sha256, partNum));
        }

        var results = new List<HuggingFaceInstallOption>();
        foreach (var (groupKey, partEntries) in groups)
        {
            partEntries.Sort((x, y) => x.PartNum.CompareTo(y.PartNum));
            List<HuggingFaceFilePart> parts =
            [
                .. partEntries.Select(p => new HuggingFaceFilePart(
                    p.Path,
                    Path.GetFileName(p.Path),
                    p.Size,
                    p.Sha256,
                    ResolveUrl(repo, p.Path)))
            ];

            string fileName = Path.GetFileName(groupKey);
            string? quant = QuantOf(fileName);
            long totalSize = parts.Sum(p => p.Size);

            (bool HasVision, string? Note)? fileNote = null;
            if (fileNotes is not null && fileNotes.TryGetValue(fileName, out var foundNote))
                fileNote = foundNote;

            bool textOnlyExplicit = fileNote?.Note is { } n && (n.Contains("text-only", StringComparison.OrdinalIgnoreCase) || n.Contains("no vision", StringComparison.OrdinalIgnoreCase));
            bool fileLooksVision = LooksVision(fileName) || (fileNote?.HasVision == true);
            // Some repos (e.g. lukey03/Qwen3.5-9B-abliterated-GGUF) publish an Ollama-only merged "*-vision-*.gguf"
            // that llama.cpp cannot load (rope.dimension_sections length 3), while their standard GGUF works in llama.cpp
            // with the base model's separate mmproj projector.
            bool ollamaMergedVision = repoProjector is null && baseFallbackProjector is not null && fileName.Contains("-vision-", StringComparison.OrdinalIgnoreCase);
            if (ollamaMergedVision)
                continue;

            HuggingFaceFilePart? projector = null;
            if (repoProjector is not null && !textOnlyExplicit)
                projector = repoProjector;
            else if (baseFallbackProjector is not null)
                projector = baseFallbackProjector;

            bool hasVision = projector is not null || (fileLooksVision && !textOnlyExplicit);
            string note = projector is not null && repoProjector is null
                ? $"GGUF + {projector.LocalFileName} vision projector · {repo}"
                : fileNote?.Note is { Length: > 0 } cardDesc
                    ? $"{cardDesc} · {repo}"
                    : projector is not null
                        ? $"GGUF + vision projector · {repo}"
                        : parts.Count > 1
                            ? $"{parts.Count}-part GGUF · {repo}"
                            : $"GGUF · {repo}";

            results.Add(new HuggingFaceInstallOption(
                HuggingFaceOptionKind.Gguf,
                $"hf:{repo}/{groupKey}",
                fileName,
                repo,
                quant,
                totalSize,
                hasVision,
                note,
                parts,
                projector));
        }

        return results;
    }

    private static HuggingFaceFilePart? KnownBaseProjector(string repo, string? baseModel)
    {
        string combined = (repo + " " + (baseModel ?? "")).ToLowerInvariant();
        if (combined.Contains("qwen3.5-9b") || combined.Contains("qwen35-9b"))
        {
            if (LlamaCppModels.Find("qwen3.5-9b") is { HasMmproj: true } qwen)
                return new HuggingFaceFilePart(qwen.MmprojFile, qwen.MmprojLocalName, qwen.MmprojSize, qwen.MmprojSha256, qwen.MmprojUrl);
        }
        return null;
    }

    private static string ResolveUrl(string repo, string path)
    {
        string encodedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        return $"https://huggingface.co/{repo}/resolve/main/{encodedPath}";
    }

    private static string? QuantOf(string fileName)
    {
        Match m = QuantRegex().Match(Path.GetFileNameWithoutExtension(fileName));
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static bool LooksVision(string text)
    {
        string lower = text.ToLowerInvariant();
        return lower.Contains("vision") || lower.Contains("-vl") || lower.Contains("_vl") || lower.Contains("multimodal") || lower.Contains("llava") || lower.Contains("pixtral");
    }

    private static string? ExtractBaseModel(JsonObject? meta)
    {
        if (meta is null)
            return null;
        JsonNode? cardBase = meta["cardData"]?["base_model"];
        if (cardBase is JsonValue v && v.TryGetValue<string>(out string? single))
            return single;
        if (cardBase is JsonArray arr && arr.Count > 0 && arr[0] is JsonValue first && first.TryGetValue<string>(out string? firstStr))
            return firstStr;
        if (meta["tags"] is JsonArray tags)
        {
            foreach (JsonNode? tag in tags)
            {
                if (tag?.GetValue<string>() is { } t && t.StartsWith("base_model:", StringComparison.OrdinalIgnoreCase))
                    return t["base_model:".Length..].TrimStart(':');
            }
        }
        return null;
    }

    private static bool ExtractVisionFromMeta(JsonObject? meta)
    {
        if (meta is null)
            return false;
        string? pipeline = meta["pipeline_tag"]?.GetValue<string>();
        if (pipeline is "image-text-to-text" or "visual-question-answering" or "any-to-any")
            return true;
        if (meta["tags"] is JsonArray tags)
        {
            foreach (JsonNode? tag in tags)
            {
                if (tag?.GetValue<string>() is { } t
                    && (t.Equals("vision", StringComparison.OrdinalIgnoreCase)
                        || t.Equals("multimodal", StringComparison.OrdinalIgnoreCase)
                        || t.Equals("image-text-to-text", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        return false;
    }

    private static async Task<List<string>> SearchGgufReposAsync(HttpClient client, string query, CancellationToken cancel)
    {
        string url = $"https://huggingface.co/api/models?search={Uri.EscapeDataString(query)}&filter=gguf&sort=downloads&limit=4";
        JsonArray? list = await GetJsonArrayAsync(client, url, cancel).ConfigureAwait(false);
        var repos = new List<string>();
        if (list is null)
            return repos;
        foreach (JsonNode? item in list)
        {
            if (item?["id"]?.GetValue<string>() is { Length: > 0 } id)
                repos.Add(id);
        }
        return repos;
    }

    private static async Task<JsonObject?> GetJsonObjectAsync(HttpClient client, string url, CancellationToken cancel)
    {
        try
        {
            using HttpResponseMessage resp = await client.GetAsync(url, cancel).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
            string body = await resp.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private static async Task<JsonArray?> GetJsonArrayAsync(HttpClient client, string url, CancellationToken cancel)
    {
        try
        {
            using HttpResponseMessage resp = await client.GetAsync(url, cancel).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
            string body = await resp.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            return JsonNode.Parse(body) as JsonArray;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private static async Task<string?> GetTextAsync(HttpClient client, string url, CancellationToken cancel)
    {
        try
        {
            using HttpResponseMessage resp = await client.GetAsync(url, cancel).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
            return await resp.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }
}
