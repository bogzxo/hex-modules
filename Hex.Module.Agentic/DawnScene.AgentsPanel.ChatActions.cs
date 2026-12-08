using System.Globalization;

using Horizon.UI.Drawing;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// Actions and menus for individual agent chats: opening, closing, detaching, renaming, settling and keeping each chat's
// unsent draft while switching between chats.
internal sealed partial class AgenticController
{
    private string ChatName(int id) => ChatById(id) is { } chat ? $"#{id} {chat.Shown}" : $"#{id}";

    private bool AnyCanSettle()
    {
        for (int i = 0; i < agentChats.Count; i++)
        {
            if (CanSettle(agentChats[i]))
                return true;
        }
        return false;
    }

    private bool HasStartedChild(int chatId)
    {
        for (int i = 0; i < agentChats.Count; i++)
        {
            if (agentChats[i].Parent == chatId)
                return true;
        }
        return false;
    }

    private bool HasAgentChat(HexAgentChat chat)
    {
        for (int i = 0; i < agentChats.Count; i++)
        {
            if (agentChats[i] == chat)
                return true;
        }
        return false;
    }

    private HexAgentChat? LastAgentChat() => agentChats.Count > 0 ? agentChats[agentChats.Count - 1] : null;

    // What can be done to a chat from its row's menu
    private Menu ChatMenu(HexAgentChat chat)
    {
        var menu = new Menu("agent chat");
        menu.Add(Said("agents_panel.chat_open"), () => OpenAgentChat(chat), icon: "comment");
        // The same chat in the other place it's shown, Noon's middle or the side bar
        if (Face == HexFace.Noon)
            menu.Add(Said("agents_panel.chat_open_side"), () => { ShowFace(HexFace.Dawn); ShowAgentsPanel(); OpenAgentChat(chat); }, icon: "layout-sidebar-left");
        else
            menu.Add(Said("agents_panel.chat_open_noon"), () => { ShowFace(HexFace.Noon); OpenAgentChat(chat); }, icon: "robot");
        if (chat.Parent is { } parent)
        {
            if (ChatById(parent) is { } starter)
                menu.Add(Said("agents_panel.chat_open_parent"), () => OpenAgentChat(starter), icon: "arrow-up");
            menu.Add(Said("agents_panel.chat_detach"), () => DetachAgentChat(chat), icon: "debug-disconnect");
        }
        menu.AddSeparator();
        menu.Add(Said("agents_panel.chat_rename"), () => RenameAgentChat(chat), icon: "edit");
        menu.Add("Fork chat", () => ForkAgentChat(chat), icon: "repo-forked").IsEnabled = () => !chat.Running && chat.Entries.Count > 0;
        menu.Add(Said("agents_panel.chat_copy"), () =>
        {
            UICompositor.Copy(chat.LastReply(int.MaxValue));
            Say(Said("agents_panel.copied"));
        }, icon: "copy").IsEnabled = () => chat.LastReply().Length > 0;
        menu.Add(Said("agents_panel.chat_stop"), () => StopAgent(chat), icon: "debug-stop").IsEnabled = () => chat.Running;
        if (HasRunningStarted(chat))
            menu.Add(Said("agents_panel.chat_stop_all"), () => StopAgent(chat, withStarted: true), icon: "debug-stop");
        menu.AddSeparator();
        // Into the Finished group at once, or out of it again; and every finished chat not settled yet
        if (chat.Settled)
            menu.Add(Said("agents_panel.chat_unsettle"), () => SettleChat(chat, false), icon: "pinned");
        else
            menu.Add(Said("agents_panel.chat_settle"), () => SettleChat(chat, true), icon: "check-all").IsEnabled = () => CanSettle(chat);
        if (AnyCanSettle())
            menu.Add(Said("agents_panel.finished_settle_all"), SettleAllFinished, icon: "check-all");
        menu.AddSeparator();
        // Said with its subagents only when it has some, they go with it
        bool started = HasStartedChild(chat.Id);
        menu.Add(Said(started ? "agents_panel.chat_close_all" : "agents_panel.chat_close"), () => AskCloseAgentChat(chat), icon: "close");
        return menu;
    }

    /// <summary>Whether a chat can be settled now: asked something, not settled, done and nothing waiting on the person.</summary>
    private bool CanSettle(HexAgentChat chat) => !chat.Settled && chat.Entries.Count > 0 && !chat.Running && !chat.RunGoing && !NeedsYou(chat);

