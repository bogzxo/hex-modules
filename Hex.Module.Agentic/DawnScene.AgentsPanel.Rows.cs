using System.Numerics;

using Horizon.Rendering;
using Horizon.UI;
using Horizon.UI.Components;
using Horizon.UI.Drawing;
using Horizon.UI.Skinning;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// The rows of the Agents view. What you asked on a raised bubble at the right, what the agent said as
// Markdown at the left, what it thought dimmed, every tool it called as a row with an icon by its kind and how long it
// took, opening to say what it was given and what it said back. They're added as they come and only a row that changed
// is made again, so what's there stays put and what's new slides in (DawnScene.AgentsPanel.Motion).
internal sealed partial class AgenticController
{
    // The rows on screen, each with the entry, its rendered version, component, last seen version, and turn-end flag
    private readonly List<(HexAgentEntry Entry, int Version, UIComponent Row, int Seen, bool EndsTurn)> agentRowsShown = [];
    private (HexAgentChat? Chat, int Dropped, int Reshaped, bool Narrow, object? Skin, float Motion) agentRowsFor;
    private Panel? agentsTyping;

    // Bounded LRU cache of recently viewed chats' materialized rows so switching among recent chats reuses built UI trees
    // without pinning unbounded memory (capped at AGENT_ROW_CACHE_CHATS chats).
    private const int AGENT_ROW_CACHE_CHATS = 6;
    private sealed class CachedChatRows(int chatId, bool narrow, object? skin, float motion)
    {
        public int ChatId { get; } = chatId;
        public bool Narrow { get; set; } = narrow;
        public object? Skin { get; set; } = skin;
        public float Motion { get; set; } = motion;
        public Dictionary<HexAgentEntry, (int Version, UIComponent Row, List<Action<float>>? Fits)> Rows { get; } = new(ReferenceEqualityComparer.Instance);
    }
    private readonly List<CachedChatRows> agentRowCache = [];

    private void SaveChatRowsToCache(HexAgentChat leaving, bool narrow, object? skin, float motion)
    {
        CachedChatRows? bucket = null;
        for (int i = 0; i < agentRowCache.Count; i++)
        {
            if (agentRowCache[i].ChatId == leaving.Id)
            {
                bucket = agentRowCache[i];
                agentRowCache.RemoveAt(i);
                break;
            }
        }
        if (bucket is null)
        {
            if (agentRowCache.Count >= AGENT_ROW_CACHE_CHATS)
                agentRowCache.RemoveAt(0);
            bucket = new CachedChatRows(leaving.Id, narrow, skin, motion);
        }
        else
        {
            bucket.Narrow = narrow;
            bucket.Skin = skin;
            bucket.Motion = motion;
            bucket.Rows.Clear();
        }

        HexAgentEntry? streamingEntry = agentStreamState?.Entry;
        for (int i = 0; i < agentRowsShown.Count; i++)
        {
            var shown = agentRowsShown[i];
            UIComponent row = shown.Row;
            if (ReferenceEquals(shown.Entry, streamingEntry))
                continue;
            if (agentsRows.IsWaiting(row) || row is Panel { Visible: false, Children.Count: 0 })
                continue;
            // Do not cache rows whose running timer labels are bound to dictionaries cleared on switch
            if (shown.Entry.State == HexAgentToolState.Running && shown.Entry.Kind == HexAgentEntryKind.Tool)
                continue;
            agentRowFits.TryGetValue(row, out List<Action<float>>? fits);
            bucket.Rows[shown.Entry] = (shown.Version, row, fits);
        }
        agentRowCache.Add(bucket);
    }

    private bool TryTakeCachedRow(HexAgentChat chat, HexAgentEntry entry, int version, out UIComponent row, out List<Action<float>>? fits)
    {
        for (int i = agentRowCache.Count - 1; i >= 0; i--)
        {
            CachedChatRows bucket = agentRowCache[i];
            if (bucket.ChatId != chat.Id)
                continue;
            if (bucket.Narrow != agentRowsFor.Narrow || !ReferenceEquals(bucket.Skin, agentRowsFor.Skin) || bucket.Motion != agentRowsFor.Motion)
            {
                agentRowCache.RemoveAt(i);
                break;
            }
            if (bucket.Rows.Remove(entry, out var cached) && cached.Version == version && cached.Row.Parent is null)
            {
                row = cached.Row;
                fits = cached.Fits;
                return true;
            }
            break;
        }
        row = null!;
        fits = null;
        return false;
    }

