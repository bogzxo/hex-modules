using System.Text;
using System.Text.Json.Nodes;

using Horizon.HIDL.Runtime;

using Hex.Dawn;

namespace Hex.Module.Agentic;

internal sealed partial class AgenticController
{
    private async Task<McpToolResult> AgentWait(JsonObject args, CancellationToken cancel)
    {
        int? caller = CallerOf(args);
        bool any = args.String("mode") == "any";
        bool wakes = args.Flag("messages", true);
        double timeout = Math.Clamp(args.Number("timeout") ?? AGENTS_WAIT, 1, AGENTS_WAIT_MOST);
        long deadline = System.Environment.TickCount64 + (long)(timeout * 1000);

        IReadOnlyDictionary<int, HexHubRow> now = agentStatuses;
        int[] ids;
        if (args["ids"] is JsonArray asked && asked.Count > 0)
        {
            ids = new int[asked.Count];
            bool waitsSelf = false;
            for (int i = 0; i < asked.Count; i++)
            {
                int id = asked[i] is JsonValue value && value.TryGetValue(out double number) ? (int)number : -1;
                if (!now.ContainsKey(id))
                    return McpToolResult.Error($"There's no chat #{id}, hex_agent_list says which there are.");
                if (caller is { } self && id == self)
                    waitsSelf = true;
                ids[i] = id;
            }

            if (waitsSelf)
                return McpToolResult.Error("A chat can't wait for itself.");
        }
        else
        {
            // Those it started, the running ones, or all of them when they're all done already. A client that isn't a chat
            // of the panel didn't start any of its own as far as Hex knows, so it waits for every chat
            HexLinkAgentCall? remote = HexLinkAllowed.AgentCall(args);
            var allIds = new List<int>();
            var runningIds = new List<int>();
            foreach (HexHubRow status in now.Values)
            {
                bool mine = caller is not null
                    ? status.Parent == caller
                    : remote is { Chat: not null } ? status.LinkStarter?.Matches(remote) == true : true;
                if (!mine)
                    continue;
                allIds.Add(status.Id);
                if (status.State.StartsWith("running", StringComparison.Ordinal))
                    runningIds.Add(status.Id);
            }
            if (allIds.Count == 0)
                return McpToolResult.Error(caller is null ? "There are no chats to wait for, hex_agent_spawn starts one." : "You haven't started any agents to wait for, hex_agent_spawn starts one.");
            ids = runningIds.Count > 0 ? [.. runningIds] : [.. allIds];
        }

        // Known to be waiting, so what's sent to it meanwhile wakes this rather than going in on its stdin, which it
        // only reads once this call is over
        if (caller is { } waiting)
            agentsWaiting.AddOrUpdate(waiting, 1, (_, count) => count + 1);
        try
        {
            var waitedRows = new List<HexHubRow>(ids.Length);
            while (true)
            {
                HexHubSnapshot snapshot = hub.Snapshot;
                now = snapshot.Rows;
                waitedRows.Clear();
                int done = 0;
                bool needsApproval = false;
                for (int i = 0; i < ids.Length; i++)
                {
                    if (!now.TryGetValue(ids[i], out HexHubRow? status))
                        continue;

                    waitedRows.Add(status);
                    if (!status.State.StartsWith("running", StringComparison.Ordinal))
                        done++;
                    if (status.Approvals.Count > 0)
                        needsApproval = true;
                }

                bool over = any ? done > 0 : done == waitedRows.Count;
                long remaining = deadline - System.Environment.TickCount64;
                bool late = remaining <= 0;
                HexHubRow? receiver = caller is { } me ? now.GetValueOrDefault(me) : null;
                HexAgentMail[] mail = receiver?.UnreadForWait(wakes, over || late) ?? [];
                if (over || needsApproval || late || mail.Length > 0)
                {
                    // What came for it is read with the report, the waiting one steering the others on it
                    string report = WaitReport(waitedRows, late && !over && !needsApproval);
                    if (mail.Length == 0)
                        return McpToolResult.Text(report);

                    long maxSeq = mail[0].Seq;
                    for (int i = 1; i < mail.Length; i++)
                        if (mail[i].Seq > maxSeq)
                            maxSeq = mail[i].Seq;
                    receiver!.Chat.MailRead(maxSeq);
                    return McpToolResult.Text("Messages for you:\n\n" + string.Join("\n\n", mail.Select(MailText))
                        + (over || late ? string.Empty : "\n\nThe rest are still working, hex_agent_wait again to go on waiting.") + "\n\n" + report);
                }

                try
                {
                    await hub.ChangedAfter(snapshot).WaitAsync(TimeSpan.FromMilliseconds(remaining), cancel);
                }
                catch (TimeoutException)
                {
                    // Recheck the published rows and return any mail with the timeout.
                }
                catch (OperationCanceledException)
                {
                    return McpToolResult.Error("hex_agent_wait was cancelled.");
                }
            }
        }
        finally
        {
            if (caller is { } waited)
                agentsWaiting.AddOrUpdate(waited, 0, (_, count) => Math.Max(0, count - 1));
        }
    }

