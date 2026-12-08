using System.Text;
using System.Text.Json.Nodes;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// Agents talking to each other while they work. A chat started by another can tell it what it finds as it goes, ask it
// something or say it's stuck, and the one that started it can steer it, pass on what another found, or answer. So a
// smarter model can sit in the middle, coordinating cheaper ones that explore, implement and test, each kept up to date
// with what the others learn. An agent that can be told more as it works (Claude Code) takes a message in at once,
// one that can't (Codex) finds it in its inbox between steps, and an instruction it never got to starts its next turn.
// Only chats of one family talk, the chat somebody started and everything under it.
internal sealed partial class AgenticController
{
    // The kinds a message can be, instruction being the one a finished agent is started again on
    private static readonly string[] MAIL_KINDS = ["finding", "question", "answer", "progress", "blocked", "instruction"];

    // The chats whose agent is in hex_agent_wait now, how many waits each, written off the editor's thread, kept by the hub
    private System.Collections.Concurrent.ConcurrentDictionary<int, int> agentsWaiting => hub.Waiting;

    /// <summary>Whether a chat's agent is waiting in hex_agent_wait, which a message to it wakes.</summary>
    private bool AgentWaiting(HexAgentChat chat) => hub.IsWaiting(chat);

    private IEnumerable<HexMcpTool> AgentMailTools() =>
    [
        new(new McpTool("hex_agent_message", "Message another agent",
            "Tell another agent of your family something while you both keep working, your parent by default (the chat that started you), or a chat you started, or one your parent started. Another chat whose open plan step names a file yours does can be told too, to agree who goes first. Say what you found as soon as it matters to the others, ask what you need to know, say when you're blocked, give instructions. An agent that can be told more as it works takes it in at once, the rest find it in hex_agent_inbox. A message of any kind (finding, progress, answer, question, blocked or instruction) to a chat that isn't working, one that finished or one the user stopped, starts a new turn for it with the message about a second later, messages arriving together in one turn, and the answer says it resumed it with your message. Not when the message answers one that chat sent you a second ago (so two agents can't wake each other for good), then it stays in the inbox. A chat whose agent system can't be resumed keeps it in its inbox, and the answer says so.",
            McpSchema.Object([
                ("text", McpSchema.String("What to tell it, complete in itself, path:line for code.")),
                ("to", new JsonObject { ["type"] = new JsonArray("integer", "string"), ["description"] = "Local chat ID, or device:chat for a linked holder." }),
                ("device", McpSchema.String("Optional linked device when to is numeric.")),
                ("kind", McpSchema.OneOf("What it is, finding by default.", MAIL_KINDS))], "text")), AgentMessage),
        new(new McpTool("hex_agent_inbox", "Read your messages",
            "The messages other agents sent you that you haven't read, who from and what kind, oldest first. Look between steps of a long task, an instruction from the agent that started you changes what you're to do.",
            McpSchema.Empty()), AgentInbox),
        new(new McpTool("hex_board_set", "Write shared family blackboard entry",
            "Store or update a structured finding, contract, or decision in the shared scratchpad for your agent family so sibling workers and coordinators can read it without repeating prose messages. Pass an empty value to remove a key.",
            McpSchema.Object([
                ("key", McpSchema.String("Short key name (e.g. 'api-contract', 'build-status').")),
                ("value", McpSchema.String("Value text to store, or empty string to delete the key."))], "key", "value")), BoardSet, TakesCaller: true),
        new(new McpTool("hex_board_get", "Read shared family blackboard",
            "Read one key or list all keys stored in your agent family's shared blackboard.",
            McpSchema.Object([("key", McpSchema.String("Optional key to read; omit to read all entries."))]), ReadOnly: true), BoardGet, TakesCaller: true)
    ];

    internal sealed record HexBoardEntry(string Value, string Author, long UpdatedAt);

    // Shared key-value scratchpad per agent family root ID (0 for external clients outside a chat family)
    private readonly Dictionary<int, Dictionary<string, HexBoardEntry>> familyBoards = [];

    private int BoardFamilyOf(JsonObject args) =>
        CallerOf(args) is { } caller && ChatById(caller) is { } chat ? RootOf(chat).Id : 0;

