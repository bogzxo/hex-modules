using System.Text;
using System.Text.RegularExpressions;

namespace Hex.Core;

internal sealed partial class LocalAgentLoop
{
    /// <summary>The note an Ask-mode answer gets when it says it changed something and nothing was written.</summary>
    public const string NO_FILES_CHANGED = "No files were changed (Ask mode).";

    /// <summary>The conversation's size in tokens, estimated as a quarter of its characters.</summary>
    private int EstimateTokens()
    {
        long chars = 0;
        foreach (var m in conversation)
        {
            chars += m.Content.Length;
            if (m.Images is { Count: > 0 } images)
                chars += (long)images.Count * 2048;
            if (m.Calls != null)
                foreach (var c in m.Calls)
                    chars += c.Name.Length + c.ArgumentsJson.Length;
        }
        return (int)(chars / 4);
    }

    /// <summary>
    /// Keeps the conversation under three quarters of the window: the older tool outputs are dropped first (the newest
    /// four stay), then the oldest turns are merged into one short summary (the last six messages stay).
    /// </summary>
    private void Trim()
    {
        // With the server's own counts the compaction is what keeps the room; this is then only the last resort
        int limit = lastUsed > 0 ? Window * 95 / 100 : Window * 3 / 4;
        if (EstimateTokens() <= limit)
            return;

        bool trimmed = false;
        var toolAt = new List<int>();
        for (int i = 0; i < conversation.Count; i++)
            if (conversation[i].Role == "tool")
                toolAt.Add(i);
        for (int k = 0; k < toolAt.Count - 4 && EstimateTokens() > limit; k++)
        {
            var m = conversation[toolAt[k]];
            if (m.Content == DROPPED)
                continue;
            conversation[toolAt[k]] = m with { Content = DROPPED };
            trimmed = true;
        }

        if (EstimateTokens() > limit)
        {
            var imageAt = new List<int>();
            for (int i = 1; i < conversation.Count; i++)
                if (conversation[i].Images is { Count: > 0 })
                    imageAt.Add(i);
            for (int k = 0; k < imageAt.Count - 2 && EstimateTokens() > limit; k++)
            {
                var m = conversation[imageAt[k]];
                conversation[imageAt[k]] = m with
                {
                    Content = m.Content + (m.Content.Length > 0 ? "\n" : "") + "[earlier image dropped to save context]",
                    Images = null
                };
                trimmed = true;
            }
        }

        if (EstimateTokens() > limit)
        {
            // The kept tail starts at a message that isn't a tool output, so no output loses the call it answers.
            int keepFrom = conversation.Count - 6;
            while (keepFrom < conversation.Count && keepFrom > 0 && conversation[keepFrom].Role == "tool")
                keepFrom++;
            if (keepFrom > 1 && keepFrom < conversation.Count)
            {
                var summary = new StringBuilder("Earlier in this chat (summarised):");
                for (int i = 1; i < keepFrom; i++)
                {
                    var m = conversation[i];
                    if (m.Role == "tool" || string.IsNullOrWhiteSpace(m.Content))
                        continue;
                    string content = m.Content.Length > 200 ? m.Content[..200] : m.Content;
                    summary.Append('\n').Append(m.Role).Append(": ").Append(content);
                }
                conversation.RemoveRange(1, keepFrom - 1);
                conversation.Insert(1, new AgentMessage("user", summary.ToString()));
                trimmed = true;
            }
        }

        if (trimmed)
            say(LocalAgentProtocol.Note("trimmed the earlier conversation to fit the context"));
    }

    /// <summary>
    /// Summarises the older turns with the model and puts the summary in their place, the system prompt and the last two
    /// turns (from the second-last of the person's messages) kept. False when there is nothing older to summarise.
    /// </summary>
    private async Task<bool> CompactAsync(CancellationToken cancel)
    {
        var users = new List<int>();
        for (int i = 1; i < conversation.Count; i++)
            if (conversation[i].Role == "user")
                users.Add(i);
        int keepFrom = users.Count >= 2 ? users[^2] : -1;
        if (keepFrom < 2)
            return false;

        int before = UsedTokens;
        var ask = new List<AgentMessage> { conversation[0] };
        for (int i = 1; i < keepFrom; i++)
        {
            var m = conversation[i];
            ask.Add(m.Role == "tool"
                ? m with { Content = LocalAgentTools.Cut(m.Content, 2000), Images = null }
                : m.Images is { Count: > 0 }
                    ? m with { Content = m.Content + (m.Content.Length > 0 ? "\n" : "") + $"[{m.Images.Count} attached image(s)]", Images = null }
                    : m);
        }
        ask.Add(new AgentMessage("user", SUMMARISE));

        var summary = new StringBuilder();
        await foreach (var delta in chat.Chat(ask, [], cancel).WithCancellation(cancel))
        {
            if (delta is AgentDelta.Text t)
                summary.Append(t.Value);
            else if (delta is AgentDelta.Usage u)
                say(LocalAgentProtocol.Usage(u.PromptTokens, u.OutputTokens, u.Seconds, u.PromptTokens + u.OutputTokens, Window));
            if (delta is AgentDelta.Done)
                break;
        }

        string text = summary.ToString().Trim();
        if (text.Length == 0)
            throw new PredictionException(PredictionStatus.Unreachable, "the model gave no summary");

        conversation.RemoveRange(1, keepFrom - 1);
        conversation.Insert(1, new AgentMessage("user", "Summary of the earlier conversation (context compacted):\n" + text));
        lastUsed = 0;
        Save();
        say(LocalAgentProtocol.Compacted(before, EstimateTokens()));
        return true;
    }