    /// <summary>
    /// A chat settled into the Finished group at once, the finished chats it started with it so its family goes in whole,
    /// or unsettled out of it, then settling by itself again only the usual while after. Both lists drawn again now.
    /// </summary>
    private void SettleChat(HexAgentChat chat, bool settled)
    {
        if (settled)
        {
            for (int i = 0; i < agentChats.Count; i++)
            {
                HexAgentChat each = agentChats[i];
                if ((each == chat || IsUnder(each, chat)) && CanSettle(each))
                    each.Settle(true);
            }
        }
        else
            chat.Settle(false);
        ChatsSettled();
    }

    /// <summary>Every finished chat not settled yet settled at once, from the Finished group's head or a chat's menu.</summary>
    private void SettleAllFinished()
    {
        for (int i = 0; i < agentChats.Count; i++)
        {
            HexAgentChat chat = agentChats[i];
            if (CanSettle(chat))
                chat.Settle(true);
        }
        ChatsSettled();
    }

    // The order worked out again and both lists drawn again for a chat settling, rather than at their next look
    private void ChatsSettled()
    {
        chatsOrderedFor = 0;
        agentsListDrawn = NOT_DRAWN;
        noonFleetDrawn = NOT_DRAWN;
        Engine.WindowManager.NoteChange();
    }

    /// <summary>A chat called something of somebody's own, what it was asked coming back when the name is left empty.</summary>
    private void RenameAgentChat(HexAgentChat chat)
    {
        BeginChatRename(chat);
    }

    /// <summary>Creates a new chat branching from an existing finished conversation, preserving its history and options.</summary>
    private void ForkAgentChat(HexAgentChat source)
    {
        var forked = new HexAgentChat(++agentChatsMade, source.Agent)
        {
            Model = source.Model,
            ContextUsed = source.ContextUsed,
            ContextLimit = source.ContextLimit,
            ForkFrom = source.Session
        };
        foreach (var (key, value) in source.Options)
            forked.Options[key] = value;
        if (source.Plan is { } plan)
            forked.SetPlan(plan);

        var clonedEntries = new List<HexAgentEntry>(source.Entries.Count);
        for (int i = 0; i < source.Entries.Count; i++)
        {
            HexAgentEntry entry = source.Entries[i];
            clonedEntries.Add(new HexAgentEntry(entry.Kind, entry.Text)
            {
                AskedText = entry.AskedText,
                ContextLocation = entry.ContextLocation,
                ToolId = entry.ToolId,
                ToolName = entry.ToolName,
                Input = entry.Input,
                Output = entry.Output,
                State = entry.State == HexAgentToolState.Running ? HexAgentToolState.Failed : entry.State,
                Started = entry.Started,
                Ended = entry.Ended,
                Checkpoints = entry.Checkpoints,
                Progress = entry.Progress,
                Steps = entry.Steps,
                Open = entry.Open,
                Unheard = entry.Unheard,
                Choices = entry.Choices,
                Recommended = entry.Recommended,
                Multiple = entry.Multiple,
                Deadline = entry.Deadline
            });
        }

        int dropped = CopyForkedHistory(hub.History, source.Key, forked.Key, source.Dropped);
        forked.Restore(source.Title, clonedEntries, dropped);
        forked.Name = $"{source.Shown} (fork)";
        agentChats.Add(forked);
        OpenAgentChat(forked);
    }

    /// <summary>A chat put on screen, what was being written for the one before left behind.</summary>
    private void OpenAgentChat(HexAgentChat chat)
    {
        // Picked from a narrow window's fleet, the middle comes back, the chat already open included
        FleetPicked();
        if (agentChat == chat)
            return;

        ShowDraftOf(chat);
    }

    internal static int CopyForkedHistory(HexAgentHistory? history, string sourceKey, string forkedKey, int sourceDropped) =>
        sourceDropped > 0 && history?.Copy(sourceKey, forkedKey) == true ? sourceDropped : 0;

    // What the person was writing in each chat and not sent yet, the code and staged attachments it was about with it,
    // put back when the chat is shown again.
    private sealed record AgentDraft(string Text, AgentDraftContext? Context, string[] Images);
    private readonly Dictionary<HexAgentChat, AgentDraft> agentDrafts = [];

