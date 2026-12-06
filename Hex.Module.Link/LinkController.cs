using System.Numerics;
using System.Text.Json.Nodes;

using Hex.Core;
using Hex.Core.Git;
using Hex.Core.Merge;
using Hex.Core.Modules;
using Hex.Dawn;
using Hex.Shell;

using Horizon.Engine;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Scripting;
using Horizon.UI.Skinning;

namespace Hex.Module.Link;

internal sealed partial class LinkController(ILinkHost host) : ILinkModuleService, ILinkTestSurface
{
    private readonly ILinkHost host = host;

    public ILinkTestSurface Tests => this;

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
    private HexFace Face => host.Face;
    private HexSide Side { get => host.Side; set => host.Side = value; }
    private bool BodyVisible => host.BodyVisible;
    private bool Split => host.Split;
    private bool unloaded => host.Unloaded;
    private bool plainShown => host.PlainShown;
    private bool ExplorerShowing => host.ExplorerShowing;
    private bool tabsDirty { get => host.TabsDirty; set => host.TabsDirty = value; }
    private bool treeDirty { get => host.TreeDirty; set => host.TreeDirty = value; }
    private string[] harnessRoots => host.HarnessRoots;
    private MenuBar menu => host.Menu;
    private Panel root => host.Root;
    private Panel top => host.Top;
    private Panel left => host.Left;
    private Panel right => host.Right;
    private Panel body => host.Body;
    private Panel center => host.Center;
    private UIComponent rightHead => host.RightHead;
    private StackPanel problems => host.Problems;
    private StackPanel output => host.Output;
    private TreeView sideTree => host.SideTree;
    private ScrollPanel treeScroll => host.TreeScroll;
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
    private TerminalPanel terminalPanel => host.TerminalPanel;
    private string browseDirectory => host.BrowseDirectory;
    private string testFolder => host.TestFolder;
    private float settingsPageZoom => host.SettingsPageZoom;
    private SettingsPage? SettingsPage => host.ActiveSettingsPage;
    private Vector4 ErrorColor => host.ErrorColor;
    private Vector4 WarningColor => host.WarningColor;
    private Vector4 DimColor => host.DimColor;
    private UIDialogHost DialogHost => host.DialogHost;
    private UIDialog? textDialog => host.TextDialog;
    private Notifications toasts => host.Toasts;
    private StatusItem messageItem => host.MessageItem;
    private long saidAt => host.SaidAt;
    private bool saidError { get => host.SaidError; set => host.SaidError = value; }
    private long saidTotal => host.SaidTotal;
    private IReadOnlyList<(string Text, bool Error)> said => host.SaidList;
    private TabStrip docTabs => host.DocTabs;
    private Breadcrumbs crumbs => host.Crumbs;
    private HexDiskWatch disk => host.Disk;
    private bool predictionItemWritten { get => host.PredictionItemWritten; set => host.PredictionItemWritten = value; }
    private PredictionEngine predictions => host.Predictions!;
    private bool McpWanted => host.McpWanted;
    private bool McpHostRunning => host.McpHostRunning;
    private bool AgenticEnabled => host.AgenticEnabled;
    private bool HasAgentHub => host.HasAgentHub;
    private ILocalAiModuleService? localAi => host.LocalAi;

    // ---- Host operations ----

