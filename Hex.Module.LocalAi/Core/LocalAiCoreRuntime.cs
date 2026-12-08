using Hex.Core;

namespace Hex.Module.LocalAi;

internal sealed class LocalAiCoreRuntime : ILocalAiCoreRuntime
{
    public static readonly LocalAiCoreRuntime Instance = new();

    private static string? LlamaCppInstalled(HexSettings settings, LlamaCppModel model)
    {
        settings.IncrementLlamaCppDiskChecks();
        string? beside = settings.LlamaCppModel.Length > 0 ? Path.GetDirectoryName(settings.LlamaCppModel) : null;
        foreach (string? folder in new[] { settings.LlamaCppModelsInForce, beside })
        {
            if (string.IsNullOrEmpty(folder))
                continue;
            string path = Path.Combine(folder, model.File);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    private static bool SameFile(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PlatformPaths.Comparison); }
        catch (ArgumentException) { return string.Equals(a, b, PlatformPaths.Comparison); }
    }

    public int IncrementDiskCheckCount(HexSettings settings) => settings.IncrementLlamaCppDiskChecks();

    public void MigrateLocalAi(HexSettings settings)
    {
        if (settings.LocalAiPredictModel.Length == 0)
            settings.LocalAiPredictModel = settings.EditPredictionsProvider == HexSettings.LLAMACPP
                ? (settings.LlamaCppModel.Length > 0 ? LocalModelLibrary.FileId(settings.LlamaCppModel) : string.Empty)
                : (settings.EditPredictionsModel.Length > 0 ? "ollama:" + settings.EditPredictionsModel : string.Empty);
        if (settings.LocalAiChatModel.Length == 0)
            settings.LocalAiChatModel = IdOfName(settings, settings.AiEditModel);
        MirrorLocalAi(settings);
    }

