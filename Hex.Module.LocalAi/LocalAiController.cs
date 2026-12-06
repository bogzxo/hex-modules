using System.Numerics;

using Hex.Core;
using Hex.Core.Modules;
using Hex.Dawn;

using Horizon.Engine;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.LocalAi;

// Local AI controller implementing ILocalAiModuleService inside Hex.Module.LocalAi.
internal sealed partial class LocalAiController(ILocalAiHost host) : ILocalAiModuleService
{
    private readonly ILocalAiHost host = host;
    private DawnContext Context => host.Context;
    private HexSettings settings => Context.Settings.Values;
    private UICompositor compositor => Context.Window.Compositor;
    private UIModule chrome => Context.Window.Chrome;
    private UICommands commands => Context.Commands;
    private UISkin? Skin => compositor.Skin;
    private Horizon.UI.Drawing.UIFont? LogCodeFont => host.LogCodeFont;
    private const float LINK_ROW = 28.0f;
    private float LINK_SMALL => Skin is { TextScale: > 0.0f } skin ? skin.TextScale * Math.Clamp(host.SettingsPageZoom, 1.0f, 1.3f) : 0.16f;
    private float LINK_TEXT => LINK_SMALL;
    private float LINK_HEADING => LINK_SMALL;

    private string Said(string key, params (string Name, string Value)[] filled) => Context.Strings.Said(key, filled);
    private void Say(string message, bool error = false) => Context.Notices.Say(message, error);
    private UINotification Notify(string message, bool error = false, params (string Label, Action Pressed)[] actions) => Context.Notices.Notify(message, error, actions);
    private void SaveSettings() => Context.Settings.Save();
    private void PostLink(Action action) => host.PostLink(action);
    private void DressWindow(WindowPanel window) => Context.Window.Dress(window);
    private void ChooseAt(string title, string message, List<UIChoice> choices, UIRect? anchor, Action? back, string typed, string chosen)
        => host.ChooseAt(title, message, choices, anchor, back, typed, chosen);
    private UIRect? PredictionItemAnchor() => host.PredictionItemAnchor;
    private void OpenAiEdit() => host.OpenAiEdit();
    private void ShowAgentsPanel() => host.ShowAgentsPanel();
    private bool LinkModelChats(HexSettings s) => host.ModelChats(s);
    private string? FindLinkedPeerName(string fingerprint) => host.FindLinkedPeerName(fingerprint);
    private void RefreshSettingRow(string key) => Context.Settings.Refresh(key);
    private void InvalidatePredictionItem() => host.InvalidatePredictionItemWritten();
    private void InvalidatePredictionLinkSource() => host.InvalidatePredictionEngineLinkSource();

    private Label LinkHeading(string text) =>
        new() { Text = $"[b]{UIRichText.Literal(text)}[/b]", TextScale = LINK_HEADING, Align = Origin.Left, Fill = UIFill.Horizontal, Padding = new UIEdges(0, 8, 0, 0) };

    private Label LinkLine(string text) =>
        new() { Text = UIRichText.Literal(text), TextScale = LINK_SMALL, Dim = true, Wrap = true, Align = Origin.Left, Fill = UIFill.Horizontal };

