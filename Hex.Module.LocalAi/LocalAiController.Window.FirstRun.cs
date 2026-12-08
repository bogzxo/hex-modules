using Hex.Dawn;

namespace Hex.Module.LocalAi;

// The four-step first run is retired (docs/local-ai-window-plan.md, 2): the setup gallery is the first run, see
// LocalAiController.Window.Setups.cs. What stays is what a role's model does to the engine's own settings.
internal sealed partial class LocalAiController
{
    // The engine's own settings made to match the model of the Predictions role (the server's model file and alias, Ollama's model name)
    private void ApplyPredictModel(LocalModel predict) => ApplyPredictModel(settings, predict);

    /// <summary>Updates engine and prediction provider settings to match the selected Predictions model.</summary>
    internal static void ApplyPredictModel(HexSettings settings, LocalModel predict)
    {
        if (predict.Source == LocalModelSource.Ollama)
        {
            settings.LocalAiEngine = HexSettings.LOCAL_AI_OLLAMA;
            settings.EditPredictionsProvider = PredictionProviders.OLLAMA;
            settings.EditPredictionsModel = predict.Id.StartsWith("ollama:", StringComparison.OrdinalIgnoreCase) ? predict.Id[7..] : predict.Name;
            settings.EditPredictionsPromptFormat = PredictionFormats.INFER;
            if (string.IsNullOrWhiteSpace(settings.EditPredictionsApiUrl) || settings.EditPredictionsApiUrl == HexSettings.OLLAMA_OPENAI_URL)
                settings.EditPredictionsApiUrl = HexSettings.OLLAMA_URL;
            return;
        }
        settings.LocalAiEngine = HexSettings.LOCAL_AI_LLAMACPP;
        settings.EditPredictionsProvider = PredictionProviders.LLAMACPP;
        // A model downloaded a moment ago may not be in the library's scan yet: its file is looked for by its id as well
        if ((predict.Path ?? settings.LocalAiFileOf(predict.Id)) is { } path && File.Exists(path))
        {
            settings.LlamaCppModel = path;
            settings.LlamaCppAlias = predict.CatalogId ?? Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        }
        settings.EditPredictionsPromptFormat = predict.CatalogId is { } catalogId && LlamaCppModels.Find(catalogId) is { } known ? known.PromptFormat : PredictionFormats.INFER;
        settings.MirrorLocalAi();
    }
}