    private static string Said(string key, params (string Name, string Value)[] filled) => DawnScene.Said(key, filled);
    private void Say(string message, bool error = false, string? details = null) => host.Say(message, error, details);
    private UINotification Notify(string message, bool error = false, params (string Label, Action Pressed)[] actions) => Context.Notices.Notify(message, error, actions);
    private void Note(string text, bool error = false) => host.Note(text, error);
    private void SideGrip(UIComponent panel, UIResize edge, bool left = false) => Context.Window.Grip(panel, edge, left);
    private Vector4 McpBox(UIModule module, UIRect bounds) => host.McpHighlight?.Invoke(module, bounds) ?? default;
    private static string HexColour(Vector4 colour) => DawnScene.HexColour(colour);
    private static string OneLine(string text, int most) => DawnScene.OneLine(text, most);
    private string FitText(string text, float scale, float width, bool bold = false) => host.FitText(text, scale, width, bold);
    private string FitLinkChatText(string text, float scale, float width) => host.FitLinkChatText(text, scale, width);
    private float MotionFor(float seconds) => host.MotionFor(seconds);
    private void DressWindow(WindowPanel window) => host.DressWindow(window);
    private void Rewrite(HexDocument of, string text) => host.Rewrite(of, text);
    private void ChooseFrom(string title, string message, List<(string Text, Action Picked)> choices, bool shortestFirst = false,
        Func<char, List<UIChoice>?>? prefixed = null, UIRecentList? recent = null, string typed = "", bool inlineCalc = false)
        => host.ChooseFrom(title, message, choices, shortestFirst, prefixed, recent, typed, inlineCalc);
    private void ChooseFrom(string title, string message, List<UIChoice> choices, bool shortestFirst = false,
        Func<char, List<UIChoice>?>? prefixed = null, UIRecentList? recent = null, string typed = "", Func<char, UIChoiceSearch?>? searched = null,
        Action? escaped = null, string chosen = "", bool inlineCalc = false)
        => host.ChooseFrom(title, message, choices, shortestFirst, prefixed, recent, typed, searched, escaped, chosen, inlineCalc);
    private bool SaveTo(string path, string? targetName = null) => host.SaveTo(path, targetName);
    private void UseEditorTheme(string theme, bool save) => host.UseEditorTheme(theme, save);
    private void UseEditorSkin(string name, string? theme, bool save, bool followSystem = true) => host.UseEditorSkin(name, theme, save, followSystem);
    private void DecorateRows() => host.DecorateRows();
    private bool OpenText(string path, string source, bool show = true) => host.OpenText(path, source, show);
    private bool TakeFromDisk(HexDocument open, string text) => host.TakeFromDisk(open, text);
    private void ToggleProperties() => host.ToggleProperties();
    private void CompleteMergeEditor(HexDocument tab, MergeSide? side = null) => host.CompleteMergeEditor(tab, side);
    private string? ReadNow(string path) => host.ReadNow(path);
    private void OpenDiff(string path, string kind, string title, GitDiffText diff, int line) => host.OpenDiff(path, kind, title, diff, line);
    private IReadOnlyList<Vector4>? ExplorerStatusDots(string path) => host.ExplorerStatusDots(path);
    private void SwitchView(HexView view) => host.SwitchView(view);
    private void ShowLeftPanel(bool show, bool instantly = false, bool feedback = true) => host.ShowLeftPanel(show, instantly, feedback);
    private void FocusSideList() => host.FocusSideList();
    private void PredictNow() => host.PredictNow();
    private IEnumerable<McpToolResult?> McpThenCheck(JsonObject args, string path, string done) => host.McpThenCheck(args, path, done);
    private void RefreshMcpTools() => host.RefreshMcpTools();
    private void TerminalAskText(string title, string message, string initial, Action<string> answered) => host.TerminalAskText(title, message, initial, answered);
    private void ChooseFolder(Action<string> picked) => host.ChooseFolder(picked);
    private void SwitchFace(HexFace face) => host.SwitchFace(face);
    private void ShowFace(HexFace face) => host.ShowFace(face);
    private void ShowSide(HexSide side) => host.ShowSide(side);
    private void ShowRightPanel(bool show) => host.ShowRightPanel(show);
    private void SaveSettings() => host.SaveSettings();
    private void Save() => host.Save();
    private bool Open(string path) => host.Open(path);
    private void OpenAt(string path, int line, int column) => host.OpenAt(path, line, column);
    private HexDocument? OpenDocument(string path) => host.OpenDocument(path);
    private void Show(HexDocument doc) => host.ShowDocument(doc);
    private void CloseDocument(HexDocument doc) => host.CloseDocument(doc);
    private void Unsplit() => host.Unsplit();
    private void OpenSettings(string? page = null) => host.ShowSettings(page);
    private void RevealSetting(string key) => host.RevealSetting(key);
    private void CloseSettings() => host.CloseSettings();
    private void RebuildTree() => host.RebuildTree();
    private void RebuildTabs() => host.RebuildTabs();
    private void ApplyView() => host.ApplyView();
    private void SetCode(HexDocument into, string text, bool fresh) => host.SetCode(into, text, fresh);
    private void PrepareEditor(HexDocument doc) => host.PrepareEditor(doc);
    private bool HasChanges(HexDocument doc) => host.HasChanges(doc);
    private string Relative(string path) => host.Relative(path);
    private string McpPath(string path) => host.McpPath(path);
    private IReadOnlyList<string> McpFolders() => host.McpWorkspaceFolders();
    private static int? CallerOf(JsonObject args) => DawnScene.CallerOf(args);
    private void QueueMcp(HexMcpCall call) => host.QueueMcp(call);
    private bool StartMcp() => host.StartMcp();
    private void StopMcp() => host.StopMcp();
    private McpServer MakeMcpServer(string? tag) => host.MakeMcpServer(tag);
    private HexMcpTools McpTools => host.McpTools;
    private void AskText(string title, string message, string start, string go, Action<string> answered, Action<TextBox>? extra = null, (int From, int To)? selected = null)
        => host.AskText(title, message, start, go, answered, extra, selected);
    private void Ask(Task<string?> asked, Action<string> picked) => host.Ask(asked, picked);
    private void InBackground<T>(string doing, Func<T> work, Action<T> done, bool quiet = false) => Context.Work.InBackground(doing, work, done, quiet);
    private static void OffThread(string what, Action run) => DawnScene.OffThread(what, run);
    private void OpenInBrowser(string url) => host.OpenInBrowser(url);
    private Panel StripedCard(Vector4 stripe, float pad = 10.0f) => host.StripedCard(stripe, pad);
    private static Button Picker(string label, string icon, bool selected, string tooltip, Action pressed) => DawnScene.Picker(label, icon, selected, tooltip, pressed);
    private string JoinAgentCardDetails(params string?[] parts) => host.JoinAgentCardDetails(parts);
    private static int IndexIn(UIComponent parent, UIComponent child) => DawnScene.IndexIn(parent, child);
    private static void ClearRows(UIComponent rows) => DawnScene.ClearRows(rows);
    private void DiskChangedText(HexDocument open, string text) => host.DiskChangedText(open, text);
    private MergeEditor OpenMergeEditor(MergeSession session) => host.OpenMergeEditor(session);

