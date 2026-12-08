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

        bool fullReply = args.Flag("full_reply");
        bool jsonFormat = string.Equals(args.String("format"), "json", StringComparison.OrdinalIgnoreCase);

        // Known to be waiting, so what's sent to it meanwhile wakes this rather than going in on its stdin, which it
        // only reads once this call is over
        if (caller is { } waiting)
            agentsWaiting.AddOrUpdate(waiting, 1, (_, count) => count + 1);
        try
        {
            var waitedRows = new List<HexHubRow>(ids.Length);
            int lastReportedDone = -1;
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

                if (done != lastReportedDone)
                {
                    lastReportedDone = done;
                    McpServer.Current.Value?.SendProgress(done, waitedRows.Count, $"{done}/{waitedRows.Count} agents finished");
                }

                bool over = any ? done > 0 : done == waitedRows.Count;
                long remaining = deadline - System.Environment.TickCount64;
                bool late = remaining <= 0;
                HexHubRow? receiver = caller is { } me ? now.GetValueOrDefault(me) : null;
                HexAgentMail[] mail = receiver?.UnreadForWait(wakes, over || late) ?? [];
                if (over || needsApproval || late || mail.Length > 0)
                {
                    // What came for it is read with the report, the waiting one steering the others on it
                    string report = WaitReport(waitedRows, late && !over && !needsApproval, fullReply);
                    JsonObject? structured = jsonFormat ? BuildWaitStructured(waitedRows, late && !over && !needsApproval, fullReply) : null;
                    if (mail.Length == 0)
                        return structured is not null ? McpToolResult.Text(structured.ToJsonString(), structured) : McpToolResult.Text(report);

                    long maxSeq = mail[0].Seq;
                    for (int i = 1; i < mail.Length; i++)
                        if (mail[i].Seq > maxSeq)
                            maxSeq = mail[i].Seq;
                    receiver!.Chat.MailRead(maxSeq);
                    if (structured is not null)
                    {
                        structured["messages"] = new JsonArray([.. mail.Select(m => (JsonNode)MailText(m))]);
                        return McpToolResult.Text(structured.ToJsonString(), structured);
                    }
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
    private static string WaitReport(IReadOnlyList<HexHubRow> those, bool late, bool fullReply = false)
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
                {
                    int toolCalls = status.Chat.Entries.Count(e => e.Kind == HexAgentEntryKind.Tool);
                    if (toolCalls > 0 || status.Chat.LocalWorktreePath is not null)
                    {
                        said.Append($"[stats: {toolCalls} tool calls");
                        if (status.Chat.LocalWorktreePath is not null)
                            said.Append($", worktree: {status.Chat.LocalWorktreeBranch}");
                        said.Append("]\n");
                    }
                    if (status.Chat.LastErrorKind != HexAgentErrorKind.None)
                    {
                        said.Append($"[error: {status.Chat.LastErrorKind}]");
                        if (HexAgentChat.RecoveryHint(status.Chat.LastErrorKind) is { } hint)
                            said.Append(' ').Append(hint);
                        said.Append('\n');
                    }
                    string reply = fullReply ? status.Chat.LastReply(30000) : status.Reply;
                    said.Append(reply.Length > 0 ? reply : "(it said nothing)").Append("\n\n");
                }
            }
        }

        return said.ToString().TrimEnd();
    }

    private static JsonObject BuildWaitStructured(IReadOnlyList<HexHubRow> those, bool late, bool fullReply)
    {
        var agents = new JsonArray();
        foreach (HexHubRow status in those)
        {
            bool isRunning = status.State.StartsWith("running", StringComparison.Ordinal);
            var item = new JsonObject
            {
                ["id"] = status.Id,
                ["name"] = status.Shown,
                ["agent"] = status.Agent,
                ["model"] = status.Model ?? string.Empty,
                ["state"] = status.State,
                ["seconds"] = status.Seconds,
                ["cost"] = status.Cost,
                ["tool_calls"] = status.Chat.Entries.Count(e => e.Kind == HexAgentEntryKind.Tool),
                ["error_kind"] = status.Chat.LastErrorKind.ToString(),
                ["reply"] = isRunning ? string.Empty : (fullReply ? status.Chat.LastReply(30000) : status.Reply)
            };
            if (status.Chat.LocalWorktreePath is { } wt)
                item["local_worktree"] = wt;
            agents.Add((JsonNode)item);
        }
        return new JsonObject
        {
            ["timed_out"] = late,
            ["agents"] = agents
        };
    }

    private IEnumerable<McpToolResult?> AgentRead(JsonObject args)
    {
        int? caller = CallerOf(args);
        int most = Math.Clamp(args.Integer("most") ?? 8000, 500, 60000);
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (AuthorizeAgentControl(caller, chat, ChatById, allowSelf: true, "reads") is { } denied)
        {
            yield return denied;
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
            string errLine = chat.LastErrorKind != HexAgentErrorKind.None
                ? $"\n[error: {chat.LastErrorKind}]{(HexAgentChat.RecoveryHint(chat.LastErrorKind) is { } h ? " " + h : string.Empty)}"
                : string.Empty;
            yield return McpToolResult.Text($"{head}{errLine}\n{(reply.Length > 0 ? reply : chat.Running ? "(working, nothing said yet)" : "(it said nothing)")}");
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

        if (AuthorizeAgentControl(caller, chat, ChatById, allowSelf: false, "sends to") is { } denied)
        {
            yield return denied;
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
        int? caller = CallerOf(args);
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (AuthorizeAgentControl(caller, chat, ChatById, allowSelf: false, "stops") is { } denied)
        {
            yield return denied;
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
    private IEnumerable<McpToolResult?> AgentRecover(JsonObject args)
    {
        int? caller = CallerOf(args);
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }

        if (AuthorizeAgentControl(caller, chat, ChatById, allowSelf: false, "recovers") is { } denied)
        {
            yield return denied;
            yield break;
        }

        if (!extensions.AgentRuns.TryGetValue(chat.Agent, out var run))
        {
            yield return McpToolResult.Error($"#{chat.Id}'s agent system '{chat.Agent}' is no longer available.");
            yield break;
        }

        string action = (args.String("action") ?? "compact_resume").Trim().ToLowerInvariant();
        string extraNote = (args.String("note") ?? string.Empty).Trim();
        if (chat.Running)
            StopAgent(chat, withStarted: false);

        if (action == "fallback_model")
        {
            string? nextModel = args.String("model")?.Trim();
            if (string.IsNullOrEmpty(nextModel) && chat.FallbackModels is { Count: > 0 })
            {
                string current = chat.Options.GetValueOrDefault("model") ?? chat.Model ?? string.Empty;
                nextModel = chat.FallbackModels.FirstOrDefault(m => !string.Equals(m, current, StringComparison.OrdinalIgnoreCase));
                if (nextModel is not null)
                    chat.FallbackModels.Remove(nextModel);
            }

            if (string.IsNullOrEmpty(nextModel))
            {
                yield return McpToolResult.Error($"No fallback model left for #{chat.Id}. Pass 'model' explicitly or configure fallback_models at spawn.");
                yield break;
            }

            chat.Options["model"] = nextModel;
            string resumePrompt = extraNote.Length > 0
                ? $"[Recovered #{chat.Id} onto fallback model '{nextModel}'.]\n{extraNote}"
                : $"[Recovered #{chat.Id} onto fallback model '{nextModel}'. Continue from where you left off.]";
            chat.Note($"$(refresh) Switched to fallback model {nextModel}");
            StartAgent(chat, run.Extension, run.Run, resumePrompt, $"fallback -> {nextModel}");
            yield return McpToolResult.Text($"Switched #{chat.Id} to fallback model '{nextModel}' and resumed. hex_agent_wait waits for it.");
            yield break;
        }

        if (action == "compact_resume")
        {
            string summary = chat.BuildCompactedSummary();
            chat.Session = null;
            chat.ForkFrom = null;
            string prompt = summary + "\n\n" + (extraNote.Length > 0
                ? extraNote
                : "Your previous backend session hit an error or context limit. Resume cleanly from this compacted state without repeating finished work.");
            chat.Note("$(sparkle) Compact & Resume started in a fresh session");
            StartAgent(chat, run.Extension, run.Run, prompt, "compact & resume");
            yield return McpToolResult.Text($"Started Compact & Resume for #{chat.Id} in a fresh backend session. hex_agent_wait waits for it.");
            yield break;
        }

        yield return McpToolResult.Error($"Unknown recovery action '{action}'. Use 'compact_resume' or 'fallback_model'.");
    }

    private IEnumerable<McpToolResult?> AgentSpawnMany(JsonObject args)
    {
        if (args["tasks"] is not JsonArray tasks || tasks.Count == 0)
        {
            yield return McpToolResult.Error("'tasks' must be a non-empty array of task objects.");
            yield break;
        }

        var started = new List<string>();
        var errors = new List<string>();
        int? caller = CallerOf(args);

        for (int i = 0; i < tasks.Count; i++)
        {
            if (tasks[i] is not JsonObject task)
            {
                errors.Add($"Task #{i + 1}: must be an object.");
                continue;
            }

            var childArgs = new JsonObject();
            foreach (string shared in (string[])["agent", "model", "permission_preset", "worktree", "toolsets", "fallback_models"])
            {
                if (args[shared] is { } defVal)
                    childArgs[shared] = defVal.DeepClone();
            }
            foreach (var (k, v) in task)
            {
                if (v is not null)
                    childArgs[k] = v.DeepClone();
            }
            if (caller is { } c)
                childArgs[HexMcpCaller.CALLER] = c;

            McpToolResult? last = null;
            foreach (McpToolResult? step in AgentSpawn(childArgs))
            {
                if (step is null)
                    yield return null;
                else
                    last = step;
            }
            if (last is null)
                errors.Add($"Task #{i + 1}: returned no result.");
            else if (last.IsError)
                errors.Add($"Task #{i + 1}: {last.AllText()}");
            else
                started.Add(last.AllText());
        }

        var sb = new StringBuilder();
        sb.Append($"Spawned {started.Count} of {tasks.Count} agents:\n");
        foreach (string line in started)
            sb.Append("- ").Append(line).Append('\n');
        if (errors.Count > 0)
        {
            sb.Append($"{errors.Count} failed:\n");
            foreach (string err in errors)
                sb.Append("- ").Append(err).Append('\n');
        }
        yield return started.Count == 0 ? McpToolResult.Error(sb.ToString().TrimEnd()) : McpToolResult.Text(sb.ToString().TrimEnd());
    }

    private IEnumerable<McpToolResult?> AgentDiff(JsonObject args)
    {
        int? caller = CallerOf(args);
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }
        if (AuthorizeAgentControl(caller, chat, ChatById, allowSelf: true, "inspects") is { } denied)
        {
            yield return denied;
            yield break;
        }

        int maxChars = Math.Clamp(args.Integer("max_chars") ?? 16000, 500, 60000);
        if (chat.LocalWorktreePath is { Length: > 0 } wt)
        {
            Task<(IReadOnlyList<(string Status, string Path)> Files, string Diff, string? Error)> diffing =
                Task.Run(() => Hex.Core.Git.HexLocalWorktrees.Diff(wt, maxChars));
            while (!diffing.IsCompleted)
                yield return null;
            var (files, diff, err) = diffing.GetAwaiter().GetResult();
            if (err is not null)
            {
                yield return McpToolResult.Error(err);
                yield break;
            }
            if (files.Count == 0)
            {
                yield return McpToolResult.Text($"#{chat.Id} local worktree has no uncommitted changes.");
                yield break;
            }
            var sb = new StringBuilder($"#{chat.Id} local worktree ({wt}) changed {files.Count} file(s):\n");
            foreach (var (status, path) in files)
                sb.Append($"  {status} {path}\n");
            if (diff.Length > 0)
                sb.Append('\n').Append(diff);
            yield return McpToolResult.Text(sb.ToString().TrimEnd());
            yield break;
        }

        var turns = ChangedFilesOf(chat);
        string[] touched = [.. turns.SelectMany(t => t.Files).Distinct(PlatformPaths.Comparer)];
        if (touched.Length == 0)
        {
            yield return McpToolResult.Text($"#{chat.Id} has not recorded any file edits.");
            yield break;
        }
        yield return McpToolResult.Text($"#{chat.Id} edited {touched.Length} file(s) in the live workspace:\n" + string.Join('\n', touched.Select(f => "  " + f)));
    }

    private IEnumerable<McpToolResult?> AgentMerge(JsonObject args)
    {
        int? caller = CallerOf(args);
        if (ChatById(args.Integer("id") ?? -1) is not { } chat)
        {
            yield return McpToolResult.Error("There's no such chat, hex_agent_list says which there are.");
            yield break;
        }
        if (AuthorizeAgentControl(caller, chat, ChatById, allowSelf: false, "merges") is { } denied)
        {
            yield return denied;
            yield break;
        }
        if (chat.LocalWorktreePath is not { Length: > 0 } wt || chat.LocalWorktreeSourceRepo is not { Length: > 0 } repo)
        {
            yield return McpToolResult.Error($"#{chat.Id} is not running in a local git worktree.");
            yield break;
        }
        if (chat.Running)
        {
            yield return McpToolResult.Error($"#{chat.Id} is still running. Wait for it with hex_agent_wait before merging.");
            yield break;
        }

        bool cleanup = args.Flag("cleanup", fallback: true);
        string? branch = chat.LocalWorktreeBranch;
        Task<(int Count, string? Error)> merging = Task.Run(() =>
        {
            var res = Hex.Core.Git.HexLocalWorktrees.ApplyToSource(repo, wt);
            if (res.Error is null && cleanup)
                Hex.Core.Git.HexLocalWorktrees.Remove(repo, wt, branch);
            return res;
        });
        while (!merging.IsCompleted)
            yield return null;

        var (appliedCount, mergeErr) = merging.GetAwaiter().GetResult();
        if (mergeErr is not null)
        {
            yield return McpToolResult.Error($"Merge failed for #{chat.Id}: {mergeErr}");
            yield break;
        }

        if (cleanup)
        {
            chat.LocalWorktreePath = null;
            chat.LocalWorktreeSourceRepo = null;
            chat.LocalWorktreeBranch = null;
        }
        yield return McpToolResult.Text($"Merged {appliedCount} file(s) from #{chat.Id} into {repo}{(cleanup ? " and cleaned up the temporary worktree" : string.Empty)}.");
    }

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

    /// <summary>
    /// Enforces ownership/descendant access control when an agent chat calls a chat control tool;
    /// external/human callers (<paramref name="caller"/> is null) remain allowed.
    /// </summary>
    internal static McpToolResult? AuthorizeAgentControl(int? caller, HexAgentChat target, Func<int, HexAgentChat?> chatById, bool allowSelf, string action)
    {
        if (!allowSelf && target.Id == caller)
            return McpToolResult.Error("That's your own chat.");
        if (caller is not { } asking)
            return null;
        if (allowSelf && target.Id == asking)
            return null;
        if (target.Parent == asking || (chatById(asking) is { } owner && IsUnder(target, owner, chatById)))
            return null;
        return McpToolResult.Error($"#{target.Id} wasn't started by you, only the agent that started it {action} it.");
    }

    // Whether a chat is under another, started by it or by one it started
    private bool IsUnder(HexAgentChat chat, HexAgentChat top) => IsUnder(chat, top, ChatById);

    internal static bool IsUnder(HexAgentChat chat, HexAgentChat top, Func<int, HexAgentChat?> chatById)
    {
        for (int guard = 0; chat.Parent is { } up && chatById(up) is { } parent && guard < 16; guard++)
        {
            if (parent == top)
                return true;
            chat = parent;
        }

        return false;
    }
}
