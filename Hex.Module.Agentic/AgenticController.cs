using System.Numerics;
using System.Text.Json.Nodes;

using Hex.Core;
using Hex.Core.Git;
using Hex.Core.Modules;
using Hex.Dawn;
using Hex.Shell;

using Horizon.Engine;
using Horizon.Graphics;
using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Scripting;
using Horizon.UI.Skinning;

namespace Hex.Module.Agentic;

internal sealed partial class AgenticController(IAgenticHost host) : IAgenticModuleService, IAgenticTestSurface
{
    private readonly IAgenticHost host = host;
    private Action? agentsChanged;

    public IAgenticTestSurface Tests => this;

    // ---- Host context & shell state ----

    private DawnContext Context => host.Context;
    private GameEngine Engine => host.Engine;
    private HexSettings settings => Context.Settings.Values;
    private HexOptions options => Context.Options;
    private UICompositor compositor => Context.Window.Compositor;
    private UIModule chrome => Context.Window.Chrome;
    private UILayout layout => Context.Window.Layout;
    private UICommands commands => Context.Commands;
    private UICompositor stage => host.Stage;
    private StatusBar statusBar => host.StatusBar;
    private HexFrame frame => host.Frame;
    private UIGlass? acrylicPopup => host.AcrylicPopup;
    private UISkin? Skin => host.Skin;
    private bool Glassy => host.Glassy;
    private bool AgenticEnabled => host.AgenticEnabled;
    private HexFace Face => host.Face;
    private HexSide Side { get => host.Side; set => host.Side = value; }
    private bool BodyVisible => host.BodyVisible;
    private bool tabsDirty { get => host.TabsDirty; set => host.TabsDirty = value; }
    private bool treeDirty { get => host.TreeDirty; set => host.TreeDirty = value; }
    private Label treeTitle => host.TreeTitle;
    private MenuBar menu => host.Menu;
    private bool Split => host.Split;
    private bool LayoutTools => host.LayoutTools;
    private HexDocument document => host.CurrentDocument;
    private List<HexDocument> documents => host.Documents;
    private CodeEditor code => host.CodeEditor;
    private HexLanguages languages => host.Languages;
    private HexExtensions extensions => host.Extensions;
    private HexCodeIndex Harness => host.Harness;
    private HexExplorer explorer => host.Explorer;
    private HexGit git => host.Git;
    private HexRunning running => host.Running;
    private HexTasks tasks => host.Tasks;
    private HexDebugging debugger => host.Debugger;
    private string browseDirectory => host.BrowseDirectory;
    private string testFolder => host.TestFolder;
    private StackPanel root => host.Root;
    private List<float>? perfFrames { get => host.PerfFrames; set => host.PerfFrames = value; }
    private int agentKeysPressing => host.AgentKeysPressing;
    private bool savingQuietly { get => host.SavingQuietly; set => host.SavingQuietly = value; }
    private Vector4 ErrorColor => host.ErrorColor;
    private Vector4 DimColor => host.DimColor;
    private UIDialogHost DialogHost => host.DialogHost;
    private bool McpHostRunning => host.McpHostRunning;
    private Panel? linkBanner => host.LinkBanner;
    private Panel top => host.Top;
    private Panel left => host.Left;
    private TabPanel bottom => host.Bottom;
    private Panel body => host.Body;
    private UIComponent? modeToggle => host.ModeToggle;
    private TreeView sideTree => host.SideTree;
    private ScrollPanel treeScroll => host.TreeScroll;

    // ---- Host operations ----