    internal IEnumerable<McpToolResult?> BoardSet(JsonObject args)
    {
        string key = (args.String("key") ?? string.Empty).Trim();
        if (key.Length == 0 || key.Length > 80)
        {
            yield return McpToolResult.Error("key must be 1 to 80 characters.");
            yield break;
        }
        string value = args.String("value") ?? string.Empty;
        int family = BoardFamilyOf(args);
        if (!familyBoards.TryGetValue(family, out var board))
            familyBoards[family] = board = new Dictionary<string, HexBoardEntry>(StringComparer.OrdinalIgnoreCase);

        if (value.Length == 0)
        {
            bool removed = board.Remove(key);
            yield return McpToolResult.Text(removed ? $"Removed '{key}' from family blackboard." : $"'{key}' was not set.");
            yield break;
        }

        string author = CallerOf(args) is { } caller && ChatById(caller) is { } chat ? MailName(chat) : "external";
        board[key] = new HexBoardEntry(value, author, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        yield return McpToolResult.Text($"Saved '{key}' ({value.Length} chars) to family blackboard.");
    }

    internal IEnumerable<McpToolResult?> BoardGet(JsonObject args)
    {
        int family = BoardFamilyOf(args);
        if (!familyBoards.TryGetValue(family, out var board) || board.Count == 0)
        {
            yield return McpToolResult.Text("Family blackboard is empty.");
            yield break;
        }

        if (args.String("key")?.Trim() is { Length: > 0 } key)
        {
            if (!board.TryGetValue(key, out HexBoardEntry? entry))
            {
                yield return McpToolResult.Error($"No blackboard entry '{key}'. Available keys: {string.Join(", ", board.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))}.");
                yield break;
            }
            yield return McpToolResult.Text($"[{key}] (by {entry.Author})\n{entry.Value}");
            yield break;
        }

        var sb = new StringBuilder($"{board.Count} blackboard entr{(board.Count == 1 ? "y" : "ies")}:\n");
        foreach (var (k, entry) in board.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append($"- {k} (by {entry.Author}): {entry.Value}\n");
        yield return McpToolResult.Text(sb.ToString().TrimEnd());
    }

    /// <summary>The chat at the top of a chat's family, the one somebody started.</summary>
    private HexAgentChat RootOf(HexAgentChat chat) => hub.RootOf(chat);

    // A chat as a message says who it's from
    private static string MailName(HexAgentChat chat) =>
        $"#{chat.Id}" + (chat.Name is { Length: > 0 } name ? $" \"{name}\"" : string.Empty);

    // A message as an agent reads it, who from and what kind first
    private static string MailText(HexAgentMail message) =>
        $"[{message.Kind} from {message.FromName}] {message.Text}";

    private IEnumerable<McpToolResult?> AgentMessage(JsonObject args)
    {
        if (args.String("device") is { Length: > 0 } || args.String("to")?.Contains(':') == true)
        {
            foreach (McpToolResult? step in LinkClaimAgentMessage(args)) yield return step;
            yield break;
        }
        HexAgentChat? from = CallerOf(args) is { } caller ? ChatById(caller) : null;
        string text = args.String("text") ?? string.Empty;
        string kind = args.String("kind") is { Length: > 0 } said ? said : "finding";
        int? target = args.Integer("to") ?? (int.TryParse(args.String("to"), out int read) ? read : null);
        HexAgentChat? to = target is { } id ? ChatById(id) : from?.Parent is { } parent ? ChatById(parent) : null;
        if (to is null)
        {
            yield return McpToolResult.Error(target is null
                ? "You weren't started by another agent, say which chat with to. hex_agent_list has them."
                : "There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (to == from)
        {
            yield return McpToolResult.Error("That's your own chat.");
            yield break;
        }

        // Chats of other families in the same checkout talk only to sort out work on the same files: when their open plan
        // steps name a file in common, or to answer one that wrote to them. Never an instruction, which would start or steer
        // an agent somebody else is running
        if (from is not null && RootOf(from) != RootOf(to))
        {
            bool coordinating = ShareClaim(from, to) || from.Mail.Any(message => message.From == to.Id);
            if (!coordinating || kind == "instruction")
            {
                yield return McpToolResult.Error(coordinating
                    ? $"#{to.Id} isn't of your family, so it can be told findings, questions, answers and progress about the files you share, not instructions."
                    : $"#{to.Id} isn't of your family. Chats of different families talk when their open plan steps name the same file (hex_plan_update with files) or to answer one that wrote to them.");
                yield break;
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            yield return McpToolResult.Error("Say something.");
            yield break;
        }

        yield return McpToolResult.Text(Deliver(to, from, kind, text, directive: kind == "instruction", fromName: HexLinkClaimCaller.Of(args)?.Name));
    }

    private IEnumerable<McpToolResult?> AgentInbox(JsonObject args)
    {
        if (CallerOf(args) is not { } caller || ChatById(caller) is not { } chat)
        {
            yield return McpToolResult.Error("Only an agent of a chat of the Agents panel has an inbox.");
            yield break;
        }

        HexAgentMail[] unread = chat.UnreadMail();
        if (unread.Length == 0)
        {
            yield return McpToolResult.Text("No new messages.");
            yield break;
        }

        chat.MailRead(unread[^1].Seq);
        yield return McpToolResult.Text(string.Join("\n\n", unread.Select(MailText)));
    }

    /// <summary>
    /// A message given to a chat's agent, at once when it's working and can be told more, otherwise kept for it to read,
    /// an instruction starting it again when it's finished. Both chats get a short note of it. Says what became of it.
    /// </summary>
    private string Deliver(HexAgentChat to, HexAgentChat? from, string kind, string text, bool directive, string? fromName = null,
        bool resume = true, bool allowStopped = true)
    {
        var message = new HexAgentMail(hub.NextMailSeq(), from?.Id, fromName ?? (from is null ? "an agent outside Hex's panel" : MailName(from)), kind, text, directive) { To = to.Id };
        to.Post(message);
        HexMailLog log = hub.MailOf(to);
        string line = OneLine(text, 160);
        from?.Note($"$(mail) to {MailName(to)} · {kind}: {line}");

        // Waiting for agents, it gets it from the wait, which this wakes. Said on its stdin it would only be read once
        // the wait was over, too late to steer the others on it
        if (to.Running && AgentWaiting(to))
        {
            log.Add(message, HexMailRoute.WokeWait);
            to.Note($"$(mail) from {message.FromName} · {kind}: {line}");
            return $"{MailName(to)} is waiting in hex_agent_wait, delivered now: the wait ends at once with the message.";
        }

        if (to.Running && SteeredRun(to) is not null)
        {
            // Everything it hasn't read goes in together, oldest first, so a message kept in its inbox earlier (it couldn't
            // be told more yet) isn't passed over by this one. Read only once written to the run, a write that fails
            // leaves them all in its mail
            HexAgentMail[] unread = to.UnreadMail();
            if (unread.Length == 0)
                unread = [message];
            if (SteerAgent(to, string.Join("\n\n", unread.Select(MailText)), typed: false))
            {
                log.Add(message, HexMailRoute.Steered);
                to.MailRead(unread[^1].Seq);
                // Written to its stdin, which an agent reads between its steps: not while a tool call is still going
                return ToolGoing(to)
                    ? $"{MailName(to)} is in a tool call that hasn't ended, it's queued on its stdin and it reads it when that call ends, not before."
                    : $"{MailName(to)} takes it in now, between its steps.";
            }
        }

        to.Note($"$(mail) from {message.FromName} · {kind}: {line}");
        if (to.Running)
        {
            log.Add(message, HexMailRoute.Inbox);
            return $"{MailName(to)} is working and can't be told more as it goes, queued in its inbox until it reads it (hex_agent_inbox, or its next hex_agent_wait)"
                + (directive ? ", and starts its next turn if it isn't read by the end of this one." : ".");
        }

        // Not working: any message from another agent starts a turn on it, a finished chat and a stopped one alike (a stopped
        // one only for a message that isn't an approval's question, and not for an echo of what it just sent)
        bool echo = from is not null && mailResume.Echo(from.Id, to.Id);
        if (from is not null)
            mailResume.Sent(from.Id, to.Id);
        if (resume && (!to.Stopped || allowStopped) && !echo)
        {
            if (!extensions.AgentRuns.ContainsKey(to.Agent))
            {
                log.Add(message, HexMailRoute.Inbox);
                return $"{MailName(to)}'s agent system can't be resumed, so the message is in its inbox and it reads it when it next works.";
            }

            // Already posted. The turn starts a moment later, once what comes with it is in, and once the previous run's
            // output has drained (TickMailResume), taking every message it hasn't read in the one turn
            mailResume.Schedule(to.Id);
            if (AgentRunBusy(to))
            {
                log.Add(message, HexMailRoute.Inbox);
                return $"{MailName(to)} is finishing its last turn, resumed it with your message: it's in its inbox and its next turn starts on it.";
            }

            log.Add(message, HexMailRoute.StartedTurn);
            return $"{MailName(to)} {(to.Stopped ? "was stopped" : "had finished")}, resumed it with your message. hex_agent_wait waits for it.";
        }

        log.Add(message, HexMailRoute.Inbox);
        return echo
            ? $"{MailName(to)} isn't working. It messaged you a moment ago, so this didn't start it again (against two agents waking each other for good), it reads it when it next works."
            : $"{MailName(to)} isn't working, it reads it when it next does.";
    }

    // The chats a message is waiting to start a turn for, and who messaged whom a moment ago
    private readonly HexMailResume mailResume = new();

    /// <summary>
    /// Every tick: the chats a message was kept for whose debounce is over start a turn on everything unread, one turn for
    /// the messages that came together. One whose last run hasn't drained yet waits for it, one that's working again by
    /// then reads its inbox as it goes.
    /// </summary>
    private void TickMailResume()
    {
        foreach (int id in mailResume.Ready())
        {
            if (ChatById(id) is not { } chat || chat.Running || chat.UnreadMail().Length == 0)
            {
                mailResume.Cancel(id);
                continue;
            }

            if (AgentRunBusy(chat))
                continue;

            mailResume.Take(id);
            if (!extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
                continue;

            chat.Stopped = false;
            StartAgent(chat, run.Extension, run.Run, string.Empty, "messages sent while it wasn't working");
        }
    }

    // Who a message typed in the panel's box is from, as the agent reads it
    private const string FROM_PERSON = HexAgentMail.PersonName;

    /// <summary>
    /// What somebody typed for an agent that's working but can't take it in on its stdin now, kept as an instruction in
    /// its mail. A wait for its agents is woken with it, otherwise it's read between steps or starts its next turn. Says
    /// in the person's words what became of it.
    /// </summary>
    private string DeliverFromPerson(HexAgentChat to, string text)
    {
        var message = new HexAgentMail(hub.NextMailSeq(), null, FROM_PERSON, "instruction", text, Directive: true) { To = to.Id };
        to.Post(message);
        hub.MailOf(to).Add(message, AgentWaiting(to) ? HexMailRoute.WokeWait : HexMailRoute.Inbox);
        return AgentWaiting(to)
            ? Said("agents_panel.told_waiting")
            : Said("agents_panel.told_inbox");
    }

    /// <summary>
    /// What a chat's agent is asked with what it hasn't read put in front, read from then on. An empty prompt when the
    /// messages are all there is to it.
    /// </summary>
    private static string UnreadPrompt(HexAgentChat chat, string prompt)
    {
        HexAgentMail[] unread = chat.UnreadMail();
        if (unread.Length == 0)
            return prompt;

        chat.MailRead(unread[^1].Seq);
        var said = new StringBuilder("Messages from the agents you work with, sent while you weren't working:\n\n");
        foreach (HexAgentMail message in unread)
            said.Append(MailText(message)).Append("\n\n");
        if (prompt.Length > 0)
            said.Append("---\n").Append(prompt);
        return said.ToString().TrimEnd();
    }

    /// <summary>
    /// A chat's turn over. An instruction it never read starts it again on what it was told, so a coordinator's word
    /// reaches an agent that couldn't be told as it worked. A stopped chat stays stopped.
    /// </summary>
    private void AfterAgentTurn(HexAgentChat chat)
    {
        if (chat.Running || chat.Stopped || !chat.UnreadMail().Any(message => message.Directive)
            || !extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
            return;

        StartAgent(chat, run.Extension, run.Run, string.Empty, "messages sent while it worked");
    }
}