    /// <summary>
    /// A chat on screen in place of the one before, what was being written for that one kept with it and what was being
    /// written for this one put back in the box, the caret at its end.
    /// </summary>
    private void ShowDraftOf(HexAgentChat? chat)
    {
        if (agentChat is not null && HasAgentChat(agentChat) && agentsInput is not null)
        {
            if (!AgentsInputEmpty() || agentDraftContext is not null || agentImages.Count > 0)
                agentDrafts[agentChat] = new AgentDraft(agentsInput.Text, agentDraftContext, [.. agentImages]);
            else
                agentDrafts.Remove(agentChat);
        }

        agentChat = chat;
        agentImages.Clear();
        if (chat is not null && agentDrafts.Remove(chat, out AgentDraft? draft))
        {
            agentDraftContext = draft.Context;
            agentImages.AddRange(draft.Images);
            if (agentsInput is not null)
            {
                agentsInput.Text = draft.Text;
                string[] lines = draft.Text.Split('\n');
                agentsInput.GoTo(lines.Length - 1, lines[^1].Length);
            }
        }
        else
        {
            agentDraftContext = null;
            if (agentsInput is not null && !AgentsInputEmpty())
                agentsInput.Text = string.Empty;
        }
        agentImagesVersion++;
        agentsOptionsDrawn = string.Empty;
    }

    /// <summary>
    /// A chat closed when the person says so: at once when nothing in it is working or waiting, otherwise once they've said
    /// yes to how many agents that stops, closing can't be undone.
    /// </summary>
    private void AskCloseAgentChat(HexAgentChat chat)
    {
        // Another device's chat is only put away here, it's that device's to close (DawnScene.LinkChats)
        if (LinkRemoteOf(chat) is not null)
        {
            if (agentChat == chat)
                ShowDraftOf(LastAgentChat());
            return;
        }

        List<HexAgentChat> family = FamilyOf(chat);
        int working = 0;
        for (int i = 0; i < family.Count; i++)
        {
            HexAgentChat each = family[i];
            if (each.Running || each.HasPending)
                working++;
        }
        if (working == 0)
        {
            CloseAgentChat(chat);
            return;
        }

        string yes = Said("agents_panel.close_go");
        string text = working == 1 ? Said("agents_panel.close_text_one") : Said("agents_panel.close_text", ("count", working.ToString(CultureInfo.InvariantCulture)));
        Context.Windows.Ask(Said("agents_panel.close_title"), text, [Said("git.discard_no"), yes], answer =>
        {
            if (answer == yes && HasAgentChat(chat))
                CloseAgentChat(chat);
        }, risky: yes);
    }

    private void DetachAgentChat(HexAgentChat chat)
    {
        if (!hub.Detach(chat))
            return;

        agentsListDrawn = noonFleetDrawn = NOT_DRAWN;
        noonContextDrawn = CONTEXT_NOT_DRAWN;
        familyFiltersStale = true;
        agentsWait = noonWait = 0.0f;
        PublishAgentStatuses();
        Engine.WindowManager.NoteChange();
    }

    /// <summary>A chat closed, its agent stopped, and the agents it started closed with it.</summary>
    private void CloseAgentChat(HexAgentChat chat)
    {
        List<HexAgentChat>? children = null;
        for (int i = 0; i < agentChats.Count; i++)
        {
            HexAgentChat each = agentChats[i];
            if (each.Parent == chat.Id)
                (children ??= []).Add(each);
        }
        if (children is not null)
        {
            for (int i = 0; i < children.Count; i++)
                CloseAgentChat(children[i]);
        }

        StopAgent(chat, withStarted: true);
        host.RemovePrivateAgentRoot(chat.Id);
        if (chat.LocalWorktreePath is { Length: > 0 } wtPath && chat.LocalWorktreeSourceRepo is { Length: > 0 } wtRepo)
        {
            string? wtBranch = chat.LocalWorktreeBranch;
            chat.LocalWorktreePath = null;
            chat.LocalWorktreeSourceRepo = null;
            chat.LocalWorktreeBranch = null;
            _ = Task.Run(() => Hex.Core.Git.HexLocalWorktrees.Remove(wtRepo, wtPath, wtBranch));
        }
        ForgetAgentReview(chat);
        EvictAgentRowCache(chat.Id);
        if (agentRowsFor.Chat == chat && chatSvgPictures.Count != 0)
        {
            // Detach the rows before releasing textures so a final tick cannot queue another render for this chat.
            agentsRows.Clear();
            ReleaseChatSvgPictures();
            agentRowsFor = default;
            agentsDrawn = (-1, -1);
        }
        agentChats.Remove(chat);
        agentDrafts.Remove(chat);
        if (agentChat == chat)
            ShowDraftOf(chat.Parent is { } parent && ChatById(parent) is { } starter ? starter : LastAgentChat());
    }
}