    private static string Said(string key, params (string Name, string Value)[] filled) => DawnScene.Said(key, filled);
    private static bool IsPicture(string path) => DawnScene.IsPicture(path);
    private static bool ShowsPictures(HexAgentEntry entry) => DawnScene.ShowsPictures(entry);
    private void Say(string message, bool error = false) => Context.Notices.Say(message, error);
    private UINotification Notify(string message, bool error = false, params (string Label, Action Pressed)[] actions) => Context.Notices.Notify(message, error, actions);
    private void NotifyAgentsChanged()
    {
        agentsChanged?.Invoke();
        host.NotifyAgentsChanged();
    }
    private void CountHorizonAgents() => host.CountHorizonAgents();
    private static int IndexIn(UIComponent parent, UIComponent child) => DawnScene.IndexIn(parent, child);
    private static void ClearRows(UIComponent rows) => DawnScene.ClearRows(rows);
    private Panel StripedCard(Vector4 stripe, float pad = 10.0f) => DawnScene.StripedCard(Skin, stripe, pad);
    private static Button Picker(string label, string icon, bool selected, string tooltip, Action pressed) => DawnScene.Picker(label, icon, selected, tooltip, pressed);
    private void SideGrip(UIComponent panel, UIResize edge, bool left = false) => Context.Window.Grip(panel, edge, left);
    private void ShowSpellingMenu(CodeEditor editor, Vector2 point) => host.ShowSpellingMenu(editor, point);
    private void DressWindow(WindowPanel window) => host.DressWindow(window);
    private Vector4 McpBox(UIModule module, UIRect bounds) => host.McpHighlight?.Invoke(module, bounds) ?? default;
    private static bool Square(UISkin skin) => DawnScene.Square(skin);
    private UIGlass SideGlass => HexFrame.SideGlass(settings);

    private bool MarkdownShown => host.MarkdownShown;
    private void WarmMarkdownGrammarOnce() => host.WarmMarkdownGrammarOnce();
    private void WriteMarkdown(StackPanel into, string markdown, string language, List<NotebookPicture>? pictures = null, JsonObject? attachments = null, bool tools = true, bool append = false)
        => host.WriteMarkdown(into, markdown, language, pictures, attachments, tools, append);
    private void FitWritten(StackPanel written, float width, float zoom = 1.0f, bool keepWidth = false)
        => host.FitWritten(written, width, zoom, keepWidth);
    private NotebookPicture? RenderedPicture(JsonNode data, Func<float, GraphicPixels> render, List<NotebookPicture> pictures, bool zoomed, string? fallback = null, bool mathInk = false, bool keepDense = true, bool deferUntilVisible = false)
        => host.RenderedPicture(data, render, pictures, zoomed, fallback, mathInk, keepDense, deferUntilVisible);
    private void SetPictureDensity(NotebookPicture picture, JsonNode data, Func<float, GraphicPixels> render, float density)
        => host.SetPictureDensity(picture, data, render, density);
    private void FreeOutputPicture(Texture picture) => host.FreeOutputPicture(picture);
    private void ReleaseNotebookPictures(List<NotebookPicture> pictures) => host.ReleaseNotebookPictures(pictures);
    private float PictureDensity(bool zoomed) => host.PictureDensity(zoomed);