    private void EvictAgentRowCache(int chatId)
    {
        for (int i = agentRowCache.Count - 1; i >= 0; i--)
        {
            if (agentRowCache[i].ChatId == chatId)
            {
                agentRowCache.RemoveAt(i);
                break;
            }
        }
    }

    // Where each chat was scrolled to as another was put on screen, null for at its end (where it follows what comes),
    // and where the one put on screen goes back to once its rows are laid out
    private readonly Dictionary<int, float?> agentScrolls = [];
    private (HexAgentChat Chat, float? Offset)? agentScrollWanted;

    // How wide the rows have, from the side bar's width and never the scroll's own, a scroll bar coming and going
    // changed that and the chat flickered between the two
    private int AgentsWidth() => Math.Max(32, (int)agentsView.Size.X - 16);

    // Whether the rows are laid out narrow, the one thing about the width that makes them all again. Everything else of
    // the width is the fits' (see FitAgentRows), so a drag of the side bar moves along with the mouse without a row made
    // again. A long chat used to be rebuilt dozens of times a second and stuttered, then waited for the drag to stop and
    // jumped
    private bool AgentsNarrow() => AgentsWidth() < 210;

    // What each row does with a new width, made with the row, and the width they were last fitted to
    private readonly Dictionary<UIComponent, List<Action<float>>> agentRowFits = [];
    private int agentRowsFitted = -1;

    // The rows fitted to the width when it moved, a few sizes and lines set and nothing made again
    private void FitAgentRows()
    {
        int width = AgentsWidth();
        if (width == agentRowsFitted)
            return;
        agentRowsFitted = width;
        foreach (List<Action<float>> fits in agentRowFits.Values)
        {
            for (int i = 0; i < fits.Count; i++)
                fits[i](width);
        }
    }

