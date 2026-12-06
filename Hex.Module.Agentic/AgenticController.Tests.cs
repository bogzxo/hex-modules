using Hex.Core;
using Hex.Dawn;

using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Agentic;

internal sealed partial class AgenticController
{
    private const float MIN_SIDE = DawnScene.MIN_SIDE;
    private const float GRIP_HOLD = DawnScene.GRIP_HOLD;
    private const float CARD_INSET = DawnScene.CARD_INSET;
    private static readonly string[] WEIGHED_STRETCHES = DawnScene.WEIGHED_STRETCHES;

    private static IEnumerable<UIComponent> Descendants(UIComponent of) => DawnScene.Descendants(of);
    private static bool Near(float a, float b, float within = 0.5f) => DawnScene.Near(a, b, within);
    private static bool ShotWritten(string name) => DawnScene.ShotWritten(name);
    private static float PreferredSide(float saved, float usual) => DawnScene.PreferredSide(saved, usual);

    private void ApplyPanelSizes(bool instantly = false) => host.ApplyPanelSizes(instantly);
    private void CloseAll(HexDocument? except = null, bool onlySaved = false, bool keepPinned = false) => host.CloseAll(except, onlySaved, keepPinned);
    private void CloseSettings() => host.CloseSettings();
    private HexDocument? OpenDocument(string path) => host.OpenDocument(path);
    private HexDocument NewDocument() => host.NewDocument();
    private void PressKeys(HexPointerScript test, string keys) => host.PressKeys(test, keys);
    private McpServer MakeMcpServer(string? tag) => host.MakeMcpServer(tag);
    private void StopMcp() => host.StopMcp();
    private HexMcpTools McpTools => host.McpTools;
    private HexAgentPointer agentPointer => host.AgentPointer;
    private UIDialog? textDialog => host.TextDialog;
    private Notifications toasts => host.Toasts;
    private HexTicks workTicks => host.WorkTicks;
    private HexTicks lateTicks => host.LateTicks;
    private HexTicks panelTicks => host.PanelTicks;
    private Panel? welcome => host.WelcomePanel;
    private bool welcomeWanted { get => host.WelcomeWanted; set => host.WelcomeWanted = value; }
    private IReadOnlyList<DawnScene.WelcomeSizing> welcomeSizes => host.WelcomeSizes;
    private Panel? plainPage => host.PlainPage;
    private (HexSplitter? Left, HexSplitter? Right) Splitters => host.Splitters;
    private void SetInterfaceSize(float size, bool remember) => host.SetInterfaceSize(size, remember);
    private void UseEditorSkin(string name, string? theme, bool save, bool followSystem = true) => host.UseEditorSkin(name, theme, save, followSystem);
    private long[] weighedStretches => host.WeighedStretches;
    private float usualLeft => host.UsualLeft;
    private int horizonAgentsWorking => host.HorizonAgentsWorking;
    private long horizonAgentFailedUntil { get => host.HorizonAgentFailedUntil; set => host.HorizonAgentFailedUntil = value; }
    private HexHorizon? HorizonLine => host.HorizonLine;
    private SettingsPage? AgentSettingsPage => host.ActiveSettingsPage;
    private void Shot(string name) => host.Shot(name);
    private void SemanticShot(HexPointerScript test, string name) => host.SemanticShot(test, name);

    Panel IAgenticTestSurface.NoonView => noonView;
    Panel IAgenticTestSurface.NoonFleet => noonFleet;
    StackPanel IAgenticTestSurface.NoonFleetRows => noonFleetRows;
    ScrollPanel IAgenticTestSurface.NoonFleetScroll => noonFleetScroll;
    Label IAgenticTestSurface.NoonFleetSummary => noonFleetSummary;
    Panel IAgenticTestSurface.NoonCenter => noonCenter;
    Panel IAgenticTestSurface.NoonContext => noonContext;
    ScrollPanel IAgenticTestSurface.NoonContextScroll => noonContextScroll;
    Button[] IAgenticTestSurface.NoonTabButtons => noonTabButtons;
    Badge[] IAgenticTestSurface.NoonTabCounts => noonTabCounts;
    float IAgenticTestSurface.NoonWait { get => noonWait; set => noonWait = value; }
    bool IAgenticTestSurface.NoonNarrow => noonNarrow;
    bool IAgenticTestSurface.NoonFleetOpened => noonFleetOpened;
    int IAgenticTestSurface.NoonStageIndex { get => (int)noonStage; set => noonStage = (NoonStage)value; }
    TextBox IAgenticTestSurface.NoonFleetFilter => noonFleetFilter;
    Button IAgenticTestSurface.NoonFleetBack => noonFleetBack;
    (HexSplitter? Fleet, HexSplitter? Context) IAgenticTestSurface.NoonSplitters => (noonFleetSplitter, noonContextSplitter);

