using System.Numerics;

using Horizon.Rendering;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// The rows of a chat it no longer keeps in memory, read back from its file only when somebody asks for them, a press on
// "Show earlier" over the first row it keeps, or scrolling to the top. A hundred at a time, each a row of the list of its
// own under the button, made as it comes into sight, and let go of again as soon as another chat is on screen. A long
// agent's chat held thousands of rows in memory and drew them all, only to be read now and then.
internal sealed partial class AgenticController
{
    // How many earlier rows are read back at a time
    private const int EARLIER_STEP = 100;

    // The button over the rows read back, and how many of them there are
    private StackPanel? agentsEarlier;
    private int agentsEarlierShown;

    // The entries read back, oldest first, each the row under the button at its place in the list (1 and on)
    private readonly List<HexAgentEntry> agentsEarlierEntries = [];

    // Ticks to wait after rows were read back before reading more at the top, their heights put right in the layout
    // between, which moves the chat down off the top
    private int agentsEarlierSettling;

    /// <summary>
    /// The block over the rows a chat keeps, made with the rows when the chat is drawn from the start. Nothing when the
    /// chat has never let a row go.
    /// </summary>
    private void DrawAgentEarlier(HexAgentChat chat)
    {
        agentsEarlier = null;
        agentsEarlierShown = 0;
        agentsEarlierEntries.Clear();
        agentsEarlierSettling = 0;
        if (chat.Dropped <= 0 || hub.History is null)
            return;

        agentsEarlier = agentsRows.Insert(0, new StackPanel { Fill = UIFill.Horizontal, Spacing = 8 });
        FillAgentEarlier(chat);
    }

    /// <summary>Updates the "Show earlier" counter in place when older rows spill off the top during streaming.</summary>
    private void UpdateAgentEarlierCount(HexAgentChat chat)
    {
        if (chat.Dropped <= 0 || hub.History is null)
            return;
        if (agentsEarlier is null)
        {
            DrawAgentEarlier(chat);
            return;
        }
        int left = chat.Dropped - agentsEarlierShown;
        if (left > 0 && agentsEarlier.Children.Count > 0 && agentsEarlier.Children[0] is Button button)
            button.Label = Said("agents_panel.earlier", ("count", left.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        else
            FillAgentEarlier(chat);
    }

    // The button, made again as more is read back, gone once there's nothing left in the file
    private void FillAgentEarlier(HexAgentChat chat)
    {
        if (agentsEarlier is null)
            return;

        Empty(agentsEarlier);
        int left = chat.Dropped - agentsEarlierShown;
        if (left > 0)
        {
            agentsEarlier.Add(new Button
            {
                Label = Said("agents_panel.earlier", ("count", left.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                Icon = "history", Style = "button_flat", Fill = UIFill.Horizontal, Size = new Vector2(0, 26), LabelScale = 0.125f,
                Animated = false, OnPressed = () => ShowAgentEarlier(chat)
            });
        }
    }

    /// <summary>
    /// Another hundred earlier rows read back over the ones shown, the chat kept where it was on screen as they come in
    /// above it: the row under the button stays put to the pixel in the layout they're measured in, a scroll going on
    /// carrying on from there. Read into one block at the top, the chat stayed at the top of it, which read the next
    /// hundred, and so on, running up to the chat's very start under a scroll.
    /// </summary>
    private void ShowAgentEarlier(HexAgentChat chat)
    {
        if (agentsEarlier is null || agentsEarlierShown >= chat.Dropped)
            return;

        // The first row under the button, a row read back before or the first the chat keeps, held where it is
        int under = agentsRows.IndexOf(agentsEarlier) + 1;
        agentsScroll.AnchorTo(under);

        int from = agentsEarlierShown;
        int take = Math.Min(chat.Dropped, agentsEarlierShown + EARLIER_STEP) - from;
        IReadOnlyList<HexAgentEntry> read = hub.History!.Read(chat.Key, from, take);
        agentsEarlierShown = from + take;

        // Oldest first under the button, over the ones read back before. Each made as it comes into sight
        agentsRows.BeginBatch();
        try
        {
            for (int i = 0; i < read.Count; i++)
            {
                HexAgentEntry entry = read[i];
                agentsRows.InsertLater(under + i, agentsRows.RentWaitingPlace(), entry, () => RowOf(chat, entry));
            }
        }
        finally
        {
            agentsRows.EndBatch();
        }
        agentsEarlierEntries.InsertRange(0, read);
        agentsEarlierSettling = 2;
        FillAgentEarlier(chat);
    }

    // How long the chat's been at its latest with earlier rows read back, before they go back to its file
    private const long EARLIER_KEPT_MS = 60_000;

    // When the chat came to its latest with earlier rows read back, null while it isn't there or has none
    private long? agentsEarlierAtEnd;

    /// <summary>
    /// Every tick, the next earlier rows read back when the chat's been scrolled to its very top. And those read back let
    /// go again once the chat has stayed at its latest for a minute, somebody done looking back, so a chat read far back
    /// once doesn't hold them for as long as it's open.
    /// </summary>
    private void LoadEarlierAtTop()
    {
        if (agentChat is not { } chat || agentsEarlier is null)
            return;
        if (agentsEarlierSettling > 0)
            agentsEarlierSettling--;
        else if (agentsEarlierShown < chat.Dropped && agentsScroll.MaxOffset > 0 && agentsScroll.Offset <= 1.0f && agentRowHeld is not { Ticks: > 0 })
            ShowAgentEarlier(chat);

        bool atEnd = agentsEarlierShown > 0 && agentsScroll.Offset >= agentsScroll.MaxOffset - 1.0f;
        if (!atEnd)
        {
            agentsEarlierAtEnd = null;
            return;
        }

        long now = System.Environment.TickCount64;
        agentsEarlierAtEnd ??= now;
        if (now - agentsEarlierAtEnd < EARLIER_KEPT_MS)
            return;
        agentsEarlierAtEnd = null;

        // The rows read back taken out from under the button, at the chat's end where none of them is in sight
        int under = agentsRows.IndexOf(agentsEarlier) + 1;
        agentsRows.RemoveRange(under, agentsEarlierEntries.Count);
        agentsEarlierEntries.Clear();
        agentsEarlierShown = 0;
        FillAgentEarlier(chat);
        agentsScroll.ScrollToEnd();
    }
}