    private void ShowFace(HexFace face) => host.ShowFace(face);
    private void SwitchFace(HexFace face) => host.SwitchFace(face);
    private void UseFaceTheme() => host.UseFaceTheme();
    private void ShowSide(HexSide side) => host.ShowSide(side);
    private void ApplyView() => host.ApplyView();
    private void Save() => host.Save();
    private void CloseNow() => host.CloseNow();
    private bool Open(string path) => host.Open(path);
    private void OpenAt(string path, int line, int column) => host.OpenAt(path, line, column);
    private void Undo() => host.Undo();
    private void OpenSettings(string? page = null) => host.ShowSettings(page);
    private void Show(HexDocument doc) => host.ShowDocument(doc);
    private void PickLook(HexLook look) => host.PickLook(look);
    private string Relative(string path) => host.Relative(path);
    private static int? CallerOf(JsonObject args) => DawnScene.CallerOf(args);
    private string McpPath(string path) => host.McpPath(path);
    private void QueueMcp(HexMcpCall call) => host.QueueMcp(call);
    private bool McpWanted => host.McpWanted;
    private bool StartMcp() => host.StartMcp();
    private void PostLink(Action action) => host.PostLink(action);
    private void AskText(string title, string message, string start, string go, Action<string> answered, (int From, int To)? selected = null)
        => host.AskText(title, message, start, go, answered, selected);
    private void InvokeFitProbe() => host.InvokeFitProbe();
    private void SaveSettings() => host.SaveSettings();
    private void DressChrome() => host.DressChrome();
    private void WarmFaces() => host.WarmFaces();
    private void RevealSetting(string key) => host.RevealSetting(key);
    private void CloseDocument(HexDocument doc) => host.CloseDocument(doc);
    private void OpenDiff(string path, string kind, string title, GitDiffText diff, int line) => host.OpenDiff(path, kind, title, diff, line);
    private void RevealInExplorer(string path) => host.RevealInExplorer(path);
    private void DeclareTicks() => host.DeclareTicks();
    private void ShowLeftPanel(bool show) => host.ShowLeftPanel(show);
    private void RebuildTree() => host.RebuildTree();
    private void OpenInBrowser(string url) => host.OpenInBrowser(url);
    private void PrepareEditor(HexDocument doc) => host.PrepareEditor(doc);
    private void SetCode(HexDocument into, string text, bool fresh) => host.SetCode(into, text, fresh);
    private void Ask(Task<string?> asked, Action<string> picked) => host.Ask(asked, picked);
    private void InBackground<T>(string doing, Func<T> work, Action<T> done, bool quiet = false)
        => Context.Work.InBackground(doing, work, done, quiet);
    private static void OffThread(string what, Action run) => DawnScene.OffThread(what, run);
    private string? GitRepositoryBaseline(string path) => host.GitRepositoryBaseline(path);
    private float MotionFor(float seconds) => host.MotionFor(seconds);
    private string? NoonThemeOf(UISkinChoice? skin, string theme) => host.NoonThemeOf(skin, theme);
    private bool StartLocalMcpServer() => host.StartLocalMcpServer();

    // ---- Link host forwarding ----