    Panel IAgenticTestSurface.AgentsView => agentsView;
    ScrollPanel IAgenticTestSurface.AgentsScroll => agentsScroll;
    Panel IAgenticTestSurface.AgentsList => agentsList;
    StackPanel IAgenticTestSurface.AgentsListRows => agentsListRows;
    ScrollPanel IAgenticTestSurface.AgentsListScroll => agentsListScroll;
    Panel IAgenticTestSurface.AgentsCompose => agentsCompose;
    CodeEditor IAgenticTestSurface.AgentsInput => agentsInput;
    Button IAgenticTestSurface.AgentsSend => agentsSend;
    Button IAgenticTestSurface.AgentsStop => agentsStop;
    Button IAgenticTestSurface.AgentsHistory => agentsHistory;
    Button IAgenticTestSurface.AgentsNew => agentsNew;
    Button IAgenticTestSurface.AgentsHarness => agentsHarness;
    StackPanel IAgenticTestSurface.AgentsOptions => agentsOptions;
    Label IAgenticTestSurface.AgentsSubtitle => agentsSubtitle;
    IReadOnlyDictionary<int, int> IAgenticTestSurface.HubWaiting => hub.Waiting;
    long IAgenticTestSurface.HubVersion => hub.Version;
    int IAgenticTestSurface.AgentChatsMade { get => agentChatsMade; set => agentChatsMade = value; }
    float IAgenticTestSurface.AgentsWait { get => agentsWait; set => agentsWait = value; }
    string IAgenticTestSurface.AgentsOptionsDrawn { get => agentsOptionsDrawn; set => agentsOptionsDrawn = value; }
    long IAgenticTestSurface.AgentsListDrawn { get => agentsListDrawn; set => agentsListDrawn = value; }
    long IAgenticTestSurface.NoonFleetDrawn { get => noonFleetDrawn; set => noonFleetDrawn = value; }
    bool IAgenticTestSurface.AgentsListOpen { get => agentsListOpen; set => agentsListOpen = value; }
    Panel? IAgenticTestSurface.AgentsWaitStrip => agentsWaitStrip;
    Panel? IAgenticTestSurface.PictureFull => pictureFull;
    Panel? IAgenticTestSurface.AgentsTyping => agentsTyping;
    IAgentChatList IAgenticTestSurface.MutableChats => agentChats;
    IReadOnlySet<HexAgentChat> IAgenticTestSurface.AgentsStarting => agentsStarting;
    object? IAgenticTestSurface.AgentDraftContext => agentDraftContext;

