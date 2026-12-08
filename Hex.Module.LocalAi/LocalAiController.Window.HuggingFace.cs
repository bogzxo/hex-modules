using System.Globalization;
using System.Numerics;

using Hex.Dawn;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.LocalAi;

// The "Install from Hugging Face" card on the Models page: paste any Hugging Face model or GGUF URL (or ollama run
// command), inspect all GGUF files, vision projectors and Ollama tags found on the page, and install any of them.
internal sealed partial class LocalAiController
{
    private string localAiHfUrl = string.Empty;
    private bool localAiHfLoading;
    private string? localAiHfError;
    private HuggingFaceInspection? localAiHfResult;
    private int localAiHfTicket;

    private void DrawLocalAiHuggingFace(StackPanel body)
    {
        StackPanel card = LocalAiCard(body, accent: localAiHfResult is not null);
        card.Add(new Label { Text = $"[b]{UIRichText.Literal(Said("local_ai.hf_heading"))}[/b]", TextScale = LINK_TEXT, Anchor = Origin.Left, Pivot = Origin.Left });
        card.Add(LinkLine(Said("local_ai.hf_hint")));

        bool hasClear = localAiHfResult is not null || localAiHfError is not null;
        StackPanel inputRow = card.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8, Fill = UIFill.Horizontal, Size = new Vector2(0, LINK_ROW) });
        var urlBox = inputRow.Add(new TextBox
        {
            Text = localAiHfUrl,
            Placeholder = Said("local_ai.hf_placeholder"),
            Size = new Vector2(MathF.Max(180, LocalAiRowWidth(hasClear ? 310 : 210)), LINK_ROW),
            Anchor = Origin.Left,
            Pivot = Origin.Left,
        });
        urlBox.OnChanged = typed => localAiHfUrl = typed;
        urlBox.OnSubmitted = typed =>
        {
            localAiHfUrl = typed;
            InspectHuggingFaceUrl(typed);
        };

        Button find = inputRow.Add(LinkButton(Said("local_ai.hf_find"), "search", () => InspectHuggingFaceUrl(urlBox.Text)));
        find.Primary = true;
        find.Enabled = !localAiHfLoading;
        if (localAiHfResult is not null || localAiHfError is not null)
        {
            inputRow.Add(LinkButton(Said("local_ai.hf_clear"), "close", () =>
            {
                localAiHfResult = null;
                localAiHfError = null;
                localAiHfLoading = false;
                RefreshLlamaSetup();
            }));
        }

        if (localAiHfLoading)
        {
            card.Add(LinkLine("$(loading~spin) " + Said("local_ai.hf_loading")));
            return;
        }

        if (localAiHfError is { Length: > 0 } problem)
        {
            LocalAiNotice(card, "error", problem, UIBadgeTone.Danger);
            return;
        }

        if (localAiHfResult is not { } result)
            return;

        if (result.Options.Count == 0)
        {
            LocalAiNotice(card, "info", Said("local_ai.hf_none", ("repo", result.Source)), UIBadgeTone.Warning);
            return;
        }

        string reposList = result.InspectedRepos.Count > 1 ? string.Join(" · ", result.InspectedRepos) : result.Source;
        card.Add(LinkLine(Said("local_ai.hf_found", ("count", result.Options.Count.ToString(CultureInfo.InvariantCulture)), ("repos", reposList))));

        LocalModelLibrary library = LocalModelLibrary.Shared;
        string modelsFolder = settings.LlamaCppModelsInForce;
        long vram = LocalModelLibrary.VramBytes();

        foreach (HuggingFaceInstallOption option in result.Options)
        {
            bool installed = IsHuggingFaceOptionInstalled(option, library, modelsFolder);
            string workKey = option.Kind == HuggingFaceOptionKind.Ollama
                ? OLLAMA_PULL_WORK + option.OllamaModel
                : HF_DOWNLOAD_WORK + option.Id;
            bool going = Context.Work.Find(workKey) is not null;

            StackPanel row = card.Add(new Panel
            {
                Color = Skin?.Palette.Field,
                Fill = UIFill.Horizontal,
                Radius = 6,
                Padding = new UIEdges(8, 6, 8, 6),
            }).Add(new StackPanel { Spacing = 3, Fill = UIFill.Horizontal, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft });

            StackPanel top = row.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 6, Fill = UIFill.Horizontal, Size = new Vector2(0, 26) });
            top.Add(new Label { Text = $"[b]{UIRichText.Literal(option.Title)}[/b]", TextScale = LINK_SMALL, Anchor = Origin.Left, Pivot = Origin.Left });

            var chips = new List<Badge>();
            chips.Add(LocalAiBadge(option.Kind == HuggingFaceOptionKind.Ollama ? "Ollama" : "GGUF",
                option.Kind == HuggingFaceOptionKind.Ollama ? UIBadgeTone.Info : UIBadgeTone.Neutral));
            if (option.HasVision)
                chips.Add(LocalAiBadge(Said("local_ai.cap_vision"), UIBadgeTone.Success, Said("local_ai.cap_vision_help")));
            if (option.Quant is { Length: > 0 } quant)
                chips.Add(LocalAiBadge(quant, UIBadgeTone.Neutral));
            if (option.TotalSize > 0)
            {
                string sizeText = option.Projector is { Size: > 0 } proj
                    ? $"{LocalAiSetupFlow.SizeText(option.TotalSize)} + {LocalAiSetupFlow.SizeText(proj.Size)} vision"
                    : LocalAiSetupFlow.SizeText(option.TotalSize);
                chips.Add(LocalAiBadge(sizeText, UIBadgeTone.Neutral));
                if (vram > 0)
                {
                    LocalModelFit fit = LocalModelLibrary.FitOf(option.TotalWithProjector, null, 32768, vram);
                    if (fit == LocalModelFit.Fits) chips.Add(LocalAiBadge(Said("local_ai.fit_fits"), UIBadgeTone.Success));
                    else if (fit == LocalModelFit.Tight) chips.Add(LocalAiBadge(Said("local_ai.fit_tight"), UIBadgeTone.Warning));
                    else if (fit == LocalModelFit.TooBig) chips.Add(LocalAiBadge(Said("local_ai.fit_toobig"), UIBadgeTone.Danger));
                }
            }
            if (installed)
                chips.Add(LocalAiBadge(Said("local_ai.hf_installed"), UIBadgeTone.Success));
            LocalAiAddBadges(top, chips, LocalAiTextWidth(option.Title, 7.2f, 28), inset: 64);

            if (!string.IsNullOrWhiteSpace(option.Note))
                row.Add(new Label { Text = UIRichText.Literal(option.Note), TextScale = LINK_SMALL, Dim = true, Align = Origin.TopLeft, Anchor = Origin.TopLeft, Pivot = Origin.TopLeft, Wrap = true, Fill = UIFill.Horizontal });

            StackPanel actions = LinkActionRow(row);
            string buttonText;
            if (installed)
                buttonText = Said("local_ai.hf_installed");
            else if (option.Kind == HuggingFaceOptionKind.Ollama)
                buttonText = Said("local_ai.hf_pull_ollama");
            else
            {
                bool hasPart = option.Parts.Any(p => File.Exists(Path.Combine(modelsFolder, p.LocalFileName + ".part")));
                buttonText = hasPart
                    ? Said("llamacpp.model_resume", ("size", (option.TotalWithProjector / 1e9).ToString("0.0", CultureInfo.InvariantCulture)))
                    : Said("local_ai.hf_install", ("size", (option.TotalWithProjector / 1e9).ToString("0.0", CultureInfo.InvariantCulture)));
            }

            Button install = actions.Add(LinkButton(buttonText, installed ? "pass-filled" : "cloud-download", () => DownloadHuggingFaceOption(option)));
            install.Primary = !installed && option.HasVision;
            install.Enabled = !installed && !going;
            LlamaWorkRow(row, workKey);
        }
    }

    private void InspectHuggingFaceUrl(string raw)
    {
        string trimmed = raw.Trim();
        localAiHfUrl = trimmed;
        if (trimmed.Length == 0)
        {
            localAiHfError = Said("local_ai.hf_empty");
            localAiHfResult = null;
            RefreshLlamaSetup();
            return;
        }

        int mine = ++localAiHfTicket;
        localAiHfLoading = true;
        localAiHfError = null;
        localAiHfResult = null;
        RefreshLlamaSetup();

        _ = Task.Run(async () =>
        {
            HuggingFaceInspection? result = null;
            string? problem = null;
            try
            {
                result = await HuggingFaceModels.InspectAsync(trimmed).ConfigureAwait(false);
            }
            catch (Exception e) when (e is ArgumentException or HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                problem = e.Message;
            }
            PostLink(() =>
            {
                if (mine != localAiHfTicket)
                    return;
                localAiHfLoading = false;
                localAiHfResult = result;
                localAiHfError = problem;
                RefreshLlamaSetup();
            });
        });
    }

    private static bool IsHuggingFaceOptionInstalled(HuggingFaceInstallOption option, LocalModelLibrary library, string modelsFolder)
    {
        if (option.Kind == HuggingFaceOptionKind.Ollama && option.OllamaModel is { Length: > 0 } tag)
            return library.Models.Any(m => m.Source == LocalModelSource.Ollama && m.Name.Equals(tag, StringComparison.OrdinalIgnoreCase));

        if (option.Parts.Count == 0)
            return false;
        bool partsPresent = option.Parts.All(p =>
        {
            string path = Path.Combine(modelsFolder, p.LocalFileName);
            return File.Exists(path) && (p.Size <= 0 || new FileInfo(path).Length == p.Size);
        });
        if (!partsPresent)
            return false;
        if (option.Projector is { } proj)
        {
            string projPath = Path.Combine(modelsFolder, proj.LocalFileName);
            if (!File.Exists(projPath))
                return false;
        }
        return true;
    }
}