    private bool LinkOn => host.LinkOn;
    private int LinkVersion => host.LinkVersion;
    private string linkData => host.LinkData;
    private string LinkNameWanted => host.LinkNameWanted;
    private HexLinkDevice? LinkDevice => host.LinkDevice;
    private LinkRemoteCard? LinkRemoteOf(HexAgentChat? chat) => host.LinkRemoteOf(chat);
    private bool LinkBadgesShown => host.LinkBadgesShown;
    private bool LinkFleetShown => host.LinkFleetShown;
    private long LinkFleetKey() => host.LinkFleetKey();
    private long LinkRunsOnKey() => host.LinkRunsOnKey();
    private float LinkBannerTall => host.LinkBannerTall;
    private bool LinkChatOnline(string deviceId) => host.LinkChatOnline(deviceId);
    private string LinkChatOfflineReason(string deviceName) => host.LinkChatOfflineReason(deviceName);
    private bool LinkMaySteer(HexAgentChat? chat) => host.LinkMaySteer(chat);
    private bool? LinkCanCompose() => host.LinkCanCompose();
    private bool LinkSendFromBox(string asked) => host.LinkSendFromBox(asked);
    private bool LinkStopRemote(HexAgentChat? chat) => host.LinkStopRemote(chat);
    private void LinkRemoteTick() => host.LinkRemoteTick();
    private void DrawLinkBanner() => host.DrawLinkBanner();
    private void LinkSayGrantsMoved() => host.LinkSayGrantsMoved();
    private bool DrawLinkRunsOn() => host.DrawLinkRunsOn();
    private float LinkFleetSections(StackPanel rows, List<Action<float>> refreshes, float inset = 10.0f) => host.LinkFleetSections(rows, refreshes, inset);
    private float LinkCardBadge(UIComponent root, LinkRemoteCard? remote, float y, out Badge? badge) => host.LinkCardBadge(root, remote, y, out badge);
    private string LinkStarterOf(LinkRemoteCard remote, string system, string startedHere) => host.LinkStarterOf(remote, system, startedHere);
    private string LinkStarterTip(LinkRemoteCard remote, HexAgentChat chat) => host.LinkStarterTip(remote, chat);
    private void OpenRemoteChat(LinkRemoteCard remote) => host.OpenRemoteChat(remote);
    private Menu LinkRemoteMenu(LinkRemoteCard remote) => host.LinkRemoteMenu(remote);
    private bool LinkStartedHereContains(string deviceId, int chatId) => host.LinkStartedHereContains(deviceId, chatId);
    private bool HasLinkRunsOnPeer => host.HasLinkRunsOnPeer;
    private IReadOnlyList<HexLinkDevice> LinkRunsOnDevices() => host.LinkRunsOnDevices();
    private string LinkNameOf(string id, string fallback) => host.LinkNameOf(id, fallback);
    private string? LinkAgentFolder(HexAgentChat chat) => host.LinkAgentFolder(chat);
    private bool LinkPreparePrivateAgent(HexAgentChat chat, LinkPrivateAgentStart request, Action launch)
        => host.LinkPreparePrivateAgent(chat, request.Folder, request.Family, request.Repositories, request.Inherited, launch);
    private void LinkPrepareAgent(HexAgentChat chat, LinkPrivateAgentStart request, Action launch)
        => host.LinkPreparePrivateAgent(chat, request.Folder, request.Family, request.Repositories, request.Inherited, launch);
    private string? LinkPrivateAgentRequest(JsonObject args, out LinkPrivateAgentStart? prepare)
    {
        string? err = host.LinkPrivateAgentRequest(args, out string? folder, out Guid? inherited, out string family, out string[] repositories);
        prepare = err is null && (folder is not null || inherited is not null || repositories.Length > 0 || family.Length > 0)
            ? new LinkPrivateAgentStart(folder, inherited, family, repositories)
            : null;
        return err;
    }
    private void LinkStopAgentPreparation(HexAgentChat chat) => host.LinkStopAgentPreparation(chat);
    private void LinkHubMoved() => host.LinkHubMoved();
    private void LinkPickRunsOn(string? deviceId) => host.LinkPickRunsOn(deviceId);
    private Vector4? LinkChatDimInk() => host.LinkChatDimInk();
    private Vector4 LinkChatReadableInk(Vector4 ink, bool chip = false) => host.LinkChatReadableInk(ink, chip);
    private float LinkChatChipWidth(Badge chip) => host.LinkChatChipWidth(chip);
    private Panel ListSectionHead(string key, string title, int count, string flagText, UIBadgeTone flagTone, bool open, Action<bool> toggle, Func<Menu>? menu, float inset)
        => host.ListSectionHead(key, title, count, flagText, flagTone, open, toggle, menu, inset);
    private string LinkAgentClaimFiles(JsonObject args) => host.LinkAgentClaimFiles(args);
    private IEnumerable<string> LinkPlanOverlaps(HexAgentChat chat, HexAgentPlan plan) => host.LinkPlanOverlaps(chat, plan);
    private void MoveChatListFocus(Button from, int step, bool headOnly = false) => host.MoveChatListFocus(from, step, headOnly);
    private IEnumerable<McpToolResult?> LinkClaimAgentMessage(JsonObject args) => host.LinkClaimAgentMessage(args);
    private IReadOnlyList<string> McpFolders() => host.McpWorkspaceFolders();
    private Vector4? LinkBadgeColour(UIBadgeTone tone) => host.LinkBadgeColor(tone);
    private LinkRemoteCard? linkRemoteOpen { get => host.LinkRemoteOpen; set => host.LinkRemoteOpen = value; }
    private void ShowLinkWindow() => host.ShowLinkWindow();

    // ---- IAgenticModuleService ----