    /// <summary>Whether an answer says it changed code: "renamed", "updated", "changed", "edited", "wrote" and the like.</summary>
    public static bool ClaimsEdit(string answer) => EditClaim().IsMatch(answer);

    [GeneratedRegex(@"\b(renamed|updated|changed|edited|wrote|written|modified|replaced|fixed|added)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EditClaim();

    /// <summary>Whether a tool writes files (hex_edit, hex_write, a rename, a fix, a shell).</summary>
    public static bool IsEditTool(string name) =>
        name.Contains("edit", StringComparison.OrdinalIgnoreCase) || name.Contains("write", StringComparison.OrdinalIgnoreCase)
        || name.Contains("rename", StringComparison.OrdinalIgnoreCase) || name.Contains("fix", StringComparison.OrdinalIgnoreCase)
        || name.Contains("terminal_run", StringComparison.OrdinalIgnoreCase) || name.Contains("bash", StringComparison.OrdinalIgnoreCase);

    /// <summary>The system prompt a local agent starts with for a folder and the tools it has.</summary>
    public static string SystemPrompt(string folder, IReadOnlyList<ToolSpec> tools, bool nativeTools, string profile = LocalAgentOptions.WRITE)
    {
        var prompt = new StringBuilder();
        if (profile == LocalAgentOptions.MINIMAL)
        {
            prompt.Append("You are a helpful coding assistant inside the Hex code editor, working on the folder ").Append(folder).Append(".\n");
            prompt.Append("You have no tools here: answer from the conversation. Keep your answers short.\n")
                .Append(HexAgentProfiles.INLINE_GRAPHICS_RULES);
            return prompt.ToString();
        }
        if (profile == LocalAgentOptions.READ_ONLY)
        {
            prompt.Append("You are a coding assistant working in the folder ").Append(folder).Append(" inside the Hex code editor.\n");
            prompt.Append("You can only read: use the tools to look at the code before you answer, do not guess what a file holds.\n");
            prompt.Append("You cannot edit files or run commands; if asked to change something, say what you would change and that you can't apply it in Ask mode. Never say you changed, renamed, updated or wrote anything.\n");
            prompt.Append("Paths are relative to the folder, or absolute inside it.\n");
            prompt.Append("Make one tool call at a time. Keep your answers short.\n")
                .Append(HexAgentProfiles.INLINE_GRAPHICS_RULES);
            AppendScreenshotRules(prompt, tools);
            if (!nativeTools)
                prompt.Append("\n\n").Append(ToolCallText.Describe(tools));
            return prompt.ToString();
        }
        prompt.Append("You are a coding agent working in the folder ").Append(folder).Append(" inside the Hex code editor.\n");
        prompt.Append("Use the tools to look at the code before you change it; do not guess what a file holds.\n");
        prompt.Append("Paths are relative to the folder, or absolute inside it.\n");
        prompt.Append("Make one tool call at a time and wait for its result before the next.\n");
        prompt.Append("To change code prefer hex_edit with the exact old text and the new text.\n");
        prompt.Append("After you change code, check the problems and fix what you broke.\n");
        prompt.Append("Keep your answers short. When you are finished, say what you did.\n")
            .Append(HexAgentProfiles.INLINE_GRAPHICS_RULES);
        if (tools.Any(tool => tool.Name == "hex_show_graphic"))
            prompt.Append(' ').Append(HexAgentProfiles.GRAPHICS_TOOL_RULES);
        AppendScreenshotRules(prompt, tools);
        if (!nativeTools)
            prompt.Append("\n\n").Append(ToolCallText.Describe(tools));
        return prompt.ToString();
    }

    private static void AppendScreenshotRules(StringBuilder prompt, IReadOnlyList<ToolSpec> tools)
    {
        var shotTools = tools
            .Where(tool => tool.Name is "hex_screenshot" or "hex_game_screenshot" or "hex_debug_screenshot")
            .Select(tool => tool.Name)
            .ToArray();
        if (shotTools.Length > 0)
            prompt.Append(" You can take and inspect screenshots directly using ").Append(string.Join(", ", shotTools)).Append('.');
    }
}
