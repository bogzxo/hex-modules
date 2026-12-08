using System.Text;
using System.Text.Json;

namespace Hex.Core;

/// <summary>
/// One local agent chat: its conversation, and its turns run against the model and Hex's tools (docs/local-agent-plan.md
/// section 2). Every line it says goes to <c>say</c>; approvals are asked through <c>approve</c>, which answers when the
/// person does.
/// </summary>
internal sealed partial class LocalAgentLoop
{
    /// <summary>The most model calls one turn may make.</summary>
    public const int MAX_CALLS = 40;

    /// <summary>The window assumed when the options give none.</summary>
    private const int DEFAULT_WINDOW = 32768;

    /// <summary>What an output dropped to save context is replaced with.</summary>
    public const string NUDGE = "Continue: call a tool or give your answer.";

    public const string DROPPED = "[output dropped to save context]";

    private readonly IAgentChat chat;
    private readonly IToolHost tools;
    private readonly LocalAgentOptions options;
    private readonly Action<string> say;
    private readonly Func<string, string, string, CancellationToken, Task<bool>> approve;
    private readonly LocalAgentStore? store;
    private readonly List<AgentMessage> conversation = [];
    private readonly IReadOnlyList<ToolSpec> active;
    private string? session;
    private bool sessionSaid;

    /// <summary>The tokens the server counted for the last call (prompt and answer), 0 before any and after a compaction.</summary>
    private int lastUsed;

    /// <summary>The share of the window at which the older turns are summarised.</summary>
    public const int COMPACT_PERCENT = 85;

    public const string COMPACT_COMMAND = "/compact";

    /// <summary>What /compact says when there is nothing older than the last turns, a reply row of the chat's own (a note was not shown).</summary>
    public const string NOTHING_TO_COMPACT = "Nothing to compact yet.";

    /// <summary>What the model is asked to write to stand for the older turns.</summary>
    public const string SUMMARISE = "Summarise the conversation so far for continuing the task: goals, files touched, decisions, open steps. Be brief and concrete.";

    /// <summary>The tokens the conversation takes: what the server counted for the last call when it said, else an estimate.</summary>
    public int UsedTokens => Math.Max(lastUsed, EstimateTokens());

    public LocalAgentLoop(IAgentChat chat, IToolHost tools, LocalAgentOptions options, Action<string> say,
        Func<string, string, string, CancellationToken, Task<bool>> approve, LocalAgentStore? store = null)
    {
        this.chat = chat;
        this.tools = tools;
        this.options = options;
        this.say = say;
        this.approve = approve;
        this.store = store;
        session = options.Session;
        active = LocalAgentTools.ForProfile(tools.Tools, options.Profile);

        var system = new AgentMessage("system", SystemPrompt(options.Folder, active, true, options.Profile));
        var loaded = store != null && session != null ? store.Load(session) : null;
        if (loaded is { Count: > 0 })
        {
            conversation.AddRange(loaded);
            // The prompt of this run (its profile may not be the one the session started with)
            if (conversation[0].Role != "system")
                conversation.Insert(0, system);
            else
                conversation[0] = system;
        }
        else
            conversation.Add(system);
    }

    /// <summary>The conversation so far, the system prompt first.</summary>
    public IReadOnlyList<AgentMessage> Conversation => conversation;

    /// <summary>A turn: the person's message, then the model and its tools until it answers without a call, or the turn's limit.</summary>
    public Task RunTurnAsync(string message, CancellationToken cancel) => RunTurnAsync(message, null, cancel);