    bool IAgenticModuleService.HasAgentHub => HasAgentHub;
    public IReadOnlyList<HexAgentSession> Sessions => hub.Sessions;
    public IReadOnlyList<HexAgentChat> Chats => agentChats;
    public HexAgentChat? CurrentChat { get => agentChat; set => agentChat = value; }
    public HexHubSnapshot HubSnapshot => hub.Snapshot;
    public UIComponent? AgentsViewComponent => agentsView;
    public UIComponent? NoonViewComponent => noonBuilt ? noonView : null;
    public CodeEditor? AgentsInputEditor => agentsView is not null ? agentsInput : null;
    public Panel? AgentsComposePanel => agentsView is not null ? agentsCompose : null;
    public float AgentsComposeTall => agentsComposeTall;
    public StackPanel? AgentsOptionsRow => agentsView is not null ? agentsOptions : null;
    public Button? AgentsStopButton => agentsView is not null ? agentsStop : null;
    public Label? AgentsPlaceholderLabel => agentsView is not null ? agentsPlaceholder : null;
    public ScrollPanel? AgentsScrollPanel => agentsView is not null ? agentsScroll : null;
    public Panel? AgentsListPanel => agentsView is not null ? agentsList : null;
    public StackPanel? AgentsListRowsPanel => agentsView is not null ? agentsListRows : null;
    public ScrollPanel? AgentsListScrollPanel => agentsView is not null ? agentsListScroll : null;
    public ScrollPanel? NoonFleetScrollPanel => noonBuilt ? noonFleetScroll : null;
    public StackPanel? NoonFleetRowsPanel => noonBuilt ? noonFleetRows : null;
    public bool IsChatStarting(HexAgentChat chat) => agentsStarting.Contains(chat);
    public void AddStartingChat(HexAgentChat chat) => agentsStarting.Add(chat);
    public void RemoveStartingChat(HexAgentChat chat) => agentsStarting.Remove(chat);
    public void InvalidateAgentOptions() { agentsOptionsDrawn = string.Empty; agentsWait = 0.0f; }
    public void InvalidateAgentsList() => agentsListDrawn = long.MinValue;
    public void InvalidateNoonFleet() { noonFleetDrawn = long.MinValue; noonWait = 0.0f; }
    void IAgenticModuleService.OnSkinChanged(UISkin skin) => OnSkinChanged(skin);

    internal void OnSkinChanged(UISkin skin)
    {
        agentsOptionsDrawn = string.Empty;
        agentsWait = 0.0f;
        noonWait = 0.0f;
        chatRowsFitted = -1;
        agentsWaitStripDrawn = (-1, null, -1, -1, 0);

        if (agentsView is not null)
        {
            float w = agentsView.Size.X;
            if (w > 0.0f)
            {
                for (int i = 0; i < chatRowFits.Count; i++)
                    chatRowFits[i](w);
                if (agentsSystems is { } sys)
                {
                    for (int i = 0; i < sys.Refresh.Count; i++)
                        sys.Refresh[i](w - 8.0f);
                }
            }
        }

        if (noonBuilt)
        {
            float fw = noonFleet.Size.X;
            if (fw > 0.0f)
            {
                for (int i = 0; i < noonCards.Count; i++)
                    noonCards[i](fw);
                if (noonSystems is { } nsys)
                {
                    for (int i = 0; i < nsys.Refresh.Count; i++)
                        nsys.Refresh[i](fw);
                }
            }
        }
    }

    void IAgenticModuleService.BuildAgent()
    {
        BuildAgent();
        if (AgenticEnabled)
            HexAgentProcess.Woken = Engine.WindowManager.Wake;
    }
    void IAgenticModuleService.BuildAgentsItem() => BuildAgentsItem();
    void IAgenticModuleService.RegisterCommands() => RegisterAgenticCommands();
    void IAgenticModuleService.EnsureAgentsPanel() => EnsureAgentsPanel();
    void IAgenticModuleService.ApplyAgenticModule() => ApplyAgenticModule();
    void IAgenticModuleService.UpdateAgent() => UpdateAgent();
    void IAgenticModuleService.UpdateAgentsPanel(float dt) => UpdateAgentsPanel(dt);
    void IAgenticModuleService.UpdateNoon(float dt) => UpdateNoon(dt);
    void IAgenticModuleService.UpdateChatsKept(float dt) => UpdateChatsKept(dt);
    void IAgenticModuleService.UpdateAgentData(float dt) => UpdateAgentData(dt);
    void IAgenticModuleService.BringBackChats() => BringBackChats();
    void IAgenticModuleService.KeepChats() => KeepChats();
    void IAgenticModuleService.FlushChatsKept() => chatsKept?.Flush();
    void IAgenticModuleService.StopSubsystems()
    {
        HexAgentProcess.Woken = null;
        ((IAgenticModuleService)this).StopAllRunsForRestart();
    }
    void IAgenticModuleService.Unload()
    {
        HexAgentProcess.Woken = null;
        ((IAgenticModuleService)this).StopAllRunsForRestart();
        DisposeAgentReview();
        ReleaseChatSvgPictures(null);
        chatsKept?.Flush();
    }

