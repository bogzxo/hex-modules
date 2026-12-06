using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

using Horizon.HIDL.Runtime;

using Hex.Dawn;

namespace Hex.Module.Agentic;

// Agents starting agents. An agent of a chat of the Agents panel (or any client of Hex's server) starts another in the
// background, of whichever agent system and model, with something to do, scouting, research, a second opinion, a part of
// the work. They're chats of the panel like any other, under the one that started them, so what they do can be watched
// and they can be talked to. The one that started them waits for them, all or the first, reads what they said, tells
// them more and stops them. The waiting is off the editor's thread, on what the chats were the last tick, since the
// calls of the editor's tools go one at a time and an agent waited for must still have its own calls answered.
internal sealed partial class AgenticController
{
    // How many agents up an agent can be from the one somebody started, and how many started by agents run at once
    private const int AGENTS_DEEPEST = 6, AGENTS_AT_ONCE = 12;

    // How long hex_agent_wait waits when it isn't told, the most it waits, and how much of each reply it hands back
    private const int AGENTS_WAIT = 300, AGENTS_WAIT_MOST = 600, AGENTS_REPLY = 6000;

    // What the chats were the last tick, for hex_agent_wait off the editor's thread, the hub's snapshot of them
    private IReadOnlyDictionary<int, HexHubRow> agentStatuses => hub.Snapshot.Rows;