    /// <summary>A turn with optional pasted/attached images.</summary>
    public async Task RunTurnAsync(string message, IReadOnlyList<AgentImage>? images, CancellationToken cancel)
    {
        if ((images is null || images.Count == 0) && message.Trim().Equals(COMPACT_COMMAND, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (!await CompactAsync(cancel))
                    say(LocalAgentProtocol.Text(NOTHING_TO_COMPACT));
            }
            catch (OperationCanceledException)
            {
                Save();
                throw;
            }
            catch (PredictionException ex)
            {
                say(LocalAgentProtocol.Error(ex.Message));
            }
            Save();
            say(LocalAgentProtocol.Done("stop"));
            return;
        }

        conversation.Add(new AgentMessage("user", message, Images: images is { Count: > 0 } ? images : null));
        if (store != null)
        {
            session ??= store.NewSession();
            if (!sessionSaid)
            {
                sessionSaid = true;
                say(LocalAgentProtocol.Session(session));
            }
        }

        string? lastSignature = null;
        int repeats = 0;
        bool editToolRan = false;
        bool nudged = false;
        try
        {
            for (int modelCalls = 0; modelCalls < MAX_CALLS; modelCalls++)
            {
                if (lastUsed >= Window * COMPACT_PERCENT / 100)
                {
                    try
                    {
                        await CompactAsync(cancel);
                    }
                    catch (PredictionException ex)
                    {
                        say(LocalAgentProtocol.Note("couldn't compact the context: " + ex.Message));
                        lastUsed = 0;
                    }
                }
                Trim();
                var text = new StringBuilder();
                var thought = new StringBuilder();
                var calls = new List<ToolCall>();
                await foreach (var delta in chat.Chat(conversation, active, cancel).WithCancellation(cancel))
                {
                    switch (delta)
                    {
                        case AgentDelta.Text t:
                            text.Append(t.Value);
                            say(LocalAgentProtocol.Text(t.Value));
                            break;
                        case AgentDelta.Thinking t:
                            thought.Append(t.Value);
                            say(LocalAgentProtocol.Thinking(t.Value));
                            break;
                        case AgentDelta.Call c:
                            calls.Add(c.Value);
                            break;
                        case AgentDelta.Usage u:
                            if (u.PromptTokens > 0)
                                lastUsed = u.PromptTokens + u.OutputTokens;
                            say(LocalAgentProtocol.Usage(u.PromptTokens, u.OutputTokens, u.Seconds, lastUsed > 0 ? lastUsed : EstimateTokens(), Window));
                            break;
                    }
                    if (delta is AgentDelta.Done)
                        break;
                }

                string content = text.ToString();
                if (calls.Count == 0)
                {
                    // A model that wrote its call as text: in the answer first, then in its reasoning
                    var found = ToolCallText.Find(content, out string rest);
                    if (found.Count > 0)
                        content = rest;
                    else
                        found = ToolCallText.Find(thought.ToString(), out _);
                    if (found.Count > 0)
                    {
                        say(LocalAgentProtocol.Note("recovered a tool call the model wrote as text"));
                        foreach (var call in found)
                            calls.Add(call with { Id = $"call_{conversation.Count}_{calls.Count + 1}" });
                    }
                }

                if (calls.Count == 0 && string.IsNullOrWhiteSpace(content))
                {
                    if (!nudged)
                    {
                        nudged = true;
                        conversation.Add(new AgentMessage("user", NUDGE));
                        Save();
                        continue;
                    }
                    say(LocalAgentProtocol.Note("the model ended its turn with no tool call and no answer"));
                    Save();
                    say(LocalAgentProtocol.Done("empty"));
                    return;
                }

                conversation.Add(new AgentMessage("assistant", content, calls.Count > 0 ? calls : null));
                Save();
                if (calls.Count == 0)
                {
                    if (options.Profile == LocalAgentOptions.READ_ONLY && !editToolRan && ClaimsEdit(content))
                        say(LocalAgentProtocol.Note(NO_FILES_CHANGED));
                    say(LocalAgentProtocol.Done("stop"));
                    return;
                }

                List<(string Tool, AgentImage Image)>? toolImages = null;
                foreach (var call in calls)
                {
                    editToolRan |= IsEditTool(call.Name);
                    string signature = call.Name + "\n" + call.ArgumentsJson;
                    repeats = signature == lastSignature ? repeats + 1 : 1;
                    lastSignature = signature;
                    if (repeats >= 3)
                    {
                        say(LocalAgentProtocol.Note("stopped a repeated call"));
                        AnswerOrphans("Stopped: this call was repeated.");
                        Save();
                        say(LocalAgentProtocol.Done("repeat"));
                        return;
                    }
                    IReadOnlyList<AgentImage>? returned = await RunCallAsync(call, cancel);
                    if (returned is { Count: > 0 })
                    {
                        toolImages ??= [];
                        foreach (AgentImage image in returned)
                            toolImages.Add((call.Name, image));
                    }
                }
                // Append any images returned by tool calls as a following user message so all role:"tool" messages
                // stay contiguous immediately after the assistant's tool_calls (required by OpenAI/Jinja templates).
                if (toolImages is { Count: > 0 })
                {
                    string sources = string.Join(", ", toolImages.Select(item => item.Tool).Distinct(StringComparer.Ordinal));
                    conversation.Add(new AgentMessage("user", $"[Screenshot returned by {sources}]",
                        Images: [.. toolImages.Select(item => item.Image)]));
                }
                Save();
            }

            say(LocalAgentProtocol.Note($"stopped after {MAX_CALLS} model calls"));
            Save();
            say(LocalAgentProtocol.Done("limit"));
        }
        catch (OperationCanceledException)
        {
            AnswerOrphans("Cancelled.");
            Save();
            throw;
        }
        catch (PredictionException ex)
        {
            say(LocalAgentProtocol.Error(ex.Message));
            AnswerOrphans("The model's answer failed.");
            Save();
            say(LocalAgentProtocol.Done("error"));
        }
    }