    void IAgenticModuleService.ShowAgentsPanel() => ShowAgentsPanel();
    void IAgenticModuleService.EnsureNoon() => EnsureNoon();
    void IAgenticModuleService.ShowNoon() => ShowNoon();
    void IAgenticModuleService.HideNoon() => HideNoon();
    void IAgenticModuleService.DressNoon(UISkin skin, Vector4 card, float inset, float radius, bool glassy) => DressNoon(skin, card, inset, radius, glassy);
    void IAgenticModuleService.DressNoonAcrylic(Vector4 card, Vector4 navigation, bool acrylic)
    {
        if (noonView is null)
            return;
        noonFleet.Color = noonContext.Color = navigation;
        noonFleet.Outline = noonContext.Outline = null;
        if (acrylic)
            noonCenter.Color = card with { W = 0.94f };
    }
    void IAgenticModuleService.DressNoonBackdrop(Vector4 side, Vector4 card, float fallback)
    {
        if (noonView is null)
            return;
        noonFleet.Color = noonContext.Color = side;
        noonCenter.Color = card with { W = HexGlassFade.Solid(0.94f, fallback) };
    }
    void IAgenticModuleService.FitNoon() => FitNoon();
    void IAgenticModuleService.NextNeedingMe() => NextNeedingMe();
    int IAgenticModuleService.AgentsWanting() => AgentsWanting();
    void IAgenticModuleService.DrawAgentsItem() => DrawAgentsItem();

    HexAgentChat? IAgenticModuleService.ChatById(int id) => ChatById(id);
    int? IAgenticModuleService.ResolveChatTag(string? tag) => ResolveChatTag(tag);
    string? IAgenticModuleService.ScopeViolationFor(int caller, string toolName, JsonObject arguments) => ScopeViolationFor(caller, toolName, arguments);
    IReadOnlySet<string>? IAgenticModuleService.ToolsetsForChat(int caller) => ToolsetsForChat(caller);
    (int Id, string Name)[] IAgenticModuleService.RunningOtherChats(int? exceptCaller) =>
        [.. agentChats.Where(chat => chat.Running && chat.Id != exceptCaller).Select(chat => (chat.Id, chat.Shown))];
    void IAgenticModuleService.OpenAgentChat(HexAgentChat chat) => OpenAgentChat(chat);
    void IAgenticModuleService.ShowDraftOf(HexAgentChat? chat) => ShowDraftOf(chat);
    void IAgenticModuleService.NewAgentChat() => NewAgentChat();
    void IAgenticModuleService.DeliverMail(HexAgentChat target, HexAgentChat? from, string kind, string text, bool directive, string? fromName, bool allowStopped)
        => Deliver(target, from, kind, text, directive, fromName, allowStopped);
    void IAgenticModuleService.PublishAgentStatuses() => PublishAgentStatuses();
    void IAgenticModuleService.RememberAsked(string asked) => RememberAsked(asked);
    void IAgenticModuleService.PlaceAgentsList() => PlaceAgentsList();
    HexAgentCardView IAgenticModuleService.AgentCardOf(HexAgentChat chat, int step, bool closable, bool quiet, bool rail, LinkRemoteCard? remote, HexAgentApprovalStatus? approval, bool waiting)
        => AgentCardOf(chat, step, closable, quiet, rail, remote, approval, waiting);

    public IEnumerable<HexMcpTool> GetAgenticMcpTools() =>
    [
        .. AgentTools(),
        .. DawnScene.Alongside(DawnScene.Behind(AgentsTools())),
        .. AskTools(),
        .. DawnScene.Alongside(DawnScene.Behind(PlanTools())),
        .. DawnScene.Alongside(DawnScene.Behind(AgentMailTools())),
        .. DawnScene.Behind(CheckpointTools())
    ];