    public string IdOfName(HexSettings settings, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return string.Empty;
        if (name.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ollama:", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("catalog:", StringComparison.OrdinalIgnoreCase))
            return name;
        LlamaCppModel? catalog = LlamaCppModels.All.FirstOrDefault(model =>
            string.Equals(model.Id, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(model.Title, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(model.File, name, StringComparison.OrdinalIgnoreCase));
        if (catalog is not null)
            return LlamaCppInstalled(settings, catalog) is { } file ? LocalModelLibrary.FileId(file) : "catalog:" + catalog.Id;
        if (name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || name.Contains('\\') || name.Contains('/'))
            return LocalModelLibrary.FileId(name);
        return settings.EditPredictionsProvider == HexSettings.LLAMACPP ? string.Empty : "ollama:" + name;
    }

    public string? LocalAiFileOf(HexSettings settings, string id)
    {
        if (LocalModelLibrary.PathOfId(id) is { } path)
        {
            if (LocalModelLibrary.Shared.Find(id)?.Path is { } scanned && File.Exists(scanned))
                return scanned;
            return path;
        }
        if (id.StartsWith("catalog:", StringComparison.OrdinalIgnoreCase) && LlamaCppModels.Find(id[8..]) is { } catalog)
            return LlamaCppInstalled(settings, catalog);
        return null;
    }

    public void MirrorLocalAi(HexSettings settings)
    {
        if (settings.EditPredictionsProvider != HexSettings.LLAMACPP)
            return;
        if (settings.LocalAiPredictModel.Length > 0 && LocalAiFileOf(settings, settings.LocalAiPredictModel) is { } code
            && File.Exists(code) && !SameFile(code, settings.LlamaCppModel))
            settings.LlamaCppModel = code;
        if (settings.LocalAiChatModel.Length == 0)
            return;
        if (LocalModelLibrary.SameId(settings.LocalAiChatModel, settings.LocalAiPredictModel))
        {
            settings.AiEditModel = string.Empty;
            return;
        }
        string named = settings.LocalAiChatModel;
        if (LocalAiFileOf(settings, settings.LocalAiChatModel) is { } chat)
            named = LlamaCppModels.OfFile(chat)?.Id ?? chat;
        else if (settings.LocalAiChatModel.StartsWith("catalog:", StringComparison.OrdinalIgnoreCase))
            named = settings.LocalAiChatModel[8..];
        settings.AiEditModel = named;
    }

    public PredictionTuning TuningFor(HexSettings settings, LocalAiRole role)
    {
        PredictionTuning global = settings.EditPredictionsTuning;
        if (settings.EditPredictionsProvider != HexSettings.LLAMACPP)
            return global;
        LocalAiRoleModels roles = LocalAiRoles.Resolve(settings, LocalModelLibrary.Shared);
        LocalModel? model = role == LocalAiRole.Predict ? roles.Predict : roles.Chat;
        return model is null ? global : LocalModelPresets.Tuning(LocalModelPresets.For(model, settings), global).Clamped();
    }

    public bool CodeModelChats(HexSettings settings)
    {
        if (settings.EditPredictionsProvider == HexSettings.LLAMACPP && LlamaCppModels.OfFile(settings.LlamaCppModel) is { } known)
            return known.Chats;
        string format = settings.EditPredictionsPromptFormat.Trim().ToLowerInvariant();
        if (format is "" or "infer")
            format = (settings.EditPredictionsProvider == HexSettings.LLAMACPP
                ? Path.GetFileName(settings.LlamaCppModel)
                : settings.EditPredictionsModel)
                .ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(".", "")
                .Contains("zeta2", StringComparison.Ordinal) ? "zeta2" : "other";
        return format is not ("zeta2" or "zeta21");
    }

    public string? LlamaCppEditFile(HexSettings settings)
    {
        if (settings.EditPredictionsProvider != HexSettings.LLAMACPP || settings.LlamaCppModel.Length == 0)
            return null;
        string? file;
        if (settings.AiEditModel.Length > 0)
            file = LlamaCppEditFileNamed(settings, settings.AiEditModel);
        else if (CodeModelChats(settings))
            return null;
        else
            file = LlamaCppModels.EditModels.Select(model => LlamaCppInstalled(settings, model)).FirstOrDefault(found => found is not null);
        return file is not null && !SameFile(file, settings.LlamaCppModel) ? file : null;
    }

    public string LlamaCppEditFileNamed(HexSettings settings, string name)
    {
        if (LlamaCppModels.Find(name) is { } catalog)
            return LlamaCppInstalled(settings, catalog) ?? Path.Combine(settings.LlamaCppModelsInForce, catalog.File);
        return name;
    }

    public string LlamaCppEditAlias(HexSettings settings, string file)
    {
        string name = LlamaCppModels.OfFile(file)?.Id ?? Path.GetFileNameWithoutExtension(file) + "-edit";
        return string.Equals(name, settings.LlamaCppAlias, StringComparison.Ordinal) ? name + "-edit" : name;
    }

    public IReadOnlyList<(string Alias, string Path)> LlamaCppOthers(HexSettings settings)
    {
        var found = new List<(string Alias, string Path)>();
        if (settings.LlamaCppModel.Length == 0)
            return found;
        foreach (LlamaCppModel model in LlamaCppModels.All)
        {
            if (!model.Chats || LlamaCppInstalled(settings, model) is not { } file || SameFile(file, settings.LlamaCppModel))
                continue;
            if (found.Any(other => SameFile(other.Path, file)))
                continue;
            found.Add((model.Id, file));
        }
        foreach (LocalModel model in LocalModelLibrary.Shared.Models)
        {
            if (model.Path is not { } file || model.Source is not (LocalModelSource.File or LocalModelSource.LmStudio)
                || !model.Caps.HasFlag(LocalModelCaps.Chat) || model.Gguf?.LlamaCppIncompatible == true || !File.Exists(file)
                || SameFile(file, settings.LlamaCppModel) || found.Any(other => SameFile(other.Path, file)))
                continue;
            string name = model.CatalogId ?? Path.GetFileNameWithoutExtension(file);
            if (found.Any(other => other.Alias == name))
                continue;
            found.Add((name, file));
        }
        return found;
    }

    public LlamaCppServerConfig? BuildLlamaCppConfig(HexSettings settings)
    {
        if (settings.LlamaCppServer.Length == 0 || settings.LlamaCppModel.Length == 0)
            return null;
        string? edit = LlamaCppEditFile(settings);
        string alias = settings.LlamaCppAlias.Length > 0 ? settings.LlamaCppAlias : "local";
        string? editAlias = edit is null ? null : LlamaCppEditAlias(settings, edit);
        IReadOnlyList<(string Alias, string Path)> others = LlamaCppOthers(settings);
        var presets = new Dictionary<string, LocalModelPreset>(StringComparer.Ordinal);
        var mmprojs = new Dictionary<string, string>(StringComparer.Ordinal);
        void Preset(string name, string file)
        {
            LocalModel? model = LocalAiRoles.Lookup(settings, LocalModelLibrary.Shared, LocalModelLibrary.FileId(file));
            if (!presets.ContainsKey(name) && model is not null)
                presets[name] = LocalModelPresets.For(model, settings);
            if (!mmprojs.ContainsKey(name))
            {
                string? projector = model?.MmprojPath
                    ?? LocalModelProjectors.Find(file, LlamaCppModels.OfFile(file), model?.Gguf, settings.LlamaCppModelsInForce);
                if (!string.IsNullOrEmpty(projector))
                    mmprojs[name] = projector;
            }
        }
        Preset(alias, settings.LlamaCppModel);
        if (edit is not null && editAlias is not null)
            Preset(editAlias, edit);
        foreach ((string other, string file) in others)
            Preset(other, file);
        return new LlamaCppServerConfig(settings.LlamaCppServer, settings.LlamaCppModel, alias, settings.LlamaCppPort,
            settings.LlamaCppContext, settings.LlamaCppOffload, settings.LlamaCppExtraArgs, edit, editAlias, others, presets,
            mmprojs.Count > 0 ? mmprojs : null);
    }
}