    // ---- Agentic forwarding ----

    private IAgentChatList agentChats => host.AgentChats;
    private HexAgentChat? agentChat { get => host.AgentChat; set => host.AgentChat = value; }
    private Panel? agentsView => host.AgentsView;
    private Panel? noonView => host.NoonView;
    private CodeEditor? agentsInput => host.AgentsInput;
    private Panel agentsCompose => host.AgentsCompose!;
    private float agentsComposeTall => host.AgentsComposeTall;
    private StackPanel agentsOptions => host.AgentsOptions!;
    private Button agentsSend => host.AgentsSend!;
    private Button agentsStop => host.AgentsStop!;
    private Label agentsPlaceholder => host.AgentsPlaceholder!;
    private ScrollPanel agentsScroll => host.AgentsScroll!;
    private Panel agentsList => host.AgentsList!;
    private StackPanel agentsListRows => host.AgentsListRows!;
    private ScrollPanel agentsListScroll => host.AgentsListScroll!;
    private ScrollPanel noonFleetScroll => host.NoonFleetScroll!;
    private StackPanel noonFleetRows => host.NoonFleetRows!;
    private Panel noonFleet => host.NoonFleet!;
    private Button noonFleetBack => host.NoonFleetBack!;
    private bool noonNarrow => host.NoonNarrow;
    private int agentChatsMade { get => host.AgentChatsMade; set => host.AgentChatsMade = value; }
    private string? agentPicked { get => host.AgentPicked; set => host.AgentPicked = value; }
    private float agentsWait { get => host.AgentsWait; set => host.AgentsWait = value; }
    private float noonWait { get => host.NoonWait; set => host.NoonWait = value; }
    private string agentsOptionsDrawn { get => host.AgentsOptionsDrawn; set => host.AgentsOptionsDrawn = value; }
    private long agentsListDrawn { get => host.AgentsListDrawn; set => host.AgentsListDrawn = value; }
    private long noonFleetDrawn { get => host.NoonFleetDrawn; set => host.NoonFleetDrawn = value; }
    private bool agentsListOpen { get => host.AgentsListOpen; set => host.AgentsListOpen = value; }
    private HexAgentChat? ChatById(int id) => host.AgentChatById(id);
    private void OpenAgentChat(HexAgentChat chat) => host.OpenAgentChat(chat);
    private void ShowDraftOf(HexAgentChat? chat) => host.ShowDraftOf(chat);
    private void NewAgentChat() => host.NewAgentChat();
    private void ShowAgentsPanel() => host.ShowAgentsPanel();
    private void PlaceAgentsList() => host.PlaceAgentsList();
    private void InvalidateAgentsList() => host.InvalidateAgentsList();
    private void InvalidateNoonFleet() => host.InvalidateNoonFleet();
    private void InvalidateAgentOptions() => host.InvalidateAgentOptions();
    private void DrawAgentsList() => host.DrawAgentsList();
    private void DrawAgentOptions() => host.DrawAgentOptions();
    private string ChatName(int id) => ChatById(id) is { } chat ? $"#{id} {chat.Shown}" : $"#{id}";
    private void AddStartingChat(HexAgentChat chat) => host.AddStartingAgentChat(chat);
    private void RemoveStartingChat(HexAgentChat chat) => host.RemoveStartingAgentChat(chat);
    private bool IsChatStarting(HexAgentChat chat) => host.IsAgentChatStarting(chat);
    private void CloseAgentChat(HexAgentChat chat) => host.CloseAgentChat(chat);
    private void PublishAgentStatuses() => host.PublishAgentStatuses();
    private void FleetPicked() => host.FleetPicked();
    private void RememberAsked(string asked) => host.RememberAsked(asked);
    private bool AgentRunBusy(HexAgentChat chat) => host.IsAgentRunBusy(chat);
    private string ChatStateWord(HexAgentChat chat) => host.ChatStateWord(chat);
    private Panel? agentsWaitStrip => host.AgentsWaitStrip;
    private Panel? agentsTyping => host.AgentsTyping;
    private void ShowTyping(HexAgentChat chat, bool still = false) => host.ShowTyping(chat, still);
    private void Deliver(HexAgentChat target, HexAgentChat? from, string kind, string text, bool directive = false, string? fromName = null, bool allowStopped = true)
        => host.DeliverAgentMail(target, from, kind, text, directive, fromName, allowStopped);
    private HexAgentCardView AgentCardOf(HexAgentChat chat, int step, bool closable, bool quiet = false, bool rail = false, LinkRemoteCard? remote = null, HexAgentApprovalStatus? approval = null, bool waiting = false)
        => host.AgentCardOf(chat, step, closable, quiet, rail, remote, approval, waiting);