    private static StackPanel LinkActionRow(StackPanel column, float height = 28.0f) =>
        column.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 8, Fill = UIFill.Horizontal, Size = new Vector2(0, height) });

    private Button LinkButton(string label, string icon, Action? pressed = null)
    {
        string shown = icon.Length > 0 ? $"$({icon}) {label}" : label;
        float wide = Skin is { } skin ? MathF.Ceiling(skin.Font.MeasureLine(shown, LINK_TEXT, Horizon.UI.Drawing.UITextStyle.None, default) + skin.ButtonPadding.Total.X + 14.0f) : 110.0f;
        return new Button { Label = label, Icon = icon, Size = new Vector2(wide, LINK_ROW), LabelScale = LINK_TEXT, Animated = false, Anchor = Origin.Left, Pivot = Origin.Left, OnPressed = pressed };
    }

    private void ChooseFrom(string title, string message, List<(string Text, Action Picked)> choices) => Context.Windows.Choose(title, message, choices);

    private static void ClearRows(UIComponent rows)
    {
        foreach (UIComponent child in rows.Children.ToList())
            rows.Remove(child);
    }

    // ---- ILocalAiModuleService implementation ----

    public LlamaCppServerState ServerState => llamaServer?.State ?? LlamaCppServerState.Stopped;
    public string? ServerProblem => llamaServer?.Problem;
    public string ServerStateText => llamaServer is { } server ? LlamaServerStateText(server) : Said("llamacpp.state_stopped");
    public bool IsWindowOpenAndVisible => localAiWindow is { Visible: true };
    public bool KeyPressed() => LocalAiKeyPressed();

    public void MarkWindowDirty()
    {
        if (localAiWindow is { Visible: true })
            localAiDirty = true;
    }

    public void OpenWindow(string? page = null) => OpenLocalAiWindow(page);
    public void OpenSetup() => OpenLocalAiSetup();
    void ILocalAiModuleService.PickModelFor(LocalAiRole role, UIRect? anchor, Action? back) => PickModelFor(role, anchor, back);
    void ILocalAiModuleService.AddPickerCommands() => AddPickerCommands();
    string ILocalAiModuleService.ModelRowText(string id) => LocalAiRoles.Lookup(settings, LocalModelLibrary.Shared, id)?.Name ?? id;
    string ILocalAiModuleService.RoleModelName(LocalAiRole role) => RoleModelName(role);
    void ILocalAiModuleService.SetRole(LocalAiRole role, string modelId) => LocalAiRoles.Set(settings, role, modelId);
    public void RefreshLibrary() => _ = LocalModelLibrary.Shared.Refresh();
    void ILocalAiModuleService.StartLlamaServer(bool byHand) => StartLlamaServer(byHand);
    void ILocalAiModuleService.StopLlamaServer() => StopLlamaServer();
    void ILocalAiModuleService.ShutDownLlamaServer() => ShutDownLlamaServer();
    void ILocalAiModuleService.UpdateLlamaServer() => UpdateLlamaServer();

    public async Task<(bool Ready, string? Problem)> EnsureLlamaServerReadyAsync(bool byHand, CancellationToken cancel)
    {
        var made = new TaskCompletionSource<LlamaCppServer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        PostLink(() =>
        {
            try
            {
                if (settings.LlamaCppConfig is null)
                    made.SetResult(null);
                else
                {
                    if (LlamaServer.State is not (LlamaCppServerState.Ready or LlamaCppServerState.Starting))
                        StartLlamaServer(byHand);
                    made.SetResult(LlamaServer);
                }
            }
            catch (Exception e)
            {
                made.SetException(e);
            }
        });

        LlamaCppServer? llama = await made.Task.WaitAsync(cancel).ConfigureAwait(false);
        if (llama is null)
            return (false, null);

        for (int waited = 0; llama.State != LlamaCppServerState.Ready; waited += 200)
        {
            if (llama.State == LlamaCppServerState.Failed || waited > 240_000 || (!byHand && llama.State == LlamaCppServerState.Stopped && waited > 20_000))
                return (false, llama.Problem);
            if (byHand && llama.State == LlamaCppServerState.Stopped && waited > 20_000)
                return (false, llama.Problem);
            await Task.Delay(200, cancel).ConfigureAwait(false);
        }
        return (true, null);
    }

    public void SetLinkedModels(IReadOnlyList<(string Id, string Name, int Caps, int? Context, string? Detail, string Device)> models)
    {
        var list = new List<LocalModel>(models.Count);
        foreach (var item in models)
        {
            list.Add(new LocalModel(item.Id, item.Name, LocalModelSource.Linked, null, 0, (LocalModelCaps)item.Caps | LocalModelCaps.Chat,
                item.Context, item.Detail is { Length: > 0 } detail ? detail : null, null, null, LocalModelFit.Fits, null, Device: item.Device));
        }
        LocalModelLibrary.Shared.SetLinked(list);
    }

    public IReadOnlyList<(string Id, string Device, string Name)> GetLinkedLoopbackModels()
    {
        var list = new List<(string Id, string Device, string Name)>();
        foreach (LocalModel model in LocalModelLibrary.Shared.Models)
            if (model.Source == LocalModelSource.Linked)
                list.Add((model.Id, model.Device ?? string.Empty, model.Name));
        return list;
    }

    public IReadOnlyList<(string Alias, string Title, int Caps, int? Context, string Detail)> GetLinkServerModels(HexSettings settings)
    {
        var models = new List<(string Alias, string Title, int Caps, int? Context, string Detail)>();
        foreach (AiEditModel model in AiEditModels.LocalAgentModels(settings))
        {
            LocalModel? known = LocalModelLibrary.Shared.Models.FirstOrDefault(each => each.Source != LocalModelSource.Linked && string.Equals(each.Name, model.Title, StringComparison.OrdinalIgnoreCase));
            LocalModelCaps caps = known?.Caps ?? LocalModelCaps.Chat | LocalModelCaps.Tools;
            models.Add((model.Model, model.Title, (int)(caps | LocalModelCaps.Chat), known?.ContextMax ?? settings.LlamaCppContext,
                known is null ? string.Empty : ModelPicker.DetailOf(known)));
        }
        return models;
    }

    public AiEditModel? ResolveEditModel(HexSettings settings, out string? problem) => AiEditModels.Resolve(settings, out problem);
    public IReadOnlyList<AiEditModel> LocalAgentModels(HexSettings settings) => AiEditModels.LocalAgentModels(settings);
    public AiEditModel? LinkedFallback(HexSettings settings) => AiEditModels.LinkedFallback(settings);
    public bool? KnownLlamaCppModelChats(HexSettings settings) =>
        LlamaCppModels.OfFile(settings.LlamaCppModel)?.Chats;
    public LocalAiRoleModels ResolveRoles(HexSettings settings) =>
        LocalAiRoles.Resolve(settings, LocalModelLibrary.Shared);

    public void Dispose() => ShutDownLlamaServer();
}
