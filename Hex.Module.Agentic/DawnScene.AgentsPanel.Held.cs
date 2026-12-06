using Hex.Dawn;

namespace Hex.Module.Agentic;

// What somebody typed for an agent while it works, held by Hex until the agent next says something (a line of its
// output, or its turn coming to an end), and written to it then. An agent takes what it's told between its steps, so
// holding it costs nothing, and meanwhile the queued bubble can be taken back into the box, changed and sent again.
// Written at once to the agent's stdin, a message there could never be taken back.
internal sealed partial class AgenticController
{
    // The messages held, oldest first, each with the line for the agent's stdin and what was typed for it
    private readonly List<(HexAgentChat Chat, HexAgentEntry Entry, string Line, string Asked)> heldSteers = [];

    /// <summary>Whether a queued row is one Hex still holds, so it can be taken back and changed.</summary>
    private bool IsHeld(HexAgentEntry entry) => heldSteers.Any(held => ReferenceEquals(held.Entry, entry));

    /// <summary>
    /// Whether a queued row can be pushed through right now — either still held by Hex or already written to stdin while
    /// the agent's current step/tool is still blocking it.
    /// </summary>
    private bool CanSendQueuedNow(HexAgentChat? chat, HexAgentEntry entry) =>
        entry.Queued && (IsHeld(entry) || (chat is { Running: true } && SteeredRun(chat) is not null));

    /// <summary>
    /// A chat's held messages written to its agent, in the order they were typed. One the agent can't take now (it's gone)
    /// is marked as never heard, the way one that couldn't be written was.
    /// </summary>
    private void FlushSteers(HexAgentChat chat)
    {
        for (int i = 0; i < heldSteers.Count; i++)
        {
            var held = heldSteers[i];
            if (held.Chat != chat)
                continue;
            heldSteers.RemoveAt(i--);
            Write(held);
        }
    }

    // A held message written to its agent, its bubble drawn again without the buttons a held one has, or marked as never
    // heard when the agent can't take it now
    private void Write((HexAgentChat Chat, HexAgentEntry Entry, string Line, string Asked) held)
    {
        if (SteeredRun(held.Chat) is { } run && run.Process.Send(held.Line))
        {
            held.Chat.Touch(held.Entry);
            return;
        }

        held.Entry.Queued = false;
        held.Entry.Unheard = true;
        held.Chat.Touch(held.Entry);
    }

    /// <summary>
    /// A queued message pushed through to its agent right now rather than waiting behind the current tool or turn.
    /// Handles both messages still held by Hex and ones already flushed to stdin while the agent hasn't taken them yet.
    /// When the agent supports an in-band interrupt (Claude Code, Codex, Local), sends it; when it does not (Antigravity)
    /// and has a live session, restarts the process in the same session with the message so it runs immediately.
    /// False when the entry is no longer queued.
    /// </summary>
    private bool SendHeldNow(HexAgentEntry entry)
    {
        int at = heldSteers.FindIndex(held => ReferenceEquals(held.Entry, entry));
        bool wasHeld = at >= 0;
        (HexAgentChat Chat, HexAgentEntry Entry, string Line, string Asked) held = default;
        HexAgentChat? chat;
        if (wasHeld)
        {
            held = heldSteers[at];
            heldSteers.RemoveAt(at);
            chat = held.Chat;
        }
        else
        {
            if (!entry.Queued)
                return false;
            chat = agentChats.FirstOrDefault(each => each.Entries.Contains(entry));
            if (chat is null)
                return false;
        }

        if (chat.Running && SteeredRun(chat) is { } run)
        {
            if (StopLine(run) is { Length: > 0 } interrupt)
            {
                run.Process.Send(interrupt);
                chat.Note(Said("agents_panel.sent_through"));
                if (wasHeld)
                    Write(held);
                else
                    chat.Touch(entry);
                return true;
            }

            // Agent has no in-band stop line (e.g. Antigravity stream-json): interrupt by restarting in the same session
            // so the queued message starts immediately instead of waiting behind a long-running tool.
            if (!string.IsNullOrWhiteSpace(chat.Session) && extensions.AgentRuns.TryGetValue(chat.Agent, out var extRun))
            {
                string prompt = entry.Text;
                string asked = wasHeld && held.Asked is { } heldAsked ? heldAsked : (entry.AskedText ?? entry.Text);
                string? contextLocation = entry.ContextLocation;

                // Remove any remaining held items for this chat before restarting so nothing leaks across runs.
                heldSteers.RemoveAll(item => item.Chat == chat);
                chat.Withdraw(entry);

                agentsStarting.Remove(chat);
                agentsStopping.Remove(chat);
                foreach (AgentRun active in agentRuns.Where(each => each.Chat == chat).ToList())
                {
                    active.Process.Dispose();
                    agentRuns.Remove(active);
                }
                chat.Done();
                chat.RunGoing = false;
                chat.Stopped = false;
                chat.Note(Said("agents_panel.sent_through"));
                StartAgent(chat, extRun.Extension, extRun.Run, prompt, asked, contextLocation);
                return true;
            }
        }

        if (wasHeld)
        {
            Write(held);
            return true;
        }

        return false;
    }

    // Whether a tool of the turn is still going, which a message waits behind
    private static bool ToolGoing(HexAgentChat chat)
    {
        for (int i = chat.Entries.Count - 1; i >= 0; i--)
        {
            HexAgentEntry entry = chat.Entries[i];
            if (entry.Kind == HexAgentEntryKind.User && !entry.Queued)
                return false;
            if (entry.Kind == HexAgentEntryKind.Tool && entry.State == HexAgentToolState.Running)
                return true;
        }
        return false;
    }

    /// <summary>
    /// A held message taken back out of the chat and put in the box to be changed, sent again as anything typed is. False
    /// when it had gone to the agent already.
    /// </summary>
    private bool EditHeld(HexAgentEntry entry)
    {
        int at = heldSteers.FindIndex(held => ReferenceEquals(held.Entry, entry));
        if (at < 0)
            return false;

        var held = heldSteers[at];
        heldSteers.RemoveAt(at);
        held.Chat.Withdraw(entry);
        if (agentChat != held.Chat)
            OpenAgentChat(held.Chat);
        agentsInput.Text = held.Asked;
        agentsInput.Focus();
        agentsInput.Document.MoveTo(new UITextPosition(agentsInput.Document.LineCount - 1, agentsInput.Document.LineAt(agentsInput.Document.LineCount - 1).Length));
        return true;
    }
}