    // ---- ILinkModuleService ----

    bool ILinkModuleService.LinkOn => LinkOn;
    bool ILinkModuleService.HasLinkItemOrServices => linkItem is not null || linkServices is not null;
    bool ILinkModuleService.HasLinkEditorNotices => linkEditorNotices is not null;
    int ILinkModuleService.LinkEditorNoticesCount => linkEditorNotices is not null ? linkEditorNotices.Children.Count : -1;
    bool ILinkModuleService.HasLinkTalkPanel => linkTalkPanel is not null;
    bool ILinkModuleService.LinkTalkOpen => linkTalkOpen;
    int ILinkModuleService.LinkPeersCount => LinkPeers.Count;
    int ILinkModuleService.LinkVersion => LinkVersion;
    string ILinkModuleService.LinkData => linkData;
    string ILinkModuleService.LinkNameWanted => LinkNameWanted;
    HexLinkDevice? ILinkModuleService.LinkDevice => LinkDevice;
    bool ILinkModuleService.LinkBadgesShown => LinkBadgesShown;
    bool ILinkModuleService.LinkFleetShown => LinkFleetShown;
    float ILinkModuleService.LinkBannerTall => LinkBannerTall;
    Panel? ILinkModuleService.LinkBanner => linkBanner;
    HexLinkRemoteCard? ILinkModuleService.LinkRemoteOpen { get => linkRemoteOpen; set => linkRemoteOpen = value; }
    (string Device, int Place)? ILinkModuleService.LinkAiQueuedAt { get => linkAiQueuedAt; set => linkAiQueuedAt = value; }

