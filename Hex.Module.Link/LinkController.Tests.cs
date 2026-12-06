using System.Numerics;

using Hex.Core;
using Hex.Dawn;

using Horizon.UI;
using Horizon.UI.Components;

namespace Hex.Module.Link;

internal sealed partial class LinkController
{
    private const float MIN_SIDE = DawnScene.MIN_SIDE;
    private const long NOT_DRAWN = long.MinValue;

    private static IEnumerable<UIComponent> Descendants(UIComponent of) => DawnScene.Descendants(of);
    private static bool Near(float a, float b, float within = 0.5f) => DawnScene.Near(a, b, within);
    private static bool ShotWritten(string name) => DawnScene.ShotWritten(name);
    private static float PreferredSide(float saved, float usual) => DawnScene.PreferredSide(saved, usual);
    private static Vector4 Over(Vector4 color, Vector4 under) => DawnScene.Over(color, under);
    private float usualLeft => host.UsualLeft;
    private HexAgentPointer agentPointer => host.AgentPointer;
    private List<float>? perfFrames { get => host.PerfFrames; set => host.PerfFrames = value; }

    private void ApplyPanelSizes(bool instantly = false) => host.ApplyPanelSizes(instantly);
    private void CloseAll(HexDocument? except = null, bool onlySaved = false, bool keepPinned = false) => host.CloseAll(except, onlySaved, keepPinned);
    private void PressKeys(HexPointerScript test, string keys) => host.PressKeys(test, keys);
    private void Shot(string name) => host.Shot(name);
    private void SemanticShot(HexPointerScript test, string name) => host.SemanticShot(test, name);
    private void SetInterfaceSize(float size, bool remember) => host.SetInterfaceSize(size, remember);
    private Func<Vector2> FileRow(string name) => host.FileRow(name);
    private UITreeItem FileRow(string file, int depth) => host.FileRow(file, depth);
    private (float Left, float Center, float Right) ColumnWidths(float width) => host.ColumnWidths(width);

    void ILinkTestSurface.TidyLinkTest() => TidyLinkTest();

    void ILinkTestSurface.RunSelfTest(string suiteName, HexPointerScript test)
    {
        switch (suiteName)
        {
            case "link": TestLink(test); break;
            case "link-files": TestLinkFiles(test); break;
            case "link-hold": TestLinkHeldChanges(test); break;
            case "link-worktree": TestLinkWorktree(test); break;
            case "link-provision": TestLinkProvision(test); break;
            case "link-sync-upgrade": TestLinkSyncUpgrade(test); break;
            case "link-git-follow": TestLinkGitFollow(test); break;
            case "link-missing-repository": TestLinkMissingRepository(test); break;
            case "link-documents": TestLinkDocuments(test); break;
            case "link-public": TestLinkPublic(test); break;
            case "link-public-invites": TestLinkPublicInvites(test); break;
            case "link-editor-notices": TestLinkEditorNotices(test); break;
            case "link-talk": TestLinkTalk(test); break;
            case "link-claims": TestLinkClaims(test); break;
            case "link-peer": TestLinkPeer(test); break;
            case "link-cross": TestLinkCross(test); break;
            case "link-nearby": TestLinkNearby(test); break;
            case "link-ui": TestLinkUi(test); break;
            case "link-chats": TestLinkChats(test); break;
            case "link-idle": TestLinkIdle(test); break;
            case "link-layout": TestLinkLayout(test); break;
        }
    }
}