    /// <summary>One tool call: checked, approved by the mode, run, and its output put in the conversation.</summary>
    private async Task<IReadOnlyList<AgentImage>?> RunCallAsync(ToolCall call, CancellationToken cancel)
    {
        string arguments = string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;

        string? problem = null;
        if (!active.Any(t => t.Name == call.Name))
            problem = $"There is no tool called {call.Name}. The tools are: {string.Join(", ", active.Select(t => t.Name))}.";
        else
        {
            try
            {
                using var document = JsonDocument.Parse(arguments);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    problem = "The arguments must be a JSON object.";
            }
            catch (JsonException ex)
            {
                problem = $"The arguments are not valid JSON: {ex.Message}";
            }
        }
        if (problem != null)
        {
            Finish(call, arguments, problem, true);
            return null;
        }

        if (NeedsApproval(call.Name))
        {
            say(LocalAgentProtocol.Approval(call.Id, call.Name, arguments, $"Run {call.Name}?"));
            if (!await approve(call.Id, call.Name, arguments, cancel))
            {
                Finish(call, arguments, "The person didn't allow this.", true);
                return null;
            }
        }

        say(LocalAgentProtocol.Tool(call.Id, call.Name, arguments));
        AgentToolResult result;
        try
        {
            result = await tools.CallAsync(call.Name, arguments, cancel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new AgentToolResult($"The tool failed: {ex.Message}", true);
        }
        int budget = Math.Max(2000, (options.ContextTokens > 0 ? options.ContextTokens : DEFAULT_WINDOW) * 4 / 8);
        string raw = string.IsNullOrEmpty(result.Text) && result.Images is { Count: > 0 } ? "Captured image." : result.Text;
        string output = LocalAgentTools.Cut(raw, budget);
        say(LocalAgentProtocol.ToolDone(call.Id, output, result.IsError));
        conversation.Add(new AgentMessage("tool", output, null, call.Id, call.Name));
        return result.IsError ? null : result.Images;
    }

    /// <summary>A call that wasn't run (or wasn't asked): its tool and tool_done lines, and the tool message with the text.</summary>
    private void Finish(ToolCall call, string arguments, string text, bool error)
    {
        say(LocalAgentProtocol.Tool(call.Id, call.Name, arguments));
        say(LocalAgentProtocol.ToolDone(call.Id, text, error));
        conversation.Add(new AgentMessage("tool", text, null, call.Id, call.Name));
    }

    /// <summary>Whether the approvals mode asks the person before this tool runs.</summary>
    private bool NeedsApproval(string tool)
    {
        if (LocalAgentTools.ReadsOnly(tool))
            return false;
        return options.Approvals switch
        {
            LocalAgentOptions.ALL => false,
            LocalAgentOptions.EDITS => !LocalAgentTools.Edits(tool),
            _ => true,
        };
    }

    /// <summary>Gives every call of the last assistant message that has no tool message yet one with the text, so the conversation stays valid.</summary>
    private void AnswerOrphans(string text)
    {
        int at = conversation.FindLastIndex(m => m.Role == "assistant");
        if (at < 0 || conversation[at].Calls is not { Count: > 0 } calls)
            return;
        foreach (var call in calls)
        {
            bool answered = false;
            for (int i = at + 1; i < conversation.Count; i++)
                if (conversation[i].Role == "tool" && conversation[i].CallId == call.Id)
                    answered = true;
            if (!answered)
                conversation.Add(new AgentMessage("tool", text, null, call.Id, call.Name));
        }
    }

    private void Save()
    {
        if (store == null || session == null)
            return;
        try
        {
            store.Save(session, conversation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A conversation that can't be kept is still a conversation; the turn goes on.
        }
    }

    private int Window => options.ContextTokens > 0 ? options.ContextTokens : DEFAULT_WINDOW;
}