    /// <summary>
    /// The chat's rows brought up to date. Another chat, a new width or a new theme makes them all again, otherwise a
    /// row is only made again when its entry changed and new ones are added at the end, sliding in.
    /// </summary>
    private void DrawAgentRows()
    {
        HexAgentChat? chat = agentChat;
        var key = (chat, chat?.Dropped ?? 0, chat?.Reshaped ?? 0, chat is { Entries.Count: > 0 } && AgentsNarrow(), (object?)Skin, settings.UiAnimation);
        bool fresh = key != agentRowsFor;

        // When older entries spill off the front during streaming, trim only the dropped prefix instead of rebuilding
        // every visible row and re-parsing markdown from scratch
        if (fresh && chat is { Entries.Count: > 0 } && ReferenceEquals(chat, agentRowsFor.Chat)
            && key.Item3 == agentRowsFor.Reshaped && key.Item4 == agentRowsFor.Narrow
            && ReferenceEquals(key.Item5, agentRowsFor.Skin) && key.Item6 == agentRowsFor.Motion)
        {
            int spilled = key.Item2 - agentRowsFor.Dropped;
            if (spilled > 0 && spilled <= agentRowsShown.Count)
            {
                // Past the button and the rows read back under it
                int prefixStart = agentsEarlier is not null ? 1 + agentsEarlierEntries.Count : 0;
                for (int i = 0; i < spilled; i++)
                {
                    var dropped = agentRowsShown[i];
                    agentRowFits.Remove(dropped.Row);
                    agentsRunningTimes.Remove(dropped.Entry);
                    runningSecondsShown.Remove(dropped.Entry);
                    agentsGroupTimes.Remove(dropped.Entry);
                    groupTenthsShown.Remove(dropped.Entry);
                    agentsQuestionTimes.Remove(dropped.Entry);
                }
                agentRowsShown.RemoveRange(0, spilled);
                agentsRows.RemoveRange(prefixStart, spilled);
                // If the new first entry was a hidden member of a spilled tool group, force it to rebuild as group head
                if (agentRowsShown.Count > 0 && agentRowsShown[0].Row is Panel { Visible: false, Children.Count: 0 })
                    agentRowsShown[0] = agentRowsShown[0] with { Version = int.MinValue, Seen = -1 };
                // The rows read back are that many further from the file's end now, the next read goes on from them
                if (agentsEarlierShown > 0)
                    agentsEarlierShown = Math.Min(chat.Dropped, agentsEarlierShown + spilled);
                UpdateAgentEarlierCount(chat);
                agentRowsFor = key;
                fresh = false;
            }
        }

        // Only another chat comes in moving, rows made again for a new width or theme are just there, and so is all of
        // it the first time it's drawn after the view was opened again
        bool still = agentsStill;
        agentsStill = false;
        bool arriving = fresh && chat != agentRowsFor.Chat && !still;
        if (fresh)
        {
            // The dots stay through rows made again for a new width, made again they started their bounce over and
            // slid in on every step of a drag
            Panel? typing = chat == agentRowsFor.Chat && ReferenceEquals(Skin, agentRowsFor.Skin) ? agentsTyping : null;

            // Another chat keeps where the one leaving was read to and goes back to where it was itself, the end for
            // one not read before, so going between chats never loses the place in either
            if (chat != agentRowsFor.Chat)
            {
                if (agentRowsFor.Chat is { } leaving)
                {
                    agentScrolls[leaving.Id] = agentsScroll.Offset >= agentsScroll.MaxOffset - 0.5f ? null : agentsScroll.Offset;
                    if (agentRowsShown.Count > 0)
                        SaveChatRowsToCache(leaving, agentRowsFor.Narrow, agentRowsFor.Skin, agentRowsFor.Motion);
                }
                agentScrollWanted = chat is null ? null : (chat, agentScrolls.GetValueOrDefault(chat.Id));
                agentScrollWantedScrolls = agentsScroll.Scrolls;
                agentsScroll.ScrollToEnd();
            }

            agentRowsFor = key;
            agentRowsShown.Clear();
            agentsRunningTimes.Clear();
            runningSecondsShown.Clear();
            agentsGroupTimes.Clear();
            groupTenthsShown.Clear();
            agentsQuestionTimes.Clear();
            agentRowFits.Clear();
            agentStreamState = null;
            agentsRows.Clear(keep: typing);
            agentsWaitingRow = null;

            agentsTyping = typing;
            if (chat is not { Entries.Count: > 0 })
            {
                if (typing is not null)
                    agentsRows.Remove(typing);
                agentsTyping = null;
                DrawAgentWelcome();
                return;
            }

            // The rows it no longer keeps, a press or a scroll to the top away, over the ones it does
            DrawAgentEarlier(chat);
        }

        if (chat is null)
            return;

        if (fresh)
            agentsRows.BeginBatch();
        try
        {
            for (int i = AgentRowsFrom(chat, fresh); i < chat.Entries.Count; i++)
            {
                HexAgentEntry entry = chat.Entries[i];

                // A call after the first of a group is drawn by the group's first row, its own place in the list kept by a row
                // of nothing so the rows still go one to an entry. The first row goes by what the whole group is
                bool member = InToolGroup(chat, i);
                int version = member ? entry.Version : Groupable(entry) ? ToolGroupKey(chat, i) : entry.Version;
                // A row made again once its turn is over, for the turn's line under it, or once it no longer ends it
                bool endsTurn = !member && EndsTurn(chat, i);
                if (!member)
                    version = version * 2 + (endsTurn ? 1 : 0);
                if (i < agentRowsShown.Count)
                {
                    if (agentRowsShown[i].Version == version)
                    {
                        if (agentRowsShown[i].Seen != entry.Version)
                            agentRowsShown[i] = agentRowsShown[i] with { Seen = entry.Version };
                        continue;
                    }

                    // The words being streamed are laid out again at most four times a second, each a whole Markdown parse and a new
                    // tree of labels for the row. What's left unmade is asked for again on the next look, and the last one, when the
                    // agent stops, is made at once (Running is no longer true)
                    bool isTailText = !fresh && i == chat.Entries.Count - 1 && entry.Kind is HexAgentEntryKind.Text or HexAgentEntryKind.Thinking;
                    if (isTailText && chat.Running
                        && ReferenceEquals(agentStreamRow, entry) && System.Environment.TickCount64 - agentStreamAt < STREAM_REBUILD_MS)
                    {
                        agentsDrawn = (-1, -1);
                        continue;
                    }

                    // A call that's become part of a group, or one that's left one, is made again as what it is now
                    bool wasMember = agentRowsShown[i].Row is Panel { Visible: false, Children.Count: 0 };
                    if (member && wasMember)
                    {
                        agentRowsShown[i] = (entry, version, agentRowsShown[i].Row, entry.Version, endsTurn);
                        continue;
                    }

                    // One not made yet is made as its entry is whenever it comes into sight, nothing to make again
                    UIComponent was = agentRowsShown[i].Row;
                    if (!member && agentsRows.IsWaiting(was))
                    {
                        agentRowsShown[i] = (entry, version, was, entry.Version, endsTurn);
                        continue;
                    }

                    // Streaming text that only grew at its tail: update only the unstable tail paragraph in place without
                    // re-parsing completed paragraphs above it or replacing the row in VirtualStack
                    if (isTailText && !endsTurn && TryUpdateStreamingMarkdown(entry))
                    {
                        agentRowsShown[i] = (entry, version, was, entry.Version, endsTurn);
                        agentStreamRow = entry;
                        agentStreamAt = System.Environment.TickCount64;
                        continue;
                    }

                    // Made again in its place, a tool that finished giving a little pop
                    if (agentStreamState is { Entry: var tracked } && ReferenceEquals(tracked, entry))
                        agentStreamState = null;
                    UIComponent made = member ? agentsRows.RentGroupedPlace() : FittedRowOf(chat, entry, endsTurn, i);
                    agentsRows.Replace(was, made);
                    agentRowFits.Remove(was);
                    agentRowsShown[i] = (entry, version, made, entry.Version, endsTurn);
                    agentStreamRow = entry;
                    agentStreamAt = System.Environment.TickCount64;
                    // A tool of its own that finished gives a little pop, a group changing as its calls come and go doesn't
                    if (entry.Kind == HexAgentEntryKind.Tool && !Groupable(entry) && entry.State != HexAgentToolState.Running)
                        PopRow(made);
                    continue;
                }

                int at = agentsTyping is null ? agentsRows.Children.Count : agentsRows.IndexOf(agentsTyping);

                // A whole chat put on screen has its rows made only as they come into sight, the dozen or two at its end
                // first, where every row it keeps was made at once
                if (fresh && !member)
                {
                    UIComponent place = agentsRows.RentWaitingPlace();
                    agentsRows.InsertLater(at, place, entry);
                    agentRowsShown.Add((entry, version, place, entry.Version, endsTurn));
                    continue;
                }

                UIComponent row = member ? agentsRows.RentGroupedPlace() : FittedRowOf(chat, entry, endsTurn, i);
                agentsRows.Insert(at, row, entry);
                agentRowsShown.Add((entry, version, row, entry.Version, endsTurn));
                if (!fresh && !member && i == chat.Entries.Count - 1 && entry.Kind is HexAgentEntryKind.Text or HexAgentEntryKind.Thinking)
                {
                    agentStreamRow = entry;
                    agentStreamAt = System.Environment.TickCount64;
                }

                // A row that just came slides in on its own, what was asked from the right where its bubble is
                if (member)
                    continue;
                if (!fresh && !still)
                    SlideRowIn(row, fromX: entry.Kind == HexAgentEntryKind.User ? 16.0f : 0.0f,
                        decorative: entry.Kind != HexAgentEntryKind.User);
            }
        }
        finally
        {
            if (fresh)
                agentsRows.EndBatch();
        }

        // Rows made in the moment after another chat came on screen come in quickly a few at a time, as a whole chat did
        if (arriving)
        {
            agentsArrivingUntil = System.Environment.TickCount64 + ARRIVING_MS;
            agentsArrived = 0;
        }

        ShowTyping(chat, still);
        FitAgentRows();
    }