    void ILinkModuleService.BuildLink() => BuildLink();
    void ILinkModuleService.ApplyLink(bool restart) => ApplyLink(restart);
    void ILinkModuleService.UpdateLink(float dt) => UpdateLink(dt);
    void ILinkModuleService.StopLink() => StopLink();
    void ILinkModuleService.PostLink(Action action) => PostLink(action);
    void ILinkModuleService.CloseLinkWindow()
    {
        if (linkWindow is { } devices)
        {
            devices.Close();
            linkWindow = null;
        }
    }
    void ILinkModuleService.FitLinkEditorNotices(float centerWidth) => FitLinkEditorNotices(centerWidth);
    void ILinkModuleService.MarkLinkEditorNotices() => MarkLinkEditorNotices();
    float ILinkModuleService.FitLinkTalk(float room, float height) => FitLinkTalk(room, height);
    void ILinkModuleService.AddLinkTalkMenu(Menu menu) => AddLinkTalkMenu(menu);
    void ILinkModuleService.AddLinkMenu(Menu menu, string? path, bool includeClaims, bool includeHold) => AddLinkMenu(menu, path, includeClaims, includeHold);
    IReadOnlyList<Vector4>? ILinkModuleService.LinkExplorerPresenceColors(string path) => linkExplorerPresence?.GetValueOrDefault(path);
    UINotification ILinkModuleService.NotifyError(string message) => NotifyError(message);
    UINotification ILinkModuleService.NotifyDone(string message, params (string Label, Action Pressed)[] actions) => NotifyDone(message, actions);
    string ILinkModuleService.AiEditModelText(AiEditModel model) => AiEditModelText(model);
    bool ILinkModuleService.IsUnderLinkPrivateDraft(string path)
    {
        foreach (var draft in linkPrivateDrafts.Values)
            if (PlatformPaths.IsUnder(path, draft.Root))
                return true;
        return false;
    }
    bool ILinkModuleService.TryGetPeerHandoff(string? activeDocumentPath, int caretLine, out string label, out Vector4? colour, out Action? follow)
    {
        string? hereWire = activeDocumentPath is { } herePath ? LinkWireOf(herePath) : null;
        IReadOnlyList<HexLinkPeer> peers = LinkPeers;
        for (int i = 0; i < peers.Count; i++)
        {
            HexLinkPeer peer = peers[i];
            if (peer.IsClosed)
                continue;
            if (!LinkPresence.TryGetValue(peer.Device.Id, out LinkPresenceSeen? seen) || seen.Presence is not { File.Length: > 0 } presence)
                continue;
            bool sameFile = hereWire is not null && PlatformPaths.Comparer.Equals(hereWire, presence.File);
            if (sameFile && Math.Abs(presence.Line - caretLine) < 5)
                continue;

            string targetPeer = peer.Device.Id;
            string fileName = Path.GetFileName(presence.File);
            label = $"{peer.Device.Name} · {fileName}";
            colour = LinkDeviceColour(targetPeer);
            follow = () => LinkFollow(targetPeer);
            return true;
        }
        label = string.Empty;
        colour = null;
        follow = null;
        return false;
    }
    string? ILinkModuleService.FindLinkedPeerName(string fingerprint)
    {
        HexLinkPeer? peer = LinkPeers.FirstOrDefault(each => string.Equals(each.Device.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
        return peer is null ? null : LinkNameOf(peer.Device.Id, peer.Device.Name);
    }

    bool ILinkModuleService.IsLinkLiveSaveInFlight(HexDocument open) =>
        LinkLiveOf(open) is { } shared && (shared.DiskSaveInFlight > 0 || shared.Room?.SavingFile == true);
    bool ILinkModuleService.TryLinkLiveApplyObservedDiskChange(HexDocument open, string path, string text)
    {
        if (LinkLiveOf(open) is not { } shared)
            return false;
        if (shared is { Draft: null, Room: { } room } && room.SavedOnDisk() is { } saved && text == saved.Text)
        {
            LinkLiveSetDiskSave(shared, saved.Receipt, text, open.DiskText);
            return true;
        }
        return shared is { Room: null, Draft: null } && LinkLiveCheckObservedDisk(shared, path, text);
    }
    bool ILinkModuleService.LinkLiveTrySave(HexDocument document, string path) => LinkLiveTrySave(document, path);
    bool ILinkModuleService.HasLinkLiveDoc(HexDocument? open) => LinkLiveOf(open) is not null;
    IEnumerable<McpToolResult?> ILinkModuleService.LinkLiveAgentWrite(JsonObject args, HexDocument open, string rawText, string newText, string done)
        => LinkLiveOf(open) is { } live ? LinkLiveAgentWrite(args, live, rawText, newText, done) : [];

    void ILinkModuleService.LinkClaimExplorerRow(UITreeItem row, string path) => LinkClaimExplorerRow(row, path);
    void ILinkModuleService.LinkConflictCopyMark(UITreeItem row, string path) => LinkConflictCopyMark(row, path);
    void ILinkModuleService.LinkHoldExplorerMark(UITreeItem row, string path) => LinkHoldExplorerMark(row, path);
    string? ILinkModuleService.LinkScopePrivateAgentCall(int caller, string name, JsonObject arguments) => LinkScopePrivateAgentCall(caller, name, arguments);
    Task<string?>? ILinkModuleService.LinkPreparePrivateAgentPath(int caller, string name, JsonObject arguments, CancellationToken cancel)
        => LinkPreparePrivateAgentPath(caller, name, arguments, cancel);
    McpToolResult? ILinkModuleService.LinkClaimGuard(JsonObject args, IEnumerable<string> paths) => LinkClaimGuard(args, paths);
    string ILinkModuleService.LinkEditNotes(string path) => LinkEditNotes(path);
    HexAnswer ILinkModuleService.LinkSymbolLocations(HexCodeIndex index, JsonObject args) => LinkSymbolLocations(index, args);
    HexCodeIndex ILinkModuleService.LinkAgentIndex(int? caller) => LinkAgentIndex(caller);
    string? ILinkModuleService.LinkPrivateAgentRoot(int? caller) => LinkPrivateAgentRoot(caller);
    void ILinkModuleService.LinkRememberPrivateTab(int caller, string tabTitle) => LinkRememberPrivateTab(caller, tabTitle);
    HexMcpTool ILinkModuleService.LinkHoldTool() => LinkHoldTool();
    IEnumerable<HexMcpTool> ILinkModuleService.LinkTools() => LinkTools();
    IEnumerable<HexMcpTool> ILinkModuleService.LinkClaimTools() => LinkClaimTools();
    HexMcpTool ILinkModuleService.LinkDeviceDiscoveryTool() => LinkDeviceDiscoveryTool();
    Task<T> ILinkModuleService.OnEditorForLink<T>(Func<T> run) => OnEditorForLink(run);
    HexLinkTabStamp ILinkModuleService.LinkTabBeforeWrite(string full) => LinkTabBeforeWrite(full);
    bool ILinkModuleService.LinkTakeIntoTab(string full, string text, HexLinkTabStamp before) => LinkTakeIntoTab(full, text, before);
    List<(string Text, Action Picked)> ILinkModuleService.LinkPaletteCommands() => LinkPaletteCommands();
    void ILinkModuleService.LinkUpdateExplorerPresence(bool rowsOnly) => LinkUpdateExplorerPresence(rowsOnly);
    void ILinkModuleService.LinkExplorerFileMenu(ExplorerEntry entry, bool includeClaims) => LinkExplorerFileMenu(entry, includeClaims);
    string? ILinkModuleService.LinkRemoteTitle(HexDocument document) => LinkRemoteTitle(document);
    string? ILinkModuleService.LinkLiveTooltip(HexDocument document) => LinkLiveTooltip(document);
    string? ILinkModuleService.LinkRemoteTooltip(HexDocument document) => LinkRemoteTooltip(document);
    IReadOnlyList<Vector4> ILinkModuleService.LinkLiveTabColors(HexDocument document) => LinkLiveTabColors(document);
    void ILinkModuleService.LinkClaimTab(HexDocument document, StripTab tab) => LinkClaimTab(document, tab);
    void ILinkModuleService.LinkHoldTabMark(HexDocument document, StripTab tab) => LinkHoldTabMark(document, tab);

    // Agentic integration bridge
    long ILinkModuleService.LinkFleetKey() => LinkFleetKey();
    long ILinkModuleService.LinkRunsOnKey() => LinkRunsOnKey();
    bool ILinkModuleService.LinkChatOnline(string deviceId) => LinkChatOnline(deviceId);
    string ILinkModuleService.LinkChatOfflineReason(string deviceName) => LinkChatOfflineReason(deviceName);
    bool ILinkModuleService.LinkMaySteer(HexAgentChat? chat) => LinkMaySteer(chat);
    bool? ILinkModuleService.LinkCanCompose() => LinkCanCompose();
    bool ILinkModuleService.LinkSendFromBox(string asked) => LinkSendFromBox(asked);
    bool ILinkModuleService.LinkStopRemote(HexAgentChat? chat) => LinkStopRemote(chat);
    void ILinkModuleService.LinkRemoteTick() => LinkRemoteTick();
    void ILinkModuleService.DrawLinkBanner() => DrawLinkBanner();
    void ILinkModuleService.LinkSayGrantsMoved() => LinkSayGrantsMoved();
    bool ILinkModuleService.DrawLinkRunsOn() => DrawLinkRunsOn();
    float ILinkModuleService.LinkFleetSections(StackPanel rows, List<Action<float>> refreshes, float inset) => LinkFleetSections(rows, refreshes, inset);
    float ILinkModuleService.LinkCardBadge(UIComponent root, HexLinkRemoteCard? remote, float y, out Badge? badge) => LinkCardBadge(root, remote, y, out badge);
    string ILinkModuleService.LinkStarterOf(HexLinkRemoteCard remote, string system, string startedHere) => LinkStarterOf(remote, system, startedHere);
    string ILinkModuleService.LinkStarterTip(HexLinkRemoteCard remote, HexAgentChat chat) => LinkStarterTip(remote, chat);
    void ILinkModuleService.OpenRemoteChat(HexLinkRemoteCard remote) => OpenRemoteChat(remote);
    Menu ILinkModuleService.LinkRemoteMenu(HexLinkRemoteCard remote) => LinkRemoteMenu(remote);
    bool ILinkModuleService.LinkStartedHereContains(string deviceId, int chatId) => linkStartedHere.Contains((deviceId, chatId));
    bool ILinkModuleService.HasLinkRunsOnPeer => LinkRunsOnPeer() is not null;
    IReadOnlyList<HexLinkDevice> ILinkModuleService.LinkRunsOnDevices() => [.. LinkRunsOnDevices().Select(peer => peer.Device)];
    string ILinkModuleService.LinkNameOf(string id, string fallback) => LinkNameOf(id, fallback);
    string? ILinkModuleService.LinkAgentFolder(HexAgentChat chat) => LinkAgentFolder(chat);
    void ILinkModuleService.LinkPrepareAgent(HexAgentChat chat, HexLinkPrivateAgentStart request, Action launch) => LinkPrepareAgent(chat, request, launch);
    string? ILinkModuleService.LinkPrivateAgentRequest(JsonObject args, out HexLinkPrivateAgentStart? prepare) => LinkPrivateAgentRequest(args, out prepare);
    void ILinkModuleService.LinkStopAgentPreparation(HexAgentChat chat) => LinkStopAgentPreparation(chat);
    void ILinkModuleService.LinkHubMoved() => LinkHubMoved();
    void ILinkModuleService.LinkPickRunsOn(string? deviceId) => LinkPickRunsOn(deviceId);
    Vector4? ILinkModuleService.LinkChatDimInk() => LinkChatDimInk();
    Vector4 ILinkModuleService.LinkChatReadableInk(Vector4 ink, bool chip) => LinkChatReadableInk(ink, chip);
    float ILinkModuleService.LinkChatChipWidth(Badge chip) => LinkChatChipWidth(chip);
    Panel ILinkModuleService.ListSectionHead(string key, string title, int count, string flagText, UIBadgeTone flagTone, bool open, Action<bool> toggle, Func<Menu>? menu, float inset)
        => ListSectionHead(key, title, count, flagText, flagTone, open, toggle, menu, inset);
    string ILinkModuleService.LinkAgentClaimFiles(JsonObject args) => LinkAgentClaimFiles(args);
    HexLinkPreApproval ILinkModuleService.LinkRemotePreApproval(string deviceId)
        => linkTrust?.Find(deviceId)?.RemotePreApproval ?? HexLinkPreApproval.Nothing;
    IEnumerable<string> ILinkModuleService.LinkPlanOverlaps(HexAgentChat chat, HexAgentPlan plan) => LinkPlanOverlaps(chat, plan);
    void ILinkModuleService.RemovePrivateAgentRoot(int chatId) => privateAgentRoots.TryRemove(chatId, out _);
    void ILinkModuleService.MoveChatListFocus(Button from, int step, bool headOnly) => MoveChatListFocus(from, step, headOnly);
    IEnumerable<McpToolResult?> ILinkModuleService.LinkClaimAgentMessage(JsonObject args) => LinkClaimAgentMessage(args);
    Vector4? ILinkModuleService.LinkBadgeColour(UIBadgeTone tone) => LinkBadgeColour(tone);
    void ILinkModuleService.ShowLinkWindow() => ShowLinkWindow();
    HexLinkRemoteCard? ILinkModuleService.LinkRemoteOf(HexAgentChat? chat) => LinkRemoteOf(chat);

    public void Dispose() => StopLink();
}