    private IEnumerable<HexMcpTool> AgentsTools() =>
    [
        new(new McpTool("hex_agent_list", "List agents and chats",
            "The agent systems that can be started (their ids and the models they offer) and the chats of Hex's Agents panel, each with its id, name, agent, model, state (running, done, failed, stopped), which chat started it, and the plan step it is doing with the files its open steps name. Says which chat you are when you're one.",
            McpSchema.Empty()), AgentsList),
        new(new McpTool("hex_agent_spawn", "Start a background agent",
            "Start another agent in the background on a task of its own, scouting, research, a review, a part of the work, of any agent system and model listed by hex_agent_list. It's a chat of the Agents panel under yours, runs on its own while you go on, and has Hex's tools too. Give it everything it needs to know, it doesn't see your conversation. Its last message is what you get back. Returns its id at once, hex_agent_wait waits for it.",
            McpSchema.Object([
                ("worktree", McpSchema.OneOf("Live workspace or a private worktree.", "live", "private")),
                ("folder", McpSchema.String("Shared folder for a private worktree.")),
                ("repositories", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Additional shared repository paths to open in a private worktree." }),
                ("prompt", McpSchema.String("What it's to do, complete in itself.")),
                ("name", McpSchema.String("A short name for it in the panel, a few words.")),
                ("agent", McpSchema.String("The agent system's id from hex_agent_list, your own by default, the panel's when you aren't one.")),
                ("model", McpSchema.String("The model, one of those hex_agent_list says or a whole name, the agent system's setting by default.")),
                ("options", new JsonObject { ["type"] = "object", ["description"] = "Other options of the agent system by id, as hex_agent_list says them." }),
                ("permissions", new JsonObject
                {
                    ["type"] = "object",
                    ["description"] = "What it may do without asking (allow) and may never do (deny), each a list of rules in its agent system's own words: Claude Code's tool rules such as \"Bash(git status:*)\" or \"Edit\", Antigravity's such as \"command(git status)\" (one whole command line, \"command(*)\" for any) or \"mcp(hex/*)\". Codex has none, its sandbox option says what it may do.",
                    ["properties"] = new JsonObject
                    {
                        ["allow"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                        ["deny"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }
                    }
                }),
                ("approvals", McpSchema.OneOf("Who answers what it asks leave to do beyond its rules. you (the default) get each as a question to answer with hex_agent_approve, the person can answer on its card either way, person leaves them to the person alone.", "you", "person"))], "prompt")),
            AgentSpawn),
        AgentApproveTool(),
        new(new McpTool("hex_agent_wait", "Wait for agents",
            "Wait until agents finish their turn and get what they said. By default every agent you started that's running (every running chat when you aren't a chat of the panel), until all of them are done. any returns when the first is. Any message for you (the person, instructions, answers, questions, findings) ends the wait at once so you can steer the agents, unless messages is false, then only the person, instructions and blockers do. A timeout says what's still running.",
            McpSchema.Object([
                ("ids", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = "The chats to wait for, those you started that are running by default." }),
                ("mode", McpSchema.OneOf("all (the default) or any.", "all", "any")),
                ("messages", McpSchema.Flag("Wake on any message, true by default. False: only the person, instructions and blockers wake the wait.")),
                ("timeout", McpSchema.Number($"Seconds, {AGENTS_WAIT} by default, {AGENTS_WAIT_MOST} at the most."))])),
            null, RunAway: AgentWait),
        new(new McpTool("hex_agent_read", "Read an agent's chat",
            "What a chat's agent said in its last turn and its state. full lists the whole chat, what was asked, said and every tool called, the latest kept when it's long.",
            McpSchema.Object([
                ("id", McpSchema.Integer("The chat.")),
                ("full", McpSchema.Flag("The whole chat rather than the last reply.")),
                ("most", McpSchema.Integer("The most characters, 8000 by default."))], "id")), AgentRead),
        new(new McpTool("hex_agent_send", "Tell an agent more",
            "Steer a chat's agent, an instruction. A finished or stopped one starts another turn with it, going on from where it was, and the answer says it resumed it with your message (hex_agent_message does the same for a message of any kind). One in hex_agent_wait is woken by it at once. One in another tool call that can be told more reads it when that call ends, and the answer says so. One that can't be told more finds it in its inbox and starts its next turn with it if it hasn't read it by then. hex_agent_message sends a finding or an answer without it being an instruction.",
            McpSchema.Object([
                ("id", McpSchema.Integer("The chat.")),
                ("text", McpSchema.String("What to say.")),
                ("from_person", McpSchema.Flag("A person typed it (Hex Link's chat box), not an agent: it stands in the chat as their message. Ignored from an agent."))], "id", "text")), AgentSend),
        new(new McpTool("hex_agent_stop", "Stop an agent",
            "Stop a chat's agent and everything it started. What it said so far stays in its chat. Over Hex Link, a chat this device started there takes Steer, any other chat takes Manage agents.",
            McpSchema.Object([("id", McpSchema.Integer("The chat."))], "id")), AgentStopTool),
        new(new McpTool("hex_agent_restart", "Restart a stuck agent",
            "Kill a chat's agent with everything its process started (its commands, builds, test runs; not the agents it started, which carry on) and start it again on the same session, told to carry on from where it was, with text in front when given and its unread messages after. For an agent that's stuck, hung on a command, or whose turn ended while its process goes on. Only for agents you started, or from a client that isn't an agent of the panel. Over Hex Link, a chat this device started there takes Steer, any other chat takes Manage agents.",
            McpSchema.Object([
                ("id", McpSchema.Integer("The chat.")),
                ("text", McpSchema.String("What to tell it as it starts again, 'carry on from where you were' by default."))], "id")), AgentRestart),
        new(new McpTool("hex_agent_rename", "Rename an agent chat",
            "Rename your own chat in the Agents panel when your task changes. Omit id to rename yourself, or provide the id of a chat you started. Clients outside an agent chat must provide id. An empty name restores the automatic title. Over Hex Link, a chat this device started takes Steer, and any other chat takes Manage agents.",
            McpSchema.Object([
                ("id", McpSchema.Integer("The chat to rename. Defaults to your own chat on a Hex agent connection.")),
                ("name", McpSchema.String("The new name, at most 40 characters, empty for the automatic name."))], "name")), AgentRename),
        new(new McpTool("hex_agent_close", "Close or clear an agent you started",
            "Delete the chat of an agent you started, its agent stopped and the chats it started deleted with it, when its work is done and its chat would only be in the way. clear true keeps the chat and empties it instead, its rows, mail and session gone, so the next hex_agent_send starts it afresh on a new task without what it knew. Only for agents you started. Over Hex Link, a chat this device started there takes Steer, any other chat takes Manage agents, and deleting takes confirm true.",
            McpSchema.Object([
                ("id", McpSchema.Integer("The chat.")),
                ("clear", McpSchema.Flag("Keep the chat, emptied, rather than deleting it.")),
                ("confirm", McpSchema.Flag("Over Hex Link, yes to delete the chat, which can't be undone."))], "id")), AgentClose)
    ];

    /// <summary>The chat a call came from, when it's an agent of the panel's.</summary>

    private HexAgentChat? ChatById(int id) => hub.ChatById(id);

    // A chat's state in a word
    private static string StateWord(HexAgentChat chat) => HexAgentHub.StateWord(chat);

    /// <summary>
    /// What the chats are now, made again for the tools that wait off the editor's thread whenever one of them moved.
    /// Every tick, a sum of their versions when nothing did.
    /// </summary>
    private void PublishAgentStatuses()
    {
        // A chat whose run goes on after its turn says so, it read as done while it worked and what it was sent waited
        for (int i = 0; i < agentChats.Count; i++)
        {
            HexAgentChat chat = agentChats[i];
            chat.RunGoing = !chat.Running && AgentRunBusy(chat);
        }

        if (hub.Pump(AGENTS_REPLY))
        {
            NotifyAgentsChanged();
            // Whichever face is up, a turn that began without a checkpoint gets one
            CheckpointNewTurns();
            // And the devices linked to this one that watch the fleet, or a chat of it, told
            if (LinkOn)
                LinkHubMoved();
        }
    }

        public void OpenSession(int session)
    {
        if (ChatById(session) is not { } chat)
            return;
        if (Face != HexFace.Noon)
            ShowAgentsPanel();
        OpenAgentChat(chat);
    }

    // A chat in a line, for the lists
    private static string StatusLine(HexHubRow status) =>
        $"#{status.Id} \"{status.Shown}\" {status.Agent}{(status.Model is { Length: > 0 } model ? " " + model : string.Empty)} {status.State}"
        + (status.Seconds > 0 ? $" {status.Seconds.ToString("0.#", CultureInfo.InvariantCulture)}s" : string.Empty)
        + (status.Cost > 0 ? $" ${status.Cost.ToString("0.000", CultureInfo.InvariantCulture)}" : string.Empty)
        + (status.Parent is { } parent ? $" (started by #{parent})" : string.Empty)
        + (status.Approvals.Count > 0 ? $" · {string.Join(" · ", status.Approvals.Select(approval => approval.Summary))}" : string.Empty)
        + (status.Unread.Length is > 0 and var unread ? $", {unread} unread message{(unread == 1 ? string.Empty : "s")}" : string.Empty);

    private static readonly (string Id, string Name, string Program)[] CatalogAgents =
    [
        ("claude_code", "Claude Code", "claude"),
        ("codex", "Codex", "codex"),
        ("antigravity", "Antigravity", "agy")
    ];

    private bool NeedsAgentExtension(string id) =>
        AgenticEnabled && !extensions.All.Any(extension => extension.Id == id) && !extensions.AgentRuns.ContainsKey(id);

    private static string InstallAgentExtension(string id, string name, string program) =>
        $"The '{program}' CLI is installed. On this machine, open Hex Settings → {HexExtensions.AVAILABLE} and install {name} ({id}).";

    private IEnumerable<McpToolResult?> AgentsList(JsonObject args)
    {
        PublishAgentStatuses();
        var said = new StringBuilder();
        if (CallerOf(args) is { } caller)
            said.Append("You are chat #").Append(caller).Append(ChatById(caller)?.Parent is { } parent ? $", started by #{parent}" : string.Empty).Append(".\n\n");

        said.Append("Agent systems:\n");
        var systems = RunnableAgents().Select(profile =>
            (Profile: profile, Program: HexExtensions.Text(extensions.AgentRuns[profile.Id].Run, "program") ?? string.Empty)).ToArray();
        var installable = CatalogAgents.Where(each => NeedsAgentExtension(each.Id)).ToArray();
        long checkedAt = System.Environment.TickCount64;
        Task<string?[]> checking = Task.Run(() =>
        {
            HexAgentProgramPaths live = HexAgentProgramPaths.Current();
            var systemPath = new Lazy<string?>(live.LivePath);
            var paths = live with { LivePath = () => systemPath.Value };
            return systems.Select(system => system.Program).Concat(installable.Select(system => system.Program))
                .Select(program => HexAgentProcess.Find(program, fallback: paths)).ToArray();
        });
        while (!checking.IsCompleted)
            yield return null;
        string?[] found = checking.GetAwaiter().GetResult();
        for (int i = 0; i < systems.Length; i++)
        {
            var (profile, program) = systems[i];
            bool missing = found[i] is null;
            RememberAgentProgram(profile.Id, program, missing, checkedAt);
            said.Append("- ").Append(profile.Id).Append(" (").Append(profile.Name).Append(missing ? ", not installed" : string.Empty).Append(')');
            foreach (AgentOption option in OptionsOf(profile.Id))
            {
                string[] values = [.. option.Choices.Select(choice => choice.Value).Where(value => value.Length > 0)];
                if (values.Length > 0)
                    said.Append(", ").Append(option.Key).Append(": ").Append(string.Join(" | ", values));
            }

            said.Append('\n');
        }

        for (int i = 0; i < installable.Length; i++)
        {
            var (id, name, program) = installable[i];
            if (found[systems.Length + i] is not null && NeedsAgentExtension(id))
                said.Append('\n').Append(InstallAgentExtension(id, name, program)).Append('\n');
        }
        said.Append("\nChats:\n");
        if (agentChats.Count == 0)
            said.Append("none\n");
        // Each with the step it's doing and the files its open steps name, what chats in the same checkout coordinate on
        foreach (HexHubRow status in agentStatuses.Values.OrderBy(status => status.Id))
            said.Append(StatusLine(status)).Append(PlanLine(status.Chat)).Append('\n');
        said.Append(LinkAgentClaimFiles(args));
        yield return McpToolResult.Text(said.ToString().TrimEnd());
    }

    private IEnumerable<McpToolResult?> AgentSpawn(JsonObject args)
    {
        int? caller = CallerOf(args);
        HexAgentChat? parent = caller is { } id ? ChatById(id) : null;
        int depth = parent is null ? 1 : parent.Depth + 1;
        if (depth > AGENTS_DEEPEST)
        {
            yield return McpToolResult.Error($"Agents started by agents can't start more past {AGENTS_DEEPEST} deep. Do this yourself, or ask the one that started you.");
            yield break;
        }

        int going = agentChats.Count(chat => chat.Running && (chat.Parent is not null || chat.LinkStarter is not null));
        if (going >= AGENTS_AT_ONCE)
        {
            yield return McpToolResult.Error($"{going} agents started by agents are running already, the most there can be. hex_agent_wait for some first.");
            yield break;
        }

        bool agentAsked = args.String("agent") is { Length: > 0 };
        string agent = agentAsked ? args.String("agent")! : parent?.Agent ?? AgentFor(null) ?? string.Empty;
        HexAgentProfile? profile = HexAgentProfiles.All.FirstOrDefault(each => each.Id == agent);
        if (!agentAsked && parent is null && HexLinkAllowed.AgentCall(args) is not null &&
            (profile is null || StateOf(profile) == AgentStates.Missing))
        {
            // Started from another device without saying which agent system: the panel's choice here may be one that
            // can't run (a local model that isn't installed), so one that can is taken, or it's refused at once
            HexAgentProfile? usable = HexAgentProfiles.All.FirstOrDefault(each => extensions.AgentRuns.ContainsKey(each.Id) && StateOf(each) != AgentStates.Missing);
            if (usable is null)
            {
                yield return McpToolResult.Error("No agent system here can be started: none is installed and ready. Name one with agent, hex_agent_list says which there are.");
                yield break;
            }

            (agent, profile) = (usable.Id, usable);
        }
        if (profile is null || !extensions.AgentRuns.TryGetValue(agent, out var run))
        {
            var catalog = CatalogAgents.FirstOrDefault(each => each.Id == agent);
            if (catalog.Program is { } cli && NeedsAgentExtension(agent))
            {
                Task<string?> checking = Task.Run(() => HexAgentProcess.Find(cli));
                while (!checking.IsCompleted)
                    yield return null;
                if (checking.GetAwaiter().GetResult() is not null)
                {
                    yield return McpToolResult.Error(InstallAgentExtension(agent, catalog.Name, cli));
                    yield break;
                }
            }
            yield return McpToolResult.Error($"There's no agent system '{agent}' that can be started, hex_agent_list says which there are.");
            yield break;
        }

        if (StateOf(profile) == AgentStates.Missing)
        {
            string program = HexExtensions.Text(run.Run, "program") ?? string.Empty;
            long checkedAt = System.Environment.TickCount64;
            Task<string?> checking = Task.Run(() => HexAgentProcess.Find(program));
            while (!checking.IsCompleted)
                yield return null;
            bool missing = checking.GetAwaiter().GetResult() is null;
            RememberAgentProgram(profile.Id, program, missing, checkedAt);
            if (missing)
            {
                yield return McpToolResult.Error($"{profile.Name} isn't installed on this machine.");
                yield break;
            }
        }

        string prompt = args.String("prompt") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(prompt))
        {
            yield return McpToolResult.Error("Give it something to do, the prompt is empty.");
            yield break;
        }

        HexLinkAgentCall? remoteCall = HexLinkAllowed.AgentCall(args);
        if (remoteCall is not null)
        {
            HexLinkPreApproval policy = host.LinkRemotePreApproval(remoteCall.Device.Id);
            if (HexLinkSpawnPolicy.Apply(args, agent, policy) is { } reason)
            {
                yield return McpToolResult.Error(reason);
                yield break;
            }
        }

        string? name = args.String("name") is { Length: > 0 } named ? (named.Length > 40 ? named[..39] + "…" : named) : null;
        var chat = new HexAgentChat(++agentChatsMade, agent) { Parent = parent?.Id, Depth = depth, Name = name };
        if (remoteCall is not null)
            chat.LinkDevice = remoteCall.Device.Id;
        if (remoteCall is { Chat: { } starter, Receipt: { } receipt } remote)
            chat.LinkStarter = new HexLinkAgentStarter(remote.Device.Id, starter, receipt);
        if (args.String("model") is { Length: > 0 } model)
            chat.Options["model"] = model;
        if (args["options"] is JsonObject options)
        {
            foreach (var (key, value) in options)
            {
                if (value is JsonValue && value.ToString() is { Length: > 0 } chosen)
                    chat.Options[key] = chosen;
            }
        }

        // Started by a chat of the same agent system, it may do what that one may without asking, not what the panel's setting says
        if (parent is not null && parent.Agent == agent)
            InheritPermissions(chat.Options, OptionsOf(agent).Select(option => option.Key), key => key switch
            {
                ALLOW or DENY => parent.Options.GetValueOrDefault(key),
                "model" => parent.Options.GetValueOrDefault(key) is { Length: > 0 } chosen ? chosen : parent.Model,
                _ => parent.Options.GetValueOrDefault(key) ?? Values.Text(extensions.SettingOf(run.Extension, key))
            });

        // What it may do, said by the one starting it, and whose word what it asks waits on
        if (!TakePermissions(args, chat, out string? wrong))
        {
            agentChatsMade--;
            yield return McpToolResult.Error(wrong!);
            yield break;
        }

        string? invalid = LinkPrivateAgentRequest(args, out var prepare);
        if (invalid is not null)
        {
            yield return McpToolResult.Error(invalid);
            yield break;
        }
        agentChats.Add(chat);

        // It's told what it is, the one that started it reads its last message
        string from = parent is null ? "another agent" : $"chat #{parent.Id}";
        string told = $"[You're a background agent in Hex, chat #{chat.Id}, started by {from}. It doesn't see this chat, only your last message, so end with what you found or did, complete in itself. "
            + "You can talk to it as you both work. hex_agent_message tells it what you find as soon as it matters, asks it what you need or says you're blocked, "
            + "and its instructions, answers and what the other agents it started have found reach you as you work or in hex_agent_inbox, look between steps. hex_agent_list shows who else is working with you.]\n\n"
            + prompt;
        if (prepare is not null)
            told = "[This agent runs in a private worktree. Hex file tools open a missing private repository as needed. Before using shell tools in an unopened repository, call hex_link_publish with action materialize and its relative path.]\n\n" + told;
        StartAgent(chat, run.Extension, run.Run, told, prompt, prepare: prepare);
        if (remoteCall is not null)
            PublishAgentStatuses();

        // A model the agent system doesn't list goes as it was given, a whole name it may know, said so in case it's a typo
        string unlisted = chat.Options.TryGetValue("model", out string? picked) && OptionsOf(agent).FirstOrDefault(option => option.Key == "model") is { } models
            && !models.Choices.Any(choice => string.Equals(choice.Value, picked, StringComparison.OrdinalIgnoreCase))
            ? $" {picked} isn't one {profile.Name} lists, it's passed on as it is."
            : string.Empty;
        string preparing = prepare is null ? "" : " Preparing its private worktree; the agent runs when it is ready.";
        yield return McpToolResult.Text($"Started #{chat.Id}{(name is null ? string.Empty : $" \"{name}\"")} with {profile.Name}{(picked is not null ? " " + picked : string.Empty)}.{unlisted}{preparing} hex_agent_wait waits for it.");
    }
}