    // The words row made again last while streaming, and when
    private const long STREAM_REBUILD_MS = 250;
    private HexAgentEntry? agentStreamRow;
    private long agentStreamAt;

    /// <summary>
    /// Where the rows have to be looked at again from: the first entry that's new or whose version moved since its row was
    /// made, taken back to the start of its group of calls and to the row before that, whose turn's end can move with it.
    /// What's before is not looked at, so a line streamed in goes through the tail and not the whole chat.
    /// </summary>
    private int AgentRowsFrom(HexAgentChat chat, bool fresh)
    {
        IReadOnlyList<HexAgentEntry> entries = chat.Entries;
        if (fresh || agentRowsShown.Count == 0 || entries.Count == 0)
            return 0;

        int first = Math.Min(agentRowsShown.Count, entries.Count - 1);
        for (int i = 0; i < first; i++)
        {
            if (agentRowsShown[i].Seen != entries[i].Version || !ReferenceEquals(agentRowsShown[i].Entry, entries[i]))
            {
                first = i;
                break;
            }
        }

        first = GroupStart(chat, first);
        return first == 0 ? 0 : GroupStart(chat, first - 1);
    }

    private static int GroupStart(HexAgentChat chat, int index)
    {
        while (index > 0 && InToolGroup(chat, index))
            index--;
        return index;
    }