    // What the agents waited for said, the finished ones with their replies and the rest by their state
    private static string WaitReport(IReadOnlyList<HexHubRow> those, bool late)
    {
        var said = new StringBuilder();
        if (late)
        {
            int running = 0;
            for (int i = 0; i < those.Count; i++)
                if (those[i].State.StartsWith("running", StringComparison.Ordinal))
                    running++;
            said.Append("Timed out, ").Append(running).Append(" still running. hex_agent_wait again to go on waiting.\n\n");
        }

        // Finished rows first, then running rows, preserving order within each group.
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantRunning = pass == 1;
            for (int i = 0; i < those.Count; i++)
            {
                HexHubRow status = those[i];
                bool isRunning = status.State.StartsWith("running", StringComparison.Ordinal);
                if (isRunning != wantRunning)
                    continue;

                said.Append(StatusLine(status)).Append('\n');
                if (status.Approvals.Count > 0)
                {
                    foreach (HexAgentApprovalStatus approval in status.Approvals)
                        if (approval.Detail.Length > 0)
                            said.Append(approval.Detail).Append('\n');
                }
                else if (!isRunning)
                    said.Append(status.Reply.Length > 0 ? status.Reply : "(it said nothing)").Append("\n\n");
            }
        }

        return said.ToString().TrimEnd();
    }

    private IEnumerable<McpToolResult?> AgentRead(JsonObject args)
    {
        int most = Math.Clamp(args.Integer("most") ?? 8000, 500, 60000);
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        PublishAgentStatuses();
        HexHubRow status = agentStatuses[chat.Id];
        string head = StatusLine(status);
        if (!args.Flag("full"))
        {
            if (status.Approvals.Count > 0)
            {
                string details = string.Join("\n", status.Approvals.Select(approval => approval.Detail).Where(detail => detail.Length > 0));
                yield return McpToolResult.Text(details.Length > 0 ? head + "\n" + details[..Math.Min(most, details.Length)] : head);
                yield break;
            }
            string reply = chat.LastReply(most);
            yield return McpToolResult.Text($"{head}\n{(reply.Length > 0 ? reply : chat.Running ? "(working, nothing said yet)" : "(it said nothing)")}");
            yield break;
        }

        var lines = new List<string>();
        foreach (HexAgentEntry entry in chat.Entries)
        {
            if (entry.Kind == HexAgentEntryKind.Thinking && string.IsNullOrWhiteSpace(entry.Text))
                continue;

            lines.Add(entry.Kind switch
            {
                HexAgentEntryKind.User => "> " + (entry.AskedText ?? entry.Text),
                HexAgentEntryKind.Tool => $"[{entry.ToolName} {entry.State.ToString().ToLowerInvariant()}] {ToolPreview(entry.Input)}",
                HexAgentEntryKind.Thinking => "(thinking) " + entry.Text,
                HexAgentEntryKind.Error => "ERROR " + entry.Text,
                _ => entry.Text
            });
        }

        string all = string.Join("\n", lines);
        yield return McpToolResult.Text($"{head}\n{(all.Length > most ? "…" + all[^most..] : all)}");
    }

    private IEnumerable<McpToolResult?> AgentSend(JsonObject args)
    {
        int? caller = CallerOf(args);
        string text = args.String("text") ?? string.Empty;
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (chat.Id == caller)
        {
            yield return McpToolResult.Error("That's your own chat.");
            yield break;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            yield return McpToolResult.Error("Say something.");
            yield break;
        }

        // Working, it's an instruction, taken in at once by an agent that can be told more as it goes and kept in the
        // inbox of one that can't, starting its next turn if it isn't read by then
        if (chat.Running)
        {
            // A person's word typed on another machine (Hex Link) has its row in the chat as a typed one has, once, and
            // goes by the mail when the agent can't take it on its stdin now. One that can is recorded by the steer itself
            if (caller is null && args.Flag("from_person") && (AgentWaiting(chat) || SteeredRun(chat) is null))
            {
                chat.SayAsPerson(text);
                string said = DeliverFromPerson(chat, text);
                chat.Note(said);
                yield return McpToolResult.Text(said);
                yield break;
            }

            yield return McpToolResult.Text(Deliver(chat, caller is { } from ? ChatById(from) : null, "instruction", text, directive: true));
            yield break;
        }

        if (!extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
        {
            yield return McpToolResult.Error($"#{chat.Id}'s agent system isn't there any more.");
            yield break;
        }

        string was = StateWord(chat);
        StartAgent(chat, run.Extension, run.Run, text, text);
        yield return McpToolResult.Text(was is "stopped" or "failed"
            ? $"#{chat.Id} had {was}, resumed it with your message, it's going again from where it was. hex_agent_wait waits for it."
            : $"#{chat.Id} had finished, resumed it with your message. hex_agent_wait waits for it.");
    }

    private IEnumerable<McpToolResult?> AgentStopTool(JsonObject args)
    {
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (chat.Id == CallerOf(args))
        {
            yield return McpToolResult.Error("That's your own chat.");
            yield break;
        }

        bool was = chat.Running;
        // An agent stopping one it started stops what that one started too, nothing else is waiting for them
        StopAgent(chat, withStarted: true);
        yield return McpToolResult.Text(was ? $"Stopped #{chat.Id}." : $"#{chat.Id} wasn't running.");
    }

    /// <summary>
    /// A stuck agent killed with all its process started and started again on its session, the orchestrator's way out
    /// of an agent hung on a command or still running after its turn (what it was sent waited behind that run for good).
    /// The agents it started aren't stopped, they're working on their own.
    /// </summary>
    private IEnumerable<McpToolResult?> AgentRestart(JsonObject args)
    {
        int? caller = CallerOf(args);
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (chat.Id == caller)
        {
            yield return McpToolResult.Error("That's your own chat.");
            yield break;
        }

        if (caller is { } asking && chat.Parent != asking)
        {
            yield return McpToolResult.Error($"#{chat.Id} wasn't started by you, only the agent that started it restarts it.");
            yield break;
        }

        if (!extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
        {
            yield return McpToolResult.Error($"#{chat.Id}'s agent system isn't there any more.");
            yield break;
        }

        // Killed outright, its whole process tree, rather than asked to stop: a stuck agent doesn't answer the asking
        bool killed = false;
        heldSteers.RemoveAll(held => held.Chat == chat);
        agentsStopping.Remove(chat);
        if (agentsStarting.Remove(chat))
            killed = true;
        for (int i = agentRuns.Count - 1; i >= 0; i--)
        {
            if (agentRuns[i].Chat != chat)
                continue;
            KillAgentRun(agentRuns[i]);
            killed = true;
        }
        if (chat.Running)
            chat.Done();
        chat.RunGoing = false;

        string said = args.String("text") is { Length: > 0 } text ? text
            : "You were restarted: your process was stopped while it was stuck or still running after its turn. Carry on from where you were.";
        chat.Note(Said("agents_panel.restarted"));
        StartAgent(chat, run.Extension, run.Run, said, said);
        yield return McpToolResult.Text(killed
            ? $"#{chat.Id} was killed with what it had running and is going again from where it was. hex_agent_wait waits for it."
            : $"#{chat.Id} wasn't running, it's going again from where it was. hex_agent_wait waits for it.");
    }

    /// <summary>Renames the caller's chat or an explicitly selected chat that the caller may rename.</summary>
    private IEnumerable<McpToolResult?> AgentRename(JsonObject args)
    {
        int? caller = CallerOf(args);
        bool hasTarget = args.ContainsKey("id");
        int? target = hasTarget ? args.Integer("id") : caller;
        if (target is not { } id)
        {
            yield return McpToolResult.Error(hasTarget ? "'id' should be a whole number." : "Specify a chat id when calling from outside an agent chat.");
            yield break;
        }

        if (ChatById(id) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (caller is { } asking && chat.Parent != asking && chat.Id != asking)
        {
            yield return McpToolResult.Error($"You can rename your own chat or chats you started. You did not start #{chat.Id}.");
            yield break;
        }

        string name = (args.String("name") ?? string.Empty).Trim();
        if (name.Length > 40)
            name = name[..39] + "…";
        chat.Rename(name);
        agentsListDrawn = NOT_DRAWN;
        noonFleetDrawn = NOT_DRAWN;
        PublishAgentStatuses();
        yield return McpToolResult.Text(name.Length == 0 ? $"#{chat.Id} has its automatic name again: \"{chat.Shown}\"." : $"Renamed #{chat.Id} to \"{name}\".");
    }

    /// <summary>
    /// A chat an agent started deleted, with the chats it started, or with clear emptied to start afresh. Only by the agent
    /// that started it, or a client that isn't an agent of the panel (the person's own tools).
    /// </summary>
    private IEnumerable<McpToolResult?> AgentClose(JsonObject args)
    {
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        int? caller = CallerOf(args);
        if (caller is { } asking && chat.Parent != asking)
        {
            yield return McpToolResult.Error(chat.Id == asking
                ? "That's your own chat."
                : $"#{chat.Id} wasn't started by you, only the agent that started it closes or clears it.");
            yield break;
        }

        if (args["clear"]?.GetValue<bool>() != true)
        {
            int family = 1;
            for (int i = 0; i < agentChats.Count; i++)
                if (IsUnder(agentChats[i], chat))
                    family++;
            CloseAgentChat(chat);
            yield return McpToolResult.Text($"Deleted #{chat.Id}{(family > 1 ? $" and the {family - 1} it started" : string.Empty)}.");
            yield break;
        }

        // Emptied, it has to have stopped, what a working agent printed next would land in the chat that was cleared
        bool hasRun = false;
        for (int i = 0; i < agentRuns.Count; i++)
        {
            if (agentRuns[i].Chat != chat)
                continue;
            hasRun = true;
            break;
        }
        if (chat.Running || hasRun)
        {
            yield return McpToolResult.Error($"#{chat.Id} is working, hex_agent_stop it first and clear it once it has stopped.");
            yield break;
        }

        // Its older rows go with them, the family's log of what was said between them stays the family's record
        hub.History?.Delete(chat.Key);
        chat.Clear();
        if (agentChat == chat)
            agentRowsFor = default;
        yield return McpToolResult.Text($"Cleared #{chat.Id}, its rows, mail and session gone. hex_agent_send starts it afresh.");
    }

    // Whether a chat is under another, started by it or by one it started
    private bool IsUnder(HexAgentChat chat, HexAgentChat top)
    {
        for (int guard = 0; chat.Parent is { } up && ChatById(up) is { } parent && guard < 16; guard++)
        {
            if (parent == top)
                return true;
            chat = parent;
        }

        return false;
    }
}