    void IAgenticTestSurface.SetAgentDraftContext(string path, int version, int line, int column, int endLine, int endColumn, string source)
        => agentDraftContext = new AgentDraftContext(path, version, line, column, endLine, endColumn, source);
    string IAgenticTestSurface.AgentDraftPrompt(string instruction) => AgentDraftPrompt(instruction);
    string? IAgenticTestSurface.AgentDraftCaption() => AgentDraftCaption();
    void IAgenticTestSurface.RequestAgent(string kind) => RequestAgent(kind);
    void IAgenticTestSurface.ShowHarnessSaved() => ShowHarnessSaved();
    void IAgenticTestSurface.ShowFleet(bool shown) => ShowFleet(shown);
    string IAgenticTestSurface.NoonTabLabel(int stageIndex) => TabLabel((NoonStage)stageIndex);
    List<HexAgentChat> IAgenticTestSurface.FleetShownChats() => FleetShown().ConvertAll(each => each.Chat);
    List<HexAgentChat> IAgenticTestSurface.ChatsInOrderChats() => ChatsInOrder().ConvertAll(each => each.Chat);
    string IAgenticTestSurface.ChatStateWord(HexAgentChat chat) => HexAgentHub.StateWord(chat);
    void IAgenticTestSurface.DeliverMail(HexAgentChat target, HexAgentChat? from, string kind, string text, bool directive, string? fromName, bool allowStopped)
        => Deliver(target, from, kind, text, directive, fromName, allowStopped);
    void IAgenticTestSurface.PickNoonStage(int stageIndex) => ShowStage((NoonStage)stageIndex);
    void IAgenticTestSurface.TriggerPlanAdd(string text)
    {
        if (noonPlanAdd is not null)
            noonPlanAdd.Text = text;
    }
    void IAgenticTestSurface.SetPlanFilter(int filterIndex) => noonPlanFilter = (NoonPlanFilter)filterIndex;
    void IAgenticTestSurface.TogglePlanDoneShown(bool shown) => noonPlanDoneShown = shown;
    void IAgenticTestSurface.SelectAgentPicked(string? agentId) => agentPicked = agentId;
    string? IAgenticTestSurface.AgentPicked { get => agentPicked; set => agentPicked = value; }
    bool IAgenticTestSurface.TryGetAgentRun(string id) => extensions.AgentRuns.ContainsKey(id);
    int IAgenticTestSurface.ExtensionAgentRunsCount => extensions.AgentRuns.Count;
    bool IAgenticTestSurface.AnyActiveRunMatching(Func<string, bool> agentPredicate) => agentRuns.Any(run => agentPredicate(run.Chat.Agent));
    bool IAgenticTestSurface.IsAgentRunBusy(HexAgentChat chat) => AgentRunBusy(chat);
    void IAgenticTestSurface.AddStartingChat(HexAgentChat chat) => agentsStarting.Add(chat);
    void IAgenticTestSurface.RemoveStartingChat(HexAgentChat chat) => agentsStarting.Remove(chat);
    void IAgenticTestSurface.DrawAgentsList() => DrawAgentsList();
    void IAgenticTestSurface.DrawAgentOptions() => DrawAgentOptions();
    void IAgenticTestSurface.InvalidateAgentsList() => InvalidateAgentsList();
    void IAgenticTestSurface.InvalidateNoonFleet() => InvalidateNoonFleet();
    void IAgenticTestSurface.InvalidateAgentOptions() => InvalidateAgentOptions();
    void IAgenticTestSurface.CloseAgentChat(HexAgentChat chat) => CloseAgentChat(chat);
    bool IAgenticTestSurface.HasHubMail(HexAgentChat chat, string needle) => hub.MailOf(chat).All.Any(entry => entry.Mail.Text == needle);
    void IAgenticTestSurface.ShowPictureFull(string path) => ShowPictureFull(path);
    UIComponent? IAgenticTestSurface.GraphicStrip(string output) => GraphicStrip(output);
    void IAgenticTestSurface.ReleaseChatSvgPictures(UIComponent? row) => ReleaseChatSvgPictures(row);
    void IAgenticTestSurface.ShowTyping(HexAgentChat chat, bool still) => ShowTyping(chat, still);
    bool IAgenticTestSurface.SayMcpHint { get => SayMcpHint ?? true; set => SayMcpHint = value; }
    int IAgenticTestSurface.McpHintsSaid => McpHintsSaid;
    void IAgenticTestSurface.ForgetMcpHintSaid() => ForgetMcpHintSaid();
    void IAgenticTestSurface.ReviewAgentChanges() => ReviewAgentChanges();
    void IAgenticTestSurface.SettleAgentChanges(bool accept) => SettleAgentChanges(accept);
    void IAgenticTestSurface.UndoAgentReject() => UndoAgentReject();
    void IAgenticTestSurface.RunAgentMcpTest(HexPointerScript test, Action<string, System.Text.Json.Nodes.JsonObject?, float> ask) => TestAgentMcp(test, ask);
    void IAgenticTestSurface.RunSelfTest(string suiteName, HexPointerScript test)
    {
        switch (suiteName)
        {
            case "agent-commands": TestAgentCommands(test); break;
            case "agents-layout": TestAgentLayout(test); break;
            case "agents-rename": TestAgentsRename(test); break;
            case "agentic-perf": TestAgenticPerf(test); break;
            case "agents-markdown": TestAgentMarkdown(test); break;
            case "noon": TestNoon(test); break;
            case "noon-states": TestNoonStates(test); break;
            case "noon-plan": TestNoonPlan(test); break;
            case "noon-fleet": TestNoonFleet(test); break;
            case "noon-mail": TestNoonMail(test); break;
            case "noon-mail-turn": TestNoonMailTurn(test); break;
            case "noon-mail-steer": TestNoonMailSteer(test); break;
            case "noon-panel": TestNoonPanel(test); break;
            case "noon-keys": TestNoonKeys(test); break;
            case "noon-columns": TestNoonColumns(test); break;
            case "noon-looks": TestNoonLooks(test); break;
        }
    }
    private void TestNoonSideDrag(HexPointerScript test) => host.RunNoonSideDragTest(test);
}