    // How long after a chat comes on screen the rows made for it slide in, and how many have so far
    private const long ARRIVING_MS = 300;
    private long agentsArrivingUntil;
    private int agentsArrived;

    /// <summary>A row that waited for its place to come into sight made, and put in the place's stead among the rows shown.</summary>
    private UIComponent MadeLater(HexAgentChat chat, HexAgentEntry entry, UIComponent place)
    {
        int rowIndex = -1;
        int version = entry.Version;
        bool endsTurn = true;
        for (int i = 0; i < agentRowsShown.Count; i++)
        {
            if (ReferenceEquals(agentRowsShown[i].Row, place))
            {
                rowIndex = i;
                version = agentRowsShown[i].Version;
                endsTurn = agentRowsShown[i].EndsTurn;
                break;
            }
        }

        UIComponent made;
        if (TryTakeCachedRow(chat, entry, version, out UIComponent cached, out List<Action<float>>? fits))
        {
            made = cached;
            if (fits is { Count: > 0 })
            {
                agentRowFits[made] = fits;
                int width = AgentsWidth();
                for (int f = 0; f < fits.Count; f++)
                    fits[f](width);
            }
        }
        else
            made = FittedRowOf(chat, entry, endsTurn, rowIndex);

        if (rowIndex >= 0)
            agentRowsShown[rowIndex] = agentRowsShown[rowIndex] with { Row = made };
        if (System.Environment.TickCount64 < agentsArrivingUntil)
            SlideRowIn(made, Math.Min(agentsArrived++, 8) * 0.025f);
        return made;
    }

    // Whether the next rows drawn are just put there, the view having been opened again, see PlaceAgentsView
    private bool agentsStill;

    // When the dots were last wanted and weren't up, they come only once the agent's been quiet a moment
    private long typingWantedSince = -1;

    // How long the agent has to be quiet before the dots come, in milliseconds. Between one tool and the next they came
    // and went in a blink, which looked like a glitch
    private const long TYPING_AFTER_MS = 350;