    void IAgenticModuleService.OnMcpToolStarted(int caller, string name, JsonObject arguments) => ReviewObserve(caller, name, arguments);
    void IAgenticModuleService.RecordSystemLimit(string system, HexAgentLimit limit) => RecordSystemLimit(system, limit);
    bool IAgenticModuleService.IsExtensionPictureInUse(Texture texture) =>
        ReferenceEquals(fullRenderedTexture, texture) || chatSvgPictures.Exists(picture => ReferenceEquals(picture.Texture, texture));

    void IAgenticModuleService.TickOffscreen()
    {
        TakeAgentLines();
        PublishAgentStatuses();
    }

    bool IAgenticModuleService.RenameAgentCardByKey() => RenameAgentCardByKey();
    void IAgenticModuleService.AddAgentMenu(Menu menu) => AddAgentMenu(menu);
    void IAgenticModuleService.ForgetAgentHint(HexDocument doc) => agentHintVersions.Remove(doc);
    bool IAgenticModuleService.AnyRequestWaiting() => AnyRequestWaiting();

    void IAgenticModuleService.WriteDevResumeState(JsonObject resume, int? caller)
    {
        resume["open"] = agentChat?.Id;
        resume["made"] = agentChatsMade;
        resume["working"] = new JsonArray([.. agentChats.Where(chat => chat.Id != caller && (chat.Running || AgentRunBusy(chat))).Select(chat => (JsonNode)chat.Id)]);
        resume["chats"] = new JsonArray([.. agentChats.Select(chat => (JsonNode)HexAgentChatStore.Write(chat))]);
    }

    void IAgenticModuleService.StopAllRunsForRestart()
    {
        agentsStarting.Clear();
        agentsStopping.Clear();
        foreach (AgentRun run in agentRuns.ToList())
            KillAgentRun(run);
        RestoreAllSharedMcpConfigs();
    }

    void IAgenticModuleService.ReadDevResumeState(JsonObject resume, List<HexAgentChat> carryOn)
    {
        foreach (JsonNode? said in resume["chats"] as JsonArray ?? [])
        {
            if (HexAgentChatStore.Read(said) is { } chat && ChatById(chat.Id) is null)
                agentChats.Add(chat);
        }

        agentChatsMade = Math.Max(agentChatsMade, resume["made"]?.GetValue<int>() ?? 0);
        if (resume["open"]?.GetValue<int>() is { } open && ChatById(open) is { } opened)
            agentChat = opened;

        foreach (JsonNode? id in resume["working"] as JsonArray ?? [])
        {
            if (id?.GetValue<int>() is { } working && ChatById(working) is { } chat)
                carryOn.Add(chat);
        }
    }

    bool IAgenticModuleService.TryCarryOnDevChat(HexAgentChat chat, string prompt, string note, out bool waitingForExtension)
    {
        waitingForExtension = false;
        if (!agentChats.Contains(chat) || chat.Running || AgentRunBusy(chat))
            return false;
        if (!extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
        {
            waitingForExtension = true;
            return false;
        }

        StartAgent(chat, run.Extension, run.Run, prompt, note);
        return true;
    }

    void IAgenticModuleService.ObserveEditBaselines(IEnumerable<(string Path, string Was)> baselines) => ReviewObserveEdits(baselines);
    void IAgenticModuleService.PlaceAgentsView(bool shown) => PlaceAgentsView(shown);
    void IAgenticModuleService.PlaceNoonGrips(UIRect window, Vector4 accent, bool skinned, Vector4? restSeam) => PlaceNoonGrips(window, accent, skinned, restSeam);
    void IAgenticModuleService.OnFleetPicked() => FleetPicked();
    (bool AnyReady, string[] ReadyNames, string[] AllNames) IAgenticModuleService.WelcomeAgentSystems()
    {
        HexAgentProfile[] systems = AgentSystems();
        string[] ready = [.. systems.Where(system => StateOf(system) != AgentStates.Missing).Select(system => system.Name)];
        string[] all = [.. systems.Select(system => system.Name)];
        return (ready.Length > 0, ready, all);
    }

    public void Dispose() => ((IAgenticModuleService)this).Unload();
}