    // The bouncing dots at the end while the agent's working and nothing of it is going on a row already
    private void ShowTyping(HexAgentChat chat, bool still = false)
    {
        bool quiet = chat.Running && chat.Entries is not [.., { Kind: HexAgentEntryKind.Tool, State: HexAgentToolState.Running }];
        long now = System.Environment.TickCount64;
        if (!quiet)
            typingWantedSince = -1;
        else if (typingWantedSince < 0)
            typingWantedSince = now;
        bool shown = quiet && now - typingWantedSince >= TYPING_AFTER_MS;
        // The row keeps its room the whole time the agent runs and only the dots come and go in it: a row put in and
        // taken out between one tool and the next moved everything above it by its height
        if (chat.Running && agentsTyping is null)
        {
            agentsTyping = agentsRows.Add(MakeTypingDots());
            BounceDots(agentsTyping);
            if (!still)
                SlideRowIn(agentsTyping, decorative: true);
        }
        else if (!chat.Running && agentsTyping is not null)
        {
            agentsRows.Remove(agentsTyping);
            agentsTyping = null;
        }
        else if (agentsTyping is not null && (agentsRows.Children.Count == 0 || !ReferenceEquals(agentsRows.Children[^1], agentsTyping)))
        {
            agentsRows.MoveChild(agentsTyping, agentsRows.Children.Count);
        }
        if (agentsTyping is not null)
            agentsTyping.Children[0].Visible = shown;

        // Its turn over but a task of its own still going (a build, a wait in the background): said at the end of the
        // chat with a way through, where the chat read as done and what was typed to it waited unseen
        if (chat.RunGoing && agentsWaitingRow is null)
        {
            agentsWaitingRow = agentsRows.Add(MakeWaitingRow(chat));
            if (!still)
                SlideRowIn(agentsWaitingRow, decorative: true);
        }
        else if (!chat.RunGoing && agentsWaitingRow is not null)
        {
            agentsRows.Remove(agentsWaitingRow);
            agentsWaitingRow = null;
        }
        else if (agentsWaitingRow is not null && (agentsRows.Children.Count == 0 || !ReferenceEquals(agentsRows.Children[^1], agentsWaitingRow)))
        {
            agentsRows.MoveChild(agentsWaitingRow, agentsRows.Children.Count);
        }
    }

    // The row at the end of a chat waiting on a task of its own, see ShowTyping
    private UIComponent? agentsWaitingRow;

    // A spinner and what it's waiting on, with Wake now and Stop
    private UIComponent MakeWaitingRow(HexAgentChat chat)
    {
        Vector4 raised = Skin?.Palette.Raised ?? new Vector4(1, 1, 1, 0.05f);
        var card = new Panel
        {
            Fill = UIFill.Horizontal, Size = new Vector2(0, 34), Radius = 6, Color = raised,
            Outline = ToolOutline(HexAgentToolState.Running, Skin), Padding = new UIEdges(10, 0, 8, 0)
        };
        string spin = settings.UiAnimation > 0 ? "loading~spin" : "watch";
        card.Add(new Label
        {
            Text = $"$({spin}) {UIRichText.Literal(Said("agents_panel.waiting_row"))}", TextScale = 0.13f,
            Anchor = Origin.Left, Pivot = Origin.Left
        });
        var actions = card.Add(new StackPanel { Direction = UIDirection.Horizontal, Spacing = 4, Anchor = Origin.Right, Pivot = Origin.Right, Size = new Vector2(0, 26) });
        actions.Add(new Button
        {
            Label = Said("agents_panel.waiting_wake"), Icon = "debug-continue", Style = "button_flat", Tone = UITone.Success, Tinted = true, Size = new Vector2(112, 26),
            LabelScale = 0.125f, Animated = false, Tooltip = Said("agents_panel.waiting_wake_tip"), OnPressed = () => WakeWaitingAgent(chat)
        });
        actions.Add(new Button
        {
            Label = Said("agents_panel.waiting_stop"), Icon = "debug-stop", Style = "button_flat", Tone = UITone.Danger, Tinted = true, Size = new Vector2(80, 26),
            LabelScale = 0.125f, Animated = false, OnPressed = () => StopAgent(chat)
        });
        return card;
    }

    /// <summary>
    /// A chat waiting on a task of its own woken now: the task and its process stopped and the agent started again in
    /// its session, told it was woken, what was sent to it meanwhile in front.
    /// </summary>
    private void WakeWaitingAgent(HexAgentChat chat)
    {
        if (!extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
            return;

        agentsStarting.Remove(chat);
        agentsStopping.Remove(chat);
        for (int i = agentRuns.Count - 1; i >= 0; i--)
        {
            if (agentRuns[i].Chat == chat)
                KillAgentRun(agentRuns[i]);
        }
        chat.RunGoing = false;
        chat.Stopped = false;
        string told = "You were woken by the person while you waited on a task of your own (a build, a wait in the background), which was stopped. Check what it left and carry on.";
        StartAgent(chat, run.Extension, run.Run, told, Said("agents_panel.waiting_woken"));
    }
}
